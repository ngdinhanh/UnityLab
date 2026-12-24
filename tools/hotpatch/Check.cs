// Kiểm lỗi nhanh khi thay đổi phải biên dịch đủ: biên dịch lại trong bộ nhớ (Roslyn, cùng nguồn / define / tham chiếu như Unity)
// các assembly có file sửa / thêm / xóa, chỉ lấy lỗi nằm trong file đổi. Lỗi tìm được là lỗi thật -> trả ngay thay vì chờ Unity
// biên dịch rồi mới báo (2–8 s, game lớn hơn nữa). Không thấy lỗi thì Unity biên dịch như cũ (lỗi ở file khác do thay đổi gây ra:
// Unity vẫn báo). Source generator của Unity (UI Toolkit, Properties...) chạy như Unity; generator nào không nạp được thì lỗi có thể
// chỉ do thiếu code sinh ra (thiếu tên / thành viên) không được tin, để Unity biên dịch. Analyzer (chỉ cảnh báo) không chạy.
using System.Diagnostics;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Text;

namespace HotPatch;

sealed partial class Patcher
{
    sealed class CheckState
    {
        public CSharpCompilation Comp;
        public string OptsKey;
        public readonly Dictionary<string, SyntaxTree> Trees = new(StringComparer.OrdinalIgnoreCase);
        public GeneratorDriver Driver;   // giữ giữa các lần: generator chạy tăng dần
        public string DriverKey;
        public CSharpCompilation Last;   // bản đã chạy generator của lần kiểm gần nhất (null: lần đó không kiểm assembly này)
        // lần chạy generator gần nhất: cây nó sinh ra, cây mã nguồn nó đọc, có lỗi generator không (dùng lại khi chỉ sửa thân hàm)
        public List<SyntaxTree> GenTrees;
        public Dictionary<string, SyntaxTree> GenInput;
        public bool GenFailed;
    }

    // nạp DLL analyzer từ byte (không khóa file: package trong Library/PackageCache cập nhật được trong lúc daemon chạy);
    // phụ thuộc của analyzer tìm trong thư mục của các analyzer đã nạp
    sealed class Loader : IAnalyzerAssemblyLoader
    {
        readonly HashSet<string> dirs = new(StringComparer.OrdinalIgnoreCase);
        readonly Dictionary<string, LinkedListNode<(string k, Assembly a)>> loaded = new(StringComparer.OrdinalIgnoreCase);
        readonly LinkedList<(string k, Assembly a)> loadedLru = new();
        const int MaxLoaded = 256;

        public Loader()
        {
            System.Runtime.Loader.AssemblyLoadContext.Default.Resolving += (ctx, name) =>
            {
                lock (dirs)
                    foreach (var d in dirs)
                    {
                        var p = Path.Combine(d, name.Name + ".dll");
                        if (File.Exists(p)) return LoadFromPath(p);
                    }
                return null;
            };
        }

        public void AddDependencyLocation(string fullPath)
        {
            lock (dirs) dirs.Add(Path.GetDirectoryName(fullPath));
        }

        public Assembly LoadFromPath(string fullPath)
        {
            lock (dirs)
            {
                dirs.Add(Path.GetDirectoryName(fullPath));
                // khóa kèm giờ ghi + cỡ: DLL analyzer của package nhúng / "file:" cập nhật tại chỗ thì nạp bản mới (bản cũ nằm lại trong bộ nhớ)
                var key = FileKey(fullPath);
                if (loaded.TryGetValue(key, out var node))
                {
                    loadedLru.Remove(node);
                    loadedLru.AddFirst(node);
                    return node.Value.a;
                }
                var a = Assembly.Load(Shared.ReadAllBytes(fullPath));
                var n = new LinkedListNode<(string, Assembly)>((key, a));
                loadedLru.AddFirst(n);
                loaded[key] = n;
                while (loadedLru.Count > MaxLoaded)
                {
                    var last = loadedLru.Last;
                    loadedLru.RemoveLast();
                    loaded.Remove(last.Value.k);
                }
                return a;
            }
        }
    }
    static readonly Loader loader = new();

    // đường dẫn + giờ ghi + cỡ của file (khóa bộ đệm theo nội dung trên đĩa); file không có: chỉ đường dẫn
    static string FileKey(string path)
    {
        try
        {
            var fi = new FileInfo(path);
            return fi.Exists ? $"{path}|{fi.LastWriteTimeUtc.Ticks}|{fi.Length}" : path;
        }
        catch (IOException) { return path; }
        catch (UnauthorizedAccessException) { return path; }
    }
    internal sealed class LruCache<TKey, TVal>
    {
        readonly int max;
        readonly Dictionary<TKey, LinkedListNode<(TKey k, TVal v)>> map;
        readonly LinkedList<(TKey k, TVal v)> lru = new();
        public LruCache(int max, IEqualityComparer<TKey> cmp = null) { this.max = max; map = new(cmp); }
        public int Count => map.Count;
        public TVal this[TKey k] => TryGetValue(k, out var v) ? v : throw new KeyNotFoundException();
        public IEnumerable<TVal> Values => lru.Select(x => x.v);
        public bool TryGetValue(TKey k, out TVal v)
        {
            if (map.TryGetValue(k, out var n))
            {
                if (n != lru.First) { lru.Remove(n); lru.AddFirst(n); }
                v = n.Value.v;
                return true;
            }
            v = default;
            return false;
        }
        public void Set(TKey k, TVal v)
        {
            if (map.TryGetValue(k, out var n))
            {
                lru.Remove(n);
                n.Value = (k, v);
                lru.AddFirst(n);
                return;
            }
            var nn = new LinkedListNode<(TKey, TVal)>((k, v));
            lru.AddFirst(nn);
            map[k] = nn;
            while (lru.Count > max)
            {
                var last = lru.Last;
                lru.RemoveLast();
                map.Remove(last.Value.k);
            }
        }
        public void Remove(TKey k)
        {
            if (map.Remove(k, out var n)) lru.Remove(n);
        }
        public void Clear() { map.Clear(); lru.Clear(); }
    }

    // DLL analyzer -> generator trong đó (null: nạp không được)
    readonly LruCache<string, List<ISourceGenerator>> generatorCache = new(128, StringComparer.OrdinalIgnoreCase);

    readonly LruCache<string, CheckState> checks = new(256, StringComparer.OrdinalIgnoreCase);
    readonly LruCache<string, (DateTime mtime, long len, string key, SyntaxTree tree)> treeCache = new(20000, StringComparer.OrdinalIgnoreCase);
    readonly object checkLock = new();
    static readonly Regex rxAsmDefGuid = new(@"guid:\s*(\w+)", RegexOptions.Compiled);

    // lỗi có thể chỉ vì source generator chưa chạy (thiếu kiểu / thành viên, chưa cài interface): không tin khi assembly có analyzer
    static readonly HashSet<string> GeneratorSensitive = new()
        { "CS0103", "CS0117", "CS0234", "CS0246", "CS0426", "CS1061", "CS0535", "CS0534", "CS8795", "CS0759", "CS7036" };

