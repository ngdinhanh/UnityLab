// Viết hàm đã sửa thành hàm static trong một class phụ ("holder"), nhận @this có KIỂU GỐC (từ Assembly-CSharp đã nạp):
//   void Update() { hp -= Speed(); Register(this); }
//   -> internal static void __hr3_0_Update(global::Ns.Player @this) { @this.hp -= @this.Speed(); Register(@this); }
// Nhờ vậy mọi kiểu trong bản vá đều là kiểu gốc: truyền @this cho code khác, so sánh, ép kiểu... đều đúng như code gốc.
// Lambda / async / iterator trong thân hàm do trình biên dịch tự sinh vào class phụ. Thành viên private của kiểu gốc truy cập
// được nhờ cờ IgnoreAccessibility của Roslyn (lúc biên dịch) và bit skip_visibility của Mono (lúc chạy, HotPatch.cs).
// Tên nào là thành viên của class được hỏi từ SemanticModel của file mới biên dịch kèm assembly gốc ("self").
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using static Microsoft.CodeAnalysis.CSharp.SyntaxFactory;

namespace HotPatch;

sealed class HolderMethod
{
    public Change Change;
    public string HolderType;   // tên đầy đủ của class phụ (Ns.__HotPatch3_Player)
    public string Name;         // tên hàm thay thế
    public IMethodSymbol Self;  // symbol của hàm trong file mới (để tìm hàm gốc cùng chữ ký)
    public bool Body;           // thân của hàm gốc được điều phối (override mới): không vá vào đâu
    public bool IsThunk;        // thunk chuyển tiếp từ hàm cũ trong DLL sang hàm mới đổi khai báo (void -> T, instance -> static)
    public string ImplName;     // khi hàm mới có stub nối thế hệ: tên hàm _impl chứa thân thật (Verify.HolderBindings kiểm hàm này)
    public List<string> TypeArgs; // hàm của class generic: kiểu đóng (tên kèm assembly) để Unity lấy mã dùng chung mà vá
    public DllLambda Lambda;      // hàm thay thế cho hàm lambda gốc trong DLL (Lambdas.cs): vá theo token của nó
    public string MustDetourReason; // khác null: lambda bắt buộc phải detour được (C2), biên dịch lỗi thì biên dịch đủ chứ không bỏ qua
    public bool SwapAbi;          // true: hàm instance của struct trả về struct > 8 byte (cần x64 trampoline xchg rcx, rdx)
}

static partial class Holder
{
    // khóa của một khai báo (cây + vị trí): so khai báo field mới với DeclaringSyntaxReferences của symbol
    public static string NodeKey(SyntaxNode n) => n.SyntaxTree.FilePath + "@" + n.SpanStart;

    // Sinh mã nguồn class phụ cho các thay đổi của MỘT file. -> mã nguồn + danh sách hàm thay thế
    // addedFields: field mới của MỌI file đang vá (NodeKey -> thay đổi): hàm sửa ở file này có thể dùng field thêm ở file khác
    // addedMethodNames: tên các hàm mới của mọi file đang vá (chặn gọi chúng qua tên: Invoke / StartCoroutine / SendMessage...)
    // Đặt tên trước cho mọi file đang vá (số đếm chung, nên tên không trùng giữa các file): hàm / accessor MỚI được code đã vá ở bất kỳ
    // file / class nào gọi thẳng bằng tên đầy đủ global::Ns.__HotPatchN_i_Kiểu.__hrN_k_Tên (trước đây chỉ gọi được từ cùng class phụ, nên
    // gọi hàm mới của class khác -> bản vá biên dịch theo DLL cũ: lỗi -> biên dịch đủ, hoặc tệ hơn gắn nhầm overload cũ).
    internal readonly record struct ParamRenamedFamily(string Name, string OwnerMeta, string ExtRecvMeta, bool ExtOpenTypeParam);

    internal static string TypeMetaName(ITypeSymbol t)
    {
        if (t is INamedTypeSymbol nt)
        {
            var od = nt.OriginalDefinition;
            return od.ContainingType != null ? TypeMetaName(od.ContainingType) + "+" + od.MetadataName
                : od.ContainingNamespace is { IsGlobalNamespace: false } ns ? ns.ToDisplayString() + "." + od.MetadataName : od.MetadataName;
        }
        if (t is IArrayTypeSymbol at && TypeMetaName(at.ElementType) is string em) return em + "[]";
        return null;
    }

    internal static bool ContainsTypeParam(ITypeSymbol t) => t switch
    {
        ITypeParameterSymbol => true,
        IArrayTypeSymbol at => ContainsTypeParam(at.ElementType),
        INamedTypeSymbol nt => nt.TypeArguments.Any(ContainsTypeParam) || nt.ContainingType != null && ContainsTypeParam(nt.ContainingType),
        _ => false,
    };

    public sealed class Names
    {
        public readonly Dictionary<SyntaxNode, string> Method = new();               // khai báo -> tên hàm thay thế
        public readonly Dictionary<SyntaxNode, string> Global = new();               // khai báo hàm / accessor mới -> global::...Holder.Method
        public Dictionary<string, string> GlobalById;                                // ID tài liệu hàm / accessor mới ở assembly khác -> global::...Holder.Method
        public readonly Dictionary<(SyntaxTree, string), string> HolderOf = new();   // (cây, kiểu) -> tên class phụ (không namespace)
        public readonly Dictionary<SyntaxNode, string> Full = new();                 // mọi thay đổi -> global::Ns.Holder.Method
        public readonly Dictionary<SyntaxNode, string> Body = new();                 // hàm gốc được điều phối -> tên hàm chứa thân của nó
        public readonly Dictionary<SyntaxNode, string> BaseDirect = new();           // base.X() gọi thẳng: thân hàm được điều phối, hàm mới
        public Dictionary<string, string> BaseDirectById;                            // ID tài liệu thân hàm gốc ở assembly cha (override liên assembly)
        public Dictionary<SyntaxNode, List<Change>> Dispatch = new();                // hàm gốc -> override mới (Override.cs)
        public Dictionary<SyntaxNode, List<CrossOverrideSlot>> CrossDispatch = new();// hàm gốc -> override liên assembly ở assembly con
        public readonly List<(CrossOverrideSlot slot, List<(string typeName, string fullMethod)> targets)> CrossOverrideEmit = new(); // lớp trợ giúp điều phối sinh trong assembly con
        public Dictionary<string, string> ConstLits;                                 // const / thành viên enum đổi giá trị -> giá trị mới (Consts.cs)
        public HashSet<string> ChangedDefaults;                                      // hàm có giá trị mặc định đổi (Consts.cs)
        public readonly Dictionary<SyntaxNode, string> Redirect = new();             // hàm generic M<T> hoặc static của class generic chuyển hướng -> global::...Holder.Method
        public Dictionary<string, string> RedirectById;                              // ID tài liệu hàm generic chuyển hướng ở assembly khác -> global::...Holder.Method
        public readonly Dictionary<SyntaxNode, string> ParamRenamed = new();         // hàm chỉ đổi tên tham số (detour tại chỗ) -> global::...Holder.Method cho chỗ gọi dùng đối số đặt tên
        public readonly List<(string slotKey, string holderFq, string implName)> ChainSlots = new(); // khe nối thế hệ cho hàm mới / đổi khai báo
        public readonly List<StoredSlot> EmittedSlots = new();                       // thông tin các khe nối thế hệ đã phát (C3)
        public HashSet<SyntaxNode> NonThunkedAdded;                                  // hàm / accessor đổi khai báo không có thunk từ điểm vào cũ (C2)
        public HashSet<string> NonThunkedDocIds;                                     // ID tài liệu hàm / accessor đổi khai báo không có thunk ở assembly khác (C2)
        public HashSet<string> NonThunkedOldNames;                                   // tên cũ của thành viên xóa / đổi khai báo không có thunk (C2)
        public HashSet<SyntaxNode> UnchainedDeclChanges;                             // hàm / accessor đổi khai báo không nối thế hệ được (L3)
        public HashSet<string> UnchainedDocIds;                                      // ID tài liệu hàm / accessor như trên ở assembly khác (L3)
        public List<ParamRenamedFamily> ParamRenamedFamilies;                        // họ hàm có đổi tên tham số theo tên metadata kiểu chứa / extension (D2, F1, Nhỏ 2)
        public HashSet<string> ParamRenamedFastNames;                                // tập tên nhanh để lọc trước khi so kiểu của ParamRenamedFamilies
        public HashSet<string> ParamRenamedDocIds;                                   // ID tài liệu hàm đổi tên tham số ở assembly khác
        public HashSet<string> ParamRenamedOldNames;                                 // tên hàm đổi tên tham số (cho kiểm tra lambda bị xóa trong OldScopes, C2)
        public readonly HashSet<SyntaxNode> EscapedDecls = new();                    // khai báo slot mới được tham chiếu từ lambda / delegate / async / iterator (D3)
        public readonly HashSet<string> EscapedDocIds = new(StringComparer.Ordinal); // ID tài liệu slot mới ở assembly khác thoát ra ngoài (D3)
        public readonly List<HotFieldView> FieldViews = new();                       // field mới serialize: hàm đọc / ghi cho Inspector (HotInspector.cs)
        public readonly Dictionary<string, string> FieldInits = new();               // NodeKey(fieldDecl) -> global::Ns.__hrFieldInitN_k.I (khởi tạo field trong class generic)
        public readonly Dictionary<SyntaxNode, string> FieldInitDecls = new();       // fieldDecl -> global::Ns.__hrFieldInitN_k.I (cho EvalPatched)
        public int FieldSeq;
    }

    public static Names Plan(List<(SyntaxTree tree, List<Change> changes, string rel)> files, long seq, Dictionary<SyntaxNode, List<Change>> dispatch = null)
    {
        var n = new Names { Dispatch = dispatch ?? new() };
        int k = 0, h = 0;
        foreach (var (tree, all, _) in files)
        {
            foreach (var fc in all.Where(c => c.Kind == "field" && c.Added && !c.Const && c.Decl != null))
            {
                var initVal = (fc.Decl as VariableDeclaratorSyntax)?.Initializer?.Value ?? (fc.Decl as PropertyDeclarationSyntax)?.Initializer?.Value;
                if (initVal == null) continue;
                if (!fc.Decl.Ancestors().OfType<TypeDeclarationSyntax>().Any(td => td.TypeParameterList?.Parameters.Count > 0)) continue;
                var td0 = fc.Decl.Ancestors().OfType<BaseTypeDeclarationSyntax>().First();
                var ns0 = string.Join(".", td0.Ancestors().OfType<BaseNamespaceDeclarationSyntax>().Reverse().Select(x => x.Name.ToString()));
                string cls = $"__hrFieldInit{seq}_{n.FieldSeq++}";
                string fullInit = "global::" + (ns0 == "" ? "" : ns0 + ".") + cls + ".I";
                n.FieldInits[NodeKey(fc.Decl)] = fullInit;
                n.FieldInitDecls[fc.Decl] = fullInit;
            }
            var changes = all.Where(c => c.Kind is not ("field" or "const" or "defaults" or "access" or "typeMod")).ToList();
            foreach (var g in changes.GroupBy(c => c.TypeName))
            {
                var typeDecl = g.First().Decl.AncestorsAndSelf().OfType<BaseTypeDeclarationSyntax>().First();
                n.HolderOf[(tree, g.Key)] = $"__HotPatch{seq}_{h++}_{typeDecl.Identifier.Text}";
            }
            foreach (var c in changes)
            {
                var m = n.Method[c.Decl] = $"__hr{seq}_{k++}_{c.Name.Replace('.', '_')}"; // .ctor -> _ctor
                var typeDecl = c.Decl.AncestorsAndSelf().OfType<BaseTypeDeclarationSyntax>().First();
                var ns = string.Join(".", typeDecl.Ancestors().OfType<BaseNamespaceDeclarationSyntax>().Reverse().Select(x => x.Name.ToString()));
                var full = n.Full[c.Decl] = "global::" + (ns == "" ? "" : ns + ".") + n.HolderOf[(tree, c.TypeName)] + "." + m;
                if (c.Redirect) n.Redirect[c.Decl] = full;
                if (c.ParamNamesChanged) n.ParamRenamed[c.Decl] = full;
                if (!c.Added) continue;
                n.BaseDirect[c.Decl] = full;                 // base.HàmMới(): gọi thẳng (không ảo) như IL `call`
                if (!c.Override && !c.Redirect) n.Global[c.Decl] = full; // override mới: gọi ảo; generic helper: gọi qua Redirect
            }
        }
        foreach (var (decl, _) in n.Dispatch)
        {
            if (!n.Full.TryGetValue(decl, out var full)) continue;
            var name = files.SelectMany(x => x.changes).First(c => c.Decl == decl).Name;
            var body = n.Body[decl] = $"__hr{seq}_{k++}_{name}";
            n.BaseDirect[decl] = full[..(full.LastIndexOf('.') + 1)] + body; // base.M() trong override mới: thân gốc, không điều phối lại
        }
        return n;
    }

    public sealed class TraceWrap
    {
        public string TypeName;
        public string MemberKey;
        public int Id;
        public bool CaptureArgs;
        public string Expr;
        public string Namespace;
    }

