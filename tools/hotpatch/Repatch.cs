// Vá lại hàm CHƯA sửa mà chỗ gọi trong đó sẽ đổi nghĩa khi Unity biên dịch thật, thay vì biên dịch đủ:
//   - gắn vào thành viên vừa bị xóa / đổi chữ ký (của kiểu đó hoặc kiểu cha): IL cũ của nó vẫn gọi thẳng thành viên cũ;
//   - sẽ gắn sang thành viên MỚI (overload mới khớp hơn, che thành viên lớp cha...): IL cũ vẫn gọi chỗ cũ.
// Hàm chứa chỗ đó được biên dịch lại từ mã nguồn hiện tại (chưa đổi so với bản Unity đã biên dịch) nên gắn đúng như lần biên dịch thật.
// Dò theo ngữ nghĩa trên bản kiểm nhanh (mọi file của assembly, mã nguồn hiện tại). Chỉ trong cùng assembly; chỗ ở assembly khác, trong khởi tạo
// static / attribute / auto-property, hay gọi theo tên (chuỗi) thì bước kiểm cuối (RemovedMethods, AddedMemberRebinds) báo -> biên dịch đủ.
// Hàm vá lại đi qua đúng các cổng như hàm đã sửa (SyntaxDiff: generic, partial, interface...; Patcher: Burst, inline ở Release...).
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace HotPatch;