    // POST /check: chỉ kiểm (client gọi khi Unity đang có lỗi biên dịch, không vá được)
    public object Check(Request req)
    {
        var sw = Stopwatch.StartNew();
        SourceScan scan = null;
        string cfg = null;
        bool isConfig = false, needCtx = false;
        UnderGate(() =>
        {
            BeginRefStatEpoch();
            ApplyClientProject(req);
            if (activeTrace != null && req.Domain > 0 && activeTrace.Domain != req.Domain) ClearTraceOnDomainChange();
            if (req.Ctx != null) { SetCtx(req.Ctx); ctxKey = req.Domain; TakeSafeBaselines(); }
            if (ctx == null || ctxKey != req.Domain) { needCtx = true; return; }
            ExpireTraceIfNeeded();
            scan = ScanSources();
            (cfg, isConfig) = ConfigChanged(scan);
        });
        if (needCtx) return new { status = "needctx" };
        var timings = new Dictionary<string, long> { ["fs"] = scan.Ms };
        // cấu hình biên dịch vừa đổi (asmdef, define...): kiểm nhanh dùng thông tin cũ, có thể báo lỗi sai -> để Unity biên dịch
        if (isConfig) return new { status = "ok", errors = new List<string>(), note = "skipped quick check: compile config changed: " + cfg, ms = sw.ElapsedMilliseconds, timings };
        List<string> errs;
        string note;
        PatchResult ar = null;
        lock (checkLock)
        {
            errs = QuickCheck(timings, out note, scan);
            if (errs.Count == 0)
            {
                ar = new PatchResult { Timings = timings };
                AnalyzeFromQuickCheck(req.Analyze, ar);
            }
        }
        return new { status = errs.Count > 0 ? "errors" : "ok", errors = errs, note, analyzerWarnings = ar?.AnalyzerWarnings, analyzeNote = ar?.AnalyzeNote, ms = sw.ElapsedMilliseconds, timings };
    }

    // lần QuickCheck gần nhất tự lỗi (exception) hoặc bị nhường vì có client đợi khóa
    bool quickCheckCrashed;
    bool quickCheckPreempted;

    static readonly string[] StaleFileListCodes = { "CS0246", "CS0103", "CS0234", "CS0117", "CS1061", "CS0101", "CS0111", "CS2001" };
    static bool MayComeFromStaleFileList(string err) => StaleFileListCodes.Any(c => err.Contains("error " + c, StringComparison.Ordinal));

