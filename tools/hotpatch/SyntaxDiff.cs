// So mã nguồn mốc với mã mới của một file, chỉ ở mức cú pháp: tìm hàm / accessor đổi thân, hàm mới thêm, field mới thêm vào class
// (giá trị giữ ở bảng phụ HotFields phía Unity, xem Holder.cs), constructor instance đổi thân / khởi tạo field instance đổi (dựng lại
// constructor, xem Ctors).
// Mọi thay đổi khác (xóa / đổi kiểu field, chữ ký, kiểu, enum, static constructor, attribute, generic, partial...) -> UnsupportedException:
// phải để Unity biên dịch đủ. Cố ý chặt: vá sai còn tệ hơn biên dịch chậm vài giây.
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace HotPatch;

sealed class Change
{
    public string TypeName;     // tên metadata cho GetTypeByMetadataName: Ns.Outer+Inner
    public string Kind;         // method | get | set | field (field mới)
    public string Name;         // tên metadata: Foo, get_Bar, set_Bar
    public bool Added;          // hàm mới (không có trong bản gốc): chỉ gọi được từ code đã vá
    public bool IsStatic;
    public bool IsStruct;
    public SyntaxNode Decl;     // MethodDeclarationSyntax | AccessorDeclarationSyntax | PropertyDeclarationSyntax (=> expr) | VariableDeclaratorSyntax (field) trong cây mới
    public bool Const;          // field mới là const: chỗ dùng thay bằng giá trị
    public bool Serialized;     // field mới Unity sẽ serialize (public / [SerializeField]): chưa vào Inspector tới lần biên dịch đủ
    public BasePropertyDeclarationSyntax Property; // accessor: property / indexer / event khai báo nó
    public bool Implicit;       // ctor: constructor ngầm định (không viết ra); Decl là khai báo kiểu
    public bool Override;       // hàm override MỚI: hàm gốc gần nhất nó ghi đè được vá thành hàm điều phối (Override.cs)
    public bool Message;        // Unity message MỚI (Update / LateUpdate / FixedUpdate / Start): bridge gọi qua PlayerLoop (Messages.cs)
    public bool InGeneric;      // hàm instance của class generic: vá mã dùng chung của các bản kiểu tham chiếu (Holder.GenericMethod)
    public bool Redirect;       // hàm generic M<T> private: không vá chính nó, chỗ gọi (đều trong kiểu này) gọi thẳng bản mới
    public string MemberKey;    // khóa thành viên của SyntaxDiff (thủ phạm khi áp một phần)
    public bool Enum;           // thành viên enum (thêm mới: như const mới; đổi giá trị: Kind "const")
    public string CarryFrom;    // field mới là field cũ đổi tên ([FormerlySerializedAs] hoặc một xóa + một thêm cùng kiểu): giá trị cũ chuyển sang
    public string DeclChange;   // mô tả thay đổi khai báo (đổi kiểu trả về, static, async, unsafe, accessor property, modifier kiểu...)
    public string PropName;     // accessor bị xóa / đổi của property có thân: tên property gốc
    public bool WholeProp;      // property có thân đổi kiểu / static: mọi chỗ dùng tên property phải vá lại
    public bool SealedAdded;    // kiểu thêm modifier sealed
    public bool SealedRemoved;  // kiểu bỏ modifier sealed
    public bool ParamNamesChanged; // hàm chỉ đổi tên tham số (detour tại chỗ): chỗ gọi dùng đối số đặt tên cần vá lại / gọi qua Holder
    public Change PairedAdded;     // hàm đổi chữ ký (Nhánh 2, Kind == "removed"): trỏ sang Change Added tương ứng
    public bool Thunked;           // hàm cũ trong DLL được detour sang thunk gọi hàm mới (void -> T, instance -> static)
    public IMethodSymbol ThunkTarget; // trên Change Added: symbol của hàm gốc trong DLL được detour sang thunk của hàm này
    public bool TypeChangedField;  // field / auto-property không serialize có sẵn nhưng đổi kiểu / modifier (E5 / C2)
    public bool Reinit;            // field / auto-property static chỉ đổi biểu thức khởi tạo: khởi tạo mới chạy lại ở lần đọc đầu (bảng phụ)
    // phần mã nguồn được biên dịch vào hàm thay thế (để so symbol / bỏ qua khi tìm chỗ gọi): mặc định chính Decl; ctor: khai báo ctor +
    // biểu thức khởi tạo field / property / event của kiểu (constructor gốc chạy chúng trước thân)
    public List<SyntaxNode> Scopes;
    // phần mã nguồn tương ứng trong bản MỐC (cây cũ): hàm / accessor cũ; ctor: constructor cũ + khởi tạo field của kiểu cũ. null: thành viên
    // mới. Dùng để ghép lambda cũ với lambda mới (Lambdas.cs: vá thẳng hàm lambda gốc mà delegate đã đăng ký đang trỏ tới)
    public List<SyntaxNode> OldScopes;
    public IEnumerable<SyntaxNode> ScopeNodes => Scopes ?? new List<SyntaxNode>
    {
        Kind == "field" ? ((Decl as VariableDeclaratorSyntax)?.Initializer ?? (SyntaxNode)(Decl as PropertyDeclarationSyntax)?.Initializer) : Decl
    };
    public bool Iface;          // hàm cài interface tường minh (void IDisposable.Dispose()): tên trong DLL là "System.IDisposable.Dispose"
    public string MetaName;     // tên trong DLL khi khác Name (Iface: Holder điền từ symbol); Unity so đuôi "::tên" với hàm của token
    public bool EmitsBody => Kind is not ("const" or "defaults" or "access" or "typeMod");
    public string Display => Kind == "typeMod" ? TypeName : TypeName + "::" + (MetaName ?? Name);
}

static class SyntaxDiff
{
    sealed class TypeEntry
    {
        public string Name, Shape;
        public bool Generic, Partial, Interface, Struct, Weaved, Record, Enum;
        public TypeDeclarationSyntax Syntax;                                    // phần đầu tiên trong file
        public readonly List<TypeDeclarationSyntax> Parts = new();             // partial: mọi phần trong file này, theo thứ tự
        public SyntaxNode Decl;     // khai báo kiểu (cả enum / delegate): dựng bản lai khi áp một phần
        public readonly Dictionary<string, MemberEntry> Members = new();
        public readonly List<MemberEntry> OrderedMembers = new();
    }

    sealed class MemberEntry
    {
        public string Key, Sig, Body, Kind, Name, What;
        public string Init;   // field / auto-property / event: biểu thức khởi tạo (constructor chạy nó); null: không có. const / enum: giá trị
        public string Defaults; // hàm / constructor: giá trị mặc định của các tham số (đổi riêng nó: vá lại chỗ gọi bỏ trống đối số, Consts.cs)
        public bool Static, Virtual, Override, Generic, FieldLike, Iface, Const, Serialized, Attrs;
        public string FieldType;            // field: kiểu (dạng chuẩn), để ghép cặp đổi tên
        public List<string> FormerlyAs;     // field: [FormerlySerializedAs("x")]
        public SyntaxNode Decl;
        public BasePropertyDeclarationSyntax Property;
        public SyntaxNode Node;   // khai báo thành viên đầy đủ (FieldDeclaration, PropertyDeclaration của accessor...): dựng bản lai
    }

    // hàm Unity gọi theo tên: thêm mới thì Unity không biết (bộ đệm message theo kiểu), phải biên dịch đủ
    static readonly HashSet<string> UnityMessages = new()
    {
        "Awake", "Start", "Update", "FixedUpdate", "LateUpdate", "OnEnable", "OnDisable", "OnDestroy", "OnGUI", "OnValidate", "Reset",
        "OnDrawGizmos", "OnDrawGizmosSelected", "OnRenderObject", "OnWillRenderObject", "OnPreCull", "OnPreRender", "OnPostRender",
        "OnRenderImage", "OnTransformChildrenChanged", "OnTransformParentChanged", "OnBeforeTransformParentChanged",
        "OnRectTransformDimensionsChange", "OnCanvasGroupChanged", "OnCanvasHierarchyChanged", "OnDidApplyAnimationProperties",
        "OnControllerColliderHit", "OnServerInitialized", "OnConnectedToServer", "OnLevelWasLoaded", "OnAudioFilterRead",
        "OnSceneGUI", "CreateGUI", "OnSelectionChange", "OnHierarchyChange", "OnFocus", "OnLostFocus",
        "OnProjectChange", "OnInspectorUpdate", "OnWizardCreate", "OnWizardUpdate", "OnWizardOtherButton",
        "OnWillCreateAsset", "OnWillDeleteAsset", "OnWillMoveAsset", "OnWillSaveAssets", "ShowButton", "OnAssignMaterialModel",
        "OnGeneratedCSProjectFiles", "OnGeneratedCSProject", "OnGeneratedSlnSolution",
    };
    static readonly string[] UnityMessagePrefixes = { "OnCollision", "OnTrigger", "OnMouse", "OnParticle", "OnJointBreak", "OnApplication", "OnBecame", "OnAnimator", "OnPostprocess", "OnPreprocess" };

    static bool IsUnityMessage(string n) => UnityMessages.Contains(n) || UnityMessagePrefixes.Any(p => n.StartsWith(p, StringComparison.Ordinal));

    internal sealed class MovedMember
    {
        public string TypeName, MemberKey, What;
        public bool SameBody;
        public SyntaxNode OldDecl, NewDecl;
    }

    internal static List<MovedMember> FindMovedMembers(IReadOnlyList<SyntaxNode> oldRoots, IReadOnlyList<SyntaxNode> newRoots)
    {
        var res = new List<MovedMember>();
        var o = Collect(oldRoots);
        var n = Collect(newRoots);
        foreach (var (key, ot) in o)
        {
            if (!n.TryGetValue(key, out var nt)) continue;
            foreach (var (mk, om) in ot.Members)
            {
                if (!nt.Members.TryGetValue(mk, out var nm)) continue;
                var oldNode = om.Decl ?? om.Node;
                var newNode = nm.Decl ?? nm.Node;
                var ofp = oldNode?.SyntaxTree?.FilePath;
                var nfp = newNode?.SyntaxTree?.FilePath;
                if (string.IsNullOrEmpty(ofp) || string.IsNullOrEmpty(nfp) || string.Equals(ofp, nfp, StringComparison.OrdinalIgnoreCase)) continue;
                res.Add(new MovedMember { TypeName = key, MemberKey = mk, What = nm.What ?? mk, SameBody = om.Body == nm.Body, OldDecl = oldNode, NewDecl = newNode });
            }
        }
        return res;
    }

    internal static bool GlobalUsingsEqual(SyntaxNode oldRoot, SyntaxNode newRoot) =>
        GlobalUsingsOf(new[] { oldRoot }).SequenceEqual(GlobalUsingsOf(new[] { newRoot }));

    static bool IsLayoutField(MemberEntry m) =>
        !m.Static && !m.Const && (m.Kind is "field" or "fixedfield" or "event" || m.Kind == "prop" && m.FieldLike);

    static bool HasRunInit(MemberEntry m) =>
        !m.Const && !string.IsNullOrEmpty(m.Init) && (m.Kind is "field" or "fixedfield" or "event" || m.Kind == "prop" && m.FieldLike);

    internal static void InspectSameFileHeaderChange(SyntaxNode oldRoot, SyntaxNode newRoot, SemanticModel oldModel, SemanticModel realModel,
        string relPath, Action<Microsoft.CodeAnalysis.Text.TextSpan> markForce,
        Action<Microsoft.CodeAnalysis.Text.TextSpan> markHeaderLambda, Patcher patcher)
    {
        var o = Collect(oldRoot);
        var n = Collect(newRoot);
        foreach (var (key, ot) in o)
        {
            if (!n.TryGetValue(key, out var nt)) continue;
            if (ot.Decl is TypeDeclarationSyntax otd && nt.Decl is TypeDeclarationSyntax ntd)
            {
                var osym = oldModel.GetDeclaredSymbol(otd) as INamedTypeSymbol;
                var nsym = realModel.GetDeclaredSymbol(ntd) as INamedTypeSymbol;
                if ((osym == null) != (nsym == null) || (osym != null && Patcher.TypeHeaderSemKey(osym, oldRoot.SyntaxTree) != Patcher.TypeHeaderSemKey(nsym, newRoot.SyntaxTree)))
                    throw new UnsupportedException($"changed using / preprocessor directives in {relPath}, which changes the declaration of type {key}: needs a full compile");
            }
            else if (ot.Decl is DelegateDeclarationSyntax odd && nt.Decl is DelegateDeclarationSyntax ndd)
            {
                var osym = oldModel.GetDeclaredSymbol(odd);
                var nsym = realModel.GetDeclaredSymbol(ndd);
                if ((osym == null) != (nsym == null) || (osym != null && Patcher.MoveDeclKey(osym, oldRoot.SyntaxTree) != Patcher.MoveDeclKey(nsym, newRoot.SyntaxTree)))
                    throw new UnsupportedException($"changed using / preprocessor directives in {relPath}, which changes delegate {key}: needs a full compile");
            }
            foreach (var (mk, om) in ot.Members)
            {
                if (!nt.Members.TryGetValue(mk, out var nm)) continue;
                var oSymNode = om.Decl ?? om.Node;
                var nSymNode = nm.Decl ?? nm.Node;
                ISymbol oldSym = null, newSym = null;
                if (!mk.StartsWith("acc:", StringComparison.Ordinal))
                {
                    oldSym = oSymNode == null ? null : oldModel.GetDeclaredSymbol(oSymNode);
                    newSym = nSymNode == null ? null : realModel.GetDeclaredSymbol(nSymNode);
                    if (NoAccess(om.Sig) == NoAccess(nm.Sig))
                    {
                        if ((oldSym == null) != (newSym == null) || (oldSym != null && Patcher.SameFileDeclBindKey(oldSym, oldRoot.SyntaxTree) != Patcher.SameFileDeclBindKey(newSym, newRoot.SyntaxTree)))
                            throw new UnsupportedException($"changed using / preprocessor directives in {relPath}, which changes the declaration of {nm.What} in {key}: needs a full compile");
                    }
                }
                if (markHeaderLambda != null && oSymNode != null && nSymNode != null)
                {
                    var oldLams = Holder.LambdasIn(new[] { oSymNode });
                    var newLams = Holder.LambdasIn(new[] { nSymNode });
                    if (oldLams.Count > 0 && newLams.Count > 0)
                        foreach (var (ol, nl) in Holder.Align(oldLams, newLams))
                            if (nl != null && Holder.Text(ol) == Holder.Text(nl) && !patcher.MemberBodySemanticsMatch(oldModel, ol, realModel, nl, checkCallerLocation: false, out _))
                                markHeaderLambda(nl.Span);
                    var oldQs = oSymNode.DescendantNodesAndSelf().OfType<QueryExpressionSyntax>().ToList();
                    var newQs = nSymNode.DescendantNodesAndSelf().OfType<QueryExpressionSyntax>().ToList();
                    for (int qi = 0; qi < Math.Min(oldQs.Count, newQs.Count); qi++)
                        if (Holder.Text(oldQs[qi]) == Holder.Text(newQs[qi]) && !patcher.MemberBodySemanticsMatch(oldModel, oldQs[qi], realModel, newQs[qi], checkCallerLocation: false, out _))
                            markHeaderLambda(newQs[qi].Span);
                }
                if (nm.Const)
                {
                    if (om.Init == nm.Init && oldSym is IFieldSymbol ofs && newSym is IFieldSymbol nfs
                        && (ofs.HasConstantValue != nfs.HasConstantValue || !Equals(ofs.ConstantValue, nfs.ConstantValue)) && nm.Decl != null)
                        markForce(nm.Decl.Span);
                    continue;
                }
                if (om.Defaults == nm.Defaults && !string.IsNullOrEmpty(nm.Defaults) && oldSym is IMethodSymbol oms && newSym is IMethodSymbol nms
                    && oms.Parameters.Length == nms.Parameters.Length
                    && !oms.Parameters.Zip(nms.Parameters).All(p => p.First.HasExplicitDefaultValue == p.Second.HasExplicitDefaultValue && Equals(p.First.ExplicitDefaultValue, p.Second.ExplicitDefaultValue)))
                {
                    if (nm.Kind is "method" or "ctor" && nm.Decl is BaseMethodDeclarationSyntax bmd
                        && bmd.ParameterList?.Parameters.FirstOrDefault(p => p.Default != null)?.Default is { } defNode)
                        markForce(defNode.Span);
                    else
                        throw new UnsupportedException($"changed using / preprocessor directives in {relPath}, which changes default parameter values of {nm.What} in {key}: needs a full compile");
                }
                if (om.Body != nm.Body || om.Init != nm.Init) continue;
                if (nm.Kind is "method" or "get" or "set" or "add" or "remove" or "ctor" && nm.Body != null && nm.Decl != null && om.Decl != null)
                {
                    if (!patcher.MemberBodySemanticsMatch(oldModel, om.Decl, realModel, nm.Decl, checkCallerLocation: false, out _))
                        markForce(nm.Decl.Span);
                }
                else if (!string.IsNullOrEmpty(nm.Init))
                {
                    if (oSymNode != null && nSymNode != null && !patcher.MemberBodySemanticsMatch(oldModel, oSymNode, realModel, nSymNode, checkCallerLocation: false, out _))
                    {
                        if (!nm.Static && nm.Decl != null && (nm.Kind == "field" || AutoProp(nm)))
                            markForce(nm.Decl.Span);
                        else
                            throw new UnsupportedException($"changed using / preprocessor directives in {relPath}, which changes the initializer of {nm.What} in {key}: needs a full compile");
                    }
                }
                else if (nm.Kind is "cctor" or "other" or "fixedfield" && om.Node != null && nm.Node != null)
                {
                    if (!patcher.MemberBodySemanticsMatch(oldModel, om.Node, realModel, nm.Node, checkCallerLocation: false, out _))
                        throw new UnsupportedException($"changed using / preprocessor directives in {relPath}, which changes {nm.What} in {key}: needs a full compile");
                }
            }
        }
    }

