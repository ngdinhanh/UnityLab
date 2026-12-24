// Điều phối một lần vá: tìm file đổi so với mốc -> so cú pháp -> sinh class phụ -> biên dịch -> tìm token hàm gốc.
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Emit;
using Microsoft.CodeAnalysis.Text;

namespace HotPatch;

sealed partial class Patcher
{
    readonly Baselines baselines = new();
    volatile Ctx ctx;
    long ctxKey = -1;      // khóa phiên Unity (pid + domain) của ctx đang giữ
    internal int InitialUnityPid; // PID Unity truyền qua --unity-pid hoặc đọc từ bridge.json trước khi có ctx đầu tiên
    // PID của Unity đang làm việc với daemon (khóa phiên = pid * 1000000 + domain); 0: chưa biết
    public int UnityPid => ctxKey > 0 ? (int)(ctxKey / 1000000) : InitialUnityPid;
    long seq;
    // tham chiếu dùng lại giữa các lần (Roslyn giữ sẵn symbol của chúng): biên dịch ~30 ms thay vì ~200 ms
    readonly LruCache<string, (DateTime time, MetadataReference reference)> refs = new(512, StringComparer.OrdinalIgnoreCase);
    readonly LruCache<(string path, string alias), (MetadataReference baseRef, MetadataReference aliased)> aliasedRefs = new(128);
    static readonly System.Runtime.CompilerServices.ConditionalWeakTable<MetadataReference, string> refPaths = new(); // tham chiếu -> file (Ref không gắn FilePath)
    static readonly System.Runtime.CompilerServices.ConditionalWeakTable<SyntaxTree, string> treeTextCache = new();
    internal static string TreeText(SyntaxTree t) => t == null ? "" : treeTextCache.GetValue(t, static st => st.GetText().ToString());
    static string PathOf(MetadataReference r) => r != null && refPaths.TryGetValue(r, out var p) ? p : (r as PortableExecutableReference)?.FilePath;
    readonly Dictionary<string, CSharpCompilation> templates = new();
    readonly System.Runtime.CompilerServices.ConditionalWeakTable<CSharpCompilation, Dictionary<string, CSharpCompilation>> emitTemplates = new();
    // giữ lại bản biên dịch self gần nhất cho mỗi assembly để chỉ ReplaceSyntaxTree file vừa sửa thay vì dựng lại toàn bộ cây
    readonly Dictionary<string, (CSharpCompilation tmpl, CSharpCompilation comp, Dictionary<string, SyntaxTree> trees)> lastSelfByAsm = new(StringComparer.OrdinalIgnoreCase);
    // assembly đang có bản vá (đã gửi Unity) và stamp lúc đó
    readonly Dictionary<string, string> patched = new();
    const int MaxFiles = 25;      // quá số file đổi này trong một lần: coi như đổi nhánh / kéo code, biên dịch đủ
    string configDirty;           // lần vá này: file cấu hình biên dịch khác lúc biên dịch đủ gần nhất (null: không)
    bool release;                 // lần vá này: Editor ở Release (không Force)
    HashSet<string> called;       // hàm được gọi thẳng trong IL của game (tính khi cần, lần vá này)

    void ApplyClientProject(Request req)
    {
        if (string.IsNullOrEmpty(req?.ClientProject)) return;
        string full = Path.GetFullPath(req.ClientProject);
        string norm = Paths.Norm(full).TrimEnd('/');
        if (!string.Equals(norm, watchedClient, StringComparison.OrdinalIgnoreCase)) ScanInvalidate();
        Paths.ClientProject = full;
    }

    public PatchResult Patch(Request req)
    {
        var res = PatchForServer(req);
        return res is PatchDirectPushPending pend ? CompleteDirectPatch(pend) : (PatchResult)res;
    }

    internal object PatchForServer(Request req)
    {
        WaitPush(); // daemon đang tự đẩy bản vá (AutoPush.cs): chờ xong rồi mới quyết, kẻo client áp trùng
        BeginRefStatEpoch();
        ApplyClientProject(req);
        if (activeTrace != null && req.Domain > 0 && activeTrace.Domain != req.Domain) ClearTraceOnDomainChange();
        if (req.Ctx != null) { SetCtx(req.Ctx); ctxKey = req.Domain; }
        if (ctx == null || ctxKey != req.Domain) return new PatchResult { Status = "needctx" };
        if (req.Inlined is { Count: > 0 }) RecordInlinedTargets(req.Domain, req.Inlined);
        bool traceExpired = ExpireTraceIfNeeded();
        bool keepAuto = traceExpired && autoOn && autoDomain == req.Domain;
        if (req.Touched != null)
        {
            string baseRoot = !string.IsNullOrEmpty(Paths.ClientProject) ? Paths.ClientProject : Paths.Project;
            foreach (var t in req.Touched)
                if (!string.IsNullOrEmpty(t) && Kind(t) != null)
                {
                    string abs = Path.IsPathRooted(t) ? Path.GetFullPath(t) : Path.GetFullPath(Path.Combine(baseRoot, t));
                    ScanTouched(Paths.ToProject(abs));
                }
        }
        var scan = ScanSources();
        long fp = Fingerprint(scan);
        if (!req.Force && req.AppliedSeq is long aseq && req.AppliedDaemon == daemonId && aseq == servedSeq && fp == servedFp
            && req.Domain == servedDomain && Opts(req) == servedOpts && servedAnalyzeNote == null)
        {
            Watch(req);
            AfterPatch(req, null, keepAuto);
            return new PatchResult
            {
                Status = "same", Seq = aseq, Daemon = daemonId,
                AnalyzerWarnings = servedWarnings, AnalyzeNote = servedAnalyzeNote,
                Timings = { ["fs"] = scan.Ms, ["total"] = scan.Ms },
            };
        }
        if (FromDaemonApplied(req, fp, scan) is { } applied)
        {
            Watch(req);
            AfterPatch(req, applied, keepAuto);
            return applied;
        }
        var r = FromSpeculation(req, scan, fp) ?? PatchCore(req, scan, speculative: false);
        if (CanDirectPush(req, r))
        {
            PrepareChainPatchIds(r);
            BeginPush();
            return new PatchDirectPushPending(req, r, fp, keepAuto, specGen);
        }
        FinishPendingAnalyze(r);
        EnsurePatchBase64(r);
        CommitChainResult(r);
        if (r.DirectPush) PruneChainState();
        CommitPatched(r);
        servedFp = fp;
        servedSeq = r.Status is "patch" or "applied" ? r.Seq : -1;
        servedDomain = req.Domain;
        servedOpts = Opts(req);
        servedWarnings = r.AnalyzerWarnings;
        servedAnalyzeNote = r.AnalyzeNote;
        Watch(req);
        AfterPatch(req, r, keepAuto);
        return r;
    }

    // một lượt vá. probe: lượt thử áp một phần trên bản lai (Partial.cs): lỗi kiểm nhanh thành thủ phạm tiếp theo, không kiểm lại khi phải
    // biên dịch đủ. failed: thay đổi không vá được (kèm thủ phạm nếu tách riêng được)
    PatchResult PatchOnce(Request req, SourceScan scanIn, bool speculative, bool probe, out UnsupportedException failed)
    {
        failed = null;
        var r = new PatchResult();
        var sw = Stopwatch.StartNew();
        SourceScan scan = null;
        configDirty = null;
        bool analyzed = false;
        bool overMaxFiles = false;
        patchTextCache = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (!ctx.Supported) throw new UnsupportedException("hot reload does not work in this Editor: " + ctx.UnsupportedReason);
            if (ctx.SgHotReload) throw new UnsupportedException("the game uses the Hot Reload package (Singularity Group); leaving patching to it");
            // Release: chỉ vá hàm chắc chắn không bị JIT chép vào chỗ gọi (InlineScan); Force: vá cả hàm ngắn
            release = ctx.CodeOptimization == "Release" && !req.Force;
            messageLevel = req.MessageProxies ? 2 : req.Messages ? 1 : 0;
            called = null;
            scan = scanIn;
            r.Timings["fs"] = scan.Ms;
            // cấu hình biên dịch đổi, hoặc file .cs mới Unity chưa biết (kiểu mới cần Unity biên dịch đủ)
            var (cfgWhy, isConfig) = ConfigChanged(scan);
            r.Timings["config"] = sw.ElapsedMilliseconds;
            if (isConfig) configDirty = cfgWhy;
            if (cfgWhy != null && isConfig) throw new UnsupportedException($"compile config changed ({cfgWhy}) since the last compile: needs a full compile");
            // file .cs mới (Unity chưa biết): thử chạy kiểu mới trong assembly phụ (NewTypes.cs), không được thì biên dịch đủ như trước
            bool hasNew = cfgWhy != null;
            var changedByAsm = new List<(AsmInfo asm, AsmBaseline b, List<string> files)>();
            var baselinesByAsm = new Dictionary<string, AsmBaseline>(StringComparer.OrdinalIgnoreCase);
            long baseMs = 0;
            foreach (var a in ctx.Assemblies)
            {
                if (!Editable(a)) continue;
                long t0 = sw.ElapsedMilliseconds;
                var b = baselines.Get(a, false, out var why);
                baseMs += sw.ElapsedMilliseconds - t0;
                if (b == null)
                {
                    Log.Write($"patch domain={req.Domain} ctxGiven={req.Ctx != null} {a.Name}@{a.Stamp} dll={File.GetLastWriteTimeUtc(a.Output).Ticks} baseline: {baselines.Describe(a)} -> {why}");
                    throw new UnsupportedException(why);
                }
                baselinesByAsm[a.Name] = b;
                var files = Changed(a, b, scan);
                if (files.Count > 0) changedByAsm.Add((a, b, files));
            }
            r.Timings["scan"] = sw.ElapsedMilliseconds;
            r.Timings["baselines"] = baseMs;
            r.Timings["compared"] = Interlocked.Exchange(ref comparedFiles, 0);
            PruneChainState();
            // bản vá cũ thuộc DLL đã biên dịch lại thì Unity đã tự bỏ
            foreach (var k in patched.Where(kv => ctx.Assemblies.FirstOrDefault(a => a.Name == kv.Key)?.Stamp != kv.Value).Select(kv => kv.Key).ToList())
            {
                patched.Remove(k);
                patchImages.Remove(k);
            }
            if (changedByAsm.Count == 0 && !hasNew && activeTrace == null)
            {
                if (probe) { r.Status = "nochange"; return r; }
                r.NeedsReload = true;
                if ((ctx.Applied > 0 || patched.Count > 0 || HasSavedPatchesOnDisk()) && NeedsChainHealthOnRevert())
                    CheckChainStateHealthy("reverting hot-patched code");
                var revertPatches = new List<AsmPatch>();
                foreach (var a in ctx.Assemblies.Where(Editable))
                {
                    var prevActive = GetActiveSlots(a);
                    if (prevActive.Count == 0) continue;
                    var prevEscaped = prevActive.Where(s => s.Escaped).ToList();
                    List<StoredSlot> kept;
                    if (prevEscaped.Count > 0)
                    {
                        var revPatch = BuildRevertAdapterPatch(a, prevEscaped, out kept);
                        if (revPatch != null) revertPatches.Add(revPatch);
                    }
                    else kept = GetRevertAdapters(a);
                    (r.RevertedSlotAsms ??= new()).Add((AsmStampKey(a), kept));
                }
                r.NeedsReload = false;
                // Unity còn giữ bản vá (ctx.Applied: kể cả bản vá do daemon trước gửi, vd. daemon vừa khởi động lại) mà mã nguồn đã về
                // đúng mốc: gửi trạng thái rỗng (kèm adapter cho slot cũ nếu có) để Unity trả mã gốc, không thì code cũ đã vá chạy mãi
                r.Status = patched.Count > 0 || ctx.Applied > 0 || revertPatches.Count > 0 || r.RevertedSlotAsms is { Count: > 0 } ? "patch" : "nochange";
                if (r.Status == "patch") Number(r);
                r.Patches = revertPatches;
                // ghi nhận khi kết quả được giao (CommitPatched): lượt đón đầu bị bỏ thì lần sau vẫn biết Unity còn bản vá cần trả về
                r.PatchedCommit = (revertPatches.ToDictionary(p => p.Assembly, p => p.Stamp), new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase));
                r.ViewsCommit = new Dictionary<string, PatchView>(StringComparer.OrdinalIgnoreCase);
                r.NewGensCommit = new Dictionary<string, NewGen>(StringComparer.OrdinalIgnoreCase);
                return r;
            }
            // nhiều file đổi cùng lúc: không phải người / AI sửa tay mà là đổi nhánh git, kéo code, công cụ sinh mã -> biên dịch đủ cho chắc
            r.Files = changedByAsm.SelectMany(x => x.files).Select(Paths.Rel).ToList();
            int changedFiles = r.Files.Count;
            if (changedFiles > MaxFiles)
            {
                overMaxFiles = true;
                throw new UnsupportedException($"{changedFiles} files changed at once (git branch switch / pull?), more than {MaxFiles}: needs a full compile");
            }
            r.Methods = new List<string>();
            r.Patches = new List<AsmPatch>();
            var errors = new List<string>();
            // Chỉ sửa thân hàm / accessor / property => (khai báo mọi file đổi y nguyên so với mốc): lỗi chỉ có thể nằm trong thân vừa sửa,
            // mà biên dịch bản vá kiểm đủ ngữ nghĩa của chúng (quyền truy cập: BodyRewriter.CheckAccess chặn -> biên dịch đủ). Dựng bản vá
            // luôn, khỏi kiểm nhanh cả assembly (~100–190 ms trên large project); dựng hỏng / cần biên dịch đủ thì đi đường cũ (kiểm nhanh
            // trước, báo lỗi chính xác như trước).
            if (!hasNew && changedByAsm.All(x => x.files.All(f => BodyOnly(x.asm, x.b, f))))
            {
                if (Rest(fast: true))
                {
                    r.CheckNote = "skipped the assembly-wide quick check: only method bodies changed (the patch compile checked them)";
                    r.Timings["bodyonly"] = 1;
                    return r;
                }
                // làm lại từ đầu theo đường cũ (bỏ mọi thứ lượt nhanh đã ghi vào kết quả)
                r.Methods = new List<string>(); r.Patches = new List<AsmPatch>(); r.NewTypes = null; r.Notes = null;
                r.Lifecycle = null; r.Coroutines = null; r.Messages = null; r.Status = null; r.Errors = null;
                r.AnalyzerWarnings = null; r.AnalyzeNote = null;
                r.Lambdas = null; r.CommittedSlots = null; r.RevertedSlotAsms = null;
                r.PatchedCommit = null; r.ViewsCommit = null; r.NewGensCommit = null;
                r.Ephemeral = false; r.NeedsReload = false;
                errors.Clear();
            }
            // lỗi ngữ nghĩa trong file đổi (kiểu không có, gán readonly, đụng private của class khác, chuyển kiểu ngầm sai...): bản vá có
            // thể vẫn biên dịch được (viết lại / IgnoreAccessibility che lỗi) trong khi Unity sẽ báo lỗi -> kiểm như Unity trước khi vá
            var semantic = QuickCheck(r.Timings, out var qcNote, scan, preemptOnClient: speculative);
            if (quickCheckPreempted)
            {
                r.Status = "preempted";
                r.Patches = null;
                return r;
            }
            // kiểm nhanh tự lỗi: các bước sau (SymbolMismatch, AddedMemberRebinds, RemovedMethods...) cũng dựa vào nó -> không vá mù
            if (quickCheckCrashed)
            {
                // lý do đi vào kết quả compile (lý do biên dịch đủ); ghi thêm vào log daemon: lỗi lặp lại (generator, bug bộ kiểm) là mất vá nóng
                // cho mọi lần sửa ngoài đường chỉ-sửa-thân, cần thấy được khi soát hotpatch.log
                Log.Write("quick check crashed, full compile instead: " + qcNote);
                throw new UnsupportedException($"{qcNote}: the patch could not be checked against the C# rules Unity uses, needs a full compile");
            }
            if (semantic.Count > 0 && probe)
            {
                // bản lai không biên dịch được: phần đã sửa dùng thành viên vừa trả về bản cũ -> trả nó về luôn
                var culprits = lastCheckErrors.Select(CulpritOf).Where(c => c != null).GroupBy(c => c.Key).Select(g => g.First()).ToList();
                throw new UnsupportedException("depends on a change that needs a full compile: " + semantic[0], culprits.FirstOrDefault()) { More = culprits.Skip(1).ToList() };
            }
            if (semantic.Count > 0)
            {
                r.Status = "errors";
                r.Errors = semantic;
                r.Checked = true;
                r.Patches = null;
                return r;
            }
            r.CheckNote = qcNote;
            if (!probe) { AnalyzeFromQuickCheck(req.Analyze, r, preemptOnClient: speculative); analyzed = true; }
            Rest(fast: false);

