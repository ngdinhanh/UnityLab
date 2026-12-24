// HotPatch: tiến trình chạy nền, giữ Roslyn ấm, biên dịch bản vá cho hot reload của bridge. Mỗi project một tiến trình.
//   dotnet HotPatch.dll serve --project <đường dẫn project Unity> [--idle 30] [--orphan-sec 15] [--unity-pid <pid>]
//     nghe 127.0.0.1:<cổng ngẫu nhiên>, ghi <project>/Library/UnityLab/hotpatch.json { port, pid, version }
//     GET /ping   POST /patch { domain, ctx? }   POST /snapshot { domain, ctx }   POST /eval { domain, ctx?, code }   POST /check { domain, ctx? }
//     POST /warm { domain, ctx? }   POST /autoapply { on }   POST /quit
//     Một daemon mỗi project (khóa Library/UnityLab/hotpatch.lock).
//     Sống chừng nào Unity của project còn chạy; Unity tắt thì thoát nhanh sau orphan-sec giây rảnh (mặc định 15 s); chưa biết Unity nào thì sau idle phút rảnh.
//   dotnet HotPatch.dll patch --project <p> --ctx <ctx.json>   (chạy một lần, in kết quả: để thử)
using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using HotPatch;

// Lưu ý JIT: top-level Main tuyệt đối không chạm kiểu Patcher/Roslyn trước khi RoslynResolver.Install(args) gắn Resolving,
// nên toàn bộ thân serve/patch đặt trong HotPatchEntry.RunAsync ([NoInlining]).
string topMode = args.Length > 0 ? args[0] : "";
if (topMode == "query-unity") { Environment.ExitCode = WinProc.RunQueryUnity(); return; }
if (topMode == "query-pids") { Environment.ExitCode = WinProc.RunQueryPids(args.Skip(1)); return; }
if (topMode == "spawn-detached") { Environment.ExitCode = WinProc.RunSpawnDetached(args.Length > 1 ? args[1] : null); return; }
RoslynResolver.Install(args);
await HotPatchEntry.RunAsync(args);

