// eval (phía Unity): chạy đoạn C# do tools/hotpatch biên dịch sẵn (POST /evalrun { dll, pdb?, type }).
// Chạy trên luồng chính của Editor, cả lúc Play, không nạp lại domain. Được dùng private của mọi kiểu (bit skip_visibility, như
// hot reload). Trả giá trị (chữ dễ đọc), kiểu, và các log phát sinh trong lúc chạy.
// Tắt cho một project: tạo file Library/UnityLab/no-eval.
// Lưu ý: code chạy thật trong Editor (vòng lặp vô hạn sẽ treo Editor, xóa asset là xóa thật).
using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using UnityEditor;
using UnityEngine;
using Assembly = System.Reflection.Assembly;

namespace UnityLab
{
    internal static class Eval
    {
        public static Dictionary<string, object> Run(Dictionary<string, object> a)
        {
            if (Commands.EvalDisabled) return Commands.Err(Commands.NoEvalMessage("eval")); // Commands.Run cũng chặn; giữ ở đây phòng gọi thẳng
            return InvokeMethod(Load(a));
        }

        // Đường nhanh qua kênh nhị phân ULB1: nhận thẳng byte[] DLL + PDB đã băm sẵn ở luồng TCP (0 Base64, 0 Json.Parse payload lớn)
        internal static Dictionary<string, object> RunBytes(string type, byte[] dll, byte[] pdb, string preHash)
        {
            if (Commands.EvalDisabled) return Commands.Err(Commands.NoEvalMessage("eval"));
            return InvokeMethod(LoadBytes(type, dll, pdb, preHash));
        }

        // Đường cực nhanh không nạp Assembly / không qua Roslyn cho biểu thức đọc thuộc tính UnityEngine / UnityEditor phổ biến
        public static Dictionary<string, object> FastRun(Dictionary<string, object> a)
        {
            if (Commands.EvalDisabled) return Commands.Err(Commands.NoEvalMessage("eval"));
            string raw = a != null && a.TryGetValue("code", out var cv) ? Convert.ToString(cv) : "";
            if (!TryFastEvalValue(raw, out object val, out long ms))
                return new Dictionary<string, object> { ["ok"] = true, ["fast"] = false };
            return new Dictionary<string, object>
            {
                ["ok"] = true, ["fast"] = true, ["ms"] = ms, ["logs"] = new List<object>(),
                ["type"] = val?.GetType().FullName ?? "null",
                ["result"] = Show(val, 0),
            };
        }

        static bool TryFastEvalValue(string raw, out object val, out long ms)
        {
            val = null; ms = 0;
            if (string.IsNullOrWhiteSpace(raw)) return false;
            string s = raw.Trim();
            if (s.StartsWith("return ", StringComparison.Ordinal)) s = s.Substring(7).Trim();
            if (s.EndsWith(";", StringComparison.Ordinal)) s = s.Substring(0, s.Length - 1).Trim();
            if (s.IndexOf('\n') >= 0 || s.IndexOf(';') >= 0) return false;
            if (s.StartsWith("UnityEngine.SceneManagement.", StringComparison.Ordinal)) s = s.Substring(28);
            else if (s.StartsWith("UnityEngine.", StringComparison.Ordinal)) s = s.Substring(12);
            else if (s.StartsWith("UnityEditor.", StringComparison.Ordinal)) s = s.Substring(12);
            var sw = System.Diagnostics.Stopwatch.StartNew();
            switch (s)
            {
                case "Time.frameCount": val = Time.frameCount; break;
                case "Time.time": val = Time.time; break;
                case "Time.unscaledTime": val = Time.unscaledTime; break;
                case "Time.deltaTime": val = Time.deltaTime; break;
                case "Time.timeScale": val = Time.timeScale; break;
                case "Time.realtimeSinceStartup": val = Time.realtimeSinceStartup; break;
                case "Application.isPlaying": val = Application.isPlaying; break;
                case "Application.unityVersion": val = Application.unityVersion; break;
                case "Application.platform": val = Application.platform; break;
                case "Application.targetFrameRate": val = Application.targetFrameRate; break;
                case "Screen.width": val = Screen.width; break;
                case "Screen.height": val = Screen.height; break;
                case "Screen.dpi": val = Screen.dpi; break;
                case "Screen.safeArea": val = Screen.safeArea; break;
                case "EditorApplication.isPlaying": val = EditorApplication.isPlaying; break;
                case "EditorApplication.isPaused": val = EditorApplication.isPaused; break;
                case "EditorApplication.isCompiling": val = EditorApplication.isCompiling; break;
                case "SceneManager.GetActiveScene().name": val = UnityEngine.SceneManagement.SceneManager.GetActiveScene().name; break;
                case "SceneManager.GetActiveScene().path": val = UnityEngine.SceneManagement.SceneManager.GetActiveScene().path; break;
                case "SceneManager.GetActiveScene().buildIndex": val = UnityEngine.SceneManagement.SceneManager.GetActiveScene().buildIndex; break;
                case "SceneManager.sceneCount": val = UnityEngine.SceneManagement.SceneManager.sceneCount; break;
                default: return false;
            }
            ms = sw.ElapsedMilliseconds;
            return true;
        }

