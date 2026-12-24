// Vá thẳng hàm lambda GỐC (dòng 1 của bảng đối chiếu với Hot Reload). Hàm có lambda được vá thì lần gọi sau tạo delegate mới từ bản vá,
// nhưng delegate tạo TỪ TRƯỚC (AddListener trong Start, gán vào field / event, lưu trong list) vẫn trỏ vào hàm lambda gốc trong DLL
// (<Update>b__12_0, <>c__DisplayClass12_0.<Update>b__0, <Start>g__Local|5_0) nên chạy code cũ. Ở đây:
//   1. lambda trong mã nguồn mốc <-> hàm sinh trong DLL: điểm dòng đầu của hàm sinh (PDB, LambdaIndex) nằm trong lambda nào;
//   2. lambda cũ <-> lambda mới trong cùng hàm: neo bằng lambda không đổi chữ (dãy con chung dài nhất), khoảng giữa hai neo cùng số lambda
//      thì ghép theo thứ tự; hàm cục bộ ghép theo tên;
//   3. lambda đổi chữ có cặp: sinh hàm thay thế cùng chữ ký ở mức máy với hàm sinh gốc rồi vá như hàm thường:
//        - hàm instance của kiểu người dùng (lambda chỉ bắt this): static R F(Kiểu @this, tham số)
//        - hàm của <>c (lambda không bắt gì): static R F(object __hrc, tham số)
//        - hàm của lớp closure (bắt biến cục bộ): static R F(object __hrc, tham số); biến bắt giữ đọc / ghi đúng field của closure cũ qua
//          UnityLab.HotRef (ref tới field, đi theo chuỗi closure ngoài CS$<>8__locals*), this qua field <>4__this
//      Lambda mới bắt biến mà closure cũ không có, đổi chữ ký, hay trong hàm / kiểu generic: không vá được, ghi rõ trong kết quả.
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace HotPatch;

// ngữ cảnh vá lambda của một lần vá (một assembly)
sealed class LambdaContext
{
    public Func<LambdaIndex> Load;                  // đọc DLL / PDB khi cần (lần vá không đổi lambda nào thì khỏi đọc)
    LambdaIndex index;
    bool loaded;
    public LambdaIndex Index { get { if (!loaded) { loaded = true; index = Load?.Invoke(); } return index; } }
    public int Counter;                             // số đếm tên hàm thay thế (mọi file của lần vá)
    public readonly Dictionary<int, string> Skip = new(); // token -> lý do: hàm thay thế biên dịch lỗi lần trước, lần này không sinh
    public bool Supported;                          // bridge trong Unity có UnityLab.HotRef
    public readonly HashSet<int> Done = new();      // token hàm sinh đã có hàm thay thế (khởi tạo field dùng chung giữa các constructor)
    public readonly List<string> Detoured = new();  // mô tả lambda đã vá thẳng
    public readonly List<string> Missed = new();    // lambda đổi chữ có thể đã đăng ký mà không vá thẳng được (lý do)
    public readonly HashSet<string> LiveCoroutines = new(StringComparer.Ordinal); // coroutine đã vá thẳng MoveNext() đang chạy
    public readonly Dictionary<string, Dictionary<SyntaxNode, List<DllLambda>>> ByFile = new(StringComparer.OrdinalIgnoreCase);

    // dựng lại bản vá (lần trước có hàm thay thế lambda biên dịch lỗi): giữ Skip, chỉ mục DLL và bản đồ theo file
    public void Reset()
    {
        Counter = 0;
        Done.Clear();
        Detoured.Clear();
        Missed.Clear();
        LiveCoroutines.Clear();
    }
}

static partial class Holder
{
    internal static bool IsLambda(SyntaxNode n) => n is AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax;
    internal static bool IsLambdaOrQuery(SyntaxNode n) => IsLambda(n) || n is QueryExpressionSyntax;

    internal static List<SyntaxNode> LambdasIn(IEnumerable<SyntaxNode> scopes) =>
        scopes == null ? new List<SyntaxNode>() : scopes.Where(s => s != null).SelectMany(s => s.DescendantNodesAndSelf()).Where(IsLambda).Distinct().ToList();

    internal static string Text(SyntaxNode n) => string.Join("\u0001", n.DescendantTokens().Select(t => t.Text));

    // lambda cũ trong cây mốc -> hàm sinh trong DLL (điểm dòng đầu nằm trong lambda trong cùng)
    static Dictionary<SyntaxNode, List<DllLambda>> MapOld(LambdaContext lc, SyntaxTree oldTree)
    {
        string file = Path.GetFullPath(oldTree.FilePath);
        if (lc.ByFile.TryGetValue(file, out var known)) return known;
        var map = new Dictionary<SyntaxNode, List<DllLambda>>();
        var text = oldTree.GetText();
        var root = oldTree.GetRoot();
        if (lc.Index.ByDoc.TryGetValue(file, out var docLambdas))
            foreach (var l in docLambdas)
            {
                if (l.Line < 1 || l.Line > text.Lines.Count) continue;
                var line = text.Lines[l.Line - 1];
                int pos = Math.Min(line.Start + Math.Max(0, l.Col - 1), Math.Max(line.Start, line.End - 1));
                var node = root.FindToken(pos).Parent?.AncestorsAndSelf().FirstOrDefault(IsLambda);
                if (node == null) continue;
                if (!map.TryGetValue(node, out var list)) map[node] = list = new List<DllLambda>();
                list.Add(l);
            }
        lc.ByFile[file] = map;
        return map;
    }

    // ghép lambda cũ <-> mới. -> (cũ, mới) cho mọi lambda có cặp (kể cả không đổi chữ); lambda cũ không có cặp: mới = null
    internal static List<(SyntaxNode o, SyntaxNode n)> Align(List<SyntaxNode> olds, List<SyntaxNode> news)
    {
        var pairs = new List<(SyntaxNode, SyntaxNode)>();
        // hàm cục bộ: theo tên
        var oldLocal = olds.OfType<LocalFunctionStatementSyntax>().ToList();
        var newLocal = news.OfType<LocalFunctionStatementSyntax>().ToList();
        foreach (var o in oldLocal)
            pairs.Add((o, newLocal.FirstOrDefault(n => n.Identifier.Text == o.Identifier.Text)));
        // lambda / anonymous method: neo bằng lambda không đổi chữ (dãy con chung dài nhất); trong khoảng giữa hai neo ghép theo ngữ cảnh
        // (câu lệnh chứa lambda, mọi lambda thay bằng λ: "Hub.P = λ;", "Fs.Add(λ);" + tham số + độ sâu lồng), còn lại cùng số lượng thì
        // theo thứ tự
        var a = olds.Where(x => x is AnonymousFunctionExpressionSyntax).ToList();
        var b = news.Where(x => x is AnonymousFunctionExpressionSyntax).ToList();
        var matchedOld = new HashSet<SyntaxNode>();
        foreach (var (i, j) in Lcs(a.Select(Text).ToList(), b.Select(Text).ToList(), a.Count, b.Count, (x, y) =>
                 {
                     // khoảng giữa hai neo: ghép theo ngữ cảnh
                     var ga = a.GetRange(x.i0, x.i1 - x.i0);
                     var gb = b.GetRange(y.j0, y.j1 - y.j0);
                     var inner = new List<(int, int)>();
                     foreach (var (p, q) in Lcs(ga.Select(Context).ToList(), gb.Select(Context).ToList(), ga.Count, gb.Count,
                                  (u, v) => u.i1 - u.i0 == v.j1 - v.j0 ? Enumerable.Range(0, u.i1 - u.i0).Select(k => (u.i0 + k, v.j0 + k)) : Enumerable.Empty<(int, int)>()))
                         inner.Add((x.i0 + p, y.j0 + q));
                     return inner;
                 }))
        {
            pairs.Add((a[i], b[j]));
            matchedOld.Add(a[i]);
        }
        foreach (var o in a)
            if (!matchedOld.Contains(o)) pairs.Add((o, null));
        return pairs;
    }

