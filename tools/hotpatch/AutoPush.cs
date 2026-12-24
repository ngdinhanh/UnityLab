// Daemon tự áp: client bật tự áp (MCP, autoApply) thì lượt đón đầu ra bản vá xong là daemon gửi thẳng sang bridge (/hotpatch), khỏi chờ
// client gọi /patch rồi chuyển tiếp (thêm một lượt HTTP + JSON ~5 ms). Client vẫn tự áp như cũ làm lưới an toàn: daemon đã áp thì lệnh
// /patch của client nhận "applied" (không áp lại); daemon chưa kịp / đẩy hỏng thì client nhận kết quả đón đầu và tự áp.
// Chỉ đẩy trường hợp đơn giản: bản vá thuần (không kiểu mới, không Unity message mới), cùng phiên Unity với lúc bật. Còn lại để client lo.
// Phần HTTP chạy ngoài khóa chung (bridge chậm không chặn lệnh khác); phần ghi nhận kết quả (servedFp, daemonApplied, patched, chuỗi thế
// hệ...) chạy dưới khóa chung, cùng thứ tự với lệnh của client (QueueRecord / ApplyPendingRecord).
using System.Buffers;
using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace HotPatch;

sealed partial class Patcher
{
    bool autoOn;             // client gần nhất gửi /patch kèm AutoApply
    long autoDomain;         // phiên Unity lúc bật: phiên đổi thì thôi
    bool messagesClean;      // lần cuối client nhận bản vá / nochange thì danh sách Unity message mới rỗng (Unity không giữ message cũ)
    long specGen;            // tăng mỗi lần ForgetSpeculation: đẩy xong mà mốc / ctx đã đổi giữa chừng thì không ghi nhớ
    // bản vá daemon đã tự đẩy thành công: lệnh /patch sau, nguồn y nguyên -> "applied"
    (long fp, long domain, string opts, long seq, PatchResult result, int patched, int restored, List<string> warnings, JsonElement? lifecycle, JsonElement? clones)? daemonApplied;
    (long fp, long domain, string opts, PatchResult result, long gen, bool sendMessages)? pendingPush;
    // đang đẩy: lệnh /patch tới thì chờ đẩy xong (kẻo client áp trùng bản daemon đang áp)
    readonly ManualResetEventSlim pushDone = new(true);
    static readonly HttpClient http = new(new SocketsHttpHandler { PooledConnectionIdleTimeout = TimeSpan.FromMinutes(5) }) { Timeout = TimeSpan.FromSeconds(30) };

    public object SetAutoApply(bool on)
    {
        if (!on) { autoOn = false; savedAutoOn = false; } // bật chỉ qua /patch (cần phiên Unity của client)
        return new { ok = true, on = autoOn };
    }

    // cuối Patch: nhớ cờ tự áp + trạng thái Unity message của client
    void AfterPatch(Request req, PatchResult r, bool keepAuto = false)
    {
        if (activeTrace != null)
            savedAutoOn = req.AutoApply || savedAutoOn;
        else
            autoOn = req.AutoApply || keepAuto || (autoOn && autoDomain == req.Domain);
        autoDomain = req.Domain;
        lastNoReenable = req.NoReenable;
        if (r?.Status is "patch" or "nochange" or "applied") messagesClean = !req.Messages || r.Messages is not { Count: > 0 };
    }
    bool lastNoReenable;

    // đầu Patch / Trace / Untrace (dưới khóa chung): đang đẩy thì chờ phần HTTP xong (nó chạy ngoài khóa chung nên không kẹt), rồi ghi nhận
    // kết quả đẩy ngay tại đây và xử lý watcher tràn bộ đệm
    void WaitPush()
    {
        if (!pushDone.IsSet && !pushDone.Wait(15000)) Log.Write("autoapply: still pushing after 15 s");
        ApplyPendingRecord();
        ApplyWatcherError();
    }

    // số lần đẩy đang chạy (tự áp + trả trace hết hạn lúc eval): về 0 thì pushDone mở
    readonly object pushLock = new();
    int pushesInFlight;
    void BeginPush() { lock (pushLock) { if (++pushesInFlight == 1) pushDone.Reset(); } }
    void EndPush() { lock (pushLock) { if (--pushesInFlight <= 0) { pushesInFlight = 0; pushDone.Set(); } } }

    // ghi nhận kết quả đẩy: luồng đẩy để lại đây rồi tự xin khóa chung; lệnh nào giữ khóa trước (Patch chờ trong WaitPush) thì làm luôn.
    // Chạy đúng một lần
    readonly object recordLock = new();
    readonly List<Action> pendingRecords = new();
    void QueueRecord(Action a) { lock (recordLock) pendingRecords.Add(a); }
    void ApplyPendingRecord()
    {
        List<Action> list;
        lock (recordLock)
        {
            if (pendingRecords.Count == 0) return;
            list = pendingRecords.ToList();
            pendingRecords.Clear();
        }
        foreach (var a in list)
        {
            try { a(); }
            catch (Exception e) { Log.Write("autoapply record: " + e.Message); }
        }
    }
    void UnderGate(Action a) { if (Gate != null) Gate(a); else a(); }

    // watcher tràn bộ đệm (luồng của FileSystemWatcher): chỉ đặt cờ; lệnh sau dưới khóa chung mới bỏ kết quả đón đầu / tự áp
    volatile bool watcherError;
    void ApplyWatcherError()
    {
        if (!watcherError) return;
        watcherError = false;
        ForgetSpeculation();
    }

    static List<NewTypesAsm> SlimNewTypes(List<NewTypesAsm> src) =>
        src is { Count: > 0 }
            ? src.Select(n => new NewTypesAsm { Assembly = n.Assembly, Name = n.Name, Types = n.Types, Files = n.Files }).ToList()
            : null;

