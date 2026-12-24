// Dữ liệu trao đổi: ctx từ Unity (POST /hotctx của bridge), kết quả trả cho tools/client.mjs.
using System.Text.Json;
using System.Text.Json.Serialization;

namespace HotPatch;

public sealed class Ctx
{
    public string Project { get; set; }
    public long Domain { get; set; }
    public string CodeOptimization { get; set; }
    public bool Supported { get; set; }
    public string UnsupportedReason { get; set; }
    public int Applied { get; set; }
    public bool SgHotReload { get; set; }
    public bool InlineCheck { get; set; }   // bridge trong Unity kiểm được bit inline_info lúc áp (0.5.0+)
    public bool HotFields { get; set; }     // bridge trong Unity có UnityLab.HotFields (field thêm lúc vá, 0.5.0+)
    public bool NewTypes { get; set; }      // bridge trong Unity nạp được assembly kiểu mới (file .cs mới chạy không cần biên dịch đủ)
    public bool HotRef { get; set; }        // bridge trong Unity có UnityLab.HotRef (vá thẳng hàm lambda gốc: biến bắt giữ trong closure cũ)
    public bool CrossAsm { get; set; }      // bridge trong Unity có AssemblyResolve + nạp 2 lượt cho bản vá liên assembly
    public bool CoroutineMessages { get; set; } // bridge hỗ trợ IEnumerator Start() và OnDrawGizmos / OnDrawGizmosSelected
    public bool SwapAbi { get; set; }           // bridge hỗ trợ x64 ABI-swap trampoline (xchg rcx, rdx) cho hàm struct trả về struct > 8 byte
    public List<string> RefTable { get; set; } // bảng tham chiếu chống lặp (compact hotctx: mỗi DLL chỉ gửi 1 lần thay vì lặp 33k lần)
    public List<AsmInfo> Assemblies { get; set; } = new();

    // assembly Editor của bridge trong game: UnityLab.Editor (từ 0.6.0) hoặc LabCode.PsdUiBridge.Editor (PSD UI Bridge, tới 0.5.0)
    [JsonIgnore] public AsmInfo BridgeAssembly => Assemblies.FirstOrDefault(x => x.Name == "UnityLab.Editor") ?? Assemblies.FirstOrDefault(x => x.Name == "LabCode.PsdUiBridge.Editor");
    [JsonIgnore] public string BridgeNamespace => BridgeAssembly?.Name == "LabCode.PsdUiBridge.Editor" ? "LabCode.PsdUiBridge" : "UnityLab";
}

public sealed class AsmInfo
{
    public string Name { get; set; }
    public string Output { get; set; }
    public List<string> Sources { get; set; } = new();
    public List<string> Defines { get; set; } = new();
    public List<string> References { get; set; } = new();
    public List<int> RefIdx { get; set; } // chỉ số vào Ctx.RefTable khi bridge gửi hotctx gọn
    public bool Unsafe { get; set; }
    public string LangVersion { get; set; }
    public string Stamp { get; set; }
    public List<string> Args { get; set; } = new();          // AdditionalCompilerArguments (-define:, -unsafe...)
    public List<string> ResponseFiles { get; set; } = new(); // csc.rsp
    public string AsmDef { get; set; }                       // file .asmdef (null: Assembly-CSharp...)
    public List<string> Analyzers { get; set; }              // analyzer / source generator (null: bridge cũ không gửi -> không chắc)
    public bool Loaded { get; set; }                         // đã nạp trong AppDomain hiện tại của Editor
}

public sealed class PatchMethod
{
    public int Token { get; set; }
    public string Name { get; set; }     // "Ns.Type::Method" để Unity kiểm chéo
    public string Holder { get; set; }   // kiểu chứa hàm thay thế trong bản vá
    public string Patch { get; set; }    // tên hàm thay thế
    public string CheckInline { get; set; } // Release, hàm ngắn có chỗ gọi: Unity đọc bit inline_info, đã bị inline thì không vá (lý do)
    public List<string> TypeArgs { get; set; } // hàm của class generic: kiểu đóng để vá mã dùng chung (null: hàm thường)
    public string Life { get; set; }     // Awake / Start / OnEnable / OnDisable của MonoBehaviour: băm chuỗi token thân mới (HotLifecycle.cs)
    public string LifeBase { get; set; } // ... và thân trong mốc (DLL đang chạy); null: không biết
    public string Body { get; set; }     // băm chuỗi token thân mới của mọi hàm: Unity biết kiểu nào vừa đổi thật (hook OnHotReload, HotLifecycle.cs)
    public bool? SwapAbi { get; set; }   // true: hàm instance của struct trả về struct > 8B, cần trampoline xchg rcx, rdx trước khi jmp
}

