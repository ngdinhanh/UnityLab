// Bản vá biên dịch với IgnoreAccessibility (để code đã viết lại đọc được private của kiểu gốc), nên trình biên dịch thấy cả thành viên
// private / protected của kiểu KHÁC: chọn overload có thể khác Unity (Foo(int) private của class khác thắng Foo(long) public), hoặc
// gọi nhầm thành viên cùng tên. Chạy được, không báo lỗi gì, nhưng làm khác code Unity sẽ biên dịch.
// Kiểm nhanh (Check.cs) vừa biên dịch đúng luật C# cùng các file đó: so symbol của từng tên / lời gọi / toán tử trong phần đã sửa giữa
// hai bản; khác thì biên dịch đủ.
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace HotPatch;

sealed partial class Patcher
{
    // null: khớp (hoặc không so được: kiểm nhanh không chạy / tự lỗi, file đổi giữa hai lần đọc); khác null: lý do biên dịch đủ
    string SymbolMismatch(AsmInfo asm, Dictionary<SyntaxTree, SemanticModel> models, List<(SyntaxTree tree, List<Change> changes, string rel)> files)
    {
        CSharpCompilation real;
        Dictionary<string, SyntaxTree> realTrees;
        lock (checkLock)
        {
            if (!checks.TryGetValue(asm.Name, out var st) || st.Last == null) return null;
            real = st.Last;
            realTrees = TreesByPath(real); // cây của chính bản kiểm Last
        }
        foreach (var (tree, changes, _) in files)
        {
            if (!realTrees.TryGetValue(tree.FilePath, out var rt) || !real.ContainsSyntaxTree(rt)) continue;
            if (!rt.GetText().ContentEquals(tree.GetText())) continue;
            var selfModel = models[tree];
            var realModel = real.GetSemanticModel(rt);
            var realRoot = rt.GetRoot();
            foreach (var c in changes)
            {
                if (!c.EmitsBody) continue;
                // phần code được biên dịch vào bản vá (field mới: chỉ khởi tạo; constructor: thân + khởi tạo field của kiểu)
                foreach (var node in c.ScopeNodes.Where(s => s != null).SelectMany(s => s.DescendantNodesAndSelf()))
                {
                    if (!Compared(node)) continue;
                    var a = Key(selfModel.GetSymbolInfo(node).Symbol);
                    if (a == null) continue;
                    var other = realRoot.FindNode(node.Span, getInnermostNodeForTie: true)?.AncestorsAndSelf()
                        .FirstOrDefault(n => n.Span == node.Span && n.RawKind == node.RawKind);
                    if (other == null) continue;
                    var b = Key(realModel.GetSymbolInfo(other).Symbol);
                    if (b == null || a == b) continue;
                    var text = node.ToString();
                    if (text.Length > 60) text = text[..57] + "...";
                    blamed = c;
                    return $"{c.Display}: `{text}` is {a[2..]} in the patch, but Unity would compile it as {b[2..]} " +
                           "(the patch skips access checks, so it also sees private / protected / internal members this code may not use): needs a full compile";
                }
            }
        }
        return null;
    }

