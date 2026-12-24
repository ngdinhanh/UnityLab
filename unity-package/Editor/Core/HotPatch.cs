// Hot reload của bridge (phía Unity): nạp bản vá do tools/hotpatch biên dịch, rồi chuyển hàm gốc sang hàm mới mà không nạp lại domain.
//
//   POST /hotctx   {}  -> thông tin biên dịch của mọi assembly (nguồn, define, tham chiếu, C# version) cho tools/hotpatch
//   POST /hotpatch { patches: [{ assembly, stamp, dll, pdb?, methods: [{ token, name, holder, patch }] }] }
//
// Nguyên lý (đã thử trên Unity 6000.3, Mono, Windows x64):
// - MethodHandle.GetFunctionPointer() sau PrepareMethod trả đúng địa chỉ mã máy đã JIT. Ghi lệnh nhảy tuyệt đối 14 byte
//   (FF 25 00000000 + địa chỉ) vào đầu hàm gốc thì mọi lời gọi tới hàm đó chạy sang hàm mới.
// - Hàm mới là hàm static nhận "this" (kiểu gốc) làm tham số đầu: cùng thanh ghi với hàm instance, và Mono không so lớp của
//   method với lớp của this khi duyệt stack.
// - Bản vá là assembly khác nên đọc field / gọi hàm private của kiểu gốc sẽ bị JIT chặn (FieldAccessException): bật bit
//   skip_visibility của struct _MonoMethod cho mọi hàm trong bản vá TRƯỚC khi JIT. Vị trí bit được kiểm bằng DynamicMethod lúc chạy.
// - Editor ở Release: JIT inline hàm ngắn vào chỗ gọi. tools/hotpatch chỉ gửi hàm chắc chắn không bị inline (InlineScan),
//   hàm ngắn có chỗ gọi thẳng thì biên dịch đủ.
//   Unity chạy ẩn do bridge mở thì thêm -debugCodeOptimization (chỉ phiên đó, không đổi cài đặt chung).
// - Domain nạp lại (vào Play, biên dịch) thì mọi bản vá mất: bản vá được lưu ở Library/UnityLab/hotpatch và áp lại nếu DLL
//   gốc chưa đổi (cùng stamp = giờ ghi file); DLL đã biên dịch lại thì xóa.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using UnityEditor;
using UnityEditor.Compilation;
using UnityEngine;
using Assembly = System.Reflection.Assembly;

namespace UnityLab
{
    [InitializeOnLoad]
    internal static class HotPatch
    {
        // clone của Multiplayer Play Mode (Mppm.cs): đọc bản vá đã lưu của Editor chính (không ghi / xóa), phiên + nhật ký riêng của clone
        static readonly string Dir = Mppm.IsClone ? Path.Combine(Mppm.MainLabDir, "hotpatch") : "Library/UnityLab/hotpatch";
        static int applied;              // số hàm đã vá trong domain này
        internal static int AppliedCount => applied;
        static readonly int SelfPid = System.Diagnostics.Process.GetCurrentProcess().Id;

        static readonly string SessionFile = Mppm.IsClone ? Path.Combine(Mppm.CloneDir, "hotpatch-session.txt") : "Library/UnityLab/hotpatch-session.txt";
        const string SeqKey = "UnityLab.HotPatch.";  // SessionState: số thứ tự bản vá đã áp gần nhất (sống qua nạp lại domain)

        static HotPatch()
        {
            if (!BridgeServer.ShouldRun()) return;
            AppDomain.CurrentDomain.AssemblyResolve += ResolvePatch;
            // Chống crash lặp: bản vá lưu trên đĩa được áp lại mỗi lần nạp domain, kể cả khi mở lại Unity. Nếu một bản vá làm Editor crash
            // thì mở lại sẽ crash tiếp. Nên: lần nạp domain đầu của tiến trình Unity mà phiên trước không tắt sạch (file phiên còn PID cũ,
            // hoặc nhật ký áp bản vá còn) -> bỏ các bản vá đã lưu, không áp lại. Lần compile sau, tools/hotpatch gửi lại trạng thái đầy đủ.
            // PID + giờ khởi động: PID được dùng lại cho tiến trình khác thì vẫn phân biệt được
            using (var me = System.Diagnostics.Process.GetCurrentProcess())
            {
                string pid = me.Id + "@" + me.StartTime.ToUniversalTime().Ticks;
                string unclean = null;
                if (!SessionState.GetBool("UnityLab.HotPatchSession", false))
                {
                    SessionState.SetBool("UnityLab.HotPatchSession", true);
                    try
                    {
                        var journal = Journal.Leftover();
                        if (journal != null) unclean = "the Editor shut down while writing a jump (" + journal.Trim() + ")";
                        // clone của Multiplayer Play Mode: MPPM tắt người chơi ảo bằng cách giết tiến trình (thoát không sạch là chuyện thường), chỉ
                        // nhật ký ghi lệnh nhảy mới là dấu hiệu crash. Bản vá làm crash thì Editor chính (cùng bản vá) cũng crash và tự bỏ bản lưu
                        else if (!Mppm.IsClone && File.Exists(SessionFile) && File.ReadAllText(SessionFile).Trim() != pid) unclean = "the previous Unity session did not exit cleanly (crash / killed)";
                        Directory.CreateDirectory(Path.GetDirectoryName(SessionFile));
                        File.WriteAllText(SessionFile, pid);
                    }
                    catch (Exception ex) { LabDebug.Swallow("HotPatch.ctor.SessionFile", ex); }
                }
                EditorApplication.quitting += () => { try { File.Delete(SessionFile); } catch (Exception ex) { LabDebug.Swallow("HotPatch.quitting.SessionFile", ex); } };
                EditorApplication.delayCall += AutoWarm; // sau khi nạp xong, không làm chậm lúc nạp domain
                // yêu cầu làm nóng còn chờ daemon trả lời: hủy trước khi gỡ domain (luồng nền không được giữ domain cũ) và lúc thoát
                AssemblyReloadEvents.beforeAssemblyReload += AbortWarm;
                EditorApplication.quitting += AbortWarm;
                EditorApplication.quitting += QuitDaemon;
                EditorApplication.quitting += () => SetBurstBypass(false, null);
                if (unclean != null)
                {
                    Journal.End();
                    SetBurstBypass(false, null);
                    int n = 0;
                    if (Mppm.IsClone) { Debug.LogWarning($"[UnityLab] {unclean}: this Multiplayer Play Mode clone does not re-apply the saved hot patches; the next compile in the main Editor sends them again."); return; }
                    if (Directory.Exists(Dir))
                    {
                        foreach (var f in Directory.GetFiles(Dir, "*.json")) { try { File.Delete(f); n++; } catch (Exception ex) { LabDebug.Swallow("HotPatch.unclean.Delete", ex); } }
                        foreach (var f in Directory.GetFiles(Dir, "*.dll")) { try { File.Delete(f); } catch (Exception ex) { LabDebug.Swallow("HotPatch.unclean.DeleteDll", ex); } }
                        foreach (var f in Directory.GetFiles(Dir, "*.pdb")) { try { File.Delete(f); } catch (Exception ex) { LabDebug.Swallow("HotPatch.unclean.DeletePdb", ex); } }
                    }
                    if (n > 0)
                    {
                        Debug.LogWarning($"[UnityLab] {unclean}: not re-applying {n} saved hot patches. The running code is from the last full compile; " +
                                         "the next compile patches it again from source.");
                        Activity.Add(ActivityLevel.Warn, "Unity", Lang.L($"Dropped {n} saved hot patches", $"Bỏ {n} bản vá đã lưu"),
                            unclean + Lang.L(": the running code is the last full compile; the next compile patches it from source again.", ": code đang chạy là bản biên dịch cũ, compile lần sau sẽ vá lại theo mã nguồn."), kind: "warn");
                    }
                    return;
                }
            }
            // áp lại các bản vá sau khi domain nạp lại mà DLL gốc không đổi (vào Play, Restart bridge...). Làm ngay trong static
            // constructor: khi vào Play, [InitializeOnLoad] chạy trước Awake / Start của scene, nên khung hình đầu đã chạy code đã vá.
            try { Reapply(); }
            catch (Exception e) { Debug.LogWarning("[UnityLab] re-applying hot patches failed: " + e.Message); }
            if (Active.Count == 0) SetBurstBypass(false, null);
        }

        // ---------- daemon vá nóng sống theo Editor ----------
        // Mỗi lần nạp domain (mở Editor, biên dịch xong, vào Play) gửi ngay thông tin biên dịch cho daemon tools/hotpatch đang chạy để nó làm
        // nóng sẵn: lần compile kế tiếp khỏi hỏi lại thông tin và chờ Roslyn (large project: lần đầu ~8 s -> ~0,4 s). Lần nạp domain đầu của
        // phiên Editor có giao diện mà daemon chưa chạy: mở nó như nút "Start HotPatch" của cửa sổ (node tools/unitylab.mjs warm). Daemon tự
        // sống chừng nào Unity này còn chạy. Tắt: EditorPrefs "UnityLab.AutoWarmHotPatch" = false.
        const string AutoWarmPref = "UnityLab.AutoWarmHotPatch";

        static void AutoWarm()
        {
            try
            {
                if (Mppm.IsClone || BridgeServer.IsPaused) return; // clone không có daemon riêng; Editor đang tạm dừng lệnh AI thì không tự đẩy
                if (!EditorPrefs.GetBool(AutoWarmPref, true) || !ActiveBackend.IsSupported(out _) || Directory.Exists("Packages/com.singularitygroup.hotreload")) return;
                int port = DaemonPort(out string daemonToken);
                if (port > 0)
                {
                    long key = (long)SelfPid * 1000000 + CompileWatch.Domain;
                    // dựng bản chép nông trên luồng chính (dạng gọn refTable + refIdx giảm ~20x payload); mã hóa JSON ở luồng nền
                    var payload = new Dictionary<string, object> { ["domain"] = key, ["ctx"] = Context(new Dictionary<string, object> { ["compact"] = true }) };
                    System.Threading.ThreadPool.QueueUserWorkItem(_ =>
                    {
                        if (closing) return;
                        try { Post(port, daemonToken, "warm", PsAssistant.UI.Editor.Json.Write(payload)); }
                        catch (Exception ex) { LabDebug.Swallow("HotPatch.AutoWarm.Post", ex); }
                    });
                    return;
                }
                // batchmode: client (up / MCP) đã mở và làm nóng daemon
                if (Application.isBatchMode || SessionState.GetBool("UnityLab.HotPatch.AutoStarted", false)) return;
                SessionState.SetBool("UnityLab.HotPatch.AutoStarted", true);
                if (LabSetup.Tools(out var root, out _) == null) return; // chưa cài công cụ
                string nativeExe = LabSetup.NativeExe(root), cli = LabSetup.CliScript(root), project = LabSetup.ProjectPath;
                // mở rồi thôi, không chờ: CLI tự mở daemon (tách khỏi Unity) và gửi warm. Chờ nó trên luồng nền thì luồng đó có thể
                // còn chặn lúc domain nạp lại (người dùng compile ngay sau khi mở Editor)
                var warmPsi = !string.IsNullOrEmpty(nativeExe)
                    ? new System.Diagnostics.ProcessStartInfo(nativeExe, $"warm --game \"{project}\"")
                    : new System.Diagnostics.ProcessStartInfo(LabSetup.NodeForCli(cli), $"\"{cli}\" warm --game \"{project}\"");
                warmPsi.UseShellExecute = false;
                warmPsi.CreateNoWindow = true;
                warmPsi.WorkingDirectory = project;
                using (System.Diagnostics.Process.Start(warmPsi)) { }
            }
            catch (Exception ex) { LabDebug.Swallow("HotPatch.AutoWarm", ex); /* chỉ là làm nóng */ }
        }

        static System.Net.HttpWebRequest warmRequest; // yêu cầu warm đang chờ trả lời (Post); null: không có
        static volatile bool closing;                  // domain sắp gỡ / Editor thoát: không gửi thêm

        static void AbortWarm()
        {
            closing = true;
            try { System.Threading.Interlocked.Exchange(ref warmRequest, null)?.Abort(); }
            catch (Exception ex) { LabDebug.Swallow("HotPatch.AbortWarm", ex); }
        }