    public static (string text, List<HolderMethod> methods) Build(SyntaxTree tree, SemanticModel model, List<Change> allChanges, long seq, string relPath,
        Dictionary<string, Change> addedFields, HashSet<string> allAdded, HashSet<string> addedMethodNames, Names plan, CSharpCompilation dll,
        Func<IReadOnlyList<IAssemblySymbol>> scan = null, // assembly cần dò lớp con của class generic (này + assembly tham chiếu nó); null: không dò
        Func<string, (List<List<string>> found, string why)> instances = null, // tên metadata kiểu generic -> mọi bản đóng (GenericInst.Find); null: không dò
        LambdaContext lambdas = null,
        TraceWrap trace = null,
        HashSet<Microsoft.CodeAnalysis.Text.TextSpan> headerReboundLambdaSpans = null,
        Func<SyntaxTree, SemanticModel> getOldModel = null,
        bool allowSwapAbi = false)
    {
        var changes = allChanges.Where(c => c.Kind is not ("field" or "const" or "defaults" or "access" or "typeMod")).ToList(); // field mới / const đổi / giá trị mặc định đổi / typeMod: không sinh hàm thay thế
        var methods = new List<HolderMethod>();
        var byType = changes.GroupBy(c => c.TypeName).ToList();
        var names = plan.Method;
        var addedDecls = new HashSet<SyntaxNode>(changes.Where(c => c.Added && !c.Override).Select(c => c.Decl)); // override mới: gọi ảo, không gọi thẳng

        var root = (CompilationUnitSyntax)tree.GetRoot();
        var sb = new StringBuilder();
        sb.Append(Patcher.ActiveDirectivesText(root));
        sb.AppendLine("#pragma warning disable");
        foreach (var e in root.Externs) sb.AppendLine(e.ToString());
        foreach (var u in root.Usings) sb.AppendLine(u.ToString());

        foreach (var group in byType)
        {
            var typeDecl = group.First().Decl.AncestorsAndSelf().OfType<BaseTypeDeclarationSyntax>().First();
            var self = model.GetDeclaredSymbol(typeDecl) as INamedTypeSymbol ?? throw new UnsupportedException("could not resolve type " + group.Key);
            // class phụ nằm trong cùng chuỗi namespace (kèm using của từng namespace) để tên kiểu tìm ra y như trong file gốc
            var nsChain = typeDecl.Ancestors().OfType<BaseNamespaceDeclarationSyntax>().Reverse().ToList();
            string holderName = plan.HolderOf[(tree, group.Key)];
            string nsName = string.Join(".", nsChain.Select(n => n.Name.ToString()));
            foreach (var ns in nsChain)
            {
                sb.Append("namespace ").Append(ns.Name).AppendLine(" {");
                foreach (var e in ns.Externs) sb.AppendLine(e.ToString());
                foreach (var u in ns.Usings) sb.AppendLine(u.ToString());
            }
            sb.Append("internal static class ").Append(holderName).AppendLine(" {");
            var thunks = new ThunkSink { Seq = seq };
            bool emittedCrossBinder = false;
            foreach (var c in group)
            try
            {
                bool hostAsyncOrIter = (c.Decl as MethodDeclarationSyntax)?.Modifiers.Any(SyntaxKind.AsyncKeyword) == true
                                       || c.Decl != null && ContainsYield(c.Decl);
                BodyRewriter MkModel(SemanticModel sm, bool inst) => new BodyRewriter(sm, self, inst, c.IsStruct && inst, names)
                {
                    AddedSet = addedDecls, AddedFields = addedFields, AllAdded = allAdded, Thunks = thunks, AddedMethodNames = addedMethodNames,
                    Global = plan.Global, GlobalById = plan.GlobalById, Dll = dll, BaseDirect = plan.BaseDirect, BaseDirectById = plan.BaseDirectById, Redirect = plan.Redirect, RedirectById = plan.RedirectById, ParamRenamed = plan.ParamRenamed,
                    ParamRenamedFamilies = plan.ParamRenamedFamilies, ParamRenamedFastNames = plan.ParamRenamedFastNames, ParamRenamedDocIds = plan.ParamRenamedDocIds,
                    NonThunkedAdded = plan.NonThunkedAdded, NonThunkedDocIds = plan.NonThunkedDocIds,
                    UnchainedDeclChanges = plan.UnchainedDeclChanges, UnchainedDocIds = plan.UnchainedDocIds,
                    EscapedDecls = plan.EscapedDecls, EscapedDocIds = plan.EscapedDocIds,
                    HostIsAsyncOrIterator = hostAsyncOrIter,
                    ConstLits = plan.ConstLits, ChangedDefaults = plan.ChangedDefaults, FieldInits = plan.FieldInits,
                    // tên thành viên gốc: hàm -> tên hàm, accessor / property => -> tên property (như trình biên dịch điền [CallerMemberName])
                    CallerMember = c.Property switch { PropertyDeclarationSyntax pp => pp.Identifier.Text, EventDeclarationSyntax ee => ee.Identifier.Text, IndexerDeclarationSyntax => "Item", _ => null }
                                   ?? (c.Decl as PropertyDeclarationSyntax)?.Identifier.Text ?? (c.Decl is IndexerDeclarationSyntax ? "Item" : null) ?? (c.Kind == "ctor" ? ".ctor" : c.Name),
                    CallerFile = CallerPath(tree.FilePath),
                };
                BodyRewriter Mk(bool inst) => MkModel(model, inst);
                var rw = Mk(!c.IsStatic);
                var itemTrace = trace != null && !c.Added && c.TypeName == trace.TypeName && c.MemberKey == trace.MemberKey ? trace : null;
                Func<SemanticModel, BodyRewriter> mkSpec = itemTrace != null ? sm => MkModel(sm, !c.IsStatic) : null;
                string holderType = nsName == "" ? holderName : nsName + "." + holderName;
                // lambda trong phần đã sửa: vá thẳng hàm lambda gốc (delegate đã đăng ký từ trước chạy code mới, Lambdas.cs)
                if (lambdas != null && (!c.Added || c.OldScopes != null))
                {
                    bool movedDiffHeader = c.OldScopes is { Count: > 0 } && c.OldScopes[0].SyntaxTree != tree
                                           && Patcher.FileHeaderKey(c.OldScopes[0].SyntaxTree.GetRoot()) != Patcher.FileHeaderKey(root);
                    sb.Append(LambdaDetours(c, lambdas, model, self, Mk, holderType, relPath, seq, methods,
                        movedDiffHeader, headerReboundLambdaSpans, plan.NonThunkedOldNames, plan.ParamRenamedOldNames, getOldModel));
                    if (itemTrace == null)
                        sb.Append(StateMachineDetour(c, lambdas, model, self, Mk, holderType, relPath, seq, methods));
                }
                if (plan.Body.TryGetValue(c.Decl, out var bodyName))
                {
                    // hàm gốc có override mới (cùng assembly hoặc liên assembly): thân -> bodyName, tên vá -> hàm điều phối
                    sb.Append(Method(c, rw, bodyName, relPath, out var baseSym, detourOnly: false, trace: itemTrace, mkSpec: mkSpec));
                    if (rw.Unsupported != null) throw new UnsupportedException($"{c.Display}: {rw.Unsupported}");
                    plan.CrossDispatch.TryGetValue(c.Decl, out var crossSlots);
                    if (crossSlots is { Count: > 0 } && !emittedCrossBinder)
                    {
                        emittedCrossBinder = true;
                        sb.AppendLine("#line hidden");
                        sb.AppendLine("static T __BindCross<T>(string typeName) where T : class {");
                        sb.AppendLine("  foreach (var a in global::System.AppDomain.CurrentDomain.GetAssemblies()) {");
                        sb.AppendLine("    if (a == null || a.IsDynamic) continue;");
                        sb.AppendLine("    var t = a.GetType(typeName, false);");
                        sb.AppendLine("    if (t == null) continue;");
                        sb.AppendLine("    var m = t.GetMethod(\"Dispatch\", global::System.Reflection.BindingFlags.Static | global::System.Reflection.BindingFlags.Public | global::System.Reflection.BindingFlags.NonPublic);");
                        sb.AppendLine("    if (m != null) return global::System.Delegate.CreateDelegate(typeof(T), m, false) as T;");
                        sb.AppendLine("  }");
                        sb.AppendLine("  return null;");
                        sb.AppendLine("}");
                    }
                    sb.Append(Dispatcher(baseSym, names[c.Decl], bodyName, plan.Dispatch[c.Decl], plan, crossSlots));
                    methods.Add(new HolderMethod { Change = c, HolderType = holderType, Name = names[c.Decl], Self = baseSym });
                    methods.Add(new HolderMethod { Change = c, HolderType = holderType, Name = bodyName, Self = baseSym, Body = true });
                    continue;
                }
                if (c.Redirect)
                {
                    if (itemTrace != null) throw new UnsupportedException($"{c.Display}: generic methods are not supported by trace");
                    // hàm generic M<T> hoặc hàm static của kiểu generic C<T>.M(): bản generic thật, chỗ gọi (đã buộc vá lại) gọi thẳng nó; không vá vào hàm gốc
                    var ms = model.GetDeclaredSymbol((MethodDeclarationSyntax)c.Decl) ?? throw new UnsupportedException($"{c.Display}: could not resolve the generic method");
                    if (ms.Parameters.Any(p => p.RefKind != RefKind.None)) throw new UnsupportedException($"{c.Display}: ref / out / in parameter in a generic method");
                    if (ms.ReturnsByRef || ms.ReturnsByRefReadonly) throw new UnsupportedException($"{c.Display}: ref return in a generic method");
                    var allTps = ChainTypeParams(self).Concat(ms.TypeParameters).ToList();
                    if (allTps.Select(t => t.Name).Distinct().Count() != allTps.Count)
                        throw new UnsupportedException($"{c.Display}: nested generic types / method reuse a type parameter name");
                    var shape = new GenericShape { TypeParams = "<" + string.Join(", ", allTps.Select(t => t.Name)) + ">", Constraints = ConstraintText(c, allTps) };
                    sb.Append(Method(c, rw, names[c.Decl], relPath, out var rs, gen: shape));
                    if (rw.Unsupported != null) throw new UnsupportedException($"{c.Display}: {rw.Unsupported}");
                    methods.Add(new HolderMethod { Change = c, HolderType = holderType, Name = names[c.Decl], Self = rs, Body = true });
                    continue;
                }
                if (c.InGeneric)
                {
                    if (itemTrace != null) throw new UnsupportedException($"{c.Display}: methods inside generic types are not supported by trace");
                    // hàm của class generic: thân generic (_g) + hàm điều phối không generic làm đích vá (GenericMethod)
                    sb.Append(GenericMethod(c, rw, names[c.Decl], relPath, "global::" + holderType, dll, scan, instances, out var gSym, out var targets));
                    if (rw.Unsupported != null) throw new UnsupportedException($"{c.Display}: {rw.Unsupported}");
                    foreach (var (dn, typeArgs) in targets) // mỗi nhóm mã máy (bản kiểu giá trị) một đích vá
                        methods.Add(new HolderMethod { Change = c, HolderType = holderType, Name = dn, Self = gSym, TypeArgs = typeArgs });
                    methods.Add(new HolderMethod { Change = c, HolderType = holderType, Name = names[c.Decl] + "_g", Self = gSym, Body = true });
                    continue;
                }
                var preSym = PreResolveSym(model, c);
                bool chain = c.Added && !c.Override && preSym != null && CanChainMethod(c, preSym, self);
                string emitName = chain ? names[c.Decl] + "_impl" : names[c.Decl];
                sb.Append(Method(c, rw, emitName, relPath, out var selfSym, out bool swapAbi, detourOnly: !c.Added && !c.Override, trace: itemTrace, mkSpec: mkSpec, allowSwapAbi: allowSwapAbi));
                if (rw.Unsupported != null) throw new UnsupportedException($"{c.Display}: {rw.Unsupported}");
                if (chain)
                {
                    sb.Append(ChainStub(c, selfSym, self, rw, names[c.Decl], emitName, seq, out var slotKey));
                    plan.ChainSlots.Add((slotKey, "global::" + holderType, emitName));
                    string FQSlot(ITypeSymbol t) => t.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
                    plan.EmittedSlots.Add(new StoredSlot
                    {
                        Key = slotKey,
                        Display = c.DeclChange != null && c.Property is PropertyDeclarationSyntax spp ? c.TypeName + "::" + spp.Identifier.Text : c.Display,
                        TypeName = c.TypeName,
                        MethodName = selfSym.Name,
                        IsStatic = selfSym.IsStatic,
                        ReturnType = selfSym.ReturnsVoid ? "void" : FQSlot(selfSym.ReturnType),
                        ParamTypes = selfSym.Parameters.Select(p => FQSlot(p.Type)).ToList(),
                        DeclNode = c.Decl,
                        DocId = DocId(selfSym),
                    });
                }
                // cài interface tường minh: tên của symbol chính là tên trong DLL ("System.IDisposable.Dispose", "Ns.IFoo<System.Int32>.M")
                if (c.Iface) c.MetaName = selfSym.Name;
                methods.Add(new HolderMethod { Change = c, HolderType = holderType, Name = names[c.Decl], ImplName = chain ? emitName : null, Self = selfSym, SwapAbi = swapAbi });
                if (c.Added && c.ThunkTarget != null)
                {
                    sb.Append(ThunkMethod(c, c.ThunkTarget, selfSym, self, names[c.Decl]));
                    methods.Add(new HolderMethod { Change = c, HolderType = holderType, Name = names[c.Decl] + "_thunk", Self = c.ThunkTarget, IsThunk = true });
                }
            }
            catch (UnsupportedException e) when (e.Culprit == null) { e.Culprit = Culprit.Of(c); throw; }
            sb.AppendLine("#line default");
            foreach (var t in thunks.Code) sb.AppendLine(t);
            sb.AppendLine("}");
            foreach (var _ in nsChain) sb.AppendLine("}");
        }
        sb.Append(FieldInitHelpers(tree, model, allChanges, seq, addedFields, allAdded, addedMethodNames, plan, dll));
        sb.Append(FieldReaders(tree, model, allChanges, seq, addedFields, allAdded, addedMethodNames, plan, dll));
        return (sb.ToString(), methods);
    }