        static Dictionary<string, object> InvokeMethod(MethodInfo run)
        {
            var logs = new List<object>();
            int droppedLogs = 0;
            const int MaxLogs = 500;
            Application.LogCallback cb = (msg, stack, type) =>
            {
                if (logs.Count < MaxLogs) logs.Add(type == LogType.Log ? msg : type.ToString().ToLowerInvariant() + ": " + msg);
                else droppedLogs++;
            };
            var sw = System.Diagnostics.Stopwatch.StartNew();
            object value = null;
            Exception error = null;
            Application.logMessageReceived += cb;
            try { value = run.Invoke(null, null); }
            catch (TargetInvocationException e) { error = e.InnerException ?? e; }
            catch (Exception e) { error = e; }
            finally { Application.logMessageReceived -= cb; }
            var r = new Dictionary<string, object> { ["ms"] = sw.ElapsedMilliseconds, ["logs"] = logs };
            if (droppedLogs > 0) r["droppedLogs"] = droppedLogs;
            if (error != null)
            {
                r["ok"] = false;
                r["error"] = error.GetType().Name + ": " + error.Message;
                r["stack"] = string.Join("\n", (error.StackTrace ?? "").Split('\n').Take(12));
                return r;
            }
            r["ok"] = true;
            r["type"] = value?.GetType().FullName ?? "null";
            r["result"] = Show(value, 0);
            return r;
        }

        // Assembly nạp vào domain thì không gỡ được tới lần nạp lại domain. Chờ điều kiện (scenario: wait until) gửi lại đúng một bản
        // biên dịch nhiều lần: nhớ hàm theo nội dung DLL, khỏi nạp thêm một assembly mỗi lần hỏi.
        static readonly Dictionary<string, MethodInfo> Loaded = new Dictionary<string, MethodInfo>();

        internal static MethodInfo Load(Dictionary<string, object> a)
        {
            string b64 = (string)a["dll"], type = (string)a["type"];
            string key = type + ":" + b64.Length + ":" + AtomicFile.StableHash(b64); // băm 32-bit trùng thì chạy nhầm đoạn đã nạp
            if (Loaded.TryGetValue(key, out var cached)) return cached;
            var dll = Convert.FromBase64String(b64);
            byte[] pdb = a.TryGetValue("pdb", out var pv) && pv is string ps && ps != "" ? Convert.FromBase64String(ps) : null;
            return LoadCompiled(key, type, dll, pdb);
        }

        internal static MethodInfo LoadBytes(string type, byte[] dll, byte[] pdb, string preHash)
        {
            string key = type + ":" + (dll?.Length ?? 0) + ":" + (preHash ?? "0");
            if (Loaded.TryGetValue(key, out var cached)) return cached;
            return LoadCompiled(key, type, dll, pdb);
        }

