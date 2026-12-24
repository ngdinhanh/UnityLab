// Đổi giá trị const, thành viên enum, giá trị mặc định của tham số (dòng 6 của bảng ngang Hot Reload). Trình biên dịch chép thẳng giá trị
// vào mọi chỗ dùng (kể cả file khác, const khác tính từ nó, case của switch), và chép giá trị mặc định vào mọi chỗ gọi bỏ trống đối số, nên
// IL cũ của các chỗ đó giữ giá trị cũ dù không sửa gì. Ở đây:
//   1. const / thành viên enum đổi giá trị thật: so giá trị trong mã nguồn mới (bản kiểm nhanh) với DLL đang chạy, cả const tính từ const
//      vừa đổi (const B = A * 2); hàm có giá trị mặc định đổi (trực tiếp hoặc qua const);
//   2. mọi hàm / accessor / constructor dùng chúng (cùng assembly) được vá lại (Repatch: tập buộc vá); trong code đã vá, tên const thay bằng
//      giá trị mới, lời gọi bỏ trống đối số điền rõ giá trị mặc định mới (BodyRewriter) — bản vá biên dịch theo DLL cũ nên không tự có;
//   3. chỗ không vá lại được (khởi tạo static đã chạy, attribute, assembly khác dùng tới) -> biên dịch đủ, chỉ rõ chỗ;
//   4. enum: Unity / reflection đọc tên và giá trị từ metadata của DLL (ToString, Enum.GetValues / Parse, đóng hộp rồi in, typeof): có chỗ
//      như vậy thì vá chỗ dùng cũng không đủ (ToString ra số / tên cũ) -> biên dịch đủ, chỉ rõ chỗ. Hot Reload vá chỗ dùng và để chỗ đó chạy sai.
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace HotPatch;

sealed partial class Patcher
{
    // lần vá này: const đổi giá trị (khóa Kiểu::tên -> biểu thức giá trị mới), hàm có giá trị mặc định đổi (khóa hàm)
    readonly Dictionary<string, string> constLits = new();
    readonly HashSet<string> changedDefaults = new();

    internal static string MemberKeyOf(ISymbol s) => s?.ContainingType == null ? null : LambdaIndex.MetaName(s.ContainingType.OriginalDefinition) + "::" + s.Name +
        (s is IMethodSymbol m ? "(" + string.Join(",", m.Parameters.Select(p => p.Type.ToDisplayString())) + ")" : "");