    internal static bool IsGenericChain(INamedTypeSymbol t)
    {
        for (var x = t; x != null; x = x.ContainingType)
            if (x.IsGenericType) return true;
        return false;
    }

    internal static List<ITypeParameterSymbol> ChainTypeParams(INamedTypeSymbol defType)
    {
        var tps = new List<ITypeParameterSymbol>();
        for (var x = defType; x != null; x = x.ContainingType) tps.InsertRange(0, x.TypeParameters);
        return tps;
    }

    internal static string DocId(IMethodSymbol m)
    {
        if (m == null) return null;
        var orig = (m.ReducedFrom ?? m).OriginalDefinition;
        if (orig.GetDocumentationCommentId() is { Length: > 0 } id) return id;
        if (orig.AssociatedSymbol?.OriginalDefinition.GetDocumentationCommentId() is { Length: > 0 } pid)
            return pid + "#" + orig.MethodKind;
        return null;
    }

    static bool IsInUnsafeScope(SyntaxNode n) =>
        n != null && n.AncestorsAndSelf().OfType<MemberDeclarationSyntax>().Any(d => d.Modifiers.Any(SyntaxKind.UnsafeKeyword));

    // Hàm khởi tạo generic cho field / auto-property mới có biểu thức khởi tạo trong class generic (hoặc class lồng trong class generic):
    // chỗ dùng ngoài class generic không thấy tham số kiểu T nên gọi thẳng hàm generic I<T1,...>() đã biên dịch trong đúng ngữ cảnh của kiểu gốc
    static string FieldInitHelpers(SyntaxTree tree, SemanticModel model, List<Change> allChanges, long seq, Dictionary<string, Change> addedFields,
        HashSet<string> allAdded, HashSet<string> addedMethodNames, Names plan, CSharpCompilation dll)
    {
        var sb = new StringBuilder();
        foreach (var c in allChanges.Where(c => c.Kind == "field" && c.Added && !c.Const && c.Decl != null && plan.FieldInitDecls.ContainsKey(c.Decl)))
        {
            var sym = model.GetDeclaredSymbol(c.Decl);
            if (sym is not (IFieldSymbol or IPropertySymbol)) continue;
            var defOwner = sym.ContainingType;
            var defType = sym is IFieldSymbol fs ? fs.Type : ((IPropertySymbol)sym).Type;
            var tps = ChainTypeParams(defOwner);
            if (tps.Count == 0) continue;
            if (tps.Select(t => t.Name).Distinct().Count() != tps.Count)
                throw new UnsupportedException($"{c.Display}: nested generic types reuse a type parameter name", Culprit.Of(c));
            string constraints;
            try { constraints = ConstraintText(c, tps); }
            catch (UnsupportedException e) when (e.Culprit == null) { e.Culprit = Culprit.Of(c); throw; }

            var initVal = (c.Decl as VariableDeclaratorSyntax)?.Initializer?.Value ?? (c.Decl as PropertyDeclarationSyntax)?.Initializer?.Value;
            if (initVal == null) continue;
            var thunks = new ThunkSink { Seq = seq };
            var rw = new BodyRewriter(model, defOwner, false, false, plan.Method)
            {
                AddedSet = new HashSet<SyntaxNode>(), AddedFields = addedFields, AllAdded = allAdded, Thunks = thunks, AddedMethodNames = addedMethodNames,
                Global = plan.Global, GlobalById = plan.GlobalById, Dll = dll, BaseDirect = plan.BaseDirect, BaseDirectById = plan.BaseDirectById, Redirect = plan.Redirect, RedirectById = plan.RedirectById, ParamRenamed = plan.ParamRenamed,
                ParamRenamedFamilies = plan.ParamRenamedFamilies, ParamRenamedFastNames = plan.ParamRenamedFastNames, ParamRenamedDocIds = plan.ParamRenamedDocIds,
                NonThunkedAdded = plan.NonThunkedAdded, NonThunkedDocIds = plan.NonThunkedDocIds,
                UnchainedDeclChanges = plan.UnchainedDeclChanges, UnchainedDocIds = plan.UnchainedDocIds,
                EscapedDecls = plan.EscapedDecls, EscapedDocIds = plan.EscapedDocIds,
                ConstLits = plan.ConstLits, ChangedDefaults = plan.ChangedDefaults, FieldInits = plan.FieldInits,
                CallerMember = sym.Name, CallerFile = CallerPath(tree.FilePath),
            };
            string defT = defType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
            string expr = initVal is InitializerExpressionSyntax arr ? "new " + defT + " " + rw.Visit(arr).ToFullString() : rw.Visit(initVal).ToFullString();
            if (rw.Unsupported != null)
                throw new UnsupportedException($"{c.Display}: initializer of new {sym.Name}: {rw.Unsupported}", Culprit.Of(c));

            string fullInit = plan.FieldInitDecls[c.Decl];
            string withoutMethod = fullInit[..fullInit.LastIndexOf('.')];
            int dot = withoutMethod.LastIndexOf('.');
            string clsName = dot >= 0 ? withoutMethod[(dot + 1)..] : withoutMethod["global::".Length..];
            string umod = IsInUnsafeScope(c.Decl) ? "unsafe " : "";
            var nsChain = c.Decl.Ancestors().OfType<BaseNamespaceDeclarationSyntax>().Reverse().ToList();
            foreach (var ns in nsChain)
            {
                sb.Append("namespace ").Append(ns.Name).AppendLine(" {");
                foreach (var e in ns.Externs) sb.AppendLine(e.ToString());
                foreach (var u in ns.Usings) sb.AppendLine(u.ToString());
            }
            sb.AppendLine("#line hidden");
            sb.AppendLine($"internal static class {clsName} {{");
            sb.AppendLine($"  internal static {umod}object I<{string.Join(", ", tps.Select(t => t.Name))}>(){constraints} {{ {defT} __v = {expr.Trim()}; return (object)__v; }}");
            foreach (var t in thunks.Code) sb.AppendLine(t);
            sb.AppendLine("}");
            foreach (var _ in nsChain) sb.AppendLine("}");
        }
        return sb.ToString();
    }