    // ghép hai dãy: phần tử bằng nhau theo dãy con chung dài nhất; mỗi khoảng giữa hai cặp bằng nhau (cả đầu / cuối) giao cho gap()
    // (chỉ số tuyệt đối). -> cặp (i, j)
    static List<(int i, int j)> Lcs(List<string> ta, List<string> tb, int na, int nb,
        Func<(int i0, int i1), (int j0, int j1), IEnumerable<(int, int)>> gap)
    {
        var dp = new int[na + 1, nb + 1];
        for (int i = na - 1; i >= 0; i--)
            for (int j = nb - 1; j >= 0; j--)
                dp[i, j] = ta[i] == tb[j] ? dp[i + 1, j + 1] + 1 : Math.Max(dp[i + 1, j], dp[i, j + 1]);
        var anchors = new List<(int i, int j)>();
        for (int i = 0, j = 0; i < na && j < nb;)
        {
            if (ta[i] == tb[j]) { anchors.Add((i, j)); i++; j++; }
            else if (dp[i + 1, j] >= dp[i, j + 1]) i++;
            else j++;
        }
        var res = new List<(int, int)>();
        int pi = 0, pj = 0;
        foreach (var (i, j) in anchors.Append((na, nb)))
        {
            if (i > pi && j > pj) res.AddRange(gap((pi, i), (pj, j)));
            if (i < na) res.Add((i, j));
            pi = i + 1; pj = j + 1;
        }
        return res;
    }

    // ngữ cảnh của lambda: câu lệnh / khai báo chứa nó, mọi lambda bên trong thay bằng λ, kèm tham số và độ sâu lồng
    static string Context(SyntaxNode l)
    {
        var host = l.Ancestors().FirstOrDefault(n => n is StatementSyntax and not BlockSyntax || n is MemberDeclarationSyntax || n is EqualsValueClauseSyntax) ?? l.Parent;
        var sb = new StringBuilder();
        void Walk(SyntaxNode n)
        {
            foreach (var x in n.ChildNodesAndTokens())
            {
                if (x.IsNode && x.AsNode() is AnonymousFunctionExpressionSyntax) { sb.Append("λ\u0001"); continue; }
                if (x.IsNode) Walk(x.AsNode());
                else sb.Append(x.AsToken().Text).Append('\u0001');
            }
        }
        Walk(host);
        var ps = l switch
        {
            ParenthesizedLambdaExpressionSyntax p => p.ParameterList.ToString(),
            SimpleLambdaExpressionSyntax s => s.Parameter.ToString(),
            AnonymousMethodExpressionSyntax m => m.ParameterList?.ToString() ?? "",
            _ => "",
        };
        return sb + "|" + ps + "|" + l.Ancestors().Count(IsLambda);
    }

    static bool IsImmediateSeqOp(string name) => name is "ToList" or "ToArray" or "ToHashSet" or "ToDictionary" or "ToLookup"
        or "Count" or "LongCount" or "Sum" or "Min" or "Max" or "MinBy" or "MaxBy" or "Average" or "First" or "FirstOrDefault"
        or "Last" or "LastOrDefault" or "Single" or "SingleOrDefault" or "ElementAt" or "ElementAtOrDefault" or "SequenceEqual"
        or "Any" or "All" or "Aggregate";

    static bool IsImmediateCallbackOp(string name) => name is "ForEach" or "Find" or "FindAll" or "FindIndex" or "FindLast" or "FindLastIndex"
        or "Exists" or "TrueForAll" or "RemoveAll" or "Sort" or "ConvertAll";

    static bool IsDeferredLinqOp(string name) => name is "Select" or "Where" or "OrderBy" or "OrderByDescending" or "ThenBy" or "ThenByDescending"
        or "GroupBy" or "SelectMany" or "Take" or "TakeWhile" or "Skip" or "SkipWhile" or "Distinct" or "DistinctBy" or "Reverse"
        or "Zip" or "Join" or "GroupJoin" or "Concat" or "Union" or "Intersect" or "Except" or "Cast" or "OfType"
        or "Append" or "Prepend" or "DefaultIfEmpty" or "Chunk";

    static bool ContainsOwnYieldOrAwait(SyntaxNode root)
    {
        if (root == null) return false;
        foreach (var n in root.DescendantNodesAndSelf(x => x == root || !IsLambda(x)))
        {
            if (n is YieldStatementSyntax or AwaitExpressionSyntax) return true;
            if (n is CommonForEachStatementSyntax fe && fe.AwaitKeyword.IsKind(SyntaxKind.AwaitKeyword)) return true;
            if (n is LocalDeclarationStatementSyntax ld && ld.AwaitKeyword.IsKind(SyntaxKind.AwaitKeyword)) return true;
            if (n is UsingStatementSyntax us && us.AwaitKeyword.IsKind(SyntaxKind.AwaitKeyword)) return true;
        }
        return false;
    }

    static bool IsEnumerableQuery(QueryExpressionSyntax q, SemanticModel model)
    {
        if (model == null || model.SyntaxTree != q.SyntaxTree) return false;
        if (model.GetTypeInfo(q).Type is not INamedTypeSymbol qt
            || TypeMetaName(qt) is not ("System.Collections.Generic.IEnumerable`1" or "System.Linq.IOrderedEnumerable`1" or "System.Linq.IGrouping`2"))
            return false;
        if (model.GetQueryClauseInfo(q.FromClause).CastInfo.Symbol is IMethodSymbol fcSym
            && TypeMetaName((fcSym.ReducedFrom ?? fcSym).OriginalDefinition.ContainingType) != "System.Linq.Enumerable")
            return false;
        for (var body = q.Body; body != null; body = body.Continuation?.Body)
        {
            foreach (var clause in body.Clauses)
            {
                if (clause is OrderByClauseSyntax ob)
                {
                    foreach (var ord in ob.Orderings)
                        if (model.GetSymbolInfo(ord).Symbol is not IMethodSymbol ordSym
                            || TypeMetaName((ordSym.ReducedFrom ?? ordSym).OriginalDefinition.ContainingType) != "System.Linq.Enumerable")
                            return false;
                    continue;
                }
                var qci = model.GetQueryClauseInfo(clause);
                if (qci.OperationInfo.Symbol is not IMethodSymbol opSym
                    || TypeMetaName((opSym.ReducedFrom ?? opSym).OriginalDefinition.ContainingType) != "System.Linq.Enumerable")
                    return false;
                if (qci.CastInfo.Symbol is IMethodSymbol castSym
                    && TypeMetaName((castSym.ReducedFrom ?? castSym).OriginalDefinition.ContainingType) != "System.Linq.Enumerable")
                    return false;
            }
            if (body.SelectOrGroup != null)
            {
                var sgi = model.GetSymbolInfo(body.SelectOrGroup);
                if (sgi.Symbol is IMethodSymbol sgSym)
                {
                    if (TypeMetaName((sgSym.ReducedFrom ?? sgSym).OriginalDefinition.ContainingType) != "System.Linq.Enumerable")
                        return false;
                }
                else if (sgi.CandidateSymbols.Length > 0) return false;
            }
        }
        return true;
    }

