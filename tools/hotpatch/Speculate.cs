// Vá trước (đón đầu): agent sửa file ở một lệnh rồi gọi compile ở lệnh sau, giữa hai lệnh là cả một lượt model nghĩ (≥ 1 s) mà máy rảnh.
// Daemon theo dõi file nguồn; có thay đổi thì chạy ngay (SpecLoop) trọn đường vá (kiểm nhanh + dựng bản vá) ngay, giữ kết quả kèm dấu của
// trạng thái nguồn (giờ ghi + cỡ mọi file đã quét). Lệnh patch tới: vẫn quét thư mục (~25 ms), dấu khớp + cùng tùy chọn thì trả kết quả có
// sẵn, khỏi kiểm nhanh / dựng (~250 ms trên large project). Đúng / sai không dựa vào watcher: lỡ sự kiện thì dấu khác, tính lại như cũ.
using System.Diagnostics;

namespace HotPatch;

sealed partial class Patcher
{
    // kết quả đón đầu: dấu nguồn, phiên Unity, tùy chọn của lệnh mà nó thay
    (long fp, long domain, string opts, PatchResult result)? spec;
    long skippedSpecFp;
    long skippedSpecDomain = -1;
    long servedFp;           // dấu nguồn của lần patch vừa trả cho client: đón đầu đúng trạng thái đó là thừa (client đã có kết quả)
    long servedSeq = -1;     // số bản vá của lần đó (-1: không phải bản vá) + phiên / tùy chọn: client báo đã áp đúng nó -> "same"
    long servedDomain;
    string servedOpts;       // tùy chọn (Opts) của lệnh patch vừa trả: "same" chỉ khi lệnh sau cùng tùy chọn
    List<AnalyzerDiag> servedWarnings; // cảnh báo tĩnh của bản vá vừa trả ("same" vẫn giữ để compile --strict bắt được)
    string servedAnalyzeNote;
    bool haveLast;           // đã có lệnh patch thật (biết tùy chọn messages của client)
    bool lastMessages, lastProxies, lastNoPartial; // tùy chọn của lệnh patch thật gần nhất (lượt đón đầu dùng y như vậy)
    string lastAnalyze;
    static string Opts(Request r) => r.Messages + "|" + r.MessageProxies + "|" + r.NoPartial + "|" + NormalizeAnalyze(r.Analyze);
    public Action<Action> Gate;  // Program: chạy dưới khóa chung với lệnh của client
    readonly List<FileSystemWatcher> watchers = new();
    string watchedKey;
    string watchedClient = "";
    long watchGen;           // tăng mỗi khi bật lại bộ watcher (ScanCache: lượt quét đủ phải ứng với đúng thế hệ này, tránh lệch đồng hồ)
    long lastEventTicks, pendingSince;
    Thread specThread;

    long Fingerprint(SourceScan scan)
    {
        // O(1) gia tăng từ SourceScan.InfoHash (cập nhật ngay trong AddOrUpdate / RemoveFile)
        long h = unchecked(scan.Info.Count + scan.InfoHash);
        // cấu hình biên dịch ngoài các thư mục quét (Packages/manifest.json, ProjectSettings.asset: define, tham số trình biên dịch): không có
        // trong lượt quét, watcher cũng không theo dõi. Thiếu thì "same" / kết quả đón đầu / "applied" bỏ qua ConfigChanged khi chỉ đổi define
        if (ctx != null)
        {
            string m = Path.Combine(ctx.Project, "Packages", "manifest.json");
            var mi = new FileInfo(m);
            h = unchecked(h + (mi.Exists ? SourceScan.EntryHash(m, mi.LastWriteTimeUtc, mi.Length) : SourceScan.EntryHash(m, DateTime.MinValue, -1)));
            string p = Path.Combine(ctx.Project, "ProjectSettings", "ProjectSettings.asset");
            var pi = new FileInfo(p);
            h = unchecked(h + (pi.Exists ? SourceScan.EntryHash(p, pi.LastWriteTimeUtc, pi.Length) : SourceScan.EntryHash(p, DateTime.MinValue, -1)));
        }
        return h;
    }