    // field mới Unity serialize của MonoBehaviour / ScriptableObject khai báo trong cây này: hàm đọc (lần đầu chạy khởi tạo như code đọc nó) và
    // hàm ghi, cho Inspector (HotInspector.cs) và Instantiate (chép sang bản sao). Không dựng được thì chỉ bỏ ô Inspector, không hỏng bản vá
    static string FieldReaders(SyntaxTree tree, SemanticModel model, List<Change> allChanges, long seq, Dictionary<string, Change> addedFields, HashSet<string> allAdded,
        HashSet<string> addedMethodNames, Names plan, CSharpCompilation dll)
    {
        var sb = new StringBuilder();
        foreach (var c in allChanges.Where(c => c.Kind == "field" && c.Added && !c.Const && c.Serialized && !c.IsStatic && c.Decl is VariableDeclaratorSyntax))
        {
            if (model.GetDeclaredSymbol(c.Decl) is not IFieldSymbol f) continue;
            if (IsGenericChain(f.ContainingType)) continue;
            bool unityObject = false;
            for (var b = f.ContainingType; b != null; b = b.BaseType) if (b.ToDisplayString() is "UnityEngine.MonoBehaviour" or "UnityEngine.ScriptableObject") unityObject = true;
            if (!unityObject) continue;
            var rw = new BodyRewriter(model, f.ContainingType, false, false, plan.Method)
            {
                AddedSet = new HashSet<SyntaxNode>(), AddedFields = addedFields, AllAdded = allAdded, Thunks = new ThunkSink { Seq = seq }, AddedMethodNames = addedMethodNames,
                Global = plan.Global, GlobalById = plan.GlobalById, Dll = dll, BaseDirect = plan.BaseDirect, BaseDirectById = plan.BaseDirectById, Redirect = plan.Redirect, RedirectById = plan.RedirectById, ParamRenamed = plan.ParamRenamed,
                ParamRenamedFamilies = plan.ParamRenamedFamilies, ParamRenamedFastNames = plan.ParamRenamedFastNames, ParamRenamedDocIds = plan.ParamRenamedDocIds,
                NonThunkedAdded = plan.NonThunkedAdded, NonThunkedDocIds = plan.NonThunkedDocIds,
                UnchainedDeclChanges = plan.UnchainedDeclChanges, UnchainedDocIds = plan.UnchainedDocIds,
                EscapedDecls = plan.EscapedDecls, EscapedDocIds = plan.EscapedDocIds,
                ConstLits = plan.ConstLits, ChangedDefaults = plan.ChangedDefaults, FieldInits = plan.FieldInits,
                CallerMember = f.Name, CallerFile = CallerPath(tree.FilePath),
            };
            string owner = f.ContainingType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat), T = f.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
            var expr = rw.HotFieldText(f, c, $"(({owner})__o)");
            if (expr == null || rw.Unsupported != null || rw.Thunks.Code.Count > 0) continue;
            int k = plan.FieldSeq++;
            string holder = $"__hrFields{seq}_{k}";
            // cùng chuỗi namespace (kèm using) với kiểu chứa field: tên kiểu trong biểu thức khởi tạo tìm ra như trong file gốc
            var nsChain = c.Decl.Ancestors().OfType<BaseNamespaceDeclarationSyntax>().Reverse().ToList();
            foreach (var ns in nsChain)
            {
                sb.Append("namespace ").Append(ns.Name).AppendLine(" {");
                foreach (var e in ns.Externs) sb.AppendLine(e.ToString());
                foreach (var u in ns.Usings) sb.AppendLine(u.ToString());
            }
            sb.AppendLine("#line hidden");
            sb.AppendLine($"internal static class {holder} {{");
            sb.AppendLine($"  internal static object R(object __o) => {expr};");
            sb.AppendLine($"  internal static void W(object __o, object __v) {{ {expr} = ({T})__v; }}");
            sb.AppendLine("}");
            foreach (var _ in nsChain) sb.AppendLine("}");
            string nsName = string.Join(".", nsChain.Select(n => n.Name.ToString()));
            var ft = f.Type is INamedTypeSymbol nt && nt.TypeArguments.Length == 0 ? Meta(nt) + ", " + nt.ContainingAssembly?.Name : null;
            string hdr = null, tip = null;
            float? rMin = null, rMax = null;
            bool hide = false;
            foreach (var attr in f.GetAttributes())
            {
                var an = attr.AttributeClass?.Name;
                if (an == "HeaderAttribute" && attr.ConstructorArguments.Length > 0 && attr.ConstructorArguments[0].Value is string hs) hdr = hs;
                else if (an == "TooltipAttribute" && attr.ConstructorArguments.Length > 0 && attr.ConstructorArguments[0].Value is string ts) tip = ts;
                else if (an == "RangeAttribute" && attr.ConstructorArguments.Length >= 2)
                {
                    try { rMin = Convert.ToSingle(attr.ConstructorArguments[0].Value); rMax = Convert.ToSingle(attr.ConstructorArguments[1].Value); } catch (Exception ex) { Log.Swallow("Holder.RangeAttr", ex); }
                }
                else if (an == "HideInInspector") hide = true;
            }
            plan.FieldViews.Add(new HotFieldView
            {
                Type = c.TypeName, Name = f.Name, Holder = nsName == "" ? holder : nsName + "." + holder, Read = "R", Write = "W", FieldType = ft,
                Header = hdr, Tooltip = tip, RangeMin = rMin, RangeMax = rMax, Hide = hide,
            });
        }
        return sb.ToString();
    }

    // khóa bảng phụ HotFields cho field / auto-property mới hoặc static đổi khởi tạo (c.Reinit): gắn hash khởi tạo mới để đổi 10 -> 20 -> 30 khởi tạo lại đúng giá trị
    internal static string HotFieldKey(Change c, string name, bool isStatic, ExpressionSyntax initValue)
    {
        string key = c.TypeName + "::" + name;
        if (c.Reinit && isStatic && initValue != null)
        {
            string norm = string.Concat(initValue.DescendantTokens().Select(t => t.Text + " "));
            var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(norm)))[..12];
            key += "#reinit:" + hash;
        }
        return key;
    }

    internal static IMethodSymbol PreResolveSym(SemanticModel model, Change c) => c.Decl switch
    {
        MethodDeclarationSyntax m => model.GetDeclaredSymbol(m),
        AccessorDeclarationSyntax a => model.GetDeclaredSymbol(a),
        IndexerDeclarationSyntax ix => model.GetDeclaredSymbol(ix)?.GetMethod,
        OperatorDeclarationSyntax op => model.GetDeclaredSymbol(op),
        ConversionOperatorDeclarationSyntax co => model.GetDeclaredSymbol(co),
        PropertyDeclarationSyntax p => model.GetDeclaredSymbol(p)?.GetMethod,
        _ => null,
    };

    internal static bool CanChainMethod(Change c, IMethodSymbol selfSym, INamedTypeSymbol self) =>
        c.Kind is "method" or "get" or "set" or "add" or "remove"
        && !selfSym.IsGenericMethod
        && !selfSym.ReturnsByRef && !selfSym.ReturnsByRefReadonly
        && (selfSym.ReturnsVoid || !selfSym.ReturnType.IsRefLikeType && selfSym.ReturnType.TypeKind != TypeKind.Pointer && !HiddenType(selfSym.ReturnType))
        && (c.IsStatic || !c.IsStruct && !self.IsValueType && !HiddenType(self))
        && selfSym.Parameters.All(p => p.RefKind == RefKind.None && !p.Type.IsRefLikeType && p.Type.TypeKind != TypeKind.Pointer && !HiddenType(p.Type))
        && (c.IsStatic ? 0 : 1) + selfSym.Parameters.Length <= 16;

    static string ChainStub(Change c, IMethodSymbol selfSym, INamedTypeSymbol self, BodyRewriter rw, string m, string emitName, long seq, out string slotKey)
    {
        string FQ(ITypeSymbol t) => t.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        slotKey = c.TypeName + "::" + selfSym.Name + "(" + string.Join(",", selfSym.Parameters.Select(p => FQ(p.Type))) + ")->"
                  + (selfSym.ReturnsVoid ? "void" : FQ(selfSym.ReturnType)) + (selfSym.IsStatic ? ":s" : ":i");
        var stubDecls = new List<string>();
        var stubArgs = new List<string>();
        if (!c.IsStatic)
        {
            stubDecls.Add(FQ(self) + " @this");
            stubArgs.Add("@this");
        }
        static string ArgId(ParameterSyntax p) => p.Identifier.Text.StartsWith("@", StringComparison.Ordinal)
            ? p.Identifier.Text
            : SyntaxFacts.GetKeywordKind(p.Identifier.ValueText) != SyntaxKind.None ? "@" + p.Identifier.ValueText : p.Identifier.ValueText;
        switch (c.Decl)
        {
            case MethodDeclarationSyntax md:
                foreach (var p in md.ParameterList.Parameters) { stubDecls.Add(Param(p, rw)); stubArgs.Add(ArgId(p)); }
                break;
            case AccessorDeclarationSyntax:
                if (c.Property is IndexerDeclarationSyntax ixa)
                    foreach (var p in ixa.ParameterList.Parameters) { stubDecls.Add(Param(p, rw)); stubArgs.Add(ArgId(p)); }
                if (c.Kind != "get")
                {
                    stubDecls.Add(FQ(selfSym.Parameters.Last().Type) + " value");
                    stubArgs.Add("value");
                }
                break;
            case IndexerDeclarationSyntax ix:
                foreach (var p in ix.ParameterList.Parameters) { stubDecls.Add(Param(p, rw)); stubArgs.Add(ArgId(p)); }
                break;
            case OperatorDeclarationSyntax op:
                foreach (var p in op.ParameterList.Parameters) { stubDecls.Add(Param(p, rw)); stubArgs.Add(ArgId(p)); }
                break;
            case ConversionOperatorDeclarationSyntax co:
                foreach (var p in co.ParameterList.Parameters) { stubDecls.Add(Param(p, rw)); stubArgs.Add(ArgId(p)); }
                break;
        }
        var tlist = (!c.IsStatic ? new[] { FQ(self) } : Array.Empty<string>()).Concat(selfSym.Parameters.Select(p => FQ(p.Type))).ToList();
        string delType = selfSym.ReturnsVoid
            ? (tlist.Count == 0 ? "global::System.Action" : $"global::System.Action<{string.Join(", ", tlist)}>")
            : $"global::System.Func<{string.Join(", ", tlist.Append(FQ(selfSym.ReturnType)))}>";
        string umod = IsInUnsafeScope(c.Decl) ? "unsafe " : "";
        string ret = selfSym.ReturnsVoid ? "void" : FQ(selfSym.ReturnType);
        string argsJoined = string.Join(", ", stubArgs);
        string lit = SymbolDisplay.FormatLiteral(slotKey, true);
        string dispatch = selfSym.ReturnsVoid
            ? $"    var __d = global::System.Threading.Volatile.Read(ref {m}_del);\n"
              + $"    if (__d != null) {{ __d({argsJoined}); return; }}\n"
              + $"    {emitName}({argsJoined});\n"
            : $"    var __d = global::System.Threading.Volatile.Read(ref {m}_del);\n"
              + $"    if (__d != null) return __d({argsJoined});\n"
              + $"    return {emitName}({argsJoined});\n";
        return "#line hidden\n"
             + $"static long {m}_ver = {seq}L;\n"
             + $"static {delType} {m}_del;\n"
             + $"internal static {umod}{ret} {m}({string.Join(", ", stubDecls)}) {{\n"
             + $"    long __v = global::System.Threading.Interlocked.Read(ref global::__LabChain.LatestSeq);\n"
             + $"    if (__v != global::System.Threading.Interlocked.Read(ref {m}_ver)) {{\n"
             + $"        var __next = global::__LabChain.Bind<{delType}>({lit});\n"
             + $"        if (__next != null) global::System.Threading.Volatile.Write(ref {m}_del, __next);\n"
             + $"        global::System.Threading.Interlocked.Exchange(ref {m}_ver, __v);\n"
             + "    }\n"
             + dispatch
             + "}\n";
    }

    static string ThunkMethod(Change c, IMethodSymbol oldTarget, IMethodSymbol newSym, INamedTypeSymbol self, string targetMethodName)
    {
        string FQ(ITypeSymbol t) => t.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        string thunkName = targetMethodName + "_thunk";
        string umod = IsInUnsafeScope(c.Decl) ? "unsafe " : "";
        var ps = new List<string>();
        if (!oldTarget.IsStatic)
            ps.Add(HiddenType(self) ? "object @this__o" : FQ(self) + " @this");
        var callArgs = new List<string>();
        if (!newSym.IsStatic)
            callArgs.Add(HiddenType(self) ? "@this__o" : "@this");
        for (int i = 0; i < newSym.Parameters.Length; i++)
        {
            var p = newSym.Parameters[i];
            string mod = p.RefKind switch { RefKind.Ref => "ref ", RefKind.Out => "out ", RefKind.In => "in ", _ => "" };
            if (HiddenType(p.Type))
            {
                var u = HiddenEnum(p.Type);
                ps.Add((u == null ? "object" : FQ(u)) + " __tp" + i);
                callArgs.Add("__tp" + i);
            }
            else
            {
                ps.Add($"{mod}{FQ(p.Type)} __tp{i}");
                callArgs.Add($"{mod}__tp{i}");
            }
        }
        string thunkRet;
        if (oldTarget.ReturnsVoid) thunkRet = "void";
        else if (HiddenType(newSym.ReturnType))
        {
            var ru = HiddenEnum(newSym.ReturnType);
            thunkRet = ru == null ? "object" : FQ(ru);
        }
        else thunkRet = FQ(newSym.ReturnType);
        string call = $"{targetMethodName}({string.Join(", ", callArgs)})";
        string body = oldTarget.ReturnsVoid ? $"{{ {call}; }}" : $"{{ return {call}; }}";
        return $"#line hidden\ninternal static {umod}{thunkRet} {thunkName}({string.Join(", ", ps)}) {body}\n";
    }

    public static string BuildChainTree(string asmPrefix, long seq, List<(string slotKey, string holderFq, string implName)> slots, string extraCode = null)
    {
        var sb = new StringBuilder();
        sb.AppendLine("#pragma warning disable");
        sb.AppendLine("#line hidden");
        sb.AppendLine("internal static class __LabChain {");
        sb.AppendLine($"    internal const string Prefix = {SymbolDisplay.FormatLiteral(asmPrefix, true)};");
        sb.AppendLine("    static readonly object Sync = new object();");
        sb.AppendLine($"    internal static long LatestSeq = {seq}L;");
        sb.AppendLine("    internal static volatile global::System.Reflection.Assembly LatestAsm;");
        sb.AppendLine("    static __LabChain() {");
        sb.AppendLine("        global::System.AppDomain.CurrentDomain.AssemblyLoad += (_, e) => Check(e.LoadedAssembly);");
        sb.AppendLine("        foreach (var a in global::System.AppDomain.CurrentDomain.GetAssemblies()) Check(a);");
        sb.AppendLine("    }");
        sb.AppendLine("    static void Check(global::System.Reflection.Assembly a) {");
        sb.AppendLine("        if (a == null || a.IsDynamic) return;");
        sb.AppendLine("        var n = a.GetName().Name;");
        sb.AppendLine("        if (n != null && n.StartsWith(Prefix, global::System.StringComparison.Ordinal) && long.TryParse(n.Substring(Prefix.Length), out long s) && a.GetType(\"__LabSlots\", false) != null) {");
        sb.AppendLine("            lock (Sync) {");
        sb.AppendLine("                if (s > LatestSeq) {");
        sb.AppendLine("                    LatestAsm = a;");
        sb.AppendLine("                    global::System.Threading.Interlocked.Exchange(ref LatestSeq, s);");
        sb.AppendLine("                }");
        sb.AppendLine("            }");
        sb.AppendLine("        }");
        sb.AppendLine("    }");
        sb.AppendLine("    internal static T Bind<T>(string slotKey) where T : class {");
        sb.AppendLine("        var a = LatestAsm;");
        sb.AppendLine("        if (a == null) return null;");
        sb.AppendLine("        var m = a.GetType(\"__LabSlots\", false)?.GetMethod(\"Get\", global::System.Reflection.BindingFlags.Static | global::System.Reflection.BindingFlags.Public | global::System.Reflection.BindingFlags.NonPublic);");
        sb.AppendLine("        var mi = m?.Invoke(null, new object[] { slotKey }) as global::System.Reflection.MethodInfo;");
        sb.AppendLine("        return mi != null ? global::System.Delegate.CreateDelegate(typeof(T), mi, false) as T : null;");
        sb.AppendLine("    }");
        sb.AppendLine("}");
        sb.AppendLine("internal static class __LabSlots {");
        sb.AppendLine("    const global::System.Reflection.BindingFlags F = global::System.Reflection.BindingFlags.Static | global::System.Reflection.BindingFlags.Public | global::System.Reflection.BindingFlags.NonPublic;");
        sb.AppendLine("    internal static global::System.Reflection.MethodInfo Get(string key) {");
        sb.AppendLine("        switch (key) {");
        foreach (var (slotKey, holderFq, implName) in slots.GroupBy(x => x.slotKey).Select(g => g.First()))
            sb.AppendLine($"            case {SymbolDisplay.FormatLiteral(slotKey, true)}: return typeof({holderFq}).GetMethod({SymbolDisplay.FormatLiteral(implName, true)}, F);");
        sb.AppendLine("            default: return null;");
        sb.AppendLine("        }");
        sb.AppendLine("    }");
        sb.AppendLine("}");
        if (!string.IsNullOrEmpty(extraCode)) sb.AppendLine(extraCode);
        return sb.ToString();
    }

    // ---------- hàm thường (instance) của class generic ----------
    // Mono dùng CHUNG một mã máy cho mọi bản kiểu tham chiếu của class generic (List<string>, List<object>, List<GameObject>: cùng địa chỉ,
    // đo trên Unity 6), bản có kiểu giá trị (List<int>) mỗi bản một mã (chung theo các vị trí kiểu tham chiếu còn lại). Đích vá là hàm KHÔNG
    // generic (mã dùng chung lấy ngữ cảnh generic từ this nên không có tham số ẩn): tìm kiểu đóng của this, gọi thân generic {name}_g<T..>
    // dựng bằng MakeGenericMethod qua delegate nhớ sẵn theo kiểu -> Mono tự lo ngữ cảnh generic như lời gọi thường.
    //   - mọi tham số kiểu chắc là kiểu tham chiếu (`class` / lớp cha là class thật; interface thì struct vẫn khớp): một chỗ vá phủ mọi bản
    //   - còn lại: mỗi nhóm mã máy (kiểu giá trị ở vị trí nào) một hàm điều phối, chữ ký đúng cách truyền của nhóm đó. Danh sách bản đóng:
    //     class abstract (object chỉ có qua lớp con) mà mọi lớp con đều đóng -> từ các lớp con (assembly này + assembly tham chiếu nó);
    //     còn lại (class thường, lớp con truyền tham số kiểu còn mở) -> đọc metadata + IL của mọi DLL game (GenericInst.Find). Sót một bản
    //     thì bản đó chạy code cũ không báo, nên không chắc đủ là biên dịch đủ.
    static string GenericMethod(Change c, BodyRewriter rw, string name, string relPath, string holderFq, CSharpCompilation dll, Func<IReadOnlyList<IAssemblySymbol>> scanOf,
        Func<string, (List<List<string>> found, string why)> instances, out IMethodSymbol selfSym, out List<(string name, List<string> typeArgs)> targets)
    {
        var self = rw.Self;
        var chain = new List<INamedTypeSymbol>();
        for (var t = self; t != null; t = t.ContainingType) chain.Insert(0, t);
        var tps = chain.SelectMany(t => t.TypeParameters).ToList();
        if (tps.Select(t => t.Name).Distinct().Count() != tps.Count) throw new UnsupportedException($"{c.Display}: nested generic types reuse a type parameter name");
        string FQ(ITypeSymbol t) => t.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);

        // nhóm mã máy cần vá: map tham số kiểu -> kiểu giá trị ở vị trí đó (null: kiểu tham chiếu, mã dùng chung)
        var groups = new List<(string key, Dictionary<ITypeParameterSymbol, ITypeSymbol> map, List<string> aqn)>();
        if (tps.All(tp => tp.IsReferenceType))
        {
            var aqn = PickInstantiation(self, dll, tps) ?? throw new UnsupportedException($"{c.Display}: could not pick a closed type to reach the shared code of {self.Name}");
            groups.Add(("ref", tps.ToDictionary(tp => tp, tp => (ITypeSymbol)null, (IEqualityComparer<ITypeParameterSymbol>)SymbolEqualityComparer.Default), aqn));
        }
        else
        {
            var free = tps.First(tp => !tp.IsReferenceType);
            string why = $"edited {c.Display} of generic type {self.Name}: type parameter {free.Name} may be a struct (each struct instantiation has its own machine code)";
            string hint = $" (constrain {free.Name} with `class` or a base class to hot-patch)";
            List<List<ITypeSymbol>> found = null;
            if (self.IsAbstract && scanOf?.Invoke() is { } scan)
            {
                found = FindInstantiations(self, scan);
                if (found?.Count == 0) throw new UnsupportedException(why + "; no subclass found");
                if (found != null && found.Any(args => args.Any(a => Aqn(a) == null))) found = null; // đối số generic / mảng: để GenericInst tính
            }
            if (found == null)
            {
                if (instances == null) throw new UnsupportedException(why + hint);
                var (names, whyNot) = instances(Meta(self.OriginalDefinition));
                if (names == null) throw new UnsupportedException(why + "; not all its instantiations can be found: " + whyNot + hint);
                if (names.Count == 0) throw new UnsupportedException(why + $"; no closed {self.Name}<...> found in the compiled code");
                found = new List<List<ITypeSymbol>>();
                foreach (var combo in names)
                {
                    if (combo.Count != tps.Count) throw new UnsupportedException(why + $"; unexpected type argument count for {self.Name}");
                    var args = new List<ITypeSymbol>();
                    for (int i = 0; i < combo.Count; i++)
                        args.Add(ResolveArg(combo[i], tps[i], dll) ?? throw new UnsupportedException(why + $"; could not resolve the type argument {combo[i][2..]} of {self.Name}"));
                    found.Add(args);
                }
            }
            foreach (var args in found)
            {
                var aqn = args.Select(Aqn).ToList();
                if (aqn.Any(a => a == null)) throw new UnsupportedException(why + "; a closed version uses a generic / array type argument");
                var map = new Dictionary<ITypeParameterSymbol, ITypeSymbol>(SymbolEqualityComparer.Default);
                for (int i = 0; i < tps.Count; i++) map[tps[i]] = args[i].IsValueType ? args[i] : null;
                string key = string.Join(",", tps.Select(tp => map[tp] == null ? "ref" : FQ(map[tp])));
                if (!groups.Any(g => g.key == key)) groups.Add((key, map, aqn));
            }
        }

        var gen = new GenericShape { TypeParams = "<" + string.Join(", ", tps.Select(t => t.Name)) + ">", Constraints = ConstraintText(c, tps) };
        string body = Method(c, rw, name + "_g", relPath, out selfSym, gen: gen);
        var m = selfSym;
        if (m.Parameters.Any(p => p.RefKind != RefKind.None)) throw new UnsupportedException($"{c.Display}: ref / out / in parameter in a method of a generic type");
        if (m.ReturnsByRef || m.ReturnsByRefReadonly) throw new UnsupportedException($"{c.Display}: ref return in a method of a generic type");

        string fn = "global::System.Func<object, object[], object>";
        string open = "global::" + (chain[0].ContainingNamespace is { IsGlobalNamespace: false } ns ? ns.ToDisplayString() + "." : "") +
                      string.Join(".", chain.Select(t => t.Name + (t.Arity > 0 ? "<" + new string(',', t.Arity - 1) + ">" : "")));
        var sb = new StringBuilder(body);
        sb.AppendLine("#line hidden");
        sb.AppendLine($"static readonly global::System.Collections.Generic.Dictionary<global::System.Type, {fn}> {name}_c = new global::System.Collections.Generic.Dictionary<global::System.Type, {fn}>();");
        sb.AppendLine($"static {fn} {name}_mk(global::System.Type __t) {{");
        sb.AppendLine("    var __b = __t;");
        sb.AppendLine($"    while (__b != null && !(__b.IsGenericType && __b.GetGenericTypeDefinition() == typeof({open}))) __b = __b.BaseType;");
        sb.AppendLine($"    if (__b == null) throw new global::System.InvalidOperationException(\"UnityLab hot patch: \" + __t + \" does not derive from {open.Replace("global::", "")}\");");
        sb.AppendLine($"    var __m = typeof({holderFq}).GetMethod(\"{name}_g\", global::System.Reflection.BindingFlags.Static | global::System.Reflection.BindingFlags.Public | global::System.Reflection.BindingFlags.NonPublic).MakeGenericMethod(__b.GetGenericArguments());");
        sb.AppendLine($"    return ({fn})global::System.Delegate.CreateDelegate(typeof({fn}), __m);");
        sb.AppendLine("}");

        targets = new List<(string, List<string>)>();
        for (int g = 0; g < groups.Count; g++)
        {
            var map = groups[g].map;
            ITypeSymbol Val(ITypeSymbol t) => t is ITypeParameterSymbol tp && map.TryGetValue(tp, out var v) ? v : null; // T ở vị trí kiểu giá trị
            // chữ ký đúng cách truyền ở mức máy của nhóm: T kiểu tham chiếu / thứ gì có T là kiểu tham chiếu -> object; T kiểu giá trị -> kiểu đó
            string Abi(ITypeSymbol t)
            {
                if (t is ITypeParameterSymbol)
                {
                    var v = Val(t);
                    if (v == null) return "object";
                    return HiddenType(v) ? (HiddenEnum(v) is { } vu ? FQ(vu) : null) : FQ(v);
                }
                if (HasTypeParam(t)) return t.IsReferenceType ? "object" : null;
                if (HiddenType(t)) return HiddenEnum(t) is { } u ? FQ(u) : t.IsValueType ? null : "object";
                return FQ(t);
            }
            var ps = m.Parameters.Select((p, i) => (abi: Abi(p.Type), i)).ToList();
            string retAbi = m.ReturnsVoid ? "void" : Abi(m.ReturnType);
            if (retAbi == null || ps.Any(p => p.abi == null))
                throw new UnsupportedException($"{c.Display}: a struct that depends on the type parameters (or an internal struct) in the signature of a method of a generic type");
            // kiểu thật của giá trị khi đóng gói vào object[] / mở ra: enum ẩn đi dưới dạng số thì ép về enum (thân generic mở hộp đúng kiểu)
            string Real(ITypeSymbol t) => Val(t) is { } v ? FQ(v) : FQ(t);
            string Pack(int i)
            {
                var t = m.Parameters[i].Type;
                bool asNumber = (Val(t) ?? (HasTypeParam(t) ? null : t)) is { } r && HiddenEnum(r) != null && ps[i].abi != FQ(r);
                return asNumber ? $"({Real(t)})__p{i}" : $"__p{i}";
            }
            string dn = g == 0 ? name : name + "_v" + g;
            sb.Append($"internal static {retAbi} {dn}(object @this").Append(string.Concat(ps.Select(p => $", {p.abi} __p{p.i}"))).AppendLine(") {");
            sb.AppendLine("    if (@this == null) throw new global::System.NullReferenceException();");
            sb.AppendLine("    var __t = @this.GetType();");
            sb.AppendLine($"    {fn} __f;");
            sb.AppendLine($"    lock ({name}_c) {{ if (!{name}_c.TryGetValue(__t, out __f)) {name}_c[__t] = __f = {name}_mk(__t); }}");
            string call = ps.Count == 0
                ? "__f(@this, global::System.Array.Empty<object>())"
                : $"__f(@this, new object[] {{ {string.Join(", ", ps.Select(p => Pack(p.i)))} }})";
            if (m.ReturnsVoid) sb.AppendLine($"    {call};");
            else if (retAbi == "object") sb.AppendLine($"    return {call};");
            else if (retAbi != Real(m.ReturnType)) sb.AppendLine($"    return ({retAbi})({Real(m.ReturnType)}){call};"); // enum ẩn -> số
            else sb.AppendLine($"    return ({retAbi}){call};");
            sb.AppendLine("}");
            targets.Add((dn, groups[g].aqn));
        }
        return sb.ToString();
    }

    sealed class GenericShape { public string TypeParams, Constraints; }

    // " where T : class, Base, IFoo, new()" cho hàm generic của bản vá (chép ràng buộc của tham số kiểu gốc)
    static string ConstraintText(Change c, IEnumerable<ITypeParameterSymbol> tps)
    {
        var sb = new StringBuilder();
        foreach (var tp in tps)
        {
            var parts = new List<string>();
            if (tp.HasReferenceTypeConstraint) parts.Add("class");
            if (tp.HasUnmanagedTypeConstraint) parts.Add("unmanaged");
            else if (tp.HasValueTypeConstraint) parts.Add("struct");
            if (tp.HasNotNullConstraint) parts.Add("notnull");
            foreach (var ct in tp.ConstraintTypes.OrderBy(t => t.TypeKind is TypeKind.Interface or TypeKind.TypeParameter ? 1 : 0))
            {
                if (HiddenType(ct)) throw new UnsupportedException($"{c.Display}: constraint {ct.Name} of {tp.Name} is internal / private");
                parts.Add(ct.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat));
            }
            if (tp.HasConstructorConstraint && !tp.HasValueTypeConstraint) parts.Add("new()");
            if (parts.Count > 0) sb.Append(" where ").Append(tp.Name).Append(" : ").Append(string.Join(", ", parts));
        }
        return sb.ToString();
    }

    static bool HasTypeParam(ITypeSymbol t) => t switch
    {
        ITypeParameterSymbol => true,
        IArrayTypeSymbol a => HasTypeParam(a.ElementType),
        IPointerTypeSymbol p => HasTypeParam(p.PointedAtType),
        INamedTypeSymbol n => n.TypeArguments.Any(HasTypeParam) || n.ContainingType != null && HasTypeParam(n.ContainingType),
        _ => false,
    };

    static string Meta(INamedTypeSymbol t) => t.ContainingType != null ? Meta(t.ContainingType) + "+" + t.MetadataName
        : t.ContainingNamespace is { IsGlobalNamespace: false } ns ? ns.ToDisplayString() + "." + t.MetadataName : t.MetadataName;

    // tên kiểu kèm assembly cho Type.GetType phía Unity (kiểu không generic; kiểu của corlib chỉ cần tên)
    static string Aqn(ITypeSymbol t) => t is INamedTypeSymbol { IsGenericType: false } n
        ? Meta(n) + (n.ContainingAssembly == null || n.SpecialType != SpecialType.None ? "" : ", " + n.ContainingAssembly.Name) : null;

    static IEnumerable<INamedTypeSymbol> AllTypes(IAssemblySymbol asm)
    {
        var stack = new Stack<INamespaceOrTypeSymbol>();
        stack.Push(asm.GlobalNamespace);
        while (stack.Count > 0)
            foreach (var mbr in stack.Pop().GetMembers())
                if (mbr is INamespaceSymbol nsm) stack.Push(nsm);
                else if (mbr is INamedTypeSymbol nt) { stack.Push(nt); yield return nt; }
    }

    // đối số kiểu (cả của kiểu chứa) của bản đóng b
    internal static List<ITypeSymbol> ChainArgs(INamedTypeSymbol b)
    {
        var args = new List<ITypeSymbol>();
        for (var x = b; x != null; x = x.ContainingType) args.InsertRange(0, x.TypeArguments);
        return args;
    }

    // mọi bản đóng của self mà lớp con trong các assembly dùng; null: có lớp con truyền đối số kiểu còn mở (class Mid<T> : G<T>)
    static List<List<ITypeSymbol>> FindInstantiations(INamedTypeSymbol self, IEnumerable<IAssemblySymbol> scan)
    {
        string target = Meta(self.OriginalDefinition);
        var res = new List<List<ITypeSymbol>>();
        var seen = new HashSet<string>();
        foreach (var asm in scan)
            foreach (var nt in AllTypes(asm))
                for (var b = nt.BaseType; b != null; b = b.BaseType)
                {
                    if (Meta(b.OriginalDefinition) != target) continue;
                    var args = ChainArgs(b);
                    if (args.Any(HasTypeParam)) return null;
                    if (seen.Add(string.Join(",", args.Select(a => a.ToDisplayString())))) res.Add(args);
                    break;
                }
        return res;
    }

    // đối số kiểu từ GenericInst ("v:Ns.Vec", "r:System.String", "r:#ref") -> symbol. Vị trí kiểu tham chiếu chỉ cần MỘT kiểu đóng được
    // (mọi bản kiểu tham chiếu dùng chung mã máy): tên không dùng được (mảng, class generic...) thì thay bằng object / lớp cha ràng buộc
    static ITypeSymbol ResolveArg(string arg, ITypeParameterSymbol tp, CSharpCompilation dll)
    {
        if (dll == null || arg.Length < 3) return null;
        bool value = arg[0] == 'v';
        string name = arg[2..];
        ITypeSymbol t = name == "#ref" ? null : ByMetaName(dll, name);
        if (value) return t is { IsValueType: true } && Aqn(t) != null ? t : null;
        if (t is { IsReferenceType: true } && Aqn(t) != null) return t;
        if (tp.HasValueTypeConstraint || tp.HasUnmanagedTypeConstraint) return null;
        if (tp.ConstraintTypes.Length == 0) return dll.GetSpecialType(SpecialType.System_Object);
        if (tp.ConstraintTypes.Length == 1 && tp.ConstraintTypes[0] is INamedTypeSymbol { TypeKind: TypeKind.Class, IsAbstract: false } cls &&
            (!tp.HasConstructorConstraint || cls.InstanceConstructors.Any(c => !c.IsStatic && c.Parameters.Length == 0 && c.DeclaredAccessibility == Accessibility.Public)) &&
            Aqn(cls) != null) return cls;
        return null;
    }

    static readonly Dictionary<string, SpecialType> Primitives = new()
    {
        ["System.Boolean"] = SpecialType.System_Boolean, ["System.Char"] = SpecialType.System_Char, ["System.SByte"] = SpecialType.System_SByte,
        ["System.Byte"] = SpecialType.System_Byte, ["System.Int16"] = SpecialType.System_Int16, ["System.UInt16"] = SpecialType.System_UInt16,
        ["System.Int32"] = SpecialType.System_Int32, ["System.UInt32"] = SpecialType.System_UInt32, ["System.Int64"] = SpecialType.System_Int64,
        ["System.UInt64"] = SpecialType.System_UInt64, ["System.Single"] = SpecialType.System_Single, ["System.Double"] = SpecialType.System_Double,
        ["System.IntPtr"] = SpecialType.System_IntPtr, ["System.UIntPtr"] = SpecialType.System_UIntPtr, ["System.String"] = SpecialType.System_String,
        ["System.Object"] = SpecialType.System_Object, ["System.Decimal"] = SpecialType.System_Decimal, ["System.DateTime"] = SpecialType.System_DateTime,
    };

    // tên metadata ("Ns.Outer+Inner") -> kiểu; trùng tên ở vài assembly tham chiếu (GetTypeByMetadataName trả null) thì lấy bản đầu tiên
    static INamedTypeSymbol ByMetaName(CSharpCompilation dll, string name)
    {
        if (Primitives.TryGetValue(name, out var sp)) return dll.GetSpecialType(sp);
        if (dll.GetTypeByMetadataName(name) is { } t) return t;
        foreach (var r in dll.References)
            if (dll.GetAssemblyOrModuleSymbol(r) is IAssemblySymbol a && a.GetTypeByMetadataName(name) is { } x) return x;
        return null;
    }

    static List<string> PickInstantiation(INamedTypeSymbol self, CSharpCompilation dll, List<ITypeParameterSymbol> tps)
    {
        var asm = dll?.GetTypeByMetadataName(Meta(self.OriginalDefinition))?.ContainingAssembly;
        if (asm != null && FindInstantiations(self, new[] { asm }) is { } found)
            foreach (var args in found)
            {
                var names = args.Select(Aqn).ToList();
                if (names.Count == tps.Count && names.All(n => n != null)) return names;
            }
        // từ ràng buộc: lớp cha là class thật -> chính nó; chỉ `class` -> object
        var fallback = new List<string>();
        foreach (var tp in tps)
        {
            var cls = tp.ConstraintTypes.FirstOrDefault(t => t.TypeKind == TypeKind.Class);
            if (cls != null && !tp.HasConstructorConstraint && Aqn(cls) is string a) fallback.Add(a);
            else if (tp.HasReferenceTypeConstraint && tp.ConstraintTypes.Length == 0) fallback.Add("System.Object");
            else return null;
        }
        return fallback;
    }

    static string Method(Change c, BodyRewriter rw, string name, string relPath, out IMethodSymbol selfSym, bool detourOnly = true, GenericShape gen = null,
        TraceWrap trace = null, Func<SemanticModel, BodyRewriter> mkSpec = null, bool allowSwapAbi = false) =>
        Method(c, rw, name, relPath, out selfSym, out _, detourOnly, gen, trace, mkSpec, allowSwapAbi);

    static string Method(Change c, BodyRewriter rw, string name, string relPath, out IMethodSymbol selfSym, out bool swapAbi, bool detourOnly = true, GenericShape gen = null,
        TraceWrap trace = null, Func<SemanticModel, BodyRewriter> mkSpec = null, bool allowSwapAbi = false)
    {
        swapAbi = false;
        if (c.Kind == "ctor") return Ctor(c, rw, name, relPath, out selfSym);
        var model = rw.Model;
        string thisParam = c.IsStatic ? null : (c.IsStruct ? "ref " : "") + rw.Self.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) + " @this";
        var pTexts = new List<string>();
        string ret, parms = "", mods = "";
        if (IsInUnsafeScope(c.Decl)) mods += "unsafe ";
        SyntaxNode body;
        int sigLine, bodyLine;
        switch (c.Decl)
        {
            case MethodDeclarationSyntax m:
                selfSym = model.GetDeclaredSymbol(m);
                if (m.Modifiers.Any(SyntaxKind.AsyncKeyword)) mods += "async ";
                if (c.IsStruct && !c.IsStatic && (m.Modifiers.Any(SyntaxKind.AsyncKeyword) || ContainsYield(m)))
                    throw new UnsupportedException($"{c.Display}: async / iterator in a struct");
                ret = rw.Visit(m.ReturnType).ToString();
                pTexts.AddRange(m.ParameterList.Parameters.Select(p => Param(p, rw)));
                body = m.Body != null ? rw.Visit(m.Body) : rw.Visit(m.ExpressionBody);
                sigLine = Line(m.Identifier);
                bodyLine = Line(m.Body?.OpenBraceToken ?? m.ExpressionBody.ArrowToken);
                break;
            case AccessorDeclarationSyntax a:
            {
                var prop = c.Property;
                selfSym = model.GetDeclaredSymbol(a);
                string type = rw.Visit(prop.Type).ToString();
                bool isGet = c.Kind == "get";
                ret = isGet ? type : "void";
                if (prop is IndexerDeclarationSyntax ixa) pTexts.AddRange(ixa.ParameterList.Parameters.Select(p => Param(p, rw)));
                if (!isGet) pTexts.Add(type + " value"); // set / add / remove
                if (c.IsStruct && !c.IsStatic && isGet && ContainsYield(a)) throw new UnsupportedException($"{c.Display}: iterator in a struct");
                body = a.Body != null ? rw.Visit(a.Body) : rw.Visit(a.ExpressionBody);
                sigLine = Line(a.Keyword);
                bodyLine = Line(a.Body?.OpenBraceToken ?? a.ExpressionBody.ArrowToken);
                break;
            }
            case IndexerDeclarationSyntax ix: // int this[int i] => a[i];
                selfSym = model.GetDeclaredSymbol(ix)?.GetMethod;
                ret = rw.Visit(ix.Type).ToString();
                pTexts.AddRange(ix.ParameterList.Parameters.Select(p => Param(p, rw)));
                body = rw.Visit(ix.ExpressionBody);
                sigLine = Line(ix.ThisKeyword);
                bodyLine = Line(ix.ExpressionBody.ArrowToken);
                break;
            case OperatorDeclarationSyntax op:
                selfSym = model.GetDeclaredSymbol(op);
                ret = rw.Visit(op.ReturnType).ToString();
                pTexts.AddRange(op.ParameterList.Parameters.Select(p => Param(p, rw)));
                body = op.Body != null ? rw.Visit(op.Body) : rw.Visit(op.ExpressionBody);
                sigLine = Line(op.OperatorToken);
                bodyLine = Line(op.Body?.OpenBraceToken ?? op.ExpressionBody.ArrowToken);
                break;
            case ConversionOperatorDeclarationSyntax co:
                selfSym = model.GetDeclaredSymbol(co);
                ret = rw.Visit(co.Type).ToString();
                pTexts.AddRange(co.ParameterList.Parameters.Select(p => Param(p, rw)));
                body = co.Body != null ? rw.Visit(co.Body) : rw.Visit(co.ExpressionBody);
                sigLine = Line(co.OperatorKeyword);
                bodyLine = Line(co.Body?.OpenBraceToken ?? co.ExpressionBody.ArrowToken);
                break;
            case PropertyDeclarationSyntax p: // int Hp => hp * 2;
                selfSym = model.GetDeclaredSymbol(p)?.GetMethod;
                ret = rw.Visit(p.Type).ToString();
                body = rw.Visit(p.ExpressionBody);
                sigLine = Line(p.Identifier);
                bodyLine = Line(p.ExpressionBody.ArrowToken);
                break;
            default:
                throw new UnsupportedException($"{c.Display}: unsupported declaration kind {c.Decl.Kind()}");
        }
        if (selfSym == null) throw new UnsupportedException($"{c.Display}: could not resolve the symbol");
        // struct trả về struct (cỡ khác 1/2/4/8 byte): ở mức máy, con trỏ kết quả và this đổi chỗ khi hàm thành static (rcx <-> rdx trên Windows x64).
        // Nếu bridge hỗ trợ swapAbi (trampoline xchg rcx, rdx; jmp dst) và không phải generic/kiểu ẩn: vá được bình thường!
        if (c.IsStruct && !c.IsStatic && !selfSym.ReturnsVoid && !ReturnsInRegister(selfSym.ReturnType))
        {
            if (allowSwapAbi && gen == null && !HiddenType(selfSym.ReturnType))
                swapAbi = !c.Added;
            else
                throw new UnsupportedException($"{c.Display}: struct method returning a struct");
        }
        if (gen != null)
        {
            // thân generic của hàm class generic: (object this, object[] đối số) -> object, thân gốc thành hàm cục bộ (cùng dòng với "{" / "=>"
            // gốc nên số dòng giữ đúng); chữ ký không chứa kiểu ẩn nào. Chỉ gọi qua delegate của hàm điều phối (GenericMethod)
            var head = new StringBuilder(c.IsStatic ? "" : $"var @this = ({rw.Self.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)})@this__o; ");
            for (int i = 0; i < selfSym.Parameters.Length; i++)
                head.Append($"var @{selfSym.Parameters[i].Name} = ({selfSym.Parameters[i].Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)})__a[{i}]; ");
            head.Append(selfSym.ReturnsVoid ? "__hrBody(); return null; " : "return __hrBody(); ");
            string local = mods + (selfSym.ReturnsVoid ? "void" : ret) + " __hrBody() ";
            string inner = body is ArrowExpressionClauseSyntax ga ? "=> " + ga.Expression.ToFullString().Trim() + ";" : body.ToFullString().TrimStart();
            var gsb = new StringBuilder();
            gsb.Append("#line ").Append(sigLine).Append(" \"").Append(relPath).AppendLine("\"");
            gsb.Append("internal static object ").Append(name).Append(gen.TypeParams).Append("(object @this__o, object[] __a)").AppendLine(gen.Constraints);
            gsb.Append("#line ").Append(bodyLine).Append(" \"").Append(relPath).AppendLine("\"");
            gsb.Append("{ ").Append(head).Append(local).Append(inner).AppendLine("\n}");
            return gsb.ToString();
        }
        var prefix = HideSignature(c, selfSym, rw.Self, detourOnly, ref thisParam, pTexts, ref ret, out var retCast);
        parms = string.Join(", ", pTexts);
        var allParams = string.Join(", ", new[] { thisParam, parms }.Where(s => !string.IsNullOrEmpty(s)));
        var sb = new StringBuilder();
        sb.Append("#line ").Append(sigLine).Append(" \"").Append(relPath).AppendLine("\"");
        sb.Append("internal static ").Append(mods).Append(ret).Append(' ').Append(name).Append('(').Append(allParams).AppendLine(")");
        if (trace != null)
        {
            if (c.Decl is not MethodDeclarationSyntax origMethod)
                throw new UnsupportedException($"{c.Display}: only methods can be traced");
            sb.AppendLine("#line hidden");
            sb.AppendLine(WrapTraceBody(c, origMethod, selfSym, body, rw, mkSpec, prefix, ret, retCast, bodyLine, relPath, trace));
            return sb.ToString();
        }
        string bodyText;
        if (prefix.Count > 0 || retCast != null)
        {
            // ép kiểu đầu thân; thân => thành khối. Trả enum ẩn: chữ ký trả kiểu số, thân gốc thành hàm cục bộ trả kiểu thật
            string head = string.Join(" ", prefix);
            if (body is ArrowExpressionClauseSyntax arrow)
            {
                sb.Append("#line ").Append(bodyLine).Append(" \"").Append(relPath).AppendLine("\"");
                string expr = arrow.Expression.ToFullString().Trim();
                if (retCast != null) expr = $"({ret})({expr})";
                bodyText = "{ " + head + " " + (selfSym.ReturnsVoid ? "" : "return ") + expr + "; }";
            }
            else if (body is BlockSyntax blk)
            {
                string fullBody = blk.ToFullString();
                int braceIdx = blk.OpenBraceToken.SpanStart - blk.FullSpan.Start;
                string leading = fullBody[..braceIdx];
                string afterBrace = fullBody[(braceIdx + 1)..];
                if (!string.IsNullOrWhiteSpace(leading)) sb.AppendLine(leading.TrimEnd());
                sb.Append("#line ").Append(bodyLine).Append(" \"").Append(relPath).AppendLine("\"");
                bodyText = retCast != null
                    ? "{ " + head + $" return ({ret})__hrBody(); {retCast} __hrBody() {{" + afterBrace + "\n}"
                    : "{ " + head + afterBrace;
            }
            else
                throw new UnsupportedException($"{c.Display}: unexpected body text");
        }
        else
        {
            sb.Append("#line ").Append(bodyLine).Append(" \"").Append(relPath).AppendLine("\"");
            bodyText = body.ToFullString().TrimStart();
        }
        sb.Append(bodyText);
        if (body is ArrowExpressionClauseSyntax && prefix.Count == 0 && retCast == null) sb.Append(';');
        sb.AppendLine();
        return sb.ToString();
    }

    // Hàm điều phối thay cho hàm gốc T.M có override mới (Override.cs): kiểm override liên assembly (lớp sâu hơn vì assembly phụ thuộc),
    // sau đó kiểm override cùng assembly (lớp sâu trước), còn lại -> thân T.M. #line hidden: không thuộc dòng nào của file gốc.
    static string Dispatcher(IMethodSymbol m, string name, string bodyName, List<Change> overrides, Names plan, List<CrossOverrideSlot> crossSlots = null)
    {
        if (m.ReturnsByRef || m.ReturnsByRefReadonly || m.IsGenericMethod) throw new UnsupportedException($"{m.Name}: cannot dispatch a generic / ref-returning method");
        string Ty(ITypeSymbol t) => t.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        string Mod(IParameterSymbol p) => p.RefKind switch { RefKind.Ref => "ref ", RefKind.Out => "out ", RefKind.In => "in ", _ => "" };
        var ps = m.Parameters.Select((p, i) => (decl: $"{Mod(p)}{Ty(p.Type)} __p{i}", arg: $"{Mod(p)}__p{i}")).ToList();
        string args = string.Concat(ps.Select(p => ", " + p.arg));
        bool needUnsafe = m.ReturnType is IPointerTypeSymbol || m.Parameters.Any(p => p.Type is IPointerTypeSymbol) || overrides.Any(o => IsInUnsafeScope(o.Decl));
        var sb = new StringBuilder();
        sb.AppendLine("#line hidden");
        if (crossSlots is { Count: > 0 })
        {
            string retParam = m.ReturnsVoid ? "" : $", out {Ty(m.ReturnType)} __ret";
            string delParams = Ty(m.ContainingType) + " @this" + string.Concat(ps.Select(p => ", " + p.decl)) + retParam;
            for (int ci = 0; ci < crossSlots.Count; ci++)
            {
                sb.AppendLine($"delegate bool {name}_cd{ci}({delParams});");
                sb.AppendLine($"static {name}_cd{ci} {name}_cx{ci};");
            }
        }
        sb.Append("internal static ").Append(needUnsafe ? "unsafe " : "").Append(m.ReturnsVoid ? "void" : Ty(m.ReturnType)).Append(' ').Append(name).Append('(')
          .Append(Ty(m.ContainingType)).Append(" @this").Append(string.Concat(ps.Select(p => ", " + p.decl))).AppendLine(") {");
        if (crossSlots is { Count: > 0 })
        {
            for (int ci = 0; ci < crossSlots.Count; ci++)
            {
                string typeLit = SymbolDisplay.FormatLiteral(crossSlots[ci].CrossTypeName, true);
                sb.AppendLine($"  var __d{ci} = {name}_cx{ci} ?? ({name}_cx{ci} = __BindCross<{name}_cd{ci}>({typeLit}));");
                if (m.ReturnsVoid)
                    sb.AppendLine($"  if (__d{ci} != null && __d{ci}(@this{args})) return;");
                else
                    sb.AppendLine($"  if (__d{ci} != null && __d{ci}(@this{args}, out var __crv{ci})) return __crv{ci};");
            }
        }
        int i = 0;
        foreach (var o in overrides)
        {
            string v = "__o" + i++, call = $"{plan.Full[o.Decl]}({v}{args})";
            string type = "global::" + o.TypeName.Replace('+', '.');
            sb.AppendLine(m.ReturnsVoid ? $"  if (@this is {type} {v}) {{ {call}; return; }}" : $"  if (@this is {type} {v}) return {call};");
        }
        sb.AppendLine(m.ReturnsVoid ? $"  {bodyName}(@this{args});" : $"  return {bodyName}(@this{args});");
        sb.AppendLine("}");
        return sb.ToString();
    }

    // Lớp trợ giúp ở assembly con cho override liên assembly: BaseAsm gọi Dispatch qua delegate liên kết 1 lần
    public static string BuildCrossOverrideTree(List<(CrossOverrideSlot slot, List<(string typeName, string fullMethod)> targets)> emits)
    {
        string Ty(ITypeSymbol t) => t.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        string Mod(IParameterSymbol p) => p.RefKind switch { RefKind.Ref => "ref ", RefKind.Out => "out ", RefKind.In => "in ", _ => "" };
        var sb = new StringBuilder();
        sb.AppendLine("#pragma warning disable");
        sb.AppendLine("#line hidden");
        foreach (var (slot, targets) in emits)
        {
            var m = slot.BaseMethodSym;
            var ps = m.Parameters.Select((p, i) => (decl: $"{Mod(p)}{Ty(p.Type)} __p{i}", arg: $"{Mod(p)}__p{i}")).ToList();
            string args = string.Concat(ps.Select(p => ", " + p.arg));
            string retParam = m.ReturnsVoid ? "" : $", out {Ty(m.ReturnType)} __ret";
            string delParams = Ty(m.ContainingType) + " @this" + string.Concat(ps.Select(p => ", " + p.decl)) + retParam;
            bool needUnsafe = m.ReturnType is IPointerTypeSymbol || m.Parameters.Any(p => p.Type is IPointerTypeSymbol);
            sb.AppendLine($"internal static class {slot.CrossTypeName} {{");
            sb.AppendLine($"  internal static {(needUnsafe ? "unsafe " : "")}bool Dispatch({delParams}) {{");
            int i = 0;
            foreach (var (typeName, fullMethod) in targets)
            {
                string v = "__o" + i++;
                string fqType = "global::" + typeName.Replace('+', '.');
                if (m.ReturnsVoid)
                    sb.AppendLine($"    if (@this is {fqType} {v}) {{ {fullMethod}({v}{args}); return true; }}");
                else
                    sb.AppendLine($"    if (@this is {fqType} {v}) {{ __ret = {fullMethod}({v}{args}); return true; }}");
            }
            if (!m.ReturnsVoid) sb.AppendLine("    __ret = default;");
            sb.AppendLine("    return false;");
            sb.AppendLine("  }");
            sb.AppendLine("}");
        }
        return sb.ToString();
    }

    // giá trị mặc định của tham số tùy chọn dưới dạng biểu thức C# (null: không viết được)
    internal static string DefaultArg(IParameterSymbol p)
    {
        if (!p.HasExplicitDefaultValue || p.IsParams) return null;
        string T = p.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        var v = p.ExplicitDefaultValue;
        if (v == null) return $"default({T})";
        if (v is double d && !double.IsFinite(d) || v is float f && !float.IsFinite(f)) return null;
        // ép về đúng kiểu tham số: enum (giá trị lưu là số), float / decimal (số in ra là double)
        return $"({T})({SymbolDisplay.FormatPrimitive(v, quoteStrings: true, useHexadecimalNumbers: false)})";
    }

    static string Param(ParameterSyntax p, BodyRewriter rw)
    {
        var mods = string.Join(" ", p.Modifiers.Where(m => !m.IsKind(SyntaxKind.ThisKeyword)).Select(m => m.Text));
        var s = (mods.Length > 0 ? mods + " " : "") + rw.Visit(p.Type) + " " + p.Identifier.Text;
        if (p.Default != null) s += " = " + rw.Visit(p.Default.Value);
        return s;
    }

    // đường dẫn file như Unity truyền cho trình biên dịch, cũng là giá trị [CallerFilePath] trong code Unity biên dịch: đầy đủ, dấu '\'
    internal static string CallerPath(string file) => string.IsNullOrEmpty(file) ? null : Path.GetFullPath(file).Replace('/', '\\');

    // dòng theo #line (bản lai của áp một phần giữ số dòng thật bằng #line; file thường thì như dòng thật)
    internal static int Line(SyntaxToken t) => t.GetLocation().GetMappedLineSpan().StartLinePosition.Line + 1;

    // kiểu trả về nằm trong thanh ghi (không qua con trỏ kết quả ẩn): kiểu tham chiếu, enum, số nguyên / thực, bool, char, con trỏ.
    // decimal (16 byte), DateTime, Vector3, Nullable... -> không chắc: coi là trả qua con trỏ kết quả
    public static bool ReturnsInRegister(ITypeSymbol t) =>
        !t.IsValueType || t.TypeKind is TypeKind.Enum or TypeKind.Pointer || t.SpecialType is SpecialType.System_Boolean or SpecialType.System_Char
            or SpecialType.System_SByte or SpecialType.System_Byte or SpecialType.System_Int16 or SpecialType.System_UInt16 or SpecialType.System_Int32
            or SpecialType.System_UInt32 or SpecialType.System_Int64 or SpecialType.System_UInt64 or SpecialType.System_Single or SpecialType.System_Double
            or SpecialType.System_IntPtr or SpecialType.System_UIntPtr;
}