public sealed class AsmPatch
{
    public string Id { get; set; }
    public string Assembly { get; set; }
    public string Stamp { get; set; }
    public string Dll { get; set; }
    public string Pdb { get; set; }
    [JsonIgnore] public byte[] DllBytes { get; set; }
    [JsonIgnore] public byte[] PdbBytes { get; set; }
    public List<PatchMethod> Methods { get; set; } = new();
    public List<HotFieldView> Fields { get; set; }   // field mới Unity serialize: Inspector đọc / ghi qua hàm trong bản vá (HotInspector.cs)
}

public sealed class HotFieldView
{
    public string Type { get; set; }      // kiểu chứa field (tên metadata, Ns.Outer+Inner)
    public string Name { get; set; }
    public string Holder { get; set; }    // class trong bản vá chứa hàm đọc / ghi
    public string Read { get; set; }      // object Read(object owner)
    public string Write { get; set; }     // void Write(object owner, object value)
    public string FieldType { get; set; } // "Ns.T, Assembly" cho Type.GetType (Unity chọn ô vẽ)
    public string Header { get; set; }    // [Header("...")] tùy chọn
    public string Tooltip { get; set; }   // [Tooltip("...")] tùy chọn
    public float? RangeMin { get; set; }  // [Range(min, max)] tùy chọn
    public float? RangeMax { get; set; }
    public bool Hide { get; set; }        // [HideInInspector]
}

public sealed class PatchResult
{
    // nochange | patch | fallback | errors | needctx
    public string Status { get; set; }
    public string Reason { get; set; }
    public List<string> Errors { get; set; }
    public List<AsmPatch> Patches { get; set; }
    public List<NewTypesAsm> NewTypes { get; set; } // assembly kiểu mới (file .cs mới) Unity nạp trước bản vá
    public List<string> Files { get; set; }
    public List<string> Methods { get; set; }
    public bool Checked { get; set; }  // lỗi do kiểm nhanh (Roslyn trong daemon) tìm ra, Unity chưa biên dịch
    public string CheckNote { get; set; } // kiểm nhanh tự lỗi / bỏ qua: lý do (để gỡ lỗi)
    public List<string> Notes { get; set; }      // lưu ý cho người dùng (field mới chưa vào Inspector...)
    public List<string> Lifecycle { get; set; }  // Awake / Start / OnEnable... đã vá: object đang có sẽ không chạy lại
    public List<string> Coroutines { get; set; } // coroutine / async đã vá: lượt đang chạy giữ code cũ
    public List<string> Lambdas { get; set; }    // hàm lambda gốc đã vá thẳng (delegate đăng ký từ trước chạy code mới)
    public List<MethodResult> Results { get; set; } // mỗi thay đổi một dòng + lưu ý của nó (Results.cs)
    public List<DeferredItem> Deferred { get; set; } // áp một phần: thay đổi không vá được, chờ biên dịch đủ (client chạy biên dịch đủ nền ngay)
    public List<MessageEntry> Messages { get; set; } // Unity message mới: bridge gọi qua PlayerLoop (Messages.cs); thay nguyên mỗi lần vá
    public Dictionary<string, long> Timings { get; set; } = new();
    // status patch: số thứ tự tăng dần trong daemon này + mã daemon. Unity bỏ bản vá cũ hơn bản đã áp của cùng daemon (hai lệnh compile cùng lúc:
    // bản tính sau tới trước thì bản tới sau là code cũ). Client chuyển nguyên hai giá trị này sang lệnh hotpatch.
    public long Seq { get; set; }
    public string Daemon { get; set; }
    // status applied (daemon đã tự áp, AutoPush.cs): số hàm Unity đã áp / trả về bản gốc + lifecycle / clones từ bridge
    public int Patched { get; set; }
    public int Restored { get; set; }
    public bool DirectPush { get; set; } // true: daemon đẩy trực tiếp qua ULB1 theo yêu cầu push=true của compile (không phải autoApply nền)
    public JsonElement? BridgeLifecycle { get; set; }
    public JsonElement? Clones { get; set; }
    public bool Ephemeral { get; set; } // bản vá đang bọc trace tạm thời: không lưu xuống Library/UnityLab/hotpatch trên đĩa
    public bool BurstBypass { get; set; } // true: người dùng bật burstFallback, bridge tạm tắt BurstCompiler để bản vá managed chạy sống
    public bool NeedsReload { get; set; } // hoàn tác về đúng bản mốc nhưng còn slot không thích ứng được: client phải yêu cầu nạp lại domain
    public string DiskFp { get; set; } // untrace: dấu vân tay mã nguồn trên đĩa dạng hex để client biết đĩa có đổi trong lúc trace không
    public List<AnalyzerDiag> AnalyzerWarnings { get; set; } // cảnh báo Microsoft.Unity.Analyzers mới xuất hiện ở phần vừa sửa
    public string AnalyzeNote { get; set; }                  // phân tích tĩnh quá trần thời gian / bỏ qua: lý do ngắn