    // đầu Patch: kết quả đón đầu còn đúng (cùng nguồn, cùng phiên, cùng tùy chọn) -> trả luôn
    PatchResult FromSpeculation(Request req, SourceScan scan, long? precomputedFp = null)
    {
        var s = spec;
        spec = null;
        if (s == null || req.Ctx != null || req.Force || s.Value.domain != req.Domain || s.Value.opts != Opts(req)) return null;
        if ((precomputedFp ?? Fingerprint(scan)) != s.Value.fp) return null;
        var r = s.Value.result;
        r.Timings["speculated"] = r.Timings.GetValueOrDefault("total");
        r.Timings["fs"] = scan.Ms;
        r.Timings["total"] = scan.Ms;
        Stats.Record(r);
        return r;
    }

    // mốc / ctx đổi: kết quả đón đầu và "same" đều tính theo trạng thái cũ
    // tự áp cũng thôi (bật lại ở lệnh /patch tự áp sau, với phiên mới)
    void ForgetSpeculation() { spec = null; skippedSpecDomain = -1; servedSeq = -1; servedDomain = -1; servedWarnings = null; servedAnalyzeNote = null; daemonApplied = null; autoOn = false; Interlocked.Increment(ref specGen); }

    // Đánh thức lại SpecLoop sau khi mốc / ctx của domain mới vừa sẵn sàng (AutoWarm / Snapshot nền): file được sửa ngay khi compile trả về
    // có thể đã chạy lượt đón đầu trên domain cũ rồi bị ForgetSpeculation xóa mất.
    void WakeSpeculation()
    {
        if (specThread == null || !haveLast) return;
        long now = DateTime.UtcNow.Ticks;
        Interlocked.Exchange(ref lastEventTicks, now);
        Interlocked.CompareExchange(ref pendingSince, now, 0);
        specSignal.Set();
    }

    // gọi sau mỗi lệnh patch thật: bật theo dõi các thư mục nguồn của phiên này
    void Watch(Request req)
    {
        haveLast = true;
        lastMessages = req.Messages;
        lastProxies = req.MessageProxies;
        lastNoPartial = req.NoPartial;
        lastAnalyze = req.Analyze;
        EnsureWatchers();
    }

    void EnsureWatchers()
    {
        if (Gate == null || ctx == null) return;
        var all = SourceRoots();
        string key = string.Join("|", all); // cùng khóa với ScanCache (cả thư mục gốc chưa có trên đĩa)
        string clientKey = !string.IsNullOrEmpty(Paths.ClientProject) ? Paths.Norm(Paths.ClientProject).TrimEnd('/') : "";
        if (key == watchedKey && string.Equals(clientKey, watchedClient, StringComparison.OrdinalIgnoreCase)) return;
        foreach (var w in watchers) w.Dispose();
        watchers.Clear();
        watchedKey = key;
        watchedClient = clientKey;
        ScanInvalidate();
        Interlocked.Increment(ref watchGen);
        bool ok = true;
        var watchDirs = new List<string>(all);
        // Nếu client làm việc qua junction (ClientProject != ctx.Project), theo dõi thêm Assets phía junction vì ReadDirectoryChangesW
        // trên thư mục thật có thể không phát sự kiện khi file được ghi qua đường dẫn junction
        if (!string.IsNullOrEmpty(clientKey) && !string.Equals(clientKey, Paths.Norm(ctx.Project).TrimEnd('/'), StringComparison.OrdinalIgnoreCase))
        {
            watchDirs.Add(Paths.Norm(Path.Combine(Paths.ClientProject, "Assets")));
        }
        foreach (var root in watchDirs.Distinct(StringComparer.OrdinalIgnoreCase).Where(Directory.Exists))
        {
            try
            {
                var w = new FileSystemWatcher(root) { IncludeSubdirectories = true, NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size, InternalBufferSize = 64 * 1024 };
                FileSystemEventHandler on = (_, e) => Touched(e.FullPath);
                w.Changed += on; w.Created += on; w.Deleted += on;
                w.Renamed += (_, e) => { Touched(e.FullPath); Touched(e.OldFullPath); };
                // tràn bộ đệm: không biết đã đổi gì, lệnh sau tính lại / quét đủ. Luồng của watcher: chỉ đặt cờ (ForgetSpeculation chạy dưới khóa chung)
                w.Error += (_, _) => { watcherError = true; ScanInvalidate(); };
                w.EnableRaisingEvents = true;
                watchers.Add(w);
                // thư mục thêm / xóa / đổi tên: Windows không báo từng file bên trong -> lượt quét giữ lại không còn đúng
                var d = new FileSystemWatcher(root) { IncludeSubdirectories = true, NotifyFilter = NotifyFilters.DirectoryName };
                FileSystemEventHandler dir = (_, e) => { ScanInvalidate(); Touched(e.FullPath + "/.cs"); };
                d.Created += dir; d.Deleted += dir; d.Renamed += (_, e) => dir(null, e);
                d.Error += (_, _) => ScanInvalidate();
                d.EnableRaisingEvents = true;
                watchers.Add(d);
            }
            catch (Exception e) { ok = false; Log.Write("watch " + root + ": " + e.Message); }
        }
        if (!ok) { foreach (var w in watchers) w.Dispose(); watchers.Clear(); watchedKey = null; watchedClient = null; } // thiếu một thư mục: đặt lại khóa để lần sau thử theo dõi lại
        if (specThread == null)
        {
            specThread = new Thread(SpecLoop) { IsBackground = true, Name = "speculate" };
            specThread.Start();
        }
    }

