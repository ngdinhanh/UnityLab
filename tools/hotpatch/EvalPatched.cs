// eval thấy code vừa vá nóng. eval biên dịch theo DLL Unity đã nạp, nơi:
//   - hàm / accessor vừa THÊM chưa có ("does not contain a definition"), trong khi agent hay thêm hàm rồi thử ngay bằng eval;
//   - field mới / field không serialize vừa ĐỔI KIỂU (int -> float) sống ở bảng phụ HotFields: field đổi kiểu còn bản cũ trong DLL, eval
//     thường sẽ đọc / ghi nhầm bản cũ mà không báo gì.
// Khi có bản vá còn hiệu lực (DLL chưa đổi từ lúc vá) mà code eval nhắc tên một hàm / field như vậy, TRƯỚC khi biên dịch thường:
//   1. gắn tên đoạn eval trên "bản nhìn" = DLL + mã nguồn hiện tại của các file đã vá (kiểu trong file che kiểu DLL, như bản vá);
//   2. lời gọi hàm mới -> reflection vào hàm thay thế trong class phụ của bản vá cuối (assembly LabCodeHotPatch_..._N đã nạp): không cần
//      tham chiếu assembly vá (Mono không tự tìm assembly nạp từ byte), nên chạy với bridge cũ;
//      obj.fieldMới -> HotFields.Get<T>(obj, "Kiểu::tên", khởi tạo).f, Kiểu.staticMới -> HotFields.Static<T>(...).f (như bản vá);
//   3. biên dịch đoạn đã viết lại theo DLL như eval thường.
// Đối số ép về đúng kiểu tham số (như chuyển kiểu ngầm của C#), tham số mặc định điền giá trị, receiver null -> NullReferenceException.
// Chưa hỗ trợ: ref / out, đối số đặt tên, params, receiver struct, property mới (giữ lỗi eval gốc); field mới có khởi tạo không phải hằng /
// new T(), field mới dùng ngoài dạng obj.f (báo lỗi rõ thay vì dùng nhầm field cũ).
using System.Diagnostics;
using System.Globalization;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Emit;
using Microsoft.CodeAnalysis.Text;
using static Microsoft.CodeAnalysis.CSharp.SyntaxFactory;

namespace HotPatch;

// bản vá cuối (cộng dồn từ lần biên dịch đủ) của một assembly
sealed class PatchView
{
    public string Stamp;                                    // DLL lúc vá: biên dịch đủ thì DLL đổi -> bản nhìn hết hạn
    public string Assembly;                                 // tên assembly vá đã nạp trong Unity
    public List<SyntaxTree> Trees;                          // mã nguồn hiện tại của các file đã vá
    public Dictionary<SyntaxNode, string> Global;           // khai báo hàm mới -> global::Ns.Holder.Method
    public Dictionary<SyntaxNode, Change> Fields;           // khai báo field mới / đổi kiểu (bảng phụ HotFields)
    public Dictionary<SyntaxNode, string> FieldInits;       // khai báo field mới trong class generic -> global::Ns.__hrFieldInitN_k.I
}

sealed partial class Patcher
{
    readonly Dictionary<string, PatchView> patchViews = new(StringComparer.OrdinalIgnoreCase);

    static PatchView BuildPatchView(AsmInfo asm, string assembly, List<SyntaxTree> trees, Holder.Names plan, IEnumerable<Change> fields)
    {
        var f = fields.Where(c => !c.Const).ToDictionary(c => c.Decl, c => c);
        if (plan.Global.Count == 0 && f.Count == 0) return null;
        return new PatchView
        {
            Stamp = asm.Stamp, Assembly = assembly, Trees = trees.ToList(),
            Global = new(plan.Global), Fields = f, FieldInits = new(plan.FieldInitDecls),
        };
    }

