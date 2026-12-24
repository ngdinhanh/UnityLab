// Lệnh test: chạy Unity Test Framework (EditMode / PlayMode) theo bộ lọc, ghi kết quả ra Library/UnityLab/tests/<id>.json
// (tools/client.mjs chờ file đó). Assembly riêng, chỉ biên dịch khi game có com.unity.test-framework (versionDefines +
// defineConstraints): game không có gói thì phần còn lại của bridge vẫn biên dịch. Callback đăng ký lại mỗi lần nạp domain
// (PlayMode test vào Play và nạp lại domain giữa chừng); id lượt chạy giữ trong SessionState để chỉ ghi kết quả lượt do bridge mở.
using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using PsAssistant.UI.Editor;
using UnityEditor;
using UnityEditor.TestTools.TestRunner.Api;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace UnityLab
{
    [InitializeOnLoad]
    internal static class TestRun
    {
        const string RunKey = "UnityLab.TestRun";
        const string StartKey = "UnityLab.TestRunStart";

        static TestRunnerApi cachedApi;
        static bool callbacksRegistered;

        static TestRunnerApi Api()
        {
            if (cachedApi == null)
            {
                cachedApi = ScriptableObject.CreateInstance<TestRunnerApi>();
                cachedApi.hideFlags = HideFlags.HideAndDontSave;
            }
            return cachedApi;
        }

        static void EnsureRegistered()
        {
            if (callbacksRegistered) return;
            callbacksRegistered = true;
            Api().RegisterCallbacks(new Callbacks());
        }

        static TestRun()
        {
            if (!BridgeServer.ShouldRun()) return;
            Commands.TestRunner = Start;
            // Tránh tạo ScriptableObject<TestRunnerApi> ở mọi lần nạp domain khi không có test đang chạy:
            // chỉ đăng ký ngay sau reload nếu đang có một lượt PlayMode test dở dang (RunKey còn giữ ID).
            if (!string.IsNullOrEmpty(SessionState.GetString(RunKey, "")))
                EnsureRegistered();
            AssemblyReloadEvents.beforeAssemblyReload += () =>
            {
                callbacksRegistered = false;
                if (cachedApi != null) { UnityEngine.Object.DestroyImmediate(cachedApi); cachedApi = null; }
            };
        }

        static string Dir => Path.GetFullPath(Path.Combine("Library", "UnityLab", "tests"));

        // {mode?: "edit" | "play", filter?: regex tên đầy đủ, names?: [tên đầy đủ], category?, assembly?} -> {id, file}
        static Dictionary<string, object> Start(Dictionary<string, object> a)
        {
            // client bỏ chờ một lượt treo: xóa dấu lượt đang chạy (không thì lượt sau bị từ chối 30 phút) và thoát Play để Editor dùng tiếp
            if (Json.S(a, "cancel", "false").ToLowerInvariant() == "true")
            {
                string was = SessionState.GetString(RunKey, "");
                SessionState.EraseString(RunKey);
                bool stop = EditorApplication.isPlaying;
                if (stop) EditorApplication.isPlaying = false;
                return new Dictionary<string, object> { ["ok"] = true, ["cancelled"] = was, ["stoppedPlay"] = stop };
            }
            if (EditorApplication.isPlaying) return Commands.Err("in Play mode: stop Play before running tests");
            if (EditorUtility.scriptCompilationFailed) return Commands.Err("Unity has compile errors: fix them before running tests");
            string pending = SessionState.GetString(RunKey, "");
            long started = long.TryParse(SessionState.GetString(StartKey, "0"), out var t) ? t : 0;
            if (pending != "" && DateTime.UtcNow.Ticks - started < TimeSpan.FromMinutes(30).Ticks)
                return Commands.Err("another test run is in progress (" + pending + "): wait for it to finish");
            for (int i = 0; i < SceneManager.sceneCount; i++)
            {
                var sc = SceneManager.GetSceneAt(i);
                if (sc.isDirty)
                    return Commands.Err($"scene {(sc.path == "" ? sc.name : sc.path)} has unsaved changes: save or discard them before running tests (otherwise Test Runner opens a prompt dialog)");
            }
            string mode = Json.S(a, "mode", "edit").ToLowerInvariant();
            var filter = new Filter
            {
                testMode = mode.StartsWith("play") ? TestMode.PlayMode : TestMode.EditMode,
                groupNames = Arr(a, "filter"),
                testNames = Arr(a, "names"),
                categoryNames = Arr(a, "category"),
                assemblyNames = Arr(a, "assembly"),
            };
            string id = Guid.NewGuid().ToString("N").Substring(0, 12);
            Directory.CreateDirectory(Dir);
            SessionState.SetString(RunKey, id);
            SessionState.SetString(StartKey, DateTime.UtcNow.Ticks.ToString(CultureInfo.InvariantCulture));
            // PlayMode test cũng vào Play nhanh (không domain reload, static của game reset như sau reload), trừ khi fresh: true
            Dictionary<string, object> fast = null;
            // cảnh khởi động của game (playModeStartScene) thay mất cảnh test của Test Runner -> test treo: tạm bỏ (StartScene)
            string startScene = null;
            try
            {
                if (filter.testMode == TestMode.PlayMode)
                {
                    fast = FastPlay.Prepare(Json.S(a, "fresh", "false").ToLowerInvariant() == "true");
                    startScene = StartScene.Suspend();
                }
                EnsureRegistered();
                Api().Execute(new ExecutionSettings(filter));
            }
            catch
            {
                SessionState.EraseString(RunKey);
                SessionState.EraseString(StartKey);
                if (startScene != null) StartScene.Resume();
                throw;
            }
            var r = new Dictionary<string, object>
            {
                ["ok"] = true,
                ["id"] = id,
                ["file"] = Path.Combine(Dir, id + ".json").Replace('\\', '/'),
                ["mode"] = filter.testMode.ToString(),
            };
            if (fast != null) foreach (var kv in fast) r[kv.Key] = kv.Value;
            if (startScene != null) r["startSceneSkipped"] = startScene;
            return r;
        }

        static string[] Arr(Dictionary<string, object> a, string k)
        {
            if (!a.TryGetValue(k, out var v) || v == null) return null;
            if (v is string s) return s.Length > 0 ? new[] { s } : null;
            if (v is IEnumerable e) { var l = e.Cast<object>().Select(x => Convert.ToString(x, CultureInfo.InvariantCulture)).ToArray(); return l.Length > 0 ? l : null; }
            return new[] { Convert.ToString(v, CultureInfo.InvariantCulture) };
        }

        static string Trim(string s, int max) => string.IsNullOrEmpty(s) ? null : s.Length <= max ? s.TrimEnd() : s.Substring(0, max) + "…";

        // tiến độ cho client (<id>.progress.json): test nào đang chạy từ lúc nào, bao nhiêu test xong. Không có file = chưa test nào bắt đầu
        // (vd. Test Runner mất cảnh test, hộp thoại): client bỏ chờ sớm thay vì đợi hết giờ
        const string DoneKey = "UnityLab.TestRunDone";
        static long lastProgressMs;

        static void Progress(string current, bool force = false)
        {
            string id = SessionState.GetString(RunKey, "");
            if (id == "") return;
            long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (!force && nowMs - lastProgressMs < 150) return;
            lastProgressMs = nowMs;
            try
            {
                AtomicFile.WriteAllText(Path.Combine(Dir, id + ".progress.json"), Json.Write(new Dictionary<string, object>
                {
                    ["current"] = current,
                    ["since"] = nowMs,
                    ["finished"] = SessionState.GetInt(DoneKey, 0),
                }));
            }
            catch (Exception ex) { DebugSwallow("TestRun.Progress", ex); }
        }

        static void DebugSwallow(string tag, Exception ex)
        {
            if (Environment.GetEnvironmentVariable("UNITYLAB_DEBUG") == "1")
                Debug.LogWarning("[UnityLab] " + tag + ": " + ex.GetType().Name + ": " + ex.Message);
        }

        sealed class Callbacks : ICallbacks
        {
            public void RunStarted(ITestAdaptor testsToRun) { SessionState.SetInt(DoneKey, 0); Progress(null, force: true); }
            public void TestStarted(ITestAdaptor test) { if (!test.IsSuite) Progress(test.FullName); }
            public void TestFinished(ITestResultAdaptor result)
            {
                if (result.Test.IsSuite) return;
                SessionState.SetInt(DoneKey, SessionState.GetInt(DoneKey, 0) + 1);
                Progress(null);
            }

            public void RunFinished(ITestResultAdaptor result)
            {
                string id = SessionState.GetString(RunKey, "");
                if (id == "") return; // lượt người dùng tự mở trong cửa sổ Test Runner
                SessionState.EraseString(RunKey);
                // Khôi phục playModeStartScene kể cả khi PlayMode khớp 0 test (không bao giờ bắn EnteredPlayMode)
                StartScene.Resume();
                long start = long.TryParse(SessionState.GetString(StartKey, "0"), out var t) ? t : 0;
                var leaves = new List<ITestResultAdaptor>();
                Collect(result, leaves);
                var o = new Dictionary<string, object>
                {
                    ["ok"] = true,
                    ["id"] = id,
                    ["total"] = leaves.Count,
                    ["passed"] = leaves.Count(r => r.TestStatus == TestStatus.Passed),
                    ["failed"] = leaves.Count(r => r.TestStatus == TestStatus.Failed),
                    ["skipped"] = leaves.Count(r => r.TestStatus == TestStatus.Skipped),
                    ["inconclusive"] = leaves.Count(r => r.TestStatus == TestStatus.Inconclusive),
                    ["ms"] = start > 0 ? (DateTime.UtcNow.Ticks - start) / TimeSpan.TicksPerMillisecond : (long)(result.Duration * 1000),
                    // lỗi ở cấp bộ (OneTimeSetUp, không tìm thấy test...)
                    ["message"] = result.TestStatus == TestStatus.Failed ? Trim(result.Message, 2000) : null,
                    ["failures"] = leaves.Where(r => r.TestStatus == TestStatus.Failed).Take(50).Select(r => (object)new Dictionary<string, object>
                    {
                        ["name"] = r.FullName,
                        ["message"] = Trim(r.Message, 2000),
                        ["stack"] = Trim(r.StackTrace, 2000),
                        ["output"] = Trim(r.Output, 2000),
                        ["ms"] = (long)(r.Duration * 1000),
                    }).ToList(),
                    ["skippedTests"] = leaves.Where(r => r.TestStatus == TestStatus.Skipped || r.TestStatus == TestStatus.Inconclusive).Take(50)
                        .Select(r => (object)(r.FullName + (string.IsNullOrEmpty(r.Message) ? "" : ": " + r.Message.Trim()))).ToList(),
                    ["passedTests"] = leaves.Where(r => r.TestStatus == TestStatus.Passed).Take(300).Select(r => (object)r.FullName).ToList(),
                };
                Directory.CreateDirectory(Dir);
                AtomicFile.WriteAllText(Path.Combine(Dir, id + ".json"), Json.Write(o));

                // nhật ký của cửa sổ trạng thái
                try
                {
                    int total = leaves.Count, passed = (int)o["passed"], failed = (int)o["failed"], skipped = (int)o["skipped"] + (int)o["inconclusive"];
                    string title = Lang.L($"Tests: {passed}/{total} passed", $"Test: {passed}/{total} qua") + (failed > 0 ? Lang.L($", {failed} failed", $", {failed} lỗi") : "")
                                   + (skipped > 0 ? Lang.L($", {skipped} skipped", $", {skipped} bỏ qua") : "");
                    var lines = leaves.Where(r => r.TestStatus == TestStatus.Failed).Take(20)
                        .Select(r => r.FullName + (string.IsNullOrEmpty(r.Message) ? "" : ": " + r.Message.Trim().Split('\n')[0]));
                    string detail = failed > 0 ? string.Join("\n", lines) : total == 0 ? "no tests match the filter" : null;
                    if (failed == 0 && total == 0 && o["message"] is string msg) detail = msg;
                    Activity.Add(failed > 0 ? ActivityLevel.Error : total == 0 ? ActivityLevel.Warn : ActivityLevel.Ok, "AI", title, detail, (long)o["ms"]);
                }
                catch (Exception ex) { DebugSwallow("TestRun.RunFinished.activity", ex); }
            }

            static void Collect(ITestResultAdaptor r, List<ITestResultAdaptor> into)
            {
                if (r.HasChildren) { foreach (var c in r.Children) Collect(c, into); return; }
                if (!r.Test.IsSuite) into.Add(r);
            }
        }
    }
}