sealed partial class Patcher
{
    // -> số chỗ mới thêm vào force (0: không còn gì phải vá lại)
    int RepatchSites(AsmInfo asm, AsmBaseline b, List<string> editedFiles, List<string> partialNewFiles, CSharpParseOptions parse,
        List<(Change change, SyntaxTree newTree)> removed, List<(SyntaxTree tree, List<Change> changes, string rel)> changesByTree,
        CSharpCompilation self, Dictionary<string, HashSet<TextSpan>> force,
        Dictionary<string, SyntaxTree> sharedOldTrees, ref CSharpCompilation sharedOldComp)
    {
        bool anyAdded = changesByTree.Any(x => x.changes.Any(c => c.Added && !c.Override));
        bool anyParamRenamed = changesByTree.Any(x => x.changes.Any(c => c.ParamNamesChanged));
        if (removed.Count == 0 && !anyAdded && !anyParamRenamed) return 0;
        CSharpCompilation real;
        Dictionary<string, SyntaxTree> realTrees;
        lock (checkLock)
        {
            if (!checks.TryGetValue(asm.Name, out var st) || st.Last == null) return 0; // bước kiểm cuối sẽ báo
            real = st.Last;
            realTrees = TreesByPath(real); // cây của chính bản kiểm Last
        }
        // vùng đã vá (thay đổi hiện có) theo cây của bản kiểm nhanh
        var patched = new Dictionary<SyntaxTree, List<TextSpan>>();
        foreach (var (tree, changes, _) in changesByTree)
            if (realTrees.TryGetValue(tree.FilePath, out var rt) && rt.GetText().ContentEquals(tree.GetText()))
                patched[rt] = changes.Where(c => c.EmitsBody).SelectMany(c => c.Kind == "field" ? new[] { c.Decl } : c.ScopeNodes).Where(n => n != null).Select(n => n.Span).ToList();

        // thành viên bị xóa / đổi chữ ký: tên trong mã nguồn + kiểu chứa và mọi kiểu cha + chế độ accessor (0=đủ, 1=chỉ get, 2=chỉ set)
        var gone = new List<(string name, HashSet<string> chain, int accMode)>();
        foreach (var (c, _) in removed)
        {
            var type = self.GetTypeByMetadataName(c.TypeName);
            if (type == null) continue;
            var chain = new HashSet<string>();
            for (var t = type; t != null; t = t.BaseType) chain.Add(t.ToDisplayString());
            int accMode = c.PropName != null && !c.WholeProp ? (c.Name.StartsWith("set_", StringComparison.Ordinal) ? 2 : 1) : 0;
            gone.Add((c.PropName ?? c.Name, chain, accMode));
        }
        // thành viên mới: khóa symbol (như Verify.AddedMemberRebinds) + hàm chỉ đổi tên tham số (chỉ vá lại chỗ gọi dùng đối số đặt tên)
        var addedModes = new Dictionary<string, int>();
        var addedNames = new HashSet<string>();
        var addedCtorKeys = new HashSet<string>(StringComparer.Ordinal);
        var paramRenamedByKey = new Dictionary<string, Change>();
        var paramRenamedNames = new HashSet<string>();
        foreach (var (tree, changes, _) in changesByTree)
        {
            if (!realTrees.TryGetValue(tree.FilePath, out var rt) || !rt.GetText().ContentEquals(tree.GetText())) continue;
            var model = real.GetSemanticModel(rt);
            var root = rt.GetRoot();
            foreach (var c in changes.Where(c => c.ParamNamesChanged))
            {
                var decl = root.FindNode(c.Decl.Span, getInnermostNodeForTie: true)?.AncestorsAndSelf().FirstOrDefault(n => n.Span == c.Decl.Span && n.RawKind == c.Decl.RawKind);
                var sym = decl == null ? null : model.GetDeclaredSymbol(decl);
                if (Key(sym) is string pk) { paramRenamedByKey[pk] = c; paramRenamedNames.Add(sym.Name); }
            }
            foreach (var c in changes.Where(c => c.Added && !c.Override)) // override mới: lời gọi ảo vẫn vào cùng ô, không đổi nghĩa
            {
                var decl = root.FindNode(c.Decl.Span, getInnermostNodeForTie: true)?.AncestorsAndSelf().FirstOrDefault(n => n.Span == c.Decl.Span && n.RawKind == c.Decl.RawKind);
                var sym = decl == null ? null : model.GetDeclaredSymbol(decl);
                int accMode = 0;
                if (sym is IMethodSymbol { AssociatedSymbol: IPropertySymbol prop })
                {
                    bool hasGet = prop.GetMethod != null, hasSet = prop.SetMethod != null;
                    bool addedGet = changes.Any(x => x.Added && x.Kind == "get" && x.TypeName == c.TypeName && x.Name == "get_" + prop.Name);
                    bool addedSet = changes.Any(x => x.Added && x.Kind == "set" && x.TypeName == c.TypeName && x.Name == "set_" + prop.Name);
                    if (hasGet && hasSet && addedSet && !addedGet) accMode = 2;
                    else if (hasGet && hasSet && addedGet && !addedSet) accMode = 1;
                    sym = prop;
                }
                if (Key(sym) is string k)
                {
                    addedModes[k] = accMode;
                    if (sym is IMethodSymbol { MethodKind: MethodKind.Constructor } cm && cm.ContainingType != null)
                    {
                        addedCtorKeys.Add(k);
                        addedNames.Add(cm.ContainingType.Name);
                    }
                    else addedNames.Add(sym.Name);
                }
            }
        }
        var names = gone.Select(g => g.name).Concat(addedNames).Concat(paramRenamedNames).ToHashSet();
        if (names.Count == 0 && addedCtorKeys.Count == 0) return 0;

        CSharpCompilation oldComp = sharedOldComp;
        HashSet<string> editedAll = null;
        Dictionary<string, SyntaxTree> oldTreeMap = sharedOldTrees;
        Dictionary<SyntaxTree, SemanticModel> oldModels = null;
        void EnsureOldComp()
        {
            editedAll ??= (editedFiles ?? Enumerable.Empty<string>())
                .Concat(partialNewFiles ?? Enumerable.Empty<string>())
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (oldComp == null)
            {
                var rtMap = realTrees;
                CSharpCompilation tmp = null;
                oldComp = GetSharedOldComp(asm, b, real, rtMap, editedAll, parse, null, oldTreeMap, ref tmp);
            }
            oldModels ??= new Dictionary<SyntaxTree, SemanticModel>();
        }
        SemanticModel OldModelOf(SyntaxTree tree) => oldModels.TryGetValue(tree, out var om) ? om : oldModels[tree] = oldComp.GetSemanticModel(tree);
        Change CheckShiftedNamedCall(SyntaxTree t, SyntaxToken tok, SimpleNameSyntax sn, string newBoundKey)
        {
            EnsureOldComp();
            Change MatchOldInfo(SymbolInfo oinfo)
            {
                foreach (var os in oinfo.Symbol != null ? new[] { oinfo.Symbol } : oinfo.CandidateSymbols.ToArray())
                {
                    var oorig = os is IMethodSymbol oms ? oms.ReducedFrom ?? oms : os;
                    var obound = oorig is IMethodSymbol { MethodKind: MethodKind.PropertyGet or MethodKind.PropertySet } oacc ? oacc.AssociatedSymbol : oorig;
                    if (Key(obound) is string ok && paramRenamedByKey.TryGetValue(ok, out var oprc) && ok != newBoundKey)
                        return oprc;
                }
                return null;
            }
            if (string.IsNullOrEmpty(t.FilePath) || !editedAll.Contains(t.FilePath))
                return oldComp.ContainsSyntaxTree(t) ? MatchOldInfo(OldModelOf(t).GetSymbolInfo(sn)) : null;
            if (!oldTreeMap.TryGetValue(t.FilePath, out var ot))
                return paramRenamedByKey.Values.FirstOrDefault();
            var om = OldModelOf(ot);
            var curMember = Enclosing(sn);
            if (curMember != null)
            {
                var curTrim = curMember.ToString();
                var oldMember = ot.GetRoot().DescendantNodes().FirstOrDefault(n => n.RawKind == curMember.RawKind && Enclosing(n) == n && n.ToString() == curTrim);
                if (oldMember != null)
                {
                    int nth = curMember.DescendantTokens().TakeWhile(x => x != tok).Count();
                    var oldTok = oldMember.DescendantTokens().ElementAtOrDefault(nth);
                    if (oldTok.Parent is SimpleNameSyntax oldSn)
                        return MatchOldInfo(om.GetSymbolInfo(oldSn));
                }
            }
            foreach (var osn in ot.GetRoot().DescendantNodes().OfType<SimpleNameSyntax>())
            {
                if (osn.Identifier.ValueText != tok.ValueText) continue;
                if (DirectInvocationOf(osn) is not { } opinv || !opinv.ArgumentList.Arguments.Any(a => a.NameColon != null)) continue;
                if (MatchOldInfo(om.GetSymbolInfo(osn)) is { } found) return found;
            }
            return null;
        }

        int more = 0;
        foreach (var t in real.SyntaxTrees)
        {
            var text = TreeText(t);
            bool hasCtorCand = addedCtorKeys.Count > 0 && (text.Contains("new", StringComparison.Ordinal) || text.Contains("base", StringComparison.Ordinal) || text.Contains("this", StringComparison.Ordinal));
            if (!names.Any(n => text.Contains(n, StringComparison.Ordinal)) && !hasCtorCand) continue;
            patched.TryGetValue(t, out var skip);
            SemanticModel m = null;
            if (hasCtorCand)
                foreach (var oc in t.GetRoot().DescendantNodes().Where(n => n is BaseObjectCreationExpressionSyntax or ConstructorInitializerSyntax))
                {
                    if (skip != null && skip.Any(sp => sp.Contains(oc.Span))) continue;
                    m ??= real.GetSemanticModel(t);
                    if (m.GetSymbolInfo(oc).Symbol is IMethodSymbol ocSym && Key(ocSym) is string ock && addedCtorKeys.Contains(ock))
                    {
                        var ocMember = Enclosing(oc);
                        if (ocMember != null)
                        {
                            if (!force.TryGetValue(t.FilePath, out var set)) force[t.FilePath] = set = new HashSet<TextSpan>();
                            if (set.Add(ocMember.Span)) more++;
                        }
                    }
                }
            if (!names.Any(n => text.Contains(n, StringComparison.Ordinal))) continue;
            foreach (var tok in t.GetRoot().DescendantTokens())
            {
                if (!tok.IsKind(SyntaxKind.IdentifierToken) || !names.Contains(tok.ValueText) || tok.Parent is not SimpleNameSyntax sn) continue;
                if (skip != null && skip.Any(sp => sp.Contains(tok.Span))) continue;
                m ??= real.GetSemanticModel(t);
                var info = m.GetSymbolInfo(sn);
                bool hit = false;
                Change namedArgHit = null;
                string firstBoundKey = null;
                foreach (var s in info.Symbol != null ? new[] { info.Symbol } : info.CandidateSymbols.ToArray())
                {
                    var orig = s is IMethodSymbol ms ? ms.ReducedFrom ?? ms : s;
                    var bound = orig is IMethodSymbol { MethodKind: MethodKind.PropertyGet or MethodKind.PropertySet } acc ? acc.AssociatedSymbol : orig;
                    var boundKey = Key(bound);
                    if (info.Symbol != null) firstBoundKey ??= boundKey;
                    if (boundKey != null && addedModes.TryGetValue(boundKey, out var am)
                        && !(am == 2 && !MayWriteSite(sn)) && !(am == 1 && IsSimpleWriteOnlySite(sn)))
                        hit = true;
                    if (boundKey != null && paramRenamedByKey.TryGetValue(boundKey, out var prc)
                        && DirectInvocationOf(sn) is { } pinv && pinv.ArgumentList.Arguments.Any(a => a.NameColon != null))
                    {
                        hit = true;
                        namedArgHit = prc;
                    }
                    if (orig is IMethodSymbol or IFieldSymbol or IPropertySymbol or IEventSymbol)
                        foreach (var (name, chain, gmode) in gone)
                            if (orig.Name == name && (chain.Contains(orig.ContainingType?.ToDisplayString() ?? "") || orig is IMethodSymbol { IsExtensionMethod: true })
                                && !(gmode == 2 && !MayWriteSite(sn)) && !(gmode == 1 && IsSimpleWriteOnlySite(sn)))
                                hit = true;
                }
                if (namedArgHit == null && paramRenamedNames.Contains(tok.ValueText)
                    && DirectInvocationOf(sn) is { } sinv && sinv.ArgumentList.Arguments.Any(a => a.NameColon != null)
                    && CheckShiftedNamedCall(t, tok, sn, firstBoundKey) is { } shiftedPrc)
                {
                    hit = true;
                    namedArgHit = shiftedPrc;
                }
                if (!hit) continue;
                var member = Enclosing(sn);
                if (namedArgHit != null)
                {
                    int line = tok.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
                    var where = Path.IsPathRooted(t.FilePath) ? Paths.Rel(t.FilePath) : t.FilePath;
                    if (member == null
                        || sn.Ancestors().TakeWhile(a => a != member).Any(Holder.IsLambdaOrQuery)
                        || (member as MethodDeclarationSyntax)?.Modifiers.Any(SyntaxKind.AsyncKeyword) == true
                        || Holder.ContainsYield(member))
                        throw new UnsupportedException($"renamed parameter(s) of {namedArgHit.Display}, and {where}({line}) calls it with named arguments where a caller cannot be safely re-patched: needs a full compile", Culprit.Of(namedArgHit));
                }
                if (member == null) continue; // không vá lại được (khởi tạo static, attribute...): bước kiểm cuối báo
                if (!force.TryGetValue(t.FilePath, out var set)) force[t.FilePath] = set = new HashSet<TextSpan>();
                if (set.Add(member.Span)) more++;
            }
        }
        if (oldComp != null && sharedOldComp == null) sharedOldComp = oldComp;
        return more;
    }