    // bản vá còn hiệu lực (DLL chưa đổi từ lúc vá)
    List<PatchView> LiveViews()
    {
        var live = new List<PatchView>();
        foreach (var (name, v) in patchViews.ToList())
        {
            var a = ctx?.Assemblies.FirstOrDefault(x => x.Name == name);
            if (a == null || a.Stamp != v.Stamp) patchViews.Remove(name);
            else live.Add(v);
        }
        return live;
    }

    // -> null: không liên quan (biên dịch thường); kết quả "ok" như Eval; hoặc "errors" khi đụng field mới mà không viết lại được
    object EvalPatched(List<string> bodies, CSharpParseOptions parse, Stopwatch sw, List<MetadataReference> newRefs, out (string type, byte[] dll, byte[] pdb, int hotCalls)? cacheEntry)
    {
        cacheEntry = null;
        var views = LiveViews();
        if (views.Count == 0) return null;
        var targets = new Dictionary<SyntaxNode, (string asm, string type, string method)>();
        var fields = new Dictionary<SyntaxNode, Change>();
        var fieldInits = new Dictionary<SyntaxNode, (string asm, string type, string method)>();
        foreach (var v in views)
        {
            foreach (var (decl, g) in v.Global)
            {
                var full = g.StartsWith("global::") ? g[8..] : g;
                int dot = full.LastIndexOf('.');
                targets[decl] = (v.Assembly, full[..dot], full[(dot + 1)..]);
            }
            foreach (var (decl, c) in v.Fields) fields[decl] = c;
            if (v.FieldInits != null)
                foreach (var (decl, g) in v.FieldInits)
                {
                    var full = g.StartsWith("global::") ? g[8..] : g;
                    int dot = full.LastIndexOf('.');
                    fieldInits[decl] = (v.Assembly, full[..dot], full[(dot + 1)..]);
                }
        }
        var names = targets.Keys.Select(d => d switch
            {
                MethodDeclarationSyntax m => m.Identifier.Text,
                PropertyDeclarationSyntax p => p.Identifier.Text,
                AccessorDeclarationSyntax { Parent.Parent: PropertyDeclarationSyntax p } => p.Identifier.Text,
                _ => null,
            }).Where(n => n != null).Concat(fields.Values.Select(c => c.Name)).ToHashSet();
        if (!bodies.Any(b => names.Any(n => b.Contains(n, StringComparison.Ordinal)))) return null;
        var trees = views.SelectMany(v => v.Trees).ToList();
        var targetParse = trees.Count > 0 && trees[0].Options is CSharpParseOptions vp ? vp : parse;
        var normTrees = trees.Select(t => Equals(t.Options, targetParse)
            ? t
            : CSharpSyntaxTree.ParseText(t.GetText(), targetParse, t.FilePath)).ToList();
        var evalBase = newRefs.Count > 0 ? evalTemplate.AddReferences(newRefs) : evalTemplate;
        List<string> fieldErrors = null;
        foreach (var body in bodies)
        {
            long n = NextGen();
            string type = $"LabCodeEval{n}";
            var tree = CSharpSyntaxTree.ParseText(SourceText.From(EvalSource(type, body, CallHelper), Encoding.UTF8), targetParse, $"eval{n}.cs");
            CSharpCompilation view;
            try { view = evalBase.AddSyntaxTrees(normTrees).AddSyntaxTrees(tree); }
            catch (ArgumentException ex) { Log.Swallow("EvalPatched.AddSyntaxTrees", ex); return null; } // tùy chọn parse khác nhau (phiên bản C#): bỏ
            var rw = new EvalRewriter(view.GetSemanticModel(tree), targets, fields, fieldInits, Bridge.Namespace);
            var root = rw.Visit(tree.GetRoot());
            if (rw.FieldProblem != null) { fieldErrors ??= new() { "eval: " + rw.FieldProblem }; continue; }
            if (rw.Unsupported != null || rw.Count == 0) continue;
            var tree2 = CSharpSyntaxTree.ParseText(SourceText.From(root.ToFullString(), Encoding.UTF8), targetParse, $"eval{n}.cs");
            var comp = evalBase.AddSyntaxTrees(tree2);
            using var pe = new MemoryStream();
            using var pdb = new MemoryStream();
            var emit = comp.Emit(pe, pdb, options: new EmitOptions(debugInformationFormat: DebugInformationFormat.PortablePdb));
            if (emit.Success)
            {
                byte[] dllBytes = pe.ToArray(), pdbBytes = pdb.ToArray();
                cacheEntry = (type, dllBytes, pdbBytes, rw.Count);
                return new { status = "ok", type, dll = Convert.ToBase64String(dllBytes), pdb = Convert.ToBase64String(pdbBytes), ms = sw.ElapsedMilliseconds, hotCalls = rw.Count };
            }
            // đã đụng field bảng phụ: không để eval thường chạy (sẽ dùng field cũ trong DLL)
            if (rw.FieldHits > 0) fieldErrors ??= emit.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Take(10).Select(Format).ToList();
        }
        return fieldErrors != null ? new { status = "errors", errors = fieldErrors, ms = sw.ElapsedMilliseconds } : null;
    }