    // Bản vá biên dịch theo DLL gốc (kiểu của file đang sửa là kiểu ĐÃ biên dịch), còn ý của code là theo mã nguồn hiện tại ("self"):
    // thành viên vừa xóa / đổi chữ ký vẫn còn trong DLL, overload mới chỉ có trong bản vá... nên một tên có thể gắn khác mà vẫn biên dịch được.
    // So thành viên (của assembly này) mà từng hàm thay thế dùng với tập thành viên phần code gốc dùng theo self: có cái lạ -> biên dịch đủ
    // (chậm hơn nhưng không chạy sai). Hàm mới gọi qua class phụ, field mới qua HotFields: khác assembly, không xét.
    string HolderBindings(AsmInfo asm, CSharpCompilation comp, List<SyntaxTree> holderTrees, List<HolderMethod> holderMethods,
        Dictionary<SyntaxTree, SemanticModel> models, List<(SyntaxTree tree, List<Change> changes, string rel)> files,
        HashSet<string> crossPatchedAsms = null)
    {
        // khởi tạo của field mới được chép vào chỗ dùng (HotFields): mọi thứ chúng dùng đều hợp lệ
        var extra = new HashSet<string>();
        foreach (var (tree, changes, _) in files)
            foreach (var c in changes.Where(c => c.Kind == "field"))
                foreach (var n in c.Decl.DescendantNodesAndSelf().Where(Compared))
                    if (Key(models[tree].GetSymbolInfo(n).Symbol) is string k) extra.Add(k);
        var byName = holderMethods.Where(h => !h.IsThunk).ToDictionary(h => h.ImplName ?? h.Name);
        foreach (var ht in holderTrees)
        {
            SemanticModel hmodel = null;
            foreach (var md in ht.GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>())
            {
                if (!byName.TryGetValue(md.Identifier.Text, out var h) || !models.TryGetValue(h.Change.Decl.SyntaxTree, out var model)) continue;
                var want = new HashSet<string>(extra);
                // constructor: Scopes chỉ giữ phần "= giá trị" của khởi tạo field / property; field được gán nằm ở nút cha (VariableDeclarator /
                // PropertyDeclaration). Thiếu nó thì constructor nào của kiểu có khởi tạo cũng bị coi là "dùng thành viên lạ" (large project 4/80)
                foreach (var s in h.Change.ScopeNodes)
                    if (s is EqualsValueClauseSyntax { Parent: VariableDeclaratorSyntax or PropertyDeclarationSyntax } ev && Key(model.GetDeclaredSymbol(ev.Parent)) is string fk)
                        want.Add(fk);
                foreach (var n in h.Change.ScopeNodes.Append(h.Change.Decl).Where(x => x != null).SelectMany(x => x.DescendantNodesAndSelf()))
                {
                    // kiểu trong file đang sửa che kiểu trong DLL: truyền this cho hàm ở file khác (nhận kiểu của DLL) không gắn được -> chỉ còn ứng viên
                    if (Compared(n) && Key(Root(Bound(model.GetSymbolInfo(n)))) is string k) want.Add(k);
                    // field / property / event được khởi tạo (constructor dựng lại gán vào chúng)
                    if (n is VariableDeclaratorSyntax or BasePropertyDeclarationSyntax && Key(model.GetDeclaredSymbol(n)) is string d) want.Add(d);
                }
                hmodel ??= comp.GetSemanticModel(ht);
                foreach (var n in md.DescendantNodes().Where(Compared))
                {
                    var s = hmodel.GetSymbolInfo(n).Symbol;
                    var ownerAsm = s?.ContainingAssembly?.Name;
                    if (s == null || s is ITypeSymbol || ownerAsm == null) continue;
                    if (ownerAsm != asm.Name && (crossPatchedAsms == null || !crossPatchedAsms.Contains(ownerAsm))) continue;
                    if (Key(Root(s)) is not string k || want.Contains(k)) continue;
                    var text = n.ToString();
                    if (text.Length > 60) text = text[..57] + "...";
                    blamed = h.Change;
                    return $"{h.Change.Display}: `{text}` would still use {k[2..]} from the compiled code, which the current source no longer uses there: needs a full compile";
                }
            }
        }
        return null;
    }

