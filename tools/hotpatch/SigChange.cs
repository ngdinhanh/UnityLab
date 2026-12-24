// Đổi chữ ký / xóa hàm mà không biên dịch đủ. Chữ ký mới là hàm thêm mới (SyntaxDiff đã hỗ trợ, Verify.AddedMemberRebinds bắt chỗ code chưa
// sửa sẽ gắn sang nó sau khi biên dịch thật); hàm cũ nằm lại trong DLL. An toàn khi KHÔNG chỗ nào chưa sửa còn có thể gọi hàm cũ: IL đã
// biên dịch của chỗ đó gọi thẳng hàm cũ, dù mã nguồn của nó giờ biên dịch được với hàm khác (Foo(int) -> Foo(long), Foo(5) không sửa).
// Kiểm:
//   - cùng assembly: theo ngữ nghĩa trên bản kiểm nhanh (mọi file, mã nguồn hiện tại): chỗ CHƯA sửa có tên đó gắn vào hàm cùng tên của
//     đúng kiểu đó (hoặc extension method cùng tên) -> biên dịch đủ. Tên phổ biến (Add, Init) ở kiểu khác không tính.
//   - assembly tham chiếu nó: theo chữ, rộng tay: file nhắc cả tên kiểu lẫn tên hàm -> biên dịch đủ
//   - chuỗi đúng bằng tên hàm ("Foo": Invoke / SendMessage / StartCoroutine theo tên) ở bất kỳ đâu -> biên dịch đủ
//   - hàm public instance của kiểu UnityEngine.Object: có thể là đích UnityEvent lưu trong scene / prefab (m_MethodName) -> biên dịch đủ
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace HotPatch;