    // daemon đã áp đúng trạng thái nguồn này: trả "applied" (client không gọi bridge)
    PatchResult FromDaemonApplied(Request req, long fp, SourceScan scan)
    {
        if (req.Force || daemonApplied is not { } d || d.fp != fp || d.domain != req.Domain || d.opts != Opts(req)) return null;
        var r = d.result;
        var notes = new List<string>(r.Notes ?? new());
        notes.AddRange(d.warnings);
        return new PatchResult
        {
            Status = "applied", Seq = d.seq, Daemon = daemonId, Files = r.Files, Methods = r.Methods, Results = r.Results, Lambdas = r.Lambdas,
            NewTypes = SlimNewTypes(r.NewTypes), Messages = r.Messages,
            Notes = notes, Lifecycle = r.Lifecycle, Coroutines = r.Coroutines, Patched = d.patched, Restored = d.restored,
            BridgeLifecycle = d.lifecycle, Clones = d.clones,
            AnalyzerWarnings = r.AnalyzerWarnings, AnalyzeNote = r.AnalyzeNote,
            Timings = { ["fs"] = scan.Ms, ["total"] = scan.Ms },
        };
    }

    // trong Speculate (dưới khóa chung): có nên tự đẩy kết quả vừa tính không. Có thì hẹn, SpecLoop đẩy sau khi nhả khóa
    void MaybeSchedulePush(long fp, Request req, PatchResult r, bool allowEmpty = false)
    {
        if (activeTrace != null || r.Ephemeral) return;
        if (!autoOn || autoDomain != req.Domain || Paths.Base != null) return; // phiên lab: không tự áp
        if (r.Status != "patch" || r.Patches == null || r.Deferred is { Count: > 0 }) return;
        if (!allowEmpty && r.Patches.Count == 0 && r.NewTypes is not { Count: > 0 } && r.Messages is not { Count: > 0 }) return;
        bool hasEndpoint = TryReadBridgeEndpoint(out _, out int binPort, out int binVer, out _, out _, out bool paused) && !paused;
        bool canBin2 = hasEndpoint && binPort > 0 && binVer >= 2;
        if (!canBin2)
        {
            if ((!allowEmpty && r.Patches.Count == 0) || r.NewTypes is { Count: > 0 } || r.Messages is { Count: > 0 }) return;
            if (req.Messages && !messagesClean) return; // Unity còn giữ message mới của bản trước: client gửi lại danh sách
        }
        if (File.Exists(Path.Combine(Paths.Data, "bg-compile.json"))) return; // biên dịch nền đang chờ: client lo
        bool sendMessages = canBin2 && req.Messages && (r.Messages is { Count: > 0 } || !messagesClean || ctx?.Applied > 0);
        if (pendingPush == null) BeginPush();
        pendingPush = (fp, req.Domain, Opts(req), r, specGen, sendMessages);
    }

    // SpecLoop, ngoài khóa chung
    void RunPendingPush()
    {
        if (pendingPush is not { } p) return;
        pendingPush = null;
        try
        {
            var rec = PushToBridge(p.fp, p.domain, p.opts, p.result, p.gen, recordApplied: true, sendMessages: p.sendMessages);
            FinishPendingAnalyze(p.result);
            if (rec != null) QueueRecord(rec);
        }
        catch (Exception e) { Log.Write("autoapply: " + e.Message); }
        finally { EndPush(); }
        UnderGate(ApplyPendingRecord);
    }

    // trace hết hạn lúc eval (dưới khóa chung): đẩy bản vá thường ngoài khóa chung, kẻo bridge chậm (tới 30 s) chặn mọi lệnh khác
    void PushRestoreInBackground(long fp, long domain, string opts, PatchResult r, long gen)
    {
        BeginPush();
        _ = Task.Run(() =>
        {
            try
            {
                var rec = PushToBridge(fp, domain, opts, r, gen, recordApplied: false, sendMessages: false);
                FinishPendingAnalyze(r);
                if (rec != null) QueueRecord(rec);
            }
            catch (Exception e) { Log.Write("trace eval-expire restore: " + e.Message); }
            finally { EndPush(); }
            UnderGate(ApplyPendingRecord);
        });
    }

    static bool BuildBatchPayload(PatchResult r, bool sendMessages, bool reenable, int expectedDomain, string reqId,
        out byte[] meta, out byte[] b1, out byte[] b2)
    {
        meta = null; b1 = null; b2 = null;
        var patches = r.Patches ?? new List<AsmPatch>();
        var newTypes = r.NewTypes ?? new List<NewTypesAsm>();
        int totalDll = 0, totalPdb = 0;
        foreach (var nt in newTypes)
        {
            if (nt.DllBytes == null) return false;
            totalDll += nt.DllBytes.Length;
            if (nt.PdbBytes != null) totalPdb += nt.PdbBytes.Length;
        }
        foreach (var p in patches)
        {
            if (p.DllBytes == null) return false;
            totalDll += p.DllBytes.Length;
            if (p.PdbBytes != null) totalPdb += p.PdbBytes.Length;
        }
        b1 = totalDll > 0 ? new byte[totalDll] : Array.Empty<byte>();
        b2 = totalPdb > 0 ? new byte[totalPdb] : Array.Empty<byte>();
        int dllOff = 0, pdbOff = 0;

        var ntMeta = newTypes.Count > 0 ? new List<object>(newTypes.Count) : null;
        foreach (var nt in newTypes)
        {
            int dLen = nt.DllBytes.Length;
            if (dLen > 0) Buffer.BlockCopy(nt.DllBytes, 0, b1, dllOff, dLen);
            int pLen = nt.PdbBytes?.Length ?? 0;
            if (pLen > 0) Buffer.BlockCopy(nt.PdbBytes, 0, b2, pdbOff, pLen);
            ntMeta.Add(new
            {
                nt.Assembly, nt.Name, nt.Types, nt.Files,
                dllOff, dllLen = dLen, pdbOff, pdbLen = pLen,
            });
            dllOff += dLen;
            pdbOff += pLen;
        }

        var patchMeta = new List<object>(patches.Count);
        foreach (var p in patches)
        {
            int dLen = p.DllBytes.Length;
            if (dLen > 0) Buffer.BlockCopy(p.DllBytes, 0, b1, dllOff, dLen);
            int pLen = p.PdbBytes?.Length ?? 0;
            if (pLen > 0) Buffer.BlockCopy(p.PdbBytes, 0, b2, pdbOff, pLen);
            patchMeta.Add(new
            {
                p.Id, p.Assembly, p.Stamp, p.Methods, p.Fields,
                dllOff, dllLen = dLen, pdbOff, pdbLen = pLen,
            });
            dllOff += dLen;
            pdbOff += pLen;
        }

        meta = JsonSerializer.SerializeToUtf8Bytes(new
        {
            patches = patchMeta,
            newTypes = ntMeta,
            hasMessages = sendMessages ? true : (bool?)null,
            messages = sendMessages ? (r.Messages ?? new List<MessageEntry>()) : null,
            seq = r.Seq, daemon = r.Daemon,
            ephemeral = r.Ephemeral ? true : (bool?)null,
            burstBypass = r.BurstBypass ? true : (bool?)null,
            reenable,
            reqId,
            domain = expectedDomain > 0 ? expectedDomain : (int?)null,
        }, J.O);
        return true;
    }

