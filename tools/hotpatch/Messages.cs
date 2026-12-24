// Unity message MỚI thêm vào MonoBehaviour có sẵn: Unity chỉ dò message lúc nạp kiểu nên không gọi hàm mới. Bridge (NewMessages.cs, phía
// Unity) gọi hàm thay thế lúc Play: vòng đời (Awake, OnEnable, Start, OnDisable, OnDestroy) theo trạng thái component, Update / LateUpdate /
// FixedUpdate qua PlayerLoop, message khác (va chạm, trigger, chuột, hiện / ẩn, OnGUI, OnApplicationPause...) qua proxy ẩn trên GameObject.
// Ở đây: kiểm điều kiện và báo danh sách (PatchResult.Messages).
// Biên dịch đủ (như Hot Reload): bridge cũ; kiểu không phải MonoBehaviour (ScriptableObject...); lớp cha (dưới MonoBehaviour) đã có thành viên
// cùng tên (Unity đang gọi bản đó); [ExecuteAlways] / [ExecuteInEditMode] (cần chạy cả ngoài Play); message chạy ở Edit mode / đổi cách Unity
// chạy GameObject (OnValidate, Reset, OnDrawGizmos, OnAudioFilterRead, OnRenderImage); chữ ký không đúng (Start trả IEnumerator...).
using Microsoft.CodeAnalysis;

namespace HotPatch;

public sealed class MessageEntry
{
    public string Type { get; set; }      // tên metadata kiểu (Ns.Outer+Inner)
    public string Asm { get; set; }       // assembly của kiểu
    public string Message { get; set; }   // Update | OnTriggerEnter | ...
    public string PatchAsm { get; set; }  // assembly vá chứa hàm thay thế
    public string Holder { get; set; }    // class phụ (Ns.__HotPatchN_i_Kiểu)
    public string Method { get; set; }    // hàm thay thế (static, @this[, tham số])
}

sealed partial class Patcher
{
    // bridge cũ (chỉ PlayerLoop): bốn message này
    internal static readonly HashSet<string> DrivenMessages = new() { "Update", "LateUpdate", "FixedUpdate", "Start" };

    // message gọi được (bridge mới): tên -> các chữ ký tham số được phép (rỗng: không tham số)
    static readonly Dictionary<string, string[][]> SupportedMessages = BuildSupported();

    static Dictionary<string, string[][]> BuildSupported()
    {
        var none = new[] { Array.Empty<string>() };
        string[][] One(string t) => new[] { new[] { t } };
        string[][] OneOrNone(string t) => new[] { new[] { t }, Array.Empty<string>() };
        var d = new Dictionary<string, string[][]>();
        foreach (var n in new[] { "Awake", "OnEnable", "Start", "OnDisable", "OnDestroy", "Update", "LateUpdate", "FixedUpdate",
                     "OnDrawGizmos", "OnDrawGizmosSelected",
                     "OnMouseDown", "OnMouseUp", "OnMouseUpAsButton", "OnMouseEnter", "OnMouseExit", "OnMouseOver", "OnMouseDrag",
                     "OnBecameVisible", "OnBecameInvisible", "OnWillRenderObject", "OnRenderObject", "OnPreCull", "OnPreRender", "OnPostRender",
                     "OnTransformChildrenChanged", "OnTransformParentChanged", "OnBeforeTransformParentChanged", "OnRectTransformDimensionsChange",
                     "OnCanvasGroupChanged", "OnCanvasHierarchyChanged", "OnDidApplyAnimationProperties", "OnAnimatorMove", "OnParticleTrigger",
                     "OnParticleSystemStopped", "OnApplicationQuit", "OnGUI" })
            d[n] = none;
        foreach (var n in new[] { "OnTriggerEnter", "OnTriggerStay", "OnTriggerExit" }) d[n] = One("UnityEngine.Collider");
        foreach (var n in new[] { "OnCollisionEnter", "OnCollisionStay", "OnCollisionExit" }) d[n] = OneOrNone("UnityEngine.Collision");
        foreach (var n in new[] { "OnTriggerEnter2D", "OnTriggerStay2D", "OnTriggerExit2D" }) d[n] = One("UnityEngine.Collider2D");
        foreach (var n in new[] { "OnCollisionEnter2D", "OnCollisionStay2D", "OnCollisionExit2D" }) d[n] = OneOrNone("UnityEngine.Collision2D");
        d["OnControllerColliderHit"] = One("UnityEngine.ControllerColliderHit");
        d["OnJointBreak"] = One("float");
        d["OnJointBreak2D"] = One("UnityEngine.Joint2D");
        d["OnAnimatorIK"] = One("int");
        d["OnParticleCollision"] = One("UnityEngine.GameObject");
        d["OnApplicationFocus"] = One("bool");
        d["OnApplicationPause"] = One("bool");
        return d;
    }

