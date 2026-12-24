// Lệnh chung cho AI (mọi game, không riêng pipeline PSD). Mỗi lệnh là một đường dẫn HTTP, body là JSON object:
//   POST /compile  {}                       refresh + biên dịch nếu có code đổi; trả bộ đếm để phía gọi chờ xong (tools/client.mjs)
//   POST /logs     {types?, since?, limit?, filter?, stack?, clear?}   đọc Console của Unity
//   POST /tree     {scene? | prefab?, root?, depth?, find?, components?, maxNodes?}   cây GameObject dạng chữ
//   POST /get      {scene? | prefab?, path, component?, props?, maxLines?}             thuộc tính đã serialize, dạng "đường dẫn = giá trị"
//   POST /set      {scene? | prefab?, path, component?, values: {prop: giá trị}, save?} sửa thuộc tính rồi lưu scene / prefab
//   POST /edit     {scene? | prefab?, ops: [...], save?}        sửa cấu trúc: tạo / xóa / chuyển / component / neo UI / sự kiện (Edit.cs)
//   POST /input    {action: tap | drag | swipe | scroll | down | move | up, at? | from? / to?, delta?, frames?}   chuột / chạm giả lúc Play (InputSim.cs)
//   POST /time     {pause?, step?, scale?}   tạm dừng / chạy đúng n khung hình / Time.timeScale lúc Play
//   POST /hotctx, /hotpatch                 hot reload: thông tin biên dịch, áp bản vá (HotPatch.cs)
//   POST /evalrun  { dll, pdb?, type }      chạy đoạn C# đã biên dịch (Eval.cs; client gọi tools/hotpatch /eval trước)
//   POST /test     { mode?, filter?, names?, category?, assembly? }   chạy Unity Test Framework, kết quả ghi ra file (TestRunner/TestRun.cs)
// Chi tiết đường dẫn và giá trị: Targets.cs, Inspector.cs. Đang Play: mọi lệnh ở đây đều chạy được (tree / get / set trên object đang chạy),
// trừ test (báo lỗi).
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Diagnostics;
using UnityEditor;

// phần chạy test nằm ở assembly riêng (chỉ có khi game có com.unity.test-framework), cần Commands / BridgeServer
[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("UnityLab.TestRunner")]
[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("UnityLab.Opt.TestRunner")]
[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("UnityLab.Opt.Ugui")]
[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("UnityLab.Opt.PsdTmp")]

namespace UnityLab
{
    internal static class Commands
    {
        static readonly HashSet<string> Names = new HashSet<string> { "compile", "logs", "tree", "get", "set", "edit", "check", "input", "time", "hotctx", "hotpatch", "hotmessages", "evalrun", "evalfast", "watch", "trace", "test", "note", "ui", "hit", "shot", "profile", "fakeinput", "keeprunning", "assetsync", "settings", "spy", "editor", "recorder", "spatial", "verify" };

        // gán bởi TestRunner/TestRun.cs khi game có Unity Test Framework
        internal static Func<Dictionary<string, object>, Dictionary<string, object>> TestRunner;

        public static bool Has(string cmd) => Names.Contains(cmd);

        // logs, note chạy ngay (cả lúc đang biên dịch); các lệnh khác chờ Editor rảnh (không biên dịch / import / chuyển Play)
        public static bool NeedsIdle(string cmd) => cmd != "logs" && cmd != "note";

        public static bool WhilePlaying(string cmd) => Names.Contains(cmd); // test tự từ chối lúc Play (báo ngay, không xếp hàng chờ)