    List<string> QuickCheck(Dictionary<string, long> timings, out string note, SourceScan scan, bool preemptOnClient = false)
    {
        var sw = Stopwatch.StartNew();
        var result = new List<string>();
        note = null;
        quickCheckCrashed = false;
        quickCheckPreempted = false;
        bool ShouldPreempt() => preemptOnClient && Volatile.Read(ref ClientWaiting) > 0;
        lock (checkLock)
        {
            lastCheckErrors.Clear();
            lastCheckTargets.Clear();
            try
            {
                foreach (var st in checks.Values) st.Last = null;
                var built = new Dictionary<string, CSharpCompilation>(StringComparer.OrdinalIgnoreCase); // output DLL -> bản trong bộ nhớ
                var plan = CheckPlan(scan);
                timings["check:plan"] = sw.ElapsedMilliseconds;
                note = string.Join(", ", plan.Select(p => $"{p.asm.Name}: {p.changed.Count}/{p.files.Count} files"));
                var globalImpact = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
                foreach (var (asm, files, changed) in plan)
                {
                    if (ShouldPreempt()) { quickCheckPreempted = true; result.Clear(); return result; }
                    var comp = Build(asm, files, built, scan);
                    timings["check:build:" + asm.Name] = sw.ElapsedMilliseconds;
                    if (comp == null) continue;
                    if (ShouldPreempt()) { quickCheckPreempted = true; result.Clear(); return result; }
                    var gens = Generators(asm);
                    bool genFailed = false;
                    var userComp = comp;
                    checks.TryGetValue(asm.Name, out var cst);
                    bool reused = gens?.Count > 0 && cst.DriverKey == GenDriverKey(asm, cst) && CanReuseGenerated(cst);
                    if (reused) { comp = comp.AddSyntaxTrees(cst.GenTrees); genFailed = cst.GenFailed; timings["check:genreuse:" + asm.Name] = 1; }
                    else if (gens?.Count > 0) comp = RunGenerators(asm, comp, gens, out genFailed);
                    timings["check:gen:" + asm.Name] = sw.ElapsedMilliseconds;
                    var trees = cst.Trees;
                    List<Diagnostic> diags = null; // lỗi của lượt Diags gần nhất (áp một phần tìm thành viên chứa lỗi)
                    List<string> Diags(CSharpCompilation c, bool trustAll)
                    {
                        var list = new List<string>();
                        diags = new List<Diagnostic>();
                        foreach (var f in changed)
                        {
                            if (ShouldPreempt()) { quickCheckPreempted = true; return list; }
                            foreach (var d in c.GetSemanticModel(trees[f]).GetDiagnostics())
                            {
                                if (d.Severity != DiagnosticSeverity.Error) continue;
                                if (!trustAll && GeneratorSensitive.Contains(d.Id)) continue;
                                list.Add(Format(d));
                                diags.Add(d);
                                if (list.Count >= 20) return list;
                            }
                        }
                        return list;
                    }
                    // generator nạp được và chạy không lỗi: tin mọi lỗi
                    var errs = Diags(comp, gens != null && !genFailed);
                    if (quickCheckPreempted) { result.Clear(); return result; }
                    if (reused && errs.Count > 0)
                    {
                        // có lỗi khi dùng lại mã generator cũ: chạy generator thật rồi kiểm lại cho chắc
                        comp = RunGenerators(asm, userComp, gens, out genFailed);
                        errs = Diags(comp, !genFailed);
                        if (quickCheckPreempted) { result.Clear(); return result; }
                        timings["check:genrerun:" + asm.Name] = sw.ElapsedMilliseconds;
                    }
                    built[asm.Output] = comp;
                    cst.Last = comp;
                    result.AddRange(errs);
                    if (diags != null) lastCheckErrors.AddRange(diags);

                    // Khai báo đổi (thêm sealed, bỏ setter, đổi kiểu trả về / static...): kiểm thêm các file CHƯA sửa có nhắc tên kiểu / thành viên đó
                    // để bắt ngay lỗi biên dịch liên file (CS0509 kế thừa lớp sealed, CS0200 ghi property chỉ đọc, CS0029 lệch kiểu...)
                    var impact = DeclImpactWords(asm, changed, trees);
                    foreach (var rpath in asm.References)
                        if (globalImpact.TryGetValue(rpath, out var depWords))
                            foreach (var w in depWords) impact.Add(w);
                    if (impact.Count > 0 && !string.IsNullOrEmpty(asm.Output))
                        globalImpact[asm.Output] = impact;
                    if (impact.Count > 0 && result.Count < 20)
                    {
                        bool trustUnedited = gens != null && !genFailed;
                        var changedSet = changed.ToHashSet(StringComparer.OrdinalIgnoreCase);
                        foreach (var uf in files)
                        {
                            if (ShouldPreempt()) { quickCheckPreempted = true; result.Clear(); return result; }
                            if (changedSet.Contains(uf) || !trees.TryGetValue(uf, out var ut)) continue;
                            var txt = TreeText(ut);
                            if (!impact.Any(w => txt.Contains(w, StringComparison.Ordinal))) continue;
                            foreach (var d in comp.GetSemanticModel(ut).GetDiagnostics())
                            {
                                if (d.Severity != DiagnosticSeverity.Error) continue;
                                if (!trustUnedited && GeneratorSensitive.Contains(d.Id)) continue;
                                result.Add(Format(d));
                                lastCheckErrors.Add(d);
                                if (result.Count >= 20) break;
                            }
                            if (result.Count >= 20) break;
                        }
                    }

                    if (result.Count == 0 && hybrid == null)
                    {
                        var b = baselines.Peek(asm);
                        foreach (var f in changed)
                        {
                            if (!trees.TryGetValue(f, out var chTree)) continue;
                            string oldText = b != null && b.Files.TryGetValue(f, out var st) ? Baselines.TextOf(st, f, out _) : null;
                            lastCheckTargets.Add(new AnalyzeTarget(asm, comp, chTree, oldText, f));
                        }
                    }
                    timings["check:diag:" + asm.Name] = sw.ElapsedMilliseconds;
                    if (result.Count >= 20) break;
                }
                // Assembly khác không có file đổi nhưng tham chiếu assembly vừa đổi khai báo (vd. Sub : Base ở assembly khác khi Base thêm sealed)
                if (globalImpact.Count > 0 && result.Count < 20)
                {
                    var planned = plan.Select(p => p.asm.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
                    foreach (var other in OrderByDeps(ctx.Assemblies.Where(a => Editable(a) && File.Exists(a.Output) && !planned.Contains(a.Name))))
                    {
                        if (ShouldPreempt()) { quickCheckPreempted = true; result.Clear(); return result; }
                        var words = new HashSet<string>(StringComparer.Ordinal);
                        foreach (var rpath in other.References)
                            if (globalImpact.TryGetValue(rpath, out var dw))
                                foreach (var w in dw) words.Add(w);
                        if (words.Count == 0) continue;
                        var cand = new List<string>();
                        foreach (var s in other.Sources)
                        {
                            if (!File.Exists(s)) continue;
                            var txt = TextOf(s);
                            if (words.Any(w => txt.Contains(w, StringComparison.Ordinal))) cand.Add(s);
                        }
                        if (cand.Count == 0) continue;
                        var depComp = BuildDep(other, built, scan);
                        if (depComp == null) continue;
                        checks.TryGetValue(other.Name, out var depState);
                        var depGens = Generators(other);
                        bool trustDep = depGens != null && !depState.GenFailed;
                        foreach (var s in cand)
                        {
                            if (!depState.Trees.TryGetValue(s, out var dt)) continue;
                            foreach (var d in depComp.GetSemanticModel(dt).GetDiagnostics())
                            {
                                if (d.Severity != DiagnosticSeverity.Error) continue;
                                if (!trustDep && GeneratorSensitive.Contains(d.Id)) continue;
                                result.Add(Format(d));
                                lastCheckErrors.Add(d);
                                if (result.Count >= 20) break;
                            }
                            if (result.Count >= 20) break;
                        }
                        if (result.Count >= 20) break;
                    }
                }
            }
            catch (Exception e)
            {
                // kiểm nhanh chỉ là lối tắt: tự nó lỗi thì để Unity biên dịch như thường
                note = "quick check failed: " + e.GetType().Name + ": " + e.Message + " @ " + e.StackTrace?.Split('\n').FirstOrDefault()?.Trim();
                result.Clear();
                quickCheckCrashed = true; // /patch: không có kiểm ngữ nghĩa thì không vá (PatchOnce -> biên dịch đủ)
            }
        finally { timings["check"] = sw.ElapsedMilliseconds; }
        }
        if (quickCheckPreempted) return result;
        // Nếu kiểm nhanh dùng bản quét đệm (CachedScan) mà thấy lỗi biên dịch, quét đủ lại và chỉ kiểm lại khi tập tệp thật sự khác (Nhỏ 5)
        // Chỉ thử lại khi lỗi có thể do danh sách tệp cũ (thiếu kiểu / tên / member, trùng khai báo): lỗi thật thường gặp khác không tốn thêm một lần quét
        if (result.Count > 0 && scan != null && !scan.IsFull && result.Any(MayComeFromStaleFileList))
        {
            ScanInvalidate();
            var freshScan = ScanSources();
            if (freshScan.IsFull && !SameScanInfo(scan, freshScan))
                return QuickCheck(timings, out note, freshScan, preemptOnClient);
        }
        return result;
    }

    // Tên kiểu / thành viên THẬT SỰ đổi khai báo (thêm / xóa / đổi chữ ký, modifier, base list...): dùng để lọc nhanh file chưa sửa cần kiểm lỗi
    HashSet<string> DeclImpactWords(AsmInfo asm, List<string> changed, Dictionary<string, SyntaxTree> trees)
    {
        var words = new HashSet<string>(StringComparer.Ordinal);
        var b = baselines.Peek(asm);
        var parse = ParseOptions(asm);
        var optsKey = ParseOptsKey(asm);
        foreach (var f in changed)
        {
            if (b != null && b.Files.ContainsKey(f) && BodyOnly(asm, b, f)) continue;
            if (!trees.TryGetValue(f, out var nt)) continue;
            var newRoot = nt.GetRoot();
            SyntaxTree ot = null;
            if (b != null && b.Files.TryGetValue(f, out var st) && Baselines.TextOf(st, f, out _) is string oldText)
            {
                if (TryGetPatchTrees(f, out var ptc) && ptc.OptsKey == optsKey && ptc.OldTxt == oldText)
                    ot = ptc.OldTree;
                else
                    ot = CSharpSyntaxTree.ParseText(SourceText.From(oldText, Encoding.UTF8), parse, f);
            }
            if (ot == null)
            {
                CollectDeclIdentifiers(newRoot, words);
                continue;
            }
            var oldRoot = ot.GetRoot();
            // Nếu using hoặc #define / #undef đầu file thay đổi, ngữ nghĩa kiểu tham chiếu trong khai báo có thể đổi dù token khai báo giống hệt
            if (ActiveDirectivesText(oldRoot) != ActiveDirectivesText(newRoot) || !SameUsings(oldRoot, newRoot))
            {
                CollectDeclIdentifiers(newRoot, words);
                CollectDeclIdentifiers(oldRoot, words);
                continue;
            }
            CollectChangedDeclIdentifiers(oldRoot, newRoot, words);
        }
        return words;
    }

    static bool SameUsings(SyntaxNode oldRoot, SyntaxNode newRoot)
    {
        var ou = oldRoot.DescendantNodes(n => n is CompilationUnitSyntax or BaseNamespaceDeclarationSyntax).OfType<UsingDirectiveSyntax>().Select(u => u.ToString());
        var nu = newRoot.DescendantNodes(n => n is CompilationUnitSyntax or BaseNamespaceDeclarationSyntax).OfType<UsingDirectiveSyntax>().Select(u => u.ToString());
        return ou.SequenceEqual(nu, StringComparer.Ordinal);
    }

    static void CollectChangedDeclIdentifiers(SyntaxNode oldRoot, SyntaxNode newRoot, HashSet<string> words)
    {
        var oldDecls = CollectDeclHeaders(oldRoot);
        var newDecls = CollectDeclHeaders(newRoot);
        foreach (var (sig, names) in oldDecls)
            if (!newDecls.ContainsKey(sig))
                foreach (var name in names) words.Add(name);
        foreach (var (sig, names) in newDecls)
            if (!oldDecls.ContainsKey(sig))
                foreach (var name in names) words.Add(name);
    }

    static Dictionary<string, List<string>> CollectDeclHeaders(SyntaxNode root)
    {
        var map = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        void Add(string sig, params string[] names)
        {
            if (!map.TryGetValue(sig, out var list)) map[sig] = list = new List<string>(names.Length);
            foreach (var n in names) if (!string.IsNullOrEmpty(n)) list.Add(n);
        }
        static string OwnerOf(SyntaxNode n)
        {
            var sb = new StringBuilder();
            for (var p = n.Parent; p != null; p = p.Parent)
                if (p is BaseTypeDeclarationSyntax bt) { if (sb.Length > 0) sb.Insert(0, '+'); sb.Insert(0, bt.Identifier.ValueText); }
                else if (p is BaseNamespaceDeclarationSyntax ns) { if (sb.Length > 0) sb.Insert(0, '.'); sb.Insert(0, ns.Name.ToString()); }
            return sb.ToString();
        }
        static string EnclosingTypeName(SyntaxNode n) => n.Ancestors().OfType<BaseTypeDeclarationSyntax>().FirstOrDefault()?.Identifier.ValueText;
        static string TokensExceptBodies(SyntaxNode node)
        {
            var sb = new StringBuilder();
            foreach (var t in node.DescendantTokens(c => !(c is BlockSyntax or ArrowExpressionClauseSyntax
                                                           && c.Parent is BaseMethodDeclarationSyntax or AccessorDeclarationSyntax or BasePropertyDeclarationSyntax or LocalFunctionStatementSyntax)))
                sb.Append(t.Text).Append(' ');
            return sb.ToString();
        }
        foreach (var n in root.DescendantNodes(c => !(c is BlockSyntax or ArrowExpressionClauseSyntax
                                                      && c.Parent is BaseMethodDeclarationSyntax or AccessorDeclarationSyntax or BasePropertyDeclarationSyntax or LocalFunctionStatementSyntax)))
        {
            switch (n)
            {
                case BaseTypeDeclarationSyntax td:
                {
                    var sb = new StringBuilder();
                    int stop = td.OpenBraceToken.SpanStart;
                    foreach (var t in td.DescendantTokens())
                    {
                        if (t.SpanStart >= stop && stop > 0) break;
                        sb.Append(t.Text).Append(' ');
                    }
                    Add("T|" + OwnerOf(td) + "|" + sb, td.Identifier.ValueText);
                    break;
                }
                case DelegateDeclarationSyntax dd:
                    Add("D|" + OwnerOf(dd) + "|" + TokensExceptBodies(dd), dd.Identifier.ValueText);
                    break;
                case MethodDeclarationSyntax md:
                    Add("M|" + OwnerOf(md) + "|" + TokensExceptBodies(md), md.Identifier.ValueText);
                    break;
                case ConstructorDeclarationSyntax cd:
                    Add("C|" + OwnerOf(cd) + "|" + TokensExceptBodies(cd), cd.Identifier.ValueText);
                    break;
                case OperatorDeclarationSyntax od:
                    Add("O|" + OwnerOf(od) + "|" + TokensExceptBodies(od), EnclosingTypeName(od));
                    break;
                case ConversionOperatorDeclarationSyntax cod:
                    Add("CO|" + OwnerOf(cod) + "|" + TokensExceptBodies(cod), EnclosingTypeName(cod));
                    break;
                case PropertyDeclarationSyntax pd:
                    Add("P|" + OwnerOf(pd) + "|" + TokensExceptBodies(pd), pd.Identifier.ValueText);
                    break;
                case IndexerDeclarationSyntax id:
                    Add("I|" + OwnerOf(id) + "|" + TokensExceptBodies(id), EnclosingTypeName(id));
                    break;
                case EventDeclarationSyntax ed:
                    Add("E|" + OwnerOf(ed) + "|" + TokensExceptBodies(ed), ed.Identifier.ValueText);
                    break;
                case EnumMemberDeclarationSyntax em:
                    Add("EM|" + OwnerOf(em) + "|" + TokensExceptBodies(em), em.Identifier.ValueText, EnclosingTypeName(em));
                    break;
                case FieldDeclarationSyntax fd:
                {
                    bool isConst = fd.Modifiers.Any(SyntaxKind.ConstKeyword);
                    string mods = string.Join(" ", fd.AttributeLists.SelectMany(a => a.DescendantTokens()).Concat(fd.Modifiers).Concat(fd.Declaration.Type.DescendantTokens()).Select(t => t.Text));
                    string owner = OwnerOf(fd);
                    foreach (var v in fd.Declaration.Variables)
                    {
                        string val = isConst && v.Initializer != null ? "=" + string.Join(" ", v.Initializer.DescendantTokens().Select(t => t.Text)) : "";
                        Add("F|" + owner + "|" + mods + "|" + v.Identifier.ValueText + val, v.Identifier.ValueText);
                    }
                    break;
                }
                case EventFieldDeclarationSyntax efd:
                {
                    string mods = string.Join(" ", efd.AttributeLists.SelectMany(a => a.DescendantTokens()).Concat(efd.Modifiers).Concat(efd.Declaration.Type.DescendantTokens()).Select(t => t.Text));
                    string owner = OwnerOf(efd);
                    foreach (var v in efd.Declaration.Variables)
                        Add("EF|" + owner + "|" + mods + "|" + v.Identifier.ValueText, v.Identifier.ValueText);
                    break;
                }
            }
        }
        return map;
    }

    static void CollectDeclIdentifiers(SyntaxNode root, HashSet<string> words)
    {
        foreach (var n in root.DescendantNodes())
            switch (n)
            {
                case BaseTypeDeclarationSyntax td: words.Add(td.Identifier.ValueText); break;
                case DelegateDeclarationSyntax dd: words.Add(dd.Identifier.ValueText); break;
                case MethodDeclarationSyntax md: words.Add(md.Identifier.ValueText); break;
                case PropertyDeclarationSyntax pd: words.Add(pd.Identifier.ValueText); break;
                case EventDeclarationSyntax ed: words.Add(ed.Identifier.ValueText); break;
                case VariableDeclaratorSyntax vd when vd.Parent?.Parent is FieldDeclarationSyntax or EventFieldDeclarationSyntax:
                    words.Add(vd.Identifier.ValueText);
                    break;
            }
    }

    // assembly có file sửa / thêm / xóa so với lần Unity biên dịch -> (asm, mọi file nguồn hiện có, file đổi),
    // xếp theo phụ thuộc: assembly được tham chiếu đứng trước để bên tham chiếu dùng bản mới trong bộ nhớ
    List<(AsmInfo asm, List<string> files, List<string> changed)> CheckPlan(SourceScan scan)
    {
        var added = NewFilesByAssembly(scan);
        var plan = new List<(AsmInfo asm, List<string> files, List<string> changed)>();
        foreach (var a in ctx.Assemblies)
        {
            if (!Editable(a) || !File.Exists(a.Output)) continue;
            var dllTime = File.GetLastWriteTimeUtc(a.Output);
            var b = baselines.Peek(a);
            var files = new List<string>();
            var changed = new List<string>();
            bool deleted = false;
            foreach (var s in a.Sources)
            {
                var info = scan.Stat(s);
                if (info == null) { deleted = true; continue; }
                files.Add(s);
                var mtime = info.Value.mtime;
                bool ch = b != null
                    ? !b.Files.TryGetValue(s, out var st) || (mtime != st.Mtime && (st.Text == null || TextOf(s) != st.Text))
                    : mtime > dllTime;
                if (ch) changed.Add(s);
            }
            if (added.TryGetValue(a.Name, out var nf)) { files.AddRange(nf); changed.AddRange(nf); }
            if (changed.Count > 0 || deleted) plan.Add((a, files, changed));
        }
        var byOutput = plan.ToDictionary(p => p.asm.Output, StringComparer.OrdinalIgnoreCase);
        var ordered = new List<(AsmInfo asm, List<string> files, List<string> changed)>();
        var seen = new HashSet<string>();
        void Visit((AsmInfo asm, List<string> files, List<string> changed) p)
        {
            if (!seen.Add(p.asm.Name)) return;
            foreach (var r in p.asm.References)
                if (byOutput.TryGetValue(r, out var dep)) Visit(dep);
            ordered.Add(p);
        }
        foreach (var p in plan) Visit(p);
        return ordered;
    }

    // xếp assembly theo phụ thuộc (assembly được tham chiếu đứng trước)
    static List<AsmInfo> OrderByDeps(IEnumerable<AsmInfo> asms)
    {
        var list = asms.ToList();
        var byOutput = list.Where(a => !string.IsNullOrEmpty(a.Output)).GroupBy(a => a.Output, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        var ordered = new List<AsmInfo>();
        var seen = new HashSet<string>();
        void Visit(AsmInfo a)
        {
            if (!seen.Add(a.Name)) return;
            foreach (var r in a.References)
                if (byOutput.TryGetValue(r, out var dep)) Visit(dep);
            ordered.Add(a);
        }
        foreach (var a in list) Visit(a);
        return ordered;
    }

    // dựng (hoặc dùng lại) bản kiểm nhanh cho assembly tham chiếu assembly vừa đổi chữ ký / thêm thành viên; gọi dưới checkLock
    CSharpCompilation BuildDep(AsmInfo asm, Dictionary<string, CSharpCompilation> built, SourceScan scan = null)
    {
        if (checks.TryGetValue(asm.Name, out var have) && have.Last != null)
        {
            built[asm.Output] = have.Last;
            return have.Last;
        }
        var comp = Build(asm, asm.Sources.Where(File.Exists).ToList(), built, scan);
        if (comp == null) return null;
        var gens = Generators(asm);
        var cst = checks[asm.Name];
        if (gens?.Count > 0 && cst.DriverKey == GenDriverKey(asm, cst) && CanReuseGenerated(cst)) comp = comp.AddSyntaxTrees(cst.GenTrees);
        else if (gens?.Count > 0) comp = RunGenerators(asm, comp, gens, out _);
        cst.Last = comp;
        built[asm.Output] = comp;
        return comp;
    }

    // file .cs mới (Unity chưa biết, trong Assets hoặc package sửa được) -> assembly sẽ chứa nó: thư mục có .asmdef / .asmref sâu nhất,
    // không có thì luật thư mục đặc biệt của Assets (Editor, Plugins / Standard Assets = firstpass). Không đoán được assembly thì bỏ
    // (Unity tự lo). File Unity đã bỏ qua lúc biên dịch đủ (asmdef có defineConstraints chưa thỏa...) không phải file mới.
    Dictionary<string, List<string>> NewFilesByAssembly(SourceScan scan, Ctx targetCtx = null)
    {
        var result = new Dictionary<string, List<string>>();
        var curCtx = targetCtx ?? ctx;
        if (curCtx == null) return result;
        var known = KnownSources(curCtx);
        var assets = Paths.Norm(Path.Combine(curCtx.Project, "Assets"));
        var fresh = scan.Cs.Where(f => !known.Contains(f) && !IgnoredByUnity(f)).ToList();
        if (fresh.Count == 0) return result;

        var roots = new List<(string dir, string asm)>();
        // .asmdef Unity chưa biết (assembly mới): file dưới nó không đoán được -> asm null, bỏ qua (kẻo tưởng là Assembly-CSharp mà báo lỗi sai)
        var knownDefs = new HashSet<string>(curCtx.Assemblies.Where(a => !string.IsNullOrEmpty(a.AsmDef)).Select(a => a.AsmDef), StringComparer.OrdinalIgnoreCase);
        foreach (var def in scan.AsmDefs)
            if (!knownDefs.Contains(def)) roots.Add((Path.GetDirectoryName(def).Replace('\\', '/'), null));
        var byGuid = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var a in curCtx.Assemblies.Where(a => !string.IsNullOrEmpty(a.AsmDef)))
        {
            roots.Add((Path.GetDirectoryName(a.AsmDef).Replace('\\', '/'), a.Name));
            var meta = a.AsmDef + ".meta";
            var g = File.Exists(meta) ? rxAsmDefGuid.Match(Shared.ReadAllText(meta)) : Match.Empty;
            if (g.Success) byGuid[g.Groups[1].Value] = a.Name;
        }
        foreach (var asmref in scan.AsmRefs)
        {
            try
            {
                using var asmrefDoc = JsonDocument.Parse(Shared.ReadAllText(asmref));
                var reference = asmrefDoc.RootElement.GetProperty("reference").GetString() ?? "";
                var name = reference.StartsWith("GUID:", StringComparison.OrdinalIgnoreCase) ? byGuid.GetValueOrDefault(reference[5..]) : reference;
                roots.Add((Path.GetDirectoryName(asmref).Replace('\\', '/'), name)); // name null: không đoán được
            }
            catch (Exception ex) { Log.Swallow("Check.AsmRefParse", ex); }
        }
        var names = new HashSet<string>(curCtx.Assemblies.Select(a => a.Name));
        foreach (var f in fresh)
        {
            var root = roots.Where(r => f.StartsWith(r.dir + "/", StringComparison.OrdinalIgnoreCase)).OrderByDescending(r => r.dir.Length).FirstOrDefault();
            var owner = root.asm;
            if (root.dir != null && owner == null) continue; // dưới asmdef / asmref chưa biết
            if (owner == null && !Under(f, assets)) continue; // file của package không có asmdef: Unity không biên dịch
            if (owner == null)
            {
                var rel = Paths.Rel(f);
                var dirs = rel.Split('/')[..^1];
                bool editor = dirs.Contains("Editor");
                bool first = rel.StartsWith("Assets/Plugins/") || rel.StartsWith("Assets/Standard Assets/") || rel.StartsWith("Assets/Pro Standard Assets/");
                owner = "Assembly-CSharp" + (editor ? "-Editor" : "") + (first ? "-firstpass" : "");
            }
            if (!names.Contains(owner)) continue;
            if (!result.TryGetValue(owner, out var list)) result[owner] = list = new List<string>();
            list.Add(f);
        }
        return result;
    }

    CSharpCompilation Build(AsmInfo a, List<string> files, Dictionary<string, CSharpCompilation> built, SourceScan scan = null, bool allowHybrid = true)
    {
        var ao = GetAsmOpts(a);
        var parse = ao.Parse;
        bool allowUnsafe = ao.Unsafe;
        var extAliases = ao.ExternAliases;
        string optsKey = ao.CheckOptsKey;
        var trees = new Dictionary<string, SyntaxTree>(files.Count, StringComparer.OrdinalIgnoreCase);
        if (files.Count >= 32 && !(allowHybrid && hybrid != null))
        {
            var parsed = new SyntaxTree[files.Count];
            var popts = new ParallelOptions { MaxDegreeOfParallelism = Math.Max(2, Environment.ProcessorCount - 1) };
            Parallel.For(0, files.Count, popts, i => parsed[i] = Tree(files[i], parse, optsKey, scan, allowHybrid: false));
            for (int i = 0; i < files.Count; i++) trees[files[i]] = parsed[i];
        }
        else
        {
            foreach (var f in files) trees[f] = Tree(f, parse, optsKey, scan, allowHybrid);
        }
        var list = new List<MetadataReference>();
        foreach (var path in a.References.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (built.TryGetValue(path, out var c)) { list.Add(c.ToMetadataReference()); continue; }
            if (!StatRef(path).exists) return null; // assembly được tham chiếu chưa từng biên dịch được: không kiểm
            list.Add(Ref(path));
        }
        foreach (var (alias, apath) in extAliases)
        {
            if (built.TryGetValue(apath, out var bc)) list.Add(bc.ToMetadataReference(aliases: System.Collections.Immutable.ImmutableArray.Create(alias)));
            else if (StatRef(apath).exists) list.Add(RefWithAlias(apath, alias));
        }
        if (!checks.TryGetValue(a.Name, out var st) || st.OptsKey != optsKey)
        {
            // đa luồng (Program.cs đã chừa sẵn luồng dư trên ThreadPool để /ping luôn trả lời ngay)
            var opts = new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: allowUnsafe, concurrentBuild: true,
                optimizationLevel: OptimizationLevel.Debug, nullableContextOptions: NullableContextOptions.Disable,
                specificDiagnosticOptions: AllRuleWarnOptions);
            checks.Set(a.Name, st = new CheckState { OptsKey = optsKey, Comp = CSharpCompilation.Create(a.Name, trees.Values, list, opts) });
            foreach (var kv in trees) st.Trees[kv.Key] = kv.Value;
            return st.Comp;
        }
        // cùng tùy chọn: sửa bản cũ (ReplaceSyntaxTree giữ vị trí + tái dùng tốt hơn Remove+Add)
        var comp = st.Comp;
        var removed = new List<SyntaxTree>();
        var addedTrees = new List<SyntaxTree>();
        foreach (var kv in st.Trees)
        {
            if (!trees.TryGetValue(kv.Key, out var nextTree)) removed.Add(kv.Value);
            else if (!ReferenceEquals(nextTree, kv.Value)) comp = comp.ReplaceSyntaxTree(kv.Value, nextTree);
        }
        foreach (var kv in trees)
            if (!st.Trees.ContainsKey(kv.Key)) addedTrees.Add(kv.Value);
        if (removed.Count > 0) comp = comp.RemoveSyntaxTrees(removed);
        if (addedTrees.Count > 0) comp = comp.AddSyntaxTrees(addedTrees);
        if (!comp.References.SequenceEqual(list)) comp = comp.WithReferences(list);
        st.Comp = comp;
        st.Trees.Clear();
        foreach (var kv in trees) st.Trees[kv.Key] = kv.Value;
        return comp;
    }