    void Touched(string path)
    {
        var ext = Path.GetExtension(path);
        if (ext.Equals(".dll", StringComparison.OrdinalIgnoreCase))
        {
            InvalidateRefStats(Paths.ToProject(path));
            return;
        }
        if (!(ext.Equals(".cs", StringComparison.OrdinalIgnoreCase) || ext.Equals(".asmdef", StringComparison.OrdinalIgnoreCase)
              || ext.Equals(".asmref", StringComparison.OrdinalIgnoreCase) || ext.Equals(".rsp", StringComparison.OrdinalIgnoreCase))) return;
        ScanTouched(Paths.ToProject(path));
        long now = DateTime.UtcNow.Ticks;
        Interlocked.Exchange(ref lastEventTicks, now);
        Interlocked.CompareExchange(ref pendingSince, now, 0);
        specSignal.Set();
    }

    public static int ClientWaiting;
    readonly AutoResetEvent specSignal = new(false);

    void SpecLoop()
    {
        // Bắt đầu ngay khi watcher báo (đánh thức bằng sự kiện, không hỏi theo nhịp): trước đây chờ yên 40 ms và hỏi mỗi 15 ms (Sleep trên
        // Windows ~15,6 ms một nhịp), nên lượt đón đầu luôn tới sau lệnh patch của client tự áp (~3 ms sau khi ghi). Giờ lượt đón đầu chạy
        // song song với lúc client phát hiện file đổi + gọi daemon: lệnh tới giữa chừng thì chờ khóa rồi dùng luôn kết quả. Đọc trúng file
        // đang ghi dở thì dấu nguồn đổi tiếp, lệnh sau tính lại (đúng nhưng thừa).
        // File đổi liên tục (công cụ ghi lại hàng loạt file, git checkout từng commit, replay) thì lượt nào cũng bị file đổi tiếp làm hỏng
        // giữa chừng: chờ yên 5 ms rồi gấp đôi mỗi lần như vậy (tới 2 s); một lượt không bị đổi giữa chừng thì về 0. Đo trên large project
        // lúc replay ghi lại file: trước khi có lùi dần ~8 lượt mỗi giây × ~100 ms, chiếm trọn một nhân và khóa chung với lệnh của client.
        int quietMs = 0;
        while (true)
        {
            long since = Interlocked.Read(ref pendingSince);
            if (since == 0)
            {
                specSignal.WaitOne(1000);
                // rảnh: thỉnh thoảng quét đủ để đối chiếu lượt quét giữ lại (ScanCache.cs) và tự hết hạn trace nếu quá giờ
                if (Interlocked.Read(ref pendingSince) == 0 && Volatile.Read(ref Busy) == 0)
                {
                    try { VerifyScan(); } catch (Exception e) { Log.Write("verify scan: " + e.Message); }
                    var tr = activeTrace;
                    if (tr != null && DateTime.UtcNow >= tr.ExpiresUtc)
                    {
                        try
                        {
                            Interlocked.Increment(ref Busy);
                            Gate(() => { if (ExpireTraceIfNeeded()) Speculate(traceExpired: true); });
                            RunPendingPush();
                        }
                        catch (Exception e) { Log.Write("trace expire idle: " + e.Message); }
                        finally { Interlocked.Decrement(ref Busy); }
                    }
                }
                continue;
            }
            // yên đủ lâu (tối thiểu 80 ms để gom chuỗi ghi nhiều file của AI agent, lùi dần khi file đổi liên tục)
            int effQuiet = Math.Max(quietMs, 80);
            long elapsedMs = Math.Max(0L, (DateTime.UtcNow.Ticks - Interlocked.Read(ref lastEventTicks)) / TimeSpan.TicksPerMillisecond);
            long waitMs = Math.Clamp(effQuiet - elapsedMs, 0L, effQuiet);
            if (waitMs > 0) { specSignal.WaitOne((int)waitMs); continue; }
            if (Volatile.Read(ref ClientWaiting) > 0)
            {
                specSignal.WaitOne(15);
                continue;
            }
            Interlocked.Exchange(ref pendingSince, 0);
            long started = DateTime.UtcNow.Ticks;
            bool preempted = false;
            try
            {
                Interlocked.Increment(ref Busy);
                Gate(() => preempted = Speculate());
                if (!preempted) RunPendingPush(); // daemon tự áp: đẩy ngoài khóa chung, lệnh /patch của client tới thì chờ đẩy xong (AutoPush.cs)
            }
            catch (Exception e) { Log.Write("speculate: " + e.Message); }
            finally { Interlocked.Decrement(ref Busy); }
            if (preempted)
            {
                // Có lệnh client thật đang chờ khóa: nhường ngay, sau đó xếp lại lịch đón đầu khi rảnh
                long now = DateTime.UtcNow.Ticks;
                Interlocked.CompareExchange(ref pendingSince, now, 0);
                specSignal.Set();
                continue;
            }
            quietMs = Interlocked.Read(ref lastEventTicks) > started ? Math.Clamp(quietMs == 0 ? 150 : quietMs * 2, 150, 2000) : 0;
        }
    }