    // cây của chính một bản biên dịch theo đường dẫn file (trùng đường dẫn: lấy cây đầu)
    internal static Dictionary<string, SyntaxTree> TreesByPath(CSharpCompilation c) =>
        c.SyntaxTrees.Where(t => !string.IsNullOrEmpty(t.FilePath)).GroupBy(t => t.FilePath, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

    static ISymbol Bound(SymbolInfo i) => i.Symbol ?? (i.CandidateSymbols.Length == 1 ? i.CandidateSymbols[0] : null);

    // thành viên gốc của chuỗi override (lời gọi ảo tới D.M và B.M là cùng một ô)
    static ISymbol Root(ISymbol s)
    {
        for (int i = 0; i < 64 && s != null; i++)
        {
            ISymbol o = s switch
            {
                IMethodSymbol { IsOverride: true } m => m.OverriddenMethod,
                IPropertySymbol { IsOverride: true } p => p.OverriddenProperty,
                IEventSymbol { IsOverride: true } e => e.OverriddenEvent,
                _ => null,
            };
            if (o == null) return s;
            s = o;
        }
        return s;
    }

    // Thành viên MỚI (hàm, property, field) có thể làm code KHÔNG sửa đổi chỗ gọi khi Unity biên dịch đủ: overload mới khớp hơn (F(int) mới
    // thắng F(object) cũ), hàm / field mới che thành viên cùng tên của lớp cha, hàm mới thắng extension method cùng tên. Bản vá không biên
    // dịch lại code không sửa nên nó vẫn gọi chỗ cũ: chạy khác Unity mà không báo gì. Bản kiểm nhanh có đủ mọi file của assembly: chỗ dùng
    // tên đó ngoài phần đã sửa mà gắn với thành viên mới -> biên dịch đủ. Assembly khác (thành viên mới public / protected): dựng bản kiểm
    // nhanh của chúng trỏ vào bản mới rồi tìm y như vậy. null: không có gì đổi.
    string AddedMemberRebinds(AsmInfo asm, List<(SyntaxTree tree, List<Change> changes, string rel)> files,
        Dictionary<string, Dictionary<string, HashSet<Microsoft.CodeAnalysis.Text.TextSpan>>> crossForce = null,
        Dictionary<string, CSharpCompilation> builtReal = null, SourceScan scan = null)
    {
        if (!files.Any(x => x.changes.Any(c => c.Added && !c.Override))) return null;
        CSharpCompilation real;
        Dictionary<string, SyntaxTree> realTrees;
        lock (checkLock)
        {
            if (!checks.TryGetValue(asm.Name, out var st) || st.Last == null)
                return "added a new member, but the quick check could not run to see whether existing call sites change: needs a full compile";
            real = st.Last;
            realTrees = TreesByPath(real); // cây của chính bản kiểm Last
        }
        var added = new Dictionary<string, (Change change, ISymbol symbol, int accMode)>(); // Key(symbol) -> thành viên mới (accMode: 0=đủ, 1=chỉ get mới, 2=chỉ set mới)
        var patched = new Dictionary<SyntaxTree, List<Microsoft.CodeAnalysis.Text.TextSpan>>(); // vùng đã sửa (được vá cùng): không xét
        foreach (var (tree, changes, _) in files)
        {
            if (!realTrees.TryGetValue(tree.FilePath, out var rt) || !real.ContainsSyntaxTree(rt) || !rt.GetText().ContentEquals(tree.GetText()))
                return "added a new member, but could not compare against the quick check build (file just changed?): needs a full compile";
            // vùng được vá cùng (constructor ngầm định: chỉ các biểu thức khởi tạo, KHÔNG cả kiểu; bỏ qua typeMod/access/const/defaults không sinh thân)
            patched[rt] = changes.Where(c => c.EmitsBody).SelectMany(c => c.Kind == "field" ? new[] { c.Decl } : c.ScopeNodes).Where(n => n != null).Select(n => n.Span).ToList();
            var model = real.GetSemanticModel(rt);
            var root = rt.GetRoot();
            foreach (var c in changes.Where(c => c.Added && !c.Override))
            {
                var decl = root.FindNode(c.Decl.Span, getInnermostNodeForTie: true)?.AncestorsAndSelf().FirstOrDefault(n => n.Span == c.Decl.Span && n.RawKind == c.Decl.RawKind);
                var sym = decl == null ? null : model.GetDeclaredSymbol(decl);
                int accMode = 0;
                if (sym is IMethodSymbol { AssociatedSymbol: IPropertySymbol prop })
                {
                    // property có sẵn chỉ thêm MỘT accessor (vd. get -> get + set): chỗ chỉ đọc vẫn gọi get_P trong DLL, không coi là gắn sang thành viên mới
                    bool hasGet = prop.GetMethod != null, hasSet = prop.SetMethod != null;
                    bool addedGet = changes.Any(x => x.Added && x.Kind == "get" && x.TypeName == c.TypeName && x.Name == "get_" + prop.Name);
                    bool addedSet = changes.Any(x => x.Added && x.Kind == "set" && x.TypeName == c.TypeName && x.Name == "set_" + prop.Name);
                    if (hasGet && hasSet && addedSet && !addedGet) accMode = 2;
                    else if (hasGet && hasSet && addedGet && !addedSet) accMode = 1;
                    sym = prop;
                }
                if (Key(sym) is string k) added[k] = (c, sym, accMode);
            }
        }
        if (added.Count == 0) return null;
        if (CheckInterfaceRebind(real, Template(asm), added) is string ifHere) return ifHere;
        if (Rebound(real, added, patched) is string here) return here;
        // Assembly khác tham chiếu assembly này (thành viên mới public / protected thấy được từ đó): dựng bản kiểm nhanh của assembly đó
        // trỏ vào bản mới trong bộ nhớ của assembly này rồi tìm như trên (trước đây: thấy cùng chữ là biên dịch đủ, nên field "b" mới
        // trùng mọi biến b ở Editor script). Dựng không được thì biên dịch đủ cho chắc.
        var visible = added.Where(kv => kv.Value.symbol.DeclaredAccessibility != Accessibility.Private)
            .ToDictionary(kv => kv.Key, kv => kv.Value);
        if (visible.Count == 0) return null;
        var visNames = visible.Values.Select(v => v.symbol is IMethodSymbol { MethodKind: MethodKind.Constructor } cm && cm.ContainingType != null ? cm.ContainingType.Name : v.symbol.Name).ToHashSet();
        bool visCtors = visible.Values.Any(v => v.symbol is IMethodSymbol { MethodKind: MethodKind.Constructor });
        var visOwners = visible.Values.Where(v => !v.symbol.IsStatic && v.symbol.DeclaredAccessibility == Accessibility.Public && v.symbol is IMethodSymbol or IPropertySymbol)
            .Select(v => v.symbol.ContainingType.OriginalDefinition).ToHashSet(SymbolEqualityComparer.Default);
        var visOwnerNames = new HashSet<string>(StringComparer.Ordinal);
        if (visOwners.Count > 0)
        {
            foreach (var v in visible.Values)
                if (v.symbol.ContainingType != null) visOwnerNames.Add(v.symbol.ContainingType.Name);
            foreach (var t in AllSrcTypes(real.Assembly.GlobalNamespace))
                if (t.DeclaredAccessibility != Accessibility.Private && !visOwners.Contains(t.OriginalDefinition) && DerivesFromAnyType(t, visOwners))
                {
                    visOwners.Add(t.OriginalDefinition);
                    visOwnerNames.Add(t.Name);
                }
        }
        var refOutputs = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { asm.Output };
        var dependents = new List<AsmInfo>();
        foreach (var cand in OrderByDeps(ctx.Assemblies.Where(a => a.Name != asm.Name && Editable(a) && File.Exists(a.Output))))
            if (cand.References.Any(refOutputs.Contains))
            {
                dependents.Add(cand);
                if (!string.IsNullOrEmpty(cand.Output)) refOutputs.Add(cand.Output);
            }
        var depMap = builtReal != null
            ? new Dictionary<string, CSharpCompilation>(builtReal, StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, CSharpCompilation>(StringComparer.OrdinalIgnoreCase);
        depMap[asm.Output] = real;
        // operator / indexer mới dùng không cần tên (a + b): không lọc được theo chữ, assembly phụ thuộc nào cũng phải dựng để dò
        bool visOps = visible.Values.Any(v => IsOperatorLike(v.symbol));
        foreach (var other in dependents)
        {
            if (!visOps && !visCtors)
            {
                bool mentions = false;
                foreach (var s in other.Sources)
                {
                    if (!File.Exists(s)) continue;
                    var txt = TextOf(s);
                    if (visNames.Any(n => txt.Contains(n, StringComparison.Ordinal)) || visOwnerNames.Any(tn => txt.Contains(tn, StringComparison.Ordinal)))
                    {
                        mentions = true;
                        break;
                    }
                }
                if (!mentions) continue;
            }
            CSharpCompilation dep;
            lock (checkLock)
            {
                dep = BuildDep(other, depMap, scan);
                if (dep != null && !string.IsNullOrEmpty(other.Output)) depMap[other.Output] = dep;
            }
            if (dep == null)
            {
                blamed = visible.Values.First().change;
                return $"added {visible.Values.First().change.Display} ({visible.Values.First().symbol.DeclaredAccessibility.ToString().ToLowerInvariant()}), " +
                       $"but could not build {other.Name} to check its call sites: needs a full compile";
            }
            if (visOwners.Count > 0)
            {
                foreach (var t in AllSrcTypes(dep.Assembly.GlobalNamespace))
                    if (t.DeclaredAccessibility != Accessibility.Private && !visOwners.Contains(t.OriginalDefinition) && DerivesFromAnyType(t, visOwners))
                    {
                        visOwners.Add(t.OriginalDefinition);
                        visOwnerNames.Add(t.Name);
                    }
            }
            if (CheckInterfaceRebind(dep, Template(other), visible) is string ifThere) return ifThere;
            Dictionary<SyntaxTree, List<Microsoft.CodeAnalysis.Text.TextSpan>> otherSkip = null;
            if (crossForce != null && crossForce.TryGetValue(other.Name, out var cf))
            {
                otherSkip = new Dictionary<SyntaxTree, List<Microsoft.CodeAnalysis.Text.TextSpan>>();
                foreach (var dt in dep.SyntaxTrees)
                    if (!string.IsNullOrEmpty(dt.FilePath) && cf.TryGetValue(dt.FilePath, out var sp))
                        otherSkip[dt] = sp.ToList();
            }
            if (Rebound(dep, visible, otherSkip) is string there) return there;
        }
        return null;
    }

    static bool DerivesFromAnyType(INamedTypeSymbol t, HashSet<ISymbol> targets)
    {
        for (var b = t; b != null; b = b.BaseType)
            if (targets.Contains(b.OriginalDefinition)) return true;
        return false;
    }

    static IEnumerable<INamedTypeSymbol> AllSrcTypes(INamespaceSymbol ns)
    {
        static IEnumerable<INamedTypeSymbol> Nested(INamedTypeSymbol t)
        {
            foreach (var n in t.GetTypeMembers())
            {
                yield return n;
                foreach (var nn in Nested(n)) yield return nn;
            }
        }
        foreach (var t in ns.GetTypeMembers())
        {
            yield return t;
            foreach (var nt in Nested(t)) yield return nt;
        }
        foreach (var sub in ns.GetNamespaceMembers())
            foreach (var t in AllSrcTypes(sub)) yield return t;
    }

    // Thành viên public instance mới / đổi chữ ký khớp với một thành viên interface trên kiểu đó hoặc lớp con (Leaf : Mid, ITick với Mid.Tick dùng new):
    // biên dịch đủ sẽ chuyển ánh xạ interface của Leaf sang thành viên mới, còn bảng interface lúc chạy không đổi được -> biên dịch đủ
    string CheckInterfaceRebind(CSharpCompilation comp, CSharpCompilation dllComp, Dictionary<string, (Change change, ISymbol symbol, int accMode)> added)
    {
        var pubInst = added.Where(kv => !kv.Value.symbol.IsStatic && kv.Value.symbol.DeclaredAccessibility == Accessibility.Public
                                        && kv.Value.symbol is IMethodSymbol or IPropertySymbol).ToList();
        if (pubInst.Count == 0) return null;
        var owners = pubInst.Select(x => x.Value.symbol.ContainingType.OriginalDefinition).ToHashSet(SymbolEqualityComparer.Default);
        var mnames = pubInst.Select(x => x.Value.symbol.Name).ToHashSet(StringComparer.Ordinal);
        static string MetaNameOf(INamedTypeSymbol t) => t.ContainingType != null ? MetaNameOf(t.ContainingType) + "+" + t.MetadataName
            : t.ContainingNamespace is { IsGlobalNamespace: false } ns ? ns.ToDisplayString() + "." + t.MetadataName : t.MetadataName;
        foreach (var t in AllSrcTypes(comp.Assembly.GlobalNamespace))
        {
            if (t.TypeKind != TypeKind.Class && t.TypeKind != TypeKind.Struct) continue;
            if (t.AllInterfaces.IsEmpty || !DerivesFromAnyType(t, owners)) continue;
            if (dllComp.GetTypeByMetadataName(MetaNameOf(t.OriginalDefinition)) == null) continue; // kiểu hoàn toàn mới nạp riêng: không có bảng cũ
            foreach (var iface in t.AllInterfaces)
                foreach (var im in iface.GetMembers())
                {
                    string rawName = im.Name.StartsWith("get_", StringComparison.Ordinal) || im.Name.StartsWith("set_", StringComparison.Ordinal) ? im.Name[4..] : im.Name;
                    if (!mnames.Contains(im.Name) && !mnames.Contains(rawName)) continue;
                    var impl = t.FindImplementationForInterfaceMember(im);
                    if (impl == null) continue;
                    var bound = impl is IMethodSymbol { MethodKind: MethodKind.PropertyGet or MethodKind.PropertySet } acc ? acc.AssociatedSymbol : impl;
                    if (Key(bound) is string ik && added.TryGetValue(ik, out var hit))
                    {
                        if (impl is IMethodSymbol imImpl && (hit.accMode == 2 && imImpl.MethodKind == MethodKind.PropertyGet || hit.accMode == 1 && imImpl.MethodKind == MethodKind.PropertySet))
                            continue;
                        blamed = hit.change;
                        return $"added / changed {hit.change.Display}, which implements interface member {iface.Name}.{im.Name} on {t.Name} (the runtime interface table is fixed until a full compile): needs a full compile";
                    }
                }
        }
        return null;
    }

    // Trong comp: chỗ dùng tên của thành viên mới (ngoài vùng skip) mà gắn với chính thành viên mới (hoặc là một ứng viên khi mơ hồ)
    // -> lý do biên dịch đủ; null: không có
    // Chỉ xét file có thể đổi: hàm mới (overload, thắng extension method) hoặc thành viên che thành viên cùng tên của lớp cha -> mọi file có
    // tên đó; field / property mới không che gì -> chỉ có thể đổi nghĩa tên đứng một mình trong chính kiểu đó / kiểu con (trước đó tên ấy
    // trỏ ra ngoài), nên chỉ file có nhắc tên kiểu chứa nó. Không thu hẹp thì field tên ngắn (x, y) phải phân tích hàng nghìn ".x" của
    // Vector3: ~0,4 s mỗi lần vá trên large project.
    string Rebound(CSharpCompilation comp, Dictionary<string, (Change change, ISymbol symbol, int accMode)> added, Dictionary<SyntaxTree, List<Microsoft.CodeAnalysis.Text.TextSpan>> skipSpans)
    {
        if (OperatorRebound(comp, added, skipSpans) is string op) return op;
        var wide = new HashSet<string>();
        var narrow = new Dictionary<string, HashSet<string>>(); // tên thành viên -> tên kiểu chứa
        bool anyCtor = false;
        foreach (var (_, sym, _) in added.Values)
        {
            if (sym is IMethodSymbol { MethodKind: MethodKind.Constructor } cm)
            {
                anyCtor = true;
                if (cm.ContainingType != null) wide.Add(cm.ContainingType.Name);
            }
            else if (sym is IMethodSymbol || HidesBase(sym)) wide.Add(sym.Name);
            else
            {
                if (!narrow.TryGetValue(sym.Name, out var types)) narrow[sym.Name] = types = new HashSet<string>();
                types.Add(sym.ContainingType.Name);
            }
        }
        foreach (var t in comp.SyntaxTrees)
        {
            var text = Patcher.TreeText(t);
            var names = wide.Where(n => text.Contains(n, StringComparison.Ordinal))
                .Concat(narrow.Where(kv => text.Contains(kv.Key, StringComparison.Ordinal) && kv.Value.Any(ty => text.Contains(ty, StringComparison.Ordinal))).Select(kv => kv.Key))
                .ToHashSet();
            bool checkCtors = anyCtor && (text.Contains("new", StringComparison.Ordinal) || text.Contains("base", StringComparison.Ordinal) || text.Contains("this", StringComparison.Ordinal));
            if (names.Count == 0 && !checkCtors) continue;
            List<Microsoft.CodeAnalysis.Text.TextSpan> skip = null;
            skipSpans?.TryGetValue(t, out skip);
            SemanticModel m = null;
            if (checkCtors)
                foreach (var oc in t.GetRoot().DescendantNodes().Where(n => n is BaseObjectCreationExpressionSyntax or ConstructorInitializerSyntax))
                {
                    if (skip != null && skip.Any(s => s.Contains(oc.Span))) continue;
                    m ??= comp.GetSemanticModel(t);
                    var info = m.GetSymbolInfo(oc);
                    foreach (var s in info.Symbol != null ? new[] { info.Symbol } : info.CandidateSymbols.ToArray())
                    {
                        if (Key(s) is not string k || !added.TryGetValue(k, out var hit)) continue;
                        var line = oc.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
                        var where = Path.IsPathRooted(t.FilePath) ? Paths.Rel(t.FilePath) : t.FilePath;
                        blamed = hit.change;
                        return $"added {hit.change.Display}: {where}({line}) (unedited code) will switch to this new constructor when Unity compiles, " +
                               "but the patch keeps the old call: needs a full compile";
                    }
                }
            if (names.Count == 0) continue;
            foreach (var tok in t.GetRoot().DescendantTokens())
            {
                if (!tok.IsKind(SyntaxKind.IdentifierToken) || !names.Contains(tok.ValueText) || tok.Parent is not SimpleNameSyntax sn) continue;
                if (skip != null && skip.Any(s => s.Contains(tok.Span))) continue;
                m ??= comp.GetSemanticModel(t);
                var info = m.GetSymbolInfo(sn);
                foreach (var s in info.Symbol != null ? new[] { info.Symbol } : info.CandidateSymbols.ToArray())
                {
                    var bound = s is IMethodSymbol { MethodKind: MethodKind.PropertyGet or MethodKind.PropertySet } acc ? acc.AssociatedSymbol : s;
                    if (Key(bound) is not string k || !added.TryGetValue(k, out var hit)) continue;
                    if (hit.accMode == 2 && !MayWriteSite(sn)) continue;
                    if (hit.accMode == 1 && IsSimpleWriteOnlySite(sn)) continue;
                    var line = tok.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
                    var where = Path.IsPathRooted(t.FilePath) ? Paths.Rel(t.FilePath) : t.FilePath;
                    blamed = hit.change;
                    return $"added {hit.change.Display}: {where}({line}) (unedited code) will switch to this new member when Unity compiles, " +
                           "but the patch keeps the old call: needs a full compile";
                }
            }
        }
        return null;
    }

    // operator / chuyển kiểu / indexer mới: chỗ dùng không có tên (a + b, (long)x, x[i], x++), Rebound dò theo tên không thấy. Dò theo ngữ
    // nghĩa mọi biểu thức toán tử / ép kiểu / truy cập phần tử ngoài vùng đã vá: gắn với thành viên mới -> biên dịch đủ (vd. "hp: " + foo
    // đang là string.Concat sẽ gọi operator +(string, Foo) mới; d1 + d2 đang gọi operator của lớp cha sẽ gọi operator mới của lớp con)
    internal static bool IsOperatorLike(ISymbol s) =>
        s is IMethodSymbol { MethodKind: MethodKind.UserDefinedOperator or MethodKind.Conversion } || s is IPropertySymbol { IsIndexer: true };

    string OperatorRebound(CSharpCompilation comp, Dictionary<string, (Change change, ISymbol symbol, int accMode)> added, Dictionary<SyntaxTree, List<Microsoft.CodeAnalysis.Text.TextSpan>> skipSpans)
    {
        if (!added.Values.Any(v => IsOperatorLike(v.symbol))) return null;
        var convNames = added.Values
            .Select(v => v.symbol)
            .OfType<IMethodSymbol>()
            .Where(ms => ms.MethodKind == MethodKind.Conversion)
            .SelectMany(ms => new[] { ms.ContainingType?.Name, ms.ReturnType?.Name, ms.Parameters.FirstOrDefault()?.Type?.Name })
            .Where(n => !string.IsNullOrEmpty(n))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        foreach (var t in comp.SyntaxTrees)
        {
            List<Microsoft.CodeAnalysis.Text.TextSpan> skip = null;
            skipSpans?.TryGetValue(t, out skip);
            SemanticModel m = null;
            string treeTxt = null;
            bool checkImplicit = convNames.Count > 0 && ((treeTxt = Patcher.TreeText(t)) != null) && convNames.Any(cn => treeTxt.Contains(cn, StringComparison.Ordinal));
            foreach (var n in t.GetRoot().DescendantNodes())
            {
                if (skip != null && skip.Any(s => s.Contains(n.Span))) continue;
                if (checkImplicit && n is ExpressionSyntax exprNode)
                {
                    m ??= comp.GetSemanticModel(t);
                    var convSym = m.GetConversion(exprNode).MethodSymbol;
                    if (convSym != null && Key(convSym) is string ck && added.TryGetValue(ck, out var chit))
                    {
                        var line = n.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
                        var where = Path.IsPathRooted(t.FilePath) ? Paths.Rel(t.FilePath) : t.FilePath;
                        var text = n.ToString();
                        if (text.Length > 60) text = text[..57] + "...";
                        blamed = chit.change;
                        return $"added {chit.change.Display}: `{text}` at {where}({line}) (unedited code) will switch to this new implicit/explicit conversion when Unity compiles, " +
                               "but the patch keeps the old code: needs a full compile";
                    }
                }
                if (n is not (BinaryExpressionSyntax or AssignmentExpressionSyntax or PrefixUnaryExpressionSyntax or PostfixUnaryExpressionSyntax
                    or CastExpressionSyntax or ElementAccessExpressionSyntax or ElementBindingExpressionSyntax)) continue;
                if (n is AssignmentExpressionSyntax asg && asg.IsKind(SyntaxKind.SimpleAssignmentExpression)) continue;
                m ??= comp.GetSemanticModel(t);
                var info = m.GetSymbolInfo(n);
                foreach (var s in info.Symbol != null ? new[] { info.Symbol } : info.CandidateSymbols.ToArray())
                {
                    if (Key(s) is not string k || !added.TryGetValue(k, out var hit)) continue;
                    if (hit.accMode == 2 && n is ElementAccessExpressionSyntax ea && !MayWriteSite(ea)) continue;
                    if (hit.accMode == 1 && n is ElementAccessExpressionSyntax eb && IsSimpleWriteOnlySite(eb)) continue;
                    var line = n.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
                    var where = Path.IsPathRooted(t.FilePath) ? Paths.Rel(t.FilePath) : t.FilePath;
                    var text = n.ToString();
                    if (text.Length > 60) text = text[..57] + "...";
                    blamed = hit.change;
                    return $"added {hit.change.Display}: `{text}` at {where}({line}) (unedited code) will switch to this new operator / indexer when Unity compiles, " +
                           "but the patch keeps the old code: needs a full compile";
                }
            }
        }
        return null;
    }

    static bool MayWriteSite(ElementAccessExpressionSyntax ea) =>
        ea.Parent is AssignmentExpressionSyntax a && a.Left == ea
        || ea.Parent is PrefixUnaryExpressionSyntax pu && (pu.IsKind(SyntaxKind.PreIncrementExpression) || pu.IsKind(SyntaxKind.PreDecrementExpression))
        || ea.Parent is PostfixUnaryExpressionSyntax po && (po.IsKind(SyntaxKind.PostIncrementExpression) || po.IsKind(SyntaxKind.PostDecrementExpression))
        || ea.Parent is ArgumentSyntax arg && !arg.RefKindKeyword.IsKind(SyntaxKind.None) && !arg.RefKindKeyword.IsKind(SyntaxKind.InKeyword);

    static bool IsSimpleWriteOnlySite(ElementAccessExpressionSyntax ea) =>
        ea.Parent is AssignmentExpressionSyntax a && a.IsKind(SyntaxKind.SimpleAssignmentExpression) && a.Left == ea;

    internal static bool MayWriteSite(SimpleNameSyntax sn)
    {
        SyntaxNode whole = sn.Parent is MemberAccessExpressionSyntax ma && ma.Name == sn ? ma : sn;
        return whole.Parent is AssignmentExpressionSyntax a && a.Left == whole
               || whole.Parent is PrefixUnaryExpressionSyntax pu && (pu.IsKind(SyntaxKind.PreIncrementExpression) || pu.IsKind(SyntaxKind.PreDecrementExpression))
               || whole.Parent is PostfixUnaryExpressionSyntax po && (po.IsKind(SyntaxKind.PostIncrementExpression) || po.IsKind(SyntaxKind.PostDecrementExpression))
               || whole.Parent is ArgumentSyntax arg && !arg.RefKindKeyword.IsKind(SyntaxKind.None) && !arg.RefKindKeyword.IsKind(SyntaxKind.InKeyword);
    }

    internal static bool IsSimpleWriteOnlySite(SimpleNameSyntax sn)
    {
        SyntaxNode whole = sn.Parent is MemberAccessExpressionSyntax ma && ma.Name == sn ? ma : sn;
        return whole.Parent is AssignmentExpressionSyntax a && a.IsKind(SyntaxKind.SimpleAssignmentExpression) && a.Left == whole;
    }

    // thành viên mới trùng tên một thành viên của lớp cha (che nó): chỗ đang dùng thành viên lớp cha có thể chuyển sang thành viên mới
    static bool HidesBase(ISymbol s)
    {
        for (var b = s.ContainingType?.BaseType; b != null; b = b.BaseType)
            if (b.GetMembers(s.Name).Length > 0) return true;
        return false;
    }

    // nút có thể đổi nghĩa khi bỏ kiểm quyền truy cập: tên (thành viên / kiểu), tạo object, indexer, toán tử tự định nghĩa
    static bool Compared(SyntaxNode n) => n is SimpleNameSyntax or BaseObjectCreationExpressionSyntax or ElementAccessExpressionSyntax
        or BinaryExpressionSyntax or PrefixUnaryExpressionSyntax or PostfixUnaryExpressionSyntax or ConstructorInitializerSyntax;

    // khóa so được giữa hai bản biên dịch: kèm static/instance và kiểu trả về / kiểu thành viên để phát hiện thành viên đổi kiểu trả về hoặc static
    static string Key(ISymbol s)
    {
        switch (s)
        {
            case null:
            case ILocalSymbol or IParameterSymbol or IRangeVariableSymbol or ILabelSymbol or IDiscardSymbol or INamespaceSymbol or IAliasSymbol:
            case IMethodSymbol { MethodKind: MethodKind.LocalFunction or MethodKind.AnonymousFunction or MethodKind.BuiltinOperator }:
                return null;
            case IMethodSymbol m:
            {
                var orig = (m.ReducedFrom ?? m).OriginalDefinition;
                var id = Holder.DocId(orig);
                if (id == null) return null;
                var g = m.IsGenericMethod ? id + "<" + string.Join(",", m.TypeArguments.Select(t => t.ToDisplayString())) + ">" : id;
                return $"{g}:{(orig.IsStatic ? "s" : "i")}:{orig.ReturnType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)}";
            }
            case IPropertySymbol p:
            {
                var orig = p.OriginalDefinition;
                var id = orig.GetDocumentationCommentId();
                return id == null ? null : $"{id}:{(orig.IsStatic ? "s" : "i")}:{orig.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)}";
            }
            case IFieldSymbol f:
            {
                var orig = f.OriginalDefinition;
                var id = orig.GetDocumentationCommentId();
                return id == null ? null : $"{id}:{(orig.IsStatic ? "s" : "i")}:{orig.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)}";
            }
            default:
                return s.OriginalDefinition.GetDocumentationCommentId();
        }
    }
}