        public static Dictionary<string, object> Run(string cmd, Dictionary<string, object> a)
        {
            try
            {
                if (BridgeServer.IsPaused) return Err(BridgeServer.PausedMessage);
                if (LoadsCode(cmd, a) && EvalDisabled) return Err(NoEvalMessage(cmd == "evalrun" || cmd == "evalfast" ? "eval" : cmd)); // "eval is disabled for this project" như trước
                switch (cmd)
                {
                    case "compile": return Compile(Flag(a, "recompile"));
                    case "logs": return ConsoleLog.Read(a);
                    case "tree": return Inspector.Tree(a);
                    case "get": return Inspector.Get(a);
                    case "set": return Inspector.Set(a);
                    case "edit": return Edit.Run(a);
                    case "check": return RefCheck.Run(a);         // kiểm tra tham chiếu hỏng / bỏ trống (RefCheck.cs)
                    case "input": return InputSim.Input(a);
                    case "time": return InputSim.TimeCmd(a);
                    case "keeprunning": return KeepRunning.Cmd(a); // giữ game chạy khi Editor mất focus lúc scenario chạy (KeepRunning.cs)
                    case "assetsync": return AssetSync.Run(a);    // nhập tài nguyên đã sửa (shader, prefab, Spine...) + cập nhật object đang chạy (AssetSync.cs)
                    case "ui": return UiSnapshot.Run(a);          // ảnh chụp UI dạng chữ (UiSnapshot.cs)
                    case "hit": return UiSnapshot.Hit(a);         // kiểm tra chồng raycast UI / Physics tại 1 điểm hay object (UiSnapshot.cs)
                    case "shot": return UniversalShot.Run(a);     // chụp đa năng game / camera / sceneview / focus / prefab 3D & 2D (UniversalShot.cs)
                    case "profile": return Profile.Run(a);        // tóm tắt hiệu năng N khung hình (Profile.cs)
                    case "settings": return Settings.Run(a);      // đọc / sửa Tags, Layers, SortingLayers, Physics matrix, Build Settings (Settings.cs)
                    case "spy": return Spy.Run(a);                // kiểm tra UnityEvent (persistent + runtime) & C# event subscribers (Spy.cs)
                    case "editor": return EditorCmd.Run(a);       // undo / redo / select / ping / frame / saveAll (EditorCmd.cs)
                    case "recorder": return FlightRecorder.Run(a); // vòng đệm 180 khung + crash snapshot (FlightRecorder.cs)
                    case "spatial": return SpatialAudit.Run(a);   // frustum / navmesh / lighting / render / vram (SpatialAudit.cs)
                    case "verify": return VerifySuite.Run(a);     // sanity / leaks / preflight / fuzz / ui_sweep (VerifySuite.cs)
                    case "fakeinput": return FakeInput.Run(a);    // phím / trục / safe area cho code đọc thẳng UnityEngine.Input (FakeInput.cs)
                    case "hotctx": return HotPatch.Context(a);
                    case "hotpatch": return WithClones("hotpatch", a, HotPatch.Apply(a));
                    case "hotmessages": return WithClones("hotmessages", a, NewMessages.Set(a)); // Unity message mới của bản vá (NewMessages.cs)
                    case "evalrun": return Eval.Run(a);
                    case "evalfast": return Eval.FastRun(a);
                    case "watch": return Watch.Run(a);            // chuỗi giá trị biểu thức theo từng khung hình (Watch.cs)
                    case "trace": return Trace.Run(a);            // logpoint hàm qua vá nóng tạm thời (Trace.cs)
                    case "test":
                        return TestRunner != null ? TestRunner(a)
                            : Err("the game has no Unity Test Framework (package com.unity.test-framework): run 'node tools/unitylab.mjs test --init' (MCP: unity_test with init: true) to add the package and create a standard test assembly");
                    case "note":
                        // client ghi kết quả cuối của một lệnh vào nhật ký của cửa sổ trạng thái (Activity.FromCommand)
                        return new Dictionary<string, object> { ["ok"] = true };
                }
                return Err("unknown command " + cmd);
            }
            catch (Exception e)
            {
                return Err(e.Message);
            }
        }

        // Multiplayer Play Mode: lệnh vá vừa áp ở Editor chính thì gửi y nguyên tới mọi clone đang chạy (Mppm.cs), kết quả kèm ở "clones".
        // Editor chính không áp gì vì JIT đã inline hàm (Release): không gửi, để mọi Editor cùng chạy bản cũ tới lần biên dịch đủ.
        static Dictionary<string, object> WithClones(string cmd, Dictionary<string, object> a, Dictionary<string, object> r)
        {
            if (Mppm.IsClone || r == null) return r;
            bool inlined = r.TryGetValue("methods", out var mv) && mv is List<object> ms &&
                           ms.OfType<Dictionary<string, object>>().Any(m => m.TryGetValue("inlined", out var i) && i is bool b && b);
            if (inlined) return r;
            var clones = Mppm.Forward(cmd, a, BridgeServer.Token);
            if (clones.Count > 0) r["clones"] = clones;
            return r;
        }

