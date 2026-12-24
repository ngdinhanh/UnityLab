// Phân tích tĩnh các lỗi riêng của Unity (Microsoft.Unity.Analyzers) trên đúng cây cú pháp của file vừa sửa.
// Chỉ chạy trên phần đổi (hàm / kiểu / chỉ thị #if đổi so với mốc), trừ bớt chẩn đoán đã có ở bản mốc để không bao giờ xả cảnh báo cũ.
using System.Collections.Immutable;
using System.Diagnostics;
using System.Reflection;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Text;

namespace HotPatch;

sealed partial class Patcher
{
    internal readonly record struct AnalyzeTarget(AsmInfo Asm, CSharpCompilation Comp, SyntaxTree NewTree, string OldText, string FilePath, SyntaxTree OldTree = null);

    // 18 luật nhóm bug (bật mặc định): biên dịch C# êm nhưng sai hành vi lúc chạy trên Unity.
    // Đã loại UNT0004 (2/2 ca thật là nội suy vật lý chủ đích), UNT0005 (Unity tự trả fixedDeltaTime trong FixedUpdate),
    // UNT0013 (58 ca thật đều là [SerializeField] public dư thừa), UNT0016 (12 ca thật chỉ khuyên dùng nameof, không kiểm tên hàm tồn tại).
    static readonly HashSet<string> BugRules = new(StringComparer.Ordinal)
    {
        "UNT0006", // chữ ký Unity message sai
        "UNT0007", // toán tử ?? trên UnityEngine.Object
        "UNT0008", // toán tử ?. trên UnityEngine.Object
        "UNT0009", // [InitializeOnLoad] thiếu static constructor
        "UNT0010", // new MonoBehaviour / Component trực tiếp
        "UNT0011", // new ScriptableObject trực tiếp
        "UNT0012", // gọi hàm coroutine trực tiếp không qua StartCoroutine (bỏ rơi IEnumerator)
        "UNT0014", // GetComponent<T> với T không phải Component hay interface
        "UNT0015", // [InitializeOnLoadMethod] / [RuntimeInitializeOnLoadMethod] sai chữ ký (không static hoặc có tham số)
        "UNT0020", // [MenuItem] đặt trên hàm không static
        "UNT0023", // toán tử ??= trên UnityEngine.Object
        "UNT0027", // gọi base.OnGUI() trong PropertyDrawer
        "UNT0029", // pattern matching (is null / is not null / {}) trên UnityEngine.Object
        "UNT0030", // Destroy / DestroyImmediate(transform) thay vì gameObject
        "UNT0031", // thao tác Asset không hợp lệ trong hàm gắn LoadAttribute
        "UNT0033", // viết sai hoa thường tên Unity message (OnCollisionenter, update...)
        "UNT0040", // đọc GameObject.isStatic ở code runtime (luôn false trong bản build)
        "UNT0043", // gõ nhầm ký hiệu biên dịch có điều kiện (#if UNITY_EDITRO)
    };

    // 18 luật nhóm perf (tắt mặc định, bật khi --analyze perf): tối ưu hiệu năng / cấp phát bộ nhớ.
    static readonly HashSet<string> PerfRules = new(StringComparer.Ordinal)
    {
        "UNT0001", "UNT0002", "UNT0017", "UNT0018", "UNT0019", "UNT0022",
        "UNT0024", "UNT0026", "UNT0028", "UNT0032", "UNT0036", "UNT0037",
        "UNT0038", "UNT0041", "UNT0042", "UNT0044", "UNT0045", "UNT0046",
    };
    // 10 luật còn lại (UNT0003, UNT0004, UNT0005, UNT0013, UNT0016, UNT0021, UNT0025, UNT0034, UNT0035, UNT0039): nhóm style, luôn tắt.