        // Báo daemon HotPatch thoát ngay khi Editor đóng để không giữ tiến trình nền / khóa thư mục cài đặt
        internal static void QuitDaemon()
        {
            if (Mppm.IsClone) return;
            try
            {
                int port = DaemonPort(out string daemonToken);
                if (port <= 0) return;
                var req = (System.Net.HttpWebRequest)System.Net.WebRequest.Create($"http://127.0.0.1:{port}/quit");
                req.Method = "POST";
                req.ContentType = "application/json";
                if (!string.IsNullOrEmpty(daemonToken)) req.Headers["X-HotPatch-Token"] = daemonToken;
                req.Proxy = null;
                req.ServicePoint.Expect100Continue = false;
                req.Timeout = 800;
                req.ReadWriteTimeout = 800;
                req.ContentLength = 2;
                using (var s = req.GetRequestStream()) s.Write(new byte[] { (byte)'{', (byte)'}' }, 0, 2);
                using (req.GetResponse()) { }
            }
            catch (Exception ex) { LabDebug.Swallow("HotPatch.QuitDaemon", ex); }
        }

        // cổng của daemon đang chạy cho project (Library/UnityLab/hotpatch.json, tiến trình còn sống); 0: không có
        static int DaemonPort(out string token)
        {
            token = null;
            try
            {
                const string f = "Library/UnityLab/hotpatch.json";
                if (!File.Exists(f)) return 0;
                var st = PsAssistant.UI.Editor.Json.Parse(File.ReadAllText(f)) as Dictionary<string, object>;
                if (st == null || !st.TryGetValue("port", out var p) || !st.TryGetValue("pid", out var pid)) return 0;
                using (var proc = System.Diagnostics.Process.GetProcessById(Convert.ToInt32(pid))) if (proc.HasExited) return 0;
                if (st.TryGetValue("token", out var tk)) token = tk as string;
                return Convert.ToInt32(p);
            }
            catch (Exception ex) { LabDebug.Swallow("HotPatch.DaemonPort", ex); return 0; }
        }

        // chạy trên luồng nền. Daemon trả lời sau khi làm nóng xong (game lớn: vài giây, lâu hơn nếu đang vá): domain nạp lại trong lúc
        // chờ thì AbortWarm hủy yêu cầu, GetResponse thoát ngay bằng lỗi
        static void Post(int port, string token, string op, string body)
        {
            System.Net.HttpWebRequest req = null;
            try
            {
                req = (System.Net.HttpWebRequest)System.Net.WebRequest.Create($"http://127.0.0.1:{port}/{op}");
                req.Method = "POST";
                req.ContentType = "application/json";
                if (!string.IsNullOrEmpty(token)) req.Headers["X-HotPatch-Token"] = token;
                req.Proxy = null;
                req.ServicePoint.Expect100Continue = false; // tránh Mono chờ 350 ms cho 100-Continue khi gửi warm cục bộ
                req.Timeout = 60000;
                req.ReadWriteTimeout = 60000;
                System.Threading.Interlocked.Exchange(ref warmRequest, req)?.Abort(); // yêu cầu cũ hơn còn treo: bỏ
                if (closing) return; // AbortWarm chạy trước khi req kịp ghi vào warmRequest
                var bytes = System.Text.Encoding.UTF8.GetBytes(body);
                req.ContentLength = bytes.Length;
                using (var s = req.GetRequestStream()) s.Write(bytes, 0, bytes.Length);
                using (req.GetResponse()) { }
            }
            catch (Exception ex) { LabDebug.Swallow("HotPatch.Post", ex); /* daemon vừa tắt / bận / đã hủy: lần compile sau tự gửi lại */ }
            finally { System.Threading.Interlocked.CompareExchange(ref warmRequest, null, req); }
        }

        // ---------- thông tin biên dịch ----------

        public static Dictionary<string, object> Context(Dictionary<string, object> a)
        {
            string root = Path.GetFullPath(".");
            bool compact = a != null && a.TryGetValue("compact", out var cv) && cv is bool cb && cb;
            // bản chép nông của từng assembly (danh sách lớn dùng chung, không ai sửa): AutoWarm mã hóa JSON trên luồng nền được.
            // Giờ ghi DLL hỏi lại mỗi lần (rẻ): cùng domain mà Unity đã ghi DLL mới (biên dịch xong, chưa kịp nạp lại)
            var list = new List<Dictionary<string, object>>();
            var srcList = Assemblies(root, out var refTable, out var compactAssemblies);
            var source = compact ? compactAssemblies : srcList;
            foreach (var cached in source)
            {
                var d = new Dictionary<string, object>(cached);
                var output = (string)d["output"];
                if (File.Exists(output)) d["stamp"] = Stamp(output);
                d["loaded"] = FindLoaded((string)d["name"]) != null;
                list.Add(d);
            }
            var res = new Dictionary<string, object>
            {
                ["ok"] = true,
                ["project"] = root.Replace('\\', '/'),
                ["unity"] = Application.unityVersion,
                ["domain"] = CompileWatch.Domain,
                ["codeOptimization"] = CompilationPipeline.codeOptimization.ToString(),
                ["supported"] = ActiveBackend.IsSupported(out var why),
                ["unsupportedReason"] = why,
                ["applied"] = applied,
                ["sgHotReload"] = SgHotReload,
                ["inlineCheck"] = true,   // áp được hàm có checkInline (đọc bit inline_info, xem ApplyOne)
                ["hotFields"] = true,     // có HotFields: tools/hotpatch được vá thay đổi thêm field
                ["newTypes"] = true,      // nạp được assembly kiểu mới (NewTypes.cs): file .cs mới chạy không cần biên dịch đủ
                ["hotRef"] = true,        // có HotRef: tools/hotpatch vá thẳng hàm lambda gốc (biến bắt giữ trong closure cũ, Lambdas.cs)
                ["crossAsm"] = true,      // nạp mọi bản vá + AssemblyResolve trước khi JIT: bản vá assembly B gọi được hàm mới ở bản vá assembly A
                ["coroutineMessages"] = true, // NewMessages hỗ trợ IEnumerator Start() và OnDrawGizmos / OnDrawGizmosSelected
                ["swapAbi"] = true,       // Detour hỗ trợ trampoline đổi rcx <-> rdx cho hàm struct trả về struct > 8 byte
                ["assemblies"] = list,
            };
            if (compact && refTable != null) res["refTable"] = refTable;
            return res;
        }

        // Danh sách assembly (nguồn, tham chiếu, define...) chỉ đổi khi Unity biên dịch: nhớ theo domain + số lần biên dịch đã bắt đầu /
        // xong (biên dịch hỏng không nạp lại domain mà danh sách file / cấu hình có thể đã đổi). Game lớn (Rap: 108 assembly, 33 650 tham
        // chiếu, 6 646 file) mất ~0,8 s trên luồng chính mà mỗi lần nạp domain có tới 3 lượt hỏi: AutoWarm, client chụp mốc, eval đầu.
        static List<Dictionary<string, object>> assemblies;
        static List<Dictionary<string, object>> compactAssembliesCache;
        static List<string> refTableCache;
        static string assembliesKey;

        static List<Dictionary<string, object>> Assemblies(string root, out List<string> refTable, out List<Dictionary<string, object>> compactList)
        {
            string key = CompileWatch.Domain + "|" + CompileWatch.Started + "|" + CompileWatch.Finished + "|" + root;
            if (assemblies != null && assembliesKey == key)
            {
                refTable = refTableCache;
                compactList = compactAssembliesCache;
                return assemblies;
            }
            // tham chiếu lặp lại giữa các assembly rất nhiều: chuẩn hóa mỗi đường dẫn một lần (~550 ms -> vài chục ms ở Rap). Đường dẫn
            // gọn sẵn (ổ đĩa + "/", hoặc "Assets/...", không có "./", "//", đoạn kết thúc bằng dấu chấm / cách) thì ghép thẳng, khỏi
            // Path.GetFullPath (~15 µs mỗi cái, ~7 000 file nguồn + tham chiếu ở game lớn). "Packages/..." thì KHÔNG: là đường dẫn ảo, chỉ
            // Path.GetFullPath của Editor đổi được sang chỗ thật (Library/PackageCache/tên@phiên bản/...)
            var full = new Dictionary<string, string>(StringComparer.Ordinal);
            string rootSlash = root.Replace('\\', '/').TrimEnd('/') + "/";
            string Full(string p)
            {
                if (full.TryGetValue(p, out var f)) return f;
                var q = p.Replace('\\', '/');
                bool tidy = q.Length > 0 && q.IndexOf("./", StringComparison.Ordinal) < 0 && q.IndexOf("//", StringComparison.Ordinal) < 0 &&
                            q.IndexOf(" /", StringComparison.Ordinal) < 0 && !q.EndsWith(".") && !q.EndsWith(" ") && !q.EndsWith("/");
                bool drive = q.Length >= 3 && char.IsLetter(q[0]) && q[1] == ':' && q[2] == '/';
                if (tidy && drive && q.IndexOf(':', 2) < 0 && q.IndexOf("/Packages/", StringComparison.OrdinalIgnoreCase) < 0) f = q;
                else if (tidy && q.StartsWith("Assets/", StringComparison.Ordinal) && q.IndexOf(':') < 0) f = rootSlash + q;
                else f = Path.GetFullPath(Path.IsPathRooted(p) ? p : Path.Combine(root, p)).Replace('\\', '/');
                return full[p] = f;
            }
            var list = new List<Dictionary<string, object>>();
            PropertyInfo pLang = null, pArgs = null, pRsp = null, pAn = null;
            bool propsInit = false;
            foreach (var asm in CompilationPipeline.GetAssemblies(AssembliesType.Editor))
            {
                var o = asm.compilerOptions;
                if (!propsInit && o != null)
                {
                    var ot = o.GetType();
                    pLang = ot.GetProperty("LanguageVersion");
                    pArgs = ot.GetProperty("AdditionalCompilerArguments");
                    pRsp = ot.GetProperty("ResponseFiles");
                    pAn = ot.GetProperty("RoslynAnalyzerDllPaths");
                    propsInit = true;
                }
                var d = new Dictionary<string, object>
                {
                    ["name"] = asm.name,
                    ["output"] = Full(asm.outputPath),
                    ["sources"] = asm.sourceFiles.Select(Full).ToList(),
                    ["defines"] = asm.defines.ToList(),
                    ["references"] = asm.allReferences.Select(Full).ToList(),
                    ["unsafe"] = o.AllowUnsafeCode,
                };
                d["langVersion"] = pLang?.GetValue(o) ?? "9.0";
                if (pArgs?.GetValue(o) is string[] extra) d["args"] = extra.ToList();
                if (pRsp?.GetValue(o) is string[] rsp) d["responseFiles"] = rsp.Select(Full).ToList();
                if (pAn?.GetValue(o) is string[] analyzers) d["analyzers"] = analyzers.Select(Full).ToList();
                var asmdef = CompilationPipeline.GetAssemblyDefinitionFilePathFromAssemblyName(asm.name);
                if (!string.IsNullOrEmpty(asmdef)) d["asmDef"] = Full(asmdef);
                list.Add(d);
            }
            // Khi bridge cài dạng DLL biên dịch sẵn (Assets/UnityLab/Editor/UnityLab.Editor.dll), CompilationPipeline.GetAssemblies không liệt kê
            // nó: thêm mục tổng hợp để daemon tìm thấy BridgeAssembly (HotFields, HotRef, Trace) và để eval có khuôn tham chiếu ngay cả ở project trống.
            if (list.All(x => (string)x["name"] != "UnityLab.Editor"))
            {
                string selfLoc = null;
                try { selfLoc = typeof(HotPatch).Assembly.Location; } catch (Exception ex) { LabDebug.Swallow("HotPatch.Assemblies.SelfLoc", ex); }
                if (!string.IsNullOrEmpty(selfLoc) && File.Exists(selfLoc))
                {
                    var refs = new List<string>();
                    var seenRefs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var loaded in AppDomain.CurrentDomain.GetAssemblies())
                    {
                        if (loaded.IsDynamic) continue;
                        string loc;
                        try { loc = loaded.Location; } catch (Exception ex) { LabDebug.Swallow("HotPatch.Assemblies.Loc", ex); continue; }
                        if (string.IsNullOrEmpty(loc) || !File.Exists(loc)) continue;
                        string an = loaded.GetName().Name ?? "";
                        if (an == "UnityLab.Editor") continue;
                        if (an == "netstandard" || an == "mscorlib" || an.StartsWith("System", StringComparison.Ordinal) ||
                            an.StartsWith("UnityEngine", StringComparison.Ordinal) || an.StartsWith("UnityEditor", StringComparison.Ordinal) ||
                            an.StartsWith("Unity.", StringComparison.Ordinal) || an == "UnityLab.Runtime")
                        {
                            string fp = Full(loc);
                            if (seenRefs.Add(fp)) refs.Add(fp);
                        }
                    }
                    list.Add(new Dictionary<string, object>
                    {
                        ["name"] = "UnityLab.Editor",
                        ["output"] = Full(selfLoc),
                        ["sources"] = new List<string>(),
                        ["defines"] = new List<string> { "UNITY_EDITOR" },
                        ["references"] = refs,
                        ["unsafe"] = false,
                        ["langVersion"] = "9.0",
                    });
                }
            }
            // Dựng bảng refTable chống lặp (compact hotctx: 33k chuỗi lặp -> ~430 chuỗi + mảng chỉ số nguyên)
            var rt = new List<string>();
            var rtIdx = new Dictionary<string, int>(StringComparer.Ordinal);
            var compact = new List<Dictionary<string, object>>(list.Count);
            foreach (var item in list)
            {
                var c = new Dictionary<string, object>(item);
                if (c.TryGetValue("references", out var rv) && rv is List<string> rlist)
                {
                    var idxs = new List<int>(rlist.Count);
                    foreach (var r in rlist)
                    {
                        if (!rtIdx.TryGetValue(r, out int idx)) { idx = rt.Count; rtIdx[r] = idx; rt.Add(r); }
                        idxs.Add(idx);
                    }
                    c.Remove("references");
                    c["refIdx"] = idxs;
                }
                compact.Add(c);
            }
            assemblies = list;
            refTableCache = rt;
            compactAssembliesCache = compact;
            assembliesKey = key;
            refTable = rt;
            compactList = compact;
            return list;
        }