sealed partial class BodyRewriter : CSharpSyntaxRewriter
{
    public readonly SemanticModel Model;
    public readonly INamedTypeSymbol Self;
    readonly bool instance, isStruct;
    readonly Dictionary<SyntaxNode, string> names; // khai báo hàm đã đổi / thêm -> tên hàm thay thế
    public string Unsupported;

    public BodyRewriter(SemanticModel model, INamedTypeSymbol self, bool instance, bool isStruct, Dictionary<SyntaxNode, string> names)
    {
        Model = model;
        Self = self;
        this.instance = instance;
        this.isStruct = isStruct;
        this.names = names;
    }

    void Fail(string why) => Unsupported ??= why;

    ISymbol Sym(SyntaxNode n)
    {
        var info = Model.GetSymbolInfo(n);
        return info.Symbol ?? (info.CandidateSymbols.Length > 0 ? info.CandidateSymbols[0] : null);
    }

    // hàm MỚI thêm (không có trong bản gốc): gọi thẳng hàm thay thế trong class phụ (tên đầy đủ: gọi được từ class phụ của file / kiểu khác)
    string AddedName(ISymbol s)
    {
        if (s is not IMethodSymbol m) return null;
        var orig = (m.ReducedFrom ?? m).OriginalDefinition;
        foreach (var r in orig.DeclaringSyntaxReferences)
        {
            var node = r.GetSyntax();
            if (Global != null && Global.TryGetValue(node, out var g)) return g;
            if (names.TryGetValue(node, out var n) && IsAdded(node)) return n;
        }
        if (GlobalById != null && Holder.DocId(orig) is string id && GlobalById.TryGetValue(id, out var gid)) return gid;
        return null;
    }