    static bool SeqConsumedImmediately(ExpressionSyntax expr, SemanticModel model)
    {
        if (model == null || model.SyntaxTree != expr.SyntaxTree) return false;
        SyntaxNode cur = expr;
        while (cur.Parent is ParenthesizedExpressionSyntax pe) cur = pe;
        var p = cur.Parent;
        if (p is CommonForEachStatementSyntax fe && fe.Expression == cur)
            return !fe.AwaitKeyword.IsKind(SyntaxKind.AwaitKeyword) && !ContainsOwnYieldOrAwait(fe.Statement);

        InvocationExpressionSyntax outerInv = null;
        bool isExtReceiver = false;
        if (p is MemberAccessExpressionSyntax ma && ma.Expression == cur && ma.Parent is InvocationExpressionSyntax inv1 && inv1.Expression == ma)
        {
            outerInv = inv1;
            isExtReceiver = true;
        }
        else if (p is ArgumentSyntax sArg && sArg.NameColon == null
                 && sArg.Parent is ArgumentListSyntax sList && sList.Arguments.Count > 0 && sList.Arguments[0] == sArg
                 && sList.Parent is InvocationExpressionSyntax inv2)
        {
            outerInv = inv2;
        }
        if (outerInv == null || model.GetSymbolInfo(outerInv).Symbol is not IMethodSymbol outerSym) return false;
        if (isExtReceiver && outerSym.ReducedFrom == null) return false;
        var outerOrig = (outerSym.ReducedFrom ?? outerSym).OriginalDefinition;
        if (TypeMetaName(outerOrig.ContainingType) != "System.Linq.Enumerable") return false;
        if (IsImmediateSeqOp(outerOrig.Name)) return true;
        if (IsDeferredLinqOp(outerOrig.Name)) return SeqConsumedImmediately(outerInv, model);
        return false;
    }

    internal static bool LambdaOrQueryEscapes(SyntaxNode node, SemanticModel model) => LambdaOrQueryEscapesCore(node, model, null);

    static bool LambdaOrQueryEscapesCore(SyntaxNode node, SemanticModel model, HashSet<SyntaxNode> visitedLocalFns)
    {
        if (node is AnonymousFunctionExpressionSyntax af && af.AsyncKeyword.IsKind(SyntaxKind.AsyncKeyword))
            return true;
        if (node is QueryExpressionSyntax q)
            return !IsEnumerableQuery(q, model) || !SeqConsumedImmediately(q, model);
        if (node is LocalFunctionStatementSyntax lf)
        {
            if (lf.Modifiers.Any(SyntaxKind.AsyncKeyword)
                || lf.Body != null && ContainsOwnYieldOrAwait(lf.Body)
                || lf.ExpressionBody != null && ContainsOwnYieldOrAwait(lf.ExpressionBody))
                return true;
            var body = lf.Parent;
            if (body == null) return false;
            visitedLocalFns ??= new HashSet<SyntaxNode>();
            if (!visitedLocalFns.Add(lf)) return false;
            var lfSym = model != null && model.SyntaxTree == lf.SyntaxTree ? model.GetDeclaredSymbol(lf) : null;
            foreach (var id in body.DescendantNodes().OfType<IdentifierNameSyntax>())
            {
                if (id.Identifier.ValueText != lf.Identifier.ValueText) continue;
                if (lfSym != null && model.GetSymbolInfo(id).Symbol is ISymbol idSym && !SymbolEqualityComparer.Default.Equals(idSym, lfSym))
                    continue;
                if (id.Parent is not InvocationExpressionSyntax call || call.Expression != id) return true; // dùng làm delegate
                for (var anc = call.Parent; anc != null && anc != body; anc = anc.Parent)
                    if (IsLambdaOrQuery(anc) && LambdaOrQueryEscapesCore(anc, model, visitedLocalFns)) return true;
            }
            return false;
        }
        SyntaxNode expr = node;
        while (expr.Parent is ParenthesizedExpressionSyntax or CastExpressionSyntax) expr = expr.Parent;
        if (expr.Parent is InvocationExpressionSyntax iife && iife.Expression == expr) return false;
        if (model == null || model.SyntaxTree != node.SyntaxTree) return true;
        if (expr.Parent is ArgumentSyntax arg && arg.Parent is ArgumentListSyntax { Parent: InvocationExpressionSyntax inv }
            && model.GetSymbolInfo(inv).Symbol is IMethodSymbol ms)
        {
            var orig = (ms.ReducedFrom ?? ms).OriginalDefinition;
            IParameterSymbol boundOrigParam = null;
            if (model.GetOperation(inv) is Microsoft.CodeAnalysis.Operations.IInvocationOperation io)
                boundOrigParam = io.Arguments.FirstOrDefault(a => a.Syntax == arg)?.Parameter?.OriginalDefinition;
            else if (arg.NameColon == null)
            {
                int idx = ((ArgumentListSyntax)arg.Parent).Arguments.IndexOf(arg) + (ms.ReducedFrom != null ? 1 : 0);
                if (idx >= 0 && idx < orig.Parameters.Length) boundOrigParam = orig.Parameters[idx];
            }
            if (boundOrigParam?.Type.TypeKind != TypeKind.Delegate) return true;
            string ownerMeta = TypeMetaName(orig.ContainingType);
            string n = orig.Name;
            if (ownerMeta == "System.Linq.Enumerable")
            {
                if (IsImmediateSeqOp(n)) return false;
                if (IsDeferredLinqOp(n)) return !SeqConsumedImmediately(inv, model);
            }
            else if (ownerMeta is "System.Collections.Generic.List`1" or "System.Array")
            {
                if (IsImmediateCallbackOp(n)) return false;
            }
        }
        return true;
    }

    // lambda thoát ra ngoài hàm (có thể được giữ lại và gọi sau): không phải đối số của LINQ / List / Array tiêu thụ ngay (G2)
    static bool Escapes(SyntaxNode lambda, SemanticModel model) => LambdaOrQueryEscapes(lambda, model);