    // gửi bản vá sang bridge, ngoài khóa chung. Unity nạp xong -> trả việc ghi nhận (chạy dưới khóa chung); null: không có gì để ghi
    Action PushToBridge(long fp, long domain, string opts, PatchResult r, long gen, bool recordApplied, bool sendMessages = false)
    {
        var sw = Stopwatch.StartNew();
        // Tôn trọng shared/lease.json: nếu phiên AI khác đang giữ lượt độc quyền trên Editor, không tự bơm bản vá xen ngang
        string leasePath = Path.Combine(Paths.Data, "shared", "lease.json");
        try
        {
            if (File.Exists(leasePath))
            {
                var age = (DateTime.UtcNow - File.GetLastWriteTimeUtc(leasePath)).TotalMilliseconds;
                if (age < 30000)
                {
                    using var ldoc = JsonDocument.Parse(Shared.ReadAllText(leasePath));
                    if (ldoc.RootElement.TryGetProperty("pid", out var lpid) && lpid.TryGetInt32(out int holderPid) && holderPid > 0)
                    {
                        bool alive = false;
                        try { using var proc = Process.GetProcessById(holderPid); alive = !proc.HasExited; } catch (Exception ex) { Log.Swallow("AutoPush.LeasePid", ex); }
                        if (alive) return null;
                    }
                }
            }
        }
        catch (Exception ex) { Log.Swallow("AutoPush.ReadLease", ex); }
        if (!TryReadBridgeEndpoint(out string port, out int binPort, out int binVer, out string token, out byte[] tokUtf8, out bool paused) || paused) return null;
        PrepareChainPatchIds(r);
        // cùng thân với lệnh hotpatch của client (tools/client.mjs, hotCompile)
        bool reenable = !lastNoReenable && Environment.GetEnvironmentVariable("UNITYLAB_REENABLE") != "0";
        int httpStatus = 0;
        string text = null;
        bool usedBin = false;
        int expectedDomain = domain > 0 ? (int)(domain % 1000000) : 0;
        if (binPort > 0 && binVer >= 2 && BuildBatchPayload(r, sendMessages, reenable, expectedDomain, "hp-" + Guid.NewGuid().ToString("N"), out var bMeta, out var b1, out var b2))
        {
            if (BinaryBridgeClient.TrySend(binPort, tokUtf8, 6, bMeta, b1, b2, out httpStatus, out text, out _, out _))
            {
                usedBin = true;
                if (httpStatus == 401 || httpStatus == 423) InvalidateBridgeEndpointCache();
            }
            else
            {
                InvalidateBridgeEndpointCache();
                if (!TryReadBridgeEndpoint(out port, out binPort, out binVer, out token, out tokUtf8, out paused) || paused) return null;
            }
        }
        else if (binPort > 0 && r.Patches is { Count: 1 } && r.Patches[0].DllBytes != null && r.NewTypes is not { Count: > 0 } && !sendMessages)
        {
            var p0 = r.Patches[0];
            string patchReqId = "hp-" + Guid.NewGuid().ToString("N");
            var meta = JsonSerializer.SerializeToUtf8Bytes(new
            {
                patches = new[] { new { p0.Id, p0.Assembly, p0.Stamp, p0.Methods, p0.Fields } },
                seq = r.Seq, daemon = r.Daemon, ephemeral = r.Ephemeral ? true : (bool?)null, burstBypass = r.BurstBypass ? true : (bool?)null, reenable,
                reqId = patchReqId, domain = expectedDomain > 0 ? expectedDomain : (int?)null,
            }, J.O);
            if (BinaryBridgeClient.TrySend(binPort, tokUtf8, 2, meta, p0.DllBytes, p0.PdbBytes, out httpStatus, out text, out _, out _))
            {
                usedBin = true;
                if (httpStatus == 401 || httpStatus == 423) InvalidateBridgeEndpointCache();
            }
            else
            {
                InvalidateBridgeEndpointCache();
                if (!TryReadBridgeEndpoint(out port, out binPort, out binVer, out token, out tokUtf8, out paused) || paused) return null;
            }
        }
        if (!usedBin)
        {
            if (sendMessages && r.Messages is { Count: > 0 }) return null; // HTTP fallback không gửi hotmessages cùng lúc: nhường client
            EnsurePatchBase64(r);
            var bodyBytes = JsonSerializer.SerializeToUtf8Bytes(new
            {
                patches = r.Patches, seq = r.Seq, daemon = r.Daemon, newTypes = r.NewTypes,
                ephemeral = r.Ephemeral ? true : (bool?)null, burstBypass = r.BurstBypass ? true : (bool?)null, reenable,
            }, J.O);
            var content = new ByteArrayContent(bodyBytes);
            content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
            using var msg = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{port}/hotpatch") { Content = content };
            msg.Headers.Add("X-Bridge-Token", token);
            using var res = http.Send(msg);
            httpStatus = (int)res.StatusCode;
            if (httpStatus == 401 || httpStatus == 423) InvalidateBridgeEndpointCache();
            using var reader = new StreamReader(res.Content.ReadAsStream(), Encoding.UTF8);
            text = reader.ReadToEnd();
        }
        long ms = sw.ElapsedMilliseconds;
        if (httpStatus < 200 || httpStatus >= 300) { Log.Write($"autoapply seq {r.Seq} failed: HTTP {httpStatus} {Short(text ?? "")} ({ms} ms)"); return null; }
        if (!ParseBridgePatchReply(text, r.Seq, ms, "autoapply", sendMessages && r.Messages is { Count: > 0 },
            out int patched, out int restored, out var warnings, out var bridgeLifecycle, out var clones, out var unityMs, out _, out _))
            return null;
        if (!recordApplied)
        {
            Log.Write($"trace-expire seq {r.Seq} pushed {patched} methods, restored {restored} ({ms} ms)");
            // Unity đang chạy bản vá này: chốt trạng thái chuỗi thế hệ ngay trước khi xét specGen
            return () =>
            {
                CommitChainResult(r);
                PruneChainState();
                if (Interlocked.Read(ref specGen) == gen) CommitPatched(r);
                else Log.Write($"trace-expire seq {r.Seq} applied but state changed meanwhile");
            };
        }
        return () =>
        {
            // Bản vá đã được Unity nạp thật sự vào AppDomain: chốt trạng thái chuỗi thế hệ ngay trước khi xét specGen (Nhỏ 3, REVIEW-3)
            CommitChainResult(r);
            PruneChainState();
            // mốc / ctx đổi giữa chừng (snapshot, ctx mới): kết quả này không còn ứng với trạng thái daemon đang giữ -> không nhớ, client tính lại.
            // Xét dưới khóa chung: không lệnh nào chen giữa phép so và các phép gán sau
            if (Interlocked.Read(ref specGen) != gen) { Log.Write($"autoapply seq {r.Seq} applied but state changed meanwhile ({ms} ms)"); return; }
            CommitPatched(r);
            daemonApplied = (fp, domain, opts, r.Seq, r, patched, restored, warnings, bridgeLifecycle, clones);
            servedFp = fp;
            servedSeq = r.Seq;
            servedDomain = domain;
            servedOpts = opts;
            servedWarnings = r.AnalyzerWarnings;
            servedAnalyzeNote = r.AnalyzeNote;
            if (sendMessages) messagesClean = r.Messages is not { Count: > 0 };
            if (spec is { } s && s.fp == fp) spec = null;
            Log.Write($"autoapply seq {r.Seq} pushed {patched} methods {ms} ms{(usedBin ? (binVer >= 2 ? " [ULB1v2]" : " [ULB1]") : "")} (unity {unityMs} ms)");
        };
    }