    static List<string> GlobalUsingsOf(IEnumerable<SyntaxNode> roots) =>
        roots.OfType<CompilationUnitSyntax>().SelectMany(cu => cu.Usings)
             .Where(u => !u.GlobalKeyword.IsKind(SyntaxKind.None)).Select(N).OrderBy(x => x, StringComparer.Ordinal).ToList();

    // attribute mà IL weaver mạng xử lý (Mirror: SyncVar / Command / ClientRpc / TargetRpc; Netcode: ServerRpc / ClientRpc / Rpc; Fusion: Networked / Rpc)
    static readonly HashSet<string> WeaverAttrNames = new(StringComparer.Ordinal) { "SyncVar", "Networked", "ServerRpc", "ClientRpc", "TargetRpc" };
    static bool HasAttrName(SyntaxList<AttributeListSyntax> lists, string shortName) =>
        lists.Any(al => al.Attributes.Any(a => string.Equals(AttrShortName(a), shortName, StringComparison.Ordinal)));
    static bool HasWeaverAttr(SyntaxList<AttributeListSyntax> lists) =>
        lists.Any(al => al.Attributes.Any(a => AttrShortName(a) is string sn && WeaverAttrNames.Contains(sn)));

    // handledNewTypes: kiểu mới (khóa) đã được đưa sang assembly kiểu mới (NewTypes.cs): không coi là thay đổi
    // force: span (trong cây mới) của hàm / accessor / constructor / biến field chưa sửa nhưng phải vá lại (chỗ gọi trong đó sẽ đổi nghĩa khi
    // Unity biên dịch: hàm nó gọi bị xóa / đổi chữ ký, hoặc nó sẽ gắn sang thành viên mới) -> coi như thân / khởi tạo đã sửa
    public static List<Change> Diff(SyntaxNode oldRoot, SyntaxNode newRoot, ISet<string> handledNewTypes = null, ISet<Microsoft.CodeAnalysis.Text.TextSpan> force = null) =>
        Diff(new[] { oldRoot }, new[] { newRoot }, handledNewTypes,
            force == null ? null : n => n != null && n.SyntaxTree == newRoot.SyntaxTree && force.Contains(n.Span));