    // message không gọi thay được (lý do)
    static readonly Dictionary<string, string> RefusedMessages = new()
    {
        ["OnValidate"] = "Unity calls it in edit mode when the Inspector changes the component",
        ["Reset"] = "Unity calls it in edit mode when the component is added / reset",
        ["OnAudioFilterRead"] = "it runs on the audio thread and makes Unity insert an audio filter",
        ["OnRenderImage"] = "it makes the camera render through an image effect",
        ["OnServerInitialized"] = "legacy networking message", ["OnConnectedToServer"] = "legacy networking message",
        ["OnLevelWasLoaded"] = "obsolete message", ["OnParticleUpdateJobScheduled"] = "it runs from the particle job system",
    };
    static readonly HashSet<string> RefusedEditorMessages = new()
    {
        "OnSceneGUI", "CreateGUI", "OnSelectionChange", "OnHierarchyChange", "OnFocus", "OnLostFocus",
        "OnProjectChange", "OnInspectorUpdate", "OnWizardCreate", "OnWizardUpdate", "OnWizardOtherButton",
        "OnWillCreateAsset", "OnWillDeleteAsset", "OnWillMoveAsset", "OnWillSaveAssets", "ShowButton", "OnAssignMaterialModel",
        "OnGeneratedCSProjectFiles", "OnGeneratedCSProject", "OnGeneratedSlnSolution",
    };
    static bool IsRefusedEditorCallback(string name) =>
        RefusedEditorMessages.Contains(name) || name.StartsWith("OnPostprocess", StringComparison.Ordinal) || name.StartsWith("OnPreprocess", StringComparison.Ordinal);

    // SyntaxDiff: hàm mới tên này, số tham số này có thể là Unity message mà bridge gọi được (Messages.CheckMessage kiểm tiếp theo ngữ nghĩa)
    internal static bool MessageCandidate(string name, int parameters) =>
        SupportedMessages.TryGetValue(name, out var sigs) && sigs.Any(s => s.Length == parameters) || RefusedMessages.ContainsKey(name) || IsRefusedEditorCallback(name);

    int messageLevel; // lần vá này: 0 bridge không gọi message mới; 1 chỉ Start / Update / LateUpdate / FixedUpdate; 2 mọi message (proxy)