            // phần sau kiểm nhanh: kiểu mới, Burst, dựng bản vá từng assembly. fast: lượt chỉ-sửa-thân chưa kiểm nhanh -> cần biên dịch đủ /
            // dựng hỏng thì trả false (đường cũ làm lại); lỗi cú pháp vẫn trả ngay (chắc chắn đúng)
            bool Rest(bool fast)
            {
                try
                {
                    var fastAnalyzeTasks = fast && !probe && NormalizeAnalyze(req.Analyze) != "none"
                        ? new List<Task<(List<AnalyzerDiag> warnings, string note, long ms)>>()
                        : null;
                    var stagedViews = new Dictionary<string, PatchView>(StringComparer.OrdinalIgnoreCase);
                    var stagedNewGens = newGensKey == ctxKey
                        ? new Dictionary<string, NewGen>(newGens, StringComparer.OrdinalIgnoreCase)
                        : new Dictionary<string, NewGen>(StringComparer.OrdinalIgnoreCase);
                    activeNewGens = stagedNewGens;
                    try
                    {
                    // kiểu mới cấp cao nhất thêm vào file CŨ: tách khai báo sang assembly kiểu mới như file mới
                    // (lượt fast đã kiểm Shape == mốc: chắc chắn không thêm kiểu cấp cao nhất mới)
                    var extra = fast ? new Dictionary<string, List<(string path, string text)>>(StringComparer.OrdinalIgnoreCase) : AddedTypesInChangedFiles(changedByAsm);
                    var partialNewByAsm = hasNew && !fast ? FindNewPartialFiles(scan) : null;
                    r.Timings["addedtypes"] = sw.ElapsedMilliseconds;
                    if (hasNew || extra.Count > 0)
                    {
                        if (fast) return false;
                        var gens = PrepareNewTypes(scan, hasNew ? cfgWhy : null, extra, r, errors, stagedNewGens, partialNewByAsm);
                        if (errors.Count > 0)
                        {
                            r.Status = "errors";
                            r.Errors = errors;
                            r.Patches = null;
                            return true;
                        }
                        r.NewTypes = gens.Count > 0 ? gens.Select(ToWire).ToList() : null;
                        foreach (var g in gens) { r.Methods.AddRange(g.Types.Select(t => "+ type " + t)); r.Files.AddRange(g.Files); }
                    }
                    else
                    {
                        stagedNewGens.Clear();
                    }
                    if (partialNewByAsm is { Count: > 0 })
                        foreach (var pnf in partialNewByAsm.Values.SelectMany(x => x))
                        {
                            var relPnf = Paths.Rel(pnf);
                            if (!r.Files.Contains(relPnf)) r.Files.Add(relPnf);
                        }
                    // hàm Burst dịch tới (job, [BurstCompile] và cây gọi của chúng) trong mọi assembly của game
                    var burst = BurstScan.Reachable(ctx.Assemblies.Where(Editable).Select(a => (a.Output, a.Stamp)));
                    r.Timings["burst"] = sw.ElapsedMilliseconds;
                    // class generic có T tự do (GenericInst): ảnh bản vá vừa emit của từng assembly + kiểu cần kiểm lại sau khi mọi assembly emit xong
                    var pendingImages = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
                    var genericChecks = new Dictionary<string, HashSet<string>>();
                    var activeNames = changedByAsm.Select(x => x.asm.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
                    var editedMap = changedByAsm.ToDictionary(x => x.asm.Name, x => x, StringComparer.OrdinalIgnoreCase);
                    var crossForce = new Dictionary<string, Dictionary<string, HashSet<TextSpan>>>(StringComparer.OrdinalIgnoreCase);
                    var crossPatches = new Dictionary<string, CrossPatch>(StringComparer.OrdinalIgnoreCase);
                    var builtReal = new Dictionary<string, CSharpCompilation>(StringComparer.OrdinalIgnoreCase);
                    if (!fast)
                        lock (checkLock)
                            foreach (var a in ctx.Assemblies.Where(Editable))
                                if (!string.IsNullOrEmpty(a.Output) && checks.TryGetValue(a.Name, out var st) && st.Last != null)
                                    builtReal[a.Output] = st.Last;
                    var crossOverrides = !fast && !probe ? CollectCrossOverrides(changedByAsm, builtReal, crossForce, scan) : null;
                    HashSet<(string asm, int token)> inlineSkipCheck = null;
                    if (release && inlinedDomain == req.Domain && knownInlined.Count > 0)
                    {
                        if (fast) return false;
                        inlineSkipCheck = new HashSet<(string asm, int token)>();
                        ResolveInlinedCallersForPatch(editedMap, crossForce, inlineSkipCheck, r, scan);
                    }
                    foreach (var asm in OrderByDeps(ctx.Assemblies.Where(Editable)))
                    {
                        bool hasEdits = editedMap.TryGetValue(asm.Name, out var ed);
                        List<string> partialNew = null;
                        partialNewByAsm?.TryGetValue(asm.Name, out partialNew);
                        bool hasPartialNew = partialNew is { Count: > 0 };
                        string traceFile = null;
                        TextSpan traceSpan = default;
                        bool isTraceAsm = activeTrace != null
                            && string.Equals(asm.Name, activeTrace.AsmName, StringComparison.OrdinalIgnoreCase)
                            && TryFindActiveTraceSpan(asm, out traceFile, out traceSpan);
                        crossForce.TryGetValue(asm.Name, out var preForced);
                        if (!hasEdits && !hasPartialNew && !isTraceAsm && (preForced == null || preForced.Count == 0))
                        {
                            var prevActive = activeTrace != null || probe ? null : GetActiveSlots(asm);
                            if (prevActive is { Count: > 0 })
                            {
                                var prevEscaped = prevActive.Where(s => s.Escaped).ToList();
                                if (fast && prevEscaped.Count > 0) return false;
                                List<StoredSlot> kept;
                                if (prevEscaped.Count > 0)
                                {
                                    var revPatch = BuildRevertAdapterPatch(asm, prevEscaped, out kept);
                                    if (revPatch != null) r.Patches.Add(revPatch);
                                }
                                else kept = GetRevertAdapters(asm);
                                (r.RevertedSlotAsms ??= new()).Add((AsmStampKey(asm), kept));
                            }
                            continue;
                        }
                        if (fast && (preForced is { Count: > 0 } || hasPartialNew)) return false;
                        if (isTraceAsm)
                        {
                            preForced = preForced != null
                                ? preForced.ToDictionary(kv => kv.Key, kv => new HashSet<TextSpan>(kv.Value), StringComparer.OrdinalIgnoreCase)
                                : new Dictionary<string, HashSet<TextSpan>>(StringComparer.OrdinalIgnoreCase);
                            if (!preForced.TryGetValue(traceFile, out var spans))
                                preForced[traceFile] = spans = new HashSet<TextSpan>();
                            spans.Add(traceSpan);
                        }
                        var asmBase = hasEdits ? ed.b : baselinesByAsm[asm.Name];
                        var asmFiles = hasEdits ? ed.files : new List<string>();
                        activeNames.Add(asm.Name); // chỉ vá lại chỗ gọi (liên assembly) cũng là code đang chạy không do Unity biên dịch
                        var p = PatchAssembly(asm, asmBase, asmFiles, r, errors, burst, activeNames, pendingImages, genericChecks,
                            preForced, crossForce, crossPatches, fast ? null : builtReal, baselinesByAsm, scan, fastAnalyzeTasks, req.Analyze, partialNew, probe, stagedViews, crossOverrides, req.BurstFallback, inlineSkipCheck);
                        if (p != null) r.Patches.Add(p);
                    }
                    if (errors.Count > 0)
                    {
                        r.Status = "errors";
                        r.Errors = errors;
                        r.Patches = null;
                        return true;
                    }
                    // nhiều assembly đổi cùng lúc: kiểm lại sau khi mọi assembly đều đã emit (bản vá của assembly sau tạo bản đóng mới của kiểu ở assembly trước -> biên dịch đủ)
                    if (pendingImages.Count > 1 && genericChecks.Count > 0)
                    {
                        var allRunning = pendingImages.Values.Concat(NewTypeImages()).ToList();
                        foreach (var (typeMeta, keys) in genericChecks)
                        {
                            var (after, why) = GenericInstances(typeMeta, allRunning);
                            if (after == null) throw new UnsupportedException($"the patch itself makes closed versions of {GenericInst.Short(typeMeta)} that cannot all be found: {why}");
                            var extraKeys = GroupKeys(after).Except(keys).ToList();
                            if (extraKeys.Count > 0) throw new UnsupportedException($"the patch uses a new closed version of {GenericInst.Short(typeMeta)} (type arguments {extraKeys[0]}) whose machine code was not compiled yet: needs a full compile");
                        }
                    }
                    if (probe && r.Patches.Count == 0 && r.Methods.Count == 0 && (r.NewTypes == null || r.NewTypes.Count == 0))
                    {
                        r.Status = "nochange";
                        return true;
                    }
                    var commitStamps = new Dictionary<string, string>();
                    var commitImages = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
                    foreach (var p in r.Patches)
                    {
                        commitStamps[p.Assembly] = p.Stamp;
                        if (pendingImages.TryGetValue(p.Assembly, out var img)) commitImages[p.Assembly] = img;
                    }
                    r.PatchedCommit = (commitStamps, commitImages);
                    r.ViewsCommit = stagedViews;
                    r.NewGensCommit = stagedNewGens;
                    if (fastAnalyzeTasks is { Count: > 0 })
                        r.PendingAnalyzeTasks = fastAnalyzeTasks;
                    r.Status = "patch";
                    r.Ephemeral = activeTrace != null;
                    Number(r);
                    return true;
                    }
                    finally { activeNewGens = null; }
                }
                catch (UnsupportedException) when (fast) { return false; }
            }
        }
        catch (UnsupportedException e)
        {
            failed = e;
            r.Status = "fallback";
            r.Reason = e.Message;
            r.Patches = null;
            if (probe) return r;
            // Đón đầu nền mà quá MaxFiles (> 25 file đổi): chắc chắn cần biên dịch đủ; không chạy QuickCheck 3–5 s dưới khóa ghi rwGate làm tắc eval/patch
            if (speculative && overMaxFiles)
            {
                r.CheckNote = "skipped speculative quick check: too many changed files";
                return r;
            }
            if (speculative && Volatile.Read(ref ClientWaiting) > 0)
            {
                r.Status = "preempted";
                return r;
            }
            // phải biên dịch đủ: kiểm nhanh trước, có lỗi thật thì trả luôn, khỏi chờ Unity biên dịch.
            // Cấu hình biên dịch vừa đổi thì kiểm nhanh dùng tham chiếu / define cũ, có thể báo lỗi sai: để Unity biên dịch.
            string note = "skipped quick check: compile config changed";
            var errs = configDirty != null ? new List<string>() : QuickCheck(r.Timings, out note, scan ?? ScanSources(), preemptOnClient: speculative);
            if (quickCheckPreempted)
            {
                r.Status = "preempted";
                return r;
            }
            r.CheckNote = note;
            if (errs.Count > 0)
            {
                r.Status = "errors";
                r.Errors = errs;
                r.Checked = true;
            }
            else if (configDirty == null && !analyzed)
            {
                AnalyzeFromQuickCheck(req.Analyze, r, preemptOnClient: speculative);
            }
        }
        finally
        {
            patchTextCache = null;
            r.Timings["total"] = sw.ElapsedMilliseconds + (scanIn?.Ms ?? 0);
            if (!speculative && !probe) Stats.Record(r); // kết quả đón đầu chỉ tính khi được dùng (FromSpeculation); lượt thử áp một phần: không
        }
        return r;
    }

    // số thứ tự bản vá (xem PatchResult.Seq). Patch chạy tuần tự (khóa gate của Program) nên số tăng theo đúng thứ tự tính.
    static long patchSeq;
    static readonly string daemonId = Environment.ProcessId + "@" + DateTime.UtcNow.Ticks;

    // kết quả vừa được giao cho client / bridge: từ giờ đây là bản vá đang chạy trong Unity (patched / patchImages). Gọi một lần mỗi kết quả
    void CommitPatched(PatchResult r)
    {
        if (r == null) return;
        if (r.PatchedCommit is { } c)
        {
            r.PatchedCommit = null;
            patched.Clear();
            patchImages.Clear();
            foreach (var (asm, stamp) in c.stamps) patched[asm] = stamp;
            foreach (var (asm, img) in c.images) patchImages[asm] = img;
        }
        if (r.ViewsCommit is { } vc)
        {
            r.ViewsCommit = null;
            bool viewsChanged = patchViews.Count != vc.Count;
            if (!viewsChanged)
            {
                foreach (var (asm, pv) in vc)
                    if (!patchViews.TryGetValue(asm, out var cur) || !ReferenceEquals(cur, pv)) { viewsChanged = true; break; }
            }
            if (viewsChanged)
            {
                patchViews.Clear();
                foreach (var (asm, pv) in vc) if (pv != null) patchViews[asm] = pv;
                evalCacheGen++;
            }
        }
        if (r.NewGensCommit is { } ngc)
        {
            r.NewGensCommit = null;
            bool gensChanged = newGensKey != ctxKey || newGens.Count != ngc.Count;
            if (!gensChanged)
            {
                foreach (var (asm, ng) in ngc)
                    if (!newGens.TryGetValue(asm, out var cur) || !ReferenceEquals(cur, ng)) { gensChanged = true; break; }
            }
            if (gensChanged)
            {
                newGens.Clear();
                foreach (var (asm, ng) in ngc) newGens[asm] = ng;
                newGensKey = ctxKey;
                evalCacheGen++;
            }
        }
    }

    static void Number(PatchResult r)
    {
        r.Seq = ++patchSeq;
        r.Daemon = daemonId;
    }

    // domain đã chụp mốc sau lần biên dịch đủ (Warm tự chụp khi Unity gửi ctx sau lần nạp domain có DLL mới): client hỏi snapshot cho
    // domain này thì khỏi gửi ctx (~5 MB ở game lớn) và khỏi chụp lại
    long snapDomain = -1;

    // chụp mốc mới cho mọi assembly (client gọi ngay sau khi Unity biên dịch đủ xong). Không kèm ctx: dùng ctx đang giữ nếu đúng domain
    // (Unity gửi lúc nạp domain), không thì needctx
    public object Snapshot(Request req)
    {
        // lượt đẩy đang chạy (tự áp / trả trace) ghi nhận kết quả TRƯỚC khi chụp mốc mới: ghi nhận sau thì đặt lại patched cũ lên mốc mới
        WaitPush();
        var sw = Stopwatch.StartNew();
        if (activeTrace != null && req.Domain > 0 && activeTrace.Domain != req.Domain) ClearTraceOnDomainChange();
        if (req.Ctx != null) { SetCtx(req.Ctx, startWarm: false); ctxKey = req.Domain; }
        // sameUnity: ctx đang giữ là của chính Unity này (domain trước) -> Unity sẽ gửi ctx domain mới ngay (AutoWarm), client nên chờ chút
        else if (ctx == null || ctxKey != req.Domain) return new { ok = false, status = "needctx", sameUnity = ctx != null && ctxKey / 1000000 == req.Domain / 1000000 };
        // Unity refresh xong mà không biên dịch (không có code đổi, hoặc hoãn tới khi thoát Play): mốc giữ nguyên (mã nguồn chưa chắc là
        // code đang chạy), chỉ ghi nhận cấu hình biên dịch hiện tại là đã được Unity xem
        if (req.ConfigOnly)
        {
            ForgetSpeculation();
            var now = ConfigNow(ScanSources());
            SaveConfig(req.Deferred ? KeepCsEntries(now) : now);
            WakeSpeculation();
            if (req.Ctx != null) WarmCheck(ctx);
            return new { ok = true, assemblies = 0, ms = sw.ElapsedMilliseconds };
        }
        if (snapDomain == req.Domain && req.Ctx == null) return new { ok = true, already = true, ms = sw.ElapsedMilliseconds };
        ForgetSpeculation(); // mốc đổi (vừa biên dịch đủ): kết quả đón đầu tính theo mốc cũ
        int n = TakeCompiledBaselines(req.Domain);
        if (req.Ctx != null) WarmCheck(ctx);
        return new { ok = true, assemblies = n, ms = sw.ElapsedMilliseconds };
    }

    // Unity vừa biên dịch đủ: mã nguồn lúc này là code của DLL (file sửa trong lúc biên dịch: lấy bản đã biên dịch theo checksum PDB).
    // Chỉ chụp lại assembly có DLL mới (stamp khác mốc): assembly Unity không biên dịch lại thì mốc cũ vẫn đúng, khỏi đọc + băm lại
    // hàng nghìn file (Rap: ~0,8 s -> vài chục ms khi chỉ HotUpdate đổi)
    int TakeCompiledBaselines(long domain)
    {
        int n = 0;
        foreach (var a in ctx.Assemblies)
        {
            if (!Editable(a)) continue;
            // mốc của đúng DLL này (Peek: cùng stamp) mà biết hết nội dung: giữ. Có file chưa biết nội dung: chụp lại, kho có thể đã có
            var b = baselines.Peek(a);
            if (b == null || b.Files.Values.Any(f => f.Text == null)) b = baselines.Get(a, true, out _);
            if (b != null) n++;
        }
        ClearTraceOnDomainChange();
        patched.Clear();
        patchImages.Clear();
        patchViews.Clear();
        lock (patchTreeCache) patchTreeCache.Clear();
        lastSelfByAsm.Clear();
        evalCache.Clear();
        sameAsBaseline.Clear(); // khóa gắn giờ ghi của mốc cũ: không dùng lại nữa
        knownInlined.Clear();
        inlinedDomain = -1;
        immutableRefStats.Clear();
        BeginRefStatEpoch();
        ForgetNewTypes(); // vừa biên dịch đủ: file mới đã vào DLL của game, assembly phụ mất cùng domain cũ
        bool noActivePatches = ctx.Applied == 0 && !HasSavedPatchesOnDisk();
        PruneChainState(clearAllWhenNoPatches: noActivePatches, resetErrorOnFullCompile: noActivePatches);
        SaveConfig(WithoutUnimported(ConfigNow(ScanSources()))); // vừa biên dịch đủ: cấu hình hiện tại là cấu hình đã biên dịch
        snapDomain = domain;
        Log.Write($"snapshot domain={domain} " + string.Join(" ", ctx.Assemblies.Where(Editable).Select(a => $"{a.Name}@{a.Stamp}")));
        WakeSpeculation();
        return n;
    }

    // ---------- eval ----------

    CSharpCompilation evalTemplate;
    CSharpCompilation evalSlimTemplate;
    long evalKey = -1;
    long evalCacheGen;
    readonly Dictionary<(long domain, long gen, string code), (string type, byte[] dll, byte[] pdb, int hotCalls)> evalCache = new();

    static readonly HashSet<string> evalCoreRefNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "netstandard.dll", "mscorlib.dll", "System.dll", "System.Core.dll", "System.Linq.dll", "System.Runtime.dll",
        "UnityEngine.dll", "UnityEngine.CoreModule.dll", "UnityEngine.PhysicsModule.dll", "UnityEngine.Physics2DModule.dll",
        "UnityEngine.UI.dll", "UnityEngine.UIModule.dll", "UnityEngine.InputLegacyModule.dll", "UnityEngine.AnimationModule.dll",
        "UnityEngine.AudioModule.dll", "UnityEngine.ImageConversionModule.dll", "UnityEngine.ScreenCaptureModule.dll",
        "UnityEngine.TextRenderingModule.dll", "UnityEngine.IMGUIModule.dll", "UnityEngine.JSONSerializeModule.dll",
        "UnityEditor.dll", "UnityEditor.CoreModule.dll", "Unity.TextMeshPro.dll", "UnityLab.Runtime.dll", "UnityLab.Editor.dll",
    };

    static readonly HashSet<string> evalMissingRefIds = new(StringComparer.Ordinal)
    {
        "CS0012", "CS0234", "CS0246", "CS0103", "CS1061", "CS0117", "CS0122", "CS0433", "CS0518", "CS1069", "CS7069",
    };

    static string Base64Of(MemoryStream ms) =>
        ms.TryGetBuffer(out var seg) ? Convert.ToBase64String(seg.Array!, seg.Offset, seg.Count) : Convert.ToBase64String(ms.ToArray());

    // Biên dịch đoạn C# thành hàm static object __Run() trong một assembly riêng, tham chiếu MỌI assembly của game + Editor,
    // dùng được cả private. Biểu thức thì trả giá trị; câu lệnh thì chạy (có thể tự return). Lỗi chỉ tới dòng của đoạn code.
    public object Eval(Request req)
    {
        var sw = Stopwatch.StartNew();
        BeginRefStatEpoch();
        if (activeTrace != null && req.Domain > 0 && activeTrace.Domain != req.Domain) ClearTraceOnDomainChange();
        if (req.Ctx != null) { SetCtx(req.Ctx); ctxKey = req.Domain; TakeSafeBaselines(); }
        if (ctx == null || ctxKey != req.Domain) return new { status = "needctx" };
        // trace hết hạn: bản trả lại được đẩy ngoài khóa chung (TracePatch.cs); chờ nó tới Unity rồi mới trả bản eval, không thì evalrun chạy
        // khi logpoint đã hết hạn vẫn còn gắn. Chỉ chờ trong lượt hiếm này (WaitPush tối đa 15 s), lệnh eval thường không chờ gì
        if (ExpireTraceIfNeeded()) { RestoreExpiredTraceForEval(req); WaitPush(); }
        if (string.IsNullOrWhiteSpace(req.Code)) return new { status = "errors", errors = new[] { "empty code" } };
        if (evalTemplate == null || evalKey != req.Domain)
        {
            // tham chiếu: hợp mọi tham chiếu + DLL của mọi assembly (trùng tên file thì lấy cái đầu)
            // bỏ trùng trước khi hỏi đĩa: game lớn có hàng chục nghìn tham chiếu lặp lại giữa các assembly (Rap: 33 650 -> 430 file,
            // File.Exists từng cái mất ~1,7 s mỗi lần nạp domain)
            var paths = ctx.Assemblies.SelectMany(a => a.References.Append(a.Output)).Distinct(StringComparer.OrdinalIgnoreCase).Where(p => StatRef(p).exists)
                .GroupBy(p => Path.GetFileName(p), StringComparer.OrdinalIgnoreCase).Select(g => g.First()).ToList();
            var list = new List<MetadataReference>();
            var slimList = new List<MetadataReference>();
            var editableOutputs = ctx.Assemblies.Where(Editable).Select(a => a.Output).Where(p => !string.IsNullOrEmpty(p)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var path in paths)
            {
                var r = Ref(path);
                list.Add(r);
                string fn = Path.GetFileName(path);
                if (evalCoreRefNames.Contains(fn) || editableOutputs.Contains(path)) slimList.Add(r);
            }
            var opts = IgnoreAccessibility(new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary,
                    optimizationLevel: OptimizationLevel.Debug, allowUnsafe: true, concurrentBuild: false, deterministic: false)
                .WithMetadataImportOptions(MetadataImportOptions.All).WithGeneralDiagnosticOption(ReportDiagnostic.Suppress));
            evalTemplate = CSharpCompilation.Create("LabCodeEvalTemplate", null, list, opts);
            evalSlimTemplate = slimList.Count > 0 && slimList.Count < list.Count
                ? CSharpCompilation.Create("LabCodeEvalTemplate", null, slimList, opts)
                : null;
            evalKey = req.Domain;
            evalCache.Clear();
        }
        var editorAsm = ctx.Assemblies.FirstOrDefault(a => a.Name == "Assembly-CSharp-Editor") ?? ctx.Assemblies.OrderByDescending(a => a.References.Count).First();
        var parse = ParseOptions(editorAsm);
        string code = req.Code.Trim();
        var newRefs = NewTypeRefs().ToList();
        long curEvalGen = evalCacheGen ^ ((long)newRefs.Count << 32) ^ (newGensKey == ctxKey ? newGens.Count : 0);
        object FinishEvalBytes(string type, byte[] dllBytes, byte[] pdbBytes, int hotCalls)
        {
            long compileMs = sw.ElapsedMilliseconds;
            if (req.Run)
                return new EvalRunPending(type, dllBytes, pdbBytes, code.Length > 2000 ? code[..2000] : code, hotCalls, compileMs, sw, req.Domain > 0 ? (int)(req.Domain % 1000000) : 0);
            string dllB64 = Convert.ToBase64String(dllBytes);
            string pdbB64 = pdbBytes is { Length: > 0 } ? Convert.ToBase64String(pdbBytes) : "";
            return hotCalls > 0
                ? (object)new { status = "ok", type, dll = dllB64, pdb = pdbB64, ms = compileMs, hotCalls }
                : new { status = "ok", type, dll = dllB64, pdb = pdbB64, ms = compileMs };
        }
        if (evalCache.TryGetValue((evalKey, curEvalGen, code), out var hit))
            return FinishEvalBytes(hit.type, hit.dll, hit.pdb, hit.hotCalls);
        var bodies = new List<string>();
        if (!code.EndsWith(";") && !code.EndsWith("}")) bodies.Add($"return (object)({code});\n");
        bodies.Add((code.EndsWith(";") || code.EndsWith("}") ? code : code + ";") + "\nreturn null;\n");
        // code nhắc hàm / field vừa vá nóng (DLL chưa có, hoặc field đổi kiểu còn bản cũ trong DLL): viết lại trước (EvalPatched.cs)
        if (EvalPatched(bodies, parse, sw, newRefs, out var patchedHit) is object viaPatch)
        {
            if (patchedHit != null)
            {
                if (evalCache.Count >= 64) evalCache.Clear();
                evalCache[(evalKey, curEvalGen, code)] = patchedHit.Value;
                if (req.Run)
                    return FinishEvalBytes(patchedHit.Value.type, patchedHit.Value.dll, patchedHit.Value.pdb, patchedHit.Value.hotCalls);
            }
            return viaPatch;
        }
        bool emitPdb = code.IndexOf('\n') >= 0; // biểu thức 1 dòng bỏ PDB cho nhẹ và nhanh hơn; script nhiều dòng giữ PDB để hiện số dòng khi lỗi
        var evalFullBase = newRefs.Count > 0 ? evalTemplate.AddReferences(newRefs) : evalTemplate;
        var evalSlimBase = evalSlimTemplate != null ? (newRefs.Count > 0 ? evalSlimTemplate.AddReferences(newRefs) : evalSlimTemplate) : null;
        object TryEvalWith(CSharpCompilation evalBase, out List<string> outErrors, out List<Diagnostic> outFirstErrors, out bool mightNeedMoreRefs)
        {
            outErrors = null;
            outFirstErrors = null;
            mightNeedMoreRefs = false;
            for (int bi = 0; bi < bodies.Count; bi++)
            {
                var body = bodies[bi];
                long n = NextGen();
                string type = $"LabCodeEval{n}";
                var tree = CSharpSyntaxTree.ParseText(SourceText.From(EvalSource(type, body, ""), Encoding.UTF8), parse, $"eval{n}.cs");
                // Giữ nguyên tên assembly của evalTemplate (không gọi WithAssemblyName): Roslyn dùng lại toàn bộ ReferenceManager đã gắn (~430 DLL),
                // bỏ ~15–35 ms mỗi lượt eval; phía Unity nạp từ byte[] và tìm theo tên lớp LabCodeEval{n} duy nhất
                var comp = evalBase.AddSyntaxTrees(tree);
                // Kiểm nhanh dạng biểu thức trước khi Emit: nếu biểu thức trả void (vd. gọi Debug.Log("x")), nhảy thẳng sang dạng câu lệnh khỏi Emit thừa 1 lượt
                if (bi == 0 && bodies.Count > 1)
                {
                    var semErrs = comp.GetSemanticModel(tree).GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
                    if (semErrs.Count > 0)
                    {
                        if (semErrs.Any(d => evalMissingRefIds.Contains(d.Id))) mightNeedMoreRefs = true;
                        if (semErrs.Any(d => d.Id is "CS0029" or "CS0127" or "CS0815" or "CS0201" && d.GetMessage().Contains("void", StringComparison.OrdinalIgnoreCase)))
                        {
                            outFirstErrors ??= semErrs;
                            outErrors = semErrs.Take(10).Select(Format).ToList();
                            continue;
                        }
                    }
                }
                using var pe = new MemoryStream();
                using var pdb = emitPdb ? new MemoryStream() : null;
                var emit = emitPdb
                    ? comp.Emit(pe, pdb, options: new EmitOptions(debugInformationFormat: DebugInformationFormat.PortablePdb))
                    : comp.Emit(pe);
                if (emit.Success)
                {
                    byte[] dllBytes = pe.ToArray();
                    byte[] pdbBytes = pdb != null ? pdb.ToArray() : null;
                    if (evalCache.Count >= 64) evalCache.Clear();
                    evalCache[(evalKey, curEvalGen, code)] = (type, dllBytes, pdbBytes, 0);
                    return FinishEvalBytes(type, dllBytes, pdbBytes, 0);
                }
                var errs = emit.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
                if (errs.Any(d => evalMissingRefIds.Contains(d.Id))) mightNeedMoreRefs = true;
                outFirstErrors ??= errs;
                outErrors = errs.Take(10).Select(Format).ToList();
            }
            return null;
        }
        List<string> errors = null;
        List<Diagnostic> firstErrors = null;
        if (evalSlimBase != null)
        {
            if (TryEvalWith(evalSlimBase, out errors, out firstErrors, out bool needFull) is object slimOk)
                return slimOk;
            if (needFull)
            {
                if (TryEvalWith(evalFullBase, out errors, out firstErrors, out _) is object fullOk)
                    return fullOk;
            }
        }
        else if (TryEvalWith(evalFullBase, out errors, out firstErrors, out _) is object fullOk)
        {
            return fullOk;
        }
        // cả hai dạng đều lỗi: lỗi của dạng biểu thức sát ý người viết hơn, trừ khi nó chỉ lỗi vì biểu thức trả void (gọi hàm void)
        if (bodies.Count > 1 && firstErrors != null && !firstErrors.Any(d => d.GetMessage().Contains("void")))
            errors = firstErrors.Take(10).Select(Format).ToList();
        return new { status = "errors", errors, ms = sw.ElapsedMilliseconds };
    }

    static string EvalSource(string type, string body, string extra) =>
        "#pragma warning disable\n" +
        "using System; using System.Linq; using System.Collections; using System.Collections.Generic; using System.Reflection;\n" +
        "using UnityEngine; using UnityEngine.SceneManagement; using UnityEditor; using UnityEditor.SceneManagement;\n" +
        "using Object = UnityEngine.Object;\n" +
        $"public static class {type} {{ public static object __Run() {{\n#line 1 \"eval\"\n{body}#line default\n}}\n{extra}}}\n";

    // POST /warm: client mở daemon sớm (unity_up, lệnh MCP đầu tiên) và gửi ctx để Roslyn làm nóng trong nền (WarmCheck), lần compile /
    // eval đầu khỏi chờ ~1–2 s. Không có ctx mà daemon chưa có ctx của domain này -> needctx.
    // Unity gửi warm ngay sau mỗi lần nạp domain (HotPatch.AutoWarm). Có assembly mà DLL chưa có mốc (Unity vừa biên dịch nó): chụp mốc
    // luôn như client làm sau lần biên dịch đủ, lúc client hỏi snapshot thì trả ngay (khỏi chờ Unity gửi lại ctx ~5 MB + chụp lại ~0,8 s
    // ở game lớn). Cũng đúng khi người dùng tự biên dịch trong Editor: lần compile sau khỏi biên dịch đủ thêm vì "cấu hình đổi".
    public object Warm(Request req)
    {
        ApplyClientProject(req);
        if (activeTrace != null && req.Domain > 0 && activeTrace.Domain != req.Domain) ClearTraceOnDomainChange();
        if (req.Ctx != null && (ctx == null || ctxKey != req.Domain))
        {
            // Unity vừa biên dịch = có DLL khác lúc ctx trước (assembly mới cũng tính). Daemon mới mở chưa có ctx trước: DLL chưa có mốc.
            // Nạp domain mà không biên dịch (vào Play có nạp lại): DLL y nguyên, không đụng mốc / bản vá / kiểu mới
            var prev = ctx?.Assemblies.GroupBy(a => a.Name).ToDictionary(g => g.Key, g => g.First().Stamp);
            SetCtx(req.Ctx, startWarm: false);
            ctxKey = req.Domain;
            bool compiled = ctx.Assemblies.Any(a => Editable(a) && File.Exists(a.Output) &&
                (prev != null ? !prev.TryGetValue(a.Name, out var was) || was != a.Stamp : baselines.Peek(a) == null));
            if (compiled) TakeCompiledBaselines(req.Domain);
            else TakeSafeBaselines();
            WarmCheck(ctx);
            Log.Write($"warm domain={req.Domain}{(compiled ? " (new DLLs: baselines taken)" : "")}");
        }
        return ctx == null || ctxKey != req.Domain ? new { status = "needctx" } : new { status = "ok" };
    }

    // ctx mới (eval / kiểm): assembly chưa có mốc mà mọi file nguồn còn cũ hơn DLL (chưa ai sửa từ lần biên dịch) thì chụp luôn.
    // Lưới an toàn khi client không chụp được mốc sau biên dịch, hoặc Unity tự biên dịch (người dùng lưu file trong Editor).
    void TakeSafeBaselines()
    {
        foreach (var a in ctx.Assemblies)
            if (Editable(a)) baselines.Get(a, false, out _);
    }

    // package trong Library/PackageCache không sửa được (Unity chép lại từ cache): không chụp mốc, không quét
    static bool Editable(AsmInfo a)
    {
        var srcs = a.Sources;
        if (srcs == null || srcs.Count == 0) return false;
        for (int i = 0; i < srcs.Count; i++)
            if (!srcs[i].Contains("/Library/PackageCache/", StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    void SetCtx(Ctx c, bool startWarm = true)
    {
        ForgetSpeculation(); // phiên / DLL / mốc có thể đã đổi
        immutableRefStats.Clear();
        BeginRefStatEpoch();
        if (ctx != null && ctx.Domain != c.Domain) { knownInlined.Clear(); inlinedDomain = -1; }
        lock (intelCacheLock) intelCacheLru.Clear();
        Volatile.Write(ref latestIntel, null);
        lastSelfByAsm.Clear();
        Bridge.Namespace = c.BridgeNamespace;
        Paths.Project = c.Project;
        // tham chiếu lặp lại giữa các assembly (Rap: 33 650 tham chiếu, 430 file): chuẩn hóa mỗi đường dẫn một lần, các assembly dùng
        // chung chuỗi. Nếu bridge gửi dạng gọn (RefTable + RefIdx), giải nén ra References trước khi dùng.
        var norm = new Dictionary<string, string>(StringComparer.Ordinal);
        string Norm(string p) => norm.TryGetValue(p, out var n) ? n : norm[p] = Paths.Norm(p);
        string[] refTable = c.RefTable != null ? c.RefTable.Select(Norm).ToArray() : null;
        foreach (var a in c.Assemblies)
        {
            a.Output = Paths.Norm(a.Output);
            a.Sources = a.Sources.Select(Paths.Norm).ToList();
            if (refTable != null && a.RefIdx != null)
            {
                var expanded = new List<string>(a.RefIdx.Count);
                foreach (int idx in a.RefIdx)
                    if ((uint)idx < (uint)refTable.Length) expanded.Add(refTable[idx]);
                a.References = expanded;
                a.RefIdx = null;
            }
            else
            {
                a.References = a.References.Select(Norm).ToList();
            }
            a.ResponseFiles = (a.ResponseFiles ?? new()).Select(Paths.Norm).ToList();
            a.Args ??= new();
            if (!string.IsNullOrEmpty(a.AsmDef)) a.AsmDef = Paths.Norm(Path.IsPathRooted(a.AsmDef) ? a.AsmDef : Path.Combine(c.Project, a.AsmDef));
        }
        c.RefTable = null;
        // Publish Ctx only after all paths/references are normalized so lock-free CodeIntel readers never see a partially initialized Ctx.
        ctx = c;
        EnsureWatchers();
        if (startWarm) WarmCheck(c);
        PruneChainState();
    }

    // giờ ghi lấy từ lượt quét thư mục (scan), không hỏi hệ điều hành từng file
    List<string> Changed(AsmInfo a, AsmBaseline b, SourceScan scan)
    {
        var list = new List<string>();
        foreach (var s in a.Sources)
        {
            var info = scan.Stat(s);
            if (info == null) throw new UnsupportedException($"deleted file {Paths.Rel(s)}");
            if (!b.Files.TryGetValue(s, out var st)) throw new UnsupportedException($"new file {Paths.Rel(s)}");
            if (info.Value.mtime == st.Mtime) continue;
            // đã so file này ở đúng trạng thái đó (giờ ghi + cỡ hiện tại, giờ ghi trong mốc): khỏi đọc lại để so chữ. File giờ ghi mới mà nội
            // dung như mốc (chép lại, git checkout, install --dev) trước đây bị đọc + so ở MỌI lần compile (~30 ms trên large project)
            var ck = (s, info.Value.mtime.Ticks, info.Value.len, st.Mtime.Ticks);
            if ((hybrid == null || !hybrid.ContainsKey(Paths.Norm(s))) && sameAsBaseline.TryGetValue(ck, out var differs)) { if (differs) list.Add(s); continue; }
            // mốc chưa biết nội dung (file đổi đúng lúc Unity biên dịch, kho không có bản cũ): không so được -> biên dịch đủ, không vá sai
            var old = Baselines.TextOf(st, s, out var current) ?? throw new UnsupportedException(
                $"{Paths.Rel(s)} changed since Unity last compiled it and the hot patcher has no copy of the compiled version to diff against " +
                "(PDB checksum; saved during a compile, or Unity compiled without the hot patcher): needs a full compile");
            // áp một phần (Partial.cs): file đang dùng bản lai -> so bản lai, không nhớ (bản lai đổi theo từng lượt thử)
            if (hybrid != null && hybrid.TryGetValue(Paths.Norm(s), out var hy)) { if (hy != old) list.Add(s); continue; }
            var curText = current ?? Sources.Read(s).text;
            if (patchTextCache != null) patchTextCache[s] = curText;
            bool d = curText != old;
            Interlocked.Increment(ref comparedFiles);
            if (sameAsBaseline.Count > 20000) sameAsBaseline.Clear(); // mỗi lần ghi file thêm một khóa: không để phình mãi trong phiên dài
            sameAsBaseline[ck] = d;
            if (d) list.Add(s);
        }
        return list;
    }

    // (file, giờ ghi, cỡ, giờ ghi trong mốc) -> nội dung khác mốc không. Nội dung đổi thì giờ ghi / cỡ đổi: khóa mới, so lại
    static readonly System.Collections.Concurrent.ConcurrentDictionary<(string, long, long, long), bool> sameAsBaseline = new();
    static int comparedFiles; // số file phải đọc + so chữ (đo)

    sealed class CrossPatch
    {
        public string AsmName;
        public CSharpCompilation Real;
        public byte[] PatchImage;
        public string PatchAsmName;
        MetadataReference patchRef;
        public MetadataReference GetPatchRef() => patchRef ??= PatchImage != null ? AssemblyMetadata.CreateFromImage(PatchImage).GetReference(display: PatchAsmName) : null;
        public Dictionary<string, string> GlobalById = new();
        public Dictionary<string, string> RedirectById = new();
        public Dictionary<string, string> BaseDirectById = new();
        public HashSet<string> AddedMethodNames = new();
        public HashSet<string> NonThunkedDocIds = new();
        public HashSet<string> UnchainedDocIds = new();
        public List<Holder.ParamRenamedFamily> ParamRenamedFamilies = new();
        public HashSet<string> ParamRenamedDocIds = new(StringComparer.Ordinal);
    }

    AsmPatch PatchAssembly(AsmInfo asm, AsmBaseline b, List<string> files, PatchResult r, List<string> errors, HashSet<string> burst,
        HashSet<string> activeNames, Dictionary<string, byte[]> pendingImages, Dictionary<string, HashSet<string>> allGenericChecks,
        Dictionary<string, HashSet<Microsoft.CodeAnalysis.Text.TextSpan>> preForced = null,
        Dictionary<string, Dictionary<string, HashSet<Microsoft.CodeAnalysis.Text.TextSpan>>> crossForce = null,
        Dictionary<string, CrossPatch> crossPatches = null,
        Dictionary<string, CSharpCompilation> builtReal = null,
        Dictionary<string, AsmBaseline> baselinesByAsm = null,
        SourceScan scan = null,
        List<Task<(List<AnalyzerDiag> warnings, string note, long ms)>> fastAnalyzeTasks = null,
        string analyzeMode = null,
        List<string> partialNewFiles = null,
        bool probe = false,
        Dictionary<string, PatchView> stagedViews = null,
        List<CrossOverrideSlot> crossOverrides = null,
        bool burstFallback = false,
        HashSet<(string asm, int token)> inlineSkipCheck = null)
    {
        long curSeq = NextGen();
        var sw = Stopwatch.StartNew();
        var parse = ParseOptions(asm);
        var baseTemplate = Template(asm);
        var ntRefs = NewTypeRefs().ToList();
        var template = ntRefs.Count > 0 ? baseTemplate.AddReferences(ntRefs) : baseTemplate;
        var deps = new List<CrossPatch>();
        if (crossPatches != null)
            foreach (var rpath in asm.References)
                if (crossPatches.TryGetValue(rpath, out var cp)) deps.Add(cp);
        var depAsmNames = deps.Count > 0 ? deps.Select(d => d.AsmName).ToHashSet(StringComparer.OrdinalIgnoreCase) : null;
        var depPatchRefs = deps.Select(d => d.GetPatchRef()).Where(pr => pr != null).ToList();
        var emitTemplate = depPatchRefs.Count > 0
            ? template.AddReferences(depPatchRefs)
            : template;
        var selfTemplate = template;
        if (deps.Any(d => d.Real != null))
        {
            var swapped = baseTemplate.References.Select(mr =>
                PathOf(mr) is string p && crossPatches.TryGetValue(p, out var cp) && cp.Real != null
                    ? (MetadataReference)cp.Real.ToMetadataReference()
                    : mr).ToList();
            var selfNt = NewTypeRefs(depAsmNames).ToList();
            selfTemplate = baseTemplate.WithReferences(swapped);
            if (selfNt.Count > 0) selfTemplate = selfTemplate.AddReferences(selfNt);
        }
        r.Timings[asm.Name + ":template"] = sw.ElapsedMilliseconds;
        var newTrees = new List<SyntaxTree>();
        var changesByTree = new List<(SyntaxTree tree, List<Change> changes, string rel)>();
        var removed = new List<(Change change, SyntaxTree newTree)>();
        // hàm chưa sửa phải vá lại (Repatch.cs): file -> span trong mã nguồn hiện tại. File chưa sửa: bản Unity biên dịch = nội dung hiện tại
        var force = new Dictionary<string, HashSet<Microsoft.CodeAnalysis.Text.TextSpan>>(StringComparer.OrdinalIgnoreCase);
        if (preForced != null)
            foreach (var (fp, sp) in preForced)
                force[fp] = new HashSet<Microsoft.CodeAnalysis.Text.TextSpan>(sp);
        var oldTreesByPath = new Dictionary<string, SyntaxTree>(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, List<Microsoft.CodeAnalysis.Text.TextSpan>> userEditedSpans = null;
        void CheckBurstChanges(IEnumerable<Change> all, HashSet<string> burst)
        {
            foreach (var c in all)
            {
                if (c.Kind == "removed")
                {
                    bool hit = c.WholeProp
                        ? burst.Contains(c.TypeName + "::get_" + c.Name) || burst.Contains(c.TypeName + "::set_" + c.Name)
                        : burst.Contains(c.TypeName + "::" + c.Name);
                    if (hit)
                    {
                        if (burstFallback) { r.BurstBypass = true; (r.Notes ??= new()).Add($"{c.Display}: Burst bypass enabled (burstFallback: true); managed fallback patched until full compile"); }
                        else throw new UnsupportedException($"{c.Display} is compiled by Burst (a job / [BurstCompile] or a method they call): hot reload has no effect", Culprit.Of(c));
                    }
                }
                else if (!c.Added && c.Kind is not ("typeMod" or "access" or "const" or "defaults" or "field" or "removedField"))
                {
                    if (burst.Contains(c.TypeName + "::" + c.Name) || c.Iface && burst.Any(k => k.StartsWith(c.TypeName + "::", StringComparison.Ordinal) && k.EndsWith("." + c.Name, StringComparison.Ordinal)))
                    {
                        if (burstFallback) { r.BurstBypass = true; (r.Notes ??= new()).Add($"{c.Display}: Burst bypass enabled (burstFallback: true); managed fallback patched until full compile"); }
                        else throw new UnsupportedException($"{c.Display} is compiled by Burst (a job / [BurstCompile] or a method they call): hot reload has no effect", Culprit.Of(c));
                    }
                }
            }
        }
        var headerReboundLambdas = new Dictionary<string, HashSet<Microsoft.CodeAnalysis.Text.TextSpan>>(StringComparer.OrdinalIgnoreCase);
        var parsedEdited = new Dictionary<string, (SyntaxTree oldTree, SyntaxTree newTree)>(StringComparer.OrdinalIgnoreCase);
        var optsKey = ParseOptsKey(asm);
        foreach (var f in files)
            if (b.Files.TryGetValue(f, out var cst) && Baselines.TextOf(cst, f, out _) is string oTxt)
            {
                string nTxt = TextOf(f);
                if (TryGetPatchTrees(f, out var ptc) && ptc.OptsKey == optsKey && ptc.OldTxt == oTxt && ptc.NewTxt == nTxt)
                    parsedEdited[f] = (ptc.OldTree, ptc.NewTree);
            }
        CSharpCompilation sharedOldComp = null;
        if (builtReal != null)
            CheckHeaderChangedFiles(asm, b, files, partialNewFiles, parse, force, headerReboundLambdas, parsedEdited, oldTreesByPath, ref sharedOldComp);
        CSharpCompilation self = null;
        SyntaxDiff.OtherParts = (key, file) => PartsOf(asm, parse, key, partialNewFiles, scan).FirstOrDefault(p => p.ctorsOrInits && !string.Equals(p.file, file, StringComparison.OrdinalIgnoreCase)).file is string o ? Paths.Rel(o) : null;
        try {
        for (int round = 0; ; round++)
        {
        newTrees.Clear(); changesByTree.Clear(); removed.Clear();
        var groupedFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (partialNewFiles is { Count: > 0 })
        {
            var newPartTrees = new List<SyntaxTree>();
            var targetKeys = new HashSet<string>(StringComparer.Ordinal);
            foreach (var pnf in partialNewFiles)
            {
                var pt = CSharpSyntaxTree.ParseText(SourceText.From(TextOf(pnf), Encoding.UTF8), parse, pnf);
                var syn = pt.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
                if (syn.Count > 0) { errors.AddRange(syn.Take(20).Select(Format)); continue; }
                newPartTrees.Add(pt);
                foreach (var td in pt.GetRoot().DescendantNodes().OfType<Microsoft.CodeAnalysis.CSharp.Syntax.BaseTypeDeclarationSyntax>())
                    if (td.Parent is not Microsoft.CodeAnalysis.CSharp.Syntax.BaseTypeDeclarationSyntax)
                        targetKeys.Add(TypeKey(td));
                groupedFiles.Add(pnf);
            }
            if (errors.Count == 0 && targetKeys.Count > 0)
            {
                var shortNames = targetKeys.Select(k => k.Split('.').Last().Split('`')[0]).ToHashSet(StringComparer.Ordinal);
                var oldGroupTrees = new List<SyntaxTree>();
                var oldGroupRoots = new List<SyntaxNode>();
                var newGroupTrees = new List<SyntaxTree>();
                var groupHandled = new HashSet<string>(StringComparer.Ordinal);
                foreach (var ef in asm.Sources)
                {
                    if (!File.Exists(ef) || !b.Files.TryGetValue(ef, out var est) || Baselines.TextOf(est, ef, out _) is not string estTxt) continue;
                    string curText = TextOf(ef);
                    if (!shortNames.Any(sn => curText.Contains(sn, StringComparison.Ordinal) || estTxt.Contains(sn, StringComparison.Ordinal))) continue;
                    SyntaxTree ot, nt;
                    if (parsedEdited.TryGetValue(ef, out var peGrp)) (ot, nt) = peGrp;
                    else
                    {
                        ot = CSharpSyntaxTree.ParseText(SourceText.From(estTxt, Encoding.UTF8), parse, ef);
                        nt = CSharpSyntaxTree.ParseText(SourceText.From(curText, Encoding.UTF8), parse, ef);
                    }
                    bool declsTarget = ot.GetRoot().DescendantNodes().OfType<Microsoft.CodeAnalysis.CSharp.Syntax.BaseTypeDeclarationSyntax>().Any(td => targetKeys.Contains(TypeKey(td)))
                                       || nt.GetRoot().DescendantNodes().OfType<Microsoft.CodeAnalysis.CSharp.Syntax.BaseTypeDeclarationSyntax>().Any(td => targetKeys.Contains(TypeKey(td)));
                    if (!declsTarget) continue;
                    var syn = nt.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
                    if (syn.Count > 0) { errors.AddRange(syn.Take(20).Select(Format)); continue; }
                    groupedFiles.Add(ef);
                    oldGroupTrees.Add(ot);
                    oldGroupRoots.Add(ot.GetRoot());
                    newGroupTrees.Add(nt);
                    if (round == 0) oldTreesByPath[ef] = ot;
                    if (handledNewTypes.TryGetValue(ef, out var eh)) foreach (var hk in eh) groupHandled.Add(hk);
                }
                newGroupTrees.AddRange(newPartTrees);
                if (errors.Count == 0)
                {
                    var newGroupRoots = newGroupTrees.Select(t => t.GetRoot()).ToList();
                    var allGrp = SyntaxDiff.Diff(oldGroupRoots, newGroupRoots, groupHandled,
                        n => n?.SyntaxTree?.FilePath is string fp && force.TryGetValue(fp, out var sp) && sp.Contains(n.Span));
                    if (round == 0)
                        CheckMovedPartialMembers(asm, SyntaxDiff.FindMovedMembers(oldGroupRoots, newGroupRoots), targetKeys, oldGroupTrees, groupedFiles, oldTreesByPath, ref sharedOldComp);
                    CheckBurstChanges(allGrp, burst);
                    var fallbackTree = newGroupTrees[0];
                    foreach (var c in allGrp.Where(c => c.Kind is "removed" or "removedField")) removed.Add((c, fallbackTree));
                    newTrees.AddRange(newGroupTrees);
                    foreach (var gt in newGroupTrees)
                    {
                        var tChanges = allGrp.Where(c => c.Kind is not ("removed" or "removedField") && c.Decl?.SyntaxTree == gt).ToList();
                        if (tChanges.Count > 0) changesByTree.Add((gt, tChanges, Paths.Rel(gt.FilePath)));
                    }
                }
            }
        }
        foreach (var f in files.Union(force.Keys, StringComparer.OrdinalIgnoreCase).Where(f => !groupedFiles.Contains(f)).ToList())
        {
            var rel = Paths.Rel(f);
            bool edited = files.Contains(f, StringComparer.OrdinalIgnoreCase);
            SyntaxTree oldTree, newTree;
            if (edited && parsedEdited.TryGetValue(f, out var cachedPair))
            {
                (oldTree, newTree) = cachedPair;
            }
            else if (!edited)
            {
                // File chưa sửa được ép vá lại: dùng lại cây đã parse trong treeCache thay vì parse lại từ đầu mỗi vòng
                oldTree = Tree(f, parse, optsKey, scan, allowHybrid: false);
                newTree = oldTree;
            }
            else
            {
                string curTxt = TextOf(f);
                string baseTxt = Baselines.TextOf(b.Files[f], f, out _) ?? curTxt;
                oldTree = CSharpSyntaxTree.ParseText(SourceText.From(baseTxt, Encoding.UTF8), parse, f);
                newTree = baseTxt == curTxt ? oldTree : CSharpSyntaxTree.ParseText(SourceText.From(curTxt, Encoding.UTF8), parse, f);
                parsedEdited[f] = (oldTree, newTree);
            }
            if (edited && round == 0) oldTreesByPath[f] = oldTree;
            // lỗi cú pháp: báo ngay (chắc chắn đúng, không cần Unity)
            var syntaxErrors = newTree.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
            if (syntaxErrors.Count > 0)
            {
                errors.AddRange(syntaxErrors.Take(20).Select(Format));
                continue;
            }
            handledNewTypes.TryGetValue(f, out var handled);
            force.TryGetValue(f, out var forced);
            var all = SyntaxDiff.Diff(oldTree.GetRoot(), newTree.GetRoot(), handled, forced);
            CheckBurstChanges(all, burst);
            // hàm bị xóa / đổi chữ ký: không sinh hàm thay thế, kiểm riêng (RemovedMethods)
            foreach (var c in all.Where(c => c.Kind is "removed" or "removedField")) removed.Add((c, newTree));
            var changes = all.Where(c => c.Kind is not ("removed" or "removedField")).ToList();
            newTrees.Add(newTree);
            if (changes.Count > 0) changesByTree.Add((newTree, changes, rel));
        }
        if (errors.Count > 0) return null;
        if (round == 0)
        {
            userEditedSpans = new Dictionary<string, List<Microsoft.CodeAnalysis.Text.TextSpan>>(StringComparer.OrdinalIgnoreCase);
            foreach (var (tree, changes, _) in changesByTree)
            {
                HashSet<Microsoft.CodeAnalysis.Text.TextSpan> pf = null;
                preForced?.TryGetValue(tree.FilePath, out pf);
                var spans = changes
                    .Where(c => c.EmitsBody && (pf == null || c.Decl == null || !pf.Contains(c.Decl.Span)))
                    .SelectMany(c => c.Kind == "field" ? new[] { c.Decl } : c.ScopeNodes)
                    .Where(n => n != null).Select(n => n.Span).ToList();
                if (spans.Count > 0) userEditedSpans[tree.FilePath] = spans;
            }
        }
        AddPartialContext(asm, parse, newTrees, partialNewFiles, scan);
        // chỗ chưa sửa sẽ đổi nghĩa -> thêm hàm chứa nó vào tập buộc vá, so lại; không vá được thì RepatchSites ném (biên dịch đủ)
        self = BuildSelfCompilation(asm.Name, selfTemplate, newTrees);
        ResolveMethodThunks(baseTemplate, self, removed);
        // override mới: buộc vá hàm gốc nó ghi đè (thành hàm điều phối, Override.cs)
        var more = RepatchSites(asm, b, files, partialNewFiles, parse, removed, changesByTree, self, force, oldTreesByPath, ref sharedOldComp) + OverrideTargets(asm, changesByTree, self, force, crossOverrides)
                   + RedirectSites(asm, changesByTree, self, force, allowCrossAsm: crossForce != null && builtReal != null && ctx.CrossAsm) // hàm generic M<T> / static class generic: chỗ gọi gọi thẳng bản mới
                   + ConstSites(asm, changesByTree, template, force, r, round); // const / enum / giá trị mặc định đổi: hàm dùng chúng vá lại với giá trị mới
        if (more == 0) break;
        if (round >= 4 || force.Values.Sum(x => x.Count) > 80)
            throw new UnsupportedException($"the change makes {force.Values.Sum(x => x.Count)}+ unedited methods call something else: needs a full compile");
        }
        } finally { SyntaxDiff.OtherParts = null; }
        if (removed.Count > 0 || changesByTree.Any(x => x.changes.Any(c => c.DeclChange != null || c.Added && c.Kind != "field")))
            CheckChainStateHealthy($"hot-patching declaration changes in {asm.Name}");
        if (fastAnalyzeTasks != null)
        {
            var treeByPath = newTrees.ToDictionary(t => t.FilePath, StringComparer.OrdinalIgnoreCase);
            var asmTargets = new List<AnalyzeTarget>();
            foreach (var f in files)
                if (treeByPath.TryGetValue(f, out var nt) && b.Files.TryGetValue(f, out var st) && Baselines.TextOf(st, f, out _) is string stTxt)
                    asmTargets.Add(new AnalyzeTarget(asm, self, nt, stTxt, f, oldTreesByPath.GetValueOrDefault(f)));
            if (asmTargets.Count > 0)
            {
                var modeCopy = analyzeMode;
                fastAnalyzeTasks.Add(Task.Run(() => RunAnalyzeTargets(modeCopy, asmTargets)));
            }
        }
        CrossRepatchSites(asm, removed, changesByTree, self, crossForce, builtReal, baselinesByAsm, scan);
        int sameRepatched = force.Values.Sum(x => x.Count);
        int crossRepatched = crossForce?.Values.Sum(d => d.Values.Sum(x => x.Count)) ?? 0;
        if (force.Count > 0) (r.Notes ??= new()).Add($"also re-patched {sameRepatched} unedited method(s) in {asm.Name}: callers whose calls now bind differently (removed / changed / new members), methods a new override dispatches from, or callers of an edited private generic method");
        if (removed.Count > 0) RemovedMethods(asm, removed, changesByTree, self, r, sameRepatched + crossRepatched, userEditedSpans, oldTreesByPath, sharedOldComp);
        var prevActiveSlots = GetActiveSlots(asm);
        var prevEscapedSlots = prevActiveSlots.Where(s => s.Escaped).ToList();
        var prevRevert = GetRevertAdapters(asm);
        var cpOut = new CrossPatch { AsmName = asm.Name };
        lock (checkLock) if (checks.TryGetValue(asm.Name, out var cst) && cst.Last != null) cpOut.Real = cst.Last;
        if (crossPatches != null && !string.IsNullOrEmpty(asm.Output)) crossPatches[asm.Output] = cpOut;
        AsmPatch HandleNoHolderChanges()
        {
            stagedViews?.Remove(asm.Name);
            if (removed.Count == 0)
            {
                if (prevEscapedSlots.Count > 0)
                {
                    var revPatch = BuildRevertAdapterPatch(asm, prevEscapedSlots, out var kept, removed);
                    if (activeTrace == null) (r.RevertedSlotAsms ??= new()).Add((AsmStampKey(asm), kept));
                    return revPatch;
                }
                if (prevActiveSlots.Count > 0 && activeTrace == null)
                    (r.RevertedSlotAsms ??= new()).Add((AsmStampKey(asm), prevRevert));
                return null;
            }
            if (prevEscapedSlots.Count > 0)
                throw new UnsupportedException($"previously hot-patched signature of {prevEscapedSlots[0].Display} changed or was removed while wrappers from an earlier patch may still reference it: needs a full compile");
            if (prevRevert.Count > 0)
                BuildBaselineAdapters(baseTemplate, prevRevert, out _, out _, removed);
            if (prevActiveSlots.Count > 0 && activeTrace == null)
                (r.RevertedSlotAsms ??= new()).Add((AsmStampKey(asm), prevRevert));
            return null;
        }
        if (changesByTree.Count == 0)
            return HandleNoHolderChanges();
        CheckTypeModChanges(asm, changesByTree, cpOut.Real ?? self, partialNewFiles, r);
        r.Timings[asm.Name + ":diff"] = sw.ElapsedMilliseconds;

        // field mới (mọi file của assembly): giá trị giữ ở bảng phụ HotFields của bridge trong Unity
        var addedFields = changesByTree.SelectMany(x => x.changes).Where(c => c.Kind == "field").ToDictionary(c => Holder.NodeKey(c.Decl));
        var allAdded = changesByTree.SelectMany(x => x.changes).Where(c => c.Added && c.Kind != "field").Select(c => Holder.NodeKey(c.Decl)).ToHashSet();
        if (addedFields.Count > 0 && !ctx.HotFields)
            throw new UnsupportedException("added field: the bridge in Unity is an old version without the HotFields side table (sync / publish a newer one)");
        foreach (var c in addedFields.Values)
        {
            r.Methods.Add((c.Reinit ? "~ static init " : "+ field ") + c.Display);
            if (c.Serialized) (r.Notes ??= new()).Add($"new field {c.Display} shows in the Inspector under \"New fields (hot reload)\" (MonoBehaviour / ScriptableObject) but is not saved to scenes / prefabs until a full compile");
            if (c.CarryFrom != null) (r.Notes ??= new()).Add($"{c.Display} is {c.TypeName}::{c.CarryFrom} renamed: objects keep the old value" + (c.Serialized ? "" : " (a full compile resets non-serialized fields anyway)"));
        }
        var reinit = addedFields.Values.Where(c => c.Reinit).Select(c => c.Display).ToList();
        if (reinit.Count > 0)
            (r.Notes ??= new()).Add($"static {string.Join(", ", reinit)}: initializer changed, so {(reinit.Count == 1 ? "it was" : "they were")} re-initialized with the new value " +
                                    "(runs on the next read; a value the game stored there at runtime is dropped, as after a full compile). Copies already taken from it (an instance field of an existing object initialized from it) keep the old value");
        if (addedFields.Values.Any(c => !c.Const && !c.Reinit))
            (r.Notes ??= new()).Add("new fields keep their values in a side table: lost on domain reload (entering Play / full compile), after which the next read runs the initializer again; reflection, JsonUtility and Instantiate don't see new fields until the next full compile");

        // "self": file mới biên dịch kèm assembly gốc (kiểu trong file che kiểu gốc, CS0436) -> SemanticModel để biết tên nào là thành viên
        var models = changesByTree.ToDictionary(x => x.tree, x => self.GetSemanticModel(x.tree));
        // overload / thành viên chọn khác Unity vì bản vá bỏ kiểm quyền truy cập (so với bản kiểm nhanh vừa biên dịch đúng luật C#)
        if (SymbolMismatch(asm, models, changesByTree) is string mismatch) throw new UnsupportedException(mismatch, Culprit.Of(blamed));
        // thành viên mới làm code KHÔNG sửa đổi chỗ gọi khi Unity biên dịch đủ (overload mới, che thành viên lớp cha...)
        if (AddedMemberRebinds(asm, changesByTree, crossForce, builtReal, scan) is string rebind) throw new UnsupportedException(rebind, Culprit.Of(blamed));
        AccessRebinds(self, models, changesByTree);
        r.Timings[asm.Name + ":verify"] = sw.ElapsedMilliseconds;
        foreach (var c in changesByTree.SelectMany(x => x.changes).Where(c => c.Kind is "const" or "defaults" or "access"))
            r.Methods.Add((c.Kind == "const" ? "~ const " : c.Kind == "access" ? "~ access " : "~ defaults ") + c.Display);
        // Chỉ đổi modifier kiểu (sealed / partial / unsafe) hoặc quyền truy cập mà không có hàm / field nào cần sinh mã IL
        if (changesByTree.All(x => x.changes.All(c => c.Kind is "typeMod" or "access")))
            return HandleNoHolderChanges();
        var addedMethodNames = changesByTree.SelectMany(x => x.changes).Where(c => c.Added && c.Kind == "method").Select(c => c.Name).ToHashSet();
        foreach (var d in deps) foreach (var mn in d.AddedMethodNames) addedMethodNames.Add(mn);
        var holderTrees = new List<SyntaxTree>();
        var holderMethods = new List<HolderMethod>();
        var crossBaseDispatch = new Dictionary<SyntaxNode, List<CrossOverrideSlot>>();
        var dispatch = OverrideDispatch(asm, changesByTree, self, crossOverrides, crossBaseDispatch);
        foreach (var (target, list) in dispatch)
            if (list.Count > 0)
                (r.Notes ??= new()).Add($"added override {string.Join(", ", list.Select(c => c.Display))}: the method it overrides is patched to dispatch by the object's type until a full compile");
        foreach (var (_, clist) in crossBaseDispatch)
            foreach (var cs in clist)
                (r.Notes ??= new()).Add($"added cross-assembly override in {cs.DerivedAsm}: {asm.Name}'s base member is patched to dispatch across assemblies until a full compile");
        var plan = Holder.Plan(changesByTree, curSeq, dispatch);
        plan.CrossDispatch = crossBaseDispatch;
        if (deps.Any(d => d.BaseDirectById.Count > 0))
        {
            plan.BaseDirectById = new Dictionary<string, string>();
            foreach (var d in deps) foreach (var (id, full) in d.BaseDirectById) plan.BaseDirectById[id] = full;
        }
        if (crossOverrides is { Count: > 0 })
        {
            var allAsmChanges = changesByTree.SelectMany(x => x.changes).ToList();
            foreach (var slot in crossOverrides)
            {
                if (!string.Equals(slot.DerivedAsm, asm.Name, StringComparison.OrdinalIgnoreCase)) continue;
                var targets = new List<(string typeName, string fullMethod, int depth)>();
                foreach (var entry in slot.DerivedEntries)
                {
                    var matched = allAsmChanges.FirstOrDefault(x => x.Override && x.Decl.Span == entry.span
                        && string.Equals(x.Decl.SyntaxTree.FilePath, entry.file, StringComparison.OrdinalIgnoreCase));
                    if (matched != null && plan.Full.TryGetValue(matched.Decl, out var fm))
                        targets.Add((entry.typeName, fm, entry.depth));
                }
                if (targets.Count > 0)
                {
                    targets.Sort((a, b2) => b2.depth.CompareTo(a.depth));
                    plan.CrossOverrideEmit.Add((slot, targets.Select(t => (t.typeName, t.fullMethod)).ToList()));
                }
            }
        }
        if (deps.Any(d => d.GlobalById.Count > 0))
        {
            plan.GlobalById = new Dictionary<string, string>();
            foreach (var d in deps) foreach (var (id, full) in d.GlobalById) plan.GlobalById[id] = full;
        }
        if (deps.Any(d => d.RedirectById.Count > 0))
        {
            plan.RedirectById = new Dictionary<string, string>();
            foreach (var d in deps) foreach (var (id, full) in d.RedirectById) plan.RedirectById[id] = full;
        }
        if (deps.Any(d => d.NonThunkedDocIds.Count > 0))
        {
            plan.NonThunkedDocIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var d in deps) foreach (var id in d.NonThunkedDocIds) plan.NonThunkedDocIds.Add(id);
        }
        if (deps.Any(d => d.UnchainedDocIds.Count > 0))
        {
            plan.UnchainedDocIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var d in deps) foreach (var id in d.UnchainedDocIds) plan.UnchainedDocIds.Add(id);
        }
        var nonThunkedAdded = new HashSet<SyntaxNode>();
        var unchainedDeclChanges = new HashSet<SyntaxNode>();
        var paramRenamedFamilies = new List<Holder.ParamRenamedFamily>();
        var paramRenamedFastNames = new HashSet<string>(StringComparer.Ordinal);
        var paramRenamedDocIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var d in deps)
        {
            foreach (var pf in d.ParamRenamedFamilies)
            {
                paramRenamedFamilies.Add(pf);
                paramRenamedFastNames.Add(pf.Name);
            }
            foreach (var pid in d.ParamRenamedDocIds) paramRenamedDocIds.Add(pid);
        }
        foreach (var (tree, changes, _) in changesByTree)
        {
            var sm = models[tree];
            foreach (var c in changes)
            {
                if (c.ParamNamesChanged && !string.IsNullOrEmpty(c.Name))
                {
                    paramRenamedFastNames.Add(c.Name);
                    if (c.Decl != null && sm.GetDeclaredSymbol(c.Decl) is IMethodSymbol prSym)
                    {
                        var extRecv = prSym.IsExtensionMethod && prSym.Parameters.Length > 0 ? prSym.Parameters[0].Type : null;
                        paramRenamedFamilies.Add(new Holder.ParamRenamedFamily(
                            prSym.Name,
                            Holder.TypeMetaName(prSym.ContainingType),
                            extRecv != null ? Holder.TypeMetaName(extRecv) : null,
                            extRecv != null && Holder.ContainsTypeParam(extRecv)));
                        if (Holder.DocId(prSym) is string prDocId) paramRenamedDocIds.Add(prDocId);
                    }
                }
                if (!c.Added || c.Override || c.DeclChange == null || c.Decl == null || c.Kind is "field" or "const" or "defaults" or "access" or "typeMod") continue;
                if (c.ThunkTarget == null)
                {
                    nonThunkedAdded.Add(c.Decl);
                    if (c.Property != null && c.Decl == c.Property) nonThunkedAdded.Add(c.Property);
                }
                var tDecl = c.Decl.AncestorsAndSelf().OfType<Microsoft.CodeAnalysis.CSharp.Syntax.BaseTypeDeclarationSyntax>().FirstOrDefault();
                var tSym = tDecl == null ? null : sm.GetDeclaredSymbol(tDecl) as INamedTypeSymbol;
                var pSym = Holder.PreResolveSym(sm, c);
                if (c.Redirect || c.InGeneric || tSym == null || pSym == null || !Holder.CanChainMethod(c, pSym, tSym))
                {
                    unchainedDeclChanges.Add(c.Decl);
                    if (c.Property != null && c.Decl == c.Property) unchainedDeclChanges.Add(c.Property);
                }
            }
        }
        if (nonThunkedAdded.Count > 0) plan.NonThunkedAdded = nonThunkedAdded;
        if (unchainedDeclChanges.Count > 0) plan.UnchainedDeclChanges = unchainedDeclChanges;
        if (paramRenamedFastNames.Count > 0)
        {
            plan.ParamRenamedFamilies = paramRenamedFamilies;
            plan.ParamRenamedFastNames = paramRenamedFastNames;
            plan.ParamRenamedDocIds = paramRenamedDocIds.Count > 0 ? paramRenamedDocIds : null;
            plan.ParamRenamedOldNames = paramRenamedFastNames;
        }
        var nonThunkOldNames = removed.Where(x => !x.change.Thunked).Select(x => x.change.PropName ?? x.change.Name).Where(s => !string.IsNullOrEmpty(s)).ToHashSet(StringComparer.Ordinal);
        if (nonThunkOldNames.Count > 0) plan.NonThunkedOldNames = nonThunkOldNames;
        plan.ConstLits = constLits.Count > 0 ? new Dictionary<string, string>(constLits) : null;
        plan.ChangedDefaults = changedDefaults.Count > 0 ? new HashSet<string>(changedDefaults) : null;
        IReadOnlyList<IAssemblySymbol> genericScan = null;
        // class generic có T tự do: bản đóng tính từ DLL game + code đang chạy khác (GenericInst); nhóm mã máy tìm được, kiểm lại sau emit
        var genericChecks = new Dictionary<string, HashSet<string>>();
        var otherRunning = RunningImages(asm, activeNames, pendingImages);
        (List<List<string>>, string) Instances(string typeMeta)
        {
            var res = GenericInstances(typeMeta, otherRunning);
            if (res.found != null)
            {
                var keys = GroupKeys(res.found);
                genericChecks[typeMeta] = keys;
                allGenericChecks[typeMeta] = keys;
            }
            r.Timings[asm.Name + ":genericInst"] = sw.ElapsedMilliseconds;
            return res;
        }
        // lambda đổi trong phần đã sửa: vá thẳng hàm lambda gốc trong DLL (Lambdas.cs). Hàm thay thế của lambda biên dịch lỗi (dạng viết lại
        // chưa hỗ trợ): bỏ riêng nó, ghi lý do, dựng lại (không làm hỏng cả bản vá)
        var lambdaCtx = new LambdaContext { Load = () => LambdaIndex.For(asm.Output, asm.Stamp), Supported = ctx.HotRef };
        // /trace tạm dùng tiền tố riêng để không ghi đè __LabChain.LatestAsm của chuỗi bản vá thật
        string chainPrefix = $"LabCodeHotPatch_{Paths.Tag}{asm.Name.Replace('.', '_')}_";
        string fastAsmName = $"LabCodeHotPatch_{Paths.Tag}{asm.Name.Replace('.', '_')}";
        string name = (activeTrace != null ? $"LabCodeHotTrace_{Paths.Tag}{asm.Name.Replace('.', '_')}_" : chainPrefix) + curSeq;
        string emitAsmName = name;
        CSharpCompilation comp;
        using var pe = new MemoryStream();
        using var pdb = new MemoryStream();
        var emitOptions = new EmitOptions(debugInformationFormat: DebugInformationFormat.PortablePdb);
        CSharpCompilation lazyOldComp = null;
        var oldModels = new Dictionary<SyntaxTree, SemanticModel>();
        SemanticModel GetOldModel(SyntaxTree ot)
        {
            if (ot == null) return null;
            if (oldModels.TryGetValue(ot, out var m)) return m;
            lazyOldComp ??= baseTemplate.AddSyntaxTrees(oldTreesByPath.Values.Distinct());
            if (!lazyOldComp.ContainsSyntaxTree(ot)) lazyOldComp = lazyOldComp.AddSyntaxTrees(ot);
            return oldModels[ot] = lazyOldComp.GetSemanticModel(ot);
        }
        for (int attempt = 0; ; attempt++)
        {
            holderTrees.Clear(); holderMethods.Clear(); lambdaCtx.Reset();
            plan.ChainSlots.Clear(); plan.EmittedSlots.Clear(); plan.EscapedDecls.Clear(); plan.EscapedDocIds.Clear();
            int fileIndex = 0;
            foreach (var (tree, changes, rel) in changesByTree)
            {
                headerReboundLambdas.TryGetValue(tree.FilePath, out var hls);
                var (text, methods) = Holder.Build(tree, models[tree], changes, curSeq, rel, addedFields, allAdded, addedMethodNames, plan, template,
                    () => genericScan ??= GenericScan(asm, template), instances: Instances, lambdas: lambdaCtx,
                    trace: activeTrace != null && string.Equals(asm.Name, activeTrace.AsmName, StringComparison.OrdinalIgnoreCase) ? activeTrace.Wrap : null,
                    headerReboundLambdaSpans: hls, getOldModel: GetOldModel, allowSwapAbi: ctx.SwapAbi);
                holderTrees.Add(CSharpSyntaxTree.ParseText(SourceText.From(text, Encoding.UTF8), parse, $"hotpatch_{curSeq}_{fileIndex++}.cs"));
                holderMethods.AddRange(methods);
            }
            if (prevEscapedSlots.Count > 0)
            {
                var emittedKeys = plan.EmittedSlots.Select(s => s.Key).ToHashSet(StringComparer.Ordinal);
                var missing = prevEscapedSlots.FirstOrDefault(s => !emittedKeys.Contains(s.Key));
                if (missing != null)
                    throw new UnsupportedException($"previously hot-patched signature of {missing.Display} changed or was removed while wrappers from an earlier patch may still reference it: needs a full compile");
            }
            string extraChainCode = null;
            var allChainSlots = plan.ChainSlots.ToList();
            if (prevRevert.Count > 0)
            {
                var currentKeys = allChainSlots.Select(s => s.slotKey).ToHashSet(StringComparer.Ordinal);
                var neededRevert = prevRevert.Where(s => !currentKeys.Contains(s.Key)).ToList();
                if (neededRevert.Count > 0)
                {
                    extraChainCode = BuildBaselineAdapters(baseTemplate, neededRevert, out var adSlots, out _, removed);
                    if (adSlots.Count > 0) allChainSlots.AddRange(adSlots);
                }
            }
            if (allChainSlots.Count > 0)
                holderTrees.Add(CSharpSyntaxTree.ParseText(SourceText.From(Holder.BuildChainTree(chainPrefix, curSeq, allChainSlots, extraChainCode), Encoding.UTF8), parse, $"hotpatch_{curSeq}_chain.cs"));
            if (plan.CrossOverrideEmit.Count > 0)
                holderTrees.Add(CSharpSyntaxTree.ParseText(SourceText.From(Holder.BuildCrossOverrideTree(plan.CrossOverrideEmit), Encoding.UTF8), parse, $"hotpatch_{curSeq}_crossov.cs"));
            // Sửa thân hàm thuần (không chuỗi slot, không trace, không liên assembly, không hàm/field/message mới): giữ tên assembly cố định trên template
            // để Roslyn dùng lại toàn bộ ReferenceManager đã gắn (~15–35 ms mỗi lượt vá); mọi trường hợp khác dùng tên duy nhất có curSeq như cũ.
            bool constantName = allChainSlots.Count == 0 && activeTrace == null && deps.Count == 0 && plan.Global.Count == 0 && plan.Redirect.Count == 0
                && plan.CrossDispatch.Count == 0 && plan.CrossOverrideEmit.Count == 0
                && plan.FieldViews.Count == 0 && plan.FieldInitDecls.Count == 0 && addedFields.Count == 0
                && !changesByTree.Any(x => x.changes.Any(c => c.Message || c.Added));
            emitAsmName = constantName ? fastAsmName : name;
            r.Timings[asm.Name + ":rewrite"] = sw.ElapsedMilliseconds;
            // biên dịch bản vá với bộ tham chiếu gọn (SlimRefs.cs) trước; không được thì bộ đủ như cũ. Có vá liên assembly (tham chiếu tới
            // bản vá / bản kiểm nhanh của assembly khác): dùng bộ đủ
            comp = null;
            EmitResult emit = null;
            var slim = deps.Count == 0 ? SlimTemplate(asm, emitTemplate, self, changesByTree, models, constantName ? emitAsmName : null) : null;
            for (int s = 0; slim != null && s < 4; s++)
            {
                comp = string.Equals(slim.AssemblyName, emitAsmName, StringComparison.Ordinal)
                    ? slim.AddSyntaxTrees(holderTrees)
                    : slim.AddSyntaxTrees(holderTrees).WithAssemblyName(emitAsmName);
                pe.SetLength(0); pdb.SetLength(0);
                emit = comp.Emit(pe, pdb, options: emitOptions);
                if (emit.Success) break;
                slim = WithMissingRefs(slim, emit, emitTemplate, constantName ? emitAsmName : null);
            }
            if (emit?.Success == true) r.Timings[asm.Name + ":slimRefs"] = comp.References.Count();
            else
            {
                var fullBase = constantName && deps.Count == 0 && ntRefs.Count == 0 ? EmitTemplateFor(emitTemplate, emitAsmName) : emitTemplate;
                comp = string.Equals(fullBase.AssemblyName, emitAsmName, StringComparison.Ordinal)
                    ? fullBase.AddSyntaxTrees(holderTrees)
                    : fullBase.AddSyntaxTrees(holderTrees).WithAssemblyName(emitAsmName);
                pe.SetLength(0); pdb.SetLength(0);
                emit = comp.Emit(pe, pdb, options: emitOptions);
            }
            r.Timings[asm.Name + ":emit"] = sw.ElapsedMilliseconds;
            if (emit.Success) break;
            var errors2 = emit.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
            // lỗi nằm trong hàm thay thế của lambda -> bỏ hàm đó (lambda gốc giữ code cũ, ghi rõ) rồi dựng lại. Lỗi ở chỗ khác: biên dịch đủ
            var bad = new Dictionary<int, string>();
            bool other = false;
            foreach (var d in errors2)
            {
                var hm = LambdaOf(d, holderMethods);
                if (hm != null && hm.MustDetourReason == null) bad.TryAdd(hm.Lambda.Token, "its replacement did not compile: " + d.GetMessage());
                else other = true;
            }
            if (other || bad.Count == 0 || attempt >= 2)
            {
                // có thể là lỗi thật của người sửa, có thể là chỗ viết lại chưa đúng: để Unity biên dịch đủ cho chắc. Lỗi nằm trong hàm thay thế
                // của thay đổi nào thì thay đổi đó là thủ phạm (áp một phần vẫn vá được phần còn lại)
                var errs = errors2.Take(5).Select(Format);
                var owners = errors2.Select(d => HolderOf(d, holderMethods)).ToList();
                var culprits = owners.All(o => o != null) ? owners.Select(o => Culprit.Of(o.Change)).Where(c => c != null).GroupBy(c => c.Key).Select(g => g.First()).ToList() : new List<Culprit>();
                throw new UnsupportedException("compiling the patch failed: " + string.Join(" | ", errs), culprits.FirstOrDefault()) { More = culprits.Skip(1).ToList() };
            }
            foreach (var (tok, why) in bad) lambdaCtx.Skip[tok] = why;
        }
        // bản vá gắn tên theo DLL gốc: tên nào gắn khác mã nguồn hiện tại (thành viên vừa xóa / đổi chữ ký còn trong DLL...) -> biên dịch đủ
        if (HolderBindings(asm, comp, holderTrees, holderMethods, models, changesByTree, depAsmNames) is string bound) throw new UnsupportedException(bound, Culprit.Of(blamed));
        // code của chính bản vá tạo bản đóng mới (new Box<long>() trong hàm vừa sửa): mã máy của bản đó chưa được vá -> biên dịch đủ
        var peBytes = pe.ToArray();
        foreach (var (typeMeta, keys) in genericChecks)
        {
            var (after, why) = GenericInstances(typeMeta, otherRunning.Append(peBytes));
            if (after == null) throw new UnsupportedException($"the patch itself makes closed versions of {GenericInst.Short(typeMeta)} that cannot all be found: {why}");
            var extra = GroupKeys(after).Except(keys).ToList();
            if (extra.Count > 0) throw new UnsupportedException($"the patch uses a new closed version of {GenericInst.Short(typeMeta)} (type arguments {extra[0]}) whose machine code was not compiled yet: needs a full compile");
        }
        var pv = BuildPatchView(asm, emitAsmName, newTrees, plan, addedFields.Values); // eval thấy hàm / field mới sau khi bản vá được commit
        if (stagedViews != null)
        {
            if (pv != null) stagedViews[asm.Name] = pv;
            else stagedViews.Remove(asm.Name);
        }
        r.Timings[asm.Name + ":bindcheck"] = sw.ElapsedMilliseconds;

        cpOut.PatchImage = peBytes;
        cpOut.PatchAsmName = emitAsmName;
        foreach (var mn in changesByTree.SelectMany(x => x.changes).Where(c => c.Added && c.Kind == "method").Select(c => c.Name))
            cpOut.AddedMethodNames.Add(mn);
        foreach (var (decl, full) in plan.Global)
        {
            if (!models.TryGetValue(decl.SyntaxTree, out var dm)) continue;
            var sym = dm.GetDeclaredSymbol(decl);
            if (sym is IPropertySymbol ep && ep.GetMethod != null) sym = ep.GetMethod;
            if (sym is IMethodSymbol ms && Holder.DocId(ms) is string docId)
            {
                cpOut.GlobalById[docId] = full;
                if (plan.NonThunkedAdded?.Contains(decl) == true) cpOut.NonThunkedDocIds.Add(docId);
                if (plan.UnchainedDeclChanges?.Contains(decl) == true) cpOut.UnchainedDocIds.Add(docId);
            }
        }
        foreach (var (decl, full) in plan.Redirect)
        {
            if (!models.TryGetValue(decl.SyntaxTree, out var dm)) continue;
            if (dm.GetDeclaredSymbol(decl) is IMethodSymbol rms && rms.DeclaredAccessibility != Accessibility.Private && Holder.DocId(rms) is string rdocId)
                cpOut.RedirectById[rdocId] = full;
        }
        foreach (var (decl, clist) in plan.CrossDispatch)
        {
            if (plan.BaseDirect.TryGetValue(decl, out var baseBodyFull))
                foreach (var cs in clist)
                    if (!string.IsNullOrEmpty(cs.BaseDocId)) cpOut.BaseDirectById[cs.BaseDocId] = baseBodyFull;
        }
        if (plan.ParamRenamedFamilies != null)
            cpOut.ParamRenamedFamilies.AddRange(plan.ParamRenamedFamilies);
        if (plan.ParamRenamedDocIds != null)
            foreach (var pid in plan.ParamRenamedDocIds) cpOut.ParamRenamedDocIds.Add(pid);
        var prevEscapedKeySet = prevEscapedSlots.Select(s => s.Key).ToHashSet(StringComparer.Ordinal);
        foreach (var slot in plan.EmittedSlots)
            slot.Escaped = prevEscapedKeySet.Contains(slot.Key) || slot.DeclNode != null && plan.EscapedDecls.Contains(slot.DeclNode);
        if (plan.EscapedDocIds.Count > 0 && r.CommittedSlots != null)
            foreach (var slotList in r.CommittedSlots.Values)
                foreach (var ds in slotList)
                    if (ds.DocId != null && plan.EscapedDocIds.Contains(ds.DocId))
                        ds.Escaped = true;
        if (activeTrace == null)
            (r.CommittedSlots ??= new(StringComparer.OrdinalIgnoreCase))[AsmStampKey(asm)] = plan.EmittedSlots.ToList();

        var patch = new AsmPatch
        {
            Id = $"{Paths.Tag}{asm.Name}-{NextPatchOrder()}", Assembly = asm.Name, Stamp = asm.Stamp,
            DllBytes = peBytes, PdbBytes = pdb.ToArray(),
            Fields = plan.FieldViews.Count > 0 ? plan.FieldViews.Select(v => new HotFieldView
            {
                Type = v.Type, Name = v.Name, Holder = v.Holder, Read = v.Read, Write = v.Write, FieldType = v.FieldType,
                Header = v.Header, Tooltip = v.Tooltip, RangeMin = v.RangeMin, RangeMax = v.RangeMax, Hide = v.Hide,
            }).ToList() : null,
        };
        foreach (var hm in holderMethods)
        try
        {
            if (hm.Body)
            {
                // thân của hàm điều phối (gọi từ hàm điều phối / base.X()) hay hàm generic chuyển hướng (chỗ gọi gọi thẳng): không vá vào đâu
                if (hm.Change.Redirect) r.Methods.Add((hm.Change.Added ? "+ " : "") + hm.Change.Display + " (generic: callers now call the new version)");
                continue;
            }
            if (hm.Lambda != null)
            {
                // hàm lambda gốc trong DLL -> hàm thay thế (delegate đã đăng ký chạy code mới). Chỉ gọi qua delegate: không bị inline
                patch.Methods.Add(new PatchMethod { Token = hm.Lambda.Token, Name = hm.Lambda.UserType + "::" + hm.Lambda.Name, Holder = hm.HolderType, Patch = hm.Name });
                continue;
            }
            string disp = hm.Change.DeclChange != null && hm.Change.Property is Microsoft.CodeAnalysis.CSharp.Syntax.PropertyDeclarationSyntax pp
                ? hm.Change.TypeName + "::" + pp.Identifier.Text
                : hm.Change.Display;
            bool again = true;
            if (!hm.IsThunk)
            {
                if (hm.Change.Message) CheckMessage(hm, asm, emitAsmName, r); // Unity message mới: bridge gọi thay (NewMessages.cs, Messages.cs)
                var shown = hm.Change.DeclChange != null ? "~ decl " + disp : (hm.Change.Added ? "+ " : "") + hm.Change.Display;
                again = r.Methods.Contains(shown); // hàm của class generic: vài đích vá (mỗi bản kiểu giá trị một), liệt kê một lần
                if (!again) r.Methods.Add(shown);
                if (hm.Change.DeclChange != null)
                {
                    if (!(r.Notes?.Any(n => n.StartsWith(disp + ": ", StringComparison.Ordinal)) == true))
                        (r.Notes ??= new()).Add($"{disp}: {hm.Change.DeclChange}");
                    bool asyncOrIter = hm.Self.IsAsync || Holder.ContainsYield(hm.Change.Decl)
                                       || hm.Change.OldScopes?.Any(os => (os as Microsoft.CodeAnalysis.CSharp.Syntax.MethodDeclarationSyntax)?.Modifiers.Any(SyntaxKind.AsyncKeyword) == true || Holder.ContainsYield(os)) == true;
                    if (hm.Change.Kind != "ctor" && asyncOrIter)
                    {
                        r.Coroutines ??= new();
                        if (!r.Coroutines.Contains(disp)) r.Coroutines.Add(disp);
                    }
                }
                if (hm.Change.Added)
                {
                    if (hm.Change.DeclChange == null && hm.Change.Kind != "ctor" && (hm.Self.IsAsync || Holder.ContainsYield(hm.Change.Decl)))
                    {
                        r.Coroutines ??= new();
                        if (!r.Coroutines.Contains(hm.Change.Display)) r.Coroutines.Add(hm.Change.Display);
                    }
                    continue; // hàm mới: không có hàm gốc để chuyển hướng (thunk của hàm cũ xử lý ở lượt hm.IsThunk)
                }
            }
            var target = FindOriginal(comp, hm) ?? throw new UnsupportedException($"{hm.Change.Display} not found in {asm.Name}.dll");
            // IL weaver / ILPostProcessor đã viết lại hàm gốc (IL dùng thứ mã nguồn không có): bản vá từ C# sẽ mất phần đó (Weave.cs)
            if (Woven(asm, target.MetadataToken, hm.Change.OldScopes == null ? null : string.Join("\n", hm.Change.OldScopes.Select(n => (n is Microsoft.CodeAnalysis.CSharp.Syntax.EqualsValueClauseSyntax ? n.Parent : n).ToFullString()))) is string woven)
                throw new UnsupportedException($"{hm.Change.Display}: {woven}", Culprit.Of(hm.Change));
            string checkInline = null;
            if (release && !(inlineSkipCheck != null && inlineSkipCheck.Contains((asm.Name, target.MetadataToken))))
            {
                called ??= InlineScan.CalledDirectly(ctx.Assemblies.Where(Editable).Select(a => (a.Output, a.Stamp)));
                // cài interface tường minh / hàm của class generic: BurstScan.Calls không ghi lời gọi trên TypeSpec (kiểu generic đã đóng) hay
                // qua interface -> coi như có chỗ gọi (Unity kiểm bit inline lúc áp)
                var (inlPe, inlMd) = OpenAsmPe(asm);
                var why = InlineScan.Reason(inlPe, inlMd, target.MetadataToken, hm.Change.TypeName + "::" + hm.Change.Name, hm.Change.Iface || hm.Change.InGeneric ? null : called);
                // hàm ngắn có chỗ gọi: chưa chắc đã bị chép. Bridge mới kiểm được lúc áp (bit inline_info của Mono): chưa từng bị chép thì
                // vá được (bật NoInlining trước, từ đó không chỗ nào chép được nữa); bridge cũ thì biên dịch đủ cho chắc
                if (why != null && !ctx.InlineCheck)
                    throw new UnsupportedException($"{hm.Change.Display} {why} and has direct callers: the Editor is in Release mode, so the JIT may have inlined it into callers and the patch would not take effect " +
                                                   "(in Debug mode every method can be hot-patched)");
                checkInline = why;
            }
            // hàm vòng đời của MonoBehaviour: băm chuỗi token thân mới + thân trong mốc, Unity so với bản đang chạy để biết thân THẬT SỰ đổi
            // (lúc Play: tắt / bật lại component khi OnEnable / OnDisable đổi, báo Awake / Start đã chạy bản cũ; HotLifecycle.cs)
            string life = null, lifeBase = null;
            if (hm.Self.Name is "Awake" or "Start" or "OnEnable" or "OnDisable" && hm.Self.Parameters.Length == 0 && !hm.Self.IsStatic
                && DerivesFrom(hm.Self.ContainingType, "UnityEngine.MonoBehaviour") && hm.Change.Decl != null)
            {
                life = TokenHash(hm.Change.Decl);
                lifeBase = hm.Change.OldScopes?.Count > 0 ? TokenHash(hm.Change.OldScopes[0]) : null;
            }
            patch.Methods.Add(new PatchMethod { Token = target.MetadataToken, Name = hm.Change.TypeName + "::" + target.MetadataName, Holder = hm.HolderType, Patch = hm.Name, CheckInline = checkInline, TypeArgs = hm.TypeArgs, Life = life, LifeBase = lifeBase,
                Body = hm.Change.Decl != null ? TokenHash(hm.Change.Decl) : null, SwapAbi = hm.SwapAbi ? true : (bool?)null });
            if (again) continue; // ghi chú đã có từ đích vá trước của cùng hàm
            // lưu ý vòng đời: Unity đã gọi Awake / Start / OnEnable cho object đang có; coroutine / async đang chạy giữ code cũ (trừ khi đã detour MoveNext)
            if (hm.Self.Name is "Awake" or "Start" or "OnEnable" && hm.Self.Parameters.Length == 0 && DerivesFrom(hm.Self.ContainingType, "UnityEngine.MonoBehaviour"))
                (r.Lifecycle ??= new()).Add(hm.Change.Display);
            if (hm.Change.Kind != "ctor" && (hm.Self.IsAsync || Holder.ContainsYield(hm.Change.Decl)))
            {
                if (lambdaCtx.LiveCoroutines.Contains(hm.Change.Display))
                    (r.Notes ??= new()).Add($"{disp}: live coroutine MoveNext() patched in place (running coroutines pick up the new code on the next step)");
                else
                {
                    r.Coroutines ??= new();
                    if (!r.Coroutines.Contains(disp)) r.Coroutines.Add(disp);
                }
            }
            if (hm.Change.Kind == "ctor")
                (r.Notes ??= new()).Add($"{hm.Change.Display}: objects created from now on use the new constructor / field initializers; " +
                                        "existing objects keep their state (Unity-serialized fields keep their saved values, as after a full compile)");
        }
        catch (UnsupportedException e) when (e.Culprit == null) { e.Culprit = Culprit.Of(hm.Change); throw; }
        // lambda: vá thẳng hàm gốc (delegate đã đăng ký chạy code mới), hoặc lý do không vá được
        if (lambdaCtx.Detoured.Count > 0)
            (r.Notes ??= new()).Add($"lambdas patched in place ({string.Join(", ", lambdaCtx.Detoured.Take(6))}{(lambdaCtx.Detoured.Count > 6 ? ", ..." : "")}): delegates registered before the patch (AddListener, +=, stored in fields) run the new code");
        foreach (var m in lambdaCtx.Missed.Distinct())
            (r.Notes ??= new()).Add($"{m}: delegates registered before the patch keep running the OLD lambda until registered again (call the method again, re-enter Play) or a full compile");
        r.Lambdas ??= new();
        r.Lambdas.AddRange(lambdaCtx.Detoured);
        pendingImages[asm.Name] = peBytes;
        r.Timings[asm.Name + ":done"] = sw.ElapsedMilliseconds;
        return patch;
    }

    // thay đổi mà lần kiểm gần nhất (SymbolMismatch / HolderBindings / AddedMemberRebinds) thấy sai: thủ phạm khi áp một phần
    Change blamed;

    // lỗi biên dịch nằm trong hàm thay thế nào -> hàm đó (cả hàm điều phối / thân generic / _impl), null: không
    static HolderMethod HolderOf(Diagnostic d, List<HolderMethod> holderMethods)
    {
        var md = d.Location.SourceTree?.GetRoot().FindNode(d.Location.SourceSpan, getInnermostNodeForTie: true)?.AncestorsAndSelf().OfType<Microsoft.CodeAnalysis.CSharp.Syntax.MethodDeclarationSyntax>().FirstOrDefault();
        return md == null ? null : holderMethods.FirstOrDefault(h => h.Name == md.Identifier.Text || h.ImplName == md.Identifier.Text);
    }

    // Xác định các hàm cũ trong DLL có thể detour sang một thunk gọi hàm mới (void -> T cùng tham số, hoặc instance -> static cùng kiểu trả về / void -> T)
    static void ResolveMethodThunks(CSharpCompilation dllComp, CSharpCompilation selfComp, List<(Change change, SyntaxTree newTree)> removed)
    {
        static string Sig(ITypeSymbol t) => t.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        foreach (var (rem, _) in removed)
        {
            if (rem.PairedAdded is not { } added || rem.IsStruct || added.IsStruct) continue;
            if (rem.IsStatic && !added.IsStatic) continue; // static -> instance: hàm cũ không nhận @this nên không tạo thunk được
            if (added.Decl?.SyntaxTree == null || !selfComp.ContainsSyntaxTree(added.Decl.SyntaxTree)) continue;
            var newSym = selfComp.GetSemanticModel(added.Decl.SyntaxTree).GetDeclaredSymbol(added.Decl) as IMethodSymbol;
            if (newSym == null || newSym.Arity != 0 || newSym.ReturnsByRef || newSym.ReturnsByRefReadonly) continue;
            var dllType = dllComp.GetTypeByMetadataName(rem.TypeName);
            if (dllType == null || !dllType.Locations.All(l => l.IsInMetadata) || dllType.IsValueType) continue;
            var oldTarget = dllType.GetMembers(rem.Name).OfType<IMethodSymbol>().FirstOrDefault(m =>
                m.IsStatic == rem.IsStatic && m.Arity == 0 && m.ExplicitInterfaceImplementations.IsEmpty
                && !m.ReturnsByRef && !m.ReturnsByRefReadonly && m.Parameters.Length == newSym.Parameters.Length
                && m.Parameters.Zip(newSym.Parameters).All(x => x.First.RefKind == x.Second.RefKind && Sig(x.First.Type) == Sig(x.Second.Type)));
            if (oldTarget == null) continue;
            if (!oldTarget.ReturnsVoid && Sig(oldTarget.ReturnType) != Sig(newSym.ReturnType)) continue;
            if (!oldTarget.ReturnsVoid && Holder.HiddenType(newSym.ReturnType) && newSym.ReturnType.IsValueType && Holder.HiddenEnum(newSym.ReturnType) == null) continue;
            if (newSym.Parameters.Any(p => Holder.HiddenType(p.Type) && ((p.Type.IsValueType && Holder.HiddenEnum(p.Type) == null) || p.RefKind != RefKind.None))) continue;
            rem.Thunked = true;
            added.ThunkTarget = oldTarget;
        }
    }

    // Dựng / dùng chung 1 oldComp (bằng ReplaceSyntaxTree thay vì Remove+Add) cho mọi pha kiểm ngữ nghĩa bản mốc
    internal CSharpCompilation GetSharedOldComp(AsmInfo asm, AsmBaseline b, CSharpCompilation real, Dictionary<string, SyntaxTree> realTrees,
        IEnumerable<string> editedPaths, CSharpParseOptions parse, Dictionary<string, (SyntaxTree oldTree, SyntaxTree newTree)> parsedEdited,
        Dictionary<string, SyntaxTree> oldTreeMap, ref CSharpCompilation sharedOldComp)
    {
        if (sharedOldComp != null) return sharedOldComp;
        var comp = real;
        var toAdd = new List<SyntaxTree>();
        var toRemove = new List<SyntaxTree>();
        var pathSet = editedPaths is HashSet<string> hs ? hs : editedPaths.ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (oldTreeMap != null)
            foreach (var ok in oldTreeMap.Keys)
                pathSet.Add(ok);
        foreach (var p in pathSet)
        {
            SyntaxTree ot = null;
            if (oldTreeMap != null && oldTreeMap.TryGetValue(p, out var existing)) ot = existing;
            else if (parsedEdited != null && parsedEdited.TryGetValue(p, out var pe)) ot = pe.oldTree;
            else if (b != null && b.Files.TryGetValue(p, out var est) && Baselines.TextOf(est, p, out _) is string oldTxt)
                ot = CSharpSyntaxTree.ParseText(SourceText.From(oldTxt, Encoding.UTF8), parse, p);
            if (ot != null && oldTreeMap != null) oldTreeMap[p] = ot;
            if (realTrees != null && realTrees.TryGetValue(p, out var rt))
            {
                if (ot != null) comp = comp.ReplaceSyntaxTree(rt, ot);
                else toRemove.Add(rt);
            }
            else if (ot != null)
                toAdd.Add(ot);
        }
        if (toRemove.Count > 0) comp = comp.RemoveSyntaxTrees(toRemove);
        if (toAdd.Count > 0) comp = comp.AddSyntaxTrees(toAdd);
        return sharedOldComp = comp;
    }

    // Kiểm tra ngữ nghĩa khi tách / chuyển thành viên sang tệp partial mới (so phần đầu kiểu, chữ ký CLR + attribute + ràng buộc, biểu thức thân và [CallerFilePath])
    void CheckMovedPartialMembers(AsmInfo asm, List<SyntaxDiff.MovedMember> moved, HashSet<string> targetKeys, List<SyntaxTree> oldGroupTrees, HashSet<string> groupedFiles,
        Dictionary<string, SyntaxTree> oldTreesByPath, ref CSharpCompilation sharedOldComp)
    {
        CSharpCompilation real;
        lock (checkLock)
        {
            if (!checks.TryGetValue(asm.Name, out var st) || st.Last == null)
                throw new UnsupportedException("moved member to a partial file, but the quick check could not run to verify its bindings: needs a full compile");
            real = st.Last;
        }
        var realTrees = real.SyntaxTrees.Where(t => !string.IsNullOrEmpty(t.FilePath))
            .GroupBy(t => t.FilePath, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        foreach (var ogt in oldGroupTrees)
            if (!string.IsNullOrEmpty(ogt.FilePath)) oldTreesByPath.TryAdd(ogt.FilePath, ogt);
        var oldComp = GetSharedOldComp(asm, null, real, realTrees, groupedFiles, ParseOptions(asm), null, oldTreesByPath, ref sharedOldComp);

        static IEnumerable<INamedTypeSymbol> SelfAndNested(INamedTypeSymbol root)
        {
            if (root == null) yield break;
            yield return root;
            foreach (var n in root.GetTypeMembers())
                foreach (var x in SelfAndNested(n)) yield return x;
        }
        static string MetaOf(INamedTypeSymbol t) => t.ContainingType != null
            ? MetaOf(t.ContainingType) + "+" + t.MetadataName
            : t.ContainingNamespace is { IsGlobalNamespace: false } ns ? ns.ToDisplayString() + "." + t.MetadataName : t.MetadataName;
        if (targetKeys != null)
            foreach (var tk in targetKeys)
            {
                var oldRootType = oldComp.GetTypeByMetadataName(tk);
                var newRootType = real.GetTypeByMetadataName(tk);
                if (oldRootType == null || newRootType == null || oldRootType.Locations.All(l => l.IsInMetadata)) continue;
                var newNestedMap = SelfAndNested(newRootType).ToDictionary(MetaOf, x => x, StringComparer.Ordinal);
                foreach (var otSym in SelfAndNested(oldRootType))
                {
                    if (!newNestedMap.TryGetValue(MetaOf(otSym), out var ntSym)) continue;
                    var oTree = otSym.Locations.FirstOrDefault(l => l.IsInSource)?.SourceTree;
                    var nTree = ntSym.Locations.FirstOrDefault(l => l.IsInSource)?.SourceTree;
                    if (TypeHeaderSemKey(otSym, oTree) != TypeHeaderSemKey(ntSym, nTree))
                        throw new UnsupportedException($"split partial type {MetaOf(otSym)} across files where different using / namespace context changes its base types, attributes, or generic constraints: needs a full compile",
                            new Culprit { File = groupedFiles.FirstOrDefault(), Type = MetaOf(otSym) });
                }
            }

        foreach (var mv in moved)
        {
            string nmFile = mv.NewDecl.SyntaxTree.FilePath;
            var culprit = new Culprit { File = nmFile, Type = mv.TypeName, Member = mv.MemberKey };
            if (!realTrees.TryGetValue(nmFile, out var rt))
                throw new UnsupportedException($"moved {mv.What} in {mv.TypeName} to {Paths.Rel(nmFile)}, which is not in the quick check build: needs a full compile", culprit);
            var realDecl = rt.GetRoot().FindNode(mv.NewDecl.Span, getInnermostNodeForTie: true)?.AncestorsAndSelf()
                .FirstOrDefault(n => n.Span == mv.NewDecl.Span && n.RawKind == mv.NewDecl.RawKind);
            if (realDecl == null)
                throw new UnsupportedException($"moved {mv.What} in {mv.TypeName} to {Paths.Rel(nmFile)}: needs a full compile", culprit);
            var oldModel = oldComp.GetSemanticModel(mv.OldDecl.SyntaxTree);
            var realModel = real.GetSemanticModel(rt);
            var oldSym = oldModel.GetDeclaredSymbol(mv.OldDecl);
            var newSym = realModel.GetDeclaredSymbol(realDecl);
            if ((oldSym == null) != (newSym == null) || oldSym != null && MoveDeclKey(oldSym, mv.OldDecl.SyntaxTree) != MoveDeclKey(newSym, rt))
                throw new UnsupportedException($"moved {mv.What} in {mv.TypeName} to {Paths.Rel(nmFile)}, where different using / namespace / preprocessor context changes its signature or attributes: needs a full compile", culprit);
            if (oldSym == null && FileHeaderKey(mv.OldDecl.SyntaxTree.GetRoot()) != FileHeaderKey(rt.GetRoot()))
                throw new UnsupportedException($"moved {mv.What} in {mv.TypeName} to {Paths.Rel(nmFile)} with different using / preprocessor directives: needs a full compile", culprit);
            if (!mv.SameBody) continue;
            if (!MemberBodySemanticsMatch(oldModel, mv.OldDecl, realModel, realDecl, checkCallerLocation: true, out var diffExpr))
            {
                if (diffExpr == "[CallerFilePath] / [CallerLineNumber]")
                    throw new UnsupportedException($"moved {mv.What} in {mv.TypeName} to {Paths.Rel(nmFile)}, which uses [CallerFilePath] / [CallerLineNumber]: needs a full compile", culprit);
                throw new UnsupportedException($"moved {mv.What} in {mv.TypeName} to {Paths.Rel(nmFile)}, where different using / namespace / preprocessor context changes what `{diffExpr}` binds to: needs a full compile", culprit);
            }
        }
    }

    // lỗi biên dịch nằm trong hàm thay thế của lambda (Lambdas.cs) -> hàm đó, null: không
    static HolderMethod LambdaOf(Diagnostic d, List<HolderMethod> holderMethods)
    {
        var md = d.Location.SourceTree?.GetRoot().FindNode(d.Location.SourceSpan, getInnermostNodeForTie: true)?.AncestorsAndSelf().OfType<Microsoft.CodeAnalysis.CSharp.Syntax.MethodDeclarationSyntax>().FirstOrDefault();
        return md == null ? null : holderMethods.FirstOrDefault(h => h.Lambda != null && h.Name == md.Identifier.Text);
    }

    // Kiểm các thay đổi modifier kiểu (typeMod): ghi nhận kết quả, chặn khi bỏ sealed mà có lớp kế thừa (kiểu trong bộ nhớ vẫn sealed)
    // hoặc khi code đọc Type.IsSealed lúc chạy
    void CheckTypeModChanges(AsmInfo asm, List<(SyntaxTree tree, List<Change> changes, string rel)> changesByTree, CSharpCompilation comp,
        List<string> extraSources, PatchResult r)
    {
        var typeMods = changesByTree.SelectMany(x => x.changes).Where(c => c.Kind == "typeMod").ToList();
        if (typeMods.Count == 0) return;
        foreach (var tc in typeMods)
        {
            if (!r.Methods.Contains("~ type " + tc.Display)) r.Methods.Add("~ type " + tc.Display);
            if (tc.DeclChange != null)
            {
                r.Notes ??= new();
                string note = $"{tc.Display}: {tc.DeclChange}";
                if (!r.Notes.Contains(note)) r.Notes.Add(note);
            }
            if (!tc.SealedAdded && !tc.SealedRemoved) continue;
            var dependents = ctx.Assemblies.Where(a => a == asm || Editable(a) && a.References.Any(x => string.Equals(x, asm.Output, StringComparison.OrdinalIgnoreCase))).ToList();
            foreach (var a in dependents)
            {
                var srcs = a == asm && extraSources != null ? a.Sources.Concat(extraSources) : a.Sources;
                foreach (var s in srcs)
                {
                    if (!File.Exists(s)) continue;
                    if (TextOf(s).Contains(".IsSealed", StringComparison.Ordinal))
                        throw new UnsupportedException($"changed sealed modifier on {tc.TypeName}, and {Paths.Rel(s)} inspects Type.IsSealed at run time (the loaded metadata keeps the old flag until a full compile)", Culprit.Of(tc));
                }
            }
            if (tc.SealedRemoved)
            {
                var targetSym = comp.GetTypeByMetadataName(tc.TypeName);
                string shortName = tc.TypeName.Split('.', '+').Last().Split('`')[0];
                foreach (var st in comp.SyntaxTrees)
                {
                    if (!st.GetText().ToString().Contains(shortName, StringComparison.Ordinal)) continue;
                    var sm = comp.GetSemanticModel(st);
                    foreach (var td in st.GetRoot().DescendantNodes().OfType<Microsoft.CodeAnalysis.CSharp.Syntax.TypeDeclarationSyntax>())
                    {
                        if (td.BaseList == null) continue;
                        var dsym = sm.GetDeclaredSymbol(td) as INamedTypeSymbol;
                        for (var bt = dsym?.BaseType; bt != null; bt = bt.BaseType)
                            if (targetSym != null && SymbolEqualityComparer.Default.Equals(bt.OriginalDefinition, targetSym.OriginalDefinition)
                                || bt.ToDisplayString() == tc.TypeName.Replace('+', '.'))
                                throw new UnsupportedException($"removed sealed from {tc.TypeName}, and {dsym.Name} derives from it (the runtime type in memory is still sealed until a full compile)", Culprit.Of(tc));
                    }
                }
            }
        }
    }

    // băm chuỗi token (bỏ chú thích / khoảng trắng): thân "không đổi" theo đúng luật so thân hàm của SyntaxDiff
    static string TokenHash(SyntaxNode n)
    {
        var text = string.Join(" ", n.DescendantTokens().Select(t => t.Text));
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(text)), 0, 12);
    }

    static bool DerivesFrom(INamedTypeSymbol t, string baseName)
    {
        for (var b = t; b != null; b = b.BaseType)
            if (b.ToDisplayString() == baseName) return true;
        return false;
    }

    // hàm gốc trong DLL cùng tên + cùng kiểu tham số với hàm trong file mới
    static IMethodSymbol FindOriginal(CSharpCompilation comp, HolderMethod hm)
    {
        var type = comp.GetTypeByMetadataName(hm.Change.TypeName);
        if (type == null || !type.Locations.All(l => l.IsInMetadata)) return null;
        string Sig(ITypeSymbol t) => t.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        // cài interface tường minh: tên đã gồm interface; so thêm hàm interface được cài (hai interface trùng tên hàm, hàm thường cùng tên)
        string Impl(IMethodSymbol m) => string.Join(";", m.ExplicitInterfaceImplementations.Select(x => Sig(x.ContainingType) + "." + x.Name));
        return type.GetMembers(hm.Self.Name).OfType<IMethodSymbol>().FirstOrDefault(m =>
            m.IsStatic == hm.Self.IsStatic && m.Parameters.Length == hm.Self.Parameters.Length && m.Arity == hm.Self.Arity &&
            Sig(m.ReturnType) == Sig(hm.Self.ReturnType) && Impl(m) == Impl(hm.Self) &&
            m.Parameters.Zip(hm.Self.Parameters).All(x => x.First.RefKind == x.Second.RefKind && Sig(x.First.Type) == Sig(x.Second.Type)));
    }

    static string Format(Diagnostic d)
    {
        var span = d.Location.GetMappedLineSpan();
        var path = span.HasMappedPath ? span.Path : d.Location.SourceTree?.FilePath ?? "";
        var shown = Path.IsPathRooted(path) ? Paths.Rel(path) : path.Replace('\\', '/');
        return $"{shown}({span.StartLinePosition.Line + 1},{span.StartLinePosition.Character + 1}): error {d.Id}: {d.GetMessage()}";
    }

    // tham chiếu dùng chung cho phần vá, eval và kiểm nhanh (kiểm nhanh làm nóng trên luồng nền nên phải khóa)
    // class generic có tham số kiểu tự do (Holder.GenericMethod): lớp con có thể ở assembly này hoặc assembly tham chiếu nó (Editor,
    // Assembly-CSharp...): dò hết. Không lấy được symbol của assembly nào -> rỗng (không chắc đủ -> biên dịch đủ)
    IReadOnlyList<IAssemblySymbol> GenericScan(AsmInfo asm, CSharpCompilation template)
    {
        static bool Same(string a, string b)
        {
            try { return string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase); } catch (Exception ex) { Log.Swallow("Patcher.SamePath", ex); return false; }
        }
        var list = new List<IAssemblySymbol>();
        foreach (var a in ctx.Assemblies.Where(x => x == asm || x.References.Any(r => Same(r, asm.Output))))
        {
            if (!File.Exists(a.Output)) continue; // chưa biên dịch lần nào: không có lớp con nào đang chạy
            var comp = a == asm ? template : Template(a);
            var reference = comp.References.FirstOrDefault(r => PathOf(r) is string rp && Same(rp, a.Output));
            if (reference == null || comp.GetAssemblyOrModuleSymbol(reference) is not IAssemblySymbol s) return null;
            list.Add(s);
        }
        foreach (var nr in NewTypeRefs())
            if (template.GetAssemblyOrModuleSymbol(nr) is IAssemblySymbol ns) list.Add(ns);
        return list;
    }

    // bản vá mới nhất của từng assembly (ảnh DLL; mỗi bản vá gồm mọi thay đổi của assembly từ lần biên dịch đủ): code trong đó có thể tạo
    // bản đóng của class generic mà DLL Unity biên dịch không có. Xóa khi Unity biên dịch đủ
    readonly Dictionary<string, byte[]> patchImages = new(StringComparer.OrdinalIgnoreCase);

    IEnumerable<byte[]> NewTypeImages() => EffectiveNewGens() is { } map ? map.Values.Select(g => g.Dll).Where(d => d != null) : Enumerable.Empty<byte[]>();

    // code đang chạy không do Unity biên dịch của các assembly khác còn đang sửa (ưu tiên ảnh vừa emit ở lượt này) + kiểu mới
    List<byte[]> RunningImages(AsmInfo except, HashSet<string> activeNames, Dictionary<string, byte[]> pendingImages) =>
        activeNames.Where(n => !string.Equals(n, except.Name, StringComparison.OrdinalIgnoreCase))
            .Select(n => pendingImages.TryGetValue(n, out var p) ? p : patchImages.GetValueOrDefault(n))
            .Where(img => img != null)
            .Concat(NewTypeImages())
            .ToList();

    // bridge (UnityLab.Editor...) dùng MakeGenericType để vá, không tạo bản đóng nào của kiểu game
    static bool BridgeAsm(AsmInfo a) => a.Name.StartsWith("UnityLab.", StringComparison.Ordinal) || a.Name.StartsWith("LabCode.PsdUiBridge", StringComparison.Ordinal);

    // mọi bản đóng của kiểu generic typeMeta (GenericInst.Find): DLL game = mọi assembly Unity biên dịch (trừ bridge); DLL ngoài game =
    // tham chiếu dựng sẵn nằm trong project hoặc package nguồn (Assets/Plugins, PackageCache, file:...). DLL của Unity / .NET không tham chiếu được assembly game
    (List<List<string>> found, string why) GenericInstances(string typeMeta, IEnumerable<byte[]> extras)
    {
        var outputs = new HashSet<string>(ctx.Assemblies.Select(a => a.Output), StringComparer.OrdinalIgnoreCase);
        var game = ctx.Assemblies.Where(a => !BridgeAsm(a) && File.Exists(a.Output))
            .Select(a => (a.Output, File.GetLastWriteTimeUtc(a.Output).Ticks + ":" + a.Stamp)).ToList();
        var roots = SourceRoots().Append(Paths.Norm(Paths.Base ?? Paths.Project)).Select(x => x.TrimEnd('/') + "/").Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var external = ctx.Assemblies.SelectMany(a => a.References)
            .Where(x => !outputs.Contains(x) && roots.Any(r => x.StartsWith(r, StringComparison.OrdinalIgnoreCase))).Distinct(StringComparer.OrdinalIgnoreCase);
        return GenericInst.Find(typeMeta, game, external, extras);
    }

    // nhóm mã máy của các bản đóng: kiểu giá trị giữ tên, kiểu tham chiếu gộp (dùng chung mã)
    static HashSet<string> GroupKeys(List<List<string>> found) =>
        found.Select(c => string.Join(",", c.Select(a => a.StartsWith("v:") ? a[2..] : "ref"))).ToHashSet();

    // ---------- Bộ đệm stat DLL tham chiếu (giảm ~400 syscall FileInfo/Exists mỗi lần vá) ----------
    // DLL thuộc cài đặt Unity / .NET / Library/PackageCache bất biến trong cùng domain: stat đúng 1 lần mỗi phiên Unity (xóa khi SetCtx/Snapshot).
    // DLL cục bộ trong project (Assets/Plugins, Library/ScriptAssemblies...): stat tối đa 1 lần trong cùng lượt vá/kiểm (theo refStatEpoch) và xóa ngay khi watcher báo file .dll đổi.
    readonly ConcurrentDictionary<string, (bool exists, DateTime mtime, long len)> immutableRefStats = new(StringComparer.OrdinalIgnoreCase);
    readonly ConcurrentDictionary<string, (long epoch, bool exists, DateTime mtime, long len)> mutableRefStats = new(StringComparer.OrdinalIgnoreCase);
    long refStatEpoch;
    long refCtxGen;

    sealed class AsmRefPartition
    {
        public long CtxGen;
        public ulong ImmutableHash;
        public List<string> MutableRefs;
    }
    static readonly System.Runtime.CompilerServices.ConditionalWeakTable<AsmInfo, AsmRefPartition> asmRefPartitions = new();

    void BeginRefStatEpoch() => Interlocked.Increment(ref refStatEpoch);

    void InvalidateRefStats(string path = null)
    {
        Interlocked.Increment(ref refStatEpoch);
        if (string.IsNullOrEmpty(path))
        {
            immutableRefStats.Clear();
            mutableRefStats.Clear();
            Interlocked.Increment(ref refCtxGen);
            return;
        }
        mutableRefStats.TryRemove(path, out _);
        if (immutableRefStats.TryRemove(path, out _)) Interlocked.Increment(ref refCtxGen);
    }

    static bool IsImmutableRef(string path)
    {
        if (string.IsNullOrEmpty(path)) return false;
        string p = path.Replace('\\', '/');
        return p.Contains("/Editor/Data/", StringComparison.OrdinalIgnoreCase)
            || p.Contains("/Library/PackageCache/", StringComparison.OrdinalIgnoreCase)
            || p.Contains("/MonoBleedingEdge/", StringComparison.OrdinalIgnoreCase)
            || p.Contains("/NetStandard/", StringComparison.OrdinalIgnoreCase)
            || p.Contains("/dotnet/shared/", StringComparison.OrdinalIgnoreCase)
            || p.Contains("/dotnet/packs/", StringComparison.OrdinalIgnoreCase);
    }

    (bool exists, DateTime mtime, long len) StatRef(string path)
    {
        if (string.IsNullOrEmpty(path)) return (false, DateTime.MinValue, 0);
        if (IsImmutableRef(path))
        {
            if (immutableRefStats.TryGetValue(path, out var imm)) return imm;
            var res = ProbeFileStat(path);
            if (immutableRefStats.Count > 4096) immutableRefStats.Clear();
            immutableRefStats[path] = res;
            return res;
        }
        long ep = Volatile.Read(ref refStatEpoch);
        if (mutableRefStats.TryGetValue(path, out var mut) && mut.epoch == ep)
            return (mut.exists, mut.mtime, mut.len);
        var fresh = ProbeFileStat(path);
        if (mutableRefStats.Count > 2048) mutableRefStats.Clear();
        mutableRefStats[path] = (ep, fresh.exists, fresh.mtime, fresh.len);
        return fresh;
    }

    static (bool exists, DateTime mtime, long len) ProbeFileStat(string path)
    {
        try
        {
            var fi = new FileInfo(path);
            return fi.Exists ? (true, fi.LastWriteTimeUtc, fi.Length) : (false, DateTime.MinValue, 0);
        }
        catch (Exception ex) { Log.Swallow("Patcher.ProbeFileStat", ex); return (false, DateTime.MinValue, 0); }
    }

    static ulong Fnv64Mix(ulong h, long v)
    {
        unchecked
        {
            ulong u = (ulong)v;
            for (int i = 0; i < 8; i++) { h ^= (u & 0xFF); h *= 1099511628211UL; u >>= 8; }
            return h;
        }
    }

    static ulong Fnv64MixStr(ulong h, string s)
    {
        if (string.IsNullOrEmpty(s)) return h;
        unchecked
        {
            for (int i = 0; i < s.Length; i++) { h ^= s[i]; h *= 1099511628211UL; }
            return h;
        }
    }

    AsmRefPartition GetAsmRefPartition(AsmInfo a)
    {
        long gen = Volatile.Read(ref refCtxGen);
        if (asmRefPartitions.TryGetValue(a, out var cached) && cached.CtxGen == gen) return cached;
        ulong immHash = 14695981039346656037UL;
        var mutList = new List<string>();
        foreach (var rp in a.References)
        {
            if (IsImmutableRef(rp))
            {
                var st = StatRef(rp);
                if (st.exists) { immHash = Fnv64Mix(immHash, st.mtime.Ticks); immHash = Fnv64Mix(immHash, st.len); }
                else immHash = Fnv64Mix(immHash, -1);
            }
            else
            {
                mutList.Add(rp);
            }
        }
        var fresh = new AsmRefPartition { CtxGen = gen, ImmutableHash = immHash, MutableRefs = mutList };
        asmRefPartitions.AddOrUpdate(a, fresh);
        return fresh;
    }

    internal static void FinishPendingAnalyze(PatchResult r)
    {
        if (r == null) return;
        List<Task<(List<AnalyzerDiag> warnings, string note, long ms)>> tasks;
        lock (r)
        {
            tasks = r.PendingAnalyzeTasks;
            if (tasks == null) return;
            r.PendingAnalyzeTasks = null;
        }
        foreach (var task in tasks)
            ApplyAnalyzeResult(task.GetAwaiter().GetResult(), r);
    }

    // ---------- Release inline caller repatch ----------
    long inlinedDomain = -1;
    readonly HashSet<(string asm, int token)> knownInlined = new();

    void RecordInlinedTargets(long domain, IEnumerable<InlinedTarget> targets)
    {
        if (targets == null) return;
        if (inlinedDomain != domain)
        {
            knownInlined.Clear();
            inlinedDomain = domain;
        }
        bool added = false;
        foreach (var t in targets)
        {
            if (t == null || string.IsNullOrEmpty(t.Assembly) || t.Token == 0) continue;
            if (knownInlined.Add((t.Assembly, t.Token))) added = true;
        }
        if (added)
        {
            spec = null;
            daemonApplied = null;
            servedSeq = -1;
            Interlocked.Increment(ref specGen);
        }
    }

    void ResolveInlinedCallersForPatch(
        Dictionary<string, (AsmInfo asm, AsmBaseline b, List<string> files)> editedMap,
        Dictionary<string, Dictionary<string, HashSet<TextSpan>>> crossForce,
        HashSet<(string asm, int token)> inlineSkipCheck,
        PatchResult r, SourceScan scan)
    {
        var allAsmsMeta = ctx.Assemblies.Select(a => (a.Name, a.Output, a.Stamp, Editable(a))).ToList();
        var asmByName = ctx.Assemblies.ToDictionary(a => a.Name, StringComparer.OrdinalIgnoreCase);
        var expanded = new HashSet<(string asm, int token)>();
        var editedDeclSpansByFile = new Dictionary<string, HashSet<TextSpan>>(StringComparer.OrdinalIgnoreCase);
        var totalForcedCallers = 0;

        HashSet<TextSpan> GetEditedDeclSpans(AsmInfo a, AsmBaseline b, string f)
        {
            if (editedDeclSpansByFile.TryGetValue(f, out var cached)) return cached;
            var set = new HashSet<TextSpan>();
            try
            {
                if (b != null && b.Files.TryGetValue(f, out var st) && Baselines.TextOf(st, f, out _) is string oldTxt)
                {
                    var parse = ParseOptions(a);
                    var optsKey = ParseOptsKey(a);
                    SyntaxTree ot, nt;
                    string newTxt = TextOf(f);
                    if (TryGetPatchTrees(f, out var ptc) && ptc.OptsKey == optsKey && ptc.OldTxt == oldTxt && ptc.NewTxt == newTxt)
                        (ot, nt) = (ptc.OldTree, ptc.NewTree);
                    else
                    {
                        ot = CSharpSyntaxTree.ParseText(SourceText.From(oldTxt, Encoding.UTF8), parse, f);
                        nt = CSharpSyntaxTree.ParseText(SourceText.From(newTxt, Encoding.UTF8), parse, f);
                    }
                    handledNewTypes.TryGetValue(f, out var handled);
                    foreach (var c in SyntaxDiff.Diff(ot.GetRoot(), nt.GetRoot(), handled))
                        if (c.Decl != null) set.Add(c.Decl.Span);
                }
            }
            catch (Exception ex) { Log.Swallow("Patcher.InlinedEditedSpans", ex); }
            return editedDeclSpansByFile[f] = set;
        }

        for (int iter = 0; iter < 4; iter++)
        {
            bool progress = false;
            foreach (var (tAsmName, tToken) in knownInlined.ToList())
            {
                if (expanded.Contains((tAsmName, tToken))) continue;
                if (!asmByName.TryGetValue(tAsmName, out var tAsm) || !Editable(tAsm)) continue;

                // Chỉ mở rộng caller cho hàm bị inline nếu CHÍNH HÀM NÀY đang được sửa (theo SyntaxDiff) hoặc đang bị ép vá ở vòng trước
                bool inScope = false;
                if (TryFindMethodDeclNode(tAsm, tToken, scan, out var tFile, out var tDecl, out var tDisplay))
                {
                    if (editedMap.TryGetValue(tAsmName, out var ed) && ed.files.Contains(tFile, StringComparer.OrdinalIgnoreCase)
                        && GetEditedDeclSpans(tAsm, ed.b, tFile).Contains(tDecl.Span))
                        inScope = true;
                    else if (crossForce.TryGetValue(tAsmName, out var cf) && cf.TryGetValue(tFile, out var spans) && spans.Contains(tDecl.Span))
                        inScope = true;
                }
                else
                {
                    // Nếu file thuộc assembly này đang bị sửa mà không định vị nổi hàm bị inline -> từ chối an toàn
                    if (editedMap.ContainsKey(tAsmName))
                        throw new UnsupportedException($"inlined method token 0x{tToken:X8} in {tAsmName} could not be mapped unambiguously to source (Editor in Release mode): needs a full compile");
                }
                if (!inScope) continue;

                if (!InlineScan.FindDirectCallers(allAsmsMeta, tAsmName, tToken, out var targetKey, out var callers, out var refuseReason))
                    throw new UnsupportedException($"cannot safely re-patch callers of inlined method {tDisplay ?? targetKey} ({refuseReason}): needs a full compile");

                int addedForTarget = 0;
                foreach (var c in callers)
                {
                    if (!asmByName.TryGetValue(c.Assembly, out var cAsm) || !Editable(cAsm))
                        throw new UnsupportedException($"cannot safely re-patch caller {c.TypeName}::{c.MethodName} in non-editable assembly {c.Assembly} for inlined {targetKey}: needs a full compile");
                    if (!TryFindMethodDeclNode(cAsm, c.Token, scan, out var cFile, out var cDecl, out _))
                        throw new UnsupportedException($"cannot map caller {c.TypeName}::{c.MethodName} (0x{c.Token:X8}) of inlined {targetKey} to a patchable method body in source: needs a full compile");
                    if (!crossForce.TryGetValue(cAsm.Name, out var fileMap))
                        crossForce[cAsm.Name] = fileMap = new Dictionary<string, HashSet<TextSpan>>(StringComparer.OrdinalIgnoreCase);
                    if (!fileMap.TryGetValue(cFile, out var spanSet))
                        fileMap[cFile] = spanSet = new HashSet<TextSpan>();
                    if (spanSet.Add(cDecl.Span)) addedForTarget++;
                }
                expanded.Add((tAsmName, tToken));
                inlineSkipCheck.Add((tAsmName, tToken));
                totalForcedCallers += addedForTarget;
                progress = true;
                if (totalForcedCallers > 40)
                    throw new UnsupportedException($"re-patching callers of inlined method(s) would exceed 40 callers: needs a full compile");
                (r.Notes ??= new()).Add($"re-patched {callers.Count} direct caller(s) of JIT-inlined {targetKey} (Editor in Release mode)");
            }
            if (!progress) break;
        }
    }

    bool TryFindMethodDeclNode(AsmInfo asm, int token, SourceScan scan, out string foundFile, out SyntaxNode foundDecl, out string display)
    {
        foundFile = null;
        foundDecl = null;
        display = null;
        if (asm == null || string.IsNullOrEmpty(asm.Output) || !File.Exists(asm.Output)) return false;
        string typeName, methodName;
        try
        {
            var (_, md) = OpenAsmPe(asm);
            var mh = (MethodDefinitionHandle)MetadataTokens.EntityHandle(token);
            var m = md.GetMethodDefinition(mh);
            typeName = BurstScan.TypeName(md, m.GetDeclaringType());
            methodName = md.GetString(m.Name);
            display = typeName + "::" + methodName;
        }
        catch (Exception ex) { Log.Swallow("Patcher.FindMethodDecl.PE", ex); return false; }

        var tmpl = Template(asm);
        var dllType = tmpl.GetTypeByMetadataName(typeName);
        if (dllType == null || !dllType.Locations.All(l => l.IsInMetadata)) return false;
        var origSym = (methodName == ".ctor"
                ? dllType.InstanceConstructors.Cast<IMethodSymbol>()
                : dllType.GetMembers(methodName).OfType<IMethodSymbol>())
            .FirstOrDefault(m => m.MetadataToken == token);
        if (origSym == null || origSym.Arity > 0 || !origSym.ExplicitInterfaceImplementations.IsEmpty) return false;

        static string FullSig(ITypeSymbol t) => t.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        bool Matches(IMethodSymbol s) =>
            s != null && s.IsStatic == origSym.IsStatic && s.Arity == 0 && s.ExplicitInterfaceImplementations.IsEmpty
            && s.Parameters.Length == origSym.Parameters.Length
            && FullSig(s.ReturnType) == FullSig(origSym.ReturnType)
            && s.Parameters.Zip(origSym.Parameters).All(x => x.First.RefKind == x.Second.RefKind && FullSig(x.First.Type) == FullSig(x.Second.Type));

        string shortType = typeName.Split('.', '+').Last().Split('`')[0];
        var parse = ParseOptions(asm);
        var optsKey = ParseOptsKey(asm);
        var matches = new List<(string file, SyntaxNode decl)>();

        foreach (var f in asm.Sources)
        {
            if (!File.Exists(f)) continue;
            string txt;
            try { txt = TextOf(f); } catch { continue; }
            if (!txt.Contains(shortType, StringComparison.Ordinal)) continue;
            var tree = Tree(f, parse, optsKey, scan, allowHybrid: false);
            var root = tree.GetRoot();
            var typeDecls = root.DescendantNodes().OfType<BaseTypeDeclarationSyntax>().Where(td => TypeKey(td) == typeName).ToList();
            if (typeDecls.Count == 0) continue;

            var cands = new List<SyntaxNode>();
            foreach (var td in typeDecls)
            {
                if (origSym.MethodKind == MethodKind.Ordinary)
                {
                    foreach (var md in td.ChildNodes().OfType<MethodDeclarationSyntax>())
                        if (md.Identifier.ValueText == origSym.Name && md.TypeParameterList == null
                            && md.ParameterList.Parameters.Count == origSym.Parameters.Length
                            && (md.Body != null || md.ExpressionBody != null)
                            && !md.Modifiers.Any(SyntaxKind.AsyncKeyword) && !Holder.ContainsYield(md))
                            cands.Add(md);
                }
                else if (origSym.MethodKind == MethodKind.Constructor)
                {
                    foreach (var cd in td.ChildNodes().OfType<ConstructorDeclarationSyntax>())
                        if (cd.ParameterList.Parameters.Count == origSym.Parameters.Length
                            && (cd.Body != null || cd.ExpressionBody != null))
                            cands.Add(cd);
                }
                else if (origSym.MethodKind is MethodKind.PropertyGet or MethodKind.PropertySet && origSym.AssociatedSymbol is IPropertySymbol propSym)
                {
                    bool wantGet = origSym.MethodKind == MethodKind.PropertyGet;
                    foreach (var pd in td.ChildNodes().OfType<PropertyDeclarationSyntax>())
                    {
                        if (pd.Identifier.ValueText != propSym.Name) continue;
                        if (wantGet && pd.ExpressionBody != null) cands.Add(pd);
                        else if (pd.AccessorList != null)
                            foreach (var acc in pd.AccessorList.Accessors)
                                if (acc.IsKind(wantGet ? SyntaxKind.GetAccessorDeclaration : SyntaxKind.SetAccessorDeclaration)
                                    && (acc.Body != null || acc.ExpressionBody != null) && !Holder.ContainsYield(acc))
                                    cands.Add(acc);
                    }
                    foreach (var id in td.ChildNodes().OfType<IndexerDeclarationSyntax>())
                    {
                        if (wantGet && id.ExpressionBody != null) cands.Add(id);
                        else if (id.AccessorList != null)
                            foreach (var acc in id.AccessorList.Accessors)
                                if (acc.IsKind(wantGet ? SyntaxKind.GetAccessorDeclaration : SyntaxKind.SetAccessorDeclaration)
                                    && (acc.Body != null || acc.ExpressionBody != null) && !Holder.ContainsYield(acc))
                                    cands.Add(acc);
                    }
                }
                else if (origSym.MethodKind == MethodKind.UserDefinedOperator)
                {
                    foreach (var od in td.ChildNodes().OfType<OperatorDeclarationSyntax>())
                        if (od.ParameterList.Parameters.Count == origSym.Parameters.Length && (od.Body != null || od.ExpressionBody != null))
                            cands.Add(od);
                }
                else if (origSym.MethodKind == MethodKind.Conversion)
                {
                    foreach (var cod in td.ChildNodes().OfType<ConversionOperatorDeclarationSyntax>())
                        if (cod.ParameterList.Parameters.Count == origSym.Parameters.Length && (cod.Body != null || cod.ExpressionBody != null))
                            cands.Add(cod);
                }
            }
            if (cands.Count == 0) continue;

            var singleComp = tmpl.AddSyntaxTrees(tree);
            var sm = singleComp.GetSemanticModel(tree);
            foreach (var cand in cands)
            {
                IMethodSymbol sym = cand switch
                {
                    PropertyDeclarationSyntax p => (sm.GetDeclaredSymbol(p) as IPropertySymbol)?.GetMethod,
                    IndexerDeclarationSyntax ix => (sm.GetDeclaredSymbol(ix) as IPropertySymbol)?.GetMethod,
                    _ => sm.GetDeclaredSymbol(cand) as IMethodSymbol,
                };
                if (Matches(sym)) matches.Add((f, cand));
            }
        }

        if (matches.Count != 1) return false;
        foundFile = matches[0].file;
        foundDecl = matches[0].decl;
        return true;
    }

    MetadataReference Ref(string path)
    {
        var time = StatRef(path).mtime;
        lock (refs)
        {
            if (!refs.TryGetValue(path, out var c) || c.time != time)
            {
                // không gắn FilePath (display vẫn là đường dẫn, lỗi CS0012... vẫn ghi đúng tên): Roslyn chép thông tin MỌI tham chiếu có FilePath
                // vào PDB của mỗi bản vá / eval. PrefetchMetadata chỉ nạp bảng metadata (không giữ IL / resource trên LOH) và đóng FileStream ngay
                MetadataReference reference;
                using (var fs = Shared.Open(path))
                {
                    var mod = ModuleMetadata.CreateFromStream(fs, System.Reflection.PortableExecutable.PEStreamOptions.PrefetchMetadata | System.Reflection.PortableExecutable.PEStreamOptions.LeaveOpen);
                    reference = AssemblyMetadata.Create(mod).GetReference(display: path);
                }
                refPaths.AddOrUpdate(reference, path);
                refs.Set(path, c = (time, reference));
            }
            return c.reference;
        }
    }

    MetadataReference RefWithAlias(string path, string alias)
    {
        var baseRef = Ref(path);
        var key = (path, alias);
        lock (refs)
        {
            if (aliasedRefs.TryGetValue(key, out var cached) && ReferenceEquals(cached.baseRef, baseRef))
                return cached.aliased;
            var aliased = baseRef.WithAliases(new[] { alias });
            refPaths.AddOrUpdate(aliased, path);
            aliasedRefs.Set(key, (baseRef, aliased));
            return aliased;
        }
    }

    CSharpCompilation Template(AsmInfo a)
    {
        // DLL Editor của bridge: bản vá dùng UnityLab.HotFields (field mới). Bản vá chỉ nạp trong Editor nên tham chiếu được.
        string bridge = ctx.HotFields ? ctx.BridgeAssembly?.Output : null;
        var extAliases = ExternAliases(a);
        // Tách DLL bất biến (Unity Editor/Data, PackageCache, .NET) khỏi DLL cục bộ project: chỉ stat DLL cục bộ (qua StatRef theo epoch) + FNV-1a 64-bit không cấp phát
        var part = GetAsmRefPartition(a);
        ulong refHash = part.ImmutableHash;
        foreach (var rp in part.MutableRefs)
        {
            var st = StatRef(rp);
            if (st.exists) { refHash = Fnv64Mix(refHash, st.mtime.Ticks); refHash = Fnv64Mix(refHash, st.len); }
            else refHash = Fnv64Mix(refHash, -1);
        }
        ulong bridgeHash = 0;
        if (bridge != null)
        {
            var bst = StatRef(bridge);
            bridgeHash = Fnv64Mix(Fnv64Mix(Fnv64MixStr(14695981039346656037UL, bridge), bst.mtime.Ticks), bst.len);
        }
        string key = a.Name + "|" + a.Stamp + "|" + a.References.Count + "|" + refHash.ToString("x16") + "|" + bridgeHash.ToString("x16")
                     + (extAliases.Count > 0 ? "|" + string.Join(",", extAliases.Select(x => x.alias + "=" + x.path)) : "");
        if (templates.TryGetValue(key, out var t)) return t;
        var list = new List<MetadataReference>();
        var paths = a.References.Append(a.Output);
        if (bridge != null) paths = paths.Append(bridge);
        foreach (var path in paths.Distinct(StringComparer.OrdinalIgnoreCase))
            if (StatRef(path).exists) list.Add(Ref(path));
        foreach (var (alias, apath) in extAliases)
            if (StatRef(apath).exists) list.Add(RefWithAlias(apath, alias));
        var opts = new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary,
                optimizationLevel: OptimizationLevel.Debug, allowUnsafe: true, concurrentBuild: false, deterministic: false,
                nullableContextOptions: NullableContextOptions.Disable)
            .WithMetadataImportOptions(MetadataImportOptions.All)
            .WithGeneralDiagnosticOption(ReportDiagnostic.Suppress) // chỉ quan tâm lỗi
            .WithSpecificDiagnosticOptions(AllRuleWarnOptions);
        opts = IgnoreAccessibility(opts);
        t = CSharpCompilation.Create("LabCodeHotPatchSelf_" + a.Name.Replace('.', '_'), null, list, opts);
        foreach (var old in templates.Keys.Where(k => k.StartsWith(a.Name + "|")).ToList()) templates.Remove(old);
        templates[key] = t;
        return t;
    }

    CSharpCompilation EmitTemplateFor(CSharpCompilation baseTmpl, string asmName)
    {
        var dict = emitTemplates.GetOrCreateValue(baseTmpl);
        if (dict.TryGetValue(asmName, out var cached)) return cached;
        if (dict.Count > 16) dict.Clear();
        return dict[asmName] = baseTmpl.WithAssemblyName(asmName);
    }

    CSharpCompilation BuildSelfCompilation(string asmName, CSharpCompilation selfTemplate, List<SyntaxTree> newTrees)
    {
        var newMap = new Dictionary<string, SyntaxTree>(newTrees.Count, StringComparer.OrdinalIgnoreCase);
        bool uniquePaths = true;
        foreach (var nt in newTrees)
        {
            if (string.IsNullOrEmpty(nt.FilePath) || !newMap.TryAdd(nt.FilePath, nt)) { uniquePaths = false; break; }
        }
        if (uniquePaths && lastSelfByAsm.TryGetValue(asmName, out var prev) && ReferenceEquals(prev.tmpl, selfTemplate))
        {
            var comp = prev.comp;
            var toRemove = new List<SyntaxTree>();
            foreach (var (oldPath, oldTree) in prev.trees)
                if (!newMap.ContainsKey(oldPath)) toRemove.Add(oldTree);
            if (toRemove.Count > 0) comp = comp.RemoveSyntaxTrees(toRemove);
            var toAdd = new List<SyntaxTree>();
            foreach (var nt in newTrees)
            {
                if (prev.trees.TryGetValue(nt.FilePath, out var oldTree))
                {
                    if (!ReferenceEquals(oldTree, nt)) comp = comp.ReplaceSyntaxTree(oldTree, nt);
                }
                else toAdd.Add(nt);
            }
            if (toAdd.Count > 0) comp = comp.AddSyntaxTrees(toAdd);
            lastSelfByAsm[asmName] = (selfTemplate, comp, newMap);
            return comp;
        }
        var fresh = selfTemplate.AddSyntaxTrees(newTrees);
        if (uniquePaths) lastSelfByAsm[asmName] = (selfTemplate, fresh, newMap);
        return fresh;
    }

    // Cờ nội bộ BinderFlags.IgnoreAccessibility (1 << 22) qua TopLevelBinderFlags: cùng cách bộ đánh giá biểu thức của
    // trình gỡ lỗi Roslyn dùng để đọc thành viên private. Không có cờ này: CS0122 khi gọi private của kiểu gốc.
    static CSharpCompilationOptions IgnoreAccessibility(CSharpCompilationOptions o)
    {
        var asm = typeof(CSharpCompilation).Assembly;
        var flagsType = asm.GetType("Microsoft.CodeAnalysis.CSharp.BinderFlags", true);
        var value = Enum.Parse(flagsType, "IgnoreAccessibility");
        var prop = typeof(CSharpCompilationOptions).GetProperty("TopLevelBinderFlags", BindingFlags.Instance | BindingFlags.NonPublic)
                   ?? throw new Exception("this Roslyn version has no TopLevelBinderFlags");
        prop.GetSetMethod(true).Invoke(o, new[] { value });
        return o;
    }
}