        // Refresh: Unity nhận file .cs đổi trên đĩa (không cần focus cửa sổ) và biên dịch. Tùy bản Unity, biên dịch có thể đã chạy xong
        // trong Refresh hoặc mới được hẹn ở nhịp sau; thành công thì domain nạp lại (cổng tắt vài giây). Phía gọi so bộ đếm với status.
        // recompile: biên dịch lại dù mã nguồn không đổi (client gửi khi lần trước Unity không chép được DLL vì tiến trình khác đang giữ file:
        // Refresh không thấy gì đổi nên không tự biên dịch lại)
        static Dictionary<string, object> Compile(bool recompile = false)
        {
            var sw = Stopwatch.StartNew();
            CompileWatch.MarkRequested(); // trước Refresh: có bản Unity biên dịch ngay trong Refresh
            bool resolved = CompileWatch.ResolveIfManifestChanged();
            using (CompileGuard.Allow())
            {
                AssetDatabase.Refresh();
                if (recompile && !EditorApplication.isPlaying) UnityEditor.Compilation.CompilationPipeline.RequestScriptCompilation();
            }
            return new Dictionary<string, object>
            {
                ["ok"] = true,
                ["packagesResolved"] = resolved,
                ["refreshMs"] = sw.ElapsedMilliseconds,
                ["domain"] = CompileWatch.Domain,
                ["compileStarted"] = CompileWatch.Started,
                ["compileFinished"] = CompileWatch.Finished,
                ["isCompiling"] = CompileWatch.Compiling,
                ["compileDeferred"] = CompileWatch.Deferred,
                ["isPlaying"] = EditorApplication.isPlaying,
            };
        }

        // ---------- no-eval: tắt mọi đường chạy code do AI gửi tới cho một project ----------
        // Library/UnityLab/no-eval của project chính (clone của Multiplayer Play Mode đọc file của project chính, cùng token). Chặn mọi lệnh
        // nạp / chạy assembly gửi tới: evalrun, watch, trace (biểu thức biên dịch sẵn), hotpatch / hotmessages (bản vá + kiểu mới NewTypes: code
        // tùy ý, kể cả vá chính bridge), và menu (ExecuteMenuItem, Pipeline/Bridge.cs). Gỡ bản vá (hotpatch rỗng) vẫn cho: chỉ trả code gốc.
        // compile khi đó tự biên dịch đủ (client coi lỗi áp bản vá như không vá được).
        internal static string NoEvalFile => Path.Combine(Mppm.MainLabDir, "no-eval");
        internal static bool EvalDisabled => File.Exists(NoEvalFile) || (Mppm.IsClone && File.Exists(Path.Combine("Library", "UnityLab", "no-eval")));
        internal static string NoEvalMessage(string what) =>
            what + " is disabled for this project: running code sent by AI agents is turned off (" + NoEvalFile.Replace('\\', '/') + "); use compile (full compile) instead";

        internal static bool LoadsCode(string cmd, Dictionary<string, object> a)
        {
            switch (cmd)
            {
                case "evalrun":
                case "evalfast":
                    return true;
                case "watch":
                    // đọc / hủy phiên watch đang có không chạy code mới
                    return !(Flag(a, "cancel") || Flag(a, "read"));
                case "trace":
                {
                    string action = a != null && a.TryGetValue("action", out var av) ? Convert.ToString(av) : "";
                    return !(action == "stop" || action == "read" || Flag(a, "cancel") || Flag(a, "read"));
                }
                case "hotmessages":
                    // danh sách rỗng = gỡ hết message của bản vá
                    return a != null && a.TryGetValue("messages", out var mv) && mv is List<object> ml && ml.Count > 0;
                case "hotpatch":
                    bool hasPatches = a != null && a.TryGetValue("patches", out var pv) && pv is List<object> pl && pl.Count > 0;
                    bool hasTypes = a != null && a.TryGetValue("newTypes", out var nv) && nv is List<object> nl && nl.Count > 0;
                    return hasPatches || hasTypes;
                default:
                    return false;
            }
        }

        static bool Flag(Dictionary<string, object> a, string k) =>
            a != null && a.TryGetValue(k, out var v) && (v is bool b ? b : string.Equals(Convert.ToString(v), "true", StringComparison.OrdinalIgnoreCase));

        internal static Dictionary<string, object> Err(string message) =>
            new Dictionary<string, object> { ["ok"] = false, ["error"] = message };
    }
}