    void CheckMessage(HolderMethod hm, AsmInfo asm, string patchAsm, PatchResult r)
    {
        var m = hm.Self;
        string what = $"added Unity message {hm.Change.Display}";
        // kiểu không phải UnityEngine.Object / AssetPostprocessor / AssetModificationProcessor: chỉ là hàm thường trùng tên, vá như hàm mới
        bool isAssetPost = DerivesFrom(m.ContainingType, "UnityEditor.AssetPostprocessor")
                           || DerivesFrom(m.ContainingType, "UnityEditor.AssetModificationProcessor");
        if (!DerivesFrom(m.ContainingType, "UnityEngine.Object") && !isAssetPost) return;
        if (RefusedMessages.TryGetValue(m.Name, out var refused)) throw new UnsupportedException($"{what}: {refused}: needs a full compile");
        if (IsRefusedEditorCallback(m.Name)) throw new UnsupportedException($"{what}: Unity Editor caches this callback when loading types: needs a full compile");
        if (messageLevel == 0) throw new UnsupportedException($"{what}: the bridge in Unity cannot call new messages yet (sync / publish a newer one)");
        if (messageLevel == 1 && !DrivenMessages.Contains(m.Name))
            throw new UnsupportedException($"{what}: the bridge in Unity only calls new Start / Update / LateUpdate / FixedUpdate (sync / publish a newer one)");
        bool isGizmo = m.Name is "OnDrawGizmos" or "OnDrawGizmosSelected";
        if (isGizmo && !ctx.CoroutineMessages)
            throw new UnsupportedException($"{what}: Unity draws gizmos in the Scene view in edit mode (update the Unity bridge to hot-draw new gizmos): needs a full compile");
        string T(ITypeSymbol t) => t.ToDisplayString();
        SupportedMessages.TryGetValue(m.Name, out var sigs);
        bool coroutineStart = m.Name == "Start" && !m.ReturnsVoid && T(m.ReturnType) == "System.Collections.IEnumerator";
        if (coroutineStart && !ctx.CoroutineMessages)
            throw new UnsupportedException($"{what}: the bridge in Unity cannot start a new IEnumerator Start() coroutine yet (sync / publish a newer one): needs a full compile");
        if (m.IsStatic || m.IsGenericMethod || (!m.ReturnsVoid && !coroutineStart) || sigs == null ||
            !sigs.Any(s => s.Length == m.Parameters.Length && s.Zip(m.Parameters).All(x => x.First == T(x.Second.Type) && x.Second.RefKind == RefKind.None)))
            throw new UnsupportedException($"{what}: Unity only calls void {m.Name}({string.Join(" / ", sigs?.Select(s => string.Join(", ", s)) ?? Array.Empty<string>())}) this way: needs a full compile");
        var type = m.ContainingType;
        if (DerivesFrom(type, "UnityEngine.ScriptableObject"))
            throw new UnsupportedException($"{what}: messages of a ScriptableObject are not called after a hot patch (like Hot Reload): needs a full compile");
        if (!DerivesFrom(type, "UnityEngine.MonoBehaviour")) throw new UnsupportedException($"{what}: {type.Name} is not a MonoBehaviour");
        for (var bt = type.BaseType; bt != null && bt.ToDisplayString() != "UnityEngine.MonoBehaviour"; bt = bt.BaseType)
            if (bt.GetMembers(m.Name).Length > 0)
                throw new UnsupportedException($"{what}: base class {bt.Name} already has {m.Name} (Unity calls that one now): needs a full compile");
        if (!isGizmo && type.GetAttributes().Any(a => a.AttributeClass?.Name is "ExecuteAlways" or "ExecuteAlwaysAttribute" or "ExecuteInEditMode" or "ExecuteInEditModeAttribute"))
            throw new UnsupportedException($"{what}: {type.Name} runs in edit mode ([ExecuteAlways]), new messages are only called in Play: needs a full compile");
        (r.Messages ??= new()).Add(new MessageEntry
        {
            Type = hm.Change.TypeName, Asm = asm.Name, Message = m.Name, PatchAsm = patchAsm, Holder = hm.HolderType, Method = hm.Name,
        });
        string how = m.Name switch
        {
            "Awake" => "once when its GameObject is first active; objects that exist now get it right away",
            "OnEnable" or "OnDisable" => "when the component / its GameObject is enabled / disabled (objects that are enabled now get OnEnable right away)",
            "Start" => coroutineStart ? "once as a coroutine before its first update (objects that exist now get it next frame)" : "once before its first update (objects that exist now get it next frame)",
            "OnDestroy" => "when its GameObject is destroyed (Destroy(component) alone is not seen)",
            "Update" or "LateUpdate" or "FixedUpdate" => $"right after Unity's {m.Name} of the other scripts",
            "OnDrawGizmos" or "OnDrawGizmosSelected" => "in the Scene view via a [DrawGizmo] hook (works in both Edit and Play mode)",
            _ => "through a hidden proxy component on its GameObject",
        };
        (r.Notes ??= new()).Add($"new {m.Name}() on {type.Name}: UnityLab calls it in Play for every {type.Name} ({how}); objects created by Instantiate / AddComponent get it " +
                                $"when the call returns (after the Awake of their other scripts), objects of a newly loaded scene when it finishes loading; until a full compile");
    }
}