    public static List<Change> Diff(IReadOnlyList<SyntaxNode> oldRoots, IReadOnlyList<SyntaxNode> newRoots, ISet<string> handledNewTypes = null, Func<SyntaxNode, bool> forcedNode = null)
    {
        bool Forced(MemberEntry m) => forcedNode != null && m?.Decl != null && forcedNode(m.Decl);
        string defaultFile = newRoots.FirstOrDefault()?.SyntaxTree?.FilePath ?? oldRoots.FirstOrDefault()?.SyntaxTree?.FilePath;
        if (!GlobalUsingsOf(oldRoots).SequenceEqual(GlobalUsingsOf(newRoots)))
            throw new UnsupportedException("changed global using directives (affects name binding across all files in the assembly): needs a full compile",
                defaultFile != null ? new Culprit { File = defaultFile } : null);
        var o = Collect(oldRoots);
        var n = Collect(newRoots);
        var changes = new List<Change>();
        static string FileOf(SyntaxNode node, string fallback) => node?.SyntaxTree?.FilePath is { Length: > 0 } p ? p : fallback;
        foreach (var key in o.Keys.Union(n.Keys))
        {
            if (!o.TryGetValue(key, out var ot))
            {
                if (handledNewTypes != null && handledNewTypes.Any(k => key == k || key.StartsWith(k + "+", StringComparison.Ordinal))) continue;
                n.TryGetValue(key, out var addedType);
                string tFile = FileOf(addedType?.Decl, defaultFile);
                // kiểu lồng mới trong kiểu đã nạp: runtime không thêm được kiểu lồng vào kiểu cũ (kiểu mới cấp cao nhất thì NewTypes.cs nạp riêng)
                int plus = key.LastIndexOf('+');
                if (plus > 0 && o.ContainsKey(key[..plus])) throw new UnsupportedException($"added nested type {key} inside existing type {key[..plus]} (a loaded type cannot get new nested types; top-level new types are hot-loaded)", new Culprit { File = tFile, Type = key });
                throw new UnsupportedException($"added type {key}", new Culprit { File = tFile, Type = key });
            }
            string typeFile = FileOf(n.TryGetValue(key, out var nt) ? nt.Decl : ot.Decl, defaultFile);
            if (nt == null) throw new UnsupportedException($"removed type {key}", new Culprit { File = typeFile, Type = key });
            if (ot.Shape != nt.Shape)
            {
                if (!TypeModChange(ot, nt, key, out var modDesc, out var sealedAdded, out var sealedRemoved, out var modWhy))
                    throw new UnsupportedException($"changed the declaration of type {key} ({modWhy})", new Culprit { File = typeFile, Type = key });
                if (modDesc != null)
                    changes.Add(new Change { TypeName = key, Kind = "typeMod", Name = key, Decl = nt.Syntax, DeclChange = modDesc, SealedAdded = sealedAdded, SealedRemoved = sealedRemoved });
            }
            int before = changes.Count;
            bool initChanged = false;                       // biểu thức khởi tạo field / auto-property / event instance đổi
            var ctorChanged = new List<ConstructorDeclarationSyntax>(); // constructor instance đổi thân (kể cả ": base(...)")
            var handledAccPrefixes = new List<string>();
            // Xử lý mục khai báo "prop:..." trước "acc:..." để đổi khai báo property có thân gom gọn ở một chỗ
            foreach (var mk in ot.Members.Keys.Union(nt.Members.Keys).OrderBy(k => k.StartsWith("acc:", StringComparison.Ordinal) ? 1 : 0))
            {
                if (mk.StartsWith("acc:", StringComparison.Ordinal) && handledAccPrefixes.Any(p => mk.StartsWith(p, StringComparison.Ordinal)))
                    continue;
                ot.Members.TryGetValue(mk, out var om);
                nt.Members.TryGetValue(mk, out var nm);
                string mFile = FileOf((nm ?? om)?.Node ?? (nm ?? om)?.Decl, typeFile);
                var culprit = new Culprit { File = mFile, Type = key, Member = mk };
                if (om == null && nm.Kind == "enummember")
                {
                    // thành viên enum mới: như const mới (chỗ dùng trong code đã vá thay bằng giá trị); Consts.cs kiểm chỗ đọc tên enum
                    changes.Add(new Change { TypeName = key, Kind = "field", Name = nm.Name, Added = true, IsStatic = true, Decl = nm.Decl, Const = true, Enum = true, MemberKey = nm.Key });
                    continue;
                }
                // record: Equals / GetHashCode / ToString / PrintMembers / Deconstruct do trình biên dịch sinh theo field instance -> thêm / xóa
                // field instance (cả auto-property) đổi chúng: biên dịch đủ
                if (nt.Record && (nm ?? om) is { Static: false } rm && (rm.Kind == "field" || rm.Kind == "prop" && rm.FieldLike) && (om == null || nm == null))
                    throw new UnsupportedException($"{(om == null ? "added" : "removed")} {rm.What} {(om == null ? "to" : "from")} record {key} (changes its compiler-generated Equals / GetHashCode / ToString)", new Culprit { File = mFile, Type = key });
                if (om == null)
                {
                    // field mới của class (kể cả class generic và class lồng trong class generic), và field const / static của struct (không đổi bố cục bộ nhớ): giữ ở bảng phụ (HotFields)
                    if (nm.Kind == "field" && (!nt.Struct || nm.Static || nm.Const) && !nt.Interface && !nt.Weaved)
                    {
                        changes.Add(new Change { TypeName = key, Kind = "field", Name = nm.Name, Added = true, IsStatic = nm.Static, IsStruct = nt.Struct, Decl = nm.Decl, Const = nm.Const, Serialized = nm.Serialized, MemberKey = nm.Key });
                        continue;
                    }
                    if (nm.Kind == "field" && nt.Struct && !nm.Static && !nm.Const)
                        throw new UnsupportedException($"added {nm.What} to struct {key} (adding fields to a struct changes its memory layout: needs a full compile)", culprit);
                    if (nm.Kind == "prop" && !nm.FieldLike) continue; // property mới có thân: các accessor của nó là hàm mới
                    if (nm.Kind == "eventdecl") continue;               // event mới có add / remove tự viết: hai accessor là hàm mới
                    // operator mới làm code CŨ (chưa sửa) gắn khác khi biên dịch đủ: == / != (đang so tham chiếu), true / false, chuyển kiểu
                    // ngầm định (chọn overload, phép gán) -> biên dịch đủ. Operator khác (+, <, explicit...) vẫn có thể đổi nghĩa code cũ ("s" + foo,
                    // operator của lớp cha, (long)x khi đã có implicit int): Verify.OperatorRebound dò theo ngữ nghĩa trước khi vá
                    if (nm.Kind == "method" && nm.Name is "op_Equality" or "op_Inequality" or "op_True" or "op_False" or "op_Implicit")
                        throw new UnsupportedException($"added {nm.What} to {key} (code that was not edited may bind to it after a full compile)", culprit);
                    // auto-property mới { get; set; } (kể cả trong class generic), { get; } / { get; init; } trong class không generic, và static auto-property của struct: bảng phụ HotFields
                    if (nm.Kind == "prop" && nm.FieldLike && nm.Decl != null && !nm.Virtual && !nm.Iface && !nm.Attrs && (!nm.Generic || !nt.Generic)
                        && (!nt.Struct || nm.Static) && !nt.Interface && !nt.Weaved)
                    {
                        changes.Add(new Change { TypeName = key, Kind = "field", Name = nm.Name, Added = true, IsStatic = nm.Static, IsStruct = nt.Struct, Decl = nm.Decl, MemberKey = nm.Key });
                        continue;
                    }
                    if (nm.Kind == "prop" && nm.FieldLike && nt.Struct && !nm.Static)
                        throw new UnsupportedException($"added {nm.What} to struct {key} (adding auto-properties to a struct changes its memory layout: needs a full compile)", culprit);
                    if (nm.Kind == "prop" && nm.FieldLike && nm.Generic && nt.Generic && !nm.Attrs && !nm.Virtual && !nm.Iface)
                        throw new UnsupportedException($"added {nm.What} to {key} (only {{ get; set; }} auto-properties can be hot-patched; get-only / init auto-properties need a full compile)", culprit);
                    // override mới của class (hàm hoặc accessor get/set của virtual property): vá hàm gốc gần nhất nó ghi đè thành hàm điều phối theo kiểu của this (Override.cs)
                    if (nm.Kind is "method" or "get" or "set" && nm.Override && nm.Body != null && !nm.Generic && !nm.Iface && !nm.Attrs
                        && !nt.Generic && !nt.Interface && !nt.Struct && !nt.Weaved)
                    {
                        var oc = Make(key, nt, nm, added: true);
                        oc.Override = true;
                        changes.Add(oc);
                        continue;
                    }
                    if ((nm.Kind is "method" or "get" or "set" or "add" or "remove") && nm.Body != null && !nm.Virtual && !nm.Generic && !nm.Iface
                        && !nt.Generic && !nt.Interface && !(nm.Kind == "method" && IsUnityMessage(nm.Name)) && !nm.Attrs)
                    {
                        changes.Add(Make(key, nt, nm, added: true));
                        continue;
                    }
                    // hàm helper mới trong class generic (không ảo, không generic riêng, không struct): đi theo đường Redirect (bản generic trong holder, chỗ gọi gọi thẳng)
                    if (nm.Kind == "method" && nm.Body != null && !nm.Virtual && !nm.Generic && !nm.Iface && !nm.Attrs
                        && nt.Generic && !nt.Struct && !nt.Interface && !nt.Weaved && !IsUnityMessage(nm.Name)
                        && nm.Decl is MethodDeclarationSyntax gmd && !gmd.Modifiers.Any(SyntaxKind.ExternKeyword) && !gmd.Modifiers.Any(SyntaxKind.PartialKeyword))
                    {
                        var gc = Make(key, nt, nm, added: true);
                        gc.Redirect = true;
                        changes.Add(gc);
                        continue;
                    }
                    // constructor instance mới trên class (không phải UnityEngine.Object: Holder.Ctor kiểm tiếp):
                    // - thêm parameterless ctor tường minh lần đầu: thay cho implicit .ctor() đã có trong DLL -> detour trực tiếp (ctorChanged)
                    // - thêm ctor có tham số (kể cả ctor đầu tiên; QuickCheck đã chặn mọi lời gọi new Foo() cũ bị vỡ): gọi qua Holder (added: true)
                    if (nm.Kind == "ctor" && nm.Body != null && !nm.Static && !nm.Attrs
                        && !nt.Struct && !nt.Generic && !nt.Record && !nt.Interface && !nt.Weaved)
                    {
                        bool hadExplicitCtor = ot.Members.Values.Any(x => x.Kind == "ctor");
                        if (!hadExplicitCtor && nm.Key == "ctor:()")
                        {
                            ctorChanged.Add((ConstructorDeclarationSyntax)nm.Decl);
                            continue;
                        }
                        var ac = Make(key, nt, nm, added: true);
                        if (nm.Decl is ConstructorDeclarationSyntax acd && (acd.Initializer == null || acd.Initializer.ThisOrBaseKeyword.IsKind(SyntaxKind.BaseKeyword)))
                        {
                            var inits = nt.Parts.SelectMany(Initializers).ToList();
                            if (inits.Count > 0)
                            {
                                var sc = new List<SyntaxNode> { acd };
                                sc.AddRange(inits);
                                ac.Scopes = sc;
                            }
                        }
                        changes.Add(ac);
                        continue;
                    }
                    // Unity message mới mà bridge gọi được (Messages.cs kiểm tiếp theo ngữ nghĩa: MonoBehaviour, lớp cha, [ExecuteAlways])
                    if (nm.Kind == "method" && nm.Decl is MethodDeclarationSyntax md && Patcher.MessageCandidate(nm.Name, md.ParameterList.Parameters.Count)
                        && nm.Body != null && !nm.Virtual && !nm.Generic && !nm.Iface && !nm.Attrs && !nt.Generic && !nt.Interface && !nt.Struct && !nt.Weaved)
                    {
                        var mc = Make(key, nt, nm, added: true);
                        mc.Message = true;
                        changes.Add(mc);
                        continue;
                    }
                    if (nm.Virtual)
                        throw new UnsupportedException($"added {(nm.Override ? "override" : "virtual / abstract")} {nm.What} to {key} (vtable change: needs a full compile)", culprit);
                    // hàm mới có attribute: Unity / reflection tìm theo attribute ([MenuItem], [ContextMenu], [RuntimeInitializeOnLoadMethod],
                    // [Test]...) chỉ lúc nạp domain -> vá vào cũng không ai gọi: biên dịch đủ
                    throw new UnsupportedException(nm.Attrs ? $"added {nm.What} with attributes to {key} (Unity only looks for attributes when loading code)" : $"added {nm.What} to {key}", culprit);
                }
                // field Unity serialize: xóa / đổi tên / đổi kiểu thì lần biên dịch đủ sẽ mất dữ liệu scene / prefab của field đó
                string keep = om.Kind == "field" && om.Serialized ? $" (Unity serializes this field: to rename it, add [UnityEngine.Serialization.FormerlySerializedAs(\"{om.Name}\")] to the new field to keep scene / prefab data)" : "";
                if (nm == null)
                {
                    // operator / chuyển kiểu bị xóa (hoặc đổi tham số): chỗ dùng chưa sửa (a + b, (int)x) không mang tên hàm, RemovedMethods dò theo
                    // tên không thấy -> IL cũ vẫn gọi operator đã xóa, biên dịch đủ thì gắn sang operator khác (lớp cha) hoặc báo lỗi
                    if (om.Kind == "method" && om.Name.StartsWith("op_", StringComparison.Ordinal))
                        throw new UnsupportedException($"removed / changed {om.What} in {key} (code that was not edited may use it through operator syntax, which the hot patcher cannot track): needs a full compile", culprit);
                    // hàm thường bị xóa (hoặc đổi tham số: chữ ký mới là hàm THÊM MỚI): hàm cũ nằm lại trong DLL, không gọi tới nữa. Patcher kiểm
                    // không chỗ nào chưa sửa còn nhắc tên nó (IL cũ ở đó vẫn gọi thẳng hàm cũ) -> không thì biên dịch đủ
                    if (om.Kind == "method" && om.Body != null && !om.Virtual && !om.Generic && !om.Iface && !om.Attrs && !IsUnityMessage(om.Name)
                        && !ot.Generic && !ot.Interface && !ot.Weaved)
                    {
                        changes.Add(new Change { TypeName = key, Kind = "removed", Name = om.Name, IsStatic = om.Static, IsStruct = ot.Struct, Decl = om.Decl, MemberKey = om.Key });
                        continue;
                    }
                    // field KHÔNG được Unity serialize bị xóa (hoặc đổi tên: tên mới là field thêm mới, giữ ở bảng phụ HotFields): field cũ nằm lại, không ai
                    // dùng. Struct instance field: xóa đổi bố cục bộ nhớ -> biên dịch đủ (như thêm field struct)
                    if ((om.Kind == "field" && (!om.Serialized || nt.Members.Values.Any(x => x.Kind == "field" && x.FormerlyAs?.Contains(om.Name) == true)) || AutoProp(om))
                        && !(ot.Struct && !om.Static) && !ot.Weaved && !ot.Interface && !ot.Generic)
                    {
                        changes.Add(new Change { TypeName = key, Kind = "removedField", Name = om.Name, IsStatic = om.Static, IsStruct = ot.Struct, Decl = om.Decl, MemberKey = om.Key });
                        continue;
                    }
                    throw new UnsupportedException($"removed {om.What} from {key}{keep}", culprit);
                }
                // field KHÔNG serialize đổi kiểu / modifier (int count -> float count, thêm static / readonly): field cũ nằm lại trong DLL, field mới
                // cùng tên ở bảng phụ HotFields (như đổi tên); chỗ dùng chưa sửa được vá lại (Repatch.cs), chỗ ở assembly khác -> biên dịch đủ
                // (RemovedMethods). Giá trị cũ mất (khởi tạo lại ở lần đọc đầu), như biên dịch đủ: domain reload cũng bỏ field không serialize.
                if (om.Sig != nm.Sig && NoAccess(om.Sig) != NoAccess(nm.Sig) && (om.Kind == "field" && nm.Kind == "field" && !om.Serialized && !nm.Serialized && !om.Const && !nm.Const
                                         || AutoProp(om) && AutoProp(nm))
                    && !ot.Weaved && !nt.Weaved && !nt.Struct && !nt.Generic && !nt.Interface && !ot.Record && !nt.Record)
                {
                    changes.Add(new Change { TypeName = key, Kind = "removedField", Name = om.Name, IsStatic = om.Static, IsStruct = ot.Struct, Decl = om.Decl, MemberKey = om.Key });
                    changes.Add(new Change { TypeName = key, Kind = "field", Name = nm.Name, Added = true, TypeChangedField = true, IsStatic = nm.Static, Decl = nm.Decl, Const = nm.Const, Serialized = nm.Serialized, MemberKey = nm.Key });
                    continue;
                }
                // chỉ đổi public / private / protected / internal: lúc chạy không đổi gì (bản vá bỏ kiểm quyền truy cập, DLL giữ hàm cũ); Patcher
                // kiểm chỗ gọi có thể gắn khác (overload / extension / thành viên lớp cha cùng tên). Hàm ảo / interface: đổi vtable -> biên dịch đủ.
                // Field: Unity serialize theo public -> đổi trạng thái serialize thì biên dịch đủ (Inspector, dữ liệu scene)
                if (om.Sig != nm.Sig && NoAccess(om.Sig) == NoAccess(nm.Sig) && !om.Virtual && !nm.Virtual && !om.Iface && !nm.Iface && om.Serialized == nm.Serialized
                    && nm.Kind is "method" or "get" or "set" or "add" or "remove" or "ctor" or "field" or "prop" or "eventdecl" or "event" && !nt.Interface)
                {
                    if (!changes.Any(x => x.Kind == "access" && x.TypeName == key && x.Name == nm.Name))
                        changes.Add(new Change { TypeName = key, Kind = "access", Name = nm.Name ?? nm.What, IsStatic = nm.Static, Decl = nm.Decl, MemberKey = mk });
                }
                else if (om.Sig != nm.Sig && om.Kind == "field" && NoAccess(om.Sig) == NoAccess(nm.Sig) && om.Serialized != nm.Serialized)
                    throw new UnsupportedException($"changed the access of {nm.What} in {key}, which changes whether Unity serializes it (Inspector, scene / prefab data)", culprit);
                else if (om.Sig != nm.Sig && om.Kind == "method" && nm.Kind == "method" && om.Decl is MethodDeclarationSyntax omd && nm.Decl is MethodDeclarationSyntax nmd)
                {
                    HandleMethodDeclChange(key, ot, nt, om, nm, omd, nmd, mk, culprit, changes);
                    continue;
                }
                else if (om.Sig != nm.Sig && om.Kind == "prop" && nm.Kind == "prop" && mk.StartsWith("prop:", StringComparison.Ordinal)
                         && !mk.StartsWith("prop:this[", StringComparison.Ordinal))
                {
                    string propSubKey = mk["prop:".Length..];
                    handledAccPrefixes.Add("acc:" + propSubKey + ":");
                    HandlePropDeclChange(key, ot, nt, om, nm, propSubKey, mk, Forced, culprit, changes, ref initChanged);
                    continue;
                }
                else if (om.Sig != nm.Sig) throw new UnsupportedException($"changed the declaration of {nm.What} in {key}{keep}", culprit);
                // const / thành viên enum đổi giá trị: giá trị đã chép vào mọi chỗ dùng lúc biên dịch -> vá lại các hàm dùng nó (Consts.cs)
                if (nm.Const && (om.Init != nm.Init || Forced(nm)))
                {
                    changes.Add(new Change { TypeName = key, Kind = "const", Name = nm.Name, IsStatic = true, Decl = nm.Decl, Const = true, Enum = nm.Kind == "enummember", MemberKey = mk });
                    continue;
                }
                if (nm.Const) continue;
                // giá trị mặc định của tham số đổi: chỗ gọi bỏ trống đối số đã chép giá trị cũ -> vá lại chúng (Consts.cs); thân (nếu đổi) vá như thường
                bool forcedDefaults = forcedNode != null && (nm.Decl as BaseMethodDeclarationSyntax)?.ParameterList?.Parameters.Any(p => p.Default != null && forcedNode(p.Default)) == true;
                if (om.Defaults != nm.Defaults || forcedDefaults)
                    changes.Add(new Change { TypeName = key, Kind = "defaults", Name = nm.Name, IsStatic = nm.Static, Decl = nm.Decl, MemberKey = mk });
                var omFile = (om.Node ?? om.Decl)?.SyntaxTree?.FilePath;
                var nmFile = (nm.Node ?? nm.Decl)?.SyntaxTree?.FilePath;
                bool movedFile = !string.IsNullOrEmpty(omFile) && !string.IsNullOrEmpty(nmFile) && !string.Equals(omFile, nmFile, StringComparison.OrdinalIgnoreCase);
                if (movedFile && nt.Struct && IsLayoutField(nm))
                    throw new UnsupportedException($"moved instance {nm.What} of struct {key} to another partial file (changes struct field order / memory layout): needs a full compile", culprit);
                if (movedFile && (!string.IsNullOrEmpty(om.Init) || !string.IsNullOrEmpty(nm.Init)))
                    throw new UnsupportedException($"moved {nm.What} with an initializer in {key} to another partial file (field initialization order across files is chosen by the compiler): needs a full compile", culprit);
                if (movedFile && nm.Kind == "ctor" && nt.Parts.GroupBy(p => p.SyntaxTree?.FilePath ?? "", StringComparer.OrdinalIgnoreCase)
                        .Count(g => g.Any(p => Initializers(p).Count > 0 || p.Members.OfType<ConstructorDeclarationSyntax>().Any(c => !c.Modifiers.Any(SyntaxKind.StaticKeyword)))) > 1)
                    throw new UnsupportedException($"moved constructor of {key} across partial files that also have initializers / constructors: needs a full compile", culprit);
                if (om.Init != nm.Init || nm.Init != null && Forced(nm))
                {
                    // khởi tạo static đã chạy (static constructor) từ lúc kiểu được dùng: vá thân cũng không chạy lại. Field / auto-property
                    // static không serialize: thành field mới cùng tên ở bảng phụ HotFields (như đổi kiểu, dòng 389), khởi tạo MỚI chạy ở lần
                    // đọc đầu, mọi chỗ dùng chưa sửa vá lại (Repatch.cs), chỗ dùng ở assembly khác -> biên dịch đủ. Giá trị cũ bỏ, như sau
                    // biên dịch đủ (domain reload cũng chạy lại khởi tạo static). Còn lại (struct, generic, weaved...) -> biên dịch đủ
                    if (nm.Static)
                    {
                        if ((om.Kind == "field" && nm.Kind == "field" && !om.Serialized && !nm.Serialized && !om.Const && !nm.Const || AutoProp(om) && AutoProp(nm))
                            && nm.Init != null && !ot.Weaved && !nt.Weaved && !nt.Generic && !nt.Interface
                            && !ot.Members.Values.Any(x => x.Kind == "cctor") && !nt.Members.Values.Any(x => x.Kind == "cctor"))
                        {
                            changes.Add(new Change { TypeName = key, Kind = "removedField", Name = om.Name, IsStatic = true, IsStruct = ot.Struct, Decl = om.Decl, MemberKey = om.Key });
                            changes.Add(new Change { TypeName = key, Kind = "field", Name = nm.Name, Added = true, TypeChangedField = true, Reinit = true, IsStatic = true, IsStruct = nt.Struct, Decl = nm.Decl, MemberKey = nm.Key });
                            continue;
                        }
                        throw new UnsupportedException($"changed the initializer of static {nm.What} in {key} (it already ran)", culprit);
                    }
                    initChanged = true; // khởi tạo instance: dựng lại các constructor chạy nó (dưới)
                }
                if (om.Body == nm.Body && !(Forced(nm) && nm.Body != null)) continue; // field buộc vá: chỉ khởi tạo (trên)
                if (nm.Kind == "ctor")
                {
                    ctorChanged.Add((ConstructorDeclarationSyntax)nm.Decl);
                    continue;
                }
                if (nm.Body == null || nm.FieldLike) throw new UnsupportedException($"edited {nm.What} in {key}", culprit);
                // hàm instance (không generic) của class generic: Holder.GenericMethods kiểm tiếp (tham số kiểu phải là kiểu tham chiếu)
                // hàm generic M<T> hoặc hàm static của kiểu generic C<T>.M(): không vá được chính nó (mã dùng chung nhận ngữ cảnh generic qua tham số ẩn) ->
                // chuyển hướng: mọi chỗ gọi gọi thẳng bản mới (Patcher.RedirectSites, Holder)
                // struct: chỉ hàm static (instance thì this phải đóng hộp, thay đổi của nó mất)
                bool redirect = (nm.Generic || nt.Generic && nm.Static) && (!nt.Struct || nm.Static) && nm.Kind == "method" && !nm.Virtual && !nm.Override && !nm.Iface
                                && nm.Decl is MethodDeclarationSyntax gm
                                && !gm.Modifiers.Any(SyntaxKind.ExternKeyword) && !gm.Modifiers.Any(SyntaxKind.PartialKeyword);
                if (!redirect && (nm.Generic || nt.Generic && (nm.Static || nt.Struct)))
                    throw new UnsupportedException($"edited generic {nm.What} in {key}" + (nm.Generic ? " (generic methods of a generic class / virtual / partial: not hot-patched; others are, by re-patching their callers)" : ""), culprit);
                // partial: các phần ở file khác được đưa vào bản vá cùng (Patcher.PartialParts) để kiểu đủ thành viên
                if (nt.Interface) throw new UnsupportedException($"edited interface {key}", culprit);
                // cài đặt interface tường minh (void IFoo.Bar(), accessor của int IFoo.P): sửa thân vá như hàm thường (hàm private tên
                // "Ns.IFoo.Bar" trong DLL, tìm theo tên metadata + interface được cài). Trong kiểu generic: chưa làm; thêm / xóa / đổi -> biên dịch đủ
                if (nm.Iface && nt.Generic)
                    throw new UnsupportedException($"edited {nm.What}, an explicit interface implementation in a generic type", culprit);
                var made = Make(key, nt, nm, added: false);
                made.InGeneric = nt.Generic;
                made.Redirect = redirect;
                made.OldScopes = om.Decl != null ? new List<SyntaxNode> { om.Decl } : null;
                changes.Add(made);
            }
            if (nt.Struct)
            {
                var oInstFields = ot.OrderedMembers.Where(m => IsLayoutField(m) && nt.Members.ContainsKey(m.Key)).Select(m => m.Key).ToList();
                var nInstFields = nt.OrderedMembers.Where(m => IsLayoutField(m) && ot.Members.ContainsKey(m.Key)).Select(m => m.Key).ToList();
                if (!oInstFields.SequenceEqual(nInstFields))
                    throw new UnsupportedException($"reordered instance fields of struct {key} (changes struct memory layout: needs a full compile)", new Culprit { File = typeFile, Type = key });
            }
            var oInstInits = ot.OrderedMembers.Where(m => !m.Static && HasRunInit(m) && nt.Members.TryGetValue(m.Key, out var nm0) && !nm0.Static && HasRunInit(nm0)).Select(m => m.Key).ToList();
            var nInstInits = nt.OrderedMembers.Where(m => !m.Static && HasRunInit(m) && ot.Members.TryGetValue(m.Key, out var om0) && !om0.Static && HasRunInit(om0)).Select(m => m.Key).ToList();
            if (!oInstInits.SequenceEqual(nInstInits))
                throw new UnsupportedException($"reordered instance field / property initializers of {key} (changes initialization order: needs a full compile)", new Culprit { File = typeFile, Type = key });
            var oStatInits = ot.OrderedMembers.Where(m => m.Static && HasRunInit(m) && nt.Members.TryGetValue(m.Key, out var nm1) && nm1.Static && HasRunInit(nm1)).Select(m => m.Key).ToList();
            var nStatInits = nt.OrderedMembers.Where(m => m.Static && HasRunInit(m) && ot.Members.TryGetValue(m.Key, out var om1) && om1.Static && HasRunInit(om1)).Select(m => m.Key).ToList();
            if (!oStatInits.SequenceEqual(nStatInits))
                throw new UnsupportedException($"reordered static field / property initializers of {key} (changes static initialization order: needs a full compile)", new Culprit { File = typeFile, Type = key });
            if (initChanged || ctorChanged.Count > 0) changes.AddRange(Ctors(key, ot, nt, initChanged, ctorChanged, typeFile));
            // đổi tên field: [FormerlySerializedAs("cũ")], hoặc đúng một field xóa + một field thêm cùng kiểu, cùng static -> field mới lấy giá trị cũ
            // Không ghép Reinit (cùng tên, đổi initializer static) vì Carry sẽ đọc hộp rỗng của chính nó thay vì chạy initializer mới
            var gone = changes.Skip(before).Where(x => x.Kind == "removedField" && ot.Members.TryGetValue(x.MemberKey, out var g) && g.Kind == "field").ToList();
            var fresh = changes.Skip(before).Where(x => x.Kind == "field" && x.Added && !x.Const && !x.Reinit && nt.Members.TryGetValue(x.MemberKey, out var g) && g.Kind == "field").ToList();
            foreach (var a in fresh)
            {
                var am = nt.Members[a.MemberKey];
                var from = gone.FirstOrDefault(x => am.FormerlyAs?.Contains(x.Name) == true);
                if (from == null && gone.Count == 1 && fresh.Count == 1 && ot.Members[gone[0].MemberKey] is { } gm && gm.FieldType == am.FieldType && gm.Static == am.Static
                    && ot.Members.Values.Count(x => x.Kind == "field") == nt.Members.Values.Count(x => x.Kind == "field"))
                    from = gone[0];
                if (from != null && from.Name != a.Name && ot.Members[from.MemberKey].FieldType == am.FieldType && ot.Members[from.MemberKey].Static == am.Static) a.CarryFrom = from.Name;
            }
            if (changes.Count > before && (nt.Weaved || ot.Weaved))
                throw new UnsupportedException($"edited {key}: the type has networking code (NetworkBehaviour / [SyncVar] / RPC) that an IL weaver rewrites after compiling, which hot reload would lose",
                    new Culprit { File = typeFile, Type = key });
        }
        return changes;
    }