    [JsonIgnore] internal Dictionary<string, List<StoredSlot>> CommittedSlots { get; set; }
    [JsonIgnore] internal List<(string stampKey, List<StoredSlot> adapters)> RevertedSlotAsms { get; set; }
    // bản vá đang chạy trong Unity sau khi kết quả này được giao (assembly -> stamp, ảnh DLL): chỉ ghi vào Patcher.patched / patchImages
    // khi kết quả tới tay client / bridge (Patcher.CommitPatched), không ghi ở lượt đón đầu chưa ai nhận
    [JsonIgnore] internal (Dictionary<string, string> stamps, Dictionary<string, byte[]> images)? PatchedCommit { get; set; }
    [JsonIgnore] internal Dictionary<string, PatchView> ViewsCommit { get; set; }
    [JsonIgnore] internal Dictionary<string, NewGen> NewGensCommit { get; set; }
    // tác vụ phân tích tĩnh chạy nền ở lượt body-only (Analyze.cs): đẩy ULB1 song song rồi mới thu kết quả trước khi trả client
    [JsonIgnore] internal List<Task<(List<AnalyzerDiag> warnings, string note, long ms)>> PendingAnalyzeTasks { get; set; }
}

public sealed class InlinedTarget
{
    public string Assembly { get; set; }
    public int Token { get; set; }
    public string Name { get; set; }
}

public sealed class AnalyzerDiag
{
    public string File { get; set; }
    public int Line { get; set; }
    public int Col { get; set; }
    public string Id { get; set; }
    public string Group { get; set; }
    public string Message { get; set; }
}