    internal static void EnsurePatchBase64(PatchResult r)
    {
        if (r == null) return;
        if (r.Patches != null)
            foreach (var p in r.Patches)
            {
                if (p.Dll == null && p.DllBytes != null) p.Dll = Convert.ToBase64String(p.DllBytes);
                if (p.Pdb == null && p.PdbBytes != null) p.Pdb = p.PdbBytes.Length > 0 ? Convert.ToBase64String(p.PdbBytes) : "";
            }
        if (r.NewTypes != null)
            foreach (var nt in r.NewTypes)
            {
                if (nt.Dll == null && nt.DllBytes != null) nt.Dll = Convert.ToBase64String(nt.DllBytes);
                if (nt.Pdb == null && nt.PdbBytes != null) nt.Pdb = nt.PdbBytes.Length > 0 ? Convert.ToBase64String(nt.PdbBytes) : "";
            }
    }

    static readonly object epCacheLock = new();
    static (string dataDir, DateTime infoUtc, DateTime tokUtc, long checkedTicks, string httpPort, int binPort, int binVer, string token, byte[] tokenUtf8, bool paused) epCache;

    static void InvalidateBridgeEndpointCache()
    {
        lock (epCacheLock) epCache = default;
    }

    static bool TryReadBridgeEndpoint(out string httpPort, out int binPort, out int binVer, out string token, out byte[] tokenUtf8, out bool paused)
    {
        httpPort = null; binPort = 0; binVer = 0; token = null; tokenUtf8 = null; paused = false;
        try
        {
            string dataDir = Paths.Data;
            long nowTicks = Stopwatch.GetTimestamp();
            lock (epCacheLock)
            {
                if (epCache.tokenUtf8 != null && epCache.dataDir == dataDir && (nowTicks - epCache.checkedTicks) * 1000 / Stopwatch.Frequency < 250)
                {
                    httpPort = epCache.httpPort; binPort = epCache.binPort; binVer = epCache.binVer; token = epCache.token; tokenUtf8 = epCache.tokenUtf8; paused = epCache.paused;
                    return true;
                }
            }
            string infoPath = Path.Combine(dataDir, "bridge.json");
            string tokPath = Path.Combine(dataDir, "token.txt");
            var infoUtc = File.GetLastWriteTimeUtc(infoPath);
            var tokUtc = File.GetLastWriteTimeUtc(tokPath);
            if (infoUtc.Year < 1900 || tokUtc.Year < 1900) { InvalidateBridgeEndpointCache(); return false; }
            lock (epCacheLock)
            {
                if (epCache.tokenUtf8 != null && epCache.dataDir == dataDir && epCache.infoUtc == infoUtc && epCache.tokUtc == tokUtc)
                {
                    epCache.checkedTicks = nowTicks;
                    httpPort = epCache.httpPort; binPort = epCache.binPort; binVer = epCache.binVer; token = epCache.token; tokenUtf8 = epCache.tokenUtf8; paused = epCache.paused;
                    return true;
                }
            }
            using (var info = JsonDocument.Parse(Shared.ReadAllText(infoPath)))
            {
                if (info.RootElement.TryGetProperty("paused", out var pz) && pz.ValueKind == JsonValueKind.True) { paused = true; }
                if (info.RootElement.TryGetProperty("port", out var pv)) httpPort = pv.ToString();
                if (info.RootElement.TryGetProperty("binPort", out var bp) && bp.ValueKind == JsonValueKind.Number)
                    binPort = bp.GetInt32();
                if (info.RootElement.TryGetProperty("binVer", out var bv) && bv.ValueKind == JsonValueKind.Number)
                    binVer = bv.GetInt32();
                else if (binPort > 0)
                    binVer = 1;
            }
            token = Shared.ReadAllText(tokPath).Trim();
            if (string.IsNullOrEmpty(httpPort) || string.IsNullOrEmpty(token)) return paused;
            tokenUtf8 = Encoding.UTF8.GetBytes(token);
            lock (epCacheLock)
                epCache = (dataDir, infoUtc, tokUtc, nowTicks, httpPort, binPort, binVer, token, tokenUtf8, paused);
            return true;
        }
        catch (Exception ex) { Log.Swallow("AutoPush.InvalidateEndpoint", ex); InvalidateBridgeEndpointCache(); return false; }
    }