    // Đặt sẵn ReportDiagnostic.Warn cho mọi luật có thể bật để Template (vốn Suppress cảnh báo CSxxxx) không dập chẩn đoán analyzer,
    // và không phải nhân bản CSharpCompilation bằng WithOptions ở mỗi lượt vá.
    internal static readonly ImmutableDictionary<string, ReportDiagnostic> AllRuleWarnOptions = BuildRuleWarnOptions();

    static ImmutableDictionary<string, ReportDiagnostic> BuildRuleWarnOptions()
    {
        var b = ImmutableDictionary.CreateBuilder<string, ReportDiagnostic>(StringComparer.Ordinal);
        foreach (var id in BugRules) b[id] = ReportDiagnostic.Warn;
        foreach (var id in PerfRules) b[id] = ReportDiagnostic.Warn;
        return b.ToImmutable();
    }

    sealed class AnalyzerBundle
    {
        public ImmutableArray<DiagnosticAnalyzer> Analyzers;
        public Dictionary<string, string> GroupByRule;
    }

    static readonly object bundleLock = new();
    static List<DiagnosticAnalyzer> allLoadedAnalyzers;
    static string loadFailureReason;
    static AnalyzerBundle bugBundle;
    static AnalyzerBundle perfBundle;
    static readonly CompilationWithAnalyzersOptions SharedCwaOptions = new(
        options: null, onAnalyzerException: null, concurrentAnalysis: false, logAnalyzerExecutionTime: false, reportSuppressedDiagnostics: false);
    static readonly System.Runtime.CompilerServices.ConditionalWeakTable<CSharpCompilation, Dictionary<string, CompilationWithAnalyzers>> cwaCache = new();

    static CompilationWithAnalyzers GetOrCreateCwa(CSharpCompilation comp, string normMode, AnalyzerBundle bundle)
    {
        var map = cwaCache.GetOrCreateValue(comp);
        lock (map)
        {
            if (!map.TryGetValue(normMode, out var cwa))
                map[normMode] = cwa = comp.WithAnalyzers(bundle.Analyzers, SharedCwaOptions);
            return cwa;
        }
    }

