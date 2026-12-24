// Thêm hàm / property override MỚI vào class (D : B, B có virtual M hoặc virtual P { get; set; }): bảng hàm ảo (vtable) của kiểu đã nạp
// không đổi được lúc chạy, nên ô của D vẫn trỏ vào mã của hàm gần nhất mà D ghi đè (T.M: B.M, hoặc override của lớp giữa). Vá T.M thành hàm ĐIỀU PHỐI:
//     if (@this is D d) return <D.M thay thế>(d, ...);   // lớp sâu trước khi nhiều override mới cùng đích
//     return <thân T.M>(@this, ...);
// Hỗ trợ cả override LIÊN ASSEMBLY giữa hai editable assembly (BaseAsm + DerivedAsm): BaseAsm điều phối qua delegate liên kết 1 lần sang
// lớp trợ giúp __LabCrossOv* trong bản vá của DerivedAsm (không tạo vòng tham chiếu giữa 2 assembly), còn base.M() / base.P trong DerivedAsm
// gọi thẳng thân gốc của BaseAsm qua depPatchRefs + BaseDirectById.
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace HotPatch;

sealed class CrossOverrideSlot
{
    public string BaseAsm;
    public string BaseFile;
    public TextSpan BaseSpan;
    public string BaseKind;         // "method" | "get" | "set"
    public string BaseDocId;
    public string DerivedAsm;
    public string CrossTypeName;
    public IMethodSymbol BaseMethodSym;
    public readonly List<(string file, TextSpan span, string typeName, int depth)> DerivedEntries = new();
}

sealed partial class Patcher
{
    static SyntaxNode BaseOverrideSyntax(IMethodSymbol m)
    {
        var syn = m?.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax();
        return syn switch
        {
            MethodDeclarationSyntax md when md.Body != null || md.ExpressionBody != null => md,
            AccessorDeclarationSyntax ad when ad.Body != null || ad.ExpressionBody != null => ad,
            PropertyDeclarationSyntax pd when pd.ExpressionBody != null => pd,
            ArrowExpressionClauseSyntax aec when aec.Parent is PropertyDeclarationSyntax pd => pd,
            _ => null,
        };
    }