    static bool ParseBridgePatchReply(string text, long seq, long ms, string tag, bool requireMessagesOk,
        out int patched, out int restored, out List<string> warnings, out JsonElement? bridgeLifecycle, out JsonElement? clones,
        out long unityMs, out bool inlinedCanRetry, out List<InlinedTarget> inlinedTargets)
    {
        patched = 0; restored = 0; warnings = new List<string>(); bridgeLifecycle = null; clones = null; unityMs = 0;
        inlinedCanRetry = false; inlinedTargets = null;
        try
        {
            using var doc = JsonDocument.Parse(text);
            var a = doc.RootElement;
            if (a.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.False)
            {
                if (a.TryGetProperty("inlinedCanRetry", out var icr) && icr.ValueKind == JsonValueKind.True
                    && a.TryGetProperty("methods", out var ims) && ims.ValueKind == JsonValueKind.Array)
                {
                    var list = new List<InlinedTarget>();
                    bool allInlined = true;
                    foreach (var m in ims.EnumerateArray())
                    {
                        bool isInl = m.TryGetProperty("inlined", out var iv) && iv.ValueKind == JsonValueKind.True;
                        if (!isInl) { allInlined = false; break; }
                        string mAsm = m.TryGetProperty("assembly", out var av) && av.ValueKind == JsonValueKind.String ? av.GetString() : null;
                        int mTok = m.TryGetProperty("token", out var tv) && tv.TryGetInt32(out var tvInt) ? tvInt : 0;
                        string mName = m.TryGetProperty("name", out var nv) && nv.ValueKind == JsonValueKind.String ? nv.GetString() : null;
                        if (!string.IsNullOrEmpty(mAsm) && mTok != 0)
                            list.Add(new InlinedTarget { Assembly = mAsm, Token = mTok, Name = mName });
                        else { allInlined = false; break; }
                    }
                    if (allInlined && list.Count > 0)
                    {
                        inlinedCanRetry = true;
                        inlinedTargets = list;
                    }
                }
                Log.Write($"{tag} seq {seq} failed: {Short(text)} ({ms} ms)");
                return false;
            }
            if (a.TryGetProperty("stale", out var stale) && stale.ValueKind == JsonValueKind.True) { Log.Write($"{tag} seq {seq} stale ({ms} ms)"); return false; }
            if (a.TryGetProperty("methods", out var methods) && methods.ValueKind == JsonValueKind.Array)
                foreach (var m in methods.EnumerateArray())
                {
                    patched++;
                    if (!(m.TryGetProperty("ok", out var mok) && mok.ValueKind == JsonValueKind.True)) { Log.Write($"{tag} seq {seq} failed: method {Short(m.ToString())} ({ms} ms)"); return false; }
                }
            if (a.TryGetProperty("messagesResult", out var mr) && mr.ValueKind == JsonValueKind.Object)
            {
                if (mr.TryGetProperty("ok", out var mrok) && mrok.ValueKind == JsonValueKind.False && requireMessagesOk)
                {
                    Log.Write($"{tag} seq {seq} hotmessages failed: {Short(mr.ToString())} ({ms} ms)");
                    return false;
                }
            }
            restored = a.TryGetProperty("restored", out var rs) && rs.ValueKind == JsonValueKind.Number ? rs.GetInt32() : 0;
            if (a.TryGetProperty("warnings", out var ws) && ws.ValueKind == JsonValueKind.Array)
                foreach (var w in ws.EnumerateArray()) if (w.ValueKind == JsonValueKind.String) warnings.Add(w.GetString());
            if (a.TryGetProperty("lifecycle", out var lc) && lc.ValueKind == JsonValueKind.Array) bridgeLifecycle = lc.Clone();
            if (a.TryGetProperty("clones", out var cl) && cl.ValueKind == JsonValueKind.Array) clones = cl.Clone();
            if (a.TryGetProperty("ms", out var um) && um.TryGetInt64(out var ums)) unityMs = ums;
            return true;
        }
        catch (Exception e) { Log.Write($"{tag} seq {seq} parse error: {e.Message}"); return false; }
    }

    internal sealed record PatchDirectPushPending(Request Req, PatchResult Result, long Fp, bool KeepAuto, long SpecGen);

    bool CanDirectPush(Request req, PatchResult r)
    {
        if (!req.Push || Paths.Base != null || r.Status != "patch") return false;
        if (r.Deferred is { Count: > 0 }) return false;
        if (!TryReadBridgeEndpoint(out _, out int binPort, out int binVer, out _, out _, out bool paused) || paused || binPort <= 0) return false;
        if (binVer >= 2)
        {
            if (r.Patches != null && r.Patches.Any(p => p.DllBytes == null)) return false;
            if (r.NewTypes != null && r.NewTypes.Any(n => n.DllBytes == null)) return false;
            return true;
        }
        if (r.Patches is not { Count: 1 } || r.Patches[0].DllBytes == null) return false;
        if (r.NewTypes is { Count: > 0 } || r.Messages is { Count: > 0 }) return false;
        if (req.Messages && !messagesClean && ctx?.Applied > 0) return false;
        return true;
    }