    // Kiểm thay đổi hình dạng kiểu có CHỈ là thêm / bỏ partial, sealed, unsafe (hoặc tách sang phần partial mới) mà không đổi bố cục hay không
    static bool TypeModChange(TypeEntry ot, TypeEntry nt, string key, out string desc, out bool sealedAdded, out bool sealedRemoved, out string why)
    {
        desc = null;
        sealedAdded = sealedRemoved = false;
        why = "base types, attributes, or modifiers changed";
        if (ot.Interface || nt.Interface) { why = "interface declaration changed"; return false; }
        if (ot.Enum || nt.Enum) { why = "enum declaration changed"; return false; }
        if (ot.Syntax == null || nt.Syntax == null) { why = "delegate declaration changed"; return false; }
        if (ot.Weaved || nt.Weaved) { why = "network-weaved type declaration changed"; return false; }
        static string KindOf(TypeDeclarationSyntax d) => d is RecordDeclarationSyntax r
            ? "record " + (r.ClassOrStructKeyword.IsKind(SyntaxKind.StructKeyword) ? "struct" : "class")
            : d.Keyword.Text;
        var okinds = ot.Parts.Select(KindOf).Distinct().ToList();
        var nkinds = nt.Parts.Select(KindOf).Distinct().ToList();
        if (okinds.Count != 1 || nkinds.Count != 1 || okinds[0] != nkinds[0])
        {
            why = $"type kind changed ({string.Join("/", okinds)} -> {string.Join("/", nkinds)}): needs a full compile";
            return false;
        }
        string oRecParams = string.Join("|", ot.Parts.Select(p => (p as RecordDeclarationSyntax)?.ParameterList is { } pl ? N(pl) : "").Where(s => s.Length > 0));
        string nRecParams = string.Join("|", nt.Parts.Select(p => (p as RecordDeclarationSyntax)?.ParameterList is { } pl ? N(pl) : "").Where(s => s.Length > 0));
        if (oRecParams != nRecParams) { why = "record primary constructor parameters changed: needs a full compile"; return false; }

        string oAttrs = string.Join(" ", ot.Parts.Select(p => NUnsafeAttrs(p.AttributeLists)).Where(s => s.Length > 0));
        string nAttrs = string.Join(" ", nt.Parts.Select(p => NUnsafeAttrs(p.AttributeLists)).Where(s => s.Length > 0));
        if (oAttrs != nAttrs) { why = "attributes on the type changed: needs a full compile"; return false; }

        var oTps = ot.Parts.Select(p => N(p.TypeParameterList)).Distinct().ToList();
        var nTps = nt.Parts.Select(p => N(p.TypeParameterList)).Distinct().ToList();
        if (!oTps.SequenceEqual(nTps)) { why = "generic type parameters changed: needs a full compile"; return false; }

        static List<string> DistinctSeq(IEnumerable<string> seq)
        {
            var res = new List<string>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var s in seq) if (s.Length > 0 && seen.Add(s)) res.Add(s);
            return res;
        }
        var oBases = DistinctSeq(ot.Parts.SelectMany(p => p.BaseList?.Types.Select(N) ?? Enumerable.Empty<string>()));
        var nBases = DistinctSeq(nt.Parts.SelectMany(p => p.BaseList?.Types.Select(N) ?? Enumerable.Empty<string>()));
        if (!oBases.SequenceEqual(nBases)) { why = "base class or implemented interfaces changed: needs a full compile"; return false; }

        var oCons = DistinctSeq(ot.Parts.SelectMany(p => p.ConstraintClauses.Select(N)));
        var nCons = DistinctSeq(nt.Parts.SelectMany(p => p.ConstraintClauses.Select(N)));
        if (!oCons.SequenceEqual(nCons)) { why = "generic type parameter constraints changed: needs a full compile"; return false; }

        var oMods = ot.Parts.SelectMany(p => p.Modifiers.Select(m => m.Text)).ToHashSet(StringComparer.Ordinal);
        var nMods = nt.Parts.SelectMany(p => p.Modifiers.Select(m => m.Text)).ToHashSet(StringComparer.Ordinal);
        static bool AllowedMod(string m) => m is "partial" or "sealed" or "unsafe";
        var oOther = oMods.Where(m => !AllowedMod(m)).OrderBy(m => m, StringComparer.Ordinal).ToList();
        var nOther = nMods.Where(m => !AllowedMod(m)).OrderBy(m => m, StringComparer.Ordinal).ToList();
        if (!oOther.SequenceEqual(nOther))
        {
            var diff = oOther.Except(nOther).Concat(nOther.Except(oOther)).Distinct().ToList();
            why = $"modifier(s) {string.Join(", ", diff)} changed (only partial, sealed, and unsafe can be hot-patched): needs a full compile";
            return false;
        }