    // gọi hàm thay thế của bản vá đã nạp (bản mới nhất cùng tên), lỗi trong hàm ném ra nguyên vẹn
    const string CallHelper =
        "static object __LabCall(string asm, string type, string method, object[] args) {\n" +
        "  System.Reflection.Assembly a = null;\n" +
        "  foreach (var x in System.AppDomain.CurrentDomain.GetAssemblies()) if (x.GetName().Name == asm) a = x;\n" +
        "  if (a == null) throw new System.InvalidOperationException(\"hot patch \" + asm + \" is not loaded (domain reloaded?): run unity_compile again\");\n" +
        "  var m = a.GetType(type, true).GetMethod(method, System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);\n" +
        "  try { return m.Invoke(null, args); }\n" +
        "  catch (System.Reflection.TargetInvocationException e) when (e.InnerException != null) { System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(e.InnerException).Throw(); throw; }\n" +
        "}\n" +
        "static object __LabGenCall(string asm, string type, string method, System.Type[] targs) {\n" +
        "  System.Reflection.Assembly a = null;\n" +
        "  foreach (var x in System.AppDomain.CurrentDomain.GetAssemblies()) if (x.GetName().Name == asm) a = x;\n" +
        "  if (a == null) throw new System.InvalidOperationException(\"hot patch \" + asm + \" is not loaded (domain reloaded?): run unity_compile again\");\n" +
        "  var m = a.GetType(type, true).GetMethod(method, System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic).MakeGenericMethod(targs);\n" +
        "  try { return m.Invoke(null, null); }\n" +
        "  catch (System.Reflection.TargetInvocationException e) when (e.InnerException != null) { System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(e.InnerException).Throw(); throw; }\n" +
        "}\n";
}

// Viết lại lời gọi hàm mới / truy cập field bảng phụ trong đoạn eval (xem đầu file)
sealed class EvalRewriter : CSharpSyntaxRewriter
{
    readonly SemanticModel model;
    readonly Dictionary<SyntaxNode, (string asm, string type, string method)> targets;
    readonly Dictionary<SyntaxNode, Change> fields;
    readonly Dictionary<SyntaxNode, (string asm, string type, string method)> fieldInits;
    readonly string bridgeNs;
    public string Unsupported, FieldProblem;
    public int Count, FieldHits;

    public EvalRewriter(SemanticModel model, Dictionary<SyntaxNode, (string asm, string type, string method)> targets,
        Dictionary<SyntaxNode, Change> fields, Dictionary<SyntaxNode, (string asm, string type, string method)> fieldInits, string bridgeNs)
    {
        this.model = model;
        this.targets = targets;
        this.fields = fields;
        this.fieldInits = fieldInits;
        this.bridgeNs = bridgeNs;
    }