static class HotPatchEntry
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static async Task RunAsync(string[] args)
    {
        string Arg(string name, string def = null)
        {
            int i = Array.IndexOf(args, name);
            return i >= 0 && i + 1 < args.Length ? args[i + 1] : def;
        }

        string mode = args.Length > 0 ? args[0] : "";
        string project = Arg("--project") ?? throw new ArgumentException("--project is required");
        project = Path.GetFullPath(project);
        Paths.Project = project;
        Paths.ClientProject = project;
        if (Arg("--data") is string dataArg) Paths.Data = Path.GetFullPath(dataArg);
        // phiên lab (tools/lab.mjs): --project là worktree của phiên, --base là project lab mà Unity đang chạy, --tag là tiền tố tên assembly sinh ra.
        // --session: không sống theo Unity (lab sống cả ngày, phiên thì không): thoát sau --idle phút không ai gọi
        if (Arg("--base") is string baseArg) Paths.Base = Path.GetFullPath(baseArg);
        Paths.Tag = Arg("--tag") ?? "";
        bool sessionDaemon = Array.IndexOf(args, "--session") >= 0;
        var patcher = new Patcher();
        if (int.TryParse(Arg("--unity-pid"), out int initUnityPid) && initUnityPid > 0) patcher.InitialUnityPid = initUnityPid;
        string version = File.GetLastWriteTimeUtc(typeof(Patcher).Assembly.Location).Ticks.ToString();

        if (mode == "patch")
        {
            var ctx = JsonSerializer.Deserialize<Ctx>(File.ReadAllText(Arg("--ctx")), J.O);
            var result = patcher.Patch(new Request { Domain = ctx.Domain, Ctx = ctx });
            if (result.Patches != null) foreach (var p in result.Patches) { p.Dll = $"({(p.Dll?.Length ?? p.DllBytes?.Length ?? 0)} bytes/chars)"; p.Pdb = null; }
            if (result.NewTypes != null) foreach (var nt in result.NewTypes) { nt.Dll = $"({(nt.Dll?.Length ?? nt.DllBytes?.Length ?? 0)} bytes/chars)"; nt.Pdb = null; }
            Console.WriteLine(JsonSerializer.Serialize(result, new JsonSerializerOptions(J.O) { WriteIndented = true }));
            return;
        }
        if (mode != "serve") throw new ArgumentException("usage: serve --project <p> | patch --project <p> --ctx <file>");
        // Chừa vài luồng dư cho ThreadPool để QuickCheck đa luồng (concurrentBuild: true) không làm chậm /ping hay HTTP accept
        ThreadPool.GetMinThreads(out int minW, out int minIo);
        ThreadPool.SetMinThreads(Math.Max(minW, Environment.ProcessorCount + 4), Math.Max(minIo, 8));

int idleMinutes = int.Parse(Arg("--idle", "30"));
string stateFile = Path.Combine(Paths.Data, "hotpatch.json");
Directory.CreateDirectory(Path.GetDirectoryName(stateFile));
// Một daemon mỗi project: lấy khóa hotpatch.lock TRƯỚC khi dọn hotpatch-base/ để tránh hai daemon khởi động cùng lúc xóa nhầm mốc của nhau.
FileStream instanceLock = null;
for (int i = 0; instanceLock == null; i++)
{
    try { instanceLock = new FileStream(Path.Combine(Paths.Data, "hotpatch.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
    catch (IOException) when (i < 100) { await Task.Delay(100); } // daemon cũ còn ghi mốc trước khi thoát (WaitSaves): chờ tới 10 s
    catch (IOException) { return; }
}

// B18: mốc vá nóng (hotpatch-base/) ghi theo đường dẫn file của project lúc chụp; project bị chép nguyên thư mục thì mốc là của project gốc.
// Ghi đường dẫn project vào hotpatch-base/_project.txt; khác thì xóa mốc (chụp lại ở lần biên dịch đủ / snapshot kế tiếp, như project mới).
// _chain.json đi cùng: mất nó mà Unity còn bản vá có chuỗi thì ChainState tự coi là lệch và đòi biên dịch đủ (an toàn).
try
{
    string baseDir = Path.Combine(Paths.Data, "hotpatch-base");
    string ownerFile = Path.Combine(baseDir, "_project.txt");
    if (Directory.Exists(baseDir))
    {
        string prev = File.Exists(ownerFile) ? File.ReadAllText(ownerFile).Trim() : null;
        // junction / symlink trỏ cùng thư mục thật (project mới nhận spare mở sẵn) là cùng project: giữ mốc
        static string RealDir(string p)
        {
            try { var t = new DirectoryInfo(p).ResolveLinkTarget(true); return Path.GetFullPath(t?.FullName ?? p).TrimEnd('\\', '/'); }
            catch (Exception ex) { Log.Swallow("Program.RealDir", ex); return Path.GetFullPath(p).TrimEnd('\\', '/'); }
        }
        if (prev != null && !string.Equals(RealDir(prev), RealDir(project), StringComparison.OrdinalIgnoreCase))
            foreach (var f in Directory.GetFiles(baseDir)) { try { File.Delete(f); } catch (Exception ex) { Log.Swallow("Program.CleanBaseFile", ex); } }
    }
    Directory.CreateDirectory(baseDir);
    if (!File.Exists(ownerFile) || !string.Equals(File.ReadAllText(ownerFile).Trim(), project, StringComparison.OrdinalIgnoreCase))
        File.WriteAllText(ownerFile, project + "\n");
}
catch (Exception ex) { Log.Swallow("Program.CheckBaseOwner", ex); }
// cổng trống hỏi qua TcpListener rồi nhả ra trước khi HttpListener nhận: tiến trình khác có thể chiếm mất giữa hai bước -> thử cổng khác
int port = 0;
HttpListener listener = null;
for (int attempt = 0; listener == null; attempt++)
{
    var tcp = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
    tcp.Start();
    port = ((IPEndPoint)tcp.LocalEndpoint).Port;
    tcp.Stop();
    var l = new HttpListener();
    l.Prefixes.Add($"http://127.0.0.1:{port}/");
    try { l.Start(); listener = l; }
    catch (HttpListenerException) when (attempt < 10) { l.Close(); }
}

// B10: token ngẫu nhiên mỗi lần chạy, chỉ ghi trong hotpatch.json (Library của project, như token.txt của bridge): tiến trình khác trên máy
// không đọc được file đó thì không điều khiển được daemon (patch / eval / quit...). ping, warm không cần (bridge bản cũ gửi warm không có token)
string token = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
{
    var stateBytes = JsonSerializer.SerializeToUtf8Bytes(new { port, pid = Environment.ProcessId, version, token });
    var tmpState = stateFile + ".tmp";
    File.WriteAllBytes(tmpState, stateBytes);
    File.Move(tmpState, stateFile, true);
}
// runtime đang chạy daemon (dotnet của Unity: .NET 6; của máy: bản mới nhất): ghi log + trả trong ping để chẩn đoán trên máy khác
string runtime = $".NET {Environment.Version} ({Environment.ProcessPath})";
Log.Write($"serve port {port} on {runtime} · roslyn {RoslynResolver.ResolvedDir ?? "local"}");
_ = Task.Run(Patcher.PrewarmAtStartup);
long lastTicks = DateTime.UtcNow.Ticks;
var started = DateTime.UtcNow;
var rwGate = new ReaderWriterLockSlim(LockRecursionPolicy.SupportsRecursion);
// Speculative background warm-up runs under the write lock; read-only CodeIntel commands run concurrently.
patcher.Gate = action => { rwGate.EnterWriteLock(); try { action(); } finally { rwGate.ExitWriteLock(); } };
// Stay alive while Unity is running so Roslyn stays warm; exit promptly after --orphan-sec when Unity closes.
int orphanSeconds = Arg("--orphan-sec") is string osec && int.TryParse(osec, out int parsedSec)
    ? Math.Max(1, parsedSec)
    : Arg("--orphan") is string omin && int.TryParse(omin, out int parsedMin)
        ? Math.Max(1, parsedMin * 60)
        : 15;
int pollMs = Math.Min(5000, Math.Max(500, orphanSeconds * 500));
int quitting = 0;
_ = Task.Run(async () =>
{
    while (true)
    {
        await Task.Delay(pollMs);
        int unity = patcher.UnityPid;
        if (unity == 0 && !sessionDaemon)
        {
            int brPid = ReadBridgeUnityPid(Path.Combine(Paths.Data, "bridge.json"));
            if (brPid > 0 && UnityAlive(brPid)) { patcher.InitialUnityPid = brPid; unity = brPid; }
        }
        if (unity > 0 && UnityAlive(unity) && !sessionDaemon) { Interlocked.Exchange(ref lastTicks, DateTime.UtcNow.Ticks); continue; }
        long idle = DateTime.UtcNow.Ticks - Interlocked.Read(ref lastTicks);
        long limitTicks = unity > 0 && !(sessionDaemon && UnityAlive(unity))
            ? TimeSpan.FromSeconds(orphanSeconds).Ticks
            : TimeSpan.FromMinutes(idleMinutes).Ticks;
        if (idle >= limitTicks) Quit();
    }
});

static int ReadBridgeUnityPid(string bridgeFile)
{
    try
    {
        if (!File.Exists(bridgeFile)) return 0;
        using var doc = JsonDocument.Parse(File.ReadAllText(bridgeFile));
        return doc.RootElement.TryGetProperty("processId", out var el) && el.TryGetInt32(out int pid) && pid > 0 ? pid : 0;
    }
    catch { return 0; }
}

static bool UnityAlive(int pid)
{
    try
    {
        using var p = System.Diagnostics.Process.GetProcessById(pid);
        return !p.HasExited && p.ProcessName.StartsWith("Unity", StringComparison.OrdinalIgnoreCase); // PID có thể đã được dùng lại
    }
    catch { return false; }
}

void Quit()
{
    if (Interlocked.Exchange(ref quitting, 1) != 0) return;
    Baselines.WaitSaves(5000); // mốc vừa chụp phải xuống đĩa trước, daemon thay thế mới nạp lại được
    patcher.FlushChainState();
    Stats.Flush();
    Log.Flush(2000);
    try
    {
        // chỉ xóa file trạng thái nếu vẫn là của tiến trình này (đọc PID đúng kiểu số nguyên)
        if (File.Exists(stateFile))
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(stateFile));
            if (doc.RootElement.TryGetProperty("pid", out var pidEl) && pidEl.TryGetInt32(out int statePid) && statePid == Environment.ProcessId)
                File.Delete(stateFile);
        }
    }
    catch (Exception ex) { Log.Swallow("Program.QuitDeleteState", ex); }
    try { instanceLock.Dispose(); } catch (Exception ex) { Log.Swallow("Program.QuitReleaseLock", ex); } // (cũng giữ biến sống: GC không được đóng khóa sớm)
    Environment.Exit(0);
}

static bool TokenOk(string got, string want) =>
    got != null && System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(got), Encoding.ASCII.GetBytes(want));

static async Task<byte[]> ReadBodyBytesAsync(HttpListenerRequest req, int maxBytes = 64 * 1024 * 1024)
{
    using var s = req.InputStream;
    long cl = req.ContentLength64;
    if (cl == 0) return Array.Empty<byte>();
    if (cl > maxBytes) throw new InvalidDataException($"request body exceeds {maxBytes} bytes");
    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
    using var ms = new MemoryStream(cl > 0 && cl <= 1024 * 1024 ? (int)cl : 0);
    var chunk = new byte[65536];
    int total = 0;
    while (true)
    {
        int n = await s.ReadAsync(chunk.AsMemory(0, chunk.Length), cts.Token);
        if (n <= 0) break;
        total += n;
        if (total > maxBytes) throw new InvalidDataException($"request body exceeds {maxBytes} bytes");
        ms.Write(chunk, 0, n);
    }
    return ms.ToArray();
}

while (Volatile.Read(ref quitting) == 0)
{
    HttpListenerContext c;
    try { c = await listener.GetContextAsync(); }
    catch (ObjectDisposedException) { break; }
    catch (HttpListenerException ex) { if (Volatile.Read(ref quitting) != 0 || !listener.IsListening) break; Log.Swallow("Program.GetContext", ex); continue; }
    catch (Exception ex) { Log.Swallow("Program.GetContextOther", ex); continue; }
    Interlocked.Exchange(ref lastTicks, DateTime.UtcNow.Ticks);
    _ = Task.Run(async () =>
    {
        int code = 200;
        byte[] outBytes;
        try
        {
            string path = c.Request.Url!.AbsolutePath.Trim('/');
            object result;
            bool authed = TokenOk(c.Request.Headers["X-HotPatch-Token"], token);
            // trình duyệt luôn gửi Origin khi gọi sang cổng khác: trang web lạ không được điều khiển daemon (vd. gọi quit). Client (Node) không gửi.
            if (c.Request.Headers["Origin"] != null) { code = 403; result = new { ok = false, error = "requests from a browser are refused" }; }
            else if (path != "ping" && path != "warm" && !authed)
            { code = 401; result = new { ok = false, code = "hotpatch_token", error = "missing or wrong X-HotPatch-Token (read it from hotpatch.json next to the port)" }; }
            // ping trả lời ngay (không chờ việc đang chạy): client dùng nó để biết daemon còn sống, chậm quá thì tưởng chết
            else if (path == "ping") result = new { ok = true, version, pid = Environment.ProcessId, project, runtime, uptime = (long)(DateTime.UtcNow - started).TotalSeconds };
            // remember đọc trước file mới biên dịch theo PDB vào kho byHash (có khóa riêng, không chờ gate) trước khi compile trả về cho client
            else if (path == "remember")
            {
                byte[] inputBytes = await ReadBodyBytesAsync(c.Request, 1024 * 1024);
                long sinceMs = 0;
                try
                {
                    if (inputBytes.Length > 0)
                    {
                        using var doc = JsonDocument.Parse(inputBytes);
                        if (doc.RootElement.TryGetProperty("sinceMs", out var sm)) sinceMs = sm.GetInt64();
                    }
                }
                catch (Exception ex) { Log.Swallow("Program.RememberBody", ex); }
                result = new { ok = true, files = Sources.RememberCompiled(sinceMs) };
            }
            else
            {
                byte[] inputBytes = (!authed && path == "warm") ? Array.Empty<byte>() : await ReadBodyBytesAsync(c.Request);
                // Giải mã JSON (ctx có thể vài MB) NGOÀI khóa gate để không chặn các lệnh / lượt đón đầu khác
                Request req = null;
                if (path is "patch" or "trace" or "untrace" or "snapshot" or "eval" or "check" or "autoapply" or "warm"
                    or "sym" or "xref" or "unitymap" or "impact" or "audit")
                {
                    if (inputBytes.Length > 0) req = JsonSerializer.Deserialize<Request>(inputBytes, J.O);
                    req ??= new Request();
                    if (path == "warm")
                    {
                        // warm không đòi token (bridge bản cũ gửi không kèm): khi đó chỉ trả trạng thái, không nhận ctx / đường dẫn
                        // project (ctx đổi Paths.Project, chụp + ghi đè mốc trên đĩa: tiến trình lạ không được làm vậy)
                        if (!authed) { req.Ctx = null; req.ClientProject = null; }
                    }
                }
                var queued = System.Diagnostics.Stopwatch.StartNew();
                bool lockFreeRead = path is "sym" or "xref" or "unitymap" or "impact" or "audit" or "check";
                if (lockFreeRead)
                {
                    Interlocked.Increment(ref Patcher.Busy);
                    try
                    {
                        result = path switch
                        {
                            "check" => patcher.Check(req),
                            "sym" => patcher.CodeSym(req),
                            "xref" => patcher.CodeXref(req),
                            "unitymap" => patcher.CodeUnityMap(req),
                            "impact" => patcher.CodeImpact(req),
                            "audit" => patcher.CodeAudit(req),
                            _ => throw new InvalidOperationException(),
                        };
                        Log.Write($"{path} {queued.ElapsedMilliseconds} ms input {inputBytes.Length / 1024} KB");
                    }
                    finally { Interlocked.Decrement(ref Patcher.Busy); }
                }
                else
                {
                    // lệnh của client: làm nóng nền (WarmCheck) nhường sau assembly đang dựng; SpecLoop nhường khóa gate cho client
                    bool counts = path != "warm" && path != "quit";
                    bool waiting = counts;
                    if (counts) { Interlocked.Increment(ref Patcher.Busy); Interlocked.Increment(ref Patcher.ClientWaiting); }
                    try
                    {
                        rwGate.EnterWriteLock();
                        try
                        {
                            if (waiting) { Interlocked.Decrement(ref Patcher.ClientWaiting); waiting = false; }
                            long waited = queued.ElapsedMilliseconds;
                            switch (path)
                            {
                                case "patch": result = patcher.PatchForServer(req); break;
                                case "trace": result = patcher.Trace(req); break;
                                case "untrace": result = patcher.Untrace(req); break;
                                case "snapshot": result = patcher.Snapshot(req); break;
                                case "eval": result = patcher.Eval(req); break;
                                case "autoapply": result = patcher.SetAutoApply(req.On); break;
                                case "resetchain": result = patcher.ResetChainSlots(); break;
                                case "warm": result = patcher.Warm(req); break;
                                case "quit": result = new { ok = true }; _ = Task.Delay(100).ContinueWith(_ => Quit()); break;
                                default: code = 404; result = new { ok = false, error = "unknown endpoint: " + path }; break;
                            }
                            // thời gian từng lệnh (đo trên game lớn): chạy + chờ lệnh khác xong
                            if (path != "quit") Log.Write($"{path} {queued.ElapsedMilliseconds - waited} ms" + (waited > 20 ? $" (waited {waited} ms)" : "") + $" input {inputBytes.Length / 1024} KB");
                        }
                        finally
                        {
                            rwGate.ExitWriteLock();
                        }
                    }
                    finally
                    {
                        if (waiting) Interlocked.Decrement(ref Patcher.ClientWaiting);
                        if (counts) Interlocked.Decrement(ref Patcher.Busy);
                    }
                    if (result is Patcher.PatchDirectPushPending patchPend)
                        result = patcher.CompleteDirectPatch(patchPend);
                    else if (result is Patcher.EvalRunPending pend)
                        result = patcher.CompleteDirectEval(pend);
                }
            }
            outBytes = JsonSerializer.SerializeToUtf8Bytes(result, result.GetType(), J.O);
        }
        catch (Exception e)
        {
            if (e is InvalidDataException)
            {
                code = 413;
                outBytes = JsonSerializer.SerializeToUtf8Bytes(new { ok = false, error = e.Message }, J.O);
            }
            else if (e is OperationCanceledException)
            {
                code = 408;
                outBytes = JsonSerializer.SerializeToUtf8Bytes(new { ok = false, error = "request body read timed out" }, J.O);
            }
            else
            {
                code = 500;
                outBytes = JsonSerializer.SerializeToUtf8Bytes(new { ok = false, error = e.ToString() }, J.O);
            }
        }
        try
        {
            c.Response.StatusCode = code;
            c.Response.ContentType = "application/json; charset=utf-8";
            c.Response.ContentLength64 = outBytes.Length;
            c.Response.OutputStream.Write(outBytes, 0, outBytes.Length);
            c.Response.Close();
        }
        catch (Exception ex) { Log.Swallow("Program.ResponseWrite", ex); try { c.Response.Abort(); } catch (Exception ex2) { Log.Swallow("Program.ResponseAbort", ex2); } }
    });
}
    }
}