    // số lệnh (vá / kiểm / eval / chụp mốc) đang chạy hoặc đang chờ: làm nóng nền nhường cho chúng (Program.cs đếm)
    public static int Busy;

    // làm nóng trong nền khi nhận ctx: JIT đường xuất bản vá TRƯỚC (lần vá đầu không phải chờ ~98 assembly khác), sau đó nạp cây cú pháp
    // ngoài checkLock và dựng bản kiểm + generator theo từng assembly, luôn nhường khi có lệnh thật đang chạy.
    void WarmCheck(Ctx c)
    {
        new Thread(() =>
        {
            try
            {
                // Chạy WarmEmit trước để JIT sẵn đường vá nóng / eval ngay khi daemon khởi động
                while (Volatile.Read(ref Busy) > 0 && ctx == c) Thread.Sleep(20);
                if (ctx != c) return;
                lock (checkLock) if (ctx == c) WarmEmit(c);

                // dựng sẵn bản biên dịch + chạy generator + kiểm một file mỗi assembly: JIT sẵn đường đi của Roslyn
                var empty = new Dictionary<string, CSharpCompilation>();
                var order = c.Assemblies.Where(a => Editable(a) && File.Exists(a.Output))
                    .Select(a => (a, last: a.Sources.Select(LastWrite).DefaultIfEmpty(DateTime.MinValue).Max()))
                    .OrderByDescending(x => x.last).Select(x => x.a).ToList();
                foreach (var a in order)
                {
                    if (ctx != c) return;
                    // Parse file nguồn NGOÀI checkLock (nhường theo từng lô) để không giữ checkLock hàng trăm ms chặn lệnh thật
                    var ao = GetAsmOpts(a);
                    var files = new List<string>(a.Sources.Count);
                    for (int i = 0; i < a.Sources.Count; i++)
                    {
                        if ((i & 15) == 0)
                        {
                            while (Volatile.Read(ref Busy) > 0 && ctx == c) Thread.Sleep(20);
                            if (ctx != c) return;
                        }
                        var f = a.Sources[i];
                        if (!File.Exists(f)) continue;
                        files.Add(f);
                        Tree(f, ao.Parse, ao.CheckOptsKey, null, allowHybrid: false);
                    }
                    if (files.Count == 0) continue;
                    while (Volatile.Read(ref Busy) > 0 && ctx == c) Thread.Sleep(20);
                    lock (checkLock)
                    {
                        if (ctx != c) return;
                        var comp = Build(a, files, empty, allowHybrid: false);
                        if (comp == null) continue;
                        var gens = Generators(a);
                        if (gens?.Count > 0) comp = RunGenerators(a, comp, gens, out _);
                        comp.GetSemanticModel(checks[a.Name].Trees[files[0]]).GetDiagnostics();
                    }
                }
            }
            catch (Exception ex) { Log.Swallow("Check.WarmCheck", ex); }
        }) { IsBackground = true, Priority = ThreadPriority.BelowNormal, Name = "warm-check" }.Start();
    }