    public Dictionary<SyntaxNode, string> Global;   // khai báo hàm / accessor mới (mọi file đang vá) -> global::Ns.Holder.Method
    public Dictionary<string, string> GlobalById;   // ID tài liệu hàm / accessor mới (assembly khác đang vá cùng) -> global::Ns.Holder.Method
    public Dictionary<SyntaxNode, string> Redirect; // hàm generic M<T> / static của kiểu generic đã sửa -> bản generic trong bản vá (gọi thẳng)
    public Dictionary<string, string> RedirectById; // ID tài liệu hàm generic chuyển hướng ở assembly khác -> global::...Holder.Method
    public Dictionary<SyntaxNode, string> ParamRenamed; // hàm chỉ đổi tên tham số -> global::Ns.Holder.Method
    public List<Holder.ParamRenamedFamily> ParamRenamedFamilies; // họ hàm có đổi tên tham số theo tên metadata (D2, F1, Nhỏ 2)
    public HashSet<string> ParamRenamedFastNames;       // tập tên nhanh để lọc trước khi so kiểu của ParamRenamedFamilies
    public HashSet<string> ParamRenamedDocIds;          // ID tài liệu hàm đổi tên tham số ở assembly khác
    public HashSet<SyntaxNode> NonThunkedAdded;         // hàm / accessor đổi khai báo không có thunk (C2)
    public HashSet<string> NonThunkedDocIds;            // ID tài liệu hàm / accessor đổi khai báo không có thunk ở assembly khác (C2)
    public HashSet<SyntaxNode> UnchainedDeclChanges;    // hàm / accessor đổi khai báo không nối thế hệ được (L3)
    public HashSet<string> UnchainedDocIds;             // ID tài liệu hàm / accessor như trên ở assembly khác (L3)
    public HashSet<SyntaxNode> EscapedDecls;            // khai báo slot mới được tham chiếu từ chỗ thoát ra ngoài (D3)
    public HashSet<string> EscapedDocIds;               // ID tài liệu slot mới ở assembly khác thoát ra ngoài (D3)
    public bool HostIsAsyncOrIterator;                  // thành viên chứa đang viết lại là async hoặc iterator (L3)
    public bool IsLambdaReplacement;                    // đang viết lại hàm thay thế của lambda / hàm cục bộ gốc trong DLL (L3)