    // chạy trọn đường vá như một lệnh patch của client (cùng phiên, cùng tùy chọn messages, không force), giữ kết quả.
    // Trả true nếu bị nhường giữa chừng vì có lệnh thật của client (ClientWaiting > 0).
    bool Speculate(bool traceExpired = false)
    {
        ApplyPendingRecord();
        ApplyWatcherError();
        if (ctx == null) return false;
        BeginRefStatEpoch();
        bool expired = traceExpired || ExpireTraceIfNeeded();
        if (!haveLast && !expired) return false;
        var sw = Stopwatch.StartNew();
        var req = new Request { Domain = ctxKey, Messages = lastMessages, MessageProxies = lastProxies, NoPartial = lastNoPartial, Analyze = lastAnalyze };
        var scan = ScanSources();
        long fp = Fingerprint(scan);
        if (!expired && fp == servedFp && req.Domain == servedDomain) return false; // lệnh patch vừa tính đúng trạng thái này (client gọi ngay sau khi ghi, trước lúc đón đầu)
        // đã đón đầu đúng trạng thái này (một lượt ghi phát hai sự kiện: cắt file + ghi): khỏi tính lại, không chen trước lệnh của client
        if (!expired && spec is { } s && s.fp == fp && s.domain == req.Domain && s.opts == Opts(req)) return false;
        if (!expired && skippedSpecDomain == req.Domain && skippedSpecFp == fp) return false;
        var r = PatchCore(req, scan, speculative: true);
        if (r.Status == "preempted")
        {
            Log.Write($"speculate preempted {sw.ElapsedMilliseconds} ms ({r.Files?.Count ?? 0} files)");
            return true;
        }
        // Đã bỏ qua QuickCheck vì quá MaxFiles: không lưu vào spec để lệnh compile thật vẫn chạy QuickCheck đầy đủ, nhưng ghi nhớ fp để không lặp
        if (r.Status == "fallback" && r.CheckNote != null && r.CheckNote.StartsWith("skipped speculative", StringComparison.Ordinal))
        {
            skippedSpecFp = fp;
            skippedSpecDomain = req.Domain;
            Log.Write($"speculate skipped {sw.ElapsedMilliseconds} ms ({r.Files?.Count ?? 0} files)");
            return false;
        }
        skippedSpecDomain = -1;
        spec = (fp, req.Domain, Opts(req), r);
        Log.Write($"speculate {r.Status} {sw.ElapsedMilliseconds} ms ({r.Files?.Count ?? 0} files)");
        MaybeSchedulePush(fp, req, r, allowEmpty: expired);
        return false;
    }
}