        // game có gói Hot Reload của Singularity Group: tools/hotpatch nhường gói đó vá
        internal static bool SgHotReload => Directory.Exists("Packages/com.singularitygroup.hotreload");

        internal static bool IsSupported(out string why) => ActiveBackend.IsSupported(out why);

        // hàm đang vá trong domain này, cho cửa sổ trạng thái: "Kiểu.Hàm  (assembly)"
        internal static List<string> ActiveMethods() =>
            Active.SelectMany(kv => kv.Value.Values.Select(m => $"{m.DeclaringType?.Name}.{m.Name}  ({kv.Key})")).OrderBy(s => s, StringComparer.Ordinal).ToList();

        // giờ ghi DLL: cùng stamp = Unity chưa biên dịch lại assembly đó
        internal static string Stamp(string path) => File.GetLastWriteTimeUtc(path).Ticks.ToString();

        static bool Supported(out string why)
        {
            why = null;
            if (IntPtr.Size != 8 || RuntimeInformation.ProcessArchitecture != Architecture.X64) why = "x64 process only (found " + RuntimeInformation.ProcessArchitecture + ")";
            else if (Application.platform != RuntimePlatform.WindowsEditor) why = "Windows Editor only";
            else if (Type.GetType("Mono.Runtime") == null) why = "Mono only";
            else if (!Visibility.Ready) why = "could not locate Mono's skip_visibility bit: " + Visibility.Error;
            return why == null;
        }

        // ---------- áp bản vá ----------

        // patches là TRẠNG THÁI ĐẦY ĐỦ: mọi hàm khác bản gốc của mọi assembly. Hàm từng vá mà không còn trong danh sách
        // (người dùng sửa về như cũ) được khôi phục mã gốc; assembly không có mặt thì khôi phục hết.
        public static Dictionary<string, object> Apply(Dictionary<string, object> a)
        {
            if (!ActiveBackend.IsSupported(out var why)) return Commands.Err("hot reload does not work here: " + why);
            var sw = System.Diagnostics.Stopwatch.StartNew();
            // Thứ tự bản vá: hai lệnh compile chạy cùng lúc (hai phiên AI, MCP + CLI) thì bản vá tính SAU có thể tới Unity TRƯỚC; áp bản tới sau
            // là chạy lại code cũ. tools/hotpatch đánh số tăng dần mỗi bản vá (cùng daemon): bản cũ hơn bản đã áp thì bỏ, báo stale. Bản vá
            // tính sau đọc file sau, nên đã gồm mọi thay đổi bản cũ có.
            string pendingDaemon = null;
            long pendingSeq = 0;
            bool hasSeq = false;
            if (a.TryGetValue("daemon", out var dv) && dv is string daemon && a.TryGetValue("seq", out var sv) && sv != null)
            {
                long seq = Convert.ToInt64(sv);
                if (SessionState.GetString(SeqKey + "Daemon", "") == daemon && long.TryParse(SessionState.GetString(SeqKey + "Seq", ""), out var last) && seq < last)
                    return new Dictionary<string, object>
                    {
                        ["ok"] = true, ["stale"] = true, ["ms"] = sw.ElapsedMilliseconds, ["methods"] = new List<object>(), ["warnings"] = new List<object>(),
                        ["applied"] = applied, ["restored"] = 0, ["message"] = $"dropped patch #{seq}: patch #{last} (computed later) is already applied",
                    };
                pendingDaemon = daemon;
                pendingSeq = seq;
                hasSeq = true;
            }
            bool ephemeral = a.TryGetValue("ephemeral", out var epv) && epv is bool ep && ep;
            // Lab (tools/lab.mjs): nhiều phiên AI dùng chung Editor này, mỗi phiên gửi trạng thái đầy đủ của mình khi tới lượt. Đổi phiên: field
            // thêm lúc vá (HotFields) của phiên trước bỏ đi, kiểu mới tìm theo tên thì chỉ tìm trong kiểu mới của phiên này.
            // Lưu ý: bản vá tạm (/trace, ephemeral: true) không được đụng tới session/HotFields của người dùng!
            string session = a.TryGetValue("session", out var sessv) ? sessv as string ?? "" : "";
            if (!ephemeral && session != activeSession)
            {
                if (activeSession != null) HotFields.Reset();
                NewTypes.ActiveTag = session == "" ? "" : session + "_";
                activeSession = session;
            }
            var newTypes = NewTypes.Load(a); // assembly kiểu mới trước: hàm thay thế trong bản vá tham chiếu tới nó
            var patches = (a.TryGetValue("patches", out var pv) ? pv as List<object> : null) ?? new List<object>();
            var results = new List<object>();
            var warnings = new List<object>();
            if (a.TryGetValue("burstBypass", out var bbv) && bbv is bool bbb)
                SetBurstBypass(bbb, warnings);
            var keep = new HashSet<string>(patches.Cast<Dictionary<string, object>>().Select(p => (string)p["assembly"]));
            // chặn inline mọi hàm sắp vá của MỌI assembly trước khi JIT bất kỳ hàm thay thế nào (hàm thay thế của assembly A có thể gọi
            // hàm ngắn đang vá của assembly B)
            var targets = Targets(patches);
            foreach (var t in targets) EnsureNoInline(t.target);
            // Release: hàm đã bị JIT chép vào chỗ gọi -> không áp gì cả. Áp một phần rồi biên dịch đủ bị hoãn (đang Play) thì code cũ
            // và mới chạy lẫn lộn; không áp gì thì code vẫn nhất quán (bản trước) tới lần biên dịch đủ
            var inlined = new List<object>();
            bool allInlinedCanRetry = InlineInfo.Ready;
            if (Type.GetType("Mono.Runtime") != null)
            {
                foreach (var t in targets.Where(t => t.checkInline != null))
                {
                    bool wasInlined = InlineInfo.Ready && InlineInfo.Was(t.target);
                    string bad = !InlineInfo.Ready ? "could not check whether the JIT inlined this method into callers (" + InlineInfo.Error + ")"
                        : wasInlined ? "the JIT inlined this method into callers (Editor in Release mode)" : null;
                    if (bad != null)
                    {
                        var entry = new Dictionary<string, object> { ["name"] = t.name, ["ok"] = false, ["inlined"] = true, ["error"] = bad + ": needs a full compile" };
                        if (wasInlined && !string.IsNullOrEmpty(t.assembly) && t.token != 0)
                        {
                            entry["assembly"] = t.assembly;
                            entry["token"] = t.token;
                        }
                        else allInlinedCanRetry = false;
                        inlined.Add(entry);
                    }
                }
            }
            if (inlined.Count > 0)
                return new Dictionary<string, object>
                {
                    ["ok"] = false, ["ms"] = sw.ElapsedMilliseconds, ["methods"] = inlined, ["warnings"] = warnings, ["applied"] = applied, ["restored"] = 0,
                    ["codeOptimization"] = CompilationPipeline.codeOptimization.ToString(),
                    ["inlinedCanRetry"] = allInlinedCanRetry,
                };
            // lúc Play: OnEnable / OnDisable đổi -> tắt component đang bật bằng code CŨ trước khi vá, bật lại bằng code MỚI sau (HotLifecycle.cs)
            // bản vá tạm (/trace) không chạm lifecycle để tránh bật/tắt object và kích OnHotReload ngoài ý muốn
            HotLifecycle.Plan life = null;
            if (!ephemeral)
            {
                try { life = HotLifecycle.Before(a, patches, Active, FindLoaded, Key); }
                catch (Exception e) { warnings.Add("hot reload lifecycle check failed: " + e.Message); }
            }
            int restored = 0;
            List<object> lifecycle = null;
            bool applySucceeded = false;
            try
            {
                // 1) kiểm chứng Stamp & nạp toàn bộ assembly bản vá TRƯỚC khi gỡ bất kỳ detour nào (đảm bảo atomic khi đa assembly có 1 cái đổi stamp)
                var loadedPatches = new List<(Dictionary<string, object> p, Assembly patchAsm, List<object> methods)>();
                foreach (Dictionary<string, object> p in patches)
                {
                    var methods = (List<object>)p["methods"];
                    loadedPatches.Add((p, LoadPatch((string)p["assembly"], (string)p["stamp"], p, (string)p["id"]), methods));
                }
                // 2) mọi bản vá đã hợp lệ và nạp xong -> gỡ các assembly / hàm không còn trong bản vá rồi mới Redirect
                foreach (var asmName in Active.Keys.Where(k => !keep.Contains(k)).ToList())
                {
                    restored += RestoreAll(asmName, null);
                    Active.Remove(asmName);
                    HotInspector.Clear(asmName);
                    if (!ephemeral) Unsave(asmName);
                }
                foreach (var item in loadedPatches)
                {
                    restored += RestoreAll((string)item.p["assembly"], new HashSet<string>(item.methods.Cast<Dictionary<string, object>>().Select(Key)));
                    results.AddRange(Redirect((string)item.p["assembly"], item.patchAsm, item.methods));
                }
                applySucceeded = results.All(r => (bool)((Dictionary<string, object>)r)["ok"]);
                if (!ephemeral && applySucceeded)
                {
                    foreach (var item in loadedPatches) Save(item.p);
                    if (a.TryGetValue("newTypes", out var ntv) && ntv is List<object> ntList && ntList.Count > 0)
                    {
                        var ntStamps = new Dictionary<string, object>();
                        foreach (Dictionary<string, object> nt in ntList)
                        {
                            if (nt.TryGetValue("assembly", out var anv) && anv is string an && !ntStamps.ContainsKey(an))
                            {
                                var loadedAsm = FindLoaded(an);
                                if (loadedAsm != null && !string.IsNullOrEmpty(loadedAsm.Location) && File.Exists(loadedAsm.Location))
                                    ntStamps[an] = Stamp(loadedAsm.Location);
                            }
                        }
                        QueueSave("_newtypes", new Dictionary<string, object> { ["newTypes"] = ntList, ["stamps"] = ntStamps });
                    }
                    else Unsave("_newtypes");
                }
                if (applySucceeded && hasSeq && !ephemeral)
                {
                    SessionState.SetString(SeqKey + "Daemon", pendingDaemon);
                    SessionState.SetString(SeqKey + "Seq", pendingSeq.ToString());
                }
            }
            finally
            {
                if (life != null)
                {
                    try { lifecycle = HotLifecycle.After(life, warnings, applySucceeded); }
                    catch (Exception e) { warnings.Add("hot reload lifecycle update failed: " + e.Message); }
                }
            }
            bool ok = applySucceeded;
            return new Dictionary<string, object>
            {
                ["ok"] = ok, ["ms"] = sw.ElapsedMilliseconds, ["methods"] = results, ["warnings"] = warnings, ["applied"] = applied,
                ["restored"] = restored, ["codeOptimization"] = CompilationPipeline.codeOptimization.ToString(), ["newTypes"] = newTypes,
                ["lifecycle"] = lifecycle ?? new List<object>(),
            };
        }