    bool IsUnchainedSym(IMethodSymbol m)
    {
        if (m == null) return false;
        var orig = (m.ReducedFrom ?? m).OriginalDefinition;
        if (UnchainedDeclChanges != null)
            foreach (var r in orig.DeclaringSyntaxReferences)
                for (var n = r.GetSyntax(); n != null && n is not BaseTypeDeclarationSyntax; n = n.Parent)
                {
                    if (UnchainedDeclChanges.Contains(n)) return true;
                    if (n is BasePropertyDeclarationSyntax) break;
                }
        if (UnchainedDocIds != null && Holder.DocId(orig) is string id && UnchainedDocIds.Contains(id)) return true;
        return false;
    }

    void RecordEscapedSym(IMethodSymbol m)
    {
        var orig = (m.ReducedFrom ?? m).OriginalDefinition;
        if (EscapedDecls != null)
            foreach (var r in orig.DeclaringSyntaxReferences)
                for (var n = r.GetSyntax(); n != null && n is not BaseTypeDeclarationSyntax; n = n.Parent)
                {
                    EscapedDecls.Add(n);
                    if (n is BasePropertyDeclarationSyntax) break;
                }
        if (EscapedDocIds != null && Holder.DocId(orig) is string id)
            EscapedDocIds.Add(id);
    }

