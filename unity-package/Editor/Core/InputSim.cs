// input / time: AI tự chơi thử lúc Play.
//   input { action: "tap" | "drag" | "swipe" | "scroll" | "down" | "move" | "up", at? | from? / to?, delta?: [dx, dy], frames?, hold? }
//     Vị trí: đường dẫn GameObject (tâm của RectTransform / Renderer / Collider trên màn hình), [x, y] pixel (gốc dưới trái, như
//     Input.mousePosition), hoặc { "path": ..., "offset": [dx, dy] }. Đi qua EventSystem thật (Runtime/SimPointer.cs: thay BaseInput),
//     nên Button, kéo thả, ScrollRect, IPointer*Handler, PhysicsRaycaster nhận như người bấm. Trả ngay số khung hình đã xếp hàng; phía gọi
//     chờ status.frame. Code game đọc thẳng UnityEngine.Input (Input Manager cũ) không thấy input giả.
//   time { pause?: bool, step?: n, scale?: số }   tạm dừng / chạy đúng n khung hình rồi dừng / Time.timeScale (chỉ lúc Play, hết Play là thôi)
//   time { fixed: fps, seed?, hold?: bool, advance?: n }   fixed: mỗi khung đúng 1 / fps giây game; hold: game đứng yên giữa các lệnh; advance:
//     chạy đúng n khung rồi dừng (Core/Hold.cs). step lúc fixed cũng đi đường này (EditorApplication.Step tiến 0,02 s mỗi khung bất kể fixed)
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using UnityEditor;
using UnityEngine;
#if UNITYLAB_UGUI
using UnityEngine.EventSystems;
#endif