sealed partial class Patcher
{
    void RemovedMethods(AsmInfo asm, List<(Change change, SyntaxTree newTree)> removed, List<(SyntaxTree tree, List<Change> changes, string rel)> changesByTree,
        CSharpCompilation self, PatchResult r, int repatchedCallers = 0,
        Dictionary<string, List<Microsoft.CodeAnalysis.Text.TextSpan>> userEditedSpans = null,
        Dictionary<string, SyntaxTree> oldTreesByPath = null,
        CSharpCompilation sharedOldComp = null)
    {
        var dllComp = Template(asm);
        var typeNames = new Dictionary<Change, string>(); // thành viên bị xóa -> tên hiển thị của kiểu chứa
        var chains = new Dictionary<Change, HashSet<string>>(); // -> kiểu chứa + mọi kiểu cha (chỗ gọi có thể gắn sang thành viên cùng tên ở kiểu cha)
        var stringToChange = new Dictionary<string, Change>();
        var wantSavedNames = new HashSet<string>(StringComparer.Ordinal);
        var savedCheckItems = new List<(Change change, string[] candidates)>();
        var monoOnCandidates = new List<Change>();

        static bool IsOnPascalMethodName(string n) =>
            !string.IsNullOrEmpty(n) && n.Length >= 3 && n.StartsWith("On", StringComparison.Ordinal) && char.IsUpper(n[2]);

        foreach (var (c, _) in removed)
        {
            var type = self.GetTypeByMetadataName(c.TypeName) ?? throw new UnsupportedException($"removed / changed {c.Display}: could not resolve its type", Culprit.Of(c));
            typeNames[c] = type.ToDisplayString();
            chains[c] = new HashSet<string>();
            for (var bt = type; bt != null; bt = bt.BaseType) chains[c].Add(bt.ToDisplayString());

            // Kiểm tra cài đặt interface ngầm định trong DLL đang nạp (kể cả qua lớp con Leaf : Mid, ITick dùng thành viên của Mid)
            if (c.Kind == "removed" && dllComp.GetTypeByMetadataName(c.TypeName) is { } dllType)
            {
                foreach (var dt in SubTypesWithInterfaces(asm, dllComp, dllType))
                    foreach (var iface in dt.AllInterfaces)
                        foreach (var im in iface.GetMembers())
                        {
                            var impl = dt.FindImplementationForInterfaceMember(im);
                            if (impl == null || !SymbolEqualityComparer.Default.Equals(impl.ContainingType, dllType)) continue;
                            bool match = impl.Name == c.Name
                                         || c.PropName != null && (impl.Name == c.PropName
                                             || impl.Name == "get_" + c.PropName && (c.WholeProp || c.Name == "get_" + c.PropName)
                                             || impl.Name == "set_" + c.PropName && (c.WholeProp || c.Name == "set_" + c.PropName));
                            if (match)
                                throw new UnsupportedException($"changed or removed {c.Display}, which implements interface member {iface.Name}.{im.Name} on {dt.Name}: needs a full compile", Culprit.Of(c));
                        }
            }

            bool unityObject = DerivesFrom(type, "UnityEngine.Object");
            bool monoBehaviour = unityObject && DerivesFrom(type, "UnityEngine.MonoBehaviour");
            bool isPublic = c.Decl is MethodDeclarationSyntax old && old.Modifiers.Any(SyntaxKind.PublicKeyword)
                            || (c.Property ?? c.Decl as BasePropertyDeclarationSyntax)?.Modifiers.Any(SyntaxKind.PublicKeyword) == true;
            // E1 + E2: Gom toàn bộ tên cần tra trong asset vào một lượt quét duy nhất; On<Action> chỉ xét trên MonoBehaviour khi có bằng chứng gọi theo tên
            if (c.Kind == "removed" && unityObject && !c.IsStatic)
            {
                if (monoBehaviour && !c.Thunked && c.PropName == null && IsOnPascalMethodName(c.Name))
                    monoOnCandidates.Add(c);
                if (isPublic || !c.Thunked)
                {
                    var savedCandidates = c.WholeProp ? new[] { "set_" + c.Name, "get_" + c.Name, c.Name } : new[] { c.Name };
                    savedCheckItems.Add((c, savedCandidates));
                    foreach (var scName in savedCandidates) wantSavedNames.Add(scName);
                }
            }
            stringToChange.TryAdd(c.Name, c);
            if (c.PropName != null)
            {
                stringToChange.TryAdd(c.PropName, c);
                if (c.WholeProp)
                {
                    stringToChange.TryAdd("get_" + c.PropName, c);
                    stringToChange.TryAdd("set_" + c.PropName, c);
                }
            }
        }

        if (wantSavedNames.Count > 0 || monoOnCandidates.Count > 0)
        {
            var assetScan = ScanAssetBindings(wantSavedNames, monoOnCandidates.Count > 0);
            if (assetScan.ScanError != null)
            {
                var firstChange = savedCheckItems.Count > 0 ? savedCheckItems[0].change : monoOnCandidates[0];
                string kindLabel = savedCheckItems.Count > 0 ? "Unity object" : "MonoBehaviour";
                throw new UnsupportedException($"removed / changed {firstChange.Display} on a {kindLabel}, and {assetScan.ScanError}: needs a full compile", Culprit.Of(firstChange));
            }
            foreach (var (c, savedCandidates) in savedCheckItems)
                foreach (var scName in savedCandidates)
                    if (assetScan.SavedWhere.TryGetValue(scName, out var where))
                        throw new UnsupportedException($"removed / changed {c.Display} on a Unity object, which {where} calls by name (UnityEvent / AnimationEvent): needs a full compile", Culprit.Of(c));
            if (monoOnCandidates.Count > 0 && assetScan.HasPlayerInputSendBroadcast)
            {
                foreach (var mc in monoOnCandidates)
                {
                    if (mc.Name is "OnDeviceLost" or "OnDeviceRegained" or "OnControlsChanged" or "OnPlayerJoined" or "OnPlayerLeft")
                        throw new UnsupportedException($"removed / changed {mc.Display} on a MonoBehaviour, which PlayerInput / PlayerInputManager (Send / Broadcast Messages) invokes by name: needs a full compile", Culprit.Of(mc));
                    string actName = mc.Name[2..];
                    if (assetScan.InputActionWhere.TryGetValue(actName, out var actFile))
                        throw new UnsupportedException($"removed / changed {mc.Display} on a MonoBehaviour, which PlayerInput (Send / Broadcast Messages) may invoke for action '{actName}' in {actFile}: needs a full compile", Culprit.Of(mc));
                    if (assetScan.UnresolvedActionAssetWhere != null)
                        throw new UnsupportedException($"removed / changed {mc.Display} on a MonoBehaviour while PlayerInput (Send / Broadcast Messages) in {assetScan.UnresolvedActionAssetWhere} references an InputActionAsset outside scanned project sources: needs a full compile", Culprit.Of(mc));
                }
            }
            if (wantSavedNames.Count > 0 && assetScan.BinaryAssetCount > 0)
                (r.Notes ??= new()).Add($"could not inspect {assetScan.BinaryAssetCount} binary serialized asset(s) (e.g. {assetScan.FirstBinaryAsset}) for UnityEvent / AnimationEvent bindings; use Force Text serialization to check them");
        }
        var names = removed.Select(x => x.change.PropName ?? x.change.Name).ToHashSet();
        var strings = new Regex("\"(" + string.Join("|", stringToChange.Keys.Select(Regex.Escape)) + ")\"");

        // cùng assembly: ngữ nghĩa trên bản kiểm nhanh
        CSharpCompilation real;
        Dictionary<string, SyntaxTree> realTrees;
        lock (checkLock)
        {
            if (!checks.TryGetValue(asm.Name, out var st) || st.Last == null)
                throw new UnsupportedException($"removed / changed {removed[0].change.Display}, but the quick check could not run to find remaining callers: needs a full compile");
            real = st.Last;
            realTrees = TreesByPath(real); // cây của chính bản kiểm Last
        }
        // vùng đã sửa (được vá cùng) của file đổi, theo cây của bản kiểm nhanh (cùng nội dung)
        var skip = new Dictionary<SyntaxTree, List<Microsoft.CodeAnalysis.Text.TextSpan>>();
        foreach (var (tree, changes, _) in changesByTree)
            if (realTrees.TryGetValue(tree.FilePath, out var rt) && rt.GetText().ContentEquals(tree.GetText()))
                skip[rt] = changes.Where(ch => ch.EmitsBody).SelectMany(ch => ch.ScopeNodes).Where(n => n != null).Select(n => n.Span).ToList();
        var editedOnlySkip = new Dictionary<SyntaxTree, List<Microsoft.CodeAnalysis.Text.TextSpan>>();
        if (userEditedSpans != null)
            foreach (var (fp, sp) in userEditedSpans)
                if (realTrees.TryGetValue(fp, out var ert))
                    editedOnlySkip[ert] = sp;
        bool anyNonThunked = removed.Any(x => !x.change.Thunked);
        static InvocationExpressionSyntax DynamicUnitySendMessage(SyntaxNode root, SemanticModel model, List<Change> monoOnCandidates)
        {
            foreach (var inv in root.DescendantNodes().OfType<InvocationExpressionSyntax>())
            {
                string mName = inv.Expression switch
                {
                    IdentifierNameSyntax id => id.Identifier.ValueText,
                    MemberAccessExpressionSyntax { Name: IdentifierNameSyntax id } => id.Identifier.ValueText,
                    MemberBindingExpressionSyntax { Name: IdentifierNameSyntax id } => id.Identifier.ValueText,
                    _ => null,
                };
                if (mName is not ("SendMessage" or "SendMessageUpwards" or "BroadcastMessage")) continue;
                var args = inv.ArgumentList?.Arguments ?? default;
                if (args.Count == 0) continue;
                var nameArg = args.FirstOrDefault(a => a.NameColon?.Name.Identifier.ValueText == "methodName") ?? args[0];
                var expr = nameArg.Expression;
                while (expr is ParenthesizedExpressionSyntax par) expr = par.Expression;
                if (expr == null || expr.IsKind(SyntaxKind.StringLiteralExpression)) continue;
                static string TryEvalStringConst(ExpressionSyntax e) => e switch
                {
                    LiteralExpressionSyntax lit when lit.IsKind(SyntaxKind.StringLiteralExpression) => lit.Token.ValueText,
                    ParenthesizedExpressionSyntax par => TryEvalStringConst(par.Expression),
                    BinaryExpressionSyntax bin when bin.IsKind(SyntaxKind.AddExpression)
                        && TryEvalStringConst(bin.Left) is string l && TryEvalStringConst(bin.Right) is string r => l + r,
                    _ => null,
                };
                if ((TryEvalStringConst(expr) ?? (model != null && model.GetConstantValue(expr) is { HasValue: true, Value: string cm } ? cm : null)) is string constMethod
                    && !monoOnCandidates.Any(mc => mc.Name == constMethod))
                    continue;
                if (model != null)
                {
                    var sInfo = model.GetSymbolInfo(inv);
                    var syms = sInfo.Symbol != null ? new[] { sInfo.Symbol } : sInfo.CandidateSymbols.ToArray();
                    if (syms.Length > 0 && !syms.OfType<IMethodSymbol>().Any(ms =>
                        ms.Parameters.Length > 0 && ms.Parameters[0].Type.SpecialType == SpecialType.System_String
                        && (ms.ContainingType?.ToDisplayString() == "UnityEngine.GameObject" || DerivesFrom(ms.ContainingType, "UnityEngine.Component"))))
                        continue;
                }
                return inv;
            }
            return null;
        }
        foreach (var t in real.SyntaxTrees)
        {
            var text = t.GetText().ToString();
            var where = Path.IsPathRooted(t.FilePath) ? Paths.Rel(t.FilePath) : t.FilePath;
            var sm = StringMention(strings, text);
            if (sm != null) FailChange(stringToChange[sm.Groups[1].Value], where, Line(text, sm.Index), "names it in a string (Invoke / SendMessage?)");
            if (monoOnCandidates.Count > 0 && (text.Contains("SendMessage", StringComparison.Ordinal) || text.Contains("BroadcastMessage", StringComparison.Ordinal)))
            {
                var dynInv = DynamicUnitySendMessage(t.GetRoot(), real.GetSemanticModel(t), monoOnCandidates);
                if (dynInv != null)
                {
                    int dLine = dynInv.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
                    throw new UnsupportedException($"removed / changed {monoOnCandidates[0].Display} on a MonoBehaviour, and {where}({dLine}) calls {dynInv.Expression} with a non-literal method name: needs a full compile", Culprit.Of(monoOnCandidates[0]));
                }
            }
            if (!names.Any(n => text.Contains(n, StringComparison.Ordinal))) continue;
            skip.TryGetValue(t, out var spans);
            editedOnlySkip.TryGetValue(t, out var userSpans);
            SemanticModel m = null;
            foreach (var tok in t.GetRoot().DescendantTokens())
            {
                if (!tok.IsKind(SyntaxKind.IdentifierToken) || !names.Contains(tok.ValueText) || tok.Parent is not SimpleNameSyntax sn) continue;
                if (tok.Parent.Parent is MethodDeclarationSyntax or PropertyDeclarationSyntax or VariableDeclaratorSyntax) continue; // khai báo, không phải chỗ gọi
                bool inPatched = spans != null && spans.Any(s => s.Contains(tok.Span));
                bool inUserEdited = userSpans != null && userSpans.Any(s => s.Contains(tok.Span));
                if (inPatched && (!anyNonThunked || inUserEdited)) continue;
                m ??= real.GetSemanticModel(t);
                var info = m.GetSymbolInfo(sn);
                foreach (var s in info.Symbol != null ? new[] { info.Symbol } : info.CandidateSymbols.ToArray())
                {
                    var orig = s is IMethodSymbol ms ? ms.ReducedFrom ?? ms : s;
                    if (orig is not (IMethodSymbol or IFieldSymbol or IPropertySymbol or IEventSymbol)) continue;
                    foreach (var (c, _) in removed)
                    {
                        string srcName = c.PropName ?? c.Name;
                        int accMode = c.PropName != null && !c.WholeProp ? (c.Name.StartsWith("set_", StringComparison.Ordinal) ? 2 : 1) : 0;
                        if (accMode == 2 && !MayWriteSite(sn) || accMode == 1 && IsSimpleWriteOnlySite(sn)) continue;
                        if (orig.Name == srcName && (chains[c].Contains(orig.ContainingType?.ToDisplayString() ?? "") || orig is IMethodSymbol { IsExtensionMethod: true }))
                        {
                            int line = tok.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
                            if (!inPatched)
                                FailChange(c, where, line, "(not edited) uses " + srcName);
                            if (!c.Thunked && !inUserEdited)
                                CheckNonThunkableSite(c, sn, Enclosing(sn), $"{where}({line})");
                        }
                    }
                }
            }
        }
        // Kiểm tra cả bản mốc của các file ĐÃ sửa: nếu trước khi sửa hàm không thunk được từng được lấy làm delegate (method group, +=),
        // delegate cũ đã đăng ký trước bản vá sẽ tiếp tục gọi hàm cũ trong DLL -> biên dịch đủ
        var nonThunkMethods = removed.Select(x => x.change).Where(c => !c.Thunked && c.Kind == "removed" && c.PropName == null).ToList();
        if (nonThunkMethods.Count > 0 && oldTreesByPath is { Count: > 0 })
        {
            var ntNames = nonThunkMethods.Select(c => c.Name).ToHashSet(StringComparer.Ordinal);
            CSharpCompilation oldComp = sharedOldComp;
            foreach (var (fp, ot) in oldTreesByPath)
            {
                var otext = TreeText(ot);
                if (!ntNames.Any(n => otext.Contains(n, StringComparison.Ordinal))) continue;
                SemanticModel om = null;
                foreach (var tok in ot.GetRoot().DescendantTokens())
                {
                    if (!tok.IsKind(SyntaxKind.IdentifierToken) || !ntNames.Contains(tok.ValueText) || tok.Parent is not SimpleNameSyntax osn) continue;
                    if (osn.Parent is MethodDeclarationSyntax or PropertyDeclarationSyntax or VariableDeclaratorSyntax) continue;
                    if (DirectInvocationOf(osn) != null || InNameof(osn)) continue;
                    if (oldComp == null)
                        oldComp = GetSharedOldComp(asm, null, real, realTrees, oldTreesByPath.Keys, ParseOptions(asm), null, oldTreesByPath, ref oldComp);
                    om ??= oldComp.GetSemanticModel(ot);
                    var oinfo = om.GetSymbolInfo(osn);
                    foreach (var sym in oinfo.Symbol != null ? new[] { oinfo.Symbol } : oinfo.CandidateSymbols.ToArray())
                    {
                        var orig = sym is IMethodSymbol oms ? oms.ReducedFrom ?? oms : sym;
                        if (orig is not IMethodSymbol) continue;
                        foreach (var c in nonThunkMethods)
                            if (orig.Name == c.Name && (chains[c].Contains(orig.ContainingType?.ToDisplayString() ?? "") || orig is IMethodSymbol { IsExtensionMethod: true }))
                            {
                                int oline = tok.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
                                throw new UnsupportedException($"changed / removed {c.Display}, which {Paths.Rel(fp)}({oline}) used as a delegate (method group): delegates created before the patch would keep calling the old method: needs a full compile", Culprit.Of(c));
                            }
                    }
                }
            }
        }
        // assembly tham chiếu assembly này: đã có DLL thì CrossRepatchSites đã dò theo ngữ nghĩa và buộc vá lại chỗ gọi (hoặc từ chối khi
        // không vá lại được); chưa có DLL thì vẫn quét chuỗi + chữ cho chắc
        foreach (var a in ctx.Assemblies.Where(a => a != asm && Editable(a) && a.References.Any(x => string.Equals(x, asm.Output, StringComparison.OrdinalIgnoreCase))))
        {
            CSharpCompilation refReal = null;
            Dictionary<string, SyntaxTree> refTrees = null;
            if (monoOnCandidates.Count > 0)
            {
                lock (checkLock)
                    if (checks.TryGetValue(a.Name, out var rst) && rst.Last != null)
                    {
                        refReal = rst.Last;
                        refTrees = refReal.SyntaxTrees.Where(t => !string.IsNullOrEmpty(t.FilePath))
                            .GroupBy(t => t.FilePath, StringComparer.OrdinalIgnoreCase)
                            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
                    }
            }
            foreach (var s in a.Sources)
            {
                if (!File.Exists(s)) continue;
                var text = TextOf(s);
                var sm = StringMention(strings, text);
                if (sm != null) FailChange(stringToChange[sm.Groups[1].Value], Paths.Rel(s), Line(text, sm.Index), "names it in a string (Invoke / SendMessage?)");
                if (monoOnCandidates.Count > 0 && (text.Contains("SendMessage", StringComparison.Ordinal) || text.Contains("BroadcastMessage", StringComparison.Ordinal)))
                {
                    SyntaxTree rt = null;
                    SemanticModel rm = null;
                    if (refTrees != null && refTrees.TryGetValue(s, out var foundTree))
                    {
                        rt = foundTree;
                        rm = refReal.GetSemanticModel(rt);
                    }
                    else
                    {
                        rt = CSharpSyntaxTree.ParseText(text, path: s);
                    }
                    var dynInv = DynamicUnitySendMessage(rt.GetRoot(), rm, monoOnCandidates);
                    if (dynInv != null)
                    {
                        int dLine = dynInv.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
                        throw new UnsupportedException($"removed / changed {monoOnCandidates[0].Display} on a MonoBehaviour, and {Paths.Rel(s)}({dLine}) calls {dynInv.Expression} with a non-literal method name: needs a full compile", Culprit.Of(monoOnCandidates[0]));
                    }
                }
                if (File.Exists(a.Output)) continue;
                foreach (var (c, _) in removed)
                {
                    string srcName = c.PropName ?? c.Name;
                    string typeShort = typeNames[c].Split('.').Last();
                    var mm = Regex.Match(text, @"\b" + Regex.Escape(srcName) + @"\b");
                    if (mm.Success && Regex.IsMatch(text, @"\b" + Regex.Escape(typeShort) + @"\b"))
                        FailChange(c, Paths.Rel(s), Line(text, mm.Index), $"(another assembly, not edited) mentions {typeShort} and {srcName}");
                }
            }
        }
        foreach (var (c, _) in removed)
        {
            if (c.Kind == "removedField") { r.Methods.Add("- field " + c.Display); continue; }
            if (c.DeclChange != null)
            {
                string disp = c.PropName != null ? c.TypeName + "::" + c.PropName : c.Display;
                if (!r.Methods.Contains("~ decl " + disp)) r.Methods.Add("~ decl " + disp);
                string note = c.PropName == null
                    ? c.Thunked
                        ? $"{disp}: {c.DeclChange}; re-patched {repatchedCallers} unedited caller(s); old entry point forwarded to the new method"
                        : $"{disp}: {c.DeclChange}; re-patched {repatchedCallers} unedited caller(s); the old entry point stays loaded until a full compile"
                    : $"{disp}: {c.DeclChange}; re-patched {repatchedCallers} unedited caller(s); the old accessor stays loaded until a full compile";
                r.Notes ??= new();
                if (!r.Notes.Contains(note)) r.Notes.Add(note);
                if (c.OldScopes?.Any(os => (os as MethodDeclarationSyntax)?.Modifiers.Any(SyntaxKind.AsyncKeyword) == true || Holder.ContainsYield(os)) == true)
                {
                    r.Coroutines ??= new();
                    if (!r.Coroutines.Contains(disp)) r.Coroutines.Add(disp);
                }
                continue;
            }
            r.Methods.Add("- method " + c.Display);
            (r.Notes ??= new()).Add($"{c.Display} was removed / changed: the old version stays loaded until a full compile; delegates created from it before (AddListener({c.Name})...) keep calling it");
        }
    }