    void CheckUnchainedUse(IMethodSymbol m, SyntaxNode site, bool asDelegate = false)
    {
        if (m == null) return;
        bool escapes = asDelegate || IsLambdaReplacement || HostIsAsyncOrIterator
                       || site != null && site.Ancestors().Where(Holder.IsLambdaOrQuery).Any(anc => Holder.LambdaOrQueryEscapes(anc, Model));
        if (!escapes) return;
        RecordEscapedSym(m);
        if (IsUnchainedSym(m))
            Fail($"references {m.Name}, whose changed signature cannot be generation-chained (ref / out / in / pointer / internal type / >16 parameters), inside a delegate, lambda, local function, LINQ query, or async / iterator method: needs a full compile");
    }

    bool IsNonThunkedSym(IMethodSymbol m)
    {
        if (m == null) return false;
        var orig = (m.ReducedFrom ?? m).OriginalDefinition;
        if (NonThunkedAdded != null)
            foreach (var r in orig.DeclaringSyntaxReferences)
                for (var n = r.GetSyntax(); n != null && n is not BaseTypeDeclarationSyntax; n = n.Parent)
                {
                    if (NonThunkedAdded.Contains(n)) return true;
                    if (n is BasePropertyDeclarationSyntax) break;
                }
        if (NonThunkedDocIds != null && Holder.DocId(orig) is string id && NonThunkedDocIds.Contains(id)) return true;
        return false;
    }

    string ParamRenamedName(IMethodSymbol m)
    {
        if (ParamRenamed == null || ParamRenamed.Count == 0) return null;
        var orig = (m.ReducedFrom ?? m).OriginalDefinition;
        foreach (var r in orig.DeclaringSyntaxReferences)
            if (ParamRenamed.TryGetValue(r.GetSyntax(), out var full)) return full;
        return null;
    }

    string RedirectName(IMethodSymbol m)
    {
        var orig = (m.ReducedFrom ?? m).OriginalDefinition;
        if (Redirect != null && Redirect.Count > 0)
            foreach (var r in orig.DeclaringSyntaxReferences)
                if (Redirect.TryGetValue(r.GetSyntax(), out var full)) return full;
        if (RedirectById != null && RedirectById.Count > 0 && Holder.DocId(orig) is string id && RedirectById.TryGetValue(id, out var rfull))
            return rfull;
        return null;
    }

    public Dictionary<SyntaxNode, string> BaseDirect; // base.X() gọi thẳng (Holder.Names.BaseDirect)
    public Dictionary<string, string> BaseDirectById; // base.X() gọi thẳng sang assembly cha (override liên assembly)

    string BaseDirectName(IMethodSymbol m)
    {
        if (m == null) return null;
        if (BaseDirect != null)
        {
            foreach (var r in m.OriginalDefinition.DeclaringSyntaxReferences)
                if (BaseDirect.TryGetValue(r.GetSyntax(), out var n)) return n;
            if (m.AssociatedSymbol != null)
                foreach (var r in m.AssociatedSymbol.OriginalDefinition.DeclaringSyntaxReferences)
                    if (BaseDirect.TryGetValue(r.GetSyntax(), out var n)) return n;
        }
        if (BaseDirectById != null && Holder.DocId(m) is string id && BaseDirectById.TryGetValue(id, out var bid))
            return bid;
        return null;
    }
    public CSharpCompilation Dll;                    // assembly gốc (DLL Unity đã biên dịch): bản vá gắn tên theo nó

    bool IsAdded(SyntaxNode decl) => AddedSet != null && AddedSet.Contains(decl);
    public HashSet<SyntaxNode> AddedSet;
    public Dictionary<string, Change> AddedFields;  // field mới (Holder.NodeKey -> thay đổi), của mọi file đang vá
    public HashSet<string> AllAdded;                // hàm / accessor mới (Holder.NodeKey) của mọi file đang vá
    public HashSet<ISymbol> Expanding = new(SymbolEqualityComparer.Default); // field mới đang dựng phần khởi tạo (chặn đệ quy)
    public ThunkSink Thunks;                        // hàm keo base.X() của class phụ này
    public HashSet<string> AddedMethodNames;        // tên hàm mới (mọi file đang vá)
    public string CallerMember, CallerFile;         // giá trị [CallerMemberName] / [CallerFilePath] ở thành viên gốc
    public bool CtorMode;                           // đang viết lại thân constructor: gán field readonly / property chỉ get được phép
    public Dictionary<ISymbol, string> Captured;    // hàm thay thế cho lambda gốc (Lambdas.cs): biến bắt giữ / hằng cục bộ ngoài lambda -> biểu thức
    public Dictionary<string, string> ConstLits;    // const / thành viên enum đổi giá trị -> giá trị mới (bản vá biên dịch theo DLL có giá trị cũ, Consts.cs)
    public HashSet<string> ChangedDefaults;         // hàm có giá trị mặc định đổi: lời gọi bỏ trống đối số điền rõ giá trị mới
    public Dictionary<string, string> FieldInits;   // NodeKey(fieldDecl) -> global::Ns.__hrFieldInitN_k.I (khởi tạo field trong class generic)

    // tên const vừa đổi giá trị -> giá trị mới (nameof giữ tên)
    ExpressionSyntax ChangedConst(ISymbol sym, SyntaxNode node)
    {
        if (ConstLits == null || ConstLits.Count == 0 || sym is not IFieldSymbol { IsConst: true } f) return null;
        if (!ConstLits.TryGetValue(Patcher.MemberKeyOf(f.OriginalDefinition), out var lit)) return null;
        if (node.Ancestors().OfType<InvocationExpressionSyntax>().Any(i => i.Expression is IdentifierNameSyntax { Identifier.ValueText: "nameof" })) return null;
        return ParseExpression(lit).WithTriviaFrom(node);
    }

    static string Escape(string name) => SyntaxFacts.GetKeywordKind(name) != SyntaxKind.None ? "@" + name : name;

    ArgumentListSyntax CallerArgs(SyntaxNode original, ArgumentListSyntax list)
    {
        var op = Model.GetOperation(original);
        var args = op switch
        {
            Microsoft.CodeAnalysis.Operations.IInvocationOperation i => i.Arguments,
            Microsoft.CodeAnalysis.Operations.IObjectCreationOperation o => o.Arguments,
            _ => default,
        };
        if (args.IsDefaultOrEmpty) return list;
        foreach (var a in args)
        {
            if (a.ArgumentKind != Microsoft.CodeAnalysis.Operations.ArgumentKind.DefaultValue || a.Parameter == null) continue;
            if (ChangedDefaults != null && a.Parameter.ContainingSymbol is IMethodSymbol dm && ChangedDefaults.Contains(Patcher.MemberKeyOf(dm.OriginalDefinition))
                && !a.Parameter.GetAttributes().Any(x => x.AttributeClass?.Name is "CallerMemberNameAttribute" or "CallerFilePathAttribute" or "CallerLineNumberAttribute"))
            {
                var dv = Holder.DefaultArg(a.Parameter);
                if (dv == null) { Fail($"calls {dm.Name} without {a.Parameter.Name}, whose new default value cannot be written as C#"); continue; }
                var pn = a.Parameter.Name;
                if (SyntaxFacts.GetKeywordKind(pn) != SyntaxKind.None) pn = "@" + pn;
                list ??= ArgumentList();
                list = list.AddArguments(Argument(NameColon(IdentifierName(pn)), default, ParseExpression(dv)));
                continue;
            }
            string value = null;
            foreach (var attr in a.Parameter.GetAttributes())
                switch (attr.AttributeClass?.ToDisplayString())
                {
                    case "System.Runtime.CompilerServices.CallerMemberNameAttribute": value = CallerMember; break;
                    case "System.Runtime.CompilerServices.CallerFilePathAttribute": value = CallerFile; break;
                }
            if (value == null) continue;
            var name = a.Parameter.Name;
            if (SyntaxFacts.GetKeywordKind(name) != SyntaxKind.None) name = "@" + name;
            list ??= ArgumentList();
            list = list.AddArguments(Argument(NameColon(IdentifierName(name)), default, LiteralExpression(SyntaxKind.StringLiteralExpression, Literal(value))));
        }
        return list;
    }

    SyntaxNode WithCallerArgs(SyntaxNode original, SyntaxNode visited) => visited switch
    {
        InvocationExpressionSyntax inv => inv.WithArgumentList(CallerArgs(original, inv.ArgumentList)),
        ObjectCreationExpressionSyntax oc => CallerArgs(original, oc.ArgumentList) is { } l ? oc.WithArgumentList(l) : oc,
        ImplicitObjectCreationExpressionSyntax ic => ic.WithArgumentList(CallerArgs(original, ic.ArgumentList)),
        _ => visited,
    };

    static readonly HashSet<string> CallByName = new()
        { "Invoke", "InvokeRepeating", "CancelInvoke", "IsInvoking", "StartCoroutine", "StopCoroutine", "SendMessage", "SendMessageUpwards", "BroadcastMessage" };

    void CheckCallByName(InvocationExpressionSyntax node, ISymbol target)
    {
        if (AddedMethodNames == null || AddedMethodNames.Count == 0 || target is not IMethodSymbol m || !CallByName.Contains(m.Name)) return;
        if (m.ContainingType?.ContainingNamespace?.ToDisplayString() != "UnityEngine" || node.ArgumentList.Arguments.Count == 0) return;
        if (Model.GetConstantValue(node.ArgumentList.Arguments[0].Expression) is { HasValue: true, Value: string s } && AddedMethodNames.Contains(s))
            Fail($"calls new method {s} by name ({m.Name}): Unity only finds methods that exist in the compiled code");
    }

    static string MetaName(INamedTypeSymbol t) => t.ContainingType != null ? MetaName(t.ContainingType) + "+" + t.MetadataName
        : t.ContainingNamespace is { IsGlobalNamespace: false } ns ? ns.ToDisplayString() + "." + t.MetadataName : t.MetadataName;

    bool InSelfChain(INamedTypeSymbol ct)
    {
        for (var t = Self; t != null; t = t.BaseType)
            if (SymbolEqualityComparer.Default.Equals(t.OriginalDefinition, ct.OriginalDefinition)) return true;
        return false;
    }

    static ExpressionSyntax TypeExpr(INamedTypeSymbol t) => ParseName(t.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat));

    static NameSyntax Qualified(INamedTypeSymbol container, SimpleNameSyntax name) =>
        QualifiedName((NameSyntax)ParseName(container.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)), name.WithoutTrivia()).WithTriviaFrom(name);

    static bool IsAddRemoveTarget(SyntaxNode n) =>
        n.Parent is AssignmentExpressionSyntax a && a.Left == n && (a.IsKind(SyntaxKind.AddAssignmentExpression) || a.IsKind(SyntaxKind.SubtractAssignmentExpression));
}