    static readonly bool ExplicitTimeoutEnv = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("UNITYLAB_ANALYZE_TIMEOUT_MS"));
    static readonly int AnalyzeTimeoutMs = ReadTimeoutMs();
    static int firstAnalyzePending = 1;

    static int ReadTimeoutMs()
    {
        var raw = Environment.GetEnvironmentVariable("UNITYLAB_ANALYZE_TIMEOUT_MS");
        return int.TryParse(raw, out var ms) && ms >= 1 && ms <= 10000 ? ms : 200;
    }

    internal static string NormalizeAnalyze(string mode)
    {
        if (string.IsNullOrWhiteSpace(mode)) return "bug";
        return mode.Trim().ToLowerInvariant() switch
        {
            "none" or "off" or "0" or "false" => "none",
            "perf" or "all" => "perf",
            _ => "bug",
        };
    }

    static AnalyzerBundle GetBundle(string normMode)
    {
        if (normMode == "none") return null;
        lock (bundleLock)
        {
            if (normMode == "perf" && perfBundle != null) return perfBundle;
            if (normMode == "bug" && bugBundle != null) return bugBundle;
            if (loadFailureReason != null) return null;
            if (allLoadedAnalyzers == null)
            {
                string baseDir = AppContext.BaseDirectory;
                string dll = Path.Combine(baseDir, "Microsoft.Unity.Analyzers.dll");
                if (!File.Exists(dll)) dll = Path.Combine(baseDir, "..", "analyzers", "Microsoft.Unity.Analyzers.dll");
                if (!File.Exists(dll))
                {
                    loadFailureReason = "Microsoft.Unity.Analyzers.dll not found";
                    Log.Write("analyze: " + loadFailureReason);
                    return null;
                }
                try
                {
                    var asm = Assembly.Load(Shared.ReadAllBytes(dll));
                    Type[] types;
                    try { types = asm.GetTypes(); }
                    catch (ReflectionTypeLoadException ex) { types = ex.Types.Where(t => t != null).ToArray(); }
                    var list = new List<DiagnosticAnalyzer>();
                    foreach (var t in types)
                    {
                        if (t.IsAbstract || !typeof(DiagnosticAnalyzer).IsAssignableFrom(t)) continue;
                        try
                        {
                            if (Activator.CreateInstance(t) is DiagnosticAnalyzer da) list.Add(da);
                        }
                        catch (Exception ex) { Log.Swallow("Analyze.CreateAnalyzer", ex); /* bỏ qua kiểu không khởi tạo được */ }
                    }
                    allLoadedAnalyzers = list;
                }
                catch (Exception e)
                {
                    loadFailureReason = e.GetType().Name + ": " + e.Message;
                    Log.Write("analyze load failed: " + loadFailureReason);
                    return null;
                }
            }
            bugBundle ??= CreateBundle(includePerf: false);
            if (normMode == "perf") perfBundle ??= CreateBundle(includePerf: true);
            return normMode == "perf" ? perfBundle : bugBundle;
        }
    }

    static AnalyzerBundle CreateBundle(bool includePerf)
    {
        var groups = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var id in BugRules) groups[id] = "bug";
        if (includePerf) foreach (var id in PerfRules) groups[id] = "perf";
        var active = allLoadedAnalyzers
            .Where(a => a.SupportedDiagnostics.Any(d => groups.ContainsKey(d.Id)))
            .ToImmutableArray();
        return new AnalyzerBundle { Analyzers = active, GroupByRule = groups };
    }

    // Khởi động nền ngay khi daemon vừa mở cổng: nạp sẵn DLL và chạy thử 1 cây cú pháp giả qua CompilationWithAnalyzers
    // để JIT sẵn toàn bộ đường chạy của Roslyn Analyzer trước khi lệnh /patch đầu tiên kịp tới.
    internal static void PrewarmAtStartup()
    {
        try
        {
            var bundle = GetBundle("perf");
            if (bundle == null || bundle.Analyzers.IsEmpty) return;
            var tree = CSharpSyntaxTree.ParseText(
                "namespace UnityEngine { public class Object {} public class Component : Object {} public class Behaviour : Component {} public class MonoBehaviour : Behaviour {} }\n" +
                "class __Warm : UnityEngine.MonoBehaviour { UnityEngine.Object a, b; void Update() { var c = a ?? b; if (c is null) {} } }",
                CSharpParseOptions.Default, "__Warm.cs");
            var corlib = MetadataReference.CreateFromFile(typeof(object).Assembly.Location);
            var comp = CSharpCompilation.Create(
                "__WarmAsm", new[] { tree }, new[] { corlib },
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, specificDiagnosticOptions: AllRuleWarnOptions));
            using var cts = new CancellationTokenSource(2000);
            var cwa = comp.WithAnalyzers(bundle.Analyzers, new CompilationWithAnalyzersOptions(
                options: null, onAnalyzerException: null, concurrentAnalysis: false, logAnalyzerExecutionTime: false, reportSuppressedDiagnostics: false));
            var model = comp.GetSemanticModel(tree);
            cwa.GetAnalyzerSyntaxDiagnosticsAsync(tree, cts.Token).GetAwaiter().GetResult();
            cwa.GetAnalyzerSemanticDiagnosticsAsync(model, null, cts.Token).GetAwaiter().GetResult();
            Interlocked.Exchange(ref firstAnalyzePending, 0);
        }
        catch (Exception ex) { Log.Swallow("Analyze.Prewarm", ex); }
    }

    // Làm nóng bộ phân tích nhóm bug trên luồng nền sau WarmEmit để lần compile đầu tiên không gánh chi phí nạp DLL + JIT analyzer.
    void WarmAnalyzers(CSharpCompilation comp, SyntaxTree tree)
    {
        try
        {
            var bundle = GetBundle("bug");
            if (bundle == null || bundle.Analyzers.IsEmpty) return;
            using var cts = new CancellationTokenSource(1000);
            var cwa = comp.WithAnalyzers(bundle.Analyzers, new CompilationWithAnalyzersOptions(
                options: null, onAnalyzerException: null, concurrentAnalysis: false, logAnalyzerExecutionTime: false, reportSuppressedDiagnostics: false));
            var model = comp.GetSemanticModel(tree);
            cwa.GetAnalyzerSyntaxDiagnosticsAsync(tree, cts.Token).GetAwaiter().GetResult();
            cwa.GetAnalyzerSemanticDiagnosticsAsync(model, null, cts.Token).GetAwaiter().GetResult();
        }
        catch (Exception ex) { Log.Swallow("Analyze.WarmAnalyzers", ex); }
    }

    void AnalyzeFromQuickCheck(string mode, PatchResult r, bool preemptOnClient = false)
    {
        if (preemptOnClient && Volatile.Read(ref ClientWaiting) > 0) return;
        List<AnalyzeTarget> targets;
        lock (checkLock) targets = lastCheckTargets.ToList();
        if (targets.Count > 0) AnalyzeTargets(mode, targets, r, preemptOnClient);
    }

    void AnalyzeTargets(string mode, List<AnalyzeTarget> targets, PatchResult r, bool preemptOnClient = false)
    {
        var res = RunAnalyzeTargets(mode, targets, preemptOnClient);
        ApplyAnalyzeResult(res, r);
    }

    internal static void ApplyAnalyzeResult((List<AnalyzerDiag> warnings, string note, long ms) res, PatchResult r)
    {
        if (res.ms >= 0) r.Timings["analyze"] = r.Timings.GetValueOrDefault("analyze") + res.ms;
        if (!string.IsNullOrEmpty(res.note) && string.IsNullOrEmpty(r.AnalyzeNote)) r.AnalyzeNote = res.note;
        if (res.warnings is { Count: > 0 })
        {
            if (r.AnalyzerWarnings == null) r.AnalyzerWarnings = res.warnings;
            else
            {
                var seen = new HashSet<(string, int, int, string, string)>(r.AnalyzerWarnings.Select(w => (w.File, w.Line, w.Col, w.Id, w.Message)));
                foreach (var w in res.warnings)
                    if (seen.Add((w.File, w.Line, w.Col, w.Id, w.Message))) r.AnalyzerWarnings.Add(w);
                r.AnalyzerWarnings.Sort((a, b) =>
                {
                    int c = string.Compare(a.File, b.File, StringComparison.Ordinal);
                    if (c != 0) return c;
                    c = a.Line.CompareTo(b.Line);
                    return c != 0 ? c : a.Col.CompareTo(b.Col);
                });
            }
        }
    }

    (List<AnalyzerDiag> warnings, string note, long ms) RunAnalyzeTargets(string mode, List<AnalyzeTarget> targets, bool preemptOnClient = false)
    {
        string norm = NormalizeAnalyze(mode);
        if (norm == "none" || targets == null || targets.Count == 0) return (null, null, -1);
        var sw = Stopwatch.StartNew();
        var bundle = GetBundle(norm);
        if (bundle == null || bundle.Analyzers.IsEmpty)
            return (null, loadFailureReason != null ? "static analysis unavailable: " + loadFailureReason : null, -1);
        var found = new List<AnalyzerDiag>();
        var seen = new HashSet<(string file, int line, int col, string id, string msg)>();
        string note = null;
        int scaledBudget = ExplicitTimeoutEnv
            ? AnalyzeTimeoutMs
            : Math.Clamp(AnalyzeTimeoutMs + Math.Max(0, targets.Count - 1) * 40, AnalyzeTimeoutMs, 1000);
        int budgetMs = Interlocked.Exchange(ref firstAnalyzePending, 0) == 1 && !ExplicitTimeoutEnv
            ? Math.Max(scaledBudget, 800)
            : scaledBudget;
        using var cts = new CancellationTokenSource(budgetMs);
        var ct = cts.Token;
        try
        {
            foreach (var t in targets)
            {
                if (preemptOnClient && Volatile.Read(ref ClientWaiting) > 0)
                    return (null, null, sw.ElapsedMilliseconds);
                ct.ThrowIfCancellationRequested();
                var newText = t.NewTree.GetText();
                if (t.OldText != null && newText.ToString() == t.OldText) continue;

                SyntaxTree oldTree = t.OldTree;
                List<TextSpan> newSpans = null;
                List<TextSpan> oldSpans = null;
                if (t.OldText != null)
                {
                    if (oldTree == null)
                    {
                        var optsKey = ParseOptsKey(t.Asm);
                        oldTree = TryGetPatchTrees(t.FilePath, out var ptc) && ptc.OptsKey == optsKey && ptc.OldTxt == t.OldText
                            ? ptc.OldTree
                            : CSharpSyntaxTree.ParseText(SourceText.From(t.OldText, Encoding.UTF8), (CSharpParseOptions)t.NewTree.Options, t.FilePath);
                    }
                    CollectChangedScopes(oldTree, t.NewTree, out newSpans, out oldSpans);
                    if (newSpans.Count == 0) continue; // chỉ đổi khoảng trắng / chú thích thường
                }

                var cwa = GetOrCreateCwa(t.Comp, norm, bundle);

                var rawNew = RunOnTree(cwa, t.Comp, t.NewTree, newSpans, bundle.GroupByRule, ct);
                if (rawNew.Count == 0) continue;

                // Có ít nhất 1 chẩn đoán ở phần sửa trên file cũ: chạy trên đúng vùng tương ứng của oldTree để trừ bỏ cảnh báo cũ sẵn có.
                // Nếu oldSpans rỗng (thêm hàm / kiểu hoàn toàn mới) thì bản cũ không có vùng tương ứng: khỏi quét cả file cũ.
                Dictionary<(string id, string msg, string lineText), int> oldCounts = null;
                if (oldTree != null && oldSpans is { Count: > 0 })
                {
                    var oldComp = t.Comp.ReplaceSyntaxTree(t.NewTree, oldTree);
                    var oldCwa = GetOrCreateCwa(oldComp, norm, bundle);
                    var rawOld = RunOnTree(oldCwa, oldComp, oldTree, oldSpans, bundle.GroupByRule, ct);
                    if (rawOld.Count > 0)
                    {
                        var oldLines = oldTree.GetText().Lines;
                        oldCounts = new Dictionary<(string id, string msg, string lineText), int>();
                        foreach (var od in rawOld)
                        {
                            var key = (od.Id, od.GetMessage(), LineSnippet(oldLines, od));
                            oldCounts[key] = oldCounts.GetValueOrDefault(key) + 1;
                        }
                    }
                }

                var newLines = newText.Lines;
                var changedLineNums = oldTree != null ? ChangedLineSet(t.OldText, newText.ToString()) : null;
                // Ưu tiên giữ chẩn đoán nằm trên dòng thực sự đổi chữ khi cùng một câu lệnh lặp lại nhiều lần trong một hàm.
                foreach (var d in rawNew.OrderByDescending(x => changedLineNums != null && IsOnChangedLine(x, changedLineNums) ? 1 : 0))
                {
                    if (oldCounts != null)
                    {
                        var key = (d.Id, d.GetMessage(), LineSnippet(newLines, d));
                        if (oldCounts.TryGetValue(key, out var c) && c > 0)
                        {
                            oldCounts[key] = c - 1;
                            continue;
                        }
                    }
                    if (!bundle.GroupByRule.TryGetValue(d.Id, out var grp)) continue;
                    var span = d.Location.GetMappedLineSpan();
                    var path = span.HasMappedPath ? span.Path : d.Location.SourceTree?.FilePath ?? t.FilePath;
                    var rel = Path.IsPathRooted(path) ? Paths.Rel(path) : path.Replace('\\', '/');
                    int line = span.StartLinePosition.Line + 1;
                    int col = span.StartLinePosition.Character + 1;
                    var msg = d.GetMessage();
                    if (seen.Add((rel, line, col, d.Id, msg)))
                        found.Add(new AnalyzerDiag { File = rel, Line = line, Col = col, Id = d.Id, Group = grp, Message = msg });
                }
            }
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            note = $"static analysis timed out (>{budgetMs} ms), skipped";
            Log.Write($"analyze timed out after {sw.ElapsedMilliseconds} ms");
        }
        catch (Exception e)
        {
            note = "static analysis skipped: " + e.GetType().Name;
            Log.Write("analyze error: " + e.Message);
        }

        if (found.Count > 0)
        {
            found.Sort((a, b) =>
            {
                int c = string.Compare(a.File, b.File, StringComparison.Ordinal);
                if (c != 0) return c;
                c = a.Line.CompareTo(b.Line);
                return c != 0 ? c : a.Col.CompareTo(b.Col);
            });
            return (found, note, sw.ElapsedMilliseconds);
        }
        return (null, note, sw.ElapsedMilliseconds);
    }

    static List<Diagnostic> RunOnTree(CompilationWithAnalyzers cwa, CSharpCompilation comp, SyntaxTree tree, List<TextSpan> filterSpans,
        Dictionary<string, string> enabledGroups, CancellationToken ct)
    {
        var list = new List<Diagnostic>();
        var syntaxDiags = cwa.GetAnalyzerSyntaxDiagnosticsAsync(tree, ct).GetAwaiter().GetResult();
        foreach (var d in syntaxDiags)
            if (enabledGroups.ContainsKey(d.Id) && d.Location.SourceTree == tree && (filterSpans == null || IntersectsAny(d.Location.SourceSpan, filterSpans)))
                list.Add(d);

        var model = comp.GetSemanticModel(tree);
        if (filterSpans == null)
        {
            var semDiags = cwa.GetAnalyzerSemanticDiagnosticsAsync(model, null, ct).GetAwaiter().GetResult();
            foreach (var d in semDiags)
                if (enabledGroups.ContainsKey(d.Id) && d.Location.SourceTree == tree)
                    list.Add(d);
        }
        else
        {
            foreach (var merged in MergeSpans(filterSpans))
            {
                ct.ThrowIfCancellationRequested();
                var semDiags = cwa.GetAnalyzerSemanticDiagnosticsAsync(model, merged, ct).GetAwaiter().GetResult();
                foreach (var d in semDiags)
                    if (enabledGroups.ContainsKey(d.Id) && d.Location.SourceTree == tree && IntersectsAny(d.Location.SourceSpan, filterSpans))
                        list.Add(d);
            }
        }
        return list;
    }

    static bool IntersectsAny(TextSpan target, List<TextSpan> spans)
    {
        foreach (var s in spans)
            if (s.IntersectsWith(target) || s.Contains(target.Start))
                return true;
        return false;
    }

    static List<TextSpan> MergeSpans(List<TextSpan> spans)
    {
        var sorted = spans.OrderBy(s => s.Start).ToList();
        var merged = new List<TextSpan>();
        if (sorted.Count == 0) return merged;
        var cur = sorted[0];
        for (int i = 1; i < sorted.Count; i++)
        {
            var next = sorted[i];
            if (next.Start <= cur.End + 512)
                cur = TextSpan.FromBounds(cur.Start, Math.Max(cur.End, next.End));
            else
            {
                merged.Add(cur);
                cur = next;
            }
        }
        merged.Add(cur);
        return merged;
    }

    // Xác định các vùng khai báo (hàm / thành viên / kiểu) và chỉ thị #if đổi giữa bản mốc và bản mới.
    // Chỉ sửa thân hàm (Shape của kiểu không đổi): chỉ quét đúng thành viên đổi. Sửa chữ ký / thêm thành viên / sửa attribute: quét cả kiểu chứa nó.
    static void CollectChangedScopes(SyntaxTree oldTree, SyntaxTree newTree, out List<TextSpan> newSpans, out List<TextSpan> oldSpans)
    {
        newSpans = new List<TextSpan>();
        oldSpans = new List<TextSpan>();
        var oldRoot = oldTree.GetRoot();
        var newRoot = newTree.GetRoot();

        var oldTypes = new Dictionary<string, List<BaseTypeDeclarationSyntax>>(StringComparer.Ordinal);
        foreach (var td in oldRoot.DescendantNodes().OfType<BaseTypeDeclarationSyntax>())
        {
            var key = AnalyzeTypeKey(td);
            if (!oldTypes.TryGetValue(key, out var list)) oldTypes[key] = list = new List<BaseTypeDeclarationSyntax>();
            list.Add(td);
        }

        var newTypes = new Dictionary<string, List<BaseTypeDeclarationSyntax>>(StringComparer.Ordinal);
        var newTypeList = newRoot.DescendantNodes().OfType<BaseTypeDeclarationSyntax>().ToList();
        foreach (var td in newTypeList)
        {
            var key = AnalyzeTypeKey(td);
            if (!newTypes.TryGetValue(key, out var list)) newTypes[key] = list = new List<BaseTypeDeclarationSyntax>();
            list.Add(td);
        }

        foreach (var td in newTypeList)
        {
            var key = AnalyzeTypeKey(td);
            if (!oldTypes.TryGetValue(key, out var oldList))
            {
                // Kiểu mới hoàn toàn trong file cũ
                newSpans.Add(td.FullSpan);
                continue;
            }
            string oldShape = string.Join("\n", oldList.Select(TypeOwnShape));
            string newShape = string.Join("\n", newTypes[key].Select(TypeOwnShape));
            if (oldShape != newShape || td is EnumDeclarationSyntax)
            {
                if (td is EnumDeclarationSyntax && NormNode(td) == string.Join("\n", oldList.Select(NormNode))) continue;
                newSpans.Add(td.FullSpan);
                foreach (var otd in oldList) oldSpans.Add(otd.FullSpan);
                continue;
            }
            if (td is not TypeDeclarationSyntax typeDecl) continue;
            var oldMemberNorms = new HashSet<string>(StringComparer.Ordinal);
            var oldMembersBySig = new Dictionary<string, List<TextSpan>>(StringComparer.Ordinal);
            foreach (var otd in oldList.OfType<TypeDeclarationSyntax>())
            {
                foreach (var om in otd.Members)
                {
                    if (om is BaseTypeDeclarationSyntax) continue;
                    oldMemberNorms.Add(NormNode(om));
                    var sig = Shape(om);
                    if (!oldMembersBySig.TryGetValue(sig, out var sl)) oldMembersBySig[sig] = sl = new List<TextSpan>();
                    sl.Add(om.FullSpan);
                }
            }
            foreach (var nm in typeDecl.Members)
            {
                if (nm is BaseTypeDeclarationSyntax) continue; // kiểu lồng nhau được xét riêng ở vòng ngoài
                if (oldMemberNorms.Contains(NormNode(nm))) continue;
                newSpans.Add(nm.FullSpan);
                if (oldMembersBySig.TryGetValue(Shape(nm), out var sl)) oldSpans.AddRange(sl);
            }
        }

        // Chỉ thị #if / #elif đổi hoặc mới (kể cả nằm ở đầu file ngoài mọi class, cho UNT0043).
        if (oldRoot.ContainsDirectives || newRoot.ContainsDirectives)
        {
            var oldDirectives = new Dictionary<string, int>(StringComparer.Ordinal);
            if (oldRoot.ContainsDirectives)
                foreach (var tr in oldRoot.DescendantTrivia(descendIntoTrivia: true))
                    if (tr.IsKind(SyntaxKind.IfDirectiveTrivia) || tr.IsKind(SyntaxKind.ElifDirectiveTrivia))
                    {
                        var k = tr.ToString().Trim();
                        oldDirectives[k] = oldDirectives.GetValueOrDefault(k) + 1;
                    }
            if (newRoot.ContainsDirectives)
                foreach (var tr in newRoot.DescendantTrivia(descendIntoTrivia: true))
                    if (tr.IsKind(SyntaxKind.IfDirectiveTrivia) || tr.IsKind(SyntaxKind.ElifDirectiveTrivia))
                    {
                        var k = tr.ToString().Trim();
                        if (oldDirectives.TryGetValue(k, out var c) && c > 0) oldDirectives[k] = c - 1;
                        else newSpans.Add(tr.FullSpan);
                    }
        }
    }

    // Hình dáng khai báo của riêng kiểu td (không tính kiểu con lồng bên trong) để biết có phải chỉ sửa thân hàm không.
    static string TypeOwnShape(BaseTypeDeclarationSyntax td)
    {
        var sb = new StringBuilder();
        foreach (var t in td.DescendantTokens(n =>
            !(n != td && n is BaseTypeDeclarationSyntax) &&
            !(n is BlockSyntax or ArrowExpressionClauseSyntax
              && n.Parent is BaseMethodDeclarationSyntax or AccessorDeclarationSyntax or BasePropertyDeclarationSyntax or LocalFunctionStatementSyntax)))
            sb.Append(t.Text).Append(' ');
        return sb.ToString();
    }

    static string AnalyzeTypeKey(BaseTypeDeclarationSyntax td)
    {
        var parts = new List<string>();
        for (SyntaxNode cur = td; cur != null; cur = cur.Parent)
        {
            if (cur is TypeDeclarationSyntax t)
                parts.Add(t.Identifier.ValueText + "`" + (t.TypeParameterList?.Parameters.Count ?? 0));
            else if (cur is EnumDeclarationSyntax e)
                parts.Add(e.Identifier.ValueText);
            else if (cur is BaseNamespaceDeclarationSyntax ns)
                parts.Add(ns.Name.ToString());
        }
        parts.Reverse();
        return string.Join(".", parts);
    }

    static string NormNode(SyntaxNode n) => n.ToFullString().Replace("\r\n", "\n").Trim();

    static string LineSnippet(TextLineCollection lines, Diagnostic d)
    {
        int idx = d.Location.GetLineSpan().StartLinePosition.Line;
        return idx >= 0 && idx < lines.Count ? lines[idx].ToString().Trim() : "";
    }

    static bool IsOnChangedLine(Diagnostic d, HashSet<int> changedLines)
    {
        var span = d.Location.GetLineSpan();
        for (int ln = span.StartLinePosition.Line; ln <= span.EndLinePosition.Line; ln++)
            if (changedLines.Contains(ln)) return true;
        return false;
    }

    static HashSet<int> ChangedLineSet(string oldText, string newText)
    {
        var oldLines = oldText.Replace("\r\n", "\n").Split('\n');
        var newLines = newText.Replace("\r\n", "\n").Split('\n');
        int pre = 0, maxPre = Math.Min(oldLines.Length, newLines.Length);
        while (pre < maxPre && oldLines[pre] == newLines[pre]) pre++;
        int suf = 0, maxSuf = maxPre - pre;
        while (suf < maxSuf && oldLines[oldLines.Length - 1 - suf] == newLines[newLines.Length - 1 - suf]) suf++;
        var set = new HashSet<int>();
        for (int i = pre; i < newLines.Length - suf; i++) set.Add(i);
        return set;
    }
}