        static MethodInfo LoadCompiled(string key, string type, byte[] dll, byte[] pdb)
        {
            var asm = pdb != null && pdb.Length > 0 ? Assembly.Load(dll, pdb) : Assembly.Load(dll);
            foreach (var t in asm.GetTypes())
                foreach (var m in t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly).Cast<MethodBase>()
                             .Concat(t.GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly)))
                    if (!m.IsAbstract && HotPatch.Visibility.Ready)
                    {
                        if (!m.ContainsGenericParameters) HotPatch.Visibility.Skip(m);
                        else try { HotPatch.Visibility.Skip(m); } catch (Exception ex) { LabDebug.Swallow("Eval.SkipGeneric", ex); }
                    }
            var run = asm.GetType(type, true).GetMethod("__Run", BindingFlags.Public | BindingFlags.Static);
            if (Loaded.Count > 200) Loaded.Clear();
            Loaded[key] = run;
            return run;
        }

        // giá trị -> chữ dễ đọc: Object của Unity kèm đường dẫn, danh sách thì từng phần tử (tối đa 100)
        internal static string Show(object v, int depth)
        {
            switch (v)
            {
                case null: return "null";
                case string s: return depth == 0 ? s : PsAssistant.UI.Editor.Json.Write(s);
                case UnityEngine.Object o: return Describe(o);
                case IFormattable f: return f.ToString(null, CultureInfo.InvariantCulture);
                case IDictionary d when depth < 2:
                {
                    var items = new List<string>();
                    foreach (DictionaryEntry e in d)
                    {
                        if (items.Count >= 100) { items.Add($"… (+{d.Count - 100})"); break; }
                        items.Add(Show(e.Key, depth + 1) + ": " + Show(e.Value, depth + 1));
                    }
                    return "{" + (depth == 0 ? "\n  " + string.Join("\n  ", items) + "\n" : string.Join(", ", items)) + "}";
                }
                case IEnumerable e when depth < 2:
                {
                    var items = new List<string>();
                    int n = 0;
                    const int MaxCountScan = 10000;
                    int knownTotal = e is ICollection col ? col.Count : -1;
                    bool capped = false;
                    foreach (var x in e)
                    {
                        if (n < 100) items.Add(Show(x, depth + 1));
                        n++;
                        if (knownTotal >= 0 && n >= 100) { n = knownTotal; break; }
                        if (n >= MaxCountScan) { capped = true; break; }
                    }
                    if (n > 100) items.Add(capped ? $"… (+{n - 100}+)" : $"… (+{n - 100})");
                    string countLabel = capped ? $"{n}+ items" : $"{n} items";
                    return depth == 0 ? $"[{countLabel}]" + (items.Count > 0 ? "\n  " + string.Join("\n  ", items) : "") : "[" + string.Join(", ", items) + "]";
                }
                default: return v.ToString();
            }
        }

        static string Describe(UnityEngine.Object o)
        {
            if (o == null) return "null (destroyed)";
            string asset = AssetDatabase.GetAssetPath(o);
            if (o is GameObject go) return "GameObject " + (asset != "" ? asset : Target.PathOf(go) + (go.scene.IsValid() ? $" ({go.scene.name})" : ""));
            if (o is Component c) return o.GetType().Name + " on " + (asset != "" ? asset + ":" : "") + Target.PathOf(c.gameObject);
            return o.GetType().Name + " " + (asset != "" ? asset + (AssetDatabase.IsMainAsset(o) ? "" : ":" + o.name) : "\"" + o.name + "\"");
        }
    }

    // Play do bridge bật: cho game chạy cả khi cửa sổ Unity không được focus (AI luôn làm việc như vậy). Chỉ đổi giá trị lúc chạy
    // (Application.runInBackground), không đổi Player Settings; hết Play là thôi.
    // Cũng giữ Ready (status.playReady): đã vào Play hẳn (scene đã tải, Awake / OnEnable đã chạy). isPlaying bật từ lúc BẮT ĐẦU chuyển,
    // trước khi nạp domain và tải scene, nên phía gọi chờ Ready rồi thêm vài frame (status.frame) cho Start chạy.
    [InitializeOnLoad]
    internal static class PlayBackground
    {
        const string Key = "UnityLab.PlayInBackground";
        // SessionState sống qua nạp lại domain: domain nạp lại GIỮA lúc Play (biên dịch lúc Play) thì không có EnteredPlayMode nữa
        const string ReadyKey = "UnityLab.PlayReady";

        // chỉ gọi trên luồng chính
        internal static bool Ready => EditorApplication.isPlaying && SessionState.GetBool(ReadyKey, false);

        static PlayBackground()
        {
            if (!BridgeServer.ShouldRun()) return;
            EditorApplication.playModeStateChanged += s =>
            {
                if (s == PlayModeStateChange.EnteredPlayMode) SessionState.SetBool(ReadyKey, true);
                else SessionState.EraseBool(ReadyKey);
                if (s == PlayModeStateChange.EnteredPlayMode && SessionState.GetBool(Key, false)) Application.runInBackground = true;
                if (s == PlayModeStateChange.EnteredEditMode) SessionState.EraseBool(Key);
            };
        }

        public static void Mark(bool on) => SessionState.SetBool(Key, on);
    }

    // Hạn tự thoát Play khi scenario giữ Play mở sau bước hỏng: nếu agent dừng / chết tiến trình CLI hoặc người dùng chuyển việc
    // mà không có lệnh UnityLab nào tới bridge trong khoảng idleMs (mặc định 10 phút), tự thoát Play trên luồng chính để không giam Editor.
    [InitializeOnLoad]
    internal static class PlayKeepLease
    {
        const string IdleMsKey = "UnityLab.KeepPlayIdleMs";
        const string LastTicksKey = "UnityLab.KeepPlayLastTicks";
        const int MinIdleMs = 200;
        const int MaxIdleMs = 24 * 3600 * 1000;

        static long idleTicks;
        static long lastCommandTicks;

        static PlayKeepLease()
        {
            if (!BridgeServer.ShouldRun()) return;
            int savedIdleMs = SessionState.GetInt(IdleMsKey, 0);
            long.TryParse(SessionState.GetString(LastTicksKey, "0"), NumberStyles.Integer, CultureInfo.InvariantCulture, out long savedLast);
            if (savedIdleMs > 0 && (EditorApplication.isPlaying || EditorApplication.isPlayingOrWillChangePlaymode))
            {
                System.Threading.Interlocked.Exchange(ref idleTicks, TimeSpan.FromMilliseconds(savedIdleMs).Ticks);
                System.Threading.Interlocked.Exchange(ref lastCommandTicks, savedLast > 0 ? savedLast : DateTime.UtcNow.Ticks);
            }
            else if (savedIdleMs > 0)
            {
                ClearSessionState();
            }

            AssemblyReloadEvents.beforeAssemblyReload += () =>
            {
                if (System.Threading.Interlocked.Read(ref idleTicks) > 0)
                    SessionState.SetString(LastTicksKey, System.Threading.Interlocked.Read(ref lastCommandTicks).ToString(CultureInfo.InvariantCulture));
            };
            EditorApplication.playModeStateChanged += s =>
            {
                if (s == PlayModeStateChange.ExitingPlayMode || s == PlayModeStateChange.EnteredEditMode)
                    Clear();
            };
        }

        // Gọi từ luồng HTTP mỗi khi có lệnh UnityLab thật (trừ /peek, /alive chỉ chẩn đoán thụ động).
        public static void Touch()
        {
            if (System.Threading.Interlocked.Read(ref idleTicks) > 0)
                System.Threading.Interlocked.Exchange(ref lastCommandTicks, DateTime.UtcNow.Ticks);
        }

        public static Dictionary<string, object> Arm(int reqIdleMs)
        {
            if (reqIdleMs <= 0)
            {
                Clear();
                return new Dictionary<string, object> { ["ok"] = true, ["active"] = false, ["idleMs"] = 0 };
            }
            if (!EditorApplication.isPlaying && !EditorApplication.isPlayingOrWillChangePlaymode)
            {
                Clear();
                return new Dictionary<string, object> { ["ok"] = false, ["active"] = false, ["error"] = "Unity is not in Play mode" };
            }
            int clamped = Math.Max(MinIdleMs, Math.Min(MaxIdleMs, reqIdleMs));
            long now = DateTime.UtcNow.Ticks;
            System.Threading.Interlocked.Exchange(ref lastCommandTicks, now);
            System.Threading.Interlocked.Exchange(ref idleTicks, TimeSpan.FromMilliseconds(clamped).Ticks);
            SessionState.SetInt(IdleMsKey, clamped);
            SessionState.SetString(LastTicksKey, now.ToString(CultureInfo.InvariantCulture));
            return new Dictionary<string, object> { ["ok"] = true, ["active"] = true, ["idleMs"] = clamped };
        }

        public static void Clear()
        {
            System.Threading.Interlocked.Exchange(ref idleTicks, 0);
            System.Threading.Interlocked.Exchange(ref lastCommandTicks, 0);
            ClearSessionState();
        }

        static void ClearSessionState()
        {
            try
            {
                SessionState.EraseInt(IdleMsKey);
                SessionState.EraseString(LastTicksKey);
            }
            catch (Exception ex) { LabDebug.Swallow("Eval.ClearSessionState", ex); }
        }

        public static int RemainingMs()
        {
            long idle = System.Threading.Interlocked.Read(ref idleTicks);
            if (idle <= 0) return 0;
            long elapsed = DateTime.UtcNow.Ticks - System.Threading.Interlocked.Read(ref lastCommandTicks);
            long rem = (idle - elapsed) / TimeSpan.TicksPerMillisecond;
            return rem > 0 ? (int)Math.Min(int.MaxValue, rem) : 1;
        }

        public static void Tick()
        {
            long idle = System.Threading.Interlocked.Read(ref idleTicks);
            if (idle <= 0) return;
            if (!EditorApplication.isPlaying && !EditorApplication.isPlayingOrWillChangePlaymode)
            {
                Clear();
                return;
            }
            if (BridgeServer.IsBusyWithCommand)
            {
                System.Threading.Interlocked.Exchange(ref lastCommandTicks, DateTime.UtcNow.Ticks);
                return;
            }
            long now = DateTime.UtcNow.Ticks;
            long last = System.Threading.Interlocked.Read(ref lastCommandTicks);
            if (now - last < idle) return;

            long expiredMs = idle / TimeSpan.TicksPerMillisecond;
            Clear();
            if (EditorApplication.isPaused) EditorApplication.isPaused = false;
            EditorApplication.isPlaying = false;
            try
            {
                string durEn = FormatIdle(expiredMs, vi: false);
                string durVi = FormatIdle(expiredMs, vi: true);
                Activity.Add(ActivityLevel.Info, "Unity",
                    Lang.L($"Auto-exited kept Play mode ({durEn} idle)", $"Tự thoát Play đã giữ ({durVi} không có lệnh)"),
                    Lang.L("Scenario kept Play mode open after a failed step, and no UnityLab command arrived before the timeout.",
                           "Scenario giữ Play mở sau bước hỏng, nhưng không có lệnh UnityLab nào tới trước khi hết hạn."),
                    kind: "cmd");
            }
            catch (Exception ex) { LabDebug.Swallow("Eval.PlayKeepActivity", ex); }
        }

        static string FormatIdle(long ms, bool vi)
        {
            if (ms >= 60000)
            {
                double m = ms / 60000.0;
                string num = Math.Abs(m - Math.Round(m)) < 0.005
                    ? ((long)Math.Round(m)).ToString(CultureInfo.InvariantCulture)
                    : m.ToString("0.##", CultureInfo.InvariantCulture);
                return vi ? $"{num} phút" : $"{num} min";
            }
            if (ms >= 1000)
            {
                double s = ms / 1000.0;
                string num = Math.Abs(s - Math.Round(s)) < 0.05
                    ? ((long)Math.Round(s)).ToString(CultureInfo.InvariantCulture)
                    : s.ToString("0.#", CultureInfo.InvariantCulture);
                return vi ? $"{num} giây" : $"{num} s";
            }
            return $"{ms} ms";
        }
    }
}