    static DateTime LastWrite(string f)
    {
        try { return File.GetLastWriteTimeUtc(f); }
        catch (Exception ex) { Log.Swallow("Check.LastWrite", ex); return DateTime.MinValue; }
    }

    // JIT sẵn đường xuất bản vá / eval (bỏ kiểm quyền truy cập, lambda, Emit + PDB) bằng một bản biên dịch riêng (không đụng template của
    // phần vá, đang có thể được dùng ở luồng khác): lần vá đầu sau khi daemon khởi động khỏi tốn thêm ~1 s. Tham chiếu dùng chung (Ref)
    // nên Roslyn cũng đã đọc sẵn metadata của chúng.
    void WarmEmit(Ctx c)
    {
        var a = c.Assemblies.FirstOrDefault(x => x.Name == "Assembly-CSharp" && File.Exists(x.Output))
                ?? c.Assemblies.FirstOrDefault(x => Editable(x) && File.Exists(x.Output));
        if (a == null) return;
        var list = a.References.Append(a.Output).Where(File.Exists).Distinct(StringComparer.OrdinalIgnoreCase).Select(Ref).ToList();
        var opts = IgnoreAccessibility(new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, optimizationLevel: OptimizationLevel.Debug,
                allowUnsafe: true, concurrentBuild: false, deterministic: false, nullableContextOptions: NullableContextOptions.Disable)
            .WithMetadataImportOptions(MetadataImportOptions.All).WithGeneralDiagnosticOption(ReportDiagnostic.Suppress)
            .WithSpecificDiagnosticOptions(AllRuleWarnOptions));
        // đi đủ các bước của một lần vá: so cú pháp (SyntaxDiff), so symbol (Verify), viết lại (Holder), Emit
        string Src(string body) => "using System; using System.Linq; using System.Collections.Generic;\n" +
                                   "internal class __LabCodeWarm {\n" +
                                   "  int hp; List<int> l = new List<int>();\n" +
                                   "  int F(object o) { " + body + " }\n" +
                                   "  Func<int> G(int x) { var y = x * 2; return () => x + y + hp; }\n" +
                                   "  static IEnumerable<int> H() { yield return 1; }\n" +
                                   "}\n";
        var parse = ParseOptions(a);
        var oldTree = CSharpSyntaxTree.ParseText(SourceText.From(Src("return hp;"), Encoding.UTF8), parse, "warm.cs");
        var tree = CSharpSyntaxTree.ParseText(SourceText.From(Src("hp += (o?.GetHashCode() ?? 0) + l.Where(x => x > 1).Sum(); return hp;"), Encoding.UTF8), parse, "warm.cs");
        var comp = CSharpCompilation.Create("LabCodeWarm", new[] { tree }, list, opts);
        var model = comp.GetSemanticModel(tree);
        model.GetDiagnostics();
        WarmAnalyzers(comp, tree);
        var changes = SyntaxDiff.Diff(oldTree.GetRoot(), tree.GetRoot());
        foreach (var node in tree.GetRoot().DescendantNodes().Where(Compared)) Key(model.GetSymbolInfo(node).Symbol);
        var (text, _) = Holder.Build(tree, model, changes, 0, "warm.cs", new Dictionary<string, Change>(), new HashSet<string>(), new HashSet<string>(),
            Holder.Plan(new() { (tree, changes, "warm.cs") }, 0), comp);
        comp = comp.AddSyntaxTrees(CSharpSyntaxTree.ParseText(SourceText.From(text, Encoding.UTF8), parse, "warm_holder.cs"));
        using var pe = new MemoryStream();
        using var pdb = new MemoryStream();
        comp.Emit(pe, pdb, options: new Microsoft.CodeAnalysis.Emit.EmitOptions(debugInformationFormat: Microsoft.CodeAnalysis.Emit.DebugInformationFormat.PortablePdb));
    }

    // generator của assembly (null: có DLL analyzer nạp không được -> không chắc code sinh ra đủ)
    List<ISourceGenerator> Generators(AsmInfo a)
    {
        if (a.Analyzers == null) return null; // bridge trong Unity bản cũ không gửi danh sách analyzer: không chắc
        var list = new List<ISourceGenerator>();
        foreach (var p in a.Analyzers)
        {
            var cacheKey = FileKey(p); // DLL analyzer cập nhật tại chỗ (package nhúng / "file:"): nạp lại generator
            if (!generatorCache.TryGetValue(cacheKey, out var g))
            {
                g = null;
                if (File.Exists(p))
                {
                    try
                    {
                        bool failed = false;
                        var reference = new AnalyzerFileReference(p, loader);
                        reference.AnalyzerLoadFailed += (_, _) => failed = true;
                        var found = reference.GetGenerators(LanguageNames.CSharp);
                        if (!failed) g = found.ToList();
                    }
                    catch (Exception ex) { Log.Swallow("Check.LoadGenerators", ex); g = null; }
                }
                generatorCache.Set(cacheKey, g);
            }
            if (g == null) return null;
            list.AddRange(g);
        }
        return list;
    }

    // khóa driver generator: DLL analyzer (kèm giờ ghi + cỡ: đổi tại chỗ thì dựng driver mới, không dùng lại cây đã sinh) + tùy chọn biên dịch
    static string GenDriverKey(AsmInfo a, CheckState st) => string.Join("|", a.Analyzers.Select(FileKey)) + "|" + st.OptsKey;

    // failed: có generator lỗi lúc chạy (CS8784 / CS8785) -> code sinh ra có thể thiếu, lỗi "thiếu tên" không tin được
    CSharpCompilation RunGenerators(AsmInfo a, CSharpCompilation comp, List<ISourceGenerator> gens, out bool failed)
    {
        var st = checks[a.Name];
        string key = GenDriverKey(a, st);
        if (st.Driver == null || st.DriverKey != key)
        {
            st.Driver = CSharpGeneratorDriver.Create(gens, parseOptions: (CSharpParseOptions)comp.SyntaxTrees.First().Options);
            st.DriverKey = key;
        }
        st.Driver = st.Driver.RunGeneratorsAndUpdateCompilation(comp, out var output, out var diags);
        failed = diags.Any(d => d.Id is "CS8784" or "CS8785");
        var user = new HashSet<SyntaxTree>(comp.SyntaxTrees);
        st.GenTrees = output.SyntaxTrees.Where(t => !user.Contains(t)).ToList();
        st.GenInput = new Dictionary<string, SyntaxTree>(st.Trees, StringComparer.OrdinalIgnoreCase);
        st.GenFailed = failed;
        return (CSharpCompilation)output;
    }

    // Chỉ sửa thân hàm / accessor / property => (khai báo y nguyên) kể từ lần chạy generator gần nhất -> dùng lại cây nó đã sinh, khỏi chạy
    // (~90 ms mỗi lần compile trên large project). Generator của Unity / thư viện thường sinh mã từ khai báo + attribute; loại đọc cả thân
    // hàm (hiếm) thì kết quả kiểm có thể lệch: có lỗi thì QuickCheck chạy generator lại để chắc (lỗi không bao giờ chỉ vì dùng lại).
    static bool CanReuseGenerated(CheckState st)
    {
        if (st.GenTrees == null || st.GenInput == null || st.GenInput.Count != st.Trees.Count) return false;
        foreach (var (path, tree) in st.Trees)
        {
            if (!st.GenInput.TryGetValue(path, out var old)) return false;
            if (ReferenceEquals(old, tree)) continue; // không đổi (bộ đệm cây trả đúng đối tượng cũ)
            if (Shape(old.GetRoot()) != Shape(tree.GetRoot())) return false;
        }
        return true;
    }

    internal sealed record PatchTreeEntry(string OptsKey, string OldTxt, string OldShape, string NewTxt, SyntaxTree OldTree, SyntaxTree NewTree);
    internal readonly LruCache<string, PatchTreeEntry> patchTreeCache = new(256, StringComparer.OrdinalIgnoreCase);

    internal bool TryGetPatchTrees(string f, out PatchTreeEntry entry)
    {
        lock (patchTreeCache) return patchTreeCache.TryGetValue(f, out entry);
    }

    // file f so với mốc (bản Unity đã biên dịch) chỉ khác ở thân hàm / accessor / property => (khai báo y nguyên): PatchCore khỏi kiểm nhanh
    bool BodyOnly(AsmInfo asm, AsmBaseline b, string f)
    {
        if (!b.Files.TryGetValue(f, out var st) || Baselines.TextOf(st, f, out _) is not string oldTxt) return false;
        try
        {
            var now = TextOf(f);
            if (now == oldTxt) return true;
            var parse = ParseOptions(asm);
            var optsKey = ParseOptsKey(asm);
            PatchTreeEntry cached;
            lock (patchTreeCache) patchTreeCache.TryGetValue(f, out cached);
            if (cached == null || cached.OptsKey != optsKey || cached.OldTxt != oldTxt)
            {
                var ot = CSharpSyntaxTree.ParseText(SourceText.From(oldTxt, Encoding.UTF8), parse, f);
                var nt = CSharpSyntaxTree.ParseText(SourceText.From(now, Encoding.UTF8), parse, f);
                cached = new PatchTreeEntry(optsKey, oldTxt, Shape(ot.GetRoot()), now, ot, nt);
                lock (patchTreeCache) patchTreeCache.Set(f, cached);
                return cached.OldShape == Shape(nt.GetRoot());
            }
            if (cached.NewTxt != now)
            {
                var nt = CSharpSyntaxTree.ParseText(SourceText.From(now, Encoding.UTF8), parse, f);
                cached = new PatchTreeEntry(optsKey, oldTxt, cached.OldShape, now, cached.OldTree, nt);
                lock (patchTreeCache) patchTreeCache.Set(f, cached);
                return cached.OldShape == Shape(nt.GetRoot());
            }
            return cached.OldShape == Shape(cached.NewTree.GetRoot());
        }
        catch (Exception ex) { Log.Swallow("Check.BodyOnly", ex); return false; }
    }

    // khai báo của file, bỏ thân hàm / accessor / property => / hàm cục bộ (chỉ token, không khoảng trắng / chú thích; kèm #define / #undef đầu file)
    static string Shape(SyntaxNode root)
    {
        var sb = new StringBuilder();
        sb.Append(ActiveDirectivesText(root)).Append('\u0002');
        foreach (var t in root.DescendantTokens(n => !(n is BlockSyntax or ArrowExpressionClauseSyntax
                                                         && n.Parent is BaseMethodDeclarationSyntax or AccessorDeclarationSyntax or BasePropertyDeclarationSyntax or LocalFunctionStatementSyntax)))
            sb.Append(t.Text).Append(' ');
        return sb.ToString();
    }

    // lỗi (Diagnostic) của lần kiểm nhanh gần nhất: áp một phần tìm thành viên chứa lỗi (Partial.cs)
    readonly List<Diagnostic> lastCheckErrors = new();
    readonly List<AnalyzeTarget> lastCheckTargets = new();

    SyntaxTree Tree(string f, CSharpParseOptions parse, string key, SourceScan scan = null, bool allowHybrid = true)
    {
        // áp một phần: bản lai của file (không vào bộ đệm cây theo giờ ghi: file thật vẫn là bản mới)
        if (allowHybrid && hybrid != null && hybrid.TryGetValue(Paths.Norm(f), out var hy)) return CSharpSyntaxTree.ParseText(SourceText.From(hy, Encoding.UTF8), parse, f);
        // giờ ghi + cỡ: từ lượt quét thư mục nếu có (không hỏi hệ điều hành từng file), không thì FileInfo
        var info = scan?.Stat(f);
        DateTime mtime;
        long len;
        if (info != null) (mtime, len) = info.Value;
        else { var fi = new FileInfo(f); mtime = fi.LastWriteTimeUtc; len = fi.Length; }
        lock (treeCache)
            if (treeCache.TryGetValue(f, out var c) && c.mtime == mtime && c.len == len && c.key == key) return c.tree;
        var tree = CSharpSyntaxTree.ParseText(SourceText.From(Shared.ReadAllText(f), Encoding.UTF8), parse, f);
        lock (treeCache) treeCache.Set(f, (mtime, len, key, tree));
        return tree;
    }

    sealed class CachedAsmOpts
    {
        public string RspStamp;
        public CSharpParseOptions Parse;
        public string ParseKey;
        public bool Unsafe;
        public List<(string alias, string path)> ExternAliases;
        public string CheckOptsKey;
    }

    static readonly System.Runtime.CompilerServices.ConditionalWeakTable<AsmInfo, CachedAsmOpts> asmOptsCache = new();
    static readonly Regex LangVerRx = new(@"^[-/]langversion:(.+)$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex DefineRx = new(@"^[-/](?:define|d):(.+)$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex UnsafeRx = new(@"^[-/]unsafe\+?$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex ExternAliasRx = new(@"^[-/](?:reference|r):([A-Za-z_]\w*)=(.+)$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    static string RspStampOf(AsmInfo a)
    {
        var rsps = a.ResponseFiles;
        if (rsps == null || rsps.Count == 0) return "";
        var sb = new StringBuilder();
        for (int i = 0; i < rsps.Count; i++)
        {
            if (i > 0) sb.Append('|');
            sb.Append(rsps[i]).Append(':').Append(LastWrite(rsps[i]).Ticks);
        }
        return sb.ToString();
    }

    static CachedAsmOpts GetAsmOpts(AsmInfo a)
    {
        string stamp = RspStampOf(a);
        if (asmOptsCache.TryGetValue(a, out var cached) && cached.RspStamp == stamp) return cached;
        var extra = ExtraArgs(a).ToList();
        string lang = a.LangVersion ?? "9.0";
        var defs = new List<string>(a.Defines);
        bool allowUnsafe = a.Unsafe;
        var aliases = new List<(string alias, string path)>();
        foreach (var t in extra)
        {
            var lm = LangVerRx.Match(t);
            if (lm.Success) { lang = lm.Groups[1].Value.Trim('"'); continue; }
            var dm = DefineRx.Match(t);
            if (dm.Success) { defs.AddRange(dm.Groups[1].Value.Trim('"').Split(new[] { ';', ',' }, StringSplitOptions.RemoveEmptyEntries)); continue; }
            if (!allowUnsafe && UnsafeRx.IsMatch(t)) { allowUnsafe = true; continue; }
            var em = ExternAliasRx.Match(t);
            if (em.Success)
            {
                var raw = em.Groups[2].Value.Trim('"');
                var full = Paths.Norm(Path.IsPathRooted(raw) ? raw : Path.Combine(Paths.Project, raw));
                if (File.Exists(full)) aliases.Add((em.Groups[1].Value, full));
            }
        }
        LanguageVersionFacts.TryParse(lang, out var lv);
        var distinctDefs = defs.Distinct().ToList();
        var parse = new CSharpParseOptions(lv == LanguageVersion.Default ? LanguageVersion.CSharp9 : lv, DocumentationMode.Parse, SourceCodeKind.Regular, distinctDefs);
        string parseKey = string.Join(";", distinctDefs) + "|" + parse.LanguageVersion;
        string checkKey = parseKey + "|" + allowUnsafe
            + (aliases.Count > 0 ? "|ext:" + string.Join(",", aliases.Select(x => x.alias + "=" + x.path)) : "");
        var fresh = new CachedAsmOpts { RspStamp = stamp, Parse = parse, ParseKey = parseKey, Unsafe = allowUnsafe, ExternAliases = aliases, CheckOptsKey = checkKey };
        asmOptsCache.AddOrUpdate(a, fresh);
        return fresh;
    }

    static CSharpParseOptions ParseOptions(AsmInfo a) => GetAsmOpts(a).Parse;
    static string ParseOptsKey(AsmInfo a) => GetAsmOpts(a).ParseKey;

    // tham số thêm của trình biên dịch: AdditionalCompilerArguments + csc.rsp (kể cả @file lồng bên trong csc.rsp)
    static IEnumerable<string> ExtraArgs(AsmInfo a)
    {
        static IEnumerable<string> FromRspFile(string path, int depth)
        {
            if (depth > 3 || !File.Exists(path)) yield break;
            foreach (var line in Shared.ReadAllLines(path))
            {
                var trimmed = line.Trim();
                if (trimmed.Length == 0 || trimmed.StartsWith('#')) continue;
                foreach (var tok in trimmed.Split((char[])null, StringSplitOptions.RemoveEmptyEntries))
                {
                    if (tok.StartsWith('@') && tok.Length > 1)
                    {
                        var raw = tok[1..].Trim('"');
                        var nested = Paths.Norm(Path.IsPathRooted(raw) ? raw : Path.Combine(Paths.Project, raw));
                        foreach (var sub in FromRspFile(nested, depth + 1)) yield return sub;
                    }
                    else yield return tok;
                }
            }
        }
        foreach (var x in a.Args ?? new List<string>())
        {
            if (x != null && x.StartsWith('@') && x.Length > 1)
            {
                var raw = x[1..].Trim('"');
                var nested = Paths.Norm(Path.IsPathRooted(raw) ? raw : Path.Combine(Paths.Project, raw));
                foreach (var sub in FromRspFile(nested, 0)) yield return sub;
            }
            else if (x != null) yield return x;
        }
        foreach (var rsp in a.ResponseFiles ?? new List<string>())
            foreach (var tok in FromRspFile(rsp, 0)) yield return tok;
    }

    static bool Unsafe(AsmInfo a) => GetAsmOpts(a).Unsafe;

    static List<(string alias, string path)> ExternAliases(AsmInfo a) => GetAsmOpts(a).ExternAliases;
}