    // Chạy ngoài khóa gate (Program.cs): đẩy thẳng bản vá qua ULB1 song song với fastAnalyzeTasks, tự vá lại caller tối đa 3 vòng khi Release JIT inline, rồi vào lại rwGate chốt trạng thái.
    public PatchResult CompleteDirectPatch(PatchDirectPushPending p)
    {
        PatchResult curResult = p.Result;
        PatchResult pushed = null;
        long curSpecGen = p.SpecGen;
        try
        {
            pushed = TryPushPatchDirect(p.Req, curResult, out bool inlinedCanRetry, out var inlinedTargets);
            for (int inlineRound = 0; pushed == null && inlinedCanRetry && inlinedTargets is { Count: > 0 } && inlineRound < 3; inlineRound++)
            {
                bool domainOk = false;
                UnderGate(() =>
                {
                    if (ctxKey != p.Req.Domain) return;
                    domainOk = true;
                    RecordInlinedTargets(p.Req.Domain, inlinedTargets);
                    curSpecGen = specGen;
                    BeginRefStatEpoch();
                    curResult = PatchCore(p.Req, ScanSources(), speculative: false);
                    if (curResult.Status == "patch") PrepareChainPatchIds(curResult);
                });
                if (!domainOk || curResult.Status != "patch") break;
                if (!CanDirectPush(p.Req, curResult)) break;
                pushed = TryPushPatchDirect(p.Req, curResult, out inlinedCanRetry, out inlinedTargets);
                if (pushed == null && inlinedCanRetry && inlineRound == 2)
                {
                    curResult = new PatchResult
                    {
                        Status = "fallback",
                        Reason = "method and its callers were inlined by Release JIT across more than 3 levels: needs a full compile",
                        Files = curResult.Files,
                        Timings = curResult.Timings,
                    };
                    break;
                }
            }
            // Thu kết quả phân tích tĩnh (đã chạy song song trong lúc đẩy ULB1 sang Unity)
            FinishPendingAnalyze(curResult);
            if (pushed != null)
            {
                pushed.AnalyzerWarnings = curResult.AnalyzerWarnings;
                pushed.AnalyzeNote = curResult.AnalyzeNote;
                if (curResult.Timings.TryGetValue("analyze", out var anMs)) pushed.Timings["analyze"] = anMs;
            }
        }
        finally
        {
            UnderGate(() =>
            {
                try
                {
                    var r = pushed ?? curResult;
                    if (pushed == null)
                    {
                        FinishPendingAnalyze(r);
                        if (r.Status == "patch") EnsurePatchBase64(r);
                    }
                    if (ctxKey == p.Req.Domain && specGen == curSpecGen)
                    {
                        CommitChainResult(r);
                        if (r.DirectPush) PruneChainState();
                        CommitPatched(r);
                        servedFp = p.Fp;
                        servedSeq = r.Status is "patch" or "applied" ? r.Seq : -1;
                        servedDomain = p.Req.Domain;
                        servedOpts = Opts(p.Req);
                        servedWarnings = r.AnalyzerWarnings;
                        servedAnalyzeNote = r.AnalyzeNote;
                        Watch(p.Req);
                        AfterPatch(p.Req, r, p.KeepAuto);
                    }
                    pushed = r;
                }
                finally
                {
                    EndPush();
                }
            });
        }
        return pushed ?? curResult;
    }

    // Đẩy trực tiếp bản vá qua ULB1 (op=6 cho bridge bin2 đa assembly/NewTypes/Messages, op=2 cho bridge bin1 đơn). Thất bại thì trả null để fallback đường HTTP chuẩn.
    PatchResult TryPushPatchDirect(Request req, PatchResult r, out bool inlinedCanRetry, out List<InlinedTarget> inlinedTargets)
    {
        inlinedCanRetry = false;
        inlinedTargets = null;
        if (!req.Push || Paths.Base != null || r.Status != "patch" || r.Deferred is { Count: > 0 }) return null;
        if (!TryReadBridgeEndpoint(out _, out int binPort, out int binVer, out _, out byte[] tokUtf8, out bool paused) || paused || binPort <= 0) return null;
        bool useBin2 = binVer >= 2;
        if (!useBin2)
        {
            if (r.Patches is not { Count: 1 } || r.Patches[0].DllBytes == null) return null;
            if (r.NewTypes is { Count: > 0 } || r.Messages is { Count: > 0 }) return null;
            if (req.Messages && !messagesClean && ctx?.Applied > 0) return null;
        }
        var sw = Stopwatch.StartNew();
        PrepareChainPatchIds(r);
        bool reenable = !req.NoReenable && Environment.GetEnvironmentVariable("UNITYLAB_REENABLE") != "0";
        int expectedDomain = req.Domain > 0 ? (int)(req.Domain % 1000000) : 0;
        string patchReqId = "hp-" + Guid.NewGuid().ToString("N");
        bool sendMessages = useBin2 && req.Messages && (r.Messages is { Count: > 0 } || !messagesClean || ctx?.Applied > 0);
        byte op;
        byte[] meta, b1, b2;
        if (useBin2)
        {
            if (!BuildBatchPayload(r, sendMessages, reenable, expectedDomain, patchReqId, out meta, out b1, out b2)) return null;
            op = 6;
        }
        else
        {
            var p0 = r.Patches[0];
            meta = JsonSerializer.SerializeToUtf8Bytes(new
            {
                patches = new[] { new { p0.Id, p0.Assembly, p0.Stamp, p0.Methods, p0.Fields } },
                seq = r.Seq, daemon = r.Daemon, ephemeral = r.Ephemeral ? true : (bool?)null, burstBypass = r.BurstBypass ? true : (bool?)null, reenable,
                reqId = patchReqId, domain = expectedDomain > 0 ? expectedDomain : (int?)null,
            }, J.O);
            b1 = p0.DllBytes;
            b2 = p0.PdbBytes;
            op = 2;
        }
        if (!BinaryBridgeClient.TrySend(binPort, tokUtf8, op, meta, b1, b2, out int sc, out string text, out _, out _, receiveTimeoutMs: 60000))
        {
            InvalidateBridgeEndpointCache();
            if (!TryReadBridgeEndpoint(out _, out binPort, out binVer, out _, out tokUtf8, out paused) || paused || binPort <= 0
                || (op == 6 && binVer < 2)
                || !BinaryBridgeClient.TrySend(binPort, tokUtf8, op, meta, b1, b2, out sc, out text, out _, out _, receiveTimeoutMs: 60000))
                return null;
        }
        if (sc == 401 || sc == 423) InvalidateBridgeEndpointCache();
        if (sc < 200 || sc >= 300)
            return null;
        long ms = sw.ElapsedMilliseconds;
        if (!ParseBridgePatchReply(text, r.Seq, ms, "directpush", sendMessages && r.Messages is { Count: > 0 },
            out int patched, out int restored, out var warnings, out var bridgeLifecycle, out var clones, out var unityMs,
            out inlinedCanRetry, out inlinedTargets))
            return null;
        var notes = new List<string>(r.Notes ?? new());
        notes.AddRange(warnings);
        var timings = new Dictionary<string, long>(r.Timings) { ["push"] = ms, ["unityApply"] = unityMs };
        timings["total"] = timings.GetValueOrDefault("total") + ms;
        Log.Write($"directpush seq {r.Seq} pushed {patched} methods {ms} ms [{(op == 6 ? "ULB1v2" : "ULB1")}] (unity {unityMs} ms)");
        return new PatchResult
        {
            Status = "applied", DirectPush = true, Seq = r.Seq, Daemon = r.Daemon,
            Files = r.Files, Methods = r.Methods, Results = r.Results, Lambdas = r.Lambdas,
            NewTypes = SlimNewTypes(r.NewTypes), Messages = r.Messages,
            Notes = notes, Lifecycle = r.Lifecycle, Coroutines = r.Coroutines,
            Patched = patched, Restored = restored, BridgeLifecycle = bridgeLifecycle, Clones = clones,
            AnalyzerWarnings = r.AnalyzerWarnings, AnalyzeNote = r.AnalyzeNote, Timings = timings,
            CommittedSlots = r.CommittedSlots, RevertedSlotAsms = r.RevertedSlotAsms,
            PatchedCommit = r.PatchedCommit, ViewsCommit = r.ViewsCommit, NewGensCommit = r.NewGensCommit,
        };
    }