    // Như RepatchSites nhưng cho các assembly KHÁC tham chiếu assembly vừa đổi chữ ký / xóa / thêm thành viên:
    //   - dựng bản kiểm nhanh của assembly tham chiếu trỏ vào bản mới trong bộ nhớ của assembly này (BuildDep);
    //   - chỗ gọi đổi nghĩa hoặc gắn sang thành viên mới / thành viên cha -> buộc vá lại hàm chứa nó ở assembly tham chiếu (crossForce);
    //   - chỗ gọi bị gãy (xóa hẳn hàm không còn gì thay, thiếu tham số bắt buộc), nằm ngoài thân hàm vá lại được (khởi tạo static, attribute...),
    //     hoặc assembly tham chiếu chưa nạp trong Editor / bridge cũ -> biên dịch đủ kèm lý do rõ.
    void CrossRepatchSites(AsmInfo asm, List<(Change change, SyntaxTree newTree)> removed,
        List<(SyntaxTree tree, List<Change> changes, string rel)> changesByTree, CSharpCompilation self,
        Dictionary<string, Dictionary<string, HashSet<TextSpan>>> crossForce, Dictionary<string, CSharpCompilation> builtReal,
        Dictionary<string, AsmBaseline> baselinesByAsm, SourceScan scan)
    {
        bool anyAdded = changesByTree.Any(x => x.changes.Any(c => c.Added && !c.Override));
        bool anyParamRenamed = changesByTree.Any(x => x.changes.Any(c => c.ParamNamesChanged));
        bool anyRedirect = changesByTree.Any(x => x.changes.Any(c => c.Redirect));
        if (removed.Count == 0 && !anyAdded && !anyParamRenamed && !anyRedirect) return;
        if (crossForce == null || builtReal == null) return;
        CSharpCompilation real;
        Dictionary<string, SyntaxTree> realTrees;
        lock (checkLock)
        {
            if (!checks.TryGetValue(asm.Name, out var st) || st.Last == null) return;
            real = st.Last;
            realTrees = real.SyntaxTrees.Where(t => !string.IsNullOrEmpty(t.FilePath)).GroupBy(t => t.FilePath, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
            builtReal[asm.Output] = real;
        }
        var gone = new List<(Change change, string name, HashSet<string> chain, int accMode)>();
        foreach (var (c, _) in removed)
        {
            var type = self.GetTypeByMetadataName(c.TypeName);
            if (type == null) continue;
            var chain = new HashSet<string>();
            for (var t = type; t != null; t = t.BaseType) chain.Add(t.ToDisplayString());
            int accMode = c.PropName != null && !c.WholeProp ? (c.Name.StartsWith("set_", StringComparison.Ordinal) ? 2 : 1) : 0;
            gone.Add((c, c.PropName ?? c.Name, chain, accMode));
        }
        var addedByKey = new Dictionary<string, (Change change, int accMode)>();
        var addedCtorByKey = new Dictionary<string, Change>();
        var redirectByDocId = new Dictionary<string, Change>(StringComparer.Ordinal);
        var addedNames = new HashSet<string>();
        var paramRenamedByKey = new Dictionary<string, Change>();
        var paramRenamedNames = new HashSet<string>();
        var paramRenamedFamilies = new List<(Change change, string name, string ownerMeta, HashSet<string> chain)>();
        var nonThunkedAdded = new Dictionary<Change, Change>();
        foreach (var (rc, _) in removed)
            if (!rc.Thunked && rc.PairedAdded != null) nonThunkedAdded[rc.PairedAdded] = rc;
        foreach (var (tree, changes, _) in changesByTree)
        {
            if (!realTrees.TryGetValue(tree.FilePath, out var rt) || !rt.GetText().ContentEquals(tree.GetText())) continue;
            var model = real.GetSemanticModel(rt);
            var root = rt.GetRoot();
            foreach (var c in changes.Where(c => c.Redirect))
            {
                var decl = root.FindNode(c.Decl.Span, getInnermostNodeForTie: true)?.AncestorsAndSelf().FirstOrDefault(n => n.Span == c.Decl.Span && n.RawKind == c.Decl.RawKind);
                if (decl != null && model.GetDeclaredSymbol(decl) is IMethodSymbol rs && rs.DeclaredAccessibility != Accessibility.Private
                    && Holder.DocId(rs) is string rdocId)
                {
                    redirectByDocId[rdocId] = c;
                    addedNames.Add(rs.Name);
                }
            }
            foreach (var c in changes.Where(c => c.ParamNamesChanged))
            {
                var decl = root.FindNode(c.Decl.Span, getInnermostNodeForTie: true)?.AncestorsAndSelf().FirstOrDefault(n => n.Span == c.Decl.Span && n.RawKind == c.Decl.RawKind);
                var sym = decl == null ? null : model.GetDeclaredSymbol(decl);
                if (sym != null && sym.DeclaredAccessibility != Accessibility.Private && Key(sym) is string pk)
                {
                    paramRenamedByKey[pk] = c;
                    paramRenamedNames.Add(sym.Name);
                    var pchain = new HashSet<string>();
                    for (var pt = sym.ContainingType; pt != null; pt = pt.BaseType) pchain.Add(pt.ToDisplayString());
                    paramRenamedFamilies.Add((c, sym.Name, Holder.TypeMetaName(sym.ContainingType), pchain));
                }
            }
            foreach (var c in changes.Where(c => c.Added && !c.Override))
            {
                var decl = root.FindNode(c.Decl.Span, getInnermostNodeForTie: true)?.AncestorsAndSelf().FirstOrDefault(n => n.Span == c.Decl.Span && n.RawKind == c.Decl.RawKind);
                var sym = decl == null ? null : model.GetDeclaredSymbol(decl);
                int accMode = 0;
                if (sym is IMethodSymbol { AssociatedSymbol: IPropertySymbol prop })
                {
                    bool hasGet = prop.GetMethod != null, hasSet = prop.SetMethod != null;
                    bool addedGet = changes.Any(x => x.Added && x.Kind == "get" && x.TypeName == c.TypeName && x.Name == "get_" + prop.Name);
                    bool addedSet = changes.Any(x => x.Added && x.Kind == "set" && x.TypeName == c.TypeName && x.Name == "set_" + prop.Name);
                    if (hasGet && hasSet && addedSet && !addedGet) accMode = 2;
                    else if (hasGet && hasSet && addedGet && !addedSet) accMode = 1;
                    sym = prop;
                }
                if (sym != null && sym.DeclaredAccessibility != Accessibility.Private && Key(sym) is string k)
                {
                    addedByKey[k] = (c, accMode);
                    if (sym is IMethodSymbol { MethodKind: MethodKind.Constructor } cm && cm.ContainingType != null)
                    {
                        addedCtorByKey[k] = c;
                        addedNames.Add(cm.ContainingType.Name);
                    }
                    else addedNames.Add(sym.Name);
                }
            }
        }
        var names = gone.Select(g => g.name).Concat(addedNames).Concat(paramRenamedNames).ToHashSet();
        if (names.Count == 0 && addedCtorByKey.Count == 0) return;

        foreach (var other in ctx.Assemblies.Where(a => a.Name != asm.Name && Editable(a) && File.Exists(a.Output) &&
                     a.References.Any(r => string.Equals(r, asm.Output, StringComparison.OrdinalIgnoreCase))))
        {
            var candFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var src in other.Sources)
            {
                if (!File.Exists(src)) continue;
                var txt = TextOf(src);
                if (names.Any(n => txt.Contains(n, StringComparison.Ordinal)) || addedCtorByKey.Count > 0 && txt.Contains("new", StringComparison.Ordinal))
                    candFiles.Add(src);
            }
            if (candFiles.Count == 0) continue;

            CSharpCompilation dep;
            lock (checkLock) dep = BuildDep(other, builtReal, scan);
            if (dep == null)
            {
                var first = removed.Count > 0 ? removed[0].change : addedByKey.Count > 0 ? addedByKey.Values.First().change : redirectByDocId.Count > 0 ? redirectByDocId.Values.First() : paramRenamedByKey.Values.First();
                throw new UnsupportedException($"changed {first.Display}, and could not build referencing assembly {other.Name} to check its call sites: needs a full compile", Culprit.Of(first));
            }

            foreach (var t in dep.SyntaxTrees)
            {
                if (string.IsNullOrEmpty(t.FilePath) || !candFiles.Contains(t.FilePath)) continue;
                SemanticModel m = null;
                if (addedCtorByKey.Count > 0)
                    foreach (var oc in t.GetRoot().DescendantNodes().OfType<BaseObjectCreationExpressionSyntax>())
                    {
                        m ??= dep.GetSemanticModel(t);
                        if (m.GetSymbolInfo(oc).Symbol is IMethodSymbol ocSym && Key(ocSym) is string ock && addedCtorByKey.TryGetValue(ock, out var ocHit))
                        {
                            int oline = oc.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
                            var owhere = Path.IsPathRooted(t.FilePath) ? Paths.Rel(t.FilePath) : t.FilePath;
                            var ocMember = Enclosing(oc);
                            if (ocMember == null)
                                throw new UnsupportedException($"added {ocHit.Display}, and {owhere}({oline}) in assembly {other.Name} calls it where a caller cannot be re-patched: needs a full compile", Culprit.Of(ocHit));
                            if (!ctx.CrossAsm || !other.Loaded || baselinesByAsm == null || !baselinesByAsm.ContainsKey(other.Name))
                                throw new UnsupportedException($"added {ocHit.Display}, and {owhere}({oline}) in assembly {other.Name} calls it: needs a full compile", Culprit.Of(ocHit));
                            if (!crossForce.TryGetValue(other.Name, out var byFile0)) crossForce[other.Name] = byFile0 = new Dictionary<string, HashSet<TextSpan>>(StringComparer.OrdinalIgnoreCase);
                            if (!byFile0.TryGetValue(t.FilePath, out var spans0)) byFile0[t.FilePath] = spans0 = new HashSet<TextSpan>();
                            spans0.Add(ocMember.Span);
                        }
                    }
                foreach (var tok in t.GetRoot().DescendantTokens())
                {
                    if (!tok.IsKind(SyntaxKind.IdentifierToken) || !names.Contains(tok.ValueText) || tok.Parent is not SimpleNameSyntax sn) continue;
                    if (tok.Parent.Parent is MethodDeclarationSyntax or PropertyDeclarationSyntax or VariableDeclaratorSyntax) continue;
                    m ??= dep.GetSemanticModel(t);
                    var info = m.GetSymbolInfo(sn);
                    Change hit = null;
                    Change nonThunkRem = null;
                    bool broken = false;
                    foreach (var s in info.Symbol != null ? new[] { info.Symbol } : info.CandidateSymbols.ToArray())
                    {
                        var orig = s is IMethodSymbol ms ? ms.ReducedFrom ?? ms : s;
                        var bound = orig is IMethodSymbol { MethodKind: MethodKind.PropertyGet or MethodKind.PropertySet } acc ? acc.AssociatedSymbol : orig;
                        var boundKey = Key(bound);
                        if (DirectInvocationOf(sn) is { } pinv && pinv.ArgumentList.Arguments.Any(a => a.NameColon != null))
                        {
                            Change matchedPrc = null;
                            if (boundKey != null) paramRenamedByKey.TryGetValue(boundKey, out matchedPrc);
                            if (matchedPrc == null && orig is IMethodSymbol pms)
                            {
                                static bool DerivesMeta(ITypeSymbol t, string meta)
                                {
                                    if (string.IsNullOrEmpty(meta)) return false;
                                    for (var cur = t; cur != null; cur = cur.BaseType)
                                        if (Holder.TypeMetaName(cur) == meta) return true;
                                    return false;
                                }
                                foreach (var (fc, fname, fmeta, fchain) in paramRenamedFamilies)
                                    if (pms.Name == fname && (fchain.Contains(pms.ContainingType?.ToDisplayString() ?? "") || DerivesMeta(pms.ContainingType, fmeta) || pms.IsExtensionMethod))
                                    { matchedPrc = fc; break; }
                            }
                            if (matchedPrc != null)
                            {
                                var pMember = Enclosing(sn);
                                int pline = tok.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
                                var pwhere = Path.IsPathRooted(t.FilePath) ? Paths.Rel(t.FilePath) : t.FilePath;
                                if (pMember == null
                                    || sn.Ancestors().TakeWhile(a => a != pMember).Any(Holder.IsLambdaOrQuery)
                                    || (pMember as MethodDeclarationSyntax)?.Modifiers.Any(SyntaxKind.AsyncKeyword) == true
                                    || Holder.ContainsYield(pMember))
                                    throw new UnsupportedException($"renamed parameter(s) of {matchedPrc.Display}, and {pwhere}({pline}) in assembly {other.Name} calls {matchedPrc.Name} with named arguments where a caller cannot be safely re-patched: needs a full compile", Culprit.Of(matchedPrc));
                                hit ??= matchedPrc;
                            }
                        }
                        if (orig is IMethodSymbol rOrig && redirectByDocId.Count > 0 && Holder.DocId(rOrig) is string rId && redirectByDocId.TryGetValue(rId, out var rHit))
                        {
                            hit ??= rHit;
                            if (info.Symbol == null) broken = true;
                        }
                        if (boundKey != null && addedByKey.TryGetValue(boundKey, out var ac)
                            && !(ac.accMode == 2 && !MayWriteSite(sn)) && !(ac.accMode == 1 && IsSimpleWriteOnlySite(sn)))
                        {
                            hit ??= ac.change;
                            if (nonThunkedAdded.TryGetValue(ac.change, out var pRem)) nonThunkRem ??= pRem;
                            if (info.Symbol == null) broken = true;
                        }
                        if (orig is IMethodSymbol or IFieldSymbol or IPropertySymbol or IEventSymbol)
                            foreach (var (gc, gname, chain, gmode) in gone)
                                if (orig.Name == gname && (chain.Contains(orig.ContainingType?.ToDisplayString() ?? "") || orig is IMethodSymbol { IsExtensionMethod: true })
                                    && !(gmode == 2 && !MayWriteSite(sn)) && !(gmode == 1 && IsSimpleWriteOnlySite(sn)))
                                {
                                    hit ??= gc;
                                    if (!gc.Thunked) nonThunkRem ??= gc;
                                    if (info.Symbol == null) broken = true;
                                }
                    }
                    // xóa hẳn hàm / setter (không còn ứng viên hợp lệ trên kiểu đó) -> kiểm kiểu của vế trái hoặc lớp cha chứa hàm gọi
                    if (hit == null && (info.Symbol == null && info.CandidateSymbols.IsEmpty || m.GetDiagnostics(sn.Span).Any(d => d.Severity == DiagnosticSeverity.Error)))
                        foreach (var (gc, gname, chain, gmode) in gone)
                        {
                            if (tok.ValueText != gname) continue;
                            if (gmode == 2 && !MayWriteSite(sn) || gmode == 1 && IsSimpleWriteOnlySite(sn)) continue;
                            if (sn.Parent is MemberAccessExpressionSyntax ma && ma.Name == sn)
                            {
                                var rt = m.GetTypeInfo(ma.Expression).Type;
                                for (var bt = rt; bt != null; bt = bt.BaseType)
                                    if (chain.Contains(bt.ToDisplayString())) { hit = gc; broken = true; break; }
                            }
                            else if (EnclosingDerivesFrom(sn, m, chain)) { hit = gc; broken = true; }
                            else if (m.GetDiagnostics(sn.Span).Any(d => d.Severity == DiagnosticSeverity.Error)) { hit = gc; broken = true; }
                            if (hit != null) break;
                        }
                    if (hit == null) continue;
                    int line = tok.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
                    var where = Path.IsPathRooted(t.FilePath) ? Paths.Rel(t.FilePath) : t.FilePath;
                    if (broken || info.Symbol == null)
                        throw new UnsupportedException($"removed / changed {hit.Display}, which breaks {where}({line}) in assembly {other.Name}: needs a full compile", Culprit.Of(hit));
                    var member = Enclosing(sn);
                    if (member == null)
                        throw new UnsupportedException($"removed / changed {hit.Display}, and {where}({line}) in assembly {other.Name} uses it where a caller cannot be re-patched (static initializer / attribute): needs a full compile", Culprit.Of(hit));
                    if (nonThunkRem != null)
                        CheckNonThunkableSite(nonThunkRem, sn, member, $"{where}({line}) in assembly {other.Name}");
                    if (!ctx.CrossAsm)
                        throw new UnsupportedException($"changed {hit.Display}, and {where}({line}) in assembly {other.Name} calls it (update the Unity bridge to hot-patch cross-assembly callers): needs a full compile", Culprit.Of(hit));
                    if (!other.Loaded || baselinesByAsm == null || !baselinesByAsm.ContainsKey(other.Name))
                        throw new UnsupportedException($"changed {hit.Display}, and {where}({line}) in assembly {other.Name} calls it, but {other.Name} is not loaded in the Editor: needs a full compile", Culprit.Of(hit));
                    if (!crossForce.TryGetValue(other.Name, out var byFile)) crossForce[other.Name] = byFile = new Dictionary<string, HashSet<TextSpan>>(StringComparer.OrdinalIgnoreCase);
                    if (!byFile.TryGetValue(t.FilePath, out var spans)) byFile[t.FilePath] = spans = new HashSet<TextSpan>();
                    spans.Add(member.Span);
                    if (byFile.Values.Sum(x => x.Count) > 80)
                        throw new UnsupportedException($"the change in {asm.Name} makes 80+ unedited methods in {other.Name} call something else: needs a full compile", Culprit.Of(hit));
                }
            }
        }
    }