    // -> số chỗ mới thêm vào force
    int ConstSites(AsmInfo asm, List<(SyntaxTree tree, List<Change> changes, string rel)> changesByTree, CSharpCompilation template,
        Dictionary<string, HashSet<TextSpan>> force, PatchResult r, int round = 0)
    {
        if (round > 0) return 0; // lượt 0 đã tính đủ constLits / changedDefaults, gom hết chỗ dùng cùng assembly vào force và kiểm liên assembly + enum
        var all = changesByTree.SelectMany(x => x.changes).ToList();
        bool any = all.Any(c => c.Kind is "const" or "defaults" || c.Kind == "field" && c.Enum);
        if (!any) { constLits.Clear(); changedDefaults.Clear(); return 0; }
        CSharpCompilation real;
        Dictionary<string, SyntaxTree> realTrees;
        lock (checkLock)
        {
            if (!checks.TryGetValue(asm.Name, out var st) || st.Last == null)
                throw new UnsupportedException("changed a const / enum / default parameter value, but the quick check could not run to find where it is used: needs a full compile",
                    Culprit.Of(all.FirstOrDefault(c => c.Kind is "const" or "defaults" || c.Enum)));
            real = st.Last;
            realTrees = TreesByPath(real); // cây của chính bản kiểm Last (như Repatch)
        }
        Culprit Blame(ISymbol s) => all.Where(c => c.Kind is "const" or "defaults" || c.Enum).Select(c => (c, sym: SymbolOf(real, realTrees, c)))
                                       .FirstOrDefault(x => x.sym != null && SymbolEqualityComparer.Default.Equals(x.sym.OriginalDefinition, s.OriginalDefinition)).c is Change ch
                                       ? Culprit.Of(ch) : Culprit.Of(all.FirstOrDefault(c => c.Kind is "const" or "defaults" || c.Enum));
        // 1. const / thành viên enum có giá trị khác DLL (cả const tính từ const khác, ở bất kỳ file nào của assembly)
        constLits.Clear();
        changedDefaults.Clear();
        var changedConsts = new List<IFieldSymbol>();
        var enums = new HashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default);
        foreach (var c in all.Where(c => c.Kind == "field" && c.Enum))
            if (SymbolOf(real, realTrees, c)?.ContainingType is INamedTypeSymbol et) enums.Add(et); // enum thêm thành viên
        foreach (var t in realTrees.Values)
        {
            var text = TreeText(t);
            if (!text.Contains("const ") && !text.Contains("enum ")) continue;
            SemanticModel m = null;
            foreach (var n in t.GetRoot().DescendantNodes(x => x is not (BlockSyntax or ArrowExpressionClauseSyntax)))
            {
                SyntaxNode decl = n switch
                {
                    VariableDeclaratorSyntax { Parent.Parent: FieldDeclarationSyntax fd } when fd.Modifiers.Any(SyntaxKind.ConstKeyword) => n,
                    EnumMemberDeclarationSyntax => n,
                    _ => null,
                };
                if (decl == null) continue;
                m ??= real.GetSemanticModel(t);
                if (m.GetDeclaredSymbol(decl) is not IFieldSymbol s || !s.HasConstantValue) continue;
                var old = DllMember(template, s) as IFieldSymbol;
                if (old == null || !old.HasConstantValue || Equals(old.ConstantValue, s.ConstantValue)) continue;
                if (Holder.ConstLiteral(s.Type, s.ConstantValue) is not string lit) throw new UnsupportedException($"const {s.Name}: cannot write its new value as C#: needs a full compile", Blame(s));
                constLits[MemberKeyOf(s)] = lit;
                changedConsts.Add(s);
                if (s.ContainingType.TypeKind == TypeKind.Enum) enums.Add(s.ContainingType);
            }
        }
        // 2. hàm / constructor có giá trị mặc định khác DLL (đổi trực tiếp, hoặc tính từ const vừa đổi)
        var names = new HashSet<string>(changedConsts.Select(c => c.Name));
        foreach (var t in realTrees.Values)
        {
            var text = TreeText(t);
            if (!all.Any(c => c.Kind == "defaults" && string.Equals(c.Decl.SyntaxTree.FilePath, t.FilePath, StringComparison.OrdinalIgnoreCase)) && !names.Any(n => text.Contains(n, StringComparison.Ordinal))) continue;
            SemanticModel m = null;
            foreach (var p in t.GetRoot().DescendantNodes().OfType<ParameterSyntax>().Where(p => p.Default != null))
            {
                m ??= real.GetSemanticModel(t);
                if (m.GetDeclaredSymbol(p) is not IParameterSymbol ps || ps.ContainingSymbol is not IMethodSymbol owner || owner.MethodKind is MethodKind.AnonymousFunction or MethodKind.LocalFunction) continue;
                if (DllMember(template, owner) is not IMethodSymbol om || ps.Ordinal >= om.Parameters.Length) continue;
                var op = om.Parameters[ps.Ordinal];
                if (op.HasExplicitDefaultValue && ps.HasExplicitDefaultValue && Equals(op.ExplicitDefaultValue, ps.ExplicitDefaultValue)) continue;
                changedDefaults.Add(MemberKeyOf(owner));
            }
        }
        if (constLits.Count == 0 && changedDefaults.Count == 0 && enums.Count == 0) return 0;
        int more = 0;
        if (constLits.Count > 0 || changedDefaults.Count > 0)
        {
        // 3. chỗ dùng: tên const đổi / lời gọi bỏ trống đối số của hàm đổi giá trị mặc định -> hàm chứa nó vá lại
        var patchedSpans = new Dictionary<SyntaxTree, List<TextSpan>>();
        foreach (var (tree, changes, _) in changesByTree)
            if (realTrees.TryGetValue(tree.FilePath, out var rt) && rt.GetText().ContentEquals(tree.GetText()))
                patchedSpans[rt] = changes.Where(c => c.EmitsBody).SelectMany(c => c.Kind == "field" ? new[] { c.Decl } : c.ScopeNodes)
                    .Where(n => n != null).Select(n => n.Span).ToList();
        var defaultNames = new HashSet<string>(changedDefaults.Select(k => k[(k.IndexOf("::") + 2)..k.IndexOf('(')]));
        var methodNames = defaultNames.Select(n => n == ".ctor" ? null : n).Where(n => n != null).ToHashSet();
        bool ctorDefaults = defaultNames.Contains(".ctor");
        static bool MayMatchDefaultCall(SyntaxNode node, bool ctorDefaults, HashSet<string> methodNames) => node switch
        {
            BaseObjectCreationExpressionSyntax or ConstructorInitializerSyntax => ctorDefaults,
            ElementAccessExpressionSyntax => methodNames.Contains("this[]") || methodNames.Contains("get_Item") || methodNames.Contains("set_Item"),
            InvocationExpressionSyntax inv => inv.Expression switch
            {
                IdentifierNameSyntax id => methodNames.Contains(id.Identifier.ValueText),
                GenericNameSyntax gn => methodNames.Contains(gn.Identifier.ValueText),
                MemberAccessExpressionSyntax ma => methodNames.Contains(ma.Name.Identifier.ValueText),
                MemberBindingExpressionSyntax mb => methodNames.Contains(mb.Name.Identifier.ValueText),
                _ => methodNames.Count > 0,
            },
            _ => false,
        };
        foreach (var t in realTrees.Values)
        {
            var text = TreeText(t);
            if (!names.Any(n => text.Contains(n, StringComparison.Ordinal)) && !methodNames.Any(n => text.Contains(n, StringComparison.Ordinal)) && !ctorDefaults) continue;
            patchedSpans.TryGetValue(t, out var skip);
            SemanticModel m = null;
            foreach (var node in t.GetRoot().DescendantNodes())
            {
                ISymbol hit = null;
                if (node is SimpleNameSyntax sn && names.Contains(sn.Identifier.ValueText))
                {
                    m ??= real.GetSemanticModel(t);
                    if (m.GetSymbolInfo(sn).Symbol is IFieldSymbol fs && constLits.ContainsKey(MemberKeyOf(fs.OriginalDefinition)) && !InNameof(sn)) hit = fs;
                }
                else if (MayMatchDefaultCall(node, ctorDefaults, methodNames))
                {
                    m ??= real.GetSemanticModel(t);
                    var args = m.GetOperation(node) switch
                    {
                        Microsoft.CodeAnalysis.Operations.IInvocationOperation i => i.Arguments,
                        Microsoft.CodeAnalysis.Operations.IObjectCreationOperation o => o.Arguments,
                        Microsoft.CodeAnalysis.Operations.IPropertyReferenceOperation pr => pr.Arguments,
                        _ => default,
                    };
                    if (!args.IsDefaultOrEmpty && args.Any(a => a.ArgumentKind == Microsoft.CodeAnalysis.Operations.ArgumentKind.DefaultValue && a.Parameter?.ContainingSymbol is IMethodSymbol pm
                                                               && changedDefaults.Contains(MemberKeyOf(pm.OriginalDefinition))))
                        hit = (args.First(a => a.Parameter != null).Parameter.ContainingSymbol);
                }
                if (hit == null) continue;
                if (skip != null && skip.Any(sp => sp.Contains(node.Span))) continue;
                var member = Enclosing(node);
                if (member == null)
                {
                    // const tính từ const đổi / giá trị mặc định tính từ const: chính chúng đã nằm trong danh sách đổi
                    if (node.Ancestors().Any(a => a is VariableDeclaratorSyntax { Parent.Parent: FieldDeclarationSyntax fd } && fd.Modifiers.Any(SyntaxKind.ConstKeyword)
                                                  || a is EnumMemberDeclarationSyntax || a is ParameterSyntax)) continue;
                    var where = Path.IsPathRooted(t.FilePath) ? Paths.Rel(t.FilePath) : t.FilePath;
                    int line = node.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
                    string what = node.Ancestors().Any(a => a is AttributeSyntax) ? "an attribute argument (read through reflection)"
                        : node.Ancestors().Any(a => a is FieldDeclarationSyntax fd && fd.Modifiers.Any(SyntaxKind.FixedKeyword)) ? "a fixed-size buffer declaration (fixed ...[...])"
                        : "a static initializer / static constructor (it already ran)";
                    throw new UnsupportedException($"changed {hit.Name}, and {where}({line}) uses it in {what}: needs a full compile", Blame(hit));
                }
                if (!force.TryGetValue(t.FilePath, out var set)) force[t.FilePath] = set = new HashSet<TextSpan>();
                if (set.Add(member.Span)) more++;
            }
        }
        // 4. assembly khác dùng tới (giá trị chép vào IL của chúng): biên dịch đủ
        // const / thành viên enum ở assembly khác chỉ viết được dạng Kiểu.Tên (hoặc Tên trơn khi có using static / lớp con kế thừa kiểu đó);
        // hàm / constructor có giá trị mặc định đổi: tên hàm / new Kiểu / : base( với Kiểu.
        string Esc(string x) => System.Text.RegularExpressions.Regex.Escape(x);
        const System.Text.RegularExpressions.RegexOptions rxOpts = System.Text.RegularExpressions.RegexOptions.None;
        var typeCtxRx = new Dictionary<string, System.Text.RegularExpressions.Regex>(StringComparer.Ordinal);
        System.Text.RegularExpressions.Regex TypeCtx(string ty)
        {
            if (ty == null) return null;
            if (!typeCtxRx.TryGetValue(ty, out var rx))
                typeCtxRx[ty] = rx = new System.Text.RegularExpressions.Regex(@"using\s+static\s[^;]*\b" + Esc(ty) + @"\s*;|using\s+\w+\s*=\s*[\w.]*\b" + Esc(ty) + @"\s*;|:\s*[\w.]*\b" + Esc(ty) + @"\b", rxOpts);
            return rx;
        }
        var ctorTypes = changedDefaults.Where(k => k.Contains("::.ctor(", StringComparison.Ordinal))
            .Select(k => { var owner = k[..k.IndexOf("::", StringComparison.Ordinal)]; int sep = Math.Max(owner.LastIndexOf('.'), owner.LastIndexOf('+')); var shortName = sep >= 0 ? owner[(sep + 1)..] : owner; int tick = shortName.IndexOf('`'); return tick >= 0 ? shortName[..tick] : shortName; })
            .Distinct(StringComparer.Ordinal).ToList();
        var indexerTypes = changedDefaults.Where(k => k.Contains("::this[", StringComparison.Ordinal) || k.Contains("::get_Item(", StringComparison.Ordinal) || k.Contains("::set_Item(", StringComparison.Ordinal))
            .Select(k => { var owner = k[..k.IndexOf("::", StringComparison.Ordinal)]; int sep = Math.Max(owner.LastIndexOf('.'), owner.LastIndexOf('+')); var shortName = sep >= 0 ? owner[(sep + 1)..] : owner; int tick = shortName.IndexOf('`'); return tick >= 0 ? shortName[..tick] : shortName; })
            .Distinct(StringComparer.Ordinal).ToList();
        var patterns = changedConsts.Select(c => (c.Name, qualified: new System.Text.RegularExpressions.Regex(@"\b" + Esc(c.ContainingType.Name) + @"\s*\.\s*" + Esc(c.Name) + @"\b", rxOpts),
                                                  bare: new System.Text.RegularExpressions.Regex(@"\b" + Esc(c.Name) + @"\b", rxOpts), ctxRx: TypeCtx(c.ContainingType.Name)))
            .Concat(methodNames.Select(m => (Name: m, qualified: new System.Text.RegularExpressions.Regex(@"\b" + Esc(m) + @"\b", rxOpts), bare: (System.Text.RegularExpressions.Regex)null, ctxRx: (System.Text.RegularExpressions.Regex)null)))
            .Concat(ctorTypes.Select(ct => (Name: ct + " constructor", qualified: new System.Text.RegularExpressions.Regex(@"\bnew\s+(?:[\w.]+\.)?" + Esc(ct) + @"\s*[<(]", rxOpts),
                                            bare: new System.Text.RegularExpressions.Regex(@":\s*base\s*\(|\bnew\s*\(", rxOpts), ctxRx: new System.Text.RegularExpressions.Regex(@"\b" + Esc(ct) + @"\b", rxOpts))))
            .Concat(indexerTypes.Select(it => (Name: it + " indexer", qualified: new System.Text.RegularExpressions.Regex(@"[^\w\s]\s*\[", rxOpts),
                                               bare: new System.Text.RegularExpressions.Regex(@"\[", rxOpts), ctxRx: new System.Text.RegularExpressions.Regex(@"\b" + Esc(it) + @"\b", rxOpts))))
            .ToList();
        foreach (var other in ctx.Assemblies.Where(a => a != asm && Editable(a) && a.References.Any(x => string.Equals(x, asm.Output, StringComparison.OrdinalIgnoreCase))))
            foreach (var src in other.Sources)
            {
                if (!File.Exists(src)) continue;
                var text = Shared.ReadAllText(src);
                var n = patterns.FirstOrDefault(p => p.bare != null ? (p.qualified.IsMatch(text) && (p.ctxRx == null || p.bare == null || p.ctxRx.IsMatch(text)) || p.bare.IsMatch(text) && p.ctxRx.IsMatch(text)) : p.qualified.IsMatch(text)).Name;
                if (n == null) continue;
                var sym = (ISymbol)changedConsts.FirstOrDefault(c => c.Name == n);
                throw new UnsupportedException($"changed {n}, and {Paths.Rel(src)} in another assembly ({other.Name}) may use it (its compiled code keeps the old value): needs a full compile",
                    sym != null ? Blame(sym) : Culprit.Of(all.FirstOrDefault(c => c.Kind is "defaults")));
            }
        }
        // 5. enum đổi giá trị / thêm thành viên: chỗ đọc tên / giá trị qua metadata (ToString, Enum.*, đóng hộp, typeof) chạy theo DLL cũ
        foreach (var e in enums)
            if (EnumObserved(real, realTrees, e) is string where)
                throw new UnsupportedException($"changed enum {e.Name}, and {where} reads its names / values at run time (ToString, Enum.GetValues / Parse, boxing, typeof): " +
                                               "until a full compile Unity still sees the old enum there: needs a full compile", Blame(e.GetMembers().OfType<IFieldSymbol>().FirstOrDefault(x => constLits.ContainsKey(MemberKeyOf(x))) ?? (ISymbol)e));
        if (more > 0 || r.Notes == null || !r.Notes.Any(x => x.StartsWith("changed const", StringComparison.Ordinal)))
        {
            var shown = changedConsts.Select(c => c.ContainingType.Name + "." + c.Name).Concat(changedDefaults.Select(k => "default values of " + k[(k.LastIndexOf('.', k.IndexOf("::")) + 1)..])).ToList();
            if (shown.Count > 0)
                (r.Notes ??= new()).Add($"changed const / enum / default values ({string.Join(", ", shown.Take(6))}{(shown.Count > 6 ? ", ..." : "")}): the methods that use them were re-patched with the new values");
        }
        return more;
    }

    static bool InNameof(SyntaxNode n) => n.Ancestors().OfType<InvocationExpressionSyntax>().Any(i => i.Expression is IdentifierNameSyntax { Identifier.ValueText: "nameof" });

    // symbol (trong bản kiểm nhanh) của khai báo mà thay đổi c chỉ tới
    static ISymbol SymbolOf(CSharpCompilation real, Dictionary<string, SyntaxTree> realTrees, Change c)
    {
        if (c.Decl == null || !realTrees.TryGetValue(c.Decl.SyntaxTree.FilePath, out var rt)) return null;
        var node = rt.GetRoot().FindNode(c.Decl.Span, getInnermostNodeForTie: true)?.AncestorsAndSelf().FirstOrDefault(n => n.Span == c.Decl.Span && n.RawKind == c.Decl.RawKind);
        return node == null ? null : real.GetSemanticModel(rt).GetDeclaredSymbol(node);
    }

    // thành viên cùng tên / chữ ký trong DLL đang chạy (template: biên dịch theo DLL)
    static ISymbol DllMember(CSharpCompilation template, ISymbol s)
    {
        var t = template.GetTypeByMetadataName(LambdaIndex.MetaName(s.ContainingType.OriginalDefinition));
        if (t == null || t.Locations.Any(l => l.IsInSource)) return null;
        string Sig(ITypeSymbol x) => x.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        return t.GetMembers(s.Name).FirstOrDefault(x => s is not IMethodSymbol m || x is IMethodSymbol o && o.Parameters.Length == m.Parameters.Length && o.Arity == m.Arity
            && o.Parameters.Zip(m.Parameters).All(p => p.First.RefKind == p.Second.RefKind && Sig(p.First.Type) == Sig(p.Second.Type)));
    }

    // chỗ đọc tên / giá trị enum qua metadata: ToString, ?.ToString, nội suy chuỗi $"s={e}", đóng hộp (sang object / Enum / interface), typeof, Enum.*
    static bool IsEnumOrNullable(ITypeSymbol t, INamedTypeSymbol e) =>
        t != null && (SymbolEqualityComparer.Default.Equals(t, e)
            || (t is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nt && nt.TypeArguments.Length == 1 && SymbolEqualityComparer.Default.Equals(nt.TypeArguments[0], e)));

    static string EnumObserved(CSharpCompilation real, Dictionary<string, SyntaxTree> realTrees, INamedTypeSymbol e)
    {
        foreach (var t in realTrees.Values)
        {
            if (!TreeText(t).Contains(e.Name, StringComparison.Ordinal)) continue;
            var m = real.GetSemanticModel(t);
            foreach (var node in t.GetRoot().DescendantNodes())
            {
                bool bad = false;
                switch (node)
                {
                    case TypeOfExpressionSyntax to when SymbolEqualityComparer.Default.Equals(m.GetTypeInfo(to.Type).Type, e):
                        bad = true;
                        break;
                    case InterpolationSyntax interp when IsEnumOrNullable(m.GetTypeInfo(interp.Expression).Type, e):
                        bad = true;
                        break;
                    case InvocationExpressionSyntax inv when m.GetSymbolInfo(inv).Symbol is IMethodSymbol im:
                        if (im.ContainingType?.SpecialType == SpecialType.System_Enum && (im.TypeArguments.Any(a => SymbolEqualityComparer.Default.Equals(a, e)) || im.IsStatic && inv.ToString().Contains(e.Name)))
                            bad = true;
                        if (im.Name == "ToString" && inv.Expression is MemberAccessExpressionSyntax ma && IsEnumOrNullable(m.GetTypeInfo(ma.Expression).Type, e))
                            bad = true;
                        if (im.Name == "ToString" && inv.Expression is MemberBindingExpressionSyntax
                            && inv.Ancestors().OfType<ConditionalAccessExpressionSyntax>().FirstOrDefault(ca => ca.WhenNotNull.Span.Contains(inv.Span)) is { } caNode
                            && IsEnumOrNullable(m.GetTypeInfo(caNode.Expression).Type, e))
                            bad = true;
                        break;
                    case ExpressionSyntax ex when node.Parent is not (MemberAccessExpressionSyntax or ConditionalAccessExpressionSyntax):
                    {
                        var ti = m.GetTypeInfo(ex);
                        if (IsEnumOrNullable(ti.Type, e) && ti.ConvertedType != null && !IsEnumOrNullable(ti.ConvertedType, e) && ti.ConvertedType.IsReferenceType)
                            bad = true;
                        break;
                    }
                }
                if (bad)
                    return $"{(Path.IsPathRooted(t.FilePath) ? Paths.Rel(t.FilePath) : t.FilePath)}({node.GetLocation().GetLineSpan().StartLinePosition.Line + 1})";
            }
        }
        return null;
    }
}