    internal sealed record EvalRunPending(string Type, byte[] DllBytes, byte[] PdbBytes, string CodeSnippet, int HotCalls, long CompileMs, Stopwatch Sw, int ExpectedDomain);

    // Chạy ngoài khóa gate (Program.cs): đẩy thẳng byte[] DLL+PDB của eval sang Unity qua ULB1 (op = 1) rồi trả nguyên kết quả bridge.
    public object CompleteDirectEval(EvalRunPending p)
    {
        if (TryReadBridgeEndpoint(out _, out int binPort, out _, out _, out byte[] tokUtf8, out bool paused) && !paused && binPort > 0)
        {
            string evalReqId = "ev-" + Guid.NewGuid().ToString("N");
            var meta = JsonSerializer.SerializeToUtf8Bytes(
                string.IsNullOrEmpty(p.CodeSnippet)
                    ? (object)new { type = p.Type, domain = p.ExpectedDomain, reqId = evalReqId }
                    : new { type = p.Type, code = p.CodeSnippet, domain = p.ExpectedDomain, reqId = evalReqId }, J.O);
            bool sent = BinaryBridgeClient.TrySend(binPort, tokUtf8, 1, meta, p.DllBytes, p.PdbBytes, out int sc, out string text, out bool timedOut, out bool wroteOnFresh, receiveTimeoutMs: 180000);
            if (!sent && !timedOut && !wroteOnFresh)
            {
                InvalidateBridgeEndpointCache();
                if (TryReadBridgeEndpoint(out _, out binPort, out _, out _, out tokUtf8, out paused) && !paused && binPort > 0)
                    sent = BinaryBridgeClient.TrySend(binPort, tokUtf8, 1, meta, p.DllBytes, p.PdbBytes, out sc, out text, out timedOut, out wroteOnFresh, receiveTimeoutMs: 180000);
            }
            if (sent)
            {
                if (sc == 401 || sc == 423) InvalidateBridgeEndpointCache();
                if (sc == 409 || sc == 503)
                    return new { status = "stale_domain" };
                if (sc == 200)
                {
                    try
                    {
                        using var doc = JsonDocument.Parse(text);
                        var bridge = doc.RootElement.Clone();
                        return p.HotCalls > 0
                            ? (object)new { status = "ran", bridge, compileMs = p.CompileMs, ms = p.Sw.ElapsedMilliseconds, hotCalls = p.HotCalls }
                            : new { status = "ran", bridge, compileMs = p.CompileMs, ms = p.Sw.ElapsedMilliseconds };
                    }
                    catch (Exception ex)
                    {
                        Log.Swallow("AutoPush.EvalReplyJson", ex);
                        return new { status = "error", error = "eval ran in Unity but returned invalid JSON (not retried to avoid duplicate execution)" };
                    }
                }
                // Chỉ cho phép fallback HTTP với các lỗi từ chối TRƯỚC khi chạy (401 auth, 403 forbidden, 423 paused).
                // Với 504 (đang/đã xếp hàng chạy quá giờ) hoặc 500 (lỗi có thể xảy ra sau khi đã thực thi): KHÔNG fallback để tránh chạy lặp side effect.
                if (sc != 401 && sc != 403 && sc != 423)
                {
                    string errMsg = sc == 504 ? "eval timed out in Unity (not retried to avoid duplicate execution)" : $"eval failed in Unity (HTTP {sc})";
                    try
                    {
                        using var doc = JsonDocument.Parse(text);
                        if (doc.RootElement.TryGetProperty("error", out var ep) && ep.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(ep.GetString()))
                            errMsg = ep.GetString();
                        else if (doc.RootElement.TryGetProperty("message", out var mp) && mp.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(mp.GetString()))
                            errMsg = mp.GetString();
                    }
                    catch (Exception ex) { Log.Swallow("AutoPush.EvalErrorJson", ex); if (!string.IsNullOrWhiteSpace(text)) errMsg = Short(text); }
                    return new { status = "error", error = errMsg };
                }
            }
            else if (timedOut)
            {
                // Request exceeded 180s receive timeout while executing in Unity: never retry blindly to avoid duplicate side effects.
                return new { status = "error", error = "eval timed out while running in Unity (not retried to avoid duplicate execution)" };
            }
            else if (wroteOnFresh)
            {
                // Socket closed abruptly right after writing on a fresh connection (BridgeServer.Stop() cancels & closes sockets on domain reload):
                // signal stale_domain so evalCompile waits for the new domain and compiles cleanly against it.
                InvalidateBridgeEndpointCache();
                return new { status = "stale_domain" };
            }
        }
        string dllB64 = Convert.ToBase64String(p.DllBytes);
        string pdbB64 = p.PdbBytes is { Length: > 0 } ? Convert.ToBase64String(p.PdbBytes) : "";
        return p.HotCalls > 0
            ? (object)new { status = "ok", type = p.Type, dll = dllB64, pdb = pdbB64, ms = p.CompileMs, hotCalls = p.HotCalls }
            : new { status = "ok", type = p.Type, dll = dllB64, pdb = pdbB64, ms = p.CompileMs };
    }

    static string Short(string s) => s.Length > 300 ? s[..300] + "…" : s;

    // Kết nối TCP loopback giữ sẵn (NoDelay=true) nói giao thức nhị phân ULB1 với BridgeServer.cs trong Unity.
    // Tách 2 kênh riêng: evalChannel (op=1, timeout 180s) và patchChannel (op=2, timeout 60s) để eval lâu không chặn push patch/autoapply.
    static class BinaryBridgeClient
    {
        sealed class ConnChannel
        {
            readonly object connLock = new();
            TcpClient pooledClient;
            NetworkStream pooledStream;
            int pooledPort;