#if UNITYLAB_SAT_UGUI
using UnityLab;
namespace UnityLab.SatUgui
#else
namespace UnityLab
#endif
{
#if UNITYLAB_SAT_UGUI
    [InitializeOnLoad]
    internal static class InputSimHook
    {
        static InputSimHook() => UguiHooks.InputSimRun = InputSim.Input;
    }
#endif

    internal static class InputSim
    {
        static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        public static Dictionary<string, object> Input(Dictionary<string, object> a)
        {
            if (!EditorApplication.isPlaying) return Commands.Err("input only works in Play mode (run play first)");
            string action = S(a, "action", "tap").ToLowerInvariant();
#if !UNITYLAB_SAT_UGUI
            FlightRecorder.RecordInput(action + (a.TryGetValue("at", out var _at) && _at != null ? " " + _at : a.TryGetValue("path", out var _pt) && _pt != null ? " " + _pt : a.TryGetValue("name", out var _nm) && _nm != null ? " " + _nm : ""));
#endif
            if (action == "inputaction" || action == "trigger")
            {
                int hf = Math.Max(1, I(a, "hold", I(a, "frames", 2)));
                var res = SimInputSystem.TriggerAction(S(a, "name", S(a, "inputAction", "")), Get(a, "value"), hf);
                if (res.TryGetValue("ok", out var okv) && okv is bool okb && okb) Hold.Need(hf + 2);
                return res;
            }
            if (action == "gamepad")
            {
                int hf = Math.Max(1, I(a, "hold", I(a, "frames", 2)));
                Vector2? ls = Get(a, "leftStick") != null ? Vec(Get(a, "leftStick"), "leftStick") : (Vector2?)null;
                Vector2? rs = Get(a, "rightStick") != null ? Vec(Get(a, "rightStick"), "rightStick") : (Vector2?)null;
                float? lt = Get(a, "leftTrigger") != null ? F(a, "leftTrigger", 0f) : (float?)null;
                float? rt = Get(a, "rightTrigger") != null ? F(a, "rightTrigger", 0f) : (float?)null;
                var res = SimInputSystem.QueueGamepad(S(a, "button", null), ls, rs, lt, rt, hf);
                if (res.TryGetValue("ok", out var okv) && okv is bool okb && okb) Hold.Need(hf + 2);
                return res;
            }
            // UI Toolkit target (ui:...) hoặc gõ vào UI Toolkit TextField đang focus: hoạt động cả khi không có EventSystem / com.unity.ugui
            if (TryDispatchUiToolkit(action, a, out var uitkRes))
                return uitkRes;
#if !UNITYLAB_UGUI
            if (UguiHooks.InputSimRun != null)
            {
                return UguiHooks.InputSimRun(a);
            }
            if (TryDispatchUiToolkitByPoint(action, a, out var uitkPtRes))
                return uitkPtRes;
            if (SimInputSystem.IsAvailable && (action == "tap" || action == "click" || action == "down" || action == "up" || action == "scroll"))
                return DirectNewInputPointer(a, action);
            return Commands.Err("input needs the com.unity.ugui package (EventSystem), UI Toolkit, or New Input System");
#else
            if (action == "type")
                return TypeText(a);
            var es = EventSystem.current;
            if (es == null)
            {
                if (TryDispatchUiToolkitByPoint(action, a, out var uitkPtRes))
                    return uitkPtRes;
                if (SimInputSystem.IsAvailable && (action == "tap" || action == "click" || action == "down" || action == "up" || action == "scroll"))
                    return DirectNewInputPointer(a, action);
                return Commands.Err("the running scene has no EventSystem (UI won't receive clicks); add one with edit: {op: \"create\", path: \"EventSystem\", components: [\"EventSystem\", \"StandaloneInputModule\"]}");
            }
            var sim = SimPointer.Install(es);
            int btn = ParseButton(S(a, "button", "left"));
            int frames = Math.Max(1, I(a, "frames", action == "drag" || action == "pinch" ? 10 : 5)), hold = Math.Max(1, I(a, "hold", 1));
            Vector2 from, to;
            var r = new Dictionary<string, object> { ["ok"] = true, ["action"] = action };
            int n0 = sim.Pending;
            switch (action)
            {
                case "tap":
                case "click":
                    from = Pos(Get(a, "at") ?? Get(a, "path"), "at");
                    sim.Enqueue(from, false, default, btn);
                    for (int i = 0; i < hold; i++) sim.Enqueue(from, true, default, btn);
                    sim.Enqueue(from, false, default, btn);
                    to = from;
                    break;
                case "drag":
                case "swipe":
                {
                    from = Pos(Get(a, "from") ?? Get(a, "at"), "from");
                    var dv = Get(a, "delta");
                    to = dv != null ? from + Vec(dv, "delta") : Pos(Get(a, "to"), "to");
                    sim.Enqueue(from, false, default, btn);
                    sim.Enqueue(from, true, default, btn);
                    for (int i = 1; i <= frames; i++) sim.Enqueue(Vector2.Lerp(from, to, i / (float)frames), true, default, btn);
                    for (int i = 1; i < hold; i++) sim.Enqueue(to, true, default, btn);
                    sim.Enqueue(to, false, default, btn);
                    break;
                }
                case "pinch":
                {
                    from = to = Get(a, "at") != null ? Pos(Get(a, "at"), "at") : new Vector2(Screen.width * 0.5f, Screen.height * 0.5f);
                    float d0 = F(a, "fromDistance", 120f), d1 = F(a, "toDistance", 240f);
                    Vector2 prevA = from - new Vector2(d0 * 0.5f, 0f), prevB = from + new Vector2(d0 * 0.5f, 0f);
                    for (int i = 0; i <= frames + 1; i++)
                    {
                        float t = Mathf.Clamp01(i / (float)frames);
                        float half = Mathf.Lerp(d0, d1, t) * 0.5f;
                        Vector2 pA = from - new Vector2(half, 0f), pB = from + new Vector2(half, 0f);
                        TouchPhase ph = i == 0 ? TouchPhase.Began : i > frames ? TouchPhase.Ended : TouchPhase.Moved;
                        var t0 = new Touch { fingerId = 0, position = pA, deltaPosition = pA - prevA, phase = ph };
                        var t1 = new Touch { fingerId = 1, position = pB, deltaPosition = pB - prevB, phase = ph };
                        sim.EnqueueTouches(new[] { t0, t1 }, from);
                        prevA = pA; prevB = pB;
                    }
                    break;
                }
                case "scroll":
                    from = to = Pos(Get(a, "at") ?? Get(a, "path"), "at");
                    sim.Enqueue(from, false, Vec(Get(a, "delta") ?? new List<object> { 0d, -1d }, "delta"), 0);
                    sim.Enqueue(from, false);
                    break;
                case "down":
                    from = to = Pos(Get(a, "at") ?? Get(a, "path"), "at");
                    sim.Enqueue(from, false, default, btn);
                    sim.Enqueue(from, true, default, btn);
                    break;
                case "move":
                {
                    from = sim.Position;
                    to = Pos(Get(a, "to") ?? Get(a, "at"), "to");
                    int keepMask = sim.Buttons;
                    for (int i = 1; i <= frames; i++) sim.EnqueueMask(Vector2.Lerp(from, to, i / (float)frames), keepMask);
                    break;
                }
                case "up":
                    from = to = Get(a, "at") != null ? Pos(Get(a, "at"), "at") : sim.Position;
                    sim.Enqueue(to, false);
                    break;
                default:
                    return Commands.Err("unknown action '" + action + "' (tap, drag, swipe, pinch, scroll, down, move, up, type, inputaction, gamepad)");
            }
            r["frames"] = sim.Pending - n0;
            r["startFrame"] = Time.frameCount;
            Hold.Need(sim.Pending - n0 + 2); // đang giữ (time { hold }): chạy đúng số khung thao tác cần (phía gọi chờ startFrame + frames + 2) rồi dừng
            r["from"] = new List<object> { (double)from.x, (double)from.y };
            r["to"] = new List<object> { (double)to.x, (double)to.y };
            r["screen"] = Screen.width + "x" + Screen.height;
            // object nằm dưới điểm bắt đầu / kết thúc (để AI biết mình đang chạm vào gì)
            string hitFrom = Hit(es, from);
            if (hitFrom == "(nothing)" && (action == "tap" || action == "click" || action == "scroll") && UiToolkitHelper.TryPickAtScreenPoint(from, out var uitkDoc, out var uitkVe))
            {
                var ures = UiToolkitHelper.HandleInput(action, a, uitkDoc, uitkVe, from);
                if (ures != null && ures.TryGetValue("hitFrom", out var uhf)) hitFrom = Convert.ToString(uhf, Inv);
            }
            r["hitFrom"] = hitFrom;
            if (to != from) r["hitTo"] = Hit(es, to);
            return r;
#endif
        }

        static bool TryDispatchUiToolkit(string action, Dictionary<string, object> a, out Dictionary<string, object> res)
        {
            res = null;
            if (action != "tap" && action != "click" && action != "type" && action != "scroll") return false;
            object atArg = Get(a, "at") ?? Get(a, "path");
            string tpath = atArg as string;
            Vector2 offset = Vector2.zero;
            if (atArg is Dictionary<string, object> td)
            {
                tpath = td.TryGetValue("path", out var tp) ? Convert.ToString(tp, Inv) : null;
                if (td.TryGetValue("offset", out var ov)) offset = Vec(ov, "at.offset");
            }
            if (UiToolkitHelper.IsUiToolkitPath(tpath))
            {
                if (!UiToolkitHelper.TryResolvePath(tpath, out var doc, out var ve))
                {
                    res = Commands.Err("UI Toolkit element not found: " + tpath);
                    return true;
                }
                var pt = UiToolkitHelper.PanelToScreenRect(ve).center + offset;
                res = UiToolkitHelper.HandleInput(action, a, doc, ve, pt);
                return res != null;
            }
            if (action == "type" && atArg == null && UiToolkitHelper.TryFindFocusedTextField(out var fdoc, out var fve))
            {
                res = UiToolkitHelper.HandleInput("type", a, fdoc, fve, Vector2.zero);
                return res != null;
            }
            return false;
        }

        static bool TryDispatchUiToolkitByPoint(string action, Dictionary<string, object> a, out Dictionary<string, object> res)
        {
            res = null;
            if (action != "tap" && action != "click" && action != "scroll") return false;
            object atArg = Get(a, "at") ?? Get(a, "path");
            if (!(atArg is List<object>)) return false;
            var pt = Vec(atArg, "at");
            if (!UiToolkitHelper.TryPickAtScreenPoint(pt, out var doc, out var ve)) return false;
            res = UiToolkitHelper.HandleInput(action, a, doc, ve, pt);
            return res != null;
        }

#if !UNITYLAB_SAT_UGUI
        // fixed / seed sống tới hết lần Play (thoát Play thì trả về: lần Play sau chạy theo thời gian thực như thường)
        [InitializeOnLoadMethod]
        static void ResetOnExit()
        {
            EditorApplication.playModeStateChanged += s =>
            {
                if (s == PlayModeStateChange.ExitingPlayMode || s == PlayModeStateChange.EnteredEditMode)
                {
                    Uncap(false);
                    SimInputSystem.CleanupDevices();
                    stepsLeft = 0;
                    stepping = false;
                    EditorApplication.update -= Step;
                }
            };
            AssemblyReloadEvents.beforeAssemblyReload += () =>
            {
                SimInputSystem.CleanupDevices();
                stepsLeft = 0;
                stepping = false;
                EditorApplication.update -= Step;
            };
        }
#endif

        // fixed: game hay đặt targetFrameRate = 60 / vSync: khi đó mỗi khung vẫn chờ đủ 1/60 s thực, không nhanh hơn thời gian thực -> bỏ giới hạn
        // trong lúc fixed, trả lại khi thôi / thoát Play
        // Giá trị gốc giữ ở SessionState: domain nạp lại giữa lúc Play (Recompile And Continue Playing) thì biến static mất, lúc thoát Play
        // không trả lại được (vSyncCount là cài đặt Quality của project).
        const string SavedTargetKey = "UnityLab.Uncap.Target", SavedVSyncKey = "UnityLab.Uncap.VSync", SavedQualityLevelKey = "UnityLab.Uncap.QualityLevel";
        internal static void Uncap(bool on)
        {
            bool saved = SessionState.GetInt(SavedTargetKey, int.MinValue) != int.MinValue;
            if (on && !saved)
            {
                SessionState.SetInt(SavedTargetKey, Application.targetFrameRate);
                SessionState.SetInt(SavedVSyncKey, QualitySettings.vSyncCount);
                SessionState.SetInt(SavedQualityLevelKey, QualitySettings.GetQualityLevel());
            }
            if (on) { Application.targetFrameRate = -1; QualitySettings.vSyncCount = 0; return; }
            Time.captureDeltaTime = 0;
            if (saved)
            {
                Application.targetFrameRate = SessionState.GetInt(SavedTargetKey, -1);
                int savedVSync = SessionState.GetInt(SavedVSyncKey, QualitySettings.vSyncCount);
                int savedQl = SessionState.GetInt(SavedQualityLevelKey, -1);
                int curQl = QualitySettings.GetQualityLevel();
                if (savedQl >= 0 && savedQl < QualitySettings.names.Length && savedQl != curQl)
                {
                    QualitySettings.SetQualityLevel(savedQl, false);
                    QualitySettings.vSyncCount = savedVSync;
                    QualitySettings.SetQualityLevel(curQl, false);
                }
                else
                {
                    QualitySettings.vSyncCount = savedVSync;
                }
                SessionState.EraseInt(SavedTargetKey);
                SessionState.EraseInt(SavedVSyncKey);
                SessionState.EraseInt(SavedQualityLevelKey);
            }
        }

        public static Dictionary<string, object> TimeCmd(Dictionary<string, object> a)
        {
            if (!EditorApplication.isPlaying) return Commands.Err("time only works in Play mode");
            var r = new Dictionary<string, object> { ["ok"] = true };
            if (a.TryGetValue("scale", out var sv) && sv != null) Time.timeScale = Mathf.Max(0, Convert.ToSingle(sv, Inv));
            // fixed: N khung hình / giây thời gian game, mỗi khung tiến đúng 1/N giây dù máy chạy nhanh hay chậm: tất định, và chạy ẩn thì
            // nhanh hơn thời gian thực (10 s game xong trong < 1 s ở cảnh nhẹ). 0: về thời gian thực
            if (a.TryGetValue("fixed", out var fv) && fv != null)
            {
                float fps = Convert.ToSingle(fv, Inv);
                if (fps > 0) { Time.captureDeltaTime = 1f / fps; Uncap(true); }
                else { bool was = Hold.On; Uncap(false); Hold.Set(false, was); }
            }
            // seed: UnityEngine.Random cho lần chạy lặp lại được (System.Random của game thì không đổi được từ đây)
            if (a.TryGetValue("seed", out var seedv) && seedv != null) UnityEngine.Random.InitState(Convert.ToInt32(seedv, Inv));
            // hold: game đứng yên giữa các lệnh, chỉ chạy đúng số khung một lệnh cần (Core/Hold.cs). Cần fixed: không thì "n khung" không ra số giây cố định
            if (a.TryGetValue("hold", out var hv) && hv is bool hold)
            {
                if (hold && Time.captureDeltaTime <= 0) return Commands.Err("hold needs a fixed frame rate: time {fixed: 60, hold: true}");
                bool was = Hold.On;
                Hold.Set(hold, !hold && was);
            }
            if (a.TryGetValue("pause", out var pv) && pv is bool pause)
            {
                if (!pause && Hold.On) Hold.Set(false); // người gọi cho chạy tiếp: thôi giữ
                EditorApplication.isPaused = pause;
            }
            int step = I(a, "step", 0), advance = I(a, "advance", 0);
            if (advance > 0 && Time.captureDeltaTime <= 0) return Commands.Err("advance needs a fixed frame rate (time {fixed: 60}); without it use step");
            // lúc fixed, step đi đường advance: EditorApplication.Step() tiến 0,02 s mỗi khung bất kể captureDeltaTime
            if (advance <= 0 && step > 0 && Time.captureDeltaTime > 0) { advance = step; step = 0; }
            if (advance > 0) Hold.Advance(advance);
            if (step > 0)
            {
                EditorApplication.isPaused = true;
                stepsLeft += step;
                if (!stepping) { stepping = true; EditorApplication.update += Step; }
            }
            r["frame"] = Time.frameCount;
            r["paused"] = EditorApplication.isPaused;
            r["timeScale"] = (double)Time.timeScale;
            r["gameTime"] = (double)Time.time;
            r["fixedFps"] = Time.captureDeltaTime > 0 ? Math.Round(1.0 / Time.captureDeltaTime, 3) : 0.0;
            r["steps"] = step > 0 ? step : advance; // phía gọi chờ status.frame >= frame + steps
            r["held"] = Hold.On;
            return r;
        }

        // mỗi nhịp Editor một khung hình (Step nhiều lần trong một nhịp chỉ chạy một khung)
        static int stepsLeft;
        static bool stepping;
        static void Step()
        {
            if (!EditorApplication.isPlaying || stepsLeft <= 0) { stepsLeft = 0; stepping = false; EditorApplication.update -= Step; return; }
            stepsLeft--;
            EditorApplication.Step();
        }

#if UNITYLAB_UGUI
        static string Hit(EventSystem es, Vector2 p)
        {
            var results = new List<RaycastResult>();
            es.RaycastAll(new PointerEventData(es) { position = p }, results);
            return results.Count > 0 ? Target.PathOf(results[0].gameObject) : "(nothing)";
        }
#endif

        // đường dẫn GameObject -> tâm trên màn hình; [x, y] -> pixel; { path, offset }
        static Vector2 Pos(object v, string name)
        {
            if (v == null) throw new Exception(name + " required: a GameObject path or [x, y] in pixels");
            if (v is List<object>) return Vec(v, name);
            Vector2 offset = Vector2.zero;
            string path = v as string;
            if (v is Dictionary<string, object> d)
            {
                path = d.TryGetValue("path", out var pv) ? Convert.ToString(pv, Inv) : null;
                if (d.TryGetValue("offset", out var ov)) offset = Vec(ov, name + ".offset");
                if (path == null) throw new Exception(name + ": needs { \"path\": ..., \"offset\"?: [dx, dy] }");
            }
            if (UiToolkitHelper.IsUiToolkitPath(path) && UiToolkitHelper.TryResolveScreenPoint(path, out var uiPt))
                return uiPt + offset;
            return ScreenOf(Find(path)) + offset;
        }

        static GameObject Find(string path)
        {
            using (var t = Target.Open(new Dictionary<string, object>(), false)) return t.Find(path);
        }

        static int ParseButton(string name)
        {
            if (string.IsNullOrEmpty(name)) return 0;
            switch (name.ToLowerInvariant())
            {
                case "right": case "1": return 1;
                case "middle": case "2": return 2;
                default: return 0;
            }
        }

#if UNITYLAB_UGUI
        // Nhập chữ thẳng vào InputField / TMP_InputField (không phụ thuộc TMP compile-time): focus + set text + bắn onValueChanged / onEndEdit / onSubmit
        static Dictionary<string, object> TypeText(Dictionary<string, object> a)
        {
            string text = S(a, "text", null);
            if (text == null) return Commands.Err("type requires text");
            bool clear = !a.TryGetValue("clear", out var cv) || !(cv is bool cb) || cb;
            bool submit = !a.TryGetValue("submit", out var sv) || !(sv is bool sb) || sb;
            object targetArg = Get(a, "at") ?? Get(a, "path");
            GameObject go = null;
            if (targetArg is string sp && !string.IsNullOrEmpty(sp)) go = Find(sp);
            else if (targetArg is Dictionary<string, object> td && td.TryGetValue("path", out var tp) && tp is string sps) go = Find(sps);
            else if (EventSystem.current != null) go = EventSystem.current.currentSelectedGameObject;
            if (go == null) return Commands.Err("type needs at/path (or an already-focused InputField)");

            Component field = go.GetComponent<UnityEngine.UI.InputField>();
            if (field == null)
            {
                foreach (var c in go.GetComponents<Component>())
                    if (c != null && c.GetType().Name.IndexOf("InputField", StringComparison.OrdinalIgnoreCase) >= 0) { field = c; break; }
            }
            if (field == null) return Commands.Err(Target.PathOf(go) + " has no InputField / TMP_InputField component");
            var ft = field.GetType();
            var pInteract = ft.GetProperty("interactable");
            if (pInteract != null && pInteract.PropertyType == typeof(bool) && !(bool)pInteract.GetValue(field))
                return Commands.Err(Target.PathOf(go) + " (" + ft.Name + ") is not interactable");
            var pReadOnly = ft.GetProperty("readOnly");
            if (pReadOnly != null && pReadOnly.PropertyType == typeof(bool) && (bool)pReadOnly.GetValue(field))
                return Commands.Err(Target.PathOf(go) + " (" + ft.Name + ") is readOnly");
            var pText = ft.GetProperty("text", typeof(string));
            if (pText == null || !pText.CanWrite) return Commands.Err(ft.Name + " has no writable text property");
            if (EventSystem.current != null) EventSystem.current.SetSelectedGameObject(go);
            string prev = pText.GetValue(field) as string ?? "";
            string next = clear ? text : prev + text;
            pText.SetValue(field, next);
            // Gọi onEndEdit và onSubmit (nếu có) như khi người dùng gõ xong và nhấn Enter
            if (submit)
            {
                void InvokeEv(string propName)
                {
                    var ev = ft.GetProperty(propName)?.GetValue(field);
                    ev?.GetType().GetMethod("Invoke", new[] { typeof(string) })?.Invoke(ev, new object[] { next });
                }
                InvokeEv("onEndEdit");
                InvokeEv("onSubmit");
            }
            Hold.Need(3);
            return new Dictionary<string, object>
            {
                ["ok"] = true,
                ["action"] = "type",
                ["path"] = Target.PathOf(go),
                ["component"] = ft.Name,
                ["value"] = next,
                ["startFrame"] = Time.frameCount,
                ["frames"] = 1,
                ["screen"] = Screen.width + "x" + Screen.height,
                ["text"] = $"typed \"{next}\" into {Target.PathOf(go)} ({ft.Name})",
            };
        }
#endif

        static Dictionary<string, object> DirectNewInputPointer(Dictionary<string, object> a, string action)
        {
            Vector2 pt = Get(a, "at") != null || Get(a, "path") != null ? Pos(Get(a, "at") ?? Get(a, "path"), "at") : new Vector2(Screen.width * 0.5f, Screen.height * 0.5f);
            int btn = ParseButton(S(a, "button", "left"));
            int mask = 1 << btn;
            int hold = Math.Max(1, I(a, "hold", 1));
            if (action == "scroll")
                SimInputSystem.QueueMouse(pt, 0, Vec(Get(a, "delta") ?? new List<object> { 0d, -1d }, "delta"));
            else if (action == "down")
                SimInputSystem.QueueMouse(pt, mask, Vector2.zero);
            else if (action == "up")
                SimInputSystem.QueueMouse(pt, 0, Vector2.zero);
            else
            {
                SimInputSystem.QueueMouseClick(pt, mask, hold);
            }
            Hold.Need(hold + 2);
            return new Dictionary<string, object>
            {
                ["ok"] = true, ["action"] = action, ["startFrame"] = Time.frameCount, ["frames"] = hold,
                ["from"] = new List<object> { (double)pt.x, (double)pt.y },
                ["to"] = new List<object> { (double)pt.x, (double)pt.y },
                ["screen"] = Screen.width + "x" + Screen.height,
                ["note"] = "dispatched directly via New Input System (no uGUI EventSystem)",
            };
        }

        static Vector2 ScreenOf(GameObject go)
        {
            if (go.transform is RectTransform rt)
            {
                var c = new Vector3[4];
                rt.GetWorldCorners(c);
                var center = (c[0] + c[2]) / 2;
                var canvas = go.GetComponentInParent<Canvas>();
                var cam = canvas == null || canvas.rootCanvas.renderMode == RenderMode.ScreenSpaceOverlay
                    ? null
                    : (canvas.rootCanvas.renderMode == RenderMode.ScreenSpaceCamera
                        ? canvas.rootCanvas.worldCamera
                        : canvas.rootCanvas.worldCamera ?? Camera.main);
                return RectTransformUtility.WorldToScreenPoint(cam, center);
            }
            var cam3 = Camera.main ?? Camera.allCameras.FirstOrDefault() ?? throw new Exception("no camera to convert " + go.name + " to screen coordinates");
            Vector3 world;
            var rs = go.GetComponentsInChildren<Renderer>(false);
            if (rs.Length > 0)
            {
                var b = rs[0].bounds;
                for (int i = 1; i < rs.Length; i++) b.Encapsulate(rs[i].bounds);
                world = b.center;
            }
            else
            {
                var col = go.GetComponent<Collider>();
                var col2 = go.GetComponent<Collider2D>();
                world = col != null ? col.bounds.center : col2 != null ? col2.bounds.center : go.transform.position;
            }
            Vector3 s = cam3.WorldToScreenPoint(world);
            if (s.z < 0f) throw new Exception(go.name + " is behind camera " + cam3.name + " (not visible on screen)");
            return new Vector2(s.x, s.y);
        }

        static Vector2 Vec(object v, string name)
        {
            var l = v as List<object> ?? throw new Exception(name + " needs [x, y]");
            if (l.Count != 2) throw new Exception(name + " needs [x, y]");
            return new Vector2(Convert.ToSingle(l[0], Inv), Convert.ToSingle(l[1], Inv));
        }

        static object Get(Dictionary<string, object> a, string k) => a.TryGetValue(k, out var v) ? v : null;
        static string S(Dictionary<string, object> a, string k, string def) => a.TryGetValue(k, out var v) && v != null ? Convert.ToString(v, Inv) : def;
        static int I(Dictionary<string, object> a, string k, int def) => a.TryGetValue(k, out var v) && v != null ? Convert.ToInt32(v, Inv) : def;
        static float F(Dictionary<string, object> a, string k, float def) => a.TryGetValue(k, out var v) && v != null ? Convert.ToSingle(v, Inv) : def;
    }
}