    internal static InvocationExpressionSyntax DirectInvocationOf(SimpleNameSyntax sn) => sn.Parent switch
    {
        InvocationExpressionSyntax inv when inv.Expression == sn => inv,
        MemberAccessExpressionSyntax ma when ma.Name == sn && ma.Parent is InvocationExpressionSyntax inv2 && inv2.Expression == ma => inv2,
        MemberBindingExpressionSyntax mb when mb.Name == sn && mb.Parent is InvocationExpressionSyntax inv3 && inv3.Expression == mb => inv3,
        _ => null,
    };

    internal static void CheckNonThunkableSite(Change c, SimpleNameSyntax sn, SyntaxNode enclosingMember, string loc)
    {
        if (c.Kind == "removed" && c.PropName == null && DirectInvocationOf(sn) == null && !InNameof(sn))
            throw new UnsupportedException($"changed / removed {c.Display}, and {loc} uses it as a delegate (method group): delegates created before the patch would keep calling the old method: needs a full compile", Culprit.Of(c));
        if (enclosingMember != null && sn.Ancestors().TakeWhile(a => a != enclosingMember).Any(Holder.IsLambdaOrQuery))
            throw new UnsupportedException($"changed / removed {c.Display}, and {loc} references it inside an unedited lambda / local function / LINQ query (registered delegates would keep calling the old version): needs a full compile", Culprit.Of(c));
        if (enclosingMember != null && ((enclosingMember as MethodDeclarationSyntax)?.Modifiers.Any(SyntaxKind.AsyncKeyword) == true || Holder.ContainsYield(enclosingMember)))
            throw new UnsupportedException($"changed / removed {c.Display}, and {loc} calls it inside an unedited async / iterator method (an in-flight coroutine / task would keep calling the old version): needs a full compile", Culprit.Of(c));
    }