        // hàm đích của mọi bản vá (giải token được thì lấy, lỗi để ApplyOne báo)
        static List<(MethodBase target, string assembly, int token, string name, string checkInline)> Targets(List<object> patches)
        {
            var list = new List<(MethodBase, string, int, string, string)>();
            foreach (Dictionary<string, object> p in patches)
            {
                string asmName = (string)p["assembly"];
                var asm = FindLoaded(asmName);
                if (asm == null) continue;
                foreach (Dictionary<string, object> m in (List<object>)p["methods"])
                {
                    try
                    {
                        int tok = Convert.ToInt32(m["token"]);
                        var target = Closed(asm.ManifestModule.ResolveMethod(tok), m);
                        list.Add((target, asmName, tok, (string)m["name"], m.TryGetValue("checkInline", out var ci) ? ci as string : null));
                    }
                    catch (Exception ex) { LabDebug.Swallow("HotPatch.Targets.ResolveMethod", ex); }
                }
            }
            return list;
        }

        // hàm của class generic (tools/hotpatch Holder.GenericMethod): token trỏ hàm của kiểu MỞ; "typeArgs" là một bản đóng có thật (mọi
        // tham số kiểu là kiểu tham chiếu) -> lấy hàm trên bản đóng đó: mã máy của nó là mã DÙNG CHUNG của mọi bản kiểu tham chiếu, vá một lần
        static MethodBase Closed(MethodBase target, Dictionary<string, object> m)
        {
            if (!m.TryGetValue("typeArgs", out var ta) || !(ta is List<object> list) || list.Count == 0) return target;
            var args = list.Select(x => Type.GetType((string)x, true)).ToArray();
            var closed = target.DeclaringType.MakeGenericType(args);
            return MethodBase.GetMethodFromHandle(target.MethodHandle, closed.TypeHandle);
        }

        // hàm đang vá trong domain này: assembly -> khóa (token, thêm kiểu đóng với hàm của class generic: một hàm có thể vá ở vài bản
        // đóng, mỗi bản kiểu giá trị một mã máy) -> hàm gốc
        static readonly Dictionary<string, Dictionary<string, MethodBase>> Active = new Dictionary<string, Dictionary<string, MethodBase>>();

        static string Key(Dictionary<string, object> m) =>
            Convert.ToInt32(m["token"]).ToString(System.Globalization.CultureInfo.InvariantCulture)
            + (m.TryGetValue("typeArgs", out var ta) && ta is List<object> l && l.Count > 0 ? "|" + string.Join(";", l) : "");

        // khôi phục mã gốc các hàm đã vá của assembly, trừ những khóa trong keep
        static int RestoreAll(string asmName, HashSet<string> keep)
        {
            if (!Active.TryGetValue(asmName, out var map)) return 0;
            int n = 0;
            foreach (var kv in map.Where(kv => keep == null || !keep.Contains(kv.Key)).ToList())
            {
                if (ActiveBackend.Restore(kv.Value)) n++;
                map.Remove(kv.Key);
                applied--;
            }
            return n;
        }

        // phiên lab đang có bản vá trong Editor (null: chưa ai gửi, "": không phải lab)
        static string activeSession;

        // Assembly bản vá đã nạp, theo id + nội dung: Mono không gỡ assembly, mà lab đổi qua lại giữa các phiên gửi lại đúng bản vá cũ -> dùng
        // lại thay vì nạp thêm một bản mỗi lần (bộ nhớ Editor phình dần). Khóa có nội dung: daemon mở lại đánh số id từ đầu.
        static readonly Dictionary<string, Assembly> LoadedPatches = new Dictionary<string, Assembly>();
        // Mono không tự tìm assembly nạp từ byte[] theo tên: giữ bảng tra cho AssemblyResolve khi bản vá assembly B gọi hàm mới trong bản vá assembly A
        static readonly Dictionary<string, Assembly> PatchByAsmName = new Dictionary<string, Assembly>(StringComparer.OrdinalIgnoreCase);
        static readonly object PatchByAsmLock = new object();

        static Assembly ResolvePatch(object sender, ResolveEventArgs args)
        {
            try
            {
                var simple = new AssemblyName(args.Name).Name;
                if (simple != null)
                {
                    lock (PatchByAsmLock)
                        if (PatchByAsmName.TryGetValue(simple, out var a)) return a;
                }
            }
            catch (Exception ex) { LabDebug.Swallow("HotPatch.ResolvePatch", ex); }
            return null;
        }

        static readonly HashSet<MethodBase> NoInlined = new HashSet<MethodBase>();
        static void EnsureNoInline(MethodBase m)
        {
            if (m != null && NoInlined.Add(m)) ActiveBackend.NoInline(m);
        }