public sealed class Request
{
    public long Domain { get; set; }
    public Ctx Ctx { get; set; }
    public bool Force { get; set; }   // vá cả khi Editor ở Release (hàm ngắn có thể đã inline)
    public string Code { get; set; }  // eval: đoạn C# cần chạy
    public bool ConfigOnly { get; set; } // snapshot: Unity không biên dịch gì -> chỉ ghi dấu cấu hình, giữ mốc
    public bool Deferred { get; set; }   // snapshot ConfigOnly lúc đang Play: Unity có thể chỉ hoãn biên dịch (file .cs mới vẫn là file mới)
    public bool Messages { get; set; }   // patch: bridge trong Unity gọi được Unity message mới qua PlayerLoop (status.messageDriver)
    public long? AppliedSeq { get; set; }    // patch: bản vá cuối mà client này đã áp xong (số + daemon): nguồn y nguyên kể từ đó -> "same"
    public string AppliedDaemon { get; set; }
    public bool MessageProxies { get; set; } // patch: bridge gọi được mọi Unity message mới (vòng đời, proxy: status.messageProxies)
    public bool NoPartial { get; set; }  // patch: không áp một phần (có thay đổi không vá được thì cả lần biên dịch đủ như trước)
    public List<string> Touched { get; set; }  // patch: file client vừa thấy đổi (tự áp): hỏi lại kể cả khi watcher của daemon chưa báo (ScanCache.cs)
    public string ClientProject { get; set; }  // patch: đường dẫn project phía client (vd. junction trỏ vào spare mở sẵn) để quy đổi sang ctx.Project
    public bool AutoApply { get; set; }        // patch: client đang tự áp khi file đổi -> daemon được tự đẩy bản vá đón đầu sang Unity (AutoPush.cs)
    public bool NoReenable { get; set; }       // patch: --no-reenable / UNITYLAB_REENABLE=0 -> AutoPush truyền reenable: false sang Unity
    public bool On { get; set; }               // autoapply: bật / tắt
    public string Method { get; set; }         // trace: tên hàm đích (Ns.Type.Method, Type.Method, có thể kèm chữ ký tham số)
    public int TraceId { get; set; }           // trace: mã phiên ghi lời gọi bên Unity
    public bool CaptureArgs { get; set; }      // trace: có gói tham số đầu vào gửi sang UnityLab.Trace hay không
    public string Expr { get; set; }           // trace: biểu thức C# tùy chọn đọc this / tham số / field mới
    public int? Frames { get; set; }           // trace: cửa sổ khung hình client yêu cầu (để tính TTL tự hết hạn khi client chết)
    public double? Seconds { get; set; }       // trace: cửa sổ giây client yêu cầu
    public int? Calls { get; set; }            // trace: số lời gọi tối đa client yêu cầu
    public long? TtlMs { get; set; }           // trace: thời gian thuê (lease) tường minh bằng ms (trần cứng 120 s)
    public string Analyze { get; set; }        // patch / check: "bug" (mặc định), "perf" (bug + perf), "none" (tắt phân tích tĩnh)
    public bool Run { get; set; }              // eval: đẩy thẳng byte[] DLL/PDB sang Unity qua ULB1 (binPort) và trả kết quả chạy luôn
    public bool Push { get; set; }             // patch: đẩy thẳng byte[] DLL/PDB sang Unity qua ULB1 (binPort) và trả status "applied"
    public bool BurstFallback { get; set; }    // patch (opt-in): cho phép bẻ tạm hàm Burst sang bản managed khi không có đường khác
    public List<InlinedTarget> Inlined { get; set; } // patch retry (Release): các hàm Unity vừa báo đã bị JIT inline -> ép vá kèm caller trực tiếp
    // Code Intelligence (/sym, /xref, /unitymap, /impact, /audit)
    public string Symbol { get; set; }
    public string File { get; set; }
    public int? Line { get; set; }
    public int? Column { get; set; }
    public string Assembly { get; set; }
    public string Kind { get; set; }
    public int? Max { get; set; }
}

public static class J
{
    public static readonly JsonSerializerOptions O = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };
}

// thay đổi không vá nóng được: phải để Unity biên dịch đủ. Culprit: thành viên gây ra (null: không tách riêng được, cả lần biên dịch đủ);
// có thủ phạm thì vẫn vá được phần còn lại (áp một phần, Partial.cs)
public sealed class UnsupportedException(string reason, Culprit culprit = null) : Exception(reason)
{
    public Culprit Culprit { get; set; } = culprit;
    public List<Culprit> More { get; set; } // thủ phạm khác cùng lúc (lỗi kiểm nhanh ở nhiều thành viên)
}

// thành viên (hoặc cả kiểu) của một file mà thay đổi của nó phải chờ biên dịch đủ
public sealed class Culprit
{
    public string File;    // đường dẫn file (như cây cú pháp của lần vá)
    public string Type;    // khóa kiểu của SyntaxDiff (Ns.Outer+Inner)
    public string Member;  // khóa thành viên của SyntaxDiff (method:Foo`0(int), field:x...); null: cả kiểu

    internal static Culprit Of(Change c) => c?.Decl == null ? null
        : new Culprit { File = c.Decl.SyntaxTree.FilePath, Type = c.TypeName, Member = c.Kind == "ctor" ? null : c.MemberKey };

    public string Key => Paths.Norm(File ?? "").ToLowerInvariant() + "|" + Type + "|" + Member;
}

// thay đổi chờ biên dịch đủ (áp một phần): cái gì + vì sao
public sealed class DeferredItem
{
    public string What { get; set; }
    public string Reason { get; set; }
}

// namespace của bridge trong game đang vá (Patcher đặt khi nhận ctx): bản vá gọi <namespace>.HotFields cho field mới
static class Bridge
{
    public static string Namespace = "UnityLab";
}