        string[] allowed = { "partial", "sealed", "unsafe" };
        var added = allowed.Where(m => !oMods.Contains(m) && nMods.Contains(m)).ToList();
        var removed = allowed.Where(m => oMods.Contains(m) && !nMods.Contains(m)).ToList();
        sealedAdded = added.Contains("sealed");
        sealedRemoved = removed.Contains("sealed");
        if (added.Count > 0 || removed.Count > 0)
        {
            string shortName = ShortTypeName(key);
            var parts = new List<string>();
            if (added.Count > 0) parts.Add("added " + string.Join(", ", added));
            if (removed.Count > 0) parts.Add("removed " + string.Join(", ", removed));
            desc = $"modifiers of type {shortName} changed ({string.Join("; ", parts)})";
        }
        return true;
    }

    static string ShortTypeName(string key)
    {
        int dot = key.LastIndexOf('.');
        string s = dot >= 0 ? key[(dot + 1)..] : key;
        int tick = s.IndexOf('`');
        return tick >= 0 ? s[..tick] : s;
    }

    // Xử lý hàm không ảo đổi khai báo mà giữ nguyên kiểu tham số (kiểu trả về, async, static, unsafe, tên tham số)
    static void HandleMethodDeclChange(string key, TypeEntry ot, TypeEntry nt, MemberEntry om, MemberEntry nm,
        MethodDeclarationSyntax omd, MethodDeclarationSyntax nmd, string mk, Culprit culprit, List<Change> changes)
    {
        if (ot.Interface || nt.Interface)
            throw new UnsupportedException($"changed the declaration of {nm.What} in interface {key} (interface method declarations need a full compile)", culprit);
        if (om.Virtual || nm.Virtual)
        {
            string vkind = om.Override || nm.Override ? "override"
                : omd.Modifiers.Any(SyntaxKind.AbstractKeyword) || nmd.Modifiers.Any(SyntaxKind.AbstractKeyword) ? "abstract" : "virtual";
            throw new UnsupportedException($"changed the declaration of {vkind} {nm.What} in {key} ({vkind} method signature changes affect the vtable: needs a full compile)", culprit);
        }
        if (om.Iface || nm.Iface)
            throw new UnsupportedException($"changed the declaration of explicit interface implementation {nm.What} in {key} (interface contract: needs a full compile)", culprit);
        bool paramAttrs = omd.ParameterList.Parameters.Any(p => HasUnsafeAttrs(p.AttributeLists)) || nmd.ParameterList.Parameters.Any(p => HasUnsafeAttrs(p.AttributeLists));
        if (om.Attrs || nm.Attrs || paramAttrs)
            throw new UnsupportedException($"changed the declaration of {nm.What} with attributes in {key} (attributes are inspected at load time: needs a full compile)", culprit);
        if (om.Generic || nm.Generic || ot.Generic || nt.Generic)
            throw new UnsupportedException($"changed the declaration of generic {nm.What} in {key} (generic method / generic type method declaration changes need a full compile)", culprit);
        if (om.Body == null || nm.Body == null
            || omd.Modifiers.Any(SyntaxKind.ExternKeyword) || nmd.Modifiers.Any(SyntaxKind.ExternKeyword)
            || omd.Modifiers.Any(SyntaxKind.PartialKeyword) || nmd.Modifiers.Any(SyntaxKind.PartialKeyword))
            throw new UnsupportedException($"changed the declaration of extern / partial {nm.What} in {key} (needs a full compile)", culprit);
        if (omd.ReturnType is RefTypeSyntax || nmd.ReturnType is RefTypeSyntax)
            throw new UnsupportedException($"changed the declaration of ref-returning {nm.What} in {key} (ref return signature changes need a full compile)", culprit);

        static bool AllowedMethodMod(string m) => m is "public" or "private" or "protected" or "internal" or "static" or "async" or "unsafe" or "new";
        var oExtra = omd.Modifiers.Select(m => m.Text).Where(m => !AllowedMethodMod(m)).OrderBy(m => m, StringComparer.Ordinal).ToList();
        var nExtra = nmd.Modifiers.Select(m => m.Text).Where(m => !AllowedMethodMod(m)).OrderBy(m => m, StringComparer.Ordinal).ToList();
        if (!oExtra.SequenceEqual(nExtra))
        {
            var diff = oExtra.Except(nExtra).Concat(nExtra.Except(oExtra)).Distinct().ToList();
            throw new UnsupportedException($"changed modifier(s) {string.Join(", ", diff)} of {nm.What} in {key}: needs a full compile", culprit);
        }

        bool retChanged = N(omd.ReturnType) != N(nmd.ReturnType);
        bool staticChanged = om.Static != nm.Static;
        bool asyncChanged = omd.Modifiers.Any(SyntaxKind.AsyncKeyword) != nmd.Modifiers.Any(SyntaxKind.AsyncKeyword);
        bool paramNamesChanged = NoDefaults(omd.ParameterList) != NoDefaults(nmd.ParameterList);
        if (IsUnityMessage(nm.Name) && (retChanged || staticChanged || asyncChanged))
            throw new UnsupportedException($"changed the declaration of Unity message {nm.What} in {key} (Unity caches message signatures when loading types: needs a full compile)", culprit);
        if (paramNamesChanged && om.Defaults != nm.Defaults)
            throw new UnsupportedException($"changed both parameter names and default values of {nm.What} in {key}: needs a full compile", culprit);
        string desc = DescribeMethodChange(nm.Name, omd, nmd, retChanged, staticChanged, paramNamesChanged);

        // Nhánh 1: CHỈ đổi async / unsafe / new / access / tên tham số (chữ ký CLR trong DLL giữ nguyên) -> detour tại chỗ, cả delegate / SendMessage cũ cũng chạy code mới
        if (!retChanged && !staticChanged)
        {
            string oAcc = string.Join(" ", omd.Modifiers.Select(m => m.Text).Where(m => m is "public" or "private" or "protected" or "internal").OrderBy(m => m, StringComparer.Ordinal));
            string nAcc = string.Join(" ", nmd.Modifiers.Select(m => m.Text).Where(m => m is "public" or "private" or "protected" or "internal").OrderBy(m => m, StringComparer.Ordinal));
            if (oAcc != nAcc && !changes.Any(x => x.Kind == "access" && x.TypeName == key && x.Name == nm.Name))
                changes.Add(new Change { TypeName = key, Kind = "access", Name = nm.Name, IsStatic = nm.Static, Decl = nm.Decl, MemberKey = mk });
            if (om.Defaults != nm.Defaults)
                changes.Add(new Change { TypeName = key, Kind = "defaults", Name = nm.Name, IsStatic = nm.Static, Decl = nm.Decl, MemberKey = mk });
            var made = Make(key, nt, nm, added: false);
            made.OldScopes = new List<SyntaxNode> { omd };
            made.DeclChange = desc;
            made.ParamNamesChanged = paramNamesChanged;
            changes.Add(made);
            return;
        }

        // Nhánh 2: đổi kiểu trả về / static -> hàm mới thêm ở class phụ, vá lại chỗ gọi (kèm detour thunk từ hàm cũ nếu chữ ký cũ tương thích; struct instance dùng ref receiver)
        var added = Make(key, nt, nm, added: true);
        added.DeclChange = desc;
        if (om.Static == nm.Static) added.OldScopes = new List<SyntaxNode> { omd };
        changes.Add(new Change
        {
            TypeName = key, Kind = "removed", Name = om.Name, IsStatic = om.Static, IsStruct = ot.Struct,
            Decl = omd, MemberKey = om.Key, DeclChange = desc, OldScopes = new List<SyntaxNode> { omd },
            PairedAdded = added,
        });
        changes.Add(added);
    }

    static string DescribeMethodChange(string name, MethodDeclarationSyntax omd, MethodDeclarationSyntax nmd, bool retChanged, bool staticChanged, bool paramNamesChanged)
    {
        var parts = new List<string>();
        if (retChanged) parts.Add($"return type of {name} changed ({omd.ReturnType.ToString().Trim()} -> {nmd.ReturnType.ToString().Trim()})");
        if (staticChanged) parts.Add(nmd.Modifiers.Any(SyntaxKind.StaticKeyword) ? $"added static to {name}" : $"removed static from {name}");
        bool oAsync = omd.Modifiers.Any(SyntaxKind.AsyncKeyword), nAsync = nmd.Modifiers.Any(SyntaxKind.AsyncKeyword);
        if (oAsync != nAsync) parts.Add(nAsync ? $"added async to {name}" : $"removed async from {name}");
        bool oUnsafe = omd.Modifiers.Any(SyntaxKind.UnsafeKeyword), nUnsafe = nmd.Modifiers.Any(SyntaxKind.UnsafeKeyword);
        if (oUnsafe != nUnsafe) parts.Add(nUnsafe ? $"added unsafe to {name}" : $"removed unsafe from {name}");
        if (paramNamesChanged && parts.Count == 0) parts.Add($"parameter names of {name} changed");
        return parts.Count > 0 ? string.Join("; ", parts) : $"declaration of {name} changed";
    }

    // Xử lý property có thân đổi kiểu, static, unsafe, hoặc thêm / bỏ accessor (get <-> get + set), và chuyển đổi auto-property <-> body property
    static void HandlePropDeclChange(string key, TypeEntry ot, TypeEntry nt, MemberEntry om, MemberEntry nm,
        string propSubKey, string mk, Func<MemberEntry, bool> forced, Culprit culprit, List<Change> changes, ref bool initChanged)
    {
        if (ot.Interface || nt.Interface)
            throw new UnsupportedException($"changed the declaration of {nm.What} in interface {key} (needs a full compile)", culprit);
        if (om.Virtual || nm.Virtual)
        {
            string vkind = (om.Node as PropertyDeclarationSyntax)?.Modifiers.Any(SyntaxKind.OverrideKeyword) == true
                || (nm.Node as PropertyDeclarationSyntax)?.Modifiers.Any(SyntaxKind.OverrideKeyword) == true ? "override"
                : (om.Node as PropertyDeclarationSyntax)?.Modifiers.Any(SyntaxKind.AbstractKeyword) == true
                || (nm.Node as PropertyDeclarationSyntax)?.Modifiers.Any(SyntaxKind.AbstractKeyword) == true ? "abstract" : "virtual";
            throw new UnsupportedException($"changed the declaration of {vkind} {nm.What} in {key} ({vkind} property changes affect the vtable: needs a full compile)", culprit);
        }
        if (om.Iface || nm.Iface)
            throw new UnsupportedException($"changed the declaration of explicit interface {nm.What} in {key} (interface contract: needs a full compile)", culprit);
        if (om.Attrs || nm.Attrs)
            throw new UnsupportedException($"changed the declaration of {nm.What} with attributes in {key} (attributes are inspected at load time: needs a full compile)", culprit);
        if (ot.Generic || nt.Generic)
            throw new UnsupportedException($"changed the declaration of {nm.What} in generic type {key} (needs a full compile)", culprit);
        if (om.Node is not PropertyDeclarationSyntax op || nm.Node is not PropertyDeclarationSyntax np)
            throw new UnsupportedException($"changed the declaration of {nm.What} in {key}", culprit);
        if (op.Type is RefTypeSyntax || np.Type is RefTypeSyntax)
            throw new UnsupportedException($"changed the declaration of ref-returning {nm.What} in {key} (needs a full compile)", culprit);
        static bool ValidBodyProp(PropertyDeclarationSyntax p) =>
            p.ExpressionBody != null || p.AccessorList != null && p.AccessorList.Accessors.Count > 0
            && p.AccessorList.Accessors.All(a => !a.Keyword.IsKind(SyntaxKind.InitKeyword) && (a.Body != null || a.ExpressionBody != null));
        static bool ValidAutoProp(PropertyDeclarationSyntax p) =>
            p.AccessorList != null && p.AccessorList.Accessors.Count > 0
            && p.AccessorList.Accessors.All(a => !a.Keyword.IsKind(SyntaxKind.InitKeyword) && a.Body == null && a.ExpressionBody == null);

        if (om.FieldLike != nm.FieldLike)
        {
            if (ot.Struct || nt.Struct || ot.Record || nt.Record || ot.Weaved || nt.Weaved)
                throw new UnsupportedException($"changed {nm.What} in {key} between auto-property and body property (backing field layout change: needs a full compile)", culprit);
            if (!om.FieldLike && nm.FieldLike)
            {
                // body property -> auto-property: lưu ở HotFields và vá lại chỗ gọi trong assembly
                if (!ValidBodyProp(op) || !ValidAutoProp(np))
                    throw new UnsupportedException($"changed {nm.What} in {key} between auto-property and body property (needs a full compile)", culprit);
                if (nm.Static && (ot.Members.Values.Any(x => x.Kind == "cctor") || nt.Members.Values.Any(x => x.Kind == "cctor")))
                    throw new UnsupportedException($"changed static {nm.What} to an auto-property in {key} with a static constructor: needs a full compile", culprit);
                ot.Members.TryGetValue("acc:" + propSubKey + ":get", out var boGet);
                ot.Members.TryGetValue("acc:" + propSubKey + ":set", out var boSet);
                var oldScopes = new List<SyntaxNode>();
                if (boGet?.Decl != null) oldScopes.Add(boGet.Decl);
                if (boSet?.Decl != null && !oldScopes.Contains(boSet.Decl)) oldScopes.Add(boSet.Decl);
                string convDesc = $"converted property {nm.Name} from body property to auto-property";
                changes.Add(new Change
                {
                    TypeName = key, Kind = "removed", Name = nm.Name, PropName = nm.Name, WholeProp = true,
                    IsStatic = om.Static, IsStruct = ot.Struct, Decl = op, MemberKey = mk, DeclChange = convDesc,
                    OldScopes = oldScopes.Count > 0 ? oldScopes : null,
                });
                changes.Add(new Change
                {
                    TypeName = key, Kind = "field", Name = nm.Name, Added = true, TypeChangedField = true,
                    IsStatic = nm.Static, Decl = nm.Decl, MemberKey = nm.Key, DeclChange = convDesc,
                });
                return;
            }
            // auto-property -> body property: DLL đã có get_P / set_P thật -> detour tại chỗ nếu giữ kiểu & static!
            if (!ValidAutoProp(op) || !ValidBodyProp(np))
                throw new UnsupportedException($"changed {nm.What} in {key} between auto-property and body property (needs a full compile)", culprit);
            if (op.Initializer != null)
            {
                if (om.Static)
                    throw new UnsupportedException($"changed static auto-property {nm.What} with initializer to a body property in {key} (static initializer already ran)", culprit);
                initChanged = true;
            }
        }
        else if (om.FieldLike || nm.FieldLike)
        {
            throw new UnsupportedException($"changed {nm.What} in {key} between auto-property and body property (backing field change: needs a full compile)", culprit);
        }
        else if (!ValidBodyProp(op) || !ValidBodyProp(np))
            throw new UnsupportedException($"changed the declaration of {nm.What} in {key} (init / abstract / extern accessor needs a full compile)", culprit);

        static bool AllowedPropMod(string m) => m is "public" or "private" or "protected" or "internal" or "static" or "unsafe" or "new";
        var oExtra = op.Modifiers.Select(m => m.Text).Where(m => !AllowedPropMod(m)).OrderBy(m => m, StringComparer.Ordinal).ToList();
        var nExtra = np.Modifiers.Select(m => m.Text).Where(m => !AllowedPropMod(m)).OrderBy(m => m, StringComparer.Ordinal).ToList();
        if (!oExtra.SequenceEqual(nExtra))
            throw new UnsupportedException($"changed modifier(s) of {nm.What} in {key}: needs a full compile", culprit);

        ot.Members.TryGetValue("acc:" + propSubKey + ":get", out var oGet);
        ot.Members.TryGetValue("acc:" + propSubKey + ":set", out var oSet);
        nt.Members.TryGetValue("acc:" + propSubKey + ":get", out var nGet);
        nt.Members.TryGetValue("acc:" + propSubKey + ":set", out var nSet);
        bool oAuto = om.FieldLike;
        bool oHasGet = oAuto ? op.AccessorList.Accessors.Any(a => a.Keyword.IsKind(SyntaxKind.GetKeyword)) : oGet != null;
        bool oHasSet = oAuto ? op.AccessorList.Accessors.Any(a => a.Keyword.IsKind(SyntaxKind.SetKeyword)) : oSet != null;

        bool typeChanged = N(op.Type) != N(np.Type);
        bool staticChanged = om.Static != nm.Static;
        bool unsafeChanged = op.Modifiers.Any(SyntaxKind.UnsafeKeyword) != np.Modifiers.Any(SyntaxKind.UnsafeKeyword);
        string desc = oAuto
            ? $"converted property {nm.Name} from auto-property to body property"
            : DescribePropChange(nm.Name, op, np, typeChanged, staticChanged, unsafeChanged, oHasGet, oHasSet, nGet != null, nSet != null);

        if (typeChanged || staticChanged)
        {
            if ((ot.Struct || nt.Struct) && (!om.Static || !nm.Static))
                throw new UnsupportedException($"changed the declaration of instance {nm.What} in struct {key} (needs a full compile)", culprit);
            var oldScopes = new List<SyntaxNode>();
            if (oGet?.Decl != null) oldScopes.Add(oGet.Decl);
            if (oSet?.Decl != null && !oldScopes.Contains(oSet.Decl)) oldScopes.Add(oSet.Decl);
            changes.Add(new Change
            {
                TypeName = key, Kind = "removed", Name = nm.Name, PropName = nm.Name, WholeProp = true,
                IsStatic = om.Static, IsStruct = ot.Struct, Decl = op, MemberKey = mk, DeclChange = desc,
                OldScopes = oldScopes.Count > 0 ? oldScopes : null,
            });
            if (nGet != null) { var cg = Make(key, nt, nGet, added: true); cg.DeclChange = desc; changes.Add(cg); }
            if (nSet != null) { var cs = Make(key, nt, nSet, added: true); cs.DeclChange = desc; changes.Add(cs); }
            return;
        }

        // Kiểu và static giữ nguyên: thêm / bỏ một accessor, đổi unsafe, hoặc đổi access trên accessor
        if ((ot.Struct || nt.Struct) && !nm.Static && (oHasGet != (nGet != null) || oHasSet != (nSet != null)))
            throw new UnsupportedException($"added or removed an accessor of instance {nm.What} in struct {key} (needs a full compile)", culprit);

        string oAcc = NoAccess(om.Sig) == om.Sig ? "" : string.Join(" ", op.Modifiers.Select(m => m.Text).Where(m => m is "public" or "private" or "protected" or "internal").OrderBy(m => m, StringComparer.Ordinal));
        string nAcc = NoAccess(nm.Sig) == nm.Sig ? "" : string.Join(" ", np.Modifiers.Select(m => m.Text).Where(m => m is "public" or "private" or "protected" or "internal").OrderBy(m => m, StringComparer.Ordinal));
        if (oAcc != nAcc && !changes.Any(x => x.Kind == "access" && x.TypeName == key && x.Name == nm.Name))
            changes.Add(new Change { TypeName = key, Kind = "access", Name = nm.Name, IsStatic = nm.Static, Decl = np, MemberKey = mk });

        if (oHasGet && nGet != null)
        {
            if (oAuto || oGet.Body != nGet.Body || forced(nGet) || unsafeChanged)
            {
                var cg = Make(key, nt, nGet, added: false);
                cg.OldScopes = new List<SyntaxNode> { oAuto ? op : oGet.Decl };
                cg.DeclChange = desc;
                changes.Add(cg);
            }
        }
        else if (!oHasGet && nGet != null)
        {
            var cg = Make(key, nt, nGet, added: true);
            cg.DeclChange = desc;
            changes.Add(cg);
        }
        else if (oHasGet && nGet == null)
        {
            changes.Add(new Change
            {
                TypeName = key, Kind = "removed", Name = oAuto ? "get_" + nm.Name : oGet.Name, PropName = nm.Name, WholeProp = false,
                IsStatic = om.Static, IsStruct = ot.Struct, Decl = oAuto ? op : oGet.Decl, Property = op, MemberKey = oAuto ? "acc:" + propSubKey + ":get" : oGet.Key,
                DeclChange = desc, OldScopes = new List<SyntaxNode> { oAuto ? op : oGet.Decl },
            });
        }

        if (oHasSet && nSet != null)
        {
            if (oAuto || oSet.Body != nSet.Body || forced(nSet) || unsafeChanged)
            {
                var cs = Make(key, nt, nSet, added: false);
                cs.OldScopes = new List<SyntaxNode> { oAuto ? op : oSet.Decl };
                cs.DeclChange = desc;
                changes.Add(cs);
            }
        }
        else if (!oHasSet && nSet != null)
        {
            var cs = Make(key, nt, nSet, added: true);
            cs.DeclChange = desc;
            changes.Add(cs);
        }
        else if (oHasSet && nSet == null)
        {
            changes.Add(new Change
            {
                TypeName = key, Kind = "removed", Name = oAuto ? "set_" + nm.Name : oSet.Name, PropName = nm.Name, WholeProp = false,
                IsStatic = om.Static, IsStruct = ot.Struct, Decl = oAuto ? op : oSet.Decl, Property = op, MemberKey = oAuto ? "acc:" + propSubKey + ":set" : oSet.Key,
                DeclChange = desc, OldScopes = new List<SyntaxNode> { oAuto ? op : oSet.Decl },
            });
        }
    }

    static string DescribePropChange(string name, PropertyDeclarationSyntax op, PropertyDeclarationSyntax np,
        bool typeChanged, bool staticChanged, bool unsafeChanged, bool oGet, bool oSet, bool nGet, bool nSet)
    {
        var parts = new List<string>();
        if (typeChanged) parts.Add($"type of property {name} changed ({op.Type.ToString().Trim()} -> {np.Type.ToString().Trim()})");
        if (staticChanged) parts.Add(np.Modifiers.Any(SyntaxKind.StaticKeyword) ? $"added static to property {name}" : $"removed static from property {name}");
        if (!oGet && nGet) parts.Add($"added get accessor to property {name}");
        if (oGet && !nGet) parts.Add($"removed get accessor from property {name}");
        if (!oSet && nSet) parts.Add($"added set accessor to property {name}");
        if (oSet && !nSet) parts.Add($"removed set accessor from property {name}");
        if (unsafeChanged) parts.Add(np.Modifiers.Any(SyntaxKind.UnsafeKeyword) ? $"added unsafe to property {name}" : $"removed unsafe from property {name}");
        return parts.Count > 0 ? string.Join("; ", parts) : null;
    }

    // Constructor instance cần dựng lại: constructor đổi thân, và khi khởi tạo field / property / event đổi thì mọi constructor chạy khởi tạo
    // (không gọi ": this(...)"), kể cả constructor ngầm định khi kiểu không viết constructor nào. Hàm thay thế (Holder) làm đúng trình tự
    // của constructor gốc: khởi tạo theo thứ tự trong file -> constructor lớp cha / anh em -> thân. Object tạo SAU khi vá chạy bản mới;
    // object đã có giữ nguyên trạng thái.
    static IEnumerable<Change> Ctors(string key, TypeEntry ot, TypeEntry t, bool initChanged, List<ConstructorDeclarationSyntax> changed, string file)
    {
        var whole = new Culprit { File = file, Type = key }; // constructor + khởi tạo field: chờ cả kiểu
        // struct: constructor thay thế nhận ref this (cho phép : this(...) nhờ gán @this = default / new S(...); struct không có khởi tạo field instance ở C# 9)
        if (t.Struct && initChanged)
            throw new UnsupportedException($"edited a struct field initializer in {key}", whole);
        // record: constructor chính (tham số trên khai báo kiểu) do trình biên dịch sinh; constructor sao chép / khởi tạo property init
        if (t.Record) throw new UnsupportedException($"edited a record constructor / initializer in {key}", whole);
        if (t.Generic) throw new UnsupportedException($"edited a constructor / field initializer of generic type {key}", whole);
        // partial: nhiều file trong cùng nhóm diff đều có constructor / khởi tạo instance -> thứ tự giữa các file do trình biên dịch chọn
        int filesWithInits = t.Parts.GroupBy(p => p.SyntaxTree?.FilePath ?? "", StringComparer.OrdinalIgnoreCase)
            .Count(g => g.Any(p => Initializers(p).Count > 0 || p.Members.OfType<ConstructorDeclarationSyntax>().Any(c => !c.Modifiers.Any(SyntaxKind.StaticKeyword))));
        if (filesWithInits > 1)
            throw new UnsupportedException($"edited a constructor / field initializer of partial type {key} across multiple files", whole);
        // partial: constructor thay thế chạy khởi tạo field của phần trong file này. Phần ở file khác cũng có constructor / khởi tạo instance
        // (thứ tự giữa các file do trình biên dịch chọn) -> biên dịch đủ cho kiểu này
        if (t.Partial)
        {
            var groupFiles = t.Parts.Select(p => p.SyntaxTree?.FilePath).Where(p => !string.IsNullOrEmpty(p)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            string probeFile = groupFiles.Count == 1 ? groupFiles.First() : file;
            if (OtherParts?.Invoke(key, probeFile) is string other && !groupFiles.Contains(other))
                throw new UnsupportedException($"edited a constructor / field initializer of partial type {key} whose part in {other} also has constructors / field initializers", whole);
        }
        if (t.Interface || t.Syntax == null) throw new UnsupportedException($"edited {key}", whole);
        var inits = t.Parts.SelectMany(Initializers).ToList();
        var ctors = t.Parts.SelectMany(p => p.Members.OfType<ConstructorDeclarationSyntax>()).Where(c => !c.Modifiers.Any(SyntaxKind.StaticKeyword)).ToList();
        var todo = new List<ConstructorDeclarationSyntax>(changed);
        if (initChanged)
            todo.AddRange(ctors.Where(c => c.Initializer == null || c.Initializer.ThisOrBaseKeyword.IsKind(SyntaxKind.BaseKeyword)));
        foreach (var c in todo.Distinct())
        {
            if (c.Body == null && c.ExpressionBody == null) throw new UnsupportedException($"edited an extern constructor in {key}", whole);
            var scopes = new List<SyntaxNode> { c };
            bool runsInits = c.Initializer == null || c.Initializer.ThisOrBaseKeyword.IsKind(SyntaxKind.BaseKeyword);
            if (runsInits) scopes.AddRange(inits);
            // bản mốc: constructor cùng chữ ký (nếu có) + khởi tạo của kiểu cũ
            var oldScopes = new List<SyntaxNode>();
            if (ot.Members.TryGetValue(CtorKey(c), out var oc) && oc.Decl != null) oldScopes.Add(oc.Decl);
            if (runsInits) oldScopes.AddRange(ot.Parts.SelectMany(Initializers));
            yield return new Change { TypeName = key, Kind = "ctor", Name = ".ctor", Decl = c, Scopes = scopes, OldScopes = oldScopes, IsStruct = t.Struct };
        }
        // kiểu không viết constructor nào: constructor ngầm định (khởi tạo + base()) cũng phải chạy khởi tạo mới
        if (initChanged && ctors.Count == 0 && !t.Syntax.Modifiers.Any(SyntaxKind.StaticKeyword))
            yield return new Change { TypeName = key, Kind = "ctor", Name = ".ctor", Decl = t.Syntax, Implicit = true, Scopes = new List<SyntaxNode>(inits),
                OldScopes = ot.Parts.SelectMany(Initializers).ToList() };
    }

    // biểu thức khởi tạo instance của kiểu, theo thứ tự trong file (field, auto-property, event field-like)
    internal static List<SyntaxNode> Initializers(TypeDeclarationSyntax t)
    {
        var list = new List<SyntaxNode>();
        foreach (var m in t.Members)
            switch (m)
            {
                case FieldDeclarationSyntax f when !f.Modifiers.Any(SyntaxKind.StaticKeyword) && !f.Modifiers.Any(SyntaxKind.ConstKeyword):
                    list.AddRange(f.Declaration.Variables.Where(v => v.Initializer != null).Select(v => v.Initializer));
                    break;
                case EventFieldDeclarationSyntax ef when !ef.Modifiers.Any(SyntaxKind.StaticKeyword):
                    list.AddRange(ef.Declaration.Variables.Where(v => v.Initializer != null).Select(v => v.Initializer));
                    break;
                case PropertyDeclarationSyntax p when p.Initializer != null && !p.Modifiers.Any(SyntaxKind.StaticKeyword):
                    list.Add(p.Initializer);
                    break;
            }
        return list;
    }

    // auto-property không attribute / virtual / interface: giữ được ở bảng phụ như field không serialize (Unity không serialize nó)
    static bool AutoProp(MemberEntry m) => m.Kind == "prop" && m.FieldLike && m.Decl != null && !m.Attrs && !m.Virtual && !m.Iface;

    static Change Make(string type, TypeEntry t, MemberEntry m, bool added) => new()
    {
        TypeName = type, Kind = m.Kind, Name = m.Name, Added = added, IsStatic = m.Static, IsStruct = t.Struct, Decl = m.Decl, Property = m.Property, MemberKey = m.Key, Iface = m.Iface,
    };

    static Dictionary<string, TypeEntry> Collect(SyntaxNode root) => Collect(new[] { root });

    static Dictionary<string, TypeEntry> Collect(IEnumerable<SyntaxNode> roots)
    {
        var types = new Dictionary<string, TypeEntry>();
        foreach (var root in roots)
            if (root != null) Walk(root, "", null, false, types);
        return types;
    }

    static void Walk(SyntaxNode node, string ns, string outer, bool outerGeneric, Dictionary<string, TypeEntry> types)
    {
        foreach (var child in node.ChildNodes())
        {
            switch (child)
            {
                case BaseNamespaceDeclarationSyntax nd:
                    Walk(nd, ns == "" ? nd.Name.ToString() : ns + "." + nd.Name, null, false, types);
                    break;
                case BaseTypeDeclarationSyntax td:
                    AddType(td, ns, outer, outerGeneric, types);
                    break;
                case DelegateDeclarationSyntax dd:
                    types[Full(ns, outer, dd.Identifier.Text, dd.TypeParameterList?.Parameters.Count ?? 0)] = new TypeEntry { Shape = N(dd), Decl = dd };
                    break;
            }
        }
    }

    static string Full(string ns, string outer, string name, int arity)
    {
        var n = arity > 0 ? $"{name}`{arity}" : name;
        return outer != null ? outer + "+" + n : ns == "" ? n : ns + "." + n;
    }

    static void AddType(BaseTypeDeclarationSyntax td, string ns, string outer, bool outerGeneric, Dictionary<string, TypeEntry> types)
    {
        int arity = (td as TypeDeclarationSyntax)?.TypeParameterList?.Parameters.Count ?? 0;
        string full = Full(ns, outer, td.Identifier.Text, arity);
        var t = new TypeEntry { Name = full, Generic = outerGeneric || arity > 0, Decl = td };
        // partial: nhiều phần trong CÙNG file gộp vào một mục (không thì phần sau đè phần trước và thay đổi ở phần trước bị bỏ qua)
        TypeEntry into = null;
        if (td is TypeDeclarationSyntax pd && pd.Modifiers.Any(SyntaxKind.PartialKeyword) && types.TryGetValue(full, out var prev) && prev.Partial) into = prev;
        else types[full] = t;
        if (td is EnumDeclarationSyntax en)
        {
            // khai báo enum (kiểu nền, attribute...) là hình dạng kiểu; thành viên là const của kiểu: đổi giá trị -> vá lại mọi chỗ dùng (Consts.cs),
            // thêm -> như const mới. Giá trị ngầm định = thành viên có giá trị gần nhất phía trước + số bước (chèn / đổi thứ tự cũng đổi giá trị)
            t.Shape = string.Join("|", "enum", NUnsafeAttrs(en.AttributeLists), N(en.Modifiers), en.Identifier.Text, N(en.BaseList));
            t.Enum = true;
            string last = "0";
            int step = -1;
            foreach (var em in en.Members)
            {
                if (em.EqualsValue != null) { last = N(em.EqualsValue.Value); step = 0; } else step++;
                current = em;
                Add(t, new MemberEntry
                {
                    Key = "enum:" + em.Identifier.Text, Kind = "enummember", Name = em.Identifier.Text, What = "enum member " + em.Identifier.Text,
                    Sig = NUnsafeAttrs(em.AttributeLists) + "|" + em.Identifier.Text, Init = step == 0 ? last : last + "+" + step, Static = true, Const = true, FieldLike = true, Decl = em,
                });
            }
            return;
        }
        var d = (TypeDeclarationSyntax)td;
        t.Syntax = d;
        t.Record = d is RecordDeclarationSyntax;
        t.Partial = d.Modifiers.Any(SyntaxKind.PartialKeyword);
        t.Interface = d is InterfaceDeclarationSyntax;
        t.Struct = d is StructDeclarationSyntax || d is RecordDeclarationSyntax r && r.ClassOrStructKeyword.IsKind(SyntaxKind.StructKeyword);
        t.Shape = string.Join("|", NUnsafeAttrs(d.AttributeLists), N(d.Modifiers), d.Keyword.Text, d.Identifier.Text, N(d.TypeParameterList),
            N(d.BaseList), N(d.ConstraintClauses), (d as RecordDeclarationSyntax)?.ParameterList is { } pl ? N(pl) : "");
        // IL weaver mạng (Mirror, Netcode for GameObjects, Fusion) viết lại code của kiểu này SAU khi biên dịch (RPC, ghi SyncVar trong
        // mọi hàm -> gọi setter đồng bộ...): bản vá biên dịch từ C# không có phần đó, chạy sai mà không báo
        t.Weaved = N(d.BaseList).Contains("NetworkBehaviour") || d.Members.Any(m => HasWeaverAttr(m.AttributeLists));
        if (into != null)
        {
            into.Shape += "§" + t.Shape;
            into.Weaved |= t.Weaved;
            t = into;
        }
        t.Parts.Add(d);

        foreach (var member in d.Members)
        {
            current = member;
            switch (member)
            {
                case BaseTypeDeclarationSyntax nested:
                    AddType(nested, ns, full, t.Generic, types);
                    break;
                case DelegateDeclarationSyntax dd:
                    Add(t, new MemberEntry { Key = "delegate:" + dd.Identifier.Text, Sig = N(dd), FieldLike = true, Kind = "delegate", What = "delegate " + dd.Identifier.Text });
                    break;
                case FieldDeclarationSyntax f:
                {
                    bool isConst = f.Modifiers.Any(SyntaxKind.ConstKeyword), isStatic = isConst || f.Modifiers.Any(SyntaxKind.StaticKeyword);
                    // fixed buffer, volatile, [ThreadStatic]: bảng phụ không giữ đúng ngữ nghĩa -> thêm / sửa đều biên dịch đủ
                    bool fixedBuf = f.Modifiers.Any(SyntaxKind.FixedKeyword) || f.Modifiers.Any(SyntaxKind.VolatileKeyword) || HasAttrName(f.AttributeLists, "ThreadStatic");
                    // Unity serialize: public (không static / const / readonly / [NonSerialized]) hoặc [SerializeField] / [SerializeReference]
                    bool serialized = !isStatic && !f.Modifiers.Any(SyntaxKind.ReadOnlyKeyword) && !HasAttrName(f.AttributeLists, "NonSerialized") &&
                                      (f.Modifiers.Any(SyntaxKind.PublicKeyword) || HasAttrName(f.AttributeLists, "SerializeField") || HasAttrName(f.AttributeLists, "SerializeReference"));
                    var formerlyList = new List<string>();
                    foreach (var al in f.AttributeLists)
                        foreach (var attr in al.Attributes)
                            if (string.Equals(AttrShortName(attr), "FormerlySerializedAs", StringComparison.Ordinal) && attr.ArgumentList?.Arguments.Count > 0)
                            {
                                var fm = FormerlyArg.Match(attr.ArgumentList.Arguments[0].ToString());
                                if (fm.Success) formerlyList.Add(fm.Groups[1].Success ? fm.Groups[1].Value : fm.Groups[2].Value);
                            }
                    foreach (var v in f.Declaration.Variables)
                        Add(t, new MemberEntry
                        {
                            Key = "field:" + v.Identifier.Text, FieldLike = true, Kind = fixedBuf ? "fixedfield" : "field", Name = v.Identifier.Text,
                            // khai báo tách khỏi biểu thức khởi tạo: đổi mỗi khởi tạo instance thì dựng lại constructor (Ctors), không biên dịch đủ.
                            // const: giá trị đã chép vào mọi chỗ dùng -> đổi là đổi khai báo; fixed / volatile / [ThreadStatic]: giữ như cũ
                            // const: giá trị tách khỏi khai báo: đổi giá trị -> vá lại mọi chỗ dùng (Consts.cs)
                            Sig = fixedBuf ? N(f) : string.Join("|", NUnsafeAttrs(f.AttributeLists), N(f.Modifiers), N(f.Declaration.Type), v.Identifier.Text, N(v.ArgumentList)),
                            Init = N(v.Initializer),
                            What = "field " + v.Identifier.Text, Static = isStatic, Const = isConst, Serialized = serialized, Decl = v, FieldType = N(f.Declaration.Type),
                            FormerlyAs = formerlyList,
                        });
                    break;
                }
                case EventFieldDeclarationSyntax ef:
                    foreach (var v in ef.Declaration.Variables)
                        Add(t, new MemberEntry
                        {
                            Key = "event:" + v.Identifier.Text, FieldLike = true, Kind = "event", Name = v.Identifier.Text, What = "event " + v.Identifier.Text,
                            Sig = string.Join("|", NUnsafeAttrs(ef.AttributeLists), N(ef.Modifiers), N(ef.Declaration.Type), v.Identifier.Text), Init = N(v.Initializer),
                            Static = ef.Modifiers.Any(SyntaxKind.StaticKeyword), Decl = v,
                        });
                    break;
                case EventDeclarationSyntax ev when ev.AccessorList != null && ev.AccessorList.Accessors.All(a => a.Body != null || a.ExpressionBody != null):
                    AddAccessors(t, ev, "event:" + ev.Identifier.Text, ev.Identifier.Text, "eventdecl", "event " + ev.Identifier.Text);
                    break;
                case EventDeclarationSyntax ev:
                    Add(t, new MemberEntry { Key = "event:" + ev.Identifier.Text, Sig = N(ev), FieldLike = true, Kind = "event", What = "event " + ev.Identifier.Text });
                    break;
                case IndexerDeclarationSyntax ix:
                {
                    string ixKey = "this[" + string.Join(",", ix.ParameterList.Parameters.Select(p => (N(p.Modifiers) + " " + N(p.Type)).Trim())) + "]";
                    AddAccessors(t, ix, "prop:" + ixKey, "Item", "prop", "indexer " + ixKey);
                    break;
                }
                case OperatorDeclarationSyntax op:
                    AddOperator(t, op, OperatorName(op), N(op.ReturnType), op.ParameterList, op.Body, op.ExpressionBody);
                    break;
                case ConversionOperatorDeclarationSyntax co:
                    AddOperator(t, co, co.ImplicitOrExplicitKeyword.IsKind(SyntaxKind.ImplicitKeyword) ? "op_Implicit" : "op_Explicit", N(co.Type), co.ParameterList, co.Body, co.ExpressionBody);
                    break;
                case PropertyDeclarationSyntax p:
                    AddProperty(t, p);
                    break;
                case MethodDeclarationSyntax m:
                {
                    int ar = m.TypeParameterList?.Parameters.Count ?? 0;
                    string iface = m.ExplicitInterfaceSpecifier?.Name.ToString();
                    bool virt = m.Modifiers.Any(SyntaxKind.VirtualKeyword) || m.Modifiers.Any(SyntaxKind.OverrideKeyword) || m.Modifiers.Any(SyntaxKind.AbstractKeyword);
                    string key = "method:" + (iface != null ? iface + "." : "") + m.Identifier.Text + "`" + ar + "(" +
                                 string.Join(",", m.ParameterList.Parameters.Select(p => (N(p.Modifiers) + " " + N(p.Type)).Trim())) + ")";
                    Add(t, new MemberEntry
                    {
                        Key = key, Kind = "method", Name = m.Identifier.Text, What = "method " + m.Identifier.Text,
                        // đổi public / private... vẫn là đổi khai báo: chỗ gọi chưa sửa ở file khác có thể hết gọi được, hoặc chọn overload khác
                        Sig = string.Join("|", NUnsafeAttrs(m.AttributeLists), N(m.Modifiers), N(m.ReturnType), iface, m.Identifier.Text,
                            N(m.TypeParameterList), NoDefaults(m.ParameterList), N(m.ConstraintClauses)),
                        Defaults = Defaults(m.ParameterList),
                        Body = B(m.Body ?? (SyntaxNode)m.ExpressionBody),
                        Static = m.Modifiers.Any(SyntaxKind.StaticKeyword),
                        Virtual = virt, Override = m.Modifiers.Any(SyntaxKind.OverrideKeyword), Attrs = HasUnsafeAttrs(m.AttributeLists),
                        Generic = ar > 0, Iface = iface != null, Decl = m,
                    });
                    break;
                }
                case ConstructorDeclarationSyntax c when c.Modifiers.Any(SyntaxKind.StaticKeyword):
                    // static constructor đã chạy từ lúc kiểu được dùng: vá cũng không chạy lại -> đổi gì cũng biên dịch đủ
                    Add(t, new MemberEntry { Key = "cctor:" + N(c.ParameterList), Sig = N(c), FieldLike = true, Kind = "cctor", What = "static constructor (it already ran)" });
                    break;
                case ConstructorDeclarationSyntax c:
                    Add(t, new MemberEntry
                    {
                        Key = CtorKey(c), Kind = "ctor", Name = ".ctor", What = "constructor", Decl = c,
                        Sig = string.Join("|", NUnsafeAttrs(c.AttributeLists), N(c.Modifiers), NoDefaults(c.ParameterList)),
                        Defaults = Defaults(c.ParameterList), Attrs = HasUnsafeAttrs(c.AttributeLists),
                        // ": base(...)" / ": this(...)" là một phần thân (hàm thay thế gọi lại nó)
                        Body = c.Body == null && c.ExpressionBody == null ? null : N(c.Initializer) + "|" + B(c.Body ?? (SyntaxNode)c.ExpressionBody),
                    });
                    break;
                default:
                    // indexer, operator, destructor...: đổi gì cũng phải biên dịch đủ
                    Add(t, new MemberEntry { Key = "other:" + N(member), Sig = N(member), FieldLike = true, Kind = "other", What = member.Kind().ToString() });
                    break;
            }
        }
    }

    // operator / chuyển kiểu: hàm static tên metadata op_X (chuyển kiểu: khóa kèm kiểu trả về, overload theo nó)
    static void AddOperator(TypeEntry t, BaseMethodDeclarationSyntax op, string name, string ret, ParameterListSyntax pl, BlockSyntax body, ArrowExpressionClauseSyntax arrow)
    {
        string key = "op:" + name + "(" + string.Join(",", pl.Parameters.Select(p => (N(p.Modifiers) + " " + N(p.Type)).Trim())) + ")" + (name is "op_Implicit" or "op_Explicit" ? ret : "");
        Add(t, new MemberEntry
        {
            Key = key, Kind = "method", Name = name, What = "operator " + name, Decl = op,
            Sig = string.Join("|", NUnsafeAttrs(op.AttributeLists), N(op.Modifiers), ret, name, NoDefaults(pl)), Defaults = Defaults(pl),
            Body = body == null && arrow == null ? null : B(body ?? (SyntaxNode)arrow), Static = true, Attrs = HasUnsafeAttrs(op.AttributeLists),
        });
    }

    static string OperatorName(OperatorDeclarationSyntax op)
    {
        bool unary = op.ParameterList.Parameters.Count == 1;
        return op.OperatorToken.Kind() switch
        {
            SyntaxKind.PlusToken => unary ? "op_UnaryPlus" : "op_Addition",
            SyntaxKind.MinusToken => unary ? "op_UnaryNegation" : "op_Subtraction",
            SyntaxKind.AsteriskToken => "op_Multiply", SyntaxKind.SlashToken => "op_Division", SyntaxKind.PercentToken => "op_Modulus",
            SyntaxKind.AmpersandToken => "op_BitwiseAnd", SyntaxKind.BarToken => "op_BitwiseOr", SyntaxKind.CaretToken => "op_ExclusiveOr",
            SyntaxKind.LessThanLessThanToken => "op_LeftShift", SyntaxKind.GreaterThanGreaterThanToken => "op_RightShift",
            SyntaxKind.EqualsEqualsToken => "op_Equality", SyntaxKind.ExclamationEqualsToken => "op_Inequality",
            SyntaxKind.LessThanToken => "op_LessThan", SyntaxKind.GreaterThanToken => "op_GreaterThan",
            SyntaxKind.LessThanEqualsToken => "op_LessThanOrEqual", SyntaxKind.GreaterThanEqualsToken => "op_GreaterThanOrEqual",
            SyntaxKind.ExclamationToken => "op_LogicalNot", SyntaxKind.TildeToken => "op_OnesComplement",
            SyntaxKind.PlusPlusToken => "op_Increment", SyntaxKind.MinusMinusToken => "op_Decrement",
            SyntaxKind.TrueKeyword => "op_True", SyntaxKind.FalseKeyword => "op_False",
            _ => "op_" + op.OperatorToken.Text,
        };
    }

    // indexer / event có add-remove tự viết: mục khai báo (đổi -> biên dịch đủ) + mỗi accessor là một hàm (get_Item / set_Item, add_E / remove_E)
    static void AddAccessors(TypeEntry t, BasePropertyDeclarationSyntax p, string key, string name, string declKind, string what)
    {
        bool isStatic = p.Modifiers.Any(SyntaxKind.StaticKeyword);
        bool isVirtual = p.Modifiers.Any(SyntaxKind.VirtualKeyword) || p.Modifiers.Any(SyntaxKind.OverrideKeyword) || p.Modifiers.Any(SyntaxKind.AbstractKeyword);
        string iface = p.ExplicitInterfaceSpecifier?.Name.ToString();
        var arrow = (p as IndexerDeclarationSyntax)?.ExpressionBody;
        string shape = string.Join("|", NUnsafeAttrs(p.AttributeLists), N(p.Modifiers), N(p.Type), iface, key, (p as IndexerDeclarationSyntax)?.ParameterList is { } ipl ? NoDefaults(ipl) : "",
            arrow != null ? "=>get" : string.Join(",", p.AccessorList.Accessors.Select(a => NUnsafeAttrs(a.AttributeLists) + " " + N(a.Modifiers) + " " + a.Keyword.Text)));
        bool attrs = HasUnsafeAttrs(p.AttributeLists);
        Add(t, new MemberEntry { Key = key, Sig = shape, FieldLike = false, Kind = declKind, What = what, Static = isStatic, Name = name, Virtual = isVirtual, Iface = iface != null });
        if (arrow != null)
        {
            Add(t, new MemberEntry
            {
                Key = "acc:" + key + ":get", Kind = "get", Name = "get_" + name, What = "get " + what, Sig = shape, Body = B(arrow), Attrs = attrs,
                Static = isStatic, Virtual = isVirtual, Iface = iface != null, Decl = p, Property = p,
            });
            return;
        }
        foreach (var a in p.AccessorList.Accessors)
        {
            string kind = a.Keyword.Kind() switch { SyntaxKind.GetKeyword => "get", SyntaxKind.AddKeyword => "add", SyntaxKind.RemoveKeyword => "remove", _ => "set" };
            Add(t, new MemberEntry
            {
                Key = "acc:" + key + ":" + a.Keyword.Text, Kind = kind, Name = kind + "_" + name, What = a.Keyword.Text + " " + what,
                Sig = shape, Body = a.Body == null && a.ExpressionBody == null ? null : B(a.Body ?? (SyntaxNode)a.ExpressionBody), Static = isStatic, Virtual = isVirtual, Iface = iface != null,
                Generic = a.Keyword.IsKind(SyntaxKind.InitKeyword), Decl = a, Property = p, Attrs = attrs || HasUnsafeAttrs(a.AttributeLists),
            });
        }
    }

    static void AddProperty(TypeEntry t, PropertyDeclarationSyntax p)
    {
        string name = p.Identifier.Text;
        bool auto = p.Initializer != null || (p.AccessorList != null && p.AccessorList.Accessors.All(a => a.Body == null && a.ExpressionBody == null));
        string iface = p.ExplicitInterfaceSpecifier?.Name.ToString();
        bool isStatic = p.Modifiers.Any(SyntaxKind.StaticKeyword);
        bool isOverride = p.Modifiers.Any(SyntaxKind.OverrideKeyword);
        bool isVirtual = p.Modifiers.Any(SyntaxKind.VirtualKeyword) || isOverride || p.Modifiers.Any(SyntaxKind.AbstractKeyword);
        // khai báo property (kiểu, tên, accessor nào có): đổi -> biên dịch đủ
        string shape = string.Join("|", NUnsafeAttrs(p.AttributeLists), N(p.Modifiers), N(p.Type), iface, name,
            p.ExpressionBody != null ? "=>get" : string.Join(",", p.AccessorList.Accessors.Select(a => NUnsafeAttrs(a.AttributeLists) + " " + N(a.Modifiers) + " " + a.Keyword.Text)));
        // auto-property: khai báo tách khỏi biểu thức khởi tạo (đổi khởi tạo instance -> dựng lại constructor, xem Ctors)
        Add(t, new MemberEntry
        {
            Key = "prop:" + (iface != null ? iface + "." : "") + name, Sig = auto ? shape + "|auto" : shape, Init = auto ? N(p.Initializer) : null,
            FieldLike = auto, Kind = "prop", What = "property " + name, Static = isStatic, Name = name,
            Decl = auto ? p : null, Virtual = isVirtual, Override = isOverride, Iface = iface != null,
            // auto-property mới vá được (bảng phụ) không có attribute nguy hiểm; Generic = không phải { get; set; } (chặn riêng ở class generic)
            Attrs = HasUnsafeAttrs(p.AttributeLists) || p.AccessorList?.Accessors.Any(a => HasUnsafeAttrs(a.AttributeLists)) == true,
            Generic = !(p.AccessorList?.Accessors.Count == 2 && p.AccessorList.Accessors.Any(a => a.Keyword.IsKind(SyntaxKind.SetKeyword))),
        });
        if (auto) return;
        if (p.ExpressionBody != null)
        {
            Add(t, new MemberEntry
            {
                Key = "acc:" + (iface != null ? iface + "." : "") + name + ":get", Kind = "get", Name = "get_" + name, What = "get " + name, Sig = shape, Body = B(p.ExpressionBody), Attrs = HasUnsafeAttrs(p.AttributeLists),
                Static = isStatic, Virtual = isVirtual, Override = isOverride, Iface = iface != null, Decl = p, Property = p,
            });
            return;
        }
        foreach (var a in p.AccessorList.Accessors)
        {
            string kind = a.Keyword.IsKind(SyntaxKind.GetKeyword) ? "get" : "set";
            Add(t, new MemberEntry
            {
                // khóa kèm interface: `int Foo` và `int IX.Foo` cùng tên, trùng khóa thì sửa accessor thứ hai không được thấy
                Key = "acc:" + (iface != null ? iface + "." : "") + name + ":" + a.Keyword.Text, Kind = kind, Name = (kind == "get" ? "get_" : "set_") + name, What = a.Keyword.Text + " " + name,
                Sig = shape, Body = B(a.Body ?? (SyntaxNode)a.ExpressionBody), Static = isStatic, Virtual = isVirtual, Override = isOverride, Iface = iface != null,
                Generic = a.Keyword.IsKind(SyntaxKind.InitKeyword), Decl = a, Property = p, Attrs = HasUnsafeAttrs(p.AttributeLists) || HasUnsafeAttrs(a.AttributeLists),
            });
        }
    }

    // partial: (kiểu, file đang so) -> file khác có phần của kiểu này chứa constructor / khởi tạo instance (null: không có). Patcher đặt
    [ThreadStatic] internal static Func<string, string, string> OtherParts;

    // các kiểu partial khai báo trong cây: khóa kiểu -> phần này có constructor instance / khởi tạo field instance
    internal static List<(string key, bool ctorsOrInits)> PartialTypes(SyntaxNode root) =>
        Collect(root).Where(kv => kv.Value.Partial && kv.Value.Syntax != null)
            .Select(kv => (kv.Key, kv.Value.Parts.Any(p => Initializers(p).Count > 0
                || p.Members.OfType<ConstructorDeclarationSyntax>().Any(c => !c.Modifiers.Any(SyntaxKind.StaticKeyword))))).ToList();

    [ThreadStatic] static MemberDeclarationSyntax current; // thành viên đang thu (AddType): nút khai báo đầy đủ của mọi MemberEntry thêm từ nó

    static void Add(TypeEntry t, MemberEntry m)
    {
        m.Node ??= current;
        // trùng khóa (hiếm: hai khai báo giống hệt) -> giữ cái đầu, đủ để so
        if (t.Members.TryAdd(m.Key, m)) t.OrderedMembers.Add(m);
    }


    // dạng chuẩn để so khai báo / thân hàm: chỉ chuỗi token, bỏ khoảng trắng, xuống dòng, chú thích và code trong #if không bật (trình
    // biên dịch cũng bỏ những thứ đó, IL không đổi). Sửa mỗi chú thích thì không vá gì: trước đây vẫn vá, và ở Release một getter ngắn
    // có chỗ gọi thì phải biên dịch đủ chỉ vì một dòng chú thích. Dòng của hàm trong stack trace có thể lệch tới lần biên dịch sau,
    // như các hàm nằm dưới một hàm đã sửa.
    // khóa / khai báo tham số không kèm giá trị mặc định (giá trị mặc định đổi riêng: vá lại chỗ gọi, không phải đổi chữ ký)
    static string NoDefaults(BaseParameterListSyntax pl) => string.Join(",", pl.Parameters.Select(p => string.Join("|", NUnsafeAttrs(p.AttributeLists), N(p.Modifiers), N(p.Type), p.Identifier.Text)));
    static string Defaults(BaseParameterListSyntax pl) => string.Join(",", pl.Parameters.Select(p => N(p.Default)));
    static string CtorKey(ConstructorDeclarationSyntax c) => "ctor:(" + NoDefaults(c.ParameterList) + ")";

    // Attribute thuần hiển thị Inspector / metadata biên dịch không đổi IL, bố cục bộ nhớ hay callback Unity
    static readonly HashSet<string> SafeAttrs = new(StringComparer.Ordinal)
    {
        "Header", "Tooltip", "Space", "Range", "Min", "TextArea", "Multiline",
        "HideInInspector", "ColorUsage", "GradientUsage", "Delayed", "InspectorName", "Obsolete",
        "HelpURL", "ContextMenuItem", "DebuggerDisplay", "DebuggerBrowsable", "SuppressMessage",
        "NotNull", "CanBeNull", "UsedImplicitly", "Pure", "DisallowNull", "MaybeNull",
    };

    static string AttrShortName(AttributeSyntax attr)
    {
        string name = attr.Name switch
        {
            IdentifierNameSyntax id => id.Identifier.ValueText,
            QualifiedNameSyntax q => q.Right.Identifier.ValueText,
            AliasQualifiedNameSyntax a => a.Name.Identifier.ValueText,
            _ => null,
        };
        if (name != null && name.EndsWith("Attribute", StringComparison.Ordinal)) name = name[..^9];
        return name;
    }

    static bool IsSafeAttr(AttributeSyntax attr) =>
        AttrShortName(attr) is string name && SafeAttrs.Contains(name);

    static string NUnsafeAttrs(SyntaxList<AttributeListSyntax> lists)
    {
        if (lists.Count == 0) return "";
        var kept = new List<string>();
        foreach (var al in lists)
        {
            string target = al.Target != null ? N(al.Target) + ":" : "";
            foreach (var a in al.Attributes)
                if (!IsSafeAttr(a)) kept.Add(target + N(a));
        }
        return string.Join(" ", kept);
    }

    static bool HasUnsafeAttrs(SyntaxList<AttributeListSyntax> lists) =>
        lists.Any(al => al.Attributes.Any(a => !IsSafeAttr(a)));

    static readonly System.Text.RegularExpressions.Regex FormerlyArg = new(@"^\s*(?:nameof\s*\(\s*(?:[\w.]*\.)?(\w+)\s*\)|""(\w+)"")\s*$", System.Text.RegularExpressions.RegexOptions.Compiled);
    static readonly System.Text.RegularExpressions.Regex AccessWords = new(@"\b(public|private|protected|internal)\b", System.Text.RegularExpressions.RegexOptions.Compiled);
    static string NoAccess(string sig) => sig == null ? null : AccessWords.Replace(sig, "");

    static string N(SyntaxNode node) => node == null ? "" : string.Join("\u0001", node.DescendantTokens().Select(t => t.Text));
    static string N<T>(SyntaxList<T> list) where T : SyntaxNode => string.Join(" ", list.Select(N));
    static string N(SyntaxTokenList tokens) => string.Join(" ", tokens.Select(t => t.Text));
    static string B(SyntaxNode body) => body == null ? null : N(body); // thân hàm: null = không có thân (abstract / extern / partial)

    // ---------- áp một phần (Partial.cs) ----------

    // Bản lai: mã nguồn mới, riêng các thủ phạm trả về bản mốc (thành viên sửa -> bản cũ, thành viên thêm -> bỏ, thành viên xóa -> chèn lại
    // trước dấu } của kiểu; cả kiểu -> khai báo kiểu cũ / bỏ kiểu thêm). Số dòng giữ như file thật: bản cũ ngắn hơn thì đệm dòng trống,
    // dài hơn thì thêm "#line N" ngay sau (dòng kế tiếp mang lại số dòng thật). null + why: không dựng được.
    public static string Hybrid(string oldText, string newText, List<Culprit> culprits, CSharpParseOptions parse, string path, out string why)
    {
        why = null;
        var oldRoot = CSharpSyntaxTree.ParseText(oldText, parse, path).GetRoot();
        var newTree = CSharpSyntaxTree.ParseText(newText, parse, path);
        var newRoot = newTree.GetRoot();
        var o = Collect(oldRoot);
        var n = Collect(newRoot);
        var text = newTree.GetText();
        var edits = new List<(Microsoft.CodeAnalysis.Text.TextSpan span, string rep)>();
        var whole = culprits.Where(c => c.Member == null).Select(c => c.Type).ToHashSet();
        foreach (var t in whole)
        {
            o.TryGetValue(t, out var ot);
            n.TryGetValue(t, out var nt);
            if (nt?.Decl != null && ot?.Decl != null) edits.Add((nt.Decl.FullSpan, ot.Decl.ToFullString()));
            else if (nt?.Decl != null) edits.Add((nt.Decl.FullSpan, ""));
            else { why = $"cannot restore removed type {t}"; return null; }
        }
        foreach (var c in culprits.Where(c => c.Member != null && !whole.Contains(c.Type)))
        {
            if (!n.TryGetValue(c.Type, out var nt) || !o.TryGetValue(c.Type, out var ot)) { why = $"type {c.Type} not found"; return null; }
            nt.Members.TryGetValue(c.Member, out var nm);
            ot.Members.TryGetValue(c.Member, out var om);
            if (nm?.Node != null && om?.Node != null) edits.Add((nm.Node.FullSpan, om.Node.ToFullString()));
            else if (nm?.Node != null) edits.Add((nm.Node.FullSpan, ""));
            else if (om?.Node != null && nt.Syntax != null)
            {
                // thành viên bị xóa: chèn bản cũ vào đầu dòng chứa dấu } của kiểu
                int at = text.Lines.GetLineFromPosition(nt.Syntax.CloseBraceToken.SpanStart).Start;
                edits.Add((new Microsoft.CodeAnalysis.Text.TextSpan(at, 0), om.Node.ToFullString()));
            }
            else { why = $"{c.Type} {c.Member} not found"; return null; }
        }
        // trùng (field khai báo chung một dòng) -> giữ cái đầu; nhiều thành viên xóa cùng chèn tại một điểm (Length == 0) -> gộp lại, không bỏ mất
        edits = edits.GroupBy(e => (e.span.Start, e.span.Length))
            .Select(g => g.Key.Length == 0
                ? (g.First().span, string.Join("\n", g.Select(x => x.rep).Distinct(StringComparer.Ordinal)))
                : g.First())
            .ToList();
        edits = edits.Where(e => !edits.Any(x => x != e && x.span.Length > 0 && x.span.Contains(e.span) && x.span != e.span)).ToList();
        var sb = new System.Text.StringBuilder(newText);
        foreach (var (span, rep0) in edits.OrderByDescending(e => e.span.Start))
        {
            string original = newText.Substring(span.Start, span.Length);
            string rep = rep0;
            if (rep.Length > 0 && !rep.EndsWith("\n") && (original.EndsWith("\n") || span.Length == 0)) rep += "\n";
            int origLines = Lines(original), repLines = Lines(rep);
            if (repLines < origLines) rep += new string('\n', origLines - repLines);
            else if (repLines > origLines)
            {
                // dòng kế tiếp phải bắt đầu ở đầu dòng mới mang lại số dòng thật
                bool atLineStart = span.End == 0 || span.End >= newText.Length || newText[span.End - 1] == '\n' || span.Length == 0 && text.Lines.GetLineFromPosition(span.Start).Start == span.Start;
                if (!atLineStart || !rep.EndsWith("\n")) { why = "could not keep line numbers around " + (rep0.Length > 40 ? rep0[..40] : rep0).Trim(); return null; }
                rep += "#line " + (text.Lines.GetLineFromPosition(Math.Min(span.End, Math.Max(0, newText.Length - 1))).LineNumber + 1 + (span.End >= newText.Length ? 1 : 0)) + "\n";
            }
            sb.Remove(span.Start, span.Length).Insert(span.Start, rep);
        }
        return sb.ToString();
    }

    static int Lines(string s) => s.Count(ch => ch == '\n');

    // vị trí trong một file -> thành viên chứa nó (kiểu trong cùng; ngoài mọi thành viên: cả kiểu). null: không nằm trong kiểu nào
    public static Culprit CulpritAt(SyntaxTree tree, int pos)
    {
        var types = Collect(tree.GetRoot());
        string best = null;
        TypeEntry bt = null;
        foreach (var (k, t) in types)
            if (t.Decl != null && t.Decl.FullSpan.Contains(pos) && (bt == null || t.Decl.FullSpan.Length < bt.Decl.FullSpan.Length)) { best = k; bt = t; }
        if (bt == null) return null;
        var m = bt.Members.Values.FirstOrDefault(x => x.Node != null && x.Node.FullSpan.Contains(pos));
        return new Culprit { File = tree.FilePath, Type = best, Member = m?.Key };
    }

    // Định danh ổn định (TypeName, MemberKey) của một khai báo hàm trong cây cú pháp (không đổi khi sửa thân hàm hay dịch dòng)
    public static (string typeName, string memberKey)? MethodIdentity(SyntaxNode root, MethodDeclarationSyntax target)
    {
        var types = Collect(root);
        foreach (var (tName, tEntry) in types)
            foreach (var (mKey, mEntry) in tEntry.Members)
                if (mEntry.Decl == target)
                    return (tName, mKey);
        return null;
    }

    // Tìm lại khai báo hàm hiện tại theo (TypeName, MemberKey) sau khi file nguồn được sửa trong lúc đang trace
    public static MethodDeclarationSyntax FindMethodByIdentity(SyntaxNode root, string typeName, string memberKey)
    {
        var types = Collect(root);
        if (types.TryGetValue(typeName, out var tEntry) && tEntry.Members.TryGetValue(memberKey, out var mEntry))
            return mEntry.Decl as MethodDeclarationSyntax;
        return null;
    }
}