    static int Line(string text, int index) => text.Take(index).Count(ch => ch == '\n') + 1;

    static void FailChange(Change c, string where, int line, string what) =>
        throw new UnsupportedException($"removed / changed {c.Display}, and {where}({line}) {what}: its compiled code would keep calling the old method: needs a full compile", Culprit.Of(c));

    // Mọi kiểu trong DLL của asm và các assembly tham chiếu nó mà bằng hoặc kế thừa từ dllType và có cài interface
    IEnumerable<INamedTypeSymbol> SubTypesWithInterfaces(AsmInfo asm, CSharpCompilation dllComp, INamedTypeSymbol dllType)
    {
        static bool DerivesOrSame(INamedTypeSymbol t, INamedTypeSymbol target)
        {
            for (var b = t; b != null; b = b.BaseType)
                if (SymbolEqualityComparer.Default.Equals(b.OriginalDefinition, target.OriginalDefinition)) return true;
            return false;
        }
        static IEnumerable<INamedTypeSymbol> WalkNs(INamespaceSymbol ns)
        {
            foreach (var t in ns.GetTypeMembers())
            {
                yield return t;
                foreach (var nt in WalkNested(t)) yield return nt;
            }
            foreach (var sub in ns.GetNamespaceMembers())
                foreach (var t in WalkNs(sub)) yield return t;
        }
        static IEnumerable<INamedTypeSymbol> WalkNested(INamedTypeSymbol t)
        {
            foreach (var n in t.GetTypeMembers())
            {
                yield return n;
                foreach (var nn in WalkNested(n)) yield return nn;
            }
        }
        if (dllType.ContainingAssembly != null)
            foreach (var t in WalkNs(dllType.ContainingAssembly.GlobalNamespace))
                if (!t.AllInterfaces.IsEmpty && DerivesOrSame(t, dllType)) yield return t;
        if (dllType.DeclaredAccessibility == Accessibility.Private) yield break;
        foreach (var other in ctx.Assemblies.Where(a => a != asm && Editable(a) && File.Exists(a.Output)
                     && a.References.Any(x => string.Equals(x, asm.Output, StringComparison.OrdinalIgnoreCase))))
        {
            var oComp = Template(other);
            var oRef = oComp.References.FirstOrDefault(r => PathOf(r) is string p && string.Equals(p, other.Output, StringComparison.OrdinalIgnoreCase));
            if (oRef != null && oComp.GetAssemblyOrModuleSymbol(oRef) is IAssemblySymbol oAsm)
                foreach (var t in WalkNs(oAsm.GlobalNamespace))
                    if (!t.AllInterfaces.IsEmpty && DerivesOrSame(t, dllType)) yield return t;
        }
    }