    // Lambda của một thay đổi: -> mã nguồn các hàm thay thế (thêm vào class phụ) + HolderMethod của chúng. Lambda không vá được ghi vào lc.Missed
    internal static string LambdaDetours(Change c, LambdaContext lc, SemanticModel model, INamedTypeSymbol self, Func<bool, BodyRewriter> mkRw,
        string holderType, string relPath, long seq, List<HolderMethod> methods, bool movedDiffHeader = false,
        HashSet<Microsoft.CodeAnalysis.Text.TextSpan> headerReboundSpans = null,
        HashSet<string> nonThunkedOldNames = null, HashSet<string> paramRenamedOldNames = null,
        Func<SyntaxTree, SemanticModel> getOldModel = null)
    {
        if (lc == null || c.OldScopes == null || c.OldScopes.Count == 0) return "";
        var olds = LambdasIn(c.OldScopes);
        var oldQueries = c.OldScopes.Where(s => s != null).SelectMany(s => s.DescendantNodesAndSelf().OfType<QueryExpressionSyntax>()).Distinct().ToList();
        if (olds.Count == 0 && oldQueries.Count == 0) return "";
        SemanticModel ModelFor(SyntaxNode sn) =>
            sn == null ? null : model?.SyntaxTree == sn.SyntaxTree ? model : getOldModel?.Invoke(sn.SyntaxTree);
        var news = LambdasIn(c.Kind == "field" ? null : c.ScopeNodes);
        var newQueries = (c.Kind == "field" ? null : c.ScopeNodes)?.Where(s => s != null).SelectMany(s => s.DescendantNodesAndSelf().OfType<QueryExpressionSyntax>()).Distinct().ToList()
                         ?? new List<QueryExpressionSyntax>();
        var rwProbe = mkRw(!c.IsStatic);
        string OldMustReason(SyntaxNode oldLambda)
        {
            foreach (var tok in oldLambda.DescendantTokens())
            {
                if (!tok.IsKind(SyntaxKind.IdentifierToken) || tok.Parent is not SimpleNameSyntax sn) continue;
                if (nonThunkedOldNames != null && nonThunkedOldNames.Contains(tok.ValueText))
                    return $"references changed member {tok.ValueText} whose old compiled entry point cannot forward";
                if (paramRenamedOldNames != null && paramRenamedOldNames.Contains(tok.ValueText)
                    && Patcher.DirectInvocationOf(sn) is { } pinv && pinv.ArgumentList.Arguments.Any(a => a.NameColon != null))
                    return $"calls {tok.ValueText} with named arguments after parameter rename";
            }
            return null;
        }
        bool QueryEscapes(QueryExpressionSyntax q) => LambdaOrQueryEscapes(q, ModelFor(q));
        bool OldEscapes(SyntaxNode o) => Escapes(o, ModelFor(o));
        if (oldQueries.Count > 0)
        {
            for (int qi = 0; qi < oldQueries.Count; qi++)
            {
                var oq = oldQueries[qi];
                if (!QueryEscapes(oq)) continue;
                var nq = qi < newQueries.Count ? newQueries[qi] : null;
                string qMust = null;
                if (nq != null)
                {
                    rwProbe.NeedsLambdaRebind(nq, out qMust, out _);
                    if (movedDiffHeader || headerReboundSpans != null && headerReboundSpans.Contains(nq.Span))
                        qMust ??= "its name bindings changed due to modified using / preprocessor directives";
                }
                else qMust = OldMustReason(oq);
                if (qMust != null)
                    throw new UnsupportedException($"{c.Display}: LINQ query expression at line {oq.GetLocation().GetLineSpan().StartLinePosition.Line + 1} {qMust}, and query-expression delegates cannot be updated in place: needs a full compile", Culprit.Of(c));
            }
            if (olds.Count == 0) return "";
        }
        var aligned = Align(olds, news);
        if (lc.Index == null)
        {
            foreach (var (o, n) in aligned)
            {
                string must = n == null ? OldMustReason(o) : null;
                bool headerRebound = n != null && (movedDiffHeader || headerReboundSpans != null && headerReboundSpans.Contains(n.Span));
                bool rebind = n != null && (rwProbe.NeedsLambdaRebind(n, out must, out _) || headerRebound);
                if (headerRebound) must ??= "its name bindings changed due to modified using / preprocessor directives";
                if (n != null && Text(o) == Text(n) && rebind) must ??= "its meaning changed without a text edit (e.g. a new member hides a base member)";
                must ??= OldMustReason(o);
                if (must != null && OldEscapes(o))
                    throw new UnsupportedException($"{c.Display}: pre-existing lambda at line {o.GetLocation().GetLineSpan().StartLinePosition.Line + 1} {must}, and compiled lambdas could not be read (DLL / PDB): needs a full compile", Culprit.Of(c));
                if ((n == null || Text(o) != Text(n) || rebind) && OldEscapes(o))
                    lc.Missed.Add($"{c.Display}: lambda at line {o.GetLocation().GetLineSpan().StartLinePosition.Line + 1} (source before the edit): could not read the compiled lambdas (DLL / PDB)");
            }
            return "";
        }
        var map = MapOld(lc, c.OldScopes[0].SyntaxTree);
        var sb = new StringBuilder();
        var undetouredMustLocals = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (o, n) in aligned)
        {
            string mustReason = null;
            HashSet<string> calledLocals = null;
            bool headerRebound = n != null && (movedDiffHeader || headerReboundSpans != null && headerReboundSpans.Contains(n.Span));
            bool semanticRebind = n != null && rwProbe.NeedsLambdaRebind(n, out mustReason, out calledLocals);
            if (headerRebound)
            {
                semanticRebind = true;
                mustReason ??= "its name bindings changed due to modified using / preprocessor directives";
            }
            if (n == null) mustReason ??= OldMustReason(o);
            if (calledLocals != null)
                foreach (var lfName in calledLocals)
                    if (undetouredMustLocals.TryGetValue(lfName, out var lfReason))
                    {
                        semanticRebind = true;
                        mustReason ??= lfReason;
                    }
            if (n != null && Text(o) == Text(n))
            {
                if (!semanticRebind) continue; // không đổi cả chữ lẫn ngữ nghĩa: hàm sinh gốc vẫn đúng
                mustReason ??= "its meaning changed without a text edit (e.g. a new member hides a base member)";
            }
            map.TryGetValue(o, out var dlls);
            string what = $"{c.Display}: {(o is LocalFunctionStatementSyntax lf ? "local function " + lf.Identifier.Text : "lambda at line " + (o.GetLocation().GetLineSpan().StartLinePosition.Line + 1) + " (source before the edit)")}";
            if (dlls == null || dlls.Count == 0)
            {
                if (o is LocalFunctionStatementSyntax mlf && mustReason != null) undetouredMustLocals[mlf.Identifier.Text] = mustReason;
                if (OldEscapes(o))
                {
                    if (mustReason != null)
                        throw new UnsupportedException($"{what} {mustReason}, and its compiled method was not found in the PDB: needs a full compile", Culprit.Of(c));
                    lc.Missed.Add($"{what}: not found in the compiled code (PDB)");
                }
                continue;
            }
            bool anyTarget = false, allDetoured = true;
            string failWhy = null;
            foreach (var dl in dlls)
            {
                if (dl.Kind is "structclosure" or "other")
                {
                    if (mustReason != null) { allDetoured = false; failWhy ??= "compiled as " + dl.Kind; }
                    continue; // không là đích detour trực tiếp được
                }
                anyTarget = true;
                if (!lc.Done.Add(dl.Token)) continue;
                string why;
                if (!lc.Supported) why = "the bridge in Unity is an old version without UnityLab.HotRef (sync / publish a newer one)";
                else if (n == null) why = "removed, or no matching lambda in the new code";
                else if (lc.Skip.TryGetValue(dl.Token, out var skipped)) why = skipped;
                else why = null;
                string code = null;
                if (why == null)
                {
                    string name = $"__hrL{seq}_{lc.Counter++}";
                    code = LambdaMethod(c, o, n, dl, lc.Index, model, self, mkRw, name, relPath, out why, out var sym);
                    if (code != null)
                    {
                        sb.Append(code);
                        methods.Add(new HolderMethod { Change = c, HolderType = holderType, Name = name, Self = sym, Lambda = dl, MustDetourReason = mustReason });
                        lc.Detoured.Add($"{dl.UserType}::{dl.Name}");
                        continue;
                    }
                }
                allDetoured = false;
                failWhy ??= why;
                if (OldEscapes(o) && mustReason == null) lc.Missed.Add($"{what} ({dl.Name}): {why}");
            }
            if ((!anyTarget || !allDetoured) && mustReason != null)
            {
                if (o is LocalFunctionStatementSyntax ulf) undetouredMustLocals[ulf.Identifier.Text] = mustReason;
                if (OldEscapes(o))
                    throw new UnsupportedException($"{what} {mustReason}, and its compiled code cannot be updated in place ({failWhy ?? "unsupported compiled form"}): needs a full compile", Culprit.Of(c));
            }
        }
        return sb.ToString();
    }

    static string LambdaMethod(Change c, SyntaxNode o, SyntaxNode n, DllLambda dl, LambdaIndex idx, SemanticModel model, INamedTypeSymbol self,
        Func<bool, BodyRewriter> mkRw, string name, string relPath, out string why, out IMethodSymbol lsOut)
    {
        why = null;
        var ls = lsOut = n is LocalFunctionStatementSyntax nlf ? model.GetDeclaredSymbol(nlf) as IMethodSymbol : model.GetSymbolInfo(n).Symbol as IMethodSymbol;
        if (ls == null) { why = "could not resolve the new lambda"; return null; }
        if (dl.Generic || ls.IsGenericMethod || OpenGenericContext(self)) { why = "in a generic method / type"; return null; }
        // chữ ký ở mức máy phải trùng hàm sinh gốc
        string ret = LambdaIndex.Canon(ls.ReturnType) + (ls.ReturnsByRef || ls.ReturnsByRefReadonly ? "&" : "");
        var ps = ls.Parameters.Select(p => LambdaIndex.Canon(p.Type) + (p.RefKind != RefKind.None ? "&" : "")).ToList();
        if (ret != dl.Return || !ps.SequenceEqual(dl.Params))
        {
            why = $"signature changed ({dl.Return} ({string.Join(", ", dl.Params)}) -> {ret} ({string.Join(", ", ps)}))";
            return null;
        }
        // biến bắt giữ của lambda mới
        var captured = new List<ISymbol>();
        var consts = new Dictionary<ISymbol, string>(SymbolEqualityComparer.Default);
        bool usesThis = false;
        foreach (var node in n.DescendantNodes())
        {
            if (node is ThisExpressionSyntax or BaseExpressionSyntax) { usesThis = true; continue; }
            if (node is not SimpleNameSyntax sn || sn.Parent is NameColonSyntax) continue;
            var s = model.GetSymbolInfo(sn).Symbol;
            switch (s)
            {
                case ILocalSymbol loc when !Inside(loc, n):
                    if (loc.IsConst)
                    {
                        if (!loc.HasConstantValue || ConstLiteral(loc.Type, loc.ConstantValue) is not string lit) { why = $"uses local constant {loc.Name}"; return null; }
                        consts[loc] = lit;
                    }
                    else if (!captured.Contains(loc, SymbolEqualityComparer.Default)) captured.Add(loc);
                    break;
                case IParameterSymbol par when !par.IsThis && !Inside(par, n)
                    && par.ContainingSymbol?.DeclaringSyntaxReferences.Any(r => r.SyntaxTree == n.SyntaxTree && r.Span.Contains(n.Span)) == true:
                    if (!captured.Contains(par, SymbolEqualityComparer.Default)) captured.Add(par);
                    break;
                case IMethodSymbol { MethodKind: MethodKind.LocalFunction } lfun when !Inside(lfun, n):
                    why = $"calls local function {lfun.Name} declared outside the lambda";
                    return null;
                case IFieldSymbol or IPropertySymbol or IMethodSymbol or IEventSymbol when !s.IsStatic && IsOwnMember(s, self) && !IsQualified(sn):
                    usesThis = true;
                    break;
            }
        }
        string closureThis = null;
        switch (dl.Kind)
        {
            case "this":
                if (captured.Count > 0) { why = $"now captures {string.Join(", ", captured.Select(x => x.Name))} (the compiled lambda captured only this)"; return null; }
                break;
            case "cache":
            case "static":
                if (captured.Count > 0 || usesThis) { why = $"now captures {string.Join(", ", captured.Select(x => x.Name).Concat(usesThis ? new[] { "this" } : Array.Empty<string>()))} (the compiled lambda captured nothing)"; return null; }
                break;
            case "closure":
                foreach (var v in captured)
                {
                    var t = v is ILocalSymbol l ? l.Type : ((IParameterSymbol)v).Type;
                    var have = idx.FindField(dl.Owner, v.Name);
                    if (have == null) { why = $"now captures {v.Name}, which the compiled closure does not have"; return null; }
                    if (have != LambdaIndex.Canon(t)) { why = $"captured {v.Name} changed type ({have} -> {LambdaIndex.Canon(t)})"; return null; }
                    if (HiddenType(t)) { why = $"captured {v.Name} has an internal / private type"; return null; }
                }
                if (usesThis)
                {
                    closureThis = idx.FindField(dl.Owner, "<>4__this");
                    if (closureThis == null) { why = "now uses this, which the compiled closure did not capture"; return null; }
                    if (HiddenType(self)) { why = "uses this of an internal / private type in a closure"; return null; }
                }
                break;
            default:
                why = "unsupported compiled form " + dl.Kind;
                return null;
        }
        string FQ(ITypeSymbol t) => t.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        if (ls.Parameters.Any(p => HiddenType(p.Type)) || !ls.ReturnsVoid && HiddenType(ls.ReturnType)) { why = "internal / private type in the lambda's signature"; return null; }
        var rw = mkRw(dl.Kind == "this" || closureThis != null);
        rw.IsLambdaReplacement = true;
        string ns = Bridge.Namespace;
        var fields = new StringBuilder();
        var prefix = new StringBuilder();
        if (dl.Kind == "closure")
        {
            int f = 0;
            rw.Captured = new Dictionary<ISymbol, string>(SymbolEqualityComparer.Default);
            foreach (var v in captured)
            {
                var t = v is ILocalSymbol l ? l.Type : ((IParameterSymbol)v).Type;
                string cache = $"{name}_f{f++}";
                fields.AppendLine($"static global::{ns}.HotRefGetter<{FQ(t)}> {cache};");
                rw.Captured[v] = $"global::{ns}.HotRef.F(ref {cache}, __hrc, {SymbolDisplay.FormatLiteral(v.Name, true)})";
            }
            if (closureThis != null)
            {
                string cache = $"{name}_f{f++}";
                fields.AppendLine($"static global::{ns}.HotRefGetter<{FQ(self)}> {cache};");
                prefix.Append($"var @this = global::{ns}.HotRef.F(ref {cache}, __hrc, \"<>4__this\"); ");
            }
        }
        if (consts.Count > 0)
        {
            rw.Captured ??= new Dictionary<ISymbol, string>(SymbolEqualityComparer.Default);
            foreach (var (k, v) in consts) rw.Captured[k] = v;
        }
        // tham số: tên như lambda mới; discard (_, _) đặt tên riêng
        var pnames = ls.Parameters.Select((p, i) => p.IsDiscard || ls.Parameters.Count(q => q.Name == p.Name) > 1 ? "__d" + i : "@" + p.Name).ToList();
        string Mod(IParameterSymbol p) => p.RefKind switch { RefKind.Ref => "ref ", RefKind.Out => "out ", RefKind.In => "in ", _ => "" };
        var plist = ls.Parameters.Select((p, i) => Mod(p) + FQ(p.Type) + " " + pnames[i]).ToList();
        if (dl.Kind == "this" && self.IsValueType) { why = "lambda captures 'this' on a struct (ABI passes 'this' by ref)"; return null; }
        string first = dl.Kind switch
        {
            "this" => HiddenType(self) ? "object @this__o" : FQ(self) + " @this",
            "cache" or "closure" => "object __hrc",
            _ => null,
        };
        if (dl.Kind == "this" && HiddenType(self)) prefix.Insert(0, $"var @this = ({FQ(self)})@this__o; ");
        var all = first == null ? plist : new[] { first }.Concat(plist).ToList();
        SyntaxNode body = n switch
        {
            AnonymousFunctionExpressionSyntax af => af.Body,
            LocalFunctionStatementSyntax lf => (SyntaxNode)lf.Body ?? lf.ExpressionBody?.Expression,
            _ => null,
        };
        if (body == null) { why = "no body"; return null; }
        string bodyText;
        var visited = rw.Visit(body);
        if (rw.Unsupported != null) { why = rw.Unsupported; return null; }
        if (visited is BlockSyntax blk)
            bodyText = "{ " + prefix + blk.ToFullString().Trim().Substring(1);
        else
        {
            bool statement = ls.ReturnsVoid || ls.IsAsync && ls.ReturnType is INamedTypeSymbol { IsGenericType: false };
            bodyText = "{ " + prefix + (statement ? "" : "return ") + visited.ToFullString().Trim() + "; }";
        }
        string retText = ls.ReturnsVoid ? "void" : (ls.ReturnsByRef ? "ref " : ls.ReturnsByRefReadonly ? "ref readonly " : "") + FQ(ls.ReturnType);
        var sb = new StringBuilder();
        sb.Append(fields);
        sb.Append("#line ").Append(Line(n.GetFirstToken())).Append(" \"").Append(relPath).AppendLine("\"");
        string umod = IsInUnsafeScope(n) ? "unsafe " : "";
        sb.Append("internal static ").Append(umod).Append(ls.IsAsync ? "async " : "").Append(retText).Append(' ').Append(name).Append('(').Append(string.Join(", ", all)).AppendLine(")");
        sb.Append("#line ").Append(Line(body.GetFirstToken())).Append(" \"").Append(relPath).AppendLine("\"");
        sb.AppendLine(bodyText);
        return sb.ToString();
    }

    static bool Inside(ISymbol s, SyntaxNode n) => s.DeclaringSyntaxReferences.Any(r => r.SyntaxTree == n.SyntaxTree && n.Span.Contains(r.Span));

    static bool OpenGenericContext(INamedTypeSymbol t)
    {
        for (var x = t; x != null; x = x.ContainingType)
            if (x.TypeParameters.Length > 0) return true;
        return false;
    }

    // thành viên của chính kiểu / kiểu cha (dùng không ghi receiver -> this)
    static bool IsOwnMember(ISymbol s, INamedTypeSymbol self)
    {
        if (s.ContainingType == null) return false;
        for (var t = self; t != null; t = t.BaseType)
            if (SymbolEqualityComparer.Default.Equals(t.OriginalDefinition, s.ContainingType.OriginalDefinition)) return true;
        return false;
    }

    // x.Name / x?.Name / tên trong object initializer: receiver ghi rõ (không phải this ngầm)
    static bool IsQualified(SimpleNameSyntax sn) => sn.Parent switch
    {
        MemberAccessExpressionSyntax ma => ma.Name == sn && ma.Expression is not ThisExpressionSyntax,
        MemberBindingExpressionSyntax => true,
        AssignmentExpressionSyntax a => a.Left == sn && a.Parent is InitializerExpressionSyntax,
        NameColonSyntax or NameEqualsSyntax => true,
        _ => false,
    };

    // hằng cục bộ -> biểu thức C# (đúng kiểu)
    internal static string ConstLiteral(ITypeSymbol t, object v)
    {
        string T = t.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        if (v == null) return $"default({T})";
        if (v is double d && !double.IsFinite(d) || v is float f && !float.IsFinite(f)) return null;
        return $"(({T})({SymbolDisplay.FormatPrimitive(v, quoteStrings: true, useHexadecimalNumbers: false)}))";
    }

    // ---------- Vá thẳng MoveNext() của coroutine IEnumerator đang chạy (đổi code không cần StartCoroutine lại) ----------
    // Hỗ trợ 2 mẫu phổ biến nhất trong game Unity khi số trạng thái yield khớp bản đã biên dịch và mọi biến bắt giữ nằm trong <Method>d__N:
    //   1) Chuỗi tuyến tính K câu lệnh `yield return ...;` ở cấp trên cùng của thân hàm (không bọc trong try/finally/using)
    //   2) Vòng lặp `while (cond) { ... yield return ...; ... }` ở cấp trên cùng (mẫu vòng tick coroutine tiêu chuẩn của Unity)
    static string StateMachineDetour(Change c, LambdaContext lc, SemanticModel model, INamedTypeSymbol self,
        Func<bool, BodyRewriter> mkRw, string holderType, string relPath, long seq, List<HolderMethod> methods)
    {
        if (lc == null || !lc.Supported || c.Added || c.DeclChange != null || c.IsStruct || c.InGeneric || c.Kind != "method") return "";
        if (c.Decl is not MethodDeclarationSyntax md || md.Body == null || md.TypeParameterList != null) return "";
        if (md.Modifiers.Any(SyntaxKind.AsyncKeyword) || !ContainsYield(md.Body)) return "";
        if (c.OldScopes is not { Count: 1 } || c.OldScopes[0] is not MethodDeclarationSyntax oldMd || oldMd.Body == null) return "";
        if (string.Join(" ", oldMd.Modifiers.Select(m => m.Text)) != string.Join(" ", md.Modifiers.Select(m => m.Text))) return "";
        var selfSym = model.GetDeclaredSymbol(md);
        if (selfSym == null || selfSym.ReturnType.SpecialType != SpecialType.System_Collections_IEnumerator || OpenGenericContext(self)) return "";
        var idx = lc.Index;
        if (idx == null || idx.StateMachines.Count == 0) return "";

        var oldTree = oldMd.SyntaxTree;
        var oldSpan = oldTree.GetLineSpan(oldMd.Body.Span);
        int startLine = oldSpan.StartLinePosition.Line + 1, endLine = oldSpan.EndLinePosition.Line + 1;
        string oldFileFull = Path.GetFullPath(oldTree.FilePath);
        DllStateMachine sm = null;
        foreach (var cand in idx.StateMachines)
        {
            if (cand.IsValueType || cand.Generic) continue;
            if (cand.UserType != c.TypeName || cand.MethodName != c.Name) continue;
            if (cand.Line < startLine || cand.Line > endLine) continue;
            try { if (!string.Equals(Path.GetFullPath(cand.Doc), oldFileFull, StringComparison.OrdinalIgnoreCase)) continue; }
            catch { continue; }
            sm = cand;
            break;
        }
        if (sm == null || lc.Skip.ContainsKey(sm.MoveNextToken) || !lc.Done.Add(sm.MoveNextToken)) return "";
        if (!sm.Fields.ContainsKey("<>1__state") || !sm.Fields.ContainsKey("<>2__current")) return "";

        // Không hỗ trợ try/finally/using (kể cả using var / await using var) bọc yield hoặc lambda bên trong
        if (md.Body.DescendantNodes(n => n is not (LocalFunctionStatementSyntax or AnonymousFunctionExpressionSyntax)).Any(n =>
            n is TryStatementSyntax or UsingStatementSyntax or LockStatementSyntax
            || (n is LocalDeclarationStatementSyntax ld && (!ld.UsingKeyword.IsKind(SyntaxKind.None) || !ld.AwaitKeyword.IsKind(SyntaxKind.None)))))
            return "";

        static bool HasDirectBreakOrContinue(SyntaxNode n) => n.DescendantNodes(x =>
            x is not (WhileStatementSyntax or ForStatementSyntax or CommonForEachStatementSyntax or DoStatementSyntax or SwitchStatementSyntax or LocalFunctionStatementSyntax or AnonymousFunctionExpressionSyntax))
            .Any(x => x is BreakStatementSyntax or ContinueStatementSyntax);

        bool TryClassifyStraight(BlockSyntax blk, out List<(List<StatementSyntax> before, YieldStatementSyntax yieldStmt)> segs, out List<StatementSyntax> tail)
        {
            segs = new(); tail = new();
            var cur = new List<StatementSyntax>();
            foreach (var st in blk.Statements)
            {
                if (st is YieldStatementSyntax ys && ys.ReturnOrBreakKeyword.IsKind(SyntaxKind.ReturnKeyword))
                {
                    segs.Add((cur, ys));
                    cur = new List<StatementSyntax>();
                }
                else
                {
                    if (ContainsYield(st) && st is not YieldStatementSyntax) return false;
                    cur.Add(st);
                }
            }
            tail = cur;
            return segs.Count > 0;
        }

        bool TryClassifyWhile(BlockSyntax blk, out List<StatementSyntax> pre, out WhileStatementSyntax loop, out List<StatementSyntax> loopPre, out YieldStatementSyntax loopYield, out List<StatementSyntax> loopPost, out List<StatementSyntax> post)
        {
            pre = new(); loop = null; loopPre = new(); loopYield = null; loopPost = new(); post = new();
            foreach (var st in blk.Statements)
            {
                if (st is WhileStatementSyntax ws && loop == null && ContainsYield(ws))
                {
                    loop = ws;
                    var bodyStmts = ws.Statement is BlockSyntax wb ? wb.Statements.ToList() : new List<StatementSyntax> { ws.Statement };
                    foreach (var bs in bodyStmts)
                    {
                        if (bs is YieldStatementSyntax ys && ys.ReturnOrBreakKeyword.IsKind(SyntaxKind.ReturnKeyword))
                        {
                            if (loopYield != null) return false;
                            loopYield = ys;
                        }
                        else
                        {
                            if (ContainsYield(bs) && !(bs is YieldStatementSyntax ybrk && ybrk.ReturnOrBreakKeyword.IsKind(SyntaxKind.BreakKeyword))) return false;
                            if (HasDirectBreakOrContinue(bs)) return false;
                            if (loopYield == null) loopPre.Add(bs);
                            else loopPost.Add(bs);
                        }
                    }
                    if (loopYield == null) return false;
                }
                else
                {
                    if (ContainsYield(st) && !(st is YieldStatementSyntax ybrk && ybrk.ReturnOrBreakKeyword.IsKind(SyntaxKind.BreakKeyword))) return false;
                    if (loop == null) pre.Add(st);
                    else post.Add(st);
                }
            }
            return loop != null && loopYield != null;
        }

        List<(List<StatementSyntax> before, YieldStatementSyntax yieldStmt)> newSegs = null;
        List<StatementSyntax> newTail = null, wPre = null, wLoopPre = null, wLoopPost = null, wPost = null;
        WhileStatementSyntax wLoop = null;
        YieldStatementSyntax wLoopYield = null;
        bool isStraight = TryClassifyStraight(oldMd.Body, out var oldSegs, out _) && TryClassifyStraight(md.Body, out newSegs, out newTail) && oldSegs.Count == newSegs.Count;
        bool isWhile = !isStraight
            && TryClassifyWhile(oldMd.Body, out _, out _, out _, out _, out _, out _)
            && TryClassifyWhile(md.Body, out wPre, out wLoop, out wLoopPre, out wLoopYield, out wLoopPost, out wPost);
        if (!isStraight && !isWhile) return "";

        // Ánh xạ tham số + biến cục bộ được hoisted sang field thật của <Method>d__N qua HotRef
        string FindSmField(ISymbol sym, ITypeSymbol type)
        {
            string canon = LambdaIndex.Canon(type);
            if (sym is IParameterSymbol p)
            {
                if (sm.Fields.TryGetValue(p.Name, out var ft) && ft == canon) return p.Name;
                return null;
            }
            if (sym is ILocalSymbol l)
            {
                string pref = "<" + l.Name + ">5__";
                var matches = sm.Fields.Where(kv => kv.Key.StartsWith(pref, StringComparison.Ordinal) && kv.Value == canon).ToList();
                if (matches.Count == 1) return matches[0].Key;
                if (sm.Fields.TryGetValue(l.Name, out var ft) && ft == canon) return l.Name;
            }
            return null;
        }

        var smName = $"__hr{seq}_sm{lc.Counter++}";
        string ns = Bridge.Namespace;
        string FQ(ITypeSymbol t) => t.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        bool usesThis = !c.IsStatic && (md.Body.DescendantNodes().Any(n => n is ThisExpressionSyntax)
            || md.Body.DescendantNodes().OfType<SimpleNameSyntax>().Any(sn =>
            {
                var s = model.GetSymbolInfo(sn).Symbol;
                return s is IFieldSymbol or IPropertySymbol or IMethodSymbol or IEventSymbol && !s.IsStatic && IsOwnMember(s, self) && !IsQualified(sn);
            }));
        if (usesThis && (!sm.Fields.ContainsKey("<>4__this") || HiddenType(self))) return "";

        // Kiểm tra biến cục bộ khai báo bên ngoài 1 đoạn (sống qua yield) -> phải có mặt trong sm.Fields
        var hoistedMap = new Dictionary<ISymbol, (string field, ITypeSymbol type)>(SymbolEqualityComparer.Default);
        var hoistedDecls = new HashSet<SyntaxNode>();
        foreach (var p in selfSym.Parameters)
        {
            bool used = md.Body.DescendantNodes().OfType<IdentifierNameSyntax>().Any(id => SymbolEqualityComparer.Default.Equals(model.GetSymbolInfo(id).Symbol, p));
            if (!used) continue;
            if (HiddenType(p.Type)) return "";
            var fn = FindSmField(p, p.Type);
            if (fn == null) return "";
            hoistedMap[p] = (fn, p.Type);
        }
        // Quét TẤT CẢ biến cục bộ ngoài hàm cục bộ / lambda để phát hiện mọi biến sống qua ranh giới yield
        int RegionOf(int pos)
        {
            if (isStraight)
            {
                for (int i = 0; i < newSegs.Count; i++)
                {
                    if (newSegs[i].before.Any(s => s.Span.Contains(pos)) || newSegs[i].yieldStmt.Span.Contains(pos))
                        return i;
                }
                return newSegs.Count;
            }
            if (wPre.Any(s => s.Span.Contains(pos))) return 0;
            if (wLoop.Condition.Span.Contains(pos) || wLoopPre.Any(s => s.Span.Contains(pos)) || wLoopYield.Span.Contains(pos)) return 1;
            if (wLoopPost.Any(s => s.Span.Contains(pos))) return 2;
            return 3;
        }

        var topDeclaredSet = new HashSet<SyntaxNode>(isStraight ? newSegs.SelectMany(s => s.before) : wPre.Concat(wLoopPre));
        var declNodes = md.Body.DescendantNodes(n => n is not (LocalFunctionStatementSyntax or AnonymousFunctionExpressionSyntax))
            .Where(n => n is VariableDeclaratorSyntax or SingleVariableDesignationSyntax or ForEachStatementSyntax or CatchDeclarationSyntax);
        foreach (var dn in declNodes)
        {
            if (model.GetDeclaredSymbol(dn) is not ILocalSymbol ls) continue;
            int declReg = RegionOf(dn.SpanStart);
            var uses = md.Body.DescendantNodes().OfType<IdentifierNameSyntax>()
                .Where(id => id.SpanStart != dn.SpanStart && SymbolEqualityComparer.Default.Equals(model.GetSymbolInfo(id).Symbol, ls)).ToList();
            bool crossesYield = uses.Any(u => RegionOf(u.SpanStart) != declReg)
                || (isWhile && declReg == 1 && uses.Any(u => wLoop.Condition.Span.Contains(u.SpanStart)));
            if (!crossesYield) continue;
            if (dn is not VariableDeclaratorSyntax vd || vd.Parent?.Parent is not LocalDeclarationStatementSyntax ldStmt || !topDeclaredSet.Contains(ldStmt))
                return "";
            if (HiddenType(ls.Type)) return "";
            var fn = FindSmField(ls, ls.Type);
            if (fn == null) return "";
            hoistedMap[ls] = (fn, ls.Type);
            hoistedDecls.Add(ldStmt);
        }

        var rw = mkRw(usesThis);
        rw.IsLambdaReplacement = true;
        var fields = new StringBuilder();
        fields.AppendLine($"static global::{ns}.HotRefGetter<int> {smName}_st;");
        fields.AppendLine($"static global::{ns}.HotRefGetter<object> {smName}_cur;");
        int fc = 0;
        string thisInit = "";
        if (usesThis)
        {
            fields.AppendLine($"static global::{ns}.HotRefGetter<{FQ(self)}> {smName}_this;");
            thisInit = $"var @this = global::{ns}.HotRef.F(ref {smName}_this, __sm, \"<>4__this\");\n";
        }
        if (hoistedMap.Count > 0)
        {
            rw.Captured = new Dictionary<ISymbol, string>(SymbolEqualityComparer.Default);
            foreach (var (sym, (fn, ty)) in hoistedMap)
            {
                string cache = $"{smName}_f{fc++}";
                fields.AppendLine($"static global::{ns}.HotRefGetter<{FQ(ty)}> {cache};");
                rw.Captured[sym] = $"global::{ns}.HotRef.F(ref {cache}, __sm, {SymbolDisplay.FormatLiteral(fn, true)})";
            }
        }

        var yieldBreakRw = new YieldBreakRewriter();
        string EmitStmt(StatementSyntax st)
        {
            if (st is YieldStatementSyntax ys && ys.ReturnOrBreakKeyword.IsKind(SyntaxKind.BreakKeyword))
                return "{ __st = -1; return false; }";
            if (hoistedDecls.Contains(st) && st is LocalDeclarationStatementSyntax ld)
            {
                var asb = new StringBuilder();
                foreach (var v in ld.Declaration.Variables)
                {
                    if (model.GetDeclaredSymbol(v) is ILocalSymbol ls && rw.Captured.TryGetValue(ls, out var targetRef))
                    {
                        string valExpr = v.Initializer != null ? rw.Visit(v.Initializer.Value).ToFullString().Trim() : $"default({FQ(ls.Type)})";
                        asb.Append(targetRef).Append(" = ").Append(valExpr).Append(";\n");
                    }
                }
                return asb.ToString();
            }
            // Thay mọi `yield break;` bên trong (dừng tại local function / lambda) bằng `{ __st = -1; return false; }`
            var visited = yieldBreakRw.Visit(rw.Visit(st));
            if (rw.Unsupported != null) return null;
            return visited.ToFullString();
        }

        var bodySb = new StringBuilder();
        bodySb.AppendLine($"ref int __st = ref global::{ns}.HotRef.F(ref {smName}_st, __sm, \"<>1__state\");");
        bodySb.AppendLine($"ref object __cur = ref global::{ns}.HotRef.F(ref {smName}_cur, __sm, \"<>2__current\");");
        bodySb.Append(thisInit);

        if (isStraight)
        {
            bodySb.AppendLine("switch (__st) {");
            for (int i = 0; i < newSegs.Count; i++)
            {
                bodySb.AppendLine($"case {i}: __st = -1;");
                foreach (var st in newSegs[i].before)
                {
                    var s = EmitStmt(st);
                    if (s == null || rw.Unsupported != null) return "";
                    bodySb.AppendLine(s);
                }
                string yexpr = rw.Visit(newSegs[i].yieldStmt.Expression).ToFullString().Trim();
                if (rw.Unsupported != null) return "";
                bodySb.AppendLine($"__cur = {yexpr}; __st = {i + 1}; return true;");
            }
            bodySb.AppendLine($"case {newSegs.Count}: __st = -1;");
            foreach (var st in newTail)
            {
                var s = EmitStmt(st);
                if (s == null || rw.Unsupported != null) return "";
                bodySb.AppendLine(s);
            }
            bodySb.AppendLine("return false;");
            bodySb.AppendLine("default: return false;");
            bodySb.AppendLine("}");
        }
        else
        {
            string condExpr = rw.Visit(wLoop.Condition).ToFullString().Trim();
            string yexpr = rw.Visit(wLoopYield.Expression).ToFullString().Trim();
            if (rw.Unsupported != null) return "";
            bodySb.AppendLine("if (__st == 0) { __st = -1;");
            foreach (var st in wPre) { var s = EmitStmt(st); if (s == null || rw.Unsupported != null) return ""; bodySb.AppendLine(s); }
            bodySb.AppendLine("} else if (__st == 1) { __st = -1;");
            foreach (var st in wLoopPost) { var s = EmitStmt(st); if (s == null || rw.Unsupported != null) return ""; bodySb.AppendLine(s); }
            bodySb.AppendLine("} else return false;");
            bodySb.AppendLine($"if ({condExpr}) {{");
            foreach (var st in wLoopPre) { var s = EmitStmt(st); if (s == null || rw.Unsupported != null) return ""; bodySb.AppendLine(s); }
            bodySb.AppendLine($"__cur = {yexpr}; __st = 1; return true;");
            bodySb.AppendLine("}");
            foreach (var st in wPost) { var s = EmitStmt(st); if (s == null || rw.Unsupported != null) return ""; bodySb.AppendLine(s); }
            bodySb.AppendLine("__st = -1; return false;");
        }

        var outSb = new StringBuilder();
        outSb.Append(fields);
        outSb.Append("#line ").Append(Line(md.Identifier)).Append(" \"").Append(relPath).AppendLine("\"");
        outSb.Append("internal static bool ").Append(smName).AppendLine("(object __sm) {");
        outSb.Append(bodySb);
        outSb.AppendLine("}");

        methods.Add(new HolderMethod
        {
            Change = c, HolderType = holderType, Name = smName, Self = selfSym,
            Lambda = new DllLambda { Token = sm.MoveNextToken, UserType = sm.StateMachineType, Name = "MoveNext", Owner = sm.StateMachineType, Kind = "closure" },
        });
        lc.LiveCoroutines.Add(c.Display);
        return outSb.ToString();
    }

    sealed class YieldBreakRewriter : CSharpSyntaxRewriter
    {
        public override SyntaxNode VisitLocalFunctionStatement(LocalFunctionStatementSyntax node) => node;
        public override SyntaxNode VisitSimpleLambdaExpression(SimpleLambdaExpressionSyntax node) => node;
        public override SyntaxNode VisitParenthesizedLambdaExpression(ParenthesizedLambdaExpressionSyntax node) => node;
        public override SyntaxNode VisitAnonymousMethodExpression(AnonymousMethodExpressionSyntax node) => node;
        public override SyntaxNode VisitYieldStatement(YieldStatementSyntax node)
        {
            if (node.ReturnOrBreakKeyword.IsKind(SyntaxKind.BreakKeyword))
                return SyntaxFactory.ParseStatement("{ __st = -1; return false; }").WithTriviaFrom(node);
            return base.VisitYieldStatement(node);
        }
    }
}