    static bool EnclosingDerivesFrom(SyntaxNode n, SemanticModel m, HashSet<string> chain)
    {
        var td = n.Ancestors().OfType<TypeDeclarationSyntax>().FirstOrDefault();
        if (td == null || m.GetDeclaredSymbol(td) is not INamedTypeSymbol sym) return false;
        for (var bt = sym; bt != null; bt = bt.BaseType)
            if (chain.Contains(bt.ToDisplayString())) return true;
        return false;
    }

    // Hàm generic M<T> đã sửa (Change.Redirect): chính nó không vá được (mã dùng chung nhận ngữ cảnh generic qua tham số ẩn), nên MỌI chỗ
    // dùng nó phải vá lại để gọi thẳng bản mới (BodyRewriter.RedirectName). Private: chỗ dùng chỉ nằm trong khai báo kiểu đó (kể cả kiểu lồng;
    // partial thì SyntaxDiff đã chặn). Không private: dò mọi file của assembly qua bản kiểm nhanh (lượt chỉ-sửa-thân chưa có thì quay về đường
    // cũ để có); dùng được từ assembly khác (public / protected) mà mã nguồn assembly tham chiếu nó nhắc tên hàm -> biên dịch đủ. Chỗ không vá
    // lại được (khởi tạo static...) -> biên dịch đủ.
    int RedirectSites(AsmInfo asm, List<(SyntaxTree tree, List<Change> changes, string rel)> changesByTree, CSharpCompilation self, Dictionary<string, HashSet<TextSpan>> force, bool allowCrossAsm = false)
    {
        int more = 0;
        void Add(string file, SyntaxNode n, Change c)
        {
            var member = Enclosing(n) ?? throw new UnsupportedException($"{c.Display}: generic method used where a caller cannot be re-patched (static initializer...)", Culprit.Of(c));
            if (!force.TryGetValue(file, out var set)) force[file] = set = new HashSet<TextSpan>();
            if (set.Add(member.Span)) more++;
        }
        foreach (var (tree, changes, _) in changesByTree)
            foreach (var c in changes.Where(c => c.Redirect))
            {
                var model = self.GetSemanticModel(tree);
                if (model.GetDeclaredSymbol(c.Decl) is not IMethodSymbol target) throw new UnsupportedException($"{c.Display}: could not resolve the generic method", Culprit.Of(c));
                if (target.DeclaredAccessibility == Accessibility.Private)
                {
                    // Kiểu ngoài cùng (có thể partial trải nhiều file trong self): duyệt mọi DeclaringSyntaxReferences để không sót chỗ gọi ở phần partial khác
                    var outerType = target.ContainingType;
                    while (outerType?.ContainingType != null) outerType = outerType.ContainingType;
                    var partDecls = outerType != null && outerType.DeclaringSyntaxReferences.Length > 0
                        ? outerType.DeclaringSyntaxReferences.Select(sr => sr.GetSyntax()).Where(s => s?.SyntaxTree != null && self.ContainsSyntaxTree(s.SyntaxTree)).ToList()
                        : new List<SyntaxNode> { c.Decl.Ancestors().OfType<TypeDeclarationSyntax>().Last() };
                    foreach (var partDecl in partDecls)
                    {
                        var partTree = partDecl.SyntaxTree;
                        var partModel = ReferenceEquals(partTree, tree) ? model : self.GetSemanticModel(partTree);
                        foreach (var n in partDecl.DescendantNodes().OfType<SimpleNameSyntax>())
                        {
                            if (n.Identifier.Text != target.Name || (ReferenceEquals(partTree, tree) && c.Decl.Span.Contains(n.Span))) continue;
                            if (partModel.GetSymbolInfo(n).Symbol is not IMethodSymbol s || !SymbolEqualityComparer.Default.Equals(s.OriginalDefinition, target)) continue;
                            Add(partTree.FilePath, n, c);
                        }
                    }
                    continue;
                }
                // dùng được từ assembly khác (public / protected): khi allowCrossAsm == true, CrossRepatchSites sẽ vá lại chỗ gọi ở các assembly tham chiếu được
                if (!allowCrossAsm && target.DeclaredAccessibility is Accessibility.Public or Accessibility.Protected or Accessibility.ProtectedOrInternal)
                    foreach (var other in ctx.Assemblies.Where(a => a != asm && a.References.Any(r => string.Equals(Path.GetFullPath(r), Path.GetFullPath(asm.Output), StringComparison.OrdinalIgnoreCase))))
                    {
                        var cand = other.Sources.Where(src => File.Exists(src) && Shared.ReadAllText(src).Contains(target.Name, StringComparison.Ordinal)).ToList();
                        if (cand.Count == 0) continue;
                        string wanted = target.OriginalDefinition.GetDocumentationCommentId();
                        lock (checkLock)
                        {
                            var oc = Build(other, other.Sources.Where(File.Exists).ToList(), new Dictionary<string, CSharpCompilation>(StringComparer.OrdinalIgnoreCase))
                                     ?? throw new UnsupportedException($"{c.Display}: could not check assembly {other.Name} for calls to the generic method: needs a full compile", Culprit.Of(c));
                            foreach (var src in cand)
                            {
                                if (!checks[other.Name].Trees.TryGetValue(src, out var ot)) continue;
                                var om = oc.GetSemanticModel(ot);
                                foreach (var n in ot.GetRoot().DescendantNodes().OfType<SimpleNameSyntax>())
                                    if (n.Identifier.Text == target.Name && om.GetSymbolInfo(n).Symbol is IMethodSymbol os && os.OriginalDefinition.GetDocumentationCommentId() == wanted)
                                        throw new UnsupportedException($"{c.Display}: generic method is called from assembly {other.Name} ({Paths.Rel(src)}): needs a full compile", Culprit.Of(c));
                            }
                        }
                    }
                CSharpCompilation real;
                Dictionary<string, SyntaxTree> realTrees;
                lock (checkLock)
                {
                    if (!checks.TryGetValue(asm.Name, out var st) || st.Last == null) throw new UnsupportedException($"{c.Display}: finding the callers of a generic method needs the quick check", Culprit.Of(c));
                    real = st.Last;
                    realTrees = TreesByPath(real); // cây của CHÍNH bản kiểm này (st.Trees có thể đã dựng lại bởi làm nóng nền mà Last chưa)
                }
                // bản kiểm nhanh phải đúng nội dung hiện tại của file đang sửa (lượt chỉ-sửa-thân bỏ qua kiểm nhanh: có thể cũ)
                if (!realTrees.TryGetValue(tree.FilePath, out var rt) || !rt.GetText().ContentEquals(tree.GetText()))
                    throw new UnsupportedException($"{c.Display}: finding the callers of a generic method needs an up-to-date quick check", Culprit.Of(c));
                string key = target.OriginalDefinition.GetDocumentationCommentId();
                foreach (var (file, t) in realTrees)
                {
                    var text = t.GetText().ToString();
                    if (!text.Contains(target.Name, StringComparison.Ordinal)) continue;
                    SemanticModel m = null;
                    foreach (var n in t.GetRoot().DescendantNodes().OfType<SimpleNameSyntax>())
                    {
                        if (n.Identifier.Text != target.Name) continue;
                        m ??= real.GetSemanticModel(t);
                        if (m.GetSymbolInfo(n).Symbol is not IMethodSymbol s || s.OriginalDefinition.GetDocumentationCommentId() != key) continue;
                        if (file.Equals(tree.FilePath, StringComparison.OrdinalIgnoreCase) && c.Decl.Span.Contains(n.Span)) continue; // đệ quy
                        Add(file, n, c);
                    }
                }
            }
        return more;
    }