    static string T(ITypeSymbol t) => t.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);

    ISymbol Sym(SyntaxNode n)
    {
        var info = model.GetSymbolInfo(n);
        return info.Symbol ?? (info.CandidateSymbols.Length == 1 ? info.CandidateSymbols[0] : null);
    }

    Change FieldOf(ISymbol s)
    {
        if (s is not (IFieldSymbol or IPropertySymbol { IsIndexer: false })) return null;
        foreach (var r in s.OriginalDefinition.DeclaringSyntaxReferences)
            if (fields.TryGetValue(r.GetSyntax(), out var c)) return c;
        return null;
    }

    // accessor mới của property p -> hàm thay thế (assembly vá, class phụ, tên)
    (string asm, string type, string method)? Accessor(IPropertySymbol p, bool setter)
    {
        var acc = setter ? p.SetMethod : p.GetMethod;
        if (acc == null || p.IsIndexer) return null;
        foreach (var r in acc.OriginalDefinition.DeclaringSyntaxReferences)
            for (var n = r.GetSyntax(); n != null && n is not BaseTypeDeclarationSyntax; n = n.Parent)
            {
                if (targets.TryGetValue(n, out var t)) return t;
                if (n is PropertyDeclarationSyntax) break;
            }
        return null;
    }

    string Receiver(IPropertySymbol p, ExpressionSyntax recvSyntax)
    {
        if (p.IsStatic) return null;
        if (p.ContainingType.TypeKind != TypeKind.Class) { Unsupported = $"{p.Name}: struct receiver"; return null; }
        var recv = ((ExpressionSyntax)Visit(recvSyntax)).WithoutTrivia().ToFullString();
        return $"(object)(({recv}) ?? throw new global::System.NullReferenceException())";
    }

    public override SyntaxNode VisitAssignmentExpression(AssignmentExpressionSyntax node)
    {
        // x.P = v; với P là property mới -> setter thay thế
        if (node.IsKind(SyntaxKind.SimpleAssignmentExpression) && node.Parent is ExpressionStatementSyntax && node.Left is MemberAccessExpressionSyntax lm
            && Sym(lm) is IPropertySymbol p && Accessor(p, true) is { } t)
        {
            var parts = new List<string>();
            if (!p.IsStatic) parts.Add(Receiver(p, lm.Expression));
            var pv = ((ExpressionSyntax)Visit(node.Right)).WithoutTrivia().ToFullString();
            parts.Add(Holder.HiddenEnum(p.Type) is { } phu ? $"(object)({T(phu)})({T(p.Type)})({pv})" : $"(object)({T(p.Type)})({pv})");
            Count++;
            string asmLit = SymbolDisplay.FormatLiteral(t.asm, true);
            string typeLit = SymbolDisplay.FormatLiteral(t.type, true);
            string methLit = SymbolDisplay.FormatLiteral(t.method, true);
            return ParseExpression($"__LabCall({asmLit}, {typeLit}, {methLit}, new object[] {{ {string.Join(", ", parts)} }})").WithTriviaFrom(node);
        }
        return base.VisitAssignmentExpression(node);
    }

    // ---------- field bảng phụ ----------
    public override SyntaxNode VisitMemberAccessExpression(MemberAccessExpressionSyntax node)
    {
        var s = Sym(node);
        // đọc property mới: getter thay thế (gán: VisitAssignmentExpression)
        if (s is IPropertySymbol np && Accessor(np, false) is { } g && !(node.Parent is AssignmentExpressionSyntax pa && pa.Left == node))
        {
            if (node.Parent is PrefixUnaryExpressionSyntax or PostfixUnaryExpressionSyntax) { Unsupported = $"{np.Name}: ++ / -- on a new property"; return node; }
            var precv = np.IsStatic ? "" : Receiver(np, node.Expression);
            Count++;
            string asmLit = SymbolDisplay.FormatLiteral(g.asm, true);
            string typeLit = SymbolDisplay.FormatLiteral(g.type, true);
            string methLit = SymbolDisplay.FormatLiteral(g.method, true);
            var gcall = $"__LabCall({asmLit}, {typeLit}, {methLit}, new object[] {{ {precv} }})";
            return ParseExpression(Holder.HiddenEnum(np.Type) is { } ghu ? $"(({T(np.Type)})({T(ghu)}){gcall})" : $"(({T(np.Type)}){gcall})").WithTriviaFrom(node);
        }
        if (FieldOf(s) is not Change c) return base.VisitMemberAccessExpression(node);
        var f = s;
        FieldHits++;
        Count++;
        if (Init(f, c, out var initValue) is not string init) return node;
        string ty = T(TypeOf(f)), key = Holder.HotFieldKey(c, f.Name, f.IsStatic, initValue);
        string key2 = SymbolDisplay.FormatLiteral(key, true);
        if (f.IsStatic)
        {
            if (c.CarryFrom != null)
            {
                string typeOf = $"typeof({T(f.ContainingType)})";
                init = $"global::{bridgeNs}.HotFields.Carry<{ty}>(null, {typeOf}, {SymbolDisplay.FormatLiteral(c.TypeName + "::" + c.CarryFrom, true)}, {SymbolDisplay.FormatLiteral(c.CarryFrom, true)}, {init})";
            }
            string skey = Holder.IsGenericChain(f.ContainingType)
                ? $"{key2} + \"@\" + typeof({T(f.ContainingType)}).TypeHandle.Value"
                : key2;
            return ParseExpression($"global::{bridgeNs}.HotFields.Static<{ty}>({skey}, {init}).f").WithTriviaFrom(node);
        }
        var recv = ((ExpressionSyntax)Visit(node.Expression)).WithoutTrivia().ToFullString();
        if (c.CarryFrom != null)
        {
            string typeOf = $"typeof({T(f.ContainingType)})";
            init = $"global::{bridgeNs}.HotFields.Carry<{ty}>((object)({recv}), {typeOf}, {SymbolDisplay.FormatLiteral(c.TypeName + "::" + c.CarryFrom, true)}, {SymbolDisplay.FormatLiteral(c.CarryFrom, true)}, {init})";
        }
        return ParseExpression($"global::{bridgeNs}.HotFields.Get<{ty}>((object)({recv}), {key2}, {init}).f").WithTriviaFrom(node);
    }

    // Lỗ nội suy {..} của chuỗi $"..": biểu thức đã viết lại thành tên đủ (global::Ns.T.M(x)) thì dấu ':' đầu tiên bị hiểu là bắt đầu phần
    // định dạng ({x:N2}) và bản vá không biên dịch ("The name 'global' does not exist"; H4 trên large project: $"Row {RowLabel(i)}"). Bọc ngoặc.
    public override SyntaxNode VisitInterpolation(InterpolationSyntax node)
    {
        var n = (InterpolationSyntax)base.VisitInterpolation(node);
        if (n.Expression is not ParenthesizedExpressionSyntax && n.Expression.ToString().Contains("::"))
            n = n.WithExpression(SyntaxFactory.ParenthesizedExpression(n.Expression.WithoutTrivia()).WithTriviaFrom(n.Expression));
        return n;
    }

    public override SyntaxNode VisitIdentifierName(IdentifierNameSyntax node)
    {
        // obj.f đã viết lại ở trên; dạng khác (object initializer { f = 1 }, nameof...) -> báo, không để eval dùng field cũ
        if (FieldOf(Sym(node)) is Change c && !(node.Parent is MemberAccessExpressionSyntax ma && ma.Name == node))
            FieldProblem ??= $"{c.Display} was added / changed by a hot patch (its value lives in a side table), and eval can only use it as obj.{c.Name} / Type.{c.Name}: " +
                             "rewrite it that way, read it through a method of its class, or do a full compile first (unity_compile {hot: false, wait: true})";
        return base.VisitIdentifierName(node);
    }

    // khởi tạo của field: không có -> default(T) như C#; hằng / new T() / hàm khởi tạo generic -> viết lại; còn lại -> báo
    static ITypeSymbol TypeOf(ISymbol s) => s is IFieldSymbol f ? f.Type : ((IPropertySymbol)s).Type;

    string Init(ISymbol f, Change c, out ExpressionSyntax initExpr)
    {
        var declNode = f.OriginalDefinition.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax();
        var initValue = declNode switch { VariableDeclaratorSyntax v => v.Initializer?.Value, PropertyDeclarationSyntax p => p.Initializer?.Value, _ => null };
        initExpr = initValue;
        if (declNode == null) return "null";
        string ty = T(TypeOf(f));
        if (initValue is not ExpressionSyntax value)
            return c.Serialized && TypeOf(f).SpecialType == SpecialType.System_String ? "() => \"\"" : "null"; // Unity: string serialize không null
        if (value is DefaultExpressionSyntax || value.IsKind(SyntaxKind.DefaultLiteralExpression))
            return $"() => default({ty})";
        var dm = model.Compilation.GetSemanticModel(declNode.SyntaxTree);
        var cv = dm.GetConstantValue(value);
        if (cv.HasValue && Literal(cv.Value, ty) is string lit) return $"() => ({ty})({lit})";
        if (value is ObjectCreationExpressionSyntax { Initializer: null } oc && (oc.ArgumentList == null || oc.ArgumentList.Arguments.Count == 0))
        {
            var created = dm.GetTypeInfo(oc).Type;
            if (created != null && created.TypeKind != TypeKind.Error)
                return $"() => new {T(created)}()";
        }
        if (value is ImplicitObjectCreationExpressionSyntax { Initializer: null } ic && ic.ArgumentList.Arguments.Count == 0)
            return $"() => new {ty}()";
        if (fieldInits != null && fieldInits.TryGetValue(declNode, out var fi) && Holder.IsGenericChain(f.ContainingType))
        {
            var targs = Holder.ChainArgs(f.ContainingType).Select(a => $"typeof({T(a)})");
            string asmLit = SymbolDisplay.FormatLiteral(fi.asm, true);
            string typeLit = SymbolDisplay.FormatLiteral(fi.type, true);
            string methLit = SymbolDisplay.FormatLiteral(fi.method, true);
            return $"() => ({ty})__LabGenCall({asmLit}, {typeLit}, {methLit}, new global::System.Type[] {{ {string.Join(", ", targs)} }})";
        }
        FieldProblem ??= $"{c.Display} was added / changed by a hot patch and its initializer is not a constant, so eval cannot build its first value: " +
                         "read it through a method of its class, or do a full compile first (unity_compile {hot: false, wait: true})";
        return null;
    }

    static string Literal(object v, string ty) => v switch
    {
        null => $"default({ty})",
        string s => SymbolDisplay.FormatLiteral(s, true),
        char ch => SymbolDisplay.FormatLiteral(ch, true),
        bool b => b ? "true" : "false",
        float fl when float.IsNaN(fl) => "float.NaN",
        float fl when float.IsPositiveInfinity(fl) => "float.PositiveInfinity",
        float fl when float.IsNegativeInfinity(fl) => "float.NegativeInfinity",
        float fl => fl.ToString("R", CultureInfo.InvariantCulture) + "f",
        double db when double.IsNaN(db) => "double.NaN",
        double db when double.IsPositiveInfinity(db) => "double.PositiveInfinity",
        double db when double.IsNegativeInfinity(db) => "double.NegativeInfinity",
        double db => db.ToString("R", CultureInfo.InvariantCulture) + "d",
        decimal dec => dec.ToString(CultureInfo.InvariantCulture) + "m",
        ulong ul => ul.ToString(CultureInfo.InvariantCulture) + "UL",
        long lg => lg.ToString(CultureInfo.InvariantCulture) + "L",
        IFormattable fo => fo.ToString(null, CultureInfo.InvariantCulture),
        _ => null,
    };

    // ---------- hàm mới ----------
    public override SyntaxNode VisitInvocationExpression(InvocationExpressionSyntax node)
    {
        if (Sym(node) is not IMethodSymbol m) return base.VisitInvocationExpression(node);
        var def = (m.ReducedFrom ?? m).OriginalDefinition;
        (string asm, string type, string method) target = default;
        bool found = false;
        foreach (var r in def.DeclaringSyntaxReferences)
            if (targets.TryGetValue(r.GetSyntax(), out target)) { found = true; break; }
        if (!found) return base.VisitInvocationExpression(node);

        var constructed = m.ReducedFrom ?? m;
        if (constructed.IsGenericMethod || constructed.ContainingType.IsGenericType)
        {
            Unsupported = $"{m.Name}: generic added method";
            return node;
        }
        bool ext = m.ReducedFrom != null;
        var ps = constructed.Parameters.ToList();
        if (ps.Any(p => p.Type.TypeKind == TypeKind.TypeParameter || p.Type.TypeKind == TypeKind.Error))
        {
            Unsupported = $"{m.Name}: open generic parameter";
            return node;
        }
        var parts = new List<string>();
        if (ext || !m.IsStatic)
        {
            if (node.Expression is not MemberAccessExpressionSyntax ma) { Unsupported = $"{m.Name}: call without a receiver"; return node; }
            if (!ext && m.ContainingType.TypeKind != TypeKind.Class) { Unsupported = $"{m.Name}: struct receiver"; return node; }
            var recv = ((ExpressionSyntax)Visit(ma.Expression)).WithoutTrivia().ToFullString();
            parts.Add(ext ? $"(object)({T(ps[0].Type)})({recv})" : $"(object)(({recv}) ?? throw new global::System.NullReferenceException())");
            if (ext) ps.RemoveAt(0);
        }
        var args = node.ArgumentList.Arguments;
        if (args.Count > ps.Count || ps.Any(p => p.IsParams || p.RefKind != RefKind.None) || args.Any(a => a.NameColon != null || !a.RefKindKeyword.IsKind(SyntaxKind.None)))
        {
            Unsupported = $"{m.Name}: ref / out / params / named arguments";
            return node;
        }
        for (int i = 0; i < ps.Count; i++)
        {
            var hu = Holder.HiddenEnum(ps[i].Type);
            string castPrefix = hu != null ? $"(object)({T(hu)})({T(ps[i].Type)})" : $"(object)({T(ps[i].Type)})";
            if (i < args.Count)
            {
                var a = ((ExpressionSyntax)Visit(args[i].Expression)).WithoutTrivia().ToFullString();
                parts.Add($"{castPrefix}({a})");
            }
            else if (ps[i].HasExplicitDefaultValue && Literal(ps[i].ExplicitDefaultValue, T(ps[i].Type)) is string d) parts.Add($"{castPrefix}({d})");
            else { Unsupported = $"{m.Name}: missing argument {ps[i].Name}"; return node; }
        }
        Count++;
        string asmLit2 = SymbolDisplay.FormatLiteral(target.asm, true);
        string typeLit2 = SymbolDisplay.FormatLiteral(target.type, true);
        string methLit2 = SymbolDisplay.FormatLiteral(target.method, true);
        var call = $"__LabCall({asmLit2}, {typeLit2}, {methLit2}, new object[] {{ {string.Join(", ", parts)} }})";
        var text = m.ReturnsVoid ? call : Holder.HiddenEnum(m.ReturnType) is { } rhu ? $"(({T(m.ReturnType)})({T(rhu)}){call})" : $"(({T(m.ReturnType)}){call})";
        return ParseExpression(text).WithTriviaFrom(node);
    }
}