    static bool IsCrossOverrideKey(List<CrossOverrideSlot> slots, string asmName, SyntaxNode decl)
    {
        if (slots == null || slots.Count == 0 || decl == null) return false;
        string fp = decl.SyntaxTree?.FilePath;
        if (string.IsNullOrEmpty(fp)) return false;
        foreach (var s in slots)
        {
            if (!string.Equals(s.DerivedAsm, asmName, StringComparison.OrdinalIgnoreCase)) continue;
            foreach (var e in s.DerivedEntries)
                if (e.span == decl.Span && string.Equals(e.file, fp, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    // Quét nhanh các override mới liên assembly TRƯỚC vòng OrderByDeps để buộc BaseAsm vá hàm gốc thành hàm điều phối trước khi DerivedAsm vá.
    List<CrossOverrideSlot> CollectCrossOverrides(
        List<(AsmInfo asm, AsmBaseline b, List<string> files)> changedByAsm,
        Dictionary<string, CSharpCompilation> builtReal,
        Dictionary<string, Dictionary<string, HashSet<TextSpan>>> crossForce,
        SourceScan scan)
    {
        var result = new List<CrossOverrideSlot>();
        if (builtReal == null || builtReal.Count == 0 || ctx == null || !ctx.CrossAsm) return result;
        var editableByName = ctx.Assemblies.Where(Editable).ToDictionary(a => a.Name, StringComparer.OrdinalIgnoreCase);
        var byKey = new Dictionary<(string baseAsm, string baseFile, int start, int len, string derivedAsm), CrossOverrideSlot>();
        int idx = 0;

        foreach (var (derivedAsm, b, files) in changedByAsm)
        {
            if (!builtReal.TryGetValue(derivedAsm.Output, out var derivedComp)) continue;
            var parse = ParseOptions(derivedAsm);
            var treeByPath = derivedComp.SyntaxTrees.ToDictionary(t => t.FilePath, StringComparer.OrdinalIgnoreCase);
            var addedInAsm = new List<(Change c, SyntaxTree realTree, IMethodSymbol sym)>();
            var addedSpanKeys = new HashSet<(string file, int start, int len)>();

            foreach (var f in files)
            {
                string curTxt = TextOf(f);
                if (!curTxt.Contains("override", StringComparison.Ordinal)) continue;
                if (!treeByPath.TryGetValue(f, out var realTree)) continue;
                string baseTxt = b.Files.TryGetValue(f, out var st) ? Baselines.TextOf(st, f, out _) ?? curTxt : curTxt;
                if (baseTxt == curTxt) continue;
                var oldTree = CSharpSyntaxTree.ParseText(Microsoft.CodeAnalysis.Text.SourceText.From(baseTxt, System.Text.Encoding.UTF8), parse, f);
                List<Change> diff;
                try { diff = SyntaxDiff.Diff(oldTree.GetRoot(), realTree.GetRoot()); }
                catch (Exception ex) { Log.Swallow("Override.Diff", ex); continue; }
                var sm = derivedComp.GetSemanticModel(realTree);
                foreach (var c in diff.Where(x => x.Override && x.Added))
                {
                    var sym = Holder.PreResolveSym(sm, c);
                    if (sym == null) continue;
                    addedInAsm.Add((c, realTree, sym));
                    addedSpanKeys.Add((f.ToLowerInvariant(), c.Decl.Span.Start, c.Decl.Span.Length));
                }
            }
            if (addedInAsm.Count == 0) continue;

            foreach (var (c, realTree, sym) in addedInAsm)
            {
                var ov = sym.OverriddenMethod;
                while (ov != null && ov.DeclaringSyntaxReferences.Any(r =>
                {
                    var s = r.GetSyntax();
                    return s?.SyntaxTree != null && addedSpanKeys.Contains((s.SyntaxTree.FilePath.ToLowerInvariant(), s.Span.Start, s.Span.Length));
                }))
                    ov = ov.OverriddenMethod;
                if (ov == null) continue;
                string baseAsmName = ov.ContainingAssembly?.Name;
                if (string.IsNullOrEmpty(baseAsmName) || string.Equals(baseAsmName, derivedAsm.Name, StringComparison.OrdinalIgnoreCase)) continue;
                if (!editableByName.TryGetValue(baseAsmName, out var baseAsm)) continue;
                if (!builtReal.TryGetValue(baseAsm.Output, out var baseComp))
                {
                    lock (checkLock)
                        baseComp = BuildDep(baseAsm, builtReal, scan);
                    if (baseComp != null && !string.IsNullOrEmpty(baseAsm.Output))
                        builtReal[baseAsm.Output] = baseComp;
                }
                if (baseComp == null) continue;
                if (ov.IsAbstract || ov.IsGenericMethod || ov.ContainingType.IsGenericType || ov.ReturnsByRef || ov.ReturnsByRefReadonly) continue;
                if (Holder.HiddenType(ov.ContainingType) || (!ov.ReturnsVoid && Holder.HiddenType(ov.ReturnType)) || ov.Parameters.Any(p => Holder.HiddenType(p.Type))) continue;
                var docId = ov.OriginalDefinition.GetDocumentationCommentId();
                var rs = docId == null ? null : DocumentationCommentId.GetFirstSymbolForDeclarationId(docId, baseComp) as IMethodSymbol;
                if (rs == null) continue;
                var baseDecl = BaseOverrideSyntax(rs);
                if (baseDecl == null) continue;

                string baseFile = baseDecl.SyntaxTree.FilePath;
                var baseSpan = baseDecl.Span;
                if (!crossForce.TryGetValue(baseAsm.Name, out var bfMap)) crossForce[baseAsm.Name] = bfMap = new Dictionary<string, HashSet<TextSpan>>(StringComparer.OrdinalIgnoreCase);
                if (!bfMap.TryGetValue(baseFile, out var spanSet)) bfMap[baseFile] = spanSet = new HashSet<TextSpan>();
                spanSet.Add(baseSpan);

                var slotKey = (baseAsm.Name.ToLowerInvariant(), baseFile.ToLowerInvariant(), baseSpan.Start, baseSpan.Length, derivedAsm.Name.ToLowerInvariant());
                if (!byKey.TryGetValue(slotKey, out var slot))
                {
                    slot = new CrossOverrideSlot
                    {
                        BaseAsm = baseAsm.Name,
                        BaseFile = baseFile,
                        BaseSpan = baseSpan,
                        BaseKind = c.Kind,
                        BaseDocId = Holder.DocId(rs),
                        DerivedAsm = derivedAsm.Name,
                        CrossTypeName = $"__LabCrossOv{NextGen()}_{idx++}",
                        BaseMethodSym = rs,
                    };
                    byKey[slotKey] = slot;
                    result.Add(slot);
                }
                int depth = 0;
                for (var t = sym.ContainingType; t != null; t = t.BaseType) depth++;
                slot.DerivedEntries.Add((realTree.FilePath, c.Decl.Span, c.TypeName, depth));
            }
        }
        return result;
    }

    // vòng so cú pháp: buộc vá hàm gốc mà mỗi override mới ghi đè -> số chỗ mới thêm vào force
    int OverrideTargets(AsmInfo asm, List<(SyntaxTree tree, List<Change> changes, string rel)> changesByTree, CSharpCompilation self,
        Dictionary<string, HashSet<TextSpan>> force, List<CrossOverrideSlot> crossOverrides = null)
    {
        var overrides = changesByTree.SelectMany(x => x.changes).Where(c => c.Override && !IsCrossOverrideKey(crossOverrides, asm.Name, c.Decl)).ToList();
        if (overrides.Count == 0) return 0;
        var addedDecls = overrides.Select(c => c.Decl).ToHashSet();
        int more = 0;
        foreach (var c in overrides)
        try
        {
            var (file, span, _) = OverrideTarget(asm, c, self, addedDecls);
            if (!force.TryGetValue(file, out var set)) force[file] = set = new HashSet<TextSpan>();
            if (set.Add(span)) more++;
        }
        catch (UnsupportedException e) when (e.Culprit == null) { e.Culprit = Culprit.Of(c); throw; }
        return more;
    }

    // sau vòng so: khai báo hàm gốc (cây mới) -> các override mới điều phối tới nó, lớp sâu trước
    Dictionary<SyntaxNode, List<Change>> OverrideDispatch(AsmInfo asm, List<(SyntaxTree tree, List<Change> changes, string rel)> changesByTree, CSharpCompilation self,
        List<CrossOverrideSlot> crossOverrides = null, Dictionary<SyntaxNode, List<CrossOverrideSlot>> crossBaseDispatch = null)
    {
        var result = new Dictionary<SyntaxNode, List<Change>>();
        var all = changesByTree.SelectMany(x => x.changes).ToList();
        var overrides = all.Where(c => c.Override && !IsCrossOverrideKey(crossOverrides, asm.Name, c.Decl)).ToList();
        var addedDecls = overrides.Select(c => c.Decl).ToHashSet();
        var depth = new Dictionary<Change, int>();
        foreach (var c in overrides)
        try
        {
            var (file, span, ov) = OverrideTarget(asm, c, self, addedDecls);
            var target = all.FirstOrDefault(x => !x.Added && x.Kind == c.Kind && x.Decl.Span == span
                                                 && string.Equals(x.Decl.SyntaxTree.FilePath, file, StringComparison.OrdinalIgnoreCase))
                ?? throw new UnsupportedException($"added override {c.Display}: could not patch {ov.ContainingType.Name}.{ov.Name} to dispatch to it: needs a full compile");
            if (!result.TryGetValue(target.Decl, out var list)) result[target.Decl] = list = new List<Change>();
            list.Add(c);
            int d = 0;
            for (var t = Holder.PreResolveSym(self.GetSemanticModel(c.Decl.SyntaxTree), c)?.ContainingType; t != null; t = t.BaseType) d++;
            depth[c] = d;
        }
        catch (UnsupportedException e) when (e.Culprit == null) { e.Culprit = Culprit.Of(c); throw; }
        foreach (var list in result.Values) list.Sort((a, b) => depth[b] - depth[a]);

        if (crossOverrides != null && crossBaseDispatch != null)
        {
            foreach (var slot in crossOverrides)
            {
                if (!string.Equals(slot.BaseAsm, asm.Name, StringComparison.OrdinalIgnoreCase)) continue;
                var target = all.FirstOrDefault(x => !x.Added && x.Kind == slot.BaseKind && x.Decl.Span == slot.BaseSpan
                                                     && string.Equals(x.Decl.SyntaxTree.FilePath, slot.BaseFile, StringComparison.OrdinalIgnoreCase));
                if (target == null) continue;
                if (!result.ContainsKey(target.Decl)) result[target.Decl] = new List<Change>();
                if (!crossBaseDispatch.TryGetValue(target.Decl, out var clist)) crossBaseDispatch[target.Decl] = clist = new List<CrossOverrideSlot>();
                clist.Add(slot);
            }
            foreach (var list in crossBaseDispatch.Values)
                list.Sort((a, b) => (b.DerivedEntries.Count > 0 ? b.DerivedEntries.Max(e => e.depth) : 0) - (a.DerivedEntries.Count > 0 ? a.DerivedEntries.Max(e => e.depth) : 0));
        }
        return result;
    }

    // hàm / property accessor có sẵn gần nhất mà override mới c ghi đè: (file, span khai báo trong mã nguồn hiện tại, symbol)
    (string file, TextSpan span, IMethodSymbol ov) OverrideTarget(AsmInfo asm, Change c, CSharpCompilation self, HashSet<SyntaxNode> addedOverrides)
    {
        var sym = Holder.PreResolveSym(self.GetSemanticModel(c.Decl.SyntaxTree), c);
        var ov = sym?.OverriddenMethod ?? throw new UnsupportedException($"added override {c.Display}: could not find the member it overrides: needs a full compile");
        // chuỗi override cùng thêm mới (D : I : B, cả I.M lẫn D.M mới): lên tiếp tới hàm có sẵn
        while (ov.DeclaringSyntaxReferences.Any(r => addedOverrides.Contains(r.GetSyntax())))
            ov = ov.OverriddenMethod ?? throw new UnsupportedException($"added override {c.Display}: could not find the member it overrides: needs a full compile");
        string what = $"added override {c.Display}: {ov.ContainingType.ToDisplayString()}.{ov.Name}";
        if (ov.IsAbstract) throw new UnsupportedException($"{what} is abstract (no code to dispatch from): needs a full compile");
        if (ov.IsGenericMethod || ov.ContainingType.IsGenericType) throw new UnsupportedException($"{what} is generic: needs a full compile");
        if (ov.ReturnsByRef || ov.ReturnsByRefReadonly) throw new UnsupportedException($"{what} returns by ref: needs a full compile");
        // mã nguồn của hàm gốc: file đang vá (self có cây) hoặc file chưa sửa (bản kiểm nhanh có mọi file của assembly)
        if (BaseOverrideSyntax(ov) is SyntaxNode localSyn && self.ContainsSyntaxTree(localSyn.SyntaxTree))
            return (localSyn.SyntaxTree.FilePath, localSyn.Span, ov);
        if (ov.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() is SyntaxNode rawLocal && self.ContainsSyntaxTree(rawLocal.SyntaxTree))
            throw new UnsupportedException($"{what} has no body: needs a full compile");
        CSharpCompilation real;
        lock (checkLock)
        {
            if (!checks.TryGetValue(asm.Name, out var st) || st.Last == null)
                throw new UnsupportedException($"{what}: the quick check could not run to find its source: needs a full compile");
            real = st.Last;
        }
        var id = ov.OriginalDefinition.GetDocumentationCommentId();
        var rs = id == null ? null : DocumentationCommentId.GetFirstSymbolForDeclarationId(id, real) as IMethodSymbol;
        if (rs == null || !SymbolEqualityComparer.Default.Equals(rs.ContainingAssembly, real.Assembly))
            throw new UnsupportedException($"{what} is in another assembly (no source to dispatch from): needs a full compile");
        var rd = BaseOverrideSyntax(rs) ?? throw new UnsupportedException($"{what} has no body: needs a full compile");
        return (rd.SyntaxTree.FilePath, rd.Span, ov);
    }
}