    // hàm / accessor / property => / constructor / biến field instance chứa chỗ gọi (null: không vá lại được)
    static SyntaxNode Enclosing(SyntaxNode n)
    {
        foreach (var a in n.AncestorsAndSelf())
            switch (a)
            {
                case AccessorDeclarationSyntax acc: return acc;
                case MethodDeclarationSyntax md: return md;
                case ConstructorDeclarationSyntax cd: return cd.Modifiers.Any(SyntaxKind.StaticKeyword) ? null : cd;
                case PropertyDeclarationSyntax p:
                    if (p.ExpressionBody != null && p.ExpressionBody.Span.Contains(n.Span)) return p;
                    // khởi tạo auto-property instance: constructor chạy nó -> dựng lại constructor (SyntaxDiff: Forced -> initChanged)
                    return p.Initializer != null && p.Initializer.Span.Contains(n.Span) && !p.Modifiers.Any(SyntaxKind.StaticKeyword) ? p : null;
                case VariableDeclaratorSyntax v when v.Parent?.Parent is FieldDeclarationSyntax fd:
                    return fd.Modifiers.Any(SyntaxKind.StaticKeyword) || fd.Modifiers.Any(SyntaxKind.ConstKeyword) ? null : v;
                case BaseTypeDeclarationSyntax: return null;
            }
        return null;
    }
}