        static Assembly LoadPatch(string assemblyName, string stamp, Dictionary<string, object> p, string id)
        {
            var original = FindLoaded(assemblyName) ?? throw new Exception("assembly not loaded: " + assemblyName);
            if (Stamp(original.Location) != stamp)
                throw new Exception(assemblyName + ".dll changed since the patch was compiled (Unity just recompiled?): recompile the patch");
            byte[] preDll = p.TryGetValue("__dllBytes", out var dv) ? dv as byte[] : null;
            byte[] prePdb = p.TryGetValue("__pdbBytes", out var pbv) ? pbv as byte[] : null;
            string preHash = p.TryGetValue("__dllHash", out var hv) ? hv as string : null;
            string b64 = preDll == null ? (string)p["dll"] : null;
            string cacheKey = preDll != null
                ? id + ":" + preDll.Length + ":" + (preHash ?? AtomicFile.StableHash(Convert.ToBase64String(preDll)))
                : id + ":" + b64.Length + ":" + AtomicFile.StableHash(b64); // băm 32-bit trùng thì dùng nhầm bản vá cũ
            var fields = p.TryGetValue("fields", out var fv) ? fv as List<object> : null; // field mới serialize: Inspector, chép khi Instantiate
            if (LoadedPatches.TryGetValue(cacheKey, out var patchAsm))
            {
                lock (PatchByAsmLock) PatchByAsmName[patchAsm.GetName().Name] = patchAsm;
                HotInspector.Register(assemblyName, patchAsm, fields);
                return patchAsm;
            }
            byte[] dll = preDll ?? Convert.FromBase64String(b64);
            byte[] pdb = preDll != null ? prePdb : (p.TryGetValue("pdb", out var pb) && pb is string ps && ps != "" ? Convert.FromBase64String(ps) : null);
            patchAsm = pdb != null ? Assembly.Load(dll, pdb) : Assembly.Load(dll);
            // bỏ kiểm tra quyền truy cập cho MỌI hàm trong bản vá (hàm thay thế, lambda, state machine async/iterator) TRƯỚC khi đăng ký vào bảng tra / JIT
            foreach (var t in patchAsm.GetTypes())
                foreach (var m in t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly).Cast<MethodBase>()
                             .Concat(t.GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly)))
                    // cả hàm generic / hàm của kiểu generic (thân generic của hàm class generic, hàm cục bộ, closure): Mono chép struct
                    // _MonoMethod của bản định nghĩa khi dựng bản đóng (MakeGenericMethod), nên bit đặt ở đây đi theo
                    if (!m.IsAbstract)
                    {
                        if (!m.ContainsGenericParameters) ActiveBackend.SkipVisibility(m);
                        else try { ActiveBackend.SkipVisibility(m); } catch (Exception ex) { LabDebug.Swallow("HotPatch.LoadPatch.SkipVis", ex); }
                    }
            LoadedPatches[cacheKey] = patchAsm;
            lock (PatchByAsmLock) PatchByAsmName[patchAsm.GetName().Name] = patchAsm;
            HotInspector.Register(assemblyName, patchAsm, fields);
            return patchAsm;
        }

        // ghi lệnh nhảy từ các hàm gốc của assemblyName sang hàm thay thế trong patchAsm (đã nạp, đã bỏ kiểm quyền truy cập)
        static List<object> Redirect(string assemblyName, Assembly patchAsm, List<object> methods)
        {
            var original = FindLoaded(assemblyName) ?? throw new Exception("assembly not loaded: " + assemblyName);
            var res = new List<object>();
            var module = original.ManifestModule;
            var todo = new List<(Dictionary<string, object> r, string key, MethodBase target, MethodBase repl, string checkInline, bool swapAbi)>();
            string Msg(Exception e) => (e is TargetInvocationException && e.InnerException != null ? e.InnerException : e).Message;
            foreach (Dictionary<string, object> m in methods)
            {
                var r = new Dictionary<string, object> { ["name"] = m["name"], ["ok"] = false };
                res.Add(r);
                try
                {
                    int token = Convert.ToInt32(m["token"]);
                    var target = Closed(module.ResolveMethod(token), m);
                    string expect = (string)m["name"];
                    if (!expect.EndsWith("::" + target.Name)) throw new Exception($"token {token:X8} is {target.DeclaringType}.{target.Name}, does not match {expect}");
                    var holder = patchAsm.GetType((string)m["holder"], true);
                    var repl = holder.GetMethod((string)m["patch"], BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)
                               ?? throw new Exception("patch is missing " + m["holder"] + "." + m["patch"]);
                    bool swapAbi = m.TryGetValue("swapAbi", out var sav) && sav is bool sab && sab;
                    todo.Add((r, Key(m), target, repl, m.TryGetValue("checkInline", out var ci) ? ci as string : null, swapAbi));
                }
                catch (Exception e) { r["error"] = Msg(e); }
            }
            // 1) chặn inline MỌI hàm sắp vá trước khi JIT bất kỳ hàm thay thế nào: hàm thay thế của A gọi B (cũng đang vá, ngắn) thì
            //    JIT không chép thân CŨ của B vào (Release)
            foreach (var t in todo) EnsureNoInline(t.target);
            // 2) Release, hàm ngắn có chỗ gọi: bit inline_info của Mono bật = đã từng bị chép vào chỗ gọi nào đó -> vá không có hiệu lực ở đó
            foreach (var t in todo.Where(t => t.checkInline != null).ToList())
            {
                string why = !InlineInfo.Ready ? "could not check whether the JIT inlined this method into callers (" + InlineInfo.Error + ")"
                    : InlineInfo.Was(t.target) ? "the JIT inlined this method into callers (Editor in Release mode)" : null;
                if (why == null) continue;
                t.r["error"] = why + ": needs a full compile";
                t.r["inlined"] = true;
                todo.Remove(t);
            }
            // 3) ghi lệnh nhảy. Ghi nhật ký trước: Editor crash giữa chừng thì lần mở sau biết hàm nào và không áp lại bản vá đã lưu
            Journal.Begin(assemblyName + ": " + string.Join(", ", todo.Select(t => (string)t.r["name"])));
            foreach (var t in todo)
            {
                try
                {
                    ActiveBackend.Redirect(t.target, t.repl, t.swapAbi);
                    if (!Active.TryGetValue(assemblyName, out var map)) Active[assemblyName] = map = new Dictionary<string, MethodBase>();
                    if (!map.ContainsKey(t.key)) applied++;
                    map[t.key] = t.target;
                    t.r["ok"] = true;
                    t.r["atomic"] = Detour.LastAtomic;
                }
                catch (Exception e)
                {
                    t.r["error"] = Msg(e);
                    if (e.Message != null && e.Message.IndexOf("needs a full compile", StringComparison.OrdinalIgnoreCase) >= 0)
                        t.r["needsFullCompile"] = true;
                }
            }
            Journal.End();
            return res;
        }

        // Bật/tắt tạm BurstCompiler.Options.EnableBurstCompilation qua reflection khi người dùng chọn burstFallback: true
        const string BurstBypassActiveKey = "UnityLab.HotPatch.BurstBypassActive";
        const string BurstPrevEnabledKey = "UnityLab.HotPatch.BurstPrevEnabled";

        static void SetBurstBypass(bool enableBypass, List<object> warnings)
        {
            try
            {
                var burstType = AppDomain.CurrentDomain.GetAssemblies()
                    .Select(asm => asm.GetType("Unity.Burst.BurstCompiler", false))
                    .FirstOrDefault(t => t != null);
                if (burstType == null) return;
                var optsProp = burstType.GetProperty("Options", BindingFlags.Public | BindingFlags.Static);
                var opts = optsProp?.GetValue(null);
                var enableProp = opts?.GetType().GetProperty("EnableBurstCompilation", BindingFlags.Public | BindingFlags.Instance);
                if (enableProp == null || !enableProp.CanWrite) return;
                bool active = SessionState.GetBool(BurstBypassActiveKey, false);
                if (enableBypass && !active)
                {
                    bool prev = (bool)enableProp.GetValue(opts);
                    SessionState.SetBool(BurstPrevEnabledKey, prev);
                    if (prev)
                    {
                        enableProp.SetValue(opts, false);
                        SessionState.SetBool(BurstBypassActiveKey, true);
                        warnings?.Add("Burst bypass active: temporarily disabled BurstCompiler.Options.EnableBurstCompilation so managed hot-patched jobs run live until full compile");
                    }
                }
                else if (!enableBypass && active)
                {
                    bool prev = SessionState.GetBool(BurstPrevEnabledKey, true);
                    enableProp.SetValue(opts, prev);
                    SessionState.SetBool(BurstBypassActiveKey, false);
                }
            }
            catch (Exception ex) { LabDebug.Swallow("HotPatch.SetBurstBypass", ex); }
        }

        // Nhật ký áp bản vá: còn nội dung lúc mở Unity = phiên trước crash giữa lúc ghi lệnh nhảy.
        // Giữ FileStream mở xuyên suốt domain (ghi đè offset 0 + SetLength(0)) thay vì tạo/xóa file mỗi lần vá
        // để tránh chi phí quét file mới của Windows Defender ngay trên luồng chính Unity.
        static class Journal
        {
            static readonly string FilePath = Mppm.IsClone ? Path.Combine(Mppm.CloneDir, "hotpatch-journal.txt") : "Library/UnityLab/hotpatch-journal.txt";
            static FileStream stream;
            static bool hooked;

            static void EnsureHooked()
            {
                if (hooked) return;
                hooked = true;
                AssemblyReloadEvents.beforeAssemblyReload += Dispose;
                EditorApplication.quitting += Dispose;
            }

            static void Dispose()
            {
                var s = stream;
                stream = null;
                if (s != null)
                {
                    try { s.Dispose(); } catch (Exception ex) { LabDebug.Swallow("HotPatch.Journal.Dispose", ex); }
                }
            }

            static FileStream Open()
            {
                if (stream != null) return stream;
                EnsureHooked();
                string dir = Path.GetDirectoryName(FilePath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                stream = new FileStream(FilePath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read);
                return stream;
            }

            public static void Begin(string what)
            {
                try
                {
                    var s = Open();
                    var bytes = Encoding.UTF8.GetBytes(DateTime.Now.ToString("s") + " " + what);
                    s.Seek(0, SeekOrigin.Begin);
                    s.Write(bytes, 0, bytes.Length);
                    s.SetLength(bytes.Length);
                    s.Flush(false);
                }
                catch (Exception ex) { LabDebug.Swallow("HotPatch.Journal.Begin", ex); }
            }
            public static void End()
            {
                try
                {
                    if (stream != null)
                    {
                        stream.Seek(0, SeekOrigin.Begin);
                        stream.SetLength(0);
                        stream.Flush(false);
                    }
                    else if (System.IO.File.Exists(FilePath))
                    {
                        System.IO.File.Delete(FilePath);
                    }
                }
                catch (Exception ex) { LabDebug.Swallow("HotPatch.Journal.End", ex); }
            }
            public static string Leftover()
            {
                try
                {
                    if (!System.IO.File.Exists(FilePath)) return null;
                    string s = System.IO.File.ReadAllText(FilePath).Trim();
                    return s.Length > 0 ? s : null;
                }
                catch (Exception ex) { LabDebug.Swallow("HotPatch.Journal.Leftover", ex); return null; }
            }
        }

        // assembly của game (Library/ScriptAssemblies) không đổi trong một domain: lập chỉ mục một lượt duy nhất mỗi domain, khỏi quét O(A*L)
        static Dictionary<string, Assembly> loadedByName;

        static Assembly FindLoaded(string name)
        {
            if (loadedByName == null)
            {
                var map = new Dictionary<string, Assembly>(StringComparer.Ordinal);
                try { if (!string.IsNullOrEmpty(typeof(HotPatch).Assembly.Location)) map["UnityLab.Editor"] = typeof(HotPatch).Assembly; }
                catch (Exception ex) { LabDebug.Swallow("HotPatch.FindLoaded.Self", ex); }
                string scriptDir = Path.GetFullPath("Library/ScriptAssemblies").Replace('\\', '/');
                string mainDir = Mppm.IsClone ? Path.GetFullPath(Path.Combine(Mppm.MainProject, "Library", "ScriptAssemblies")).Replace('\\', '/') : scriptDir;
                foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
                {
                    if (asm.IsDynamic) continue;
                    string loc;
                    try { loc = asm.Location; } catch (Exception ex) { LabDebug.Swallow("HotPatch.FindLoaded.Loc", ex); continue; }
                    if (string.IsNullOrEmpty(loc)) continue;
                    loc = Path.GetFullPath(loc).Replace('\\', '/');
                    if (loc.StartsWith(scriptDir, StringComparison.OrdinalIgnoreCase) || loc.StartsWith(mainDir, StringComparison.OrdinalIgnoreCase))
                    {
                        string an = asm.GetName().Name;
                        if (!string.IsNullOrEmpty(an)) map[an] = asm;
                    }
                }
                loadedByName = map;
            }
            return loadedByName.TryGetValue(name, out var known) ? known : null;
        }

        // ---------- lưu / áp lại sau domain reload ----------

        // mỗi assembly giữ đúng một bản vá mới nhất (trạng thái đầy đủ của assembly đó): .dll/.pdb nhị phân thô + .json metadata gọn
        static string SavePath(string asmName) => Path.Combine(Dir, asmName + ".json");
        static string SaveDllPath(string asmName) => Path.Combine(Dir, asmName + ".dll");
        static string SavePdbPath(string asmName) => Path.Combine(Dir, asmName + ".pdb");

        static string SafeBinName(string raw)
        {
            var sb = new StringBuilder(raw?.Length ?? 0);
            if (!string.IsNullOrEmpty(raw))
                foreach (char c in raw)
                    sb.Append(char.IsLetterOrDigit(c) || c == '_' || c == '-' || c == '.' ? c : '_');
            return sb.Length > 0 ? sb.ToString() : "nt";
        }

        static string BytesHashHex(byte[] data)
        {
            if (data == null || data.Length == 0) return "0";
            unchecked
            {
                ulong h = 14695981039346656037UL;
                for (int i = 0; i < data.Length; i++) { h ^= data[i]; h *= 1099511628211UL; }
                return h.ToString("x16");
            }
        }

        static void DeleteIfExists(string path)
        {
            try { if (File.Exists(path)) File.Delete(path); }
            catch (Exception ex) { LabDebug.Swallow("HotPatch.DeleteFile", ex); }
        }

        static void DeletePatchFiles(string asmName)
        {
            DeleteIfExists(SavePath(asmName));
            DeleteIfExists(SaveDllPath(asmName));
            DeleteIfExists(SavePdbPath(asmName));
            if (string.Equals(asmName, "_newtypes", StringComparison.OrdinalIgnoreCase) && Directory.Exists(Dir))
            {
                foreach (var f in Directory.GetFiles(Dir, "_nt_*.dll")) DeleteIfExists(f);
                foreach (var f in Directory.GetFiles(Dir, "_nt_*.pdb")) DeleteIfExists(f);
            }
        }

        // Ghi ở luồng nền: ghi .dll/.pdb nhị phân thô trước rồi ghi .json metadata gọn (không Base64) để Reapply sau domain reload nạp ngay không cần giải mã Base64.
        static readonly object saveLock = new object();
        static readonly Dictionary<string, Dictionary<string, object>> pendingSaves = new Dictionary<string, Dictionary<string, object>>(); // null: xóa
        static bool saving, flushHooked;

        static void Save(Dictionary<string, object> p) => QueueSave((string)p["assembly"], p);
        static void Unsave(string asmName) => QueueSave(asmName, null);

        static void QueueSave(string asmName, Dictionary<string, object> p)
        {
            if (Mppm.IsClone) return; // bản lưu là của Editor chính (nó cũng nhận cùng bản vá)
            if (!flushHooked)
            {
                flushHooked = true;
                AssemblyReloadEvents.beforeAssemblyReload += () => FlushSaves(5000);
                EditorApplication.quitting += () => FlushSaves(5000);
            }
            lock (saveLock)
            {
                pendingSaves[asmName] = p;
                if (saving) return;
                saving = true;
            }
            ThreadPool.QueueUserWorkItem(_ => DrainSaves());
        }

        static void DrainSaves()
        {
            while (true)
            {
                string asm;
                Dictionary<string, object> p;
                lock (saveLock)
                {
                    if (pendingSaves.Count == 0) { saving = false; Monitor.PulseAll(saveLock); return; }
                    asm = pendingSaves.Keys.First();
                    p = pendingSaves[asm];
                    pendingSaves.Remove(asm);
                }
                try
                {
                    if (p == null) DeletePatchFiles(asm);
                    else if (string.Equals(asm, "_newtypes", StringComparison.OrdinalIgnoreCase))
                    {
                        var keepNtFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        var metaList = new List<object>();
                        if (p.TryGetValue("newTypes", out var ntv) && ntv is List<object> ntList)
                        {
                            foreach (Dictionary<string, object> nt in ntList)
                            {
                                byte[] dllBytes = nt.TryGetValue("__dllBytes", out var dv) && dv is byte[] rd
                                    ? rd
                                    : (nt.TryGetValue("dll", out var dsv) && dsv is string ds && ds != "" ? Convert.FromBase64String(ds) : null);
                                byte[] pdbBytes = nt.TryGetValue("__pdbBytes", out var pbv) && pbv is byte[] rp
                                    ? rp
                                    : (nt.TryGetValue("pdb", out var psv) && psv is string ps && ps != "" ? Convert.FromBase64String(ps) : null);
                                if (dllBytes == null || dllBytes.Length == 0) continue;
                                string binName = "_nt_" + SafeBinName(nt.TryGetValue("name", out var nv) ? nv as string : "type");
                                string dllPath = Path.Combine(Dir, binName + ".dll");
                                string pdbPath = Path.Combine(Dir, binName + ".pdb");
                                AtomicFile.WriteAllBytes(dllPath, dllBytes);
                                keepNtFiles.Add(Path.GetFileName(dllPath));
                                bool hasPdb = pdbBytes != null && pdbBytes.Length > 0;
                                if (hasPdb)
                                {
                                    AtomicFile.WriteAllBytes(pdbPath, pdbBytes);
                                    keepNtFiles.Add(Path.GetFileName(pdbPath));
                                }
                                else DeleteIfExists(pdbPath);
                                var ntMeta = new Dictionary<string, object>();
                                foreach (var kv in nt)
                                    if (kv.Key != "dll" && kv.Key != "pdb" && kv.Key != "__dllBytes" && kv.Key != "__pdbBytes" && kv.Key != "__dllHash")
                                        ntMeta[kv.Key] = kv.Value;
                                ntMeta["bin"] = 1;
                                ntMeta["binFile"] = binName;
                                ntMeta["hasPdb"] = hasPdb;
                                ntMeta["dllHash"] = BytesHashHex(dllBytes);
                                metaList.Add(ntMeta);
                            }
                        }
                        if (Directory.Exists(Dir))
                        {
                            foreach (var f in Directory.GetFiles(Dir, "_nt_*.dll"))
                                if (!keepNtFiles.Contains(Path.GetFileName(f))) DeleteIfExists(f);
                            foreach (var f in Directory.GetFiles(Dir, "_nt_*.pdb"))
                                if (!keepNtFiles.Contains(Path.GetFileName(f))) DeleteIfExists(f);
                        }
                        var doc = new Dictionary<string, object> { ["newTypes"] = metaList, ["bin"] = 1 };
                        if (p.TryGetValue("stamps", out var stv)) doc["stamps"] = stv;
                        AtomicFile.WriteAllText(SavePath(asm), PsAssistant.UI.Editor.Json.Write(doc));
                    }
                    else
                    {
                        byte[] dllBytes = p.TryGetValue("__dllBytes", out var dv) && dv is byte[] rd
                            ? rd
                            : (p.TryGetValue("dll", out var dsv) && dsv is string ds && ds != "" ? Convert.FromBase64String(ds) : null);
                        byte[] pdbBytes = p.TryGetValue("__pdbBytes", out var pbv) && pbv is byte[] rp
                            ? rp
                            : (p.TryGetValue("pdb", out var psv) && psv is string ps && ps != "" ? Convert.FromBase64String(ps) : null);
                        if (dllBytes == null || dllBytes.Length == 0) continue;
                        AtomicFile.WriteAllBytes(SaveDllPath(asm), dllBytes);
                        bool hasPdb = pdbBytes != null && pdbBytes.Length > 0;
                        if (hasPdb) AtomicFile.WriteAllBytes(SavePdbPath(asm), pdbBytes);
                        else DeleteIfExists(SavePdbPath(asm));
                        var meta = new Dictionary<string, object>(p.Count);
                        foreach (var kv in p)
                            if (kv.Key != "dll" && kv.Key != "pdb" && kv.Key != "__dllBytes" && kv.Key != "__pdbBytes" && kv.Key != "__dllHash")
                                meta[kv.Key] = kv.Value;
                        meta["bin"] = 1;
                        meta["hasPdb"] = hasPdb;
                        meta["dllHash"] = (p.TryGetValue("__dllHash", out var hv) && hv is string hs && hs.Length > 0) ? hs : BytesHashHex(dllBytes);
                        AtomicFile.WriteAllText(SavePath(asm), PsAssistant.UI.Editor.Json.Write(meta)); // ghi .json cuối cùng sau khi .dll/.pdb đã an toàn trên đĩa
                    }
                }
                catch (Exception ex) { LabDebug.Swallow("HotPatch.DrainSaves", ex); /* lần nạp domain sau không áp lại được bản này: compile sau gửi lại trạng thái đầy đủ */ }
            }
        }

        // chờ ghi hết (trước khi gỡ domain / thoát Editor): Reapply của domain sau đọc đúng file
        internal static void FlushSaves(int ms)
        {
            var until = DateTime.UtcNow.AddMilliseconds(ms);
            lock (saveLock)
                while (saving && DateTime.UtcNow < until) Monitor.Wait(saveLock, 50);
        }

        static int PatchOrder(Dictionary<string, object> p)
        {
            if (!p.TryGetValue("id", out var v) || !(v is string id)) return 0;
            int dash = id.LastIndexOf('-');
            return dash >= 0 && int.TryParse(id.Substring(dash + 1), out var s) ? s : 0;
        }

        static bool IsBinFormat(Dictionary<string, object> d) =>
            d != null && d.TryGetValue("bin", out var bv) && bv != null && Convert.ToInt32(bv, System.Globalization.CultureInfo.InvariantCulture) >= 1;

        static void Reapply()
        {
            if (!Directory.Exists(Dir)) return;
            // no-eval bật sau khi đã có bản vá lưu: không nạp lại code do AI gửi (giữ file, tắt no-eval thì lần nạp domain sau áp lại)
            if (Commands.EvalDisabled)
            {
                if (Directory.GetFiles(Dir, "*.json").Length > 0) Debug.LogWarning("[UnityLab] " + Commands.NoEvalMessage("re-applying saved hot patches"));
                return;
            }
            var files = Directory.GetFiles(Dir, "*.json").ToList();
            // nạp assembly kiểu mới (_newtypes.json) TRƯỚC các bản vá: hàm thay thế trong bản vá có thể tham chiếu tới chúng sau khi domain reload (vào Play)
            string ntPath = SavePath("_newtypes");
            if (File.Exists(ntPath))
            {
                try
                {
                    var ntDoc = PsAssistant.UI.Editor.Json.Parse(File.ReadAllText(ntPath)) as Dictionary<string, object>;
                    bool valid = ntDoc != null && ActiveBackend.IsSupported(out _);
                    if (valid && ntDoc.TryGetValue("stamps", out var sv) && sv is Dictionary<string, object> stamps)
                    {
                        foreach (var kv in stamps)
                        {
                            var asm = FindLoaded(kv.Key);
                            if (asm == null || string.IsNullOrEmpty(asm.Location) || !File.Exists(asm.Location) || Stamp(asm.Location) != (kv.Value as string))
                            { valid = false; break; }
                        }
                    }
                    if (valid && ntDoc.TryGetValue("newTypes", out var ntv) && ntv is List<object> ntList)
                    {
                        foreach (Dictionary<string, object> nt in ntList)
                        {
                            if (!IsBinFormat(nt)) continue;
                            string binFile = nt.TryGetValue("binFile", out var bfv) ? bfv as string : null;
                            string dllPath = !string.IsNullOrEmpty(binFile) ? Path.Combine(Dir, binFile + ".dll") : null;
                            if (string.IsNullOrEmpty(dllPath) || !File.Exists(dllPath)) { valid = false; break; }
                            var dllBytes = File.ReadAllBytes(dllPath);
                            if (nt.TryGetValue("dllHash", out var dhv) && dhv is string expectHash && expectHash.Length > 0 && BytesHashHex(dllBytes) != expectHash)
                            { valid = false; break; }
                            nt["__dllBytes"] = dllBytes;
                            bool hasPdb = nt.TryGetValue("hasPdb", out var hpv) && hpv is bool hpb && hpb;
                            string pdbPath = Path.Combine(Dir, binFile + ".pdb");
                            if (hasPdb && File.Exists(pdbPath)) nt["__pdbBytes"] = File.ReadAllBytes(pdbPath);
                        }
                    }
                    if (valid) NewTypes.Load(ntDoc);
                    else if (!Mppm.IsClone) DeletePatchFiles("_newtypes");
                }
                catch (Exception ex) { LabDebug.Swallow("HotPatch.Reapply.NewTypes", ex); if (!Mppm.IsClone) DeletePatchFiles("_newtypes"); }
            }
            int n = 0;
            var failed = new List<string>();
            var parsed = new List<Dictionary<string, object>>();
            foreach (var f in files)
            {
                if (string.Equals(Path.GetFileName(f), "_newtypes.json", StringComparison.OrdinalIgnoreCase)) continue;
                string fileStem = Path.GetFileNameWithoutExtension(f);
                Dictionary<string, object> p;
                try { p = PsAssistant.UI.Editor.Json.Parse(File.ReadAllText(f)) as Dictionary<string, object>; }
                catch (Exception ex) { LabDebug.Swallow("HotPatch.Reapply.Parse", ex); if (!Mppm.IsClone) DeletePatchFiles(fileStem); continue; }
                if (p == null) { if (!Mppm.IsClone) DeletePatchFiles(fileStem); continue; }
                string asmName = p.TryGetValue("assembly", out var av) ? av as string : null;
                var asm = !string.IsNullOrEmpty(asmName) ? FindLoaded(asmName) : null;
                if (asm == null || Stamp(asm.Location) != (string)p["stamp"] || !ActiveBackend.IsSupported(out _))
                {
                    if (!Mppm.IsClone) DeletePatchFiles(asmName ?? fileStem);
                    continue; // đã biên dịch lại
                }
                if (IsBinFormat(p))
                {
                    string dllPath = SaveDllPath(asmName);
                    if (!File.Exists(dllPath))
                    {
                        if (!Mppm.IsClone) DeletePatchFiles(asmName);
                        continue;
                    }
                    var dllBytes = File.ReadAllBytes(dllPath);
                    string actualHash = BytesHashHex(dllBytes);
                    if (p.TryGetValue("dllHash", out var dhv) && dhv is string expectHash && expectHash.Length > 0 && actualHash != expectHash)
                    {
                        if (!Mppm.IsClone) DeletePatchFiles(asmName);
                        continue;
                    }
                    p["__dllBytes"] = dllBytes;
                    p["__dllHash"] = actualHash;
                    bool hasPdb = p.TryGetValue("hasPdb", out var hpv) && hpv is bool hpb && hpb;
                    string pdbPath = SavePdbPath(asmName);
                    if (hasPdb && File.Exists(pdbPath)) p["__pdbBytes"] = File.ReadAllBytes(pdbPath);
                }
                parsed.Add(p);
            }
            // nạp theo đúng thứ tự phụ thuộc lúc tools/hotpatch sinh (id kết thúc bằng -seq tăng dần)
            var ready = new List<(Dictionary<string, object> p, Assembly patchAsm)>();
            foreach (var p in parsed.OrderBy(PatchOrder))
            {
                try { ready.Add((p, LoadPatch((string)p["assembly"], (string)p["stamp"], p, (string)p["id"]))); }
                catch (Exception e) { failed.Add(p["assembly"] + ": " + e.Message); }
            }
            foreach (var item in ready)
            {
                foreach (Dictionary<string, object> r in Redirect((string)item.p["assembly"], item.patchAsm, (List<object>)item.p["methods"]))
                {
                    if ((bool)r["ok"]) n++;
                    else failed.Add(r["name"] + ": " + (r.TryGetValue("error", out var e) ? e : "?"));
                }
                HotLifecycle.Remember((string)item.p["assembly"], (List<object>)item.p["methods"], Key); // object mới chạy bản đang vá: lần vá sau không coi là đổi
            }
            if (Active.Count == 0) SetBurstBypass(false, null);
            if (n > 0) Debug.Log($"[UnityLab] re-applied {n} hot-patched methods after domain reload");
            // hàm áp lại không được chạy code CŨ trong lúc mã nguồn đã sửa: phải báo, không im lặng
            if (failed.Count > 0)
            {
                Debug.LogWarning($"[UnityLab] re-applying hot patches failed for {failed.Count} methods; they run the old code until the next compile: " + string.Join(" | ", failed));
                Activity.Add(ActivityLevel.Warn, "Unity", Lang.L($"Re-applying hot patches failed for {failed.Count} methods (old code runs until the next compile)",
                    $"Áp lại vá nóng lỗi {failed.Count} hàm (đang chạy code cũ tới lần compile sau)"), string.Join("\n", failed), kind: "warn");
            }
        }

        // ---------- Trừu tượng hóa backend vá runtime (Mono x64 Detour hôm nay / CoreCLR MetadataUpdater cho Unity 7) ----------

        internal interface IRuntimePatchBackend
        {
            string Name { get; }
            bool IsSupported(out string why);
            void SkipVisibility(MethodBase m);
            void NoInline(MethodBase m);
            void Redirect(MethodBase from, MethodBase to, bool swapAbi);
            bool Restore(MethodBase m);
        }

        sealed class MonoX64DetourBackend : IRuntimePatchBackend
        {
            public string Name => "mono-x64-detour";
            public bool IsSupported(out string why) => Supported(out why);
            public void SkipVisibility(MethodBase m) => Visibility.Skip(m);
            public void NoInline(MethodBase m) => Detour.NoInline(m);
            public void Redirect(MethodBase from, MethodBase to, bool swapAbi) => Detour.Redirect(from, to, swapAbi);
            public bool Restore(MethodBase m) => Detour.Restore(m);
        }

#if NETCOREAPP || UNITY_CORECLR
        sealed class CoreClrMetadataBackend : IRuntimePatchBackend
        {
            const string UnsupportedMsg = "CoreCLR EnC delta emission not yet enabled; full compile required";
            public string Name => "coreclr-metadata-updater";
            public bool IsSupported(out string why)
            {
                why = UnsupportedMsg;
                return false;
            }
            public void SkipVisibility(MethodBase m) { }
            public void NoInline(MethodBase m) { }
            public void Redirect(MethodBase from, MethodBase to, bool swapAbi) => throw new NotSupportedException(UnsupportedMsg);
            public bool Restore(MethodBase m) => false;
        }
#endif

        internal static readonly IRuntimePatchBackend ActiveBackend =
#if NETCOREAPP || UNITY_CORECLR
            new CoreClrMetadataBackend();
#else
            new MonoX64DetourBackend();
#endif

        // ---------- thay hàm ở mức mã máy (Windows x64) ----------

        internal static class Detour
        {
            [StructLayout(LayoutKind.Sequential)]
            struct MEMORY_BASIC_INFORMATION
            {
                public IntPtr BaseAddress;
                public IntPtr AllocationBase;
                public uint AllocationProtect;
                public ushort PartitionId;
                public IntPtr RegionSize;
                public uint State;
                public uint Protect;
                public uint Type;
            }

            [DllImport("kernel32")] static extern bool VirtualProtect(IntPtr addr, UIntPtr size, uint prot, out uint old);
            [DllImport("kernel32")] static extern UIntPtr VirtualQuery(IntPtr addr, out MEMORY_BASIC_INFORMATION buf, UIntPtr len);
            [DllImport("kernel32", CharSet = CharSet.Unicode)] static extern IntPtr CreateFileMappingW(IntPtr hFile, IntPtr lpAttributes, uint flProtect, uint dwMaxHigh, uint dwMaxLow, string lpName);
            [DllImport("kernel32")] static extern IntPtr MapViewOfFile(IntPtr hMap, uint access, uint offHigh, uint offLow, UIntPtr bytes);
            [DllImport("kernel32")] static extern IntPtr MapViewOfFileEx(IntPtr hMap, uint access, uint offHigh, uint offLow, UIntPtr bytes, IntPtr baseAddr);
            [DllImport("kernel32")] static extern bool UnmapViewOfFile(IntPtr addr);
            [DllImport("kernel32")] static extern bool CloseHandle(IntPtr h);
            [DllImport("kernel32")] static extern bool FlushInstructionCache(IntPtr proc, IntPtr addr, UIntPtr size);
            [DllImport("kernel32")] static extern IntPtr GetCurrentProcess();
            const uint PAGE_NOACCESS = 0x01;
            const uint PAGE_GUARD = 0x100;
            const uint PAGE_EXECUTE_READWRITE = 0x40;
            const uint MEM_COMMIT = 0x1000;
            const uint MEM_FREE = 0x10000;
            const uint FILE_MAP_WRITE = 0x02;
            const uint FILE_MAP_READ = 0x04;
            const uint FILE_MAP_EXECUTE = 0x20;
            const long RelayMaxDist = 0x70000000L; // ±1.75 GB < 2 GB
            const int RelaySlotSize = 16;

            sealed class RelaySlab
            {
                public IntPtr RxBase;
                public IntPtr RwBase;
                public int Used;
            }
            static readonly List<RelaySlab> RelaySlabs = new List<RelaySlab>();
            const string TrampPagesKey = "UnityLab.Detour.TrampPages";
            // Trang thực thi W^X (Dual-Mapped RX + RW) dùng chung cho trampoline ABI-swap (xchg rcx, rdx; jmp [rip+0] <dst>) cho hàm struct trả về struct > 8 byte (hay cỡ không phải 1/2/4/8 byte).
            // Tái sử dụng cùng các cặp trang đã ánh xạ qua SessionState sau mỗi lần nạp lại domain trong source mode (không UnmapViewOfFile trong beforeAssemblyReload để tránh Access Violation với luồng nền).
            struct TrampPagePair { public IntPtr Rx; public IntPtr Rw; }
            static TrampPagePair trampPage;
            static readonly List<TrampPagePair> ReusableTrampPages = new List<TrampPagePair>();
            static int trampReuseIndex;
            static int trampOffset;
            static bool trampPagesLoaded;
            static readonly Dictionary<Type, int> SizeOfCache = new Dictionary<Type, int>();
            const int TrampPageSize = 4096;
            const int TrampSlotSize = 24;
            static readonly Dictionary<long, IntPtr> SwapTrampolines = new Dictionary<long, IntPtr>();

            // Tính đúng kích thước thực tế (byte) của kiểu struct trong Mono runtime bằng IL `sizeof` (chạy được với mọi struct, kể cả non-blittable / generic đóng).
            // Theo Win64 ABI: struct cỡ 1, 2, 4 hoặc 8 byte trả trực tiếp trong RAX (KHÔNG dùng con trỏ sret ẩn -> không được xchg rcx, rdx!).
            static int ManagedSizeOf(Type t)
            {
                if (t == null || !t.IsValueType) return 0;
                if (SizeOfCache.TryGetValue(t, out int cached)) return cached;
                try
                {
                    var dm = new DynamicMethod("__ul_sizeof_" + t.Name, typeof(int), Type.EmptyTypes, typeof(Detour), true);
                    var il = dm.GetILGenerator();
                    il.Emit(OpCodes.Sizeof, t);
                    il.Emit(OpCodes.Ret);
                    int sz = ((Func<int>)dm.CreateDelegate(typeof(Func<int>)))();
                    SizeOfCache[t] = sz;
                    return sz;
                }
                catch (Exception ex) { LabDebug.Swallow("HotPatch.ManagedSizeOf", ex); return -1; }
            }

            static bool NeedsWin64SretSwap(MethodBase from)
            {
                if (!(from is MethodInfo mi)) return false;
                var rt = mi.ReturnType;
                if (rt == null || rt == typeof(void) || !rt.IsValueType || rt.IsPrimitive || rt.IsEnum || rt.IsPointer) return false;
                int sz = ManagedSizeOf(rt);
                if (sz < 0)
                    throw new InvalidOperationException($"cannot determine managed size of return struct {rt.FullName}: needs a full compile");
                if (sz == 1 || sz == 2 || sz == 4 || sz == 8) return false;
                return true;
            }

            static void LoadReusableTrampPages()
            {
                if (trampPagesLoaded) return;
                trampPagesLoaded = true;
                string saved = SessionState.GetString(TrampPagesKey, "");
                if (string.IsNullOrEmpty(saved)) return;
                foreach (var part in saved.Split(','))
                {
                    int sep = part.IndexOf(':');
                    if (sep <= 0) continue;
                    if (long.TryParse(part.Substring(0, sep), System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out long rxAddr) && rxAddr != 0
                        && long.TryParse(part.Substring(sep + 1), System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out long rwAddr) && rwAddr != 0)
                        ReusableTrampPages.Add(new TrampPagePair { Rx = new IntPtr(rxAddr), Rw = new IntPtr(rwAddr) });
                }
            }

            static void SaveReusableTrampPages()
            {
                if (ReusableTrampPages.Count == 0) return;
                SessionState.SetString(TrampPagesKey, string.Join(",", ReusableTrampPages.Select(p =>
                    p.Rx.ToInt64().ToString("X", System.Globalization.CultureInfo.InvariantCulture) + ":" +
                    p.Rw.ToInt64().ToString("X", System.Globalization.CultureInfo.InvariantCulture))));
            }

            static IntPtr GetOrAllocSwapTrampoline(IntPtr dst)
            {
                long key = dst.ToInt64();
                if (SwapTrampolines.TryGetValue(key, out var existing)) return existing;
                LoadReusableTrampPages();
                if (trampPage.Rx == IntPtr.Zero || trampPage.Rw == IntPtr.Zero || trampOffset + TrampSlotSize > TrampPageSize)
                {
                    if (trampReuseIndex < ReusableTrampPages.Count)
                    {
                        trampPage = ReusableTrampPages[trampReuseIndex++];
                    }
                    else
                    {
                        IntPtr hMap = CreateFileMappingW(new IntPtr(-1), IntPtr.Zero, PAGE_EXECUTE_READWRITE, 0, TrampPageSize, null);
                        if (hMap == IntPtr.Zero) throw new Exception("CreateFileMappingW for ABI-swap trampoline failed " + Marshal.GetLastWin32Error());
                        IntPtr rx = MapViewOfFileEx(hMap, FILE_MAP_EXECUTE | FILE_MAP_READ, 0, 0, (UIntPtr)TrampPageSize, IntPtr.Zero);
                        IntPtr rw = rx != IntPtr.Zero ? MapViewOfFile(hMap, FILE_MAP_WRITE, 0, 0, (UIntPtr)TrampPageSize) : IntPtr.Zero;
                        CloseHandle(hMap);
                        if (rx == IntPtr.Zero || rw == IntPtr.Zero)
                        {
                            if (rx != IntPtr.Zero) UnmapViewOfFile(rx);
                            if (rw != IntPtr.Zero) UnmapViewOfFile(rw);
                            throw new Exception("MapViewOfFile for ABI-swap trampoline failed " + Marshal.GetLastWin32Error());
                        }
                        trampPage = new TrampPagePair { Rx = rx, Rw = rw };
                        ReusableTrampPages.Add(trampPage);
                        trampReuseIndex = ReusableTrampPages.Count;
                        SaveReusableTrampPages();
                    }
                    trampOffset = 0;
                }
                var rxSlot = new IntPtr(trampPage.Rx.ToInt64() + trampOffset);
                var rwSlot = new IntPtr(trampPage.Rw.ToInt64() + trampOffset);
                trampOffset += TrampSlotSize;
                // xchg rcx, rdx (48 87 CA) + jmp [rip+0] (FF 25 00 00 00 00) + 8-byte dst address
                var code = new byte[17];
                code[0] = 0x48; code[1] = 0x87; code[2] = 0xCA;
                code[3] = 0xFF; code[4] = 0x25;
                BitConverter.GetBytes(key).CopyTo(code, 9);
                Marshal.Copy(code, 0, rwSlot, code.Length);
                FlushInstructionCache(GetCurrentProcess(), rxSlot, (UIntPtr)code.Length);
                SwapTrampolines[key] = rxSlot;
                return rxSlot;
            }
            // byte gốc ở đầu hàm (đủ 14) và số byte đã ghi đè nhiều nhất: khôi phục đúng chừng đó, không đụng mã phía sau
            class Saved { public byte[] bytes; public int written; public int readLen; }
            static readonly Dictionary<long, Saved> OriginalBytes = new Dictionary<long, Saved>();
            const ushort NoInlining = 0x0008; // METHOD_IMPL_ATTRIBUTE_NOINLINING trong _MonoMethod.iflags (byte 2)

            // bật cờ NoInlining của _MonoMethod (iflags, byte 2): hàm gọi được JIT SAU lúc này không chép thân hàm này vào nữa
            public static void NoInline(MethodBase m)
            {
                var h = m.MethodHandle.Value;
                Marshal.WriteInt16(h, 2, (short)(Marshal.ReadInt16(h, 2) | NoInlining));
            }

            public static IntPtr Code(MethodBase m)
            {
                RuntimeHelpers.PrepareMethod(m.MethodHandle);
                return m.MethodHandle.GetFunctionPointer();
            }

            public static void Redirect(MethodBase from, MethodBase to, bool swapAbi = false)
            {
                if (from.IsGenericMethodDefinition || from.DeclaringType.ContainsGenericParameters) throw new Exception("generic methods cannot be hot-patched yet");
                var dst = Code(to);  // JIT hàm mới trước (lỗi IL / quyền truy cập lộ ra ở đây, chưa đụng hàm gốc)
                if (swapAbi && NeedsWin64SretSwap(from)) dst = GetOrAllocSwapTrampoline(dst);
                var src = Code(from);
                // hàm gọi được JIT SAU lúc này không chép thân hàm gốc vào nữa (chỉ có tác dụng ở Release; Debug vốn không inline)
                NoInline(from);
                if (!OriginalBytes.TryGetValue(src.ToInt64(), out var saved))
                {
                    saved = new Saved { bytes = new byte[14] };
                    OriginalBytes[src.ToInt64()] = saved;
                }
                long srcAddr = src.ToInt64();
                IntPtr effectiveDst = dst;
                long rel = effectiveDst.ToInt64() - (srcAddr + 5);
                if (rel < int.MinValue || rel > int.MaxValue)
                {
                    if (TryAllocNearRelay(src, dst, out var relay))
                    {
                        effectiveDst = relay;
                        rel = effectiveDst.ToInt64() - (srcAddr + 5);
                    }
                }
                byte[] jmp;
                if (rel >= int.MinValue && rel <= int.MaxValue)
                {
                    jmp = new byte[5];
                    jmp[0] = 0xE9;
                    BitConverter.GetBytes((int)rel).CopyTo(jmp, 1);
                }
                else
                {
                    jmp = new byte[14];
                    jmp[0] = 0xFF; jmp[1] = 0x25;
                    BitConverter.GetBytes(dst.ToInt64()).CopyTo(jmp, 6);
                }
                int jmpLen = jmp.Length;
                int spanLen = Math.Max(jmpLen, saved.written);
                bool willAtomic = (srcAddr & 7) + jmpLen <= 8 && saved.written <= jmpLen;
                IntPtr rangeStart = willAtomic ? new IntPtr(srcAddr & ~7L) : src;
                int rangeLen = willAtomic ? 8 : spanLen;
                if (!IsReadableRange(src, spanLen) || (willAtomic && !IsReadableRange(rangeStart, rangeLen)))
                    throw new Exception("VirtualQuery check failed for target method prologue");
                if (saved.readLen < jmpLen)
                {
                    Marshal.Copy(new IntPtr(srcAddr + saved.readLen), saved.bytes, saved.readLen, jmpLen - saved.readLen);
                    saved.readLen = jmpLen;
                }
                ProtectAndRun(rangeStart, rangeLen, () =>
                {
                    // Ghi lệnh nhảy mới TRƯỚC rồi mới trả phần thừa của lệnh nhảy cũ (14 -> 5 byte)
                    LastAtomic = Write(src, jmp, jmpLen);
                    if (saved.written > jmpLen) Marshal.Copy(saved.bytes, jmpLen, new IntPtr(srcAddr + jmpLen), saved.written - jmpLen);
                    saved.written = jmpLen;
                });
            }

            // ghi lại đúng số byte gốc đã bị đè: hàm chạy code gốc như trước khi vá
            public static bool Restore(MethodBase m)
            {
                var src = Code(m);
                if (!OriginalBytes.TryGetValue(src.ToInt64(), out var saved)) return false;
                if (saved.written <= 0) return false;
                long srcAddr = src.ToInt64();
                bool willAtomic = (srcAddr & 7) + saved.written <= 8;
                IntPtr rangeStart = willAtomic ? new IntPtr(srcAddr & ~7L) : src;
                int rangeLen = willAtomic ? 8 : saved.written;
                if (!IsReadableRange(src, saved.written) || (willAtomic && !IsReadableRange(rangeStart, rangeLen))) return false;
                try
                {
                    ProtectAndRun(rangeStart, rangeLen, () => Write(src, saved.bytes, saved.written));
                }
                catch (Exception ex) { LabDebug.Swallow("HotPatch.Detour.Restore", ex); return false; }
                OriginalBytes.Remove(src.ToInt64());
                return true;
            }

            // lần Redirect gần nhất ghi lệnh nhảy bằng một lần ghi 8 byte (để thử / gỡ lỗi)
            public static bool LastAtomic;

            static bool IsReadableRange(IntPtr addr, int len)
            {
                if (addr == IntPtr.Zero || len <= 0) return false;
                long cur = addr.ToInt64();
                long end = cur + len;
                while (cur < end)
                {
                    if (VirtualQuery(new IntPtr(cur), out var mbi, (UIntPtr)Marshal.SizeOf(typeof(MEMORY_BASIC_INFORMATION))) == UIntPtr.Zero)
                        return false;
                    if (mbi.State != MEM_COMMIT || (mbi.Protect & 0xFF) == 0 || (mbi.Protect & PAGE_NOACCESS) != 0 || (mbi.Protect & PAGE_GUARD) != 0)
                        return false;
                    long regEnd = mbi.BaseAddress.ToInt64() + mbi.RegionSize.ToInt64();
                    if (regEnd <= cur) return false;
                    cur = regEnd;
                }
                return true;
            }

            static void ProtectAndRun(IntPtr addr, int len, Action body)
            {
                long a = addr.ToInt64();
                long p1 = a & ~0xFFFL;
                long p2 = (a + len - 1) & ~0xFFFL;
                if (p1 == p2)
                {
                    if (!VirtualProtect(addr, (UIntPtr)len, PAGE_EXECUTE_READWRITE, out uint old1))
                        throw new Exception("VirtualProtect failed " + Marshal.GetLastWin32Error());
                    try { body(); }
                    finally
                    {
                        VirtualProtect(addr, (UIntPtr)len, old1, out _);
                        FlushInstructionCache(GetCurrentProcess(), addr, (UIntPtr)len);
                    }
                    return;
                }
                int len1 = (int)(p2 - a);
                int len2 = len - len1;
                var addr2 = new IntPtr(p2);
                if (!VirtualProtect(addr, (UIntPtr)len1, PAGE_EXECUTE_READWRITE, out uint oldPage1))
                    throw new Exception("VirtualProtect page 1 failed " + Marshal.GetLastWin32Error());
                if (!VirtualProtect(addr2, (UIntPtr)len2, PAGE_EXECUTE_READWRITE, out uint oldPage2))
                {
                    VirtualProtect(addr, (UIntPtr)len1, oldPage1, out _);
                    throw new Exception("VirtualProtect page 2 failed " + Marshal.GetLastWin32Error());
                }
                try { body(); }
                finally
                {
                    VirtualProtect(addr, (UIntPtr)len1, oldPage1, out _);
                    VirtualProtect(addr2, (UIntPtr)len2, oldPage2, out _);
                    FlushInstructionCache(GetCurrentProcess(), addr, (UIntPtr)len);
                }
            }

            static bool TryAllocNearRelay(IntPtr src, IntPtr dst, out IntPtr relaySlot)
            {
                relaySlot = IntPtr.Zero;
                long srcNext = src.ToInt64() + 5;
                RelaySlab picked = null;
                foreach (var s in RelaySlabs)
                {
                    if (s.Used + RelaySlotSize > TrampPageSize) continue;
                    long rel = (s.RxBase.ToInt64() + s.Used) - srcNext;
                    if (rel >= int.MinValue && rel <= int.MaxValue) { picked = s; break; }
                }
                if (picked == null)
                {
                    long minAddr = Math.Max(0x10000L, srcNext - RelayMaxDist);
                    long maxAddr = Math.Min(0x7FFFFFFF0000L, srcNext + RelayMaxDist);
                    long cur = (minAddr + 0xFFFFL) & ~0xFFFFL;
                    int mbiSz = Marshal.SizeOf(typeof(MEMORY_BASIC_INFORMATION));
                    while (cur + TrampPageSize <= maxAddr)
                    {
                        if (VirtualQuery(new IntPtr(cur), out var mbi, (UIntPtr)mbiSz) == UIntPtr.Zero) break;
                        long regBase = mbi.BaseAddress.ToInt64();
                        long regEnd = regBase + mbi.RegionSize.ToInt64();
                        if (mbi.State == MEM_FREE)
                        {
                            long cand = Math.Max(cur, (regBase + 0xFFFFL) & ~0xFFFFL);
                            while (cand + TrampPageSize <= regEnd && cand + TrampPageSize <= maxAddr)
                            {
                                IntPtr hMap = CreateFileMappingW(new IntPtr(-1), IntPtr.Zero, PAGE_EXECUTE_READWRITE, 0, TrampPageSize, null);
                                if (hMap != IntPtr.Zero)
                                {
                                    IntPtr rx = MapViewOfFileEx(hMap, FILE_MAP_EXECUTE | FILE_MAP_READ, 0, 0, (UIntPtr)TrampPageSize, new IntPtr(cand));
                                    IntPtr rw = rx != IntPtr.Zero ? MapViewOfFile(hMap, FILE_MAP_WRITE, 0, 0, (UIntPtr)TrampPageSize) : IntPtr.Zero;
                                    CloseHandle(hMap);
                                    if (rx != IntPtr.Zero && rw != IntPtr.Zero)
                                    {
                                        picked = new RelaySlab { RxBase = rx, RwBase = rw, Used = 0 };
                                        RelaySlabs.Add(picked);
                                        break;
                                    }
                                    if (rx != IntPtr.Zero) UnmapViewOfFile(rx);
                                    if (rw != IntPtr.Zero) UnmapViewOfFile(rw);
                                }
                                cand += 0x10000L;
                            }
                            if (picked != null) break;
                        }
                        if (regEnd <= cur) break;
                        cur = (regEnd + 0xFFFFL) & ~0xFFFFL;
                    }
                }
                if (picked == null) return false;
                int off = picked.Used;
                picked.Used += RelaySlotSize;
                var rwSlot = new IntPtr(picked.RwBase.ToInt64() + off);
                var rxSlot = new IntPtr(picked.RxBase.ToInt64() + off);
                var stub = new byte[RelaySlotSize];
                stub[0] = 0xFF; stub[1] = 0x25; // jmp [rip+0]
                BitConverter.GetBytes(dst.ToInt64()).CopyTo(stub, 6);
                stub[14] = 0xCC; stub[15] = 0xCC;
                Marshal.Copy(stub, 0, rwSlot, stub.Length);
                FlushInstructionCache(GetCurrentProcess(), rxSlot, (UIntPtr)14);
                relaySlot = rxSlot;
                return true;
            }

            // Ghi count byte đầu của bytes vào đầu hàm. Nằm gọn trong một ô 8 byte thẳng hàng -> ghi nguyên tử 8 byte.
            static bool Write(IntPtr src, byte[] bytes, int count)
            {
                long addr = src.ToInt64();
                int off = (int)(addr & 7);
                if (off + count > 8)
                {
                    Marshal.Copy(bytes, 0, src, count);
                    return false;
                }
                var cell = new IntPtr(addr - off);
                var b = BitConverter.GetBytes(Marshal.ReadInt64(cell));
                Array.Copy(bytes, 0, b, off, count);
                Marshal.WriteInt64(cell, BitConverter.ToInt64(b, 0));
                return true;
            }
        }

        // ---------- bỏ kiểm tra quyền truy cập của JIT (bit skip_visibility trong struct _MonoMethod) ----------

        internal static class Visibility
        {
            public static readonly bool Ready;
            public static readonly string Error;
            internal static readonly int Offset;   // byte offset của word chứa bitfield trong _MonoMethod
            const int Bit = 1 << 13;      // skip_visibility: sau inline_info, inline_failure, wrapper_type:5, string_ctor, save_lmf, dynamic, sre_method, is_generic, is_inflated

            static Visibility()
            {
                try
                {
                    // flags(2) iflags(2) token(4) klass* signature* name* -> bitfield word
                    Offset = 8 + 3 * IntPtr.Size;
                    // tự kiểm: DynamicMethod tạo với skipVisibility = true / false phải khác nhau đúng ở bit này
                    bool a = Read(MakeDynamic(true)), b = Read(MakeDynamic(false));
                    if (!a || b) { Error = $"DynamicMethod check mismatch (true -> {a}, false -> {b}) at offset {Offset}"; return; }
                    Ready = true;
                }
                catch (Exception e) { Error = e.Message; }
            }

            static IntPtr MakeDynamic(bool skip)
            {
                var dm = new DynamicMethod("UnityLabProbe" + skip, typeof(int), Type.EmptyTypes, typeof(Visibility).Module, skip);
                var il = dm.GetILGenerator();
                il.Emit(OpCodes.Ldc_I4_1);
                il.Emit(OpCodes.Ret);
                dm.CreateDelegate(typeof(Func<int>));
                // Mono: DynamicMethod giữ RuntimeMethodHandle ở field "mhandle" sau khi tạo
                var f = typeof(DynamicMethod).GetField("mhandle", BindingFlags.NonPublic | BindingFlags.Instance)
                        ?? throw new Exception("DynamicMethod.mhandle missing (not Mono?)");
                return ((RuntimeMethodHandle)f.GetValue(dm)).Value;
            }

            static bool Read(IntPtr monoMethod) =>
                (Marshal.ReadInt32(monoMethod, Offset) & Bit) != 0;

            public static void Skip(MethodBase m)
            {
                var p = m.MethodHandle.Value;
                int v = Marshal.ReadInt32(p, Offset);
                if ((v & Bit) == 0) Marshal.WriteInt32(p, Offset, v | Bit);
            }
        }

        // ---------- hàm đã từng bị JIT chép vào chỗ gọi chưa (bit inline_info của _MonoMethod) ----------
        // Mono (Unity-Technologies/mono, mini/method-to-ir.c, inline_method) bật inline_info của hàm ngay khi JIT BẮT ĐẦU chép nó vào một
        // hàm gọi (kể cả lần chép bỏ dở): bit tắt = chắc chắn chưa từng bị chép; bit bật = có thể đã bị chép -> không vá (thận trọng).
        // Bit đầu tiên của cùng word bitfield với skip_visibility (struct _MonoMethod, metadata/class-internals.h: inline_info:1,
        // inline_failure:1, wrapper_type:5, ... skip_visibility ở bit 13). Tự kiểm: hàm 2 byte IL chưa ai gọi thì bit tắt; JIT một hàm
        // gọi nó (Release chép vào) thì bit bật. Debug không chép gì nên không kiểm được, nhưng Debug cũng không cần kiểm.
        internal static class InlineInfo
        {
            public static readonly bool Ready;
            public static readonly string Error;
            const int Bit = 1;

            // hàm thử ở class KHÔNG có static constructor: Mono không chép hàm của class chưa chạy xong static constructor
            // (InlineInfo đang ở giữa static constructor của nó lúc tự kiểm)
            static class Probe
            {
                public static int Tiny() => 4;

                [MethodImpl(MethodImplOptions.NoInlining)]
                public static int CallTiny() => Tiny() + 1;
            }

            static InlineInfo()
            {
                try
                {
                    if (!Visibility.Ready) { Error = "could not locate the _MonoMethod struct: " + Visibility.Error; return; }
                    var tiny = typeof(Probe).GetMethod(nameof(Probe.Tiny), BindingFlags.Public | BindingFlags.Static);
                    bool before = Was(tiny);
                    Probe.CallTiny();
                    bool after = Was(tiny);
                    if (before || !after) { Error = $"self-check mismatch (before {before}, after JITting the caller {after}; in Debug mode the JIT does not inline)"; return; }
                    Ready = true;
                }
                catch (Exception e) { Error = e.Message; }
            }

            public static bool Was(MethodBase m) =>
                (Marshal.ReadInt32(m.MethodHandle.Value, Visibility.Offset) & Bit) != 0;
        }
    }
}