            void DropPooled()
            {
                try { pooledStream?.Dispose(); } catch (Exception ex) { Log.Swallow("BinaryBridge.DropStream", ex); }
                try { pooledClient?.Dispose(); } catch (Exception ex) { Log.Swallow("BinaryBridge.DropClient", ex); }
                pooledStream = null;
                pooledClient = null;
                pooledPort = 0;
            }

            NetworkStream EnsureStream(int port, int receiveTimeoutMs, out bool reused)
            {
                if (pooledClient != null && pooledPort == port && pooledClient.Connected && pooledStream != null)
                {
                    pooledClient.ReceiveTimeout = receiveTimeoutMs;
                    reused = true;
                    return pooledStream;
                }
                DropPooled();
                var c = new TcpClient { NoDelay = true, ReceiveTimeout = receiveTimeoutMs, SendTimeout = 30000 };
                c.Connect(IPAddress.Loopback, port);
                pooledClient = c;
                pooledStream = c.GetStream();
                pooledPort = port;
                reused = false;
                return pooledStream;
            }

            public bool Send(int port, byte[] frame, int total, int receiveTimeoutMs, out int statusCode, out string body, out bool timedOut, out bool wroteOnFresh)
            {
                statusCode = 0; body = null; timedOut = false; wroteOnFresh = false;
                lock (connLock)
                {
                    for (int attempt = 0; attempt < 2; attempt++)
                    {
                        bool reused = false;
                        bool wroteFrame = false;
                        try
                        {
                            var s = EnsureStream(port, receiveTimeoutMs, out reused);
                            s.Write(frame, 0, total);
                            s.Flush();
                            wroteFrame = true;
                            var rh = new byte[10];
                            if (!ReadExact(s, rh, 10) || rh[0] != (byte)'U' || rh[1] != (byte)'L' || rh[2] != (byte)'B' || rh[3] != (byte)'1')
                                throw new IOException("invalid ULB1 reply header");
                            statusCode = rh[4] | (rh[5] << 8);
                            int bodyLen = rh[6] | (rh[7] << 8) | (rh[8] << 16) | (rh[9] << 24);
                            if (bodyLen < 0 || bodyLen > 32 * 1024 * 1024) throw new IOException("invalid ULB1 reply length");
                            if (bodyLen == 0) { body = "{}"; return true; }
                            var rbuf = ArrayPool<byte>.Shared.Rent(bodyLen);
                            try
                            {
                                if (!ReadExact(s, rbuf, bodyLen)) throw new IOException("truncated ULB1 reply body");
                                body = Encoding.UTF8.GetString(rbuf, 0, bodyLen);
                                return true;
                            }
                            finally { ArrayPool<byte>.Shared.Return(rbuf); }
                        }
                        catch (Exception ex)
                        {
                            DropPooled();
                            bool isTimeout = ex is IOException ioe && ioe.InnerException is System.Net.Sockets.SocketException se
                                && se.SocketErrorCode == System.Net.Sockets.SocketError.TimedOut;
                            // Only retry a stale reused socket that failed immediately (not a timeout on a live execution).
                            if (reused && !isTimeout && attempt == 0) continue;
                            if (wroteFrame && isTimeout) timedOut = true;
                            else if (wroteFrame && !reused) wroteOnFresh = true;
                            return false;
                        }
                    }
                }
                return false;
            }
        }

        static readonly ConnChannel evalChannel = new();
        static readonly ConnChannel patchChannel = new();

        static void WriteInt32LE(byte[] buf, int off, int val)
        {
            buf[off] = (byte)(val & 0xFF);
            buf[off + 1] = (byte)((val >> 8) & 0xFF);
            buf[off + 2] = (byte)((val >> 16) & 0xFF);
            buf[off + 3] = (byte)((val >> 24) & 0xFF);
        }

        static bool ReadExact(Stream s, byte[] buf, int count)
        {
            int off = 0;
            while (off < count)
            {
                int n = s.Read(buf, off, count - off);
                if (n <= 0) return false;
                off += n;
            }
            return true;
        }

        public static bool TrySend(int port, byte[] tokBytes, byte op, byte[] metaUtf8, byte[] b1, byte[] b2, out int statusCode, out string body, out bool timedOut, out bool wroteOnFresh, int receiveTimeoutMs = 60000)
        {
            statusCode = 0; body = null; timedOut = false; wroteOnFresh = false;
            tokBytes ??= Array.Empty<byte>();
            int metaLen = metaUtf8?.Length ?? 0;
            int b1Len = b1?.Length ?? 0;
            int b2Len = b2?.Length ?? 0;
            int total = 5 + 4 + tokBytes.Length + 4 + metaLen + 4 + b1Len + 4 + b2Len;
            byte[] frame = ArrayPool<byte>.Shared.Rent(total);
            try
            {
                int pos = 0;
                frame[pos++] = (byte)'U'; frame[pos++] = (byte)'L'; frame[pos++] = (byte)'B'; frame[pos++] = (byte)'1';
                frame[pos++] = op;
                WriteInt32LE(frame, pos, tokBytes.Length); pos += 4;
                if (tokBytes.Length > 0) { Buffer.BlockCopy(tokBytes, 0, frame, pos, tokBytes.Length); pos += tokBytes.Length; }
                WriteInt32LE(frame, pos, metaLen); pos += 4;
                if (metaLen > 0) { Buffer.BlockCopy(metaUtf8, 0, frame, pos, metaLen); pos += metaLen; }
                WriteInt32LE(frame, pos, b1Len); pos += 4;
                if (b1Len > 0) { Buffer.BlockCopy(b1, 0, frame, pos, b1Len); pos += b1Len; }
                WriteInt32LE(frame, pos, b2Len); pos += 4;
                if (b2Len > 0) { Buffer.BlockCopy(b2, 0, frame, pos, b2Len); pos += b2Len; }

                var ch = op == 1 ? evalChannel : patchChannel;
                return ch.Send(port, frame, total, receiveTimeoutMs, out statusCode, out body, out timedOut, out wroteOnFresh);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(frame);
            }
        }
    }
}