    // tên thành viên bị xóa trong một chuỗi (Invoke / SendMessage có thể gọi theo tên); bỏ qua [FormerlySerializedAs("tên cũ")]: chỉ Unity đọc
    static System.Text.RegularExpressions.Match StringMention(System.Text.RegularExpressions.Regex strings, string text)
    {
        foreach (System.Text.RegularExpressions.Match m in strings.Matches(text))
        {
            var before = text.Substring(Math.Max(0, m.Index - 80), Math.Min(80, m.Index)).TrimEnd();
            if (before.EndsWith("(") && before[..^1].TrimEnd().EndsWith("FormerlySerializedAs", StringComparison.Ordinal)) continue;
            // ""Tên"" trong chuỗi verbatim (@"...""Step""...", ví dụ mã shader nhúng) là dấu nháy thoát bên trong một chuỗi dài, không phải
            // chuỗi có giá trị đúng bằng tên. Chuỗi raw """Tên""" (ba nháy) vẫn tính.
            int s = m.Index, e = m.Index + m.Length;
            bool oneQuoteBefore = s >= 1 && text[s - 1] == '"' && (s < 2 || text[s - 2] != '"');
            bool oneQuoteAfter = e < text.Length && text[e] == '"' && (e + 1 >= text.Length || text[e + 1] != '"');
            if (oneQuoteBefore && oneQuoteAfter) continue;
            return m;
        }
        return null;
    }
}
