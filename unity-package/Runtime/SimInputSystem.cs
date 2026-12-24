// Reflection-based driver for Unity New Input System (com.unity.inputsystem) with zero compile-time dependency:
// supports Keyboard (chords), Mouse (including delta), Touchscreen, Gamepad, and InputAction overrides across frames.
#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using UnityEngine;

namespace UnityLab
{
    public static class SimInputSystem
    {
        static bool probed;
        static Assembly inputAsm;
        static Type tInputSystem, tMouse, tKeyboard, tTouchscreen, tGamepad, tMouseState, tKeyState, tTouchState, tGamepadState, tInputActionAsset, tPlayerInput, tKeyEnum;
        static MethodInfo mGetDeviceByType, mAddDeviceByType, mRemoveDevice, mQueueStateEvent;
        static readonly List<object> addedDevices = new List<object>();
        static readonly HashSet<int> heldKeys = new HashSet<int>();
        static readonly Dictionary<int, int> keyReleaseFrame = new Dictionary<int, int>();
        static readonly Dictionary<int, int> mouseReleaseFrame = new Dictionary<int, int>();
        static int heldMouseMask;
        static Vector2 lastMousePos;
        static bool hasLastMousePos;

        // Trạng thái Gamepad tích lũy để bấm nút không xóa lệch stick/trigger đang giữ
        static uint gpButtons;
        static Vector2 gpLeftStick, gpRightStick;
        static float gpLeftTrigger, gpRightTrigger;
        static int gpLsGen, gpRsGen, gpLtGen, gpRtGen;
        static readonly Dictionary<int, int> gpBtnReleaseFrame = new Dictionary<int, int>();

        sealed class PendingRelease
        {
            public int ReleaseFrame;
            public Action Release;
        }
        static readonly List<PendingRelease> pendingReleases = new List<PendingRelease>();
        static SimInputTicker ticker;

        sealed class SimInputTicker : MonoBehaviour
        {
            void LateUpdate() => StepPendingReleases();
            void OnDestroy() { if (ReferenceEquals(ticker, this)) ticker = null; }
        }

        static void DebugSwallow(string tag, Exception ex)
        {
            if (ex == null) return;
            try
            {
                if (string.Equals(Environment.GetEnvironmentVariable("UNITYLAB_DEBUG"), "1", StringComparison.Ordinal))
                    Debug.LogWarning("[UnityLab] " + tag + ": " + ex.Message);
            }
            catch { /* debug logging must never throw */ }
        }

        static SimInputSystem()
        {
            Application.quitting += CleanupDevices;
            HookPlayModeCleanup();
        }

        static void HookPlayModeCleanup()
        {
            try
            {
                var eaType = Type.GetType("UnityEditor.EditorApplication, UnityEditor.CoreModule")
                             ?? Type.GetType("UnityEditor.EditorApplication, UnityEditor");
                var ev = eaType?.GetEvent("playModeStateChanged", BindingFlags.Public | BindingFlags.Static);
                var handlerType = ev?.EventHandlerType;
                var invokeMethod = handlerType?.GetMethod("Invoke");
                var ps = invokeMethod?.GetParameters();
                var cleanup = typeof(SimInputSystem).GetMethod(nameof(CleanupDevices), BindingFlags.Public | BindingFlags.Static);
                if (ev == null || handlerType == null || ps == null || ps.Length != 1 || cleanup == null) return;
                // PlayModeStateChange: EnteredEditMode = 0, ExitingPlayMode = 3
                var dm = new DynamicMethod("UnityLab_SimInputPlayModeCleanup", typeof(void), new[] { ps[0].ParameterType }, typeof(SimInputSystem).Module, true);
                var il = dm.GetILGenerator();
                var doCall = il.DefineLabel();
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldc_I4_3);
                il.Emit(OpCodes.Beq_S, doCall);
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldc_I4_0);
                il.Emit(OpCodes.Beq_S, doCall);
                il.Emit(OpCodes.Ret);
                il.MarkLabel(doCall);
                il.Emit(OpCodes.Call, cleanup);
                il.Emit(OpCodes.Ret);
                ev.AddEventHandler(null, dm.CreateDelegate(handlerType));
            }
            catch (Exception ex) { DebugSwallow("SimInputSystem.HookPlayModeCleanup", ex); }
        }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        static void ResetOnPlayStart()
        {
            CleanupDevices();
        }

        static void EnsureTicker()
        {
            if (ticker != null || !Application.isPlaying) return;
            var go = new GameObject("UnityLab_SimInputTicker") { hideFlags = HideFlags.HideAndDontSave };
            UnityEngine.Object.DontDestroyOnLoad(go);
            ticker = go.AddComponent<SimInputTicker>();
        }

        static int ScheduleRelease(int holdFrames, Action release)
        {
            if (release == null) return 0;
            EnsureTicker();
            int relFrame = Time.frameCount + Math.Max(1, holdFrames);
            pendingReleases.Add(new PendingRelease { ReleaseFrame = relFrame, Release = release });
            return relFrame;
        }

        public static void StepPendingReleases()
        {
            if (pendingReleases.Count == 0) return;
            int now = Time.frameCount;
            for (int i = pendingReleases.Count - 1; i >= 0; i--)
            {
                if (now >= pendingReleases[i].ReleaseFrame)
                {
                    var act = pendingReleases[i].Release;
                    pendingReleases.RemoveAt(i);
                    try { act(); } catch (Exception ex) { DebugSwallow("SimInputSystem.StepPendingReleases", ex); }
                }
            }
        }

        static void EnsureProbed()
        {
            if (probed) return;
            probed = true;
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                string n = asm.GetName().Name;
                if (n == "Unity.InputSystem") { inputAsm = asm; break; }
            }
            if (inputAsm == null) return;
            tInputSystem = inputAsm.GetType("UnityEngine.InputSystem.InputSystem");
            tMouse = inputAsm.GetType("UnityEngine.InputSystem.Mouse");
            tKeyboard = inputAsm.GetType("UnityEngine.InputSystem.Keyboard");
            tTouchscreen = inputAsm.GetType("UnityEngine.InputSystem.Touchscreen");
            tGamepad = inputAsm.GetType("UnityEngine.InputSystem.Gamepad");
            tMouseState = inputAsm.GetType("UnityEngine.InputSystem.LowLevel.MouseState");
            tKeyState = inputAsm.GetType("UnityEngine.InputSystem.LowLevel.KeyboardState");
            tTouchState = inputAsm.GetType("UnityEngine.InputSystem.LowLevel.TouchState");
            tGamepadState = inputAsm.GetType("UnityEngine.InputSystem.LowLevel.GamepadState");
            tInputActionAsset = inputAsm.GetType("UnityEngine.InputSystem.InputActionAsset");
            tPlayerInput = inputAsm.GetType("UnityEngine.InputSystem.PlayerInput");
            tKeyEnum = inputAsm.GetType("UnityEngine.InputSystem.Key");
            if (tInputSystem == null) return;
            mGetDeviceByType = tInputSystem.GetMethod("GetDevice", new[] { typeof(Type) });
            mAddDeviceByType = tInputSystem.GetMethod("AddDevice", new[] { typeof(Type), typeof(string) })
                               ?? tInputSystem.GetMethod("AddDevice", new[] { typeof(string), typeof(string), typeof(string) });
            mRemoveDevice = tInputSystem.GetMethod("RemoveDevice", BindingFlags.Public | BindingFlags.Static);
            mQueueStateEvent = tInputSystem.GetMethods(BindingFlags.Public | BindingFlags.Static)
                .FirstOrDefault(m => m.Name == "QueueStateEvent" && m.IsGenericMethodDefinition && m.GetParameters().Length >= 2);
        }

        public static bool IsAvailable
        {
            get { EnsureProbed(); return tInputSystem != null && mQueueStateEvent != null; }
        }

        public static bool IsInputSystemModule(object module)
        {
            if (module == null) return false;
            return module.GetType().Name.IndexOf("InputSystemUIInputModule", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        static object GetOrCreateDevice(Type devType, string layoutName)
        {
            if (!IsAvailable || devType == null) return null;
            object cur = null;
            try
            {
                var pCur = devType.GetProperty("current", BindingFlags.Public | BindingFlags.Static);
                cur = pCur?.GetValue(null);
            }
            catch (Exception ex) { DebugSwallow("SimInputSystem.GetOrCreateDevice.cur", ex); }
            if (cur != null) return cur;
            try
            {
                if (mGetDeviceByType != null) cur = mGetDeviceByType.Invoke(null, new object[] { devType });
                if (cur != null) return cur;
                if (mAddDeviceByType != null)
                {
                    var ps = mAddDeviceByType.GetParameters();
                    cur = ps.Length == 2
                        ? mAddDeviceByType.Invoke(null, new object[] { devType, "UnityLab_" + layoutName })
                        : mAddDeviceByType.Invoke(null, new object[] { layoutName, "UnityLab_" + layoutName, null });
                    if (cur != null) addedDevices.Add(cur);
                }
            }
            catch (Exception ex) { DebugSwallow("SimInputSystem.GetOrCreateDevice.add", ex); }
            return cur;
        }

        static void QueueEvent(object device, Type stateType, object stateBoxed)
        {
            if (device == null || stateType == null || mQueueStateEvent == null) return;
            try
            {
                var gm = mQueueStateEvent.MakeGenericMethod(stateType);
                var ps = gm.GetParameters();
                var args = new object[ps.Length];
                args[0] = device;
                args[1] = stateBoxed;
                for (int i = 2; i < ps.Length; i++) args[i] = ps[i].HasDefaultValue ? ps[i].DefaultValue : -1.0;
                gm.Invoke(null, args);
            }
            catch (Exception ex) { DebugSwallow("SimInputSystem.QueueEvent", ex); }
        }

        public static void QueueMouse(Vector2 pos, int buttonMask, Vector2 scroll)
        {
            if (!IsAvailable || tMouse == null || tMouseState == null) return;
            var mouse = GetOrCreateDevice(tMouse, "Mouse");
            if (mouse == null) return;
            heldMouseMask = buttonMask;
            Vector2 delta = hasLastMousePos ? pos - lastMousePos : Vector2.zero;
            lastMousePos = pos;
            hasLastMousePos = true;
            object st = Activator.CreateInstance(tMouseState);
            tMouseState.GetField("position")?.SetValue(st, pos);
            tMouseState.GetField("delta")?.SetValue(st, delta);
            tMouseState.GetField("scroll")?.SetValue(st, scroll);
            var fButtons = tMouseState.GetField("buttons");
            if (fButtons != null) fButtons.SetValue(st, Convert.ChangeType(buttonMask, fButtons.FieldType, CultureInfo.InvariantCulture));
            QueueEvent(mouse, tMouseState, st);
        }

        public static void QueueMouseClick(Vector2 pos, int buttonMask, int holdFrames = 1)
        {
            QueueMouse(pos, buttonMask, Vector2.zero);
            ScheduleRelease(Math.Max(1, holdFrames), () => QueueMouse(pos, 0, Vector2.zero));
        }

        public static void QueueTouch(int touchId, Vector2 pos, int phase, bool primary = true)
        {
            if (!IsAvailable || tTouchscreen == null || tTouchState == null) return;
            var ts = GetOrCreateDevice(tTouchscreen, "Touchscreen");
            if (ts == null) return;
            object st = Activator.CreateInstance(tTouchState);
            tTouchState.GetField("touchId")?.SetValue(st, touchId);
            tTouchState.GetField("position")?.SetValue(st, pos);
            // UnityEngine.InputSystem.LowLevel.TouchState: phase là property bọc field public byte phaseId; TouchFlags.PrimaryTouch = 1 << 3 (8), không phải 1 (IndirectTouch)
            var pPhase = tTouchState.GetProperty("phase");
            var fPhaseId = tTouchState.GetField("phaseId");
            if (pPhase != null && pPhase.CanWrite) pPhase.SetValue(st, Enum.ToObject(pPhase.PropertyType, phase));
            else if (fPhaseId != null) fPhaseId.SetValue(st, Convert.ChangeType(phase, fPhaseId.FieldType, CultureInfo.InvariantCulture));
            var fFlags = tTouchState.GetField("flags");
            if (fFlags != null && primary) fFlags.SetValue(st, Convert.ChangeType(8, fFlags.FieldType, CultureInfo.InvariantCulture));
            QueueEvent(ts, tTouchState, st);
        }

        static bool TryParseMouseButton(string raw, out int btnIndex)
        {
            btnIndex = -1;
            if (string.IsNullOrWhiteSpace(raw)) return false;
            string s = raw.Trim();
            if (s.StartsWith("Mouse", StringComparison.OrdinalIgnoreCase) && s.Length == 6 && s[5] >= '0' && s[5] <= '6')
            {
                btnIndex = s[5] - '0';
                return true;
            }
            return false;
        }

        // Chuyển tên phím từ KeyCode hoặc InputSystem binding path ("0".."9", "Alpha1", "Return", "LeftControl", "Command", "Windows"...) -> UnityEngine.InputSystem.Key
        static bool TryParseKey(string raw, out int keyCodeInt)
        {
            keyCodeInt = 0;
            if (string.IsNullOrWhiteSpace(raw) || tKeyEnum == null) return false;
            string s = raw.Trim();
            if (s.Length == 1 && s[0] >= '0' && s[0] <= '9') s = "Digit" + s;
            else if (s.StartsWith("Alpha", StringComparison.OrdinalIgnoreCase) && s.Length == 6 && char.IsDigit(s[5])) s = "Digit" + s[5];
            else if (s.Equals("Return", StringComparison.OrdinalIgnoreCase)) s = "Enter";
            else if (s.Equals("LeftControl", StringComparison.OrdinalIgnoreCase)) s = "LeftCtrl";
            else if (s.Equals("RightControl", StringComparison.OrdinalIgnoreCase)) s = "RightCtrl";
            else if (s.Equals("LeftCommand", StringComparison.OrdinalIgnoreCase) || s.Equals("LeftWindows", StringComparison.OrdinalIgnoreCase)
                     || s.Equals("Command", StringComparison.OrdinalIgnoreCase) || s.Equals("Windows", StringComparison.OrdinalIgnoreCase)
                     || s.Equals("LeftApple", StringComparison.OrdinalIgnoreCase) || s.Equals("Super", StringComparison.OrdinalIgnoreCase)) s = "LeftMeta";
            else if (s.Equals("RightCommand", StringComparison.OrdinalIgnoreCase) || s.Equals("RightWindows", StringComparison.OrdinalIgnoreCase)
                     || s.Equals("RightApple", StringComparison.OrdinalIgnoreCase)) s = "RightMeta";
            else if (s.Equals("KeypadEnter", StringComparison.OrdinalIgnoreCase)) s = "NumpadEnter";
            else if (s.StartsWith("Keypad", StringComparison.OrdinalIgnoreCase)) s = "Numpad" + s.Substring(6);
            // Không cho số thuần lọt qua Enum.Parse thành (Key)1 == Key.Space!
            if (int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out _)) return false;
            try
            {
                object v = Enum.Parse(tKeyEnum, s, true);
                keyCodeInt = Convert.ToInt32(v, CultureInfo.InvariantCulture);
                return keyCodeInt > 0;
            }
            catch (Exception ex)
            {
                DebugSwallow("SimInputSystem.TryParseKey", ex);
                return false;
            }
        }

        static void FlushKeyboardState(object kb)
        {
            object st = Activator.CreateInstance(tKeyState);
            var mSet = tKeyState.GetMethod("Set", new[] { tKeyEnum, typeof(bool) });
            if (mSet == null) return;
            foreach (int k in heldKeys)
                mSet.Invoke(st, new object[] { Enum.ToObject(tKeyEnum, k), true });
            QueueEvent(kb, tKeyState, st);
        }

        public static bool QueueKey(string keyName, bool pressed)
        {
            if (TryParseMouseButton(keyName, out int btnIdx))
            {
                if (!pressed) mouseReleaseFrame.Remove(btnIdx);
                int nextMask = pressed ? (heldMouseMask | (1 << btnIdx)) : (heldMouseMask & ~(1 << btnIdx));
                Vector2 pos = hasLastMousePos ? lastMousePos : new Vector2(Screen.width * 0.5f, Screen.height * 0.5f);
                QueueMouse(pos, nextMask, Vector2.zero);
                return true;
            }
            if (!IsAvailable || tKeyboard == null || tKeyState == null || tKeyEnum == null) return false;
            if (!TryParseKey(keyName, out int keyInt)) return false;
            var kb = GetOrCreateDevice(tKeyboard, "Keyboard");
            if (kb == null) return false;
            if (pressed) heldKeys.Add(keyInt);
            else
            {
                heldKeys.Remove(keyInt);
                keyReleaseFrame.Remove(keyInt);
            }
            FlushKeyboardState(kb);
            return true;
        }

        public static bool QueueKeyPress(string keyName, int holdFrames = 1)
        {
            if (TryParseMouseButton(keyName, out int btnIdx))
            {
                if (!QueueKey(keyName, true)) return false;
                int rel = ScheduleRelease(holdFrames, () =>
                {
                    if (!mouseReleaseFrame.TryGetValue(btnIdx, out int target) || Time.frameCount < target) return;
                    mouseReleaseFrame.Remove(btnIdx);
                    QueueKey(keyName, false);
                });
                if (!mouseReleaseFrame.TryGetValue(btnIdx, out int prev) || rel > prev)
                    mouseReleaseFrame[btnIdx] = rel;
                return true;
            }
            if (!TryParseKey(keyName, out int keyInt)) return false;
            if (!QueueKey(keyName, true)) return false;
            int relFrame = ScheduleRelease(holdFrames, () =>
            {
                if (!keyReleaseFrame.TryGetValue(keyInt, out int target) || Time.frameCount < target) return;
                keyReleaseFrame.Remove(keyInt);
                if (tKeyboard == null || tKeyState == null || tKeyEnum == null) return;
                var kb = GetOrCreateDevice(tKeyboard, "Keyboard");
                if (kb == null) return;
                heldKeys.Remove(keyInt);
                FlushKeyboardState(kb);
            });
            if (!keyReleaseFrame.TryGetValue(keyInt, out int prevFrame) || relFrame > prevFrame)
                keyReleaseFrame[keyInt] = relFrame;
            return true;
        }

        // Gamepad virtual state: button ("south"|"north"|"east"|"west"|"start"|"select"|"leftShoulder"|"rightShoulder"|"leftStickPress"|"rightStickPress"|"dpadUp"|...), leftStick/rightStick [x,y], leftTrigger/rightTrigger (0..1)
        static readonly Dictionary<string, int> GamepadButtonBits = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
        {
            ["dpadUp"] = 0, ["up"] = 0, ["dpadDown"] = 1, ["down"] = 1, ["dpadLeft"] = 2, ["left"] = 2, ["dpadRight"] = 3, ["right"] = 3,
            ["north"] = 4, ["y"] = 4, ["triangle"] = 4,
            ["east"] = 5, ["b"] = 5, ["circle"] = 5,
            ["south"] = 6, ["a"] = 6, ["cross"] = 6,
            ["west"] = 7, ["x"] = 7, ["square"] = 7,
            ["leftStick"] = 8, ["leftStickPress"] = 8, ["l3"] = 8,
            ["rightStick"] = 9, ["rightStickPress"] = 9, ["r3"] = 9,
            ["leftShoulder"] = 10, ["lb"] = 10, ["l1"] = 10, ["rightShoulder"] = 11, ["rb"] = 11, ["r1"] = 11,
            ["start"] = 12, ["select"] = 13,
        };

        static void SendGamepadState(object pad)
        {
            object st = Activator.CreateInstance(tGamepadState);
            tGamepadState.GetField("buttons")?.SetValue(st, gpButtons);
            tGamepadState.GetField("leftStick")?.SetValue(st, gpLeftStick);
            tGamepadState.GetField("rightStick")?.SetValue(st, gpRightStick);
            tGamepadState.GetField("leftTrigger")?.SetValue(st, gpLeftTrigger);
            tGamepadState.GetField("rightTrigger")?.SetValue(st, gpRightTrigger);
            QueueEvent(pad, tGamepadState, st);
        }

        public static Dictionary<string, object> QueueGamepad(string button, Vector2? leftStick, Vector2? rightStick, float? leftTrigger, float? rightTrigger, int holdFrames = 2)
        {
            if (!IsAvailable || tGamepad == null || tGamepadState == null)
                return new Dictionary<string, object> { ["ok"] = false, ["error"] = "com.unity.inputsystem Gamepad is not available" };
            var pad = GetOrCreateDevice(tGamepad, "Gamepad");
            if (pad == null)
                return new Dictionary<string, object> { ["ok"] = false, ["error"] = "could not acquire virtual Gamepad device" };

            uint mask = 0;
            var bits = new List<int>();
            if (!string.IsNullOrWhiteSpace(button))
            {
                foreach (var part in button.Split(new[] { ',', '+', '|' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    if (!GamepadButtonBits.TryGetValue(part.Trim(), out int bit))
                        return new Dictionary<string, object> { ["ok"] = false, ["error"] = "unknown gamepad button '" + part.Trim() + "' (south/a, east/b, west/x, north/y, start, select, leftShoulder, rightShoulder, leftStickPress, rightStickPress, dpadUp/Down/Left/Right)" };
                    mask |= 1u << bit;
                    bits.Add(bit);
                }
            }

            gpButtons |= mask;
            int lsGen = leftStick.HasValue ? ++gpLsGen : 0;
            int rsGen = rightStick.HasValue ? ++gpRsGen : 0;
            int ltGen = leftTrigger.HasValue ? ++gpLtGen : 0;
            int rtGen = rightTrigger.HasValue ? ++gpRtGen : 0;
            if (leftStick.HasValue) gpLeftStick = leftStick.Value;
            if (rightStick.HasValue) gpRightStick = rightStick.Value;
            if (leftTrigger.HasValue) gpLeftTrigger = leftTrigger.Value;
            if (rightTrigger.HasValue) gpRightTrigger = rightTrigger.Value;

            SendGamepadState(pad);
            if (holdFrames > 0)
            {
                int relFrame = ScheduleRelease(holdFrames, () =>
                {
                    bool changed = false;
                    int now = Time.frameCount;
                    for (int i = 0; i < bits.Count; i++)
                    {
                        int bit = bits[i];
                        if (gpBtnReleaseFrame.TryGetValue(bit, out int target) && now >= target)
                        {
                            gpBtnReleaseFrame.Remove(bit);
                            gpButtons &= ~(1u << bit);
                            changed = true;
                        }
                    }
                    if (lsGen > 0 && gpLsGen == lsGen) { gpLeftStick = Vector2.zero; changed = true; }
                    if (rsGen > 0 && gpRsGen == rsGen) { gpRightStick = Vector2.zero; changed = true; }
                    if (ltGen > 0 && gpLtGen == ltGen) { gpLeftTrigger = 0f; changed = true; }
                    if (rtGen > 0 && gpRtGen == rtGen) { gpRightTrigger = 0f; changed = true; }
                    if (changed && tGamepad != null && tGamepadState != null)
                    {
                        var curPad = GetOrCreateDevice(tGamepad, "Gamepad");
                        if (curPad != null) SendGamepadState(curPad);
                    }
                });
                for (int i = 0; i < bits.Count; i++)
                {
                    int bit = bits[i];
                    if (!gpBtnReleaseFrame.TryGetValue(bit, out int prev) || relFrame > prev)
                        gpBtnReleaseFrame[bit] = relFrame;
                }
            }
            return new Dictionary<string, object>
            {
                ["ok"] = true, ["action"] = "gamepad", ["startFrame"] = Time.frameCount, ["frames"] = Math.Max(1, holdFrames),
                ["text"] = $"queued gamepad input (button={button ?? "-"}, hold={holdFrames}f)",
            };
        }

        // Kích hoạt InputAction theo tên "ActionMap/Action" hoặc "Action" kèm giá trị (bool / float / [x, y] cho composite 2DVector/1DAxis) và giữ qua holdFrames frame thực
        public static Dictionary<string, object> TriggerAction(string actionName, object value, int holdFrames = 2)
        {
            if (!IsAvailable) return new Dictionary<string, object> { ["ok"] = false, ["error"] = "com.unity.inputsystem is not installed in this project" };
            if (string.IsNullOrWhiteSpace(actionName)) return new Dictionary<string, object> { ["ok"] = false, ["error"] = "action name required (e.g. \"Player/Jump\")" };
            var found = new List<object>();
            if (tPlayerInput != null)
            {
                var pAll = tPlayerInput.GetProperty("all", BindingFlags.Public | BindingFlags.Static);
                if (pAll?.GetValue(null) is System.Collections.IEnumerable allPi)
                {
                    foreach (var pi in allPi)
                    {
                        var actions = tPlayerInput.GetProperty("actions")?.GetValue(pi);
                        var act = FindActionOnAsset(actions, actionName);
                        if (act != null && !found.Contains(act)) found.Add(act);
                    }
                }
            }
            if (found.Count == 0 && tInputActionAsset != null)
            {
                foreach (var obj in Resources.FindObjectsOfTypeAll(tInputActionAsset))
                {
                    var act = FindActionOnAsset(obj, actionName);
                    if (act != null && !found.Contains(act)) found.Add(act);
                }
            }
            if (found.Count == 0)
                return new Dictionary<string, object> { ["ok"] = false, ["error"] = $"InputAction '{actionName}' not found on any active PlayerInput or loaded InputActionAsset" };

            int triggered = 0;
            var names = new List<object>();
            foreach (var act in found)
            {
                var at = act.GetType();
                names.Add(Convert.ToString(at.GetProperty("name")?.GetValue(act) ?? actionName, CultureInfo.InvariantCulture));
                var mEnable = at.GetMethod("Enable", Type.EmptyTypes);
                var pEnabled = at.GetProperty("enabled");
                if (pEnabled != null && pEnabled.GetValue(act) is bool en && !en) mEnable?.Invoke(act, null);
                if (TryQueueActionBinding(act, value, Math.Max(1, holdFrames))) triggered++;
            }
            return new Dictionary<string, object>
            {
                ["ok"] = true,
                ["action"] = "inputaction",
                ["name"] = actionName,
                ["matched"] = names,
                ["triggered"] = triggered,
                ["startFrame"] = Time.frameCount,
                ["frames"] = Math.Max(1, holdFrames),
                ["text"] = triggered > 0
                    ? $"triggered InputAction {actionName} ({triggered}/{found.Count} binding(s) held {Math.Max(1, holdFrames)}f)"
                    : $"matched InputAction {actionName} ({found.Count}) but no keyboard/mouse/gamepad binding could be synthesized; pass key or gamepad instead",
            };
        }

        static object FindActionOnAsset(object asset, string name)
        {
            if (asset == null) return null;
            var m = asset.GetType().GetMethod("FindAction", new[] { typeof(string), typeof(bool) });
            if (m != null) return m.Invoke(asset, new object[] { name, false });
            m = asset.GetType().GetMethod("FindAction", new[] { typeof(string) });
            return m?.Invoke(asset, new object[] { name });
        }

        static bool TryParseVec2(object v, out Vector2 vec)
        {
            vec = Vector2.zero;
            if (v is List<object> l && l.Count >= 2)
            {
                vec = new Vector2(Convert.ToSingle(l[0], CultureInfo.InvariantCulture), Convert.ToSingle(l[1], CultureInfo.InvariantCulture));
                return true;
            }
            if (v is Dictionary<string, object> d && d.ContainsKey("x") && d.ContainsKey("y"))
            {
                vec = new Vector2(Convert.ToSingle(d["x"], CultureInfo.InvariantCulture), Convert.ToSingle(d["y"], CultureInfo.InvariantCulture));
                return true;
            }
            return false;
        }

        static bool TryAsDouble(object v, out double num)
        {
            if (v is double d) { num = d; return true; }
            if (v is float f) { num = f; return true; }
            if (v is long l) { num = l; return true; }
            if (v is int i) { num = i; return true; }
            num = 0;
            return false;
        }

        static bool TryQueueActionBinding(object action, object value, int holdFrames)
        {
            try
            {
                var pBindings = action.GetType().GetProperty("bindings");
                if (!(pBindings?.GetValue(action) is System.Collections.IEnumerable bindings)) return false;

                var list = new List<(string name, string path, bool isComposite, bool isPart)>();
                foreach (var b in bindings)
                {
                    var bt = b.GetType();
                    string path = Convert.ToString(bt.GetProperty("effectivePath")?.GetValue(b) ?? bt.GetProperty("path")?.GetValue(b) ?? "", CultureInfo.InvariantCulture);
                    string name = Convert.ToString(bt.GetProperty("name")?.GetValue(b) ?? "", CultureInfo.InvariantCulture);
                    bool isComp = bt.GetProperty("isComposite")?.GetValue(b) is bool c && c;
                    bool isPart = bt.GetProperty("isPartOfComposite")?.GetValue(b) is bool p && p;
                    list.Add((name, path, isComp, isPart));
                }

                // 1) Giá trị Vector2 ([x, y]) cho composite 2DVector (up/down/left/right) hoặc Gamepad stick
                if (TryParseVec2(value, out var vec))
                {
                    var partPaths = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var b in list)
                        if (b.isPart && !string.IsNullOrEmpty(b.name) && !string.IsNullOrEmpty(b.path) && !partPaths.ContainsKey(b.name))
                            partPaths[b.name] = b.path;

                    var keysToPress = new List<string>();
                    if (vec.y > 0.1f && partPaths.TryGetValue("up", out var upP) && ExtractKey(upP, out var uk)) keysToPress.Add(uk);
                    if (vec.y < -0.1f && partPaths.TryGetValue("down", out var dnP) && ExtractKey(dnP, out var dk)) keysToPress.Add(dk);
                    if (vec.x < -0.1f && partPaths.TryGetValue("left", out var lfP) && ExtractKey(lfP, out var lk)) keysToPress.Add(lk);
                    if (vec.x > 0.1f && partPaths.TryGetValue("right", out var rtP) && ExtractKey(rtP, out var rk)) keysToPress.Add(rk);
                    if (keysToPress.Count > 0)
                    {
                        foreach (var k in keysToPress) QueueKeyPress(k, holdFrames);
                        return true;
                    }
                    // Fallback sang Gamepad leftStick / rightStick nếu binding gắn với Gamepad
                    foreach (var b in list)
                    {
                        if (b.path.IndexOf("Gamepad", StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            bool isRight = b.path.IndexOf("rightStick", StringComparison.OrdinalIgnoreCase) >= 0;
                            QueueGamepad(null, isRight ? (Vector2?)null : vec, isRight ? vec : (Vector2?)null, null, null, holdFrames);
                            return true;
                        }
                    }
                }

                // 2) Giá trị số âm/dương cho 1DAxis composite (negative / positive)
                if (TryAsDouble(value, out double numVal) && Math.Abs(numVal) > 0.01)
                {
                    string wantPart = numVal > 0 ? "positive" : "negative";
                    foreach (var b in list)
                        if (b.isPart && string.Equals(b.name, wantPart, StringComparison.OrdinalIgnoreCase) && ExtractKey(b.path, out var ak))
                            return QueueKeyPress(ak, holdFrames);
                }

                // Nếu value == false hoặc 0: không nhấn mới
                if ((value is bool bv && !bv) || (TryAsDouble(value, out double dv) && dv == 0d)) return true;

                // 3) Nút đơn (Keyboard / Mouse / Gamepad)
                foreach (var b in list)
                {
                    if (b.isComposite || string.IsNullOrEmpty(b.path)) continue;
                    int slash = b.path.IndexOf('/');
                    if (slash < 0) continue;
                    string dev = b.path.Substring(0, slash), ctrl = b.path.Substring(slash + 1);
                    if (dev.IndexOf("Keyboard", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        if (QueueKeyPress(ctrl, holdFrames)) return true;
                    }
                    else if (dev.IndexOf("Mouse", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        int mask = ctrl.IndexOf("right", StringComparison.OrdinalIgnoreCase) >= 0 ? 2
                            : ctrl.IndexOf("middle", StringComparison.OrdinalIgnoreCase) >= 0 ? 4 : 1;
                        var center = new Vector2(Screen.width * 0.5f, Screen.height * 0.5f);
                        QueueMouse(center, mask, Vector2.zero);
                        ScheduleRelease(holdFrames, () => QueueMouse(center, 0, Vector2.zero));
                        return true;
                    }
                    else if (dev.IndexOf("Gamepad", StringComparison.OrdinalIgnoreCase) >= 0 && GamepadButtonBits.ContainsKey(ctrl))
                    {
                        QueueGamepad(ctrl, null, null, null, null, holdFrames);
                        return true;
                    }
                }
            }
            catch (Exception ex) { DebugSwallow("SimInputSystem.TryQueueActionBinding", ex); }
            return false;
        }

        static bool ExtractKey(string bindingPath, out string keyCtrl)
        {
            keyCtrl = null;
            if (string.IsNullOrEmpty(bindingPath)) return false;
            int slash = bindingPath.IndexOf('/');
            if (slash < 0) return false;
            if (bindingPath.Substring(0, slash).IndexOf("Keyboard", StringComparison.OrdinalIgnoreCase) < 0) return false;
            keyCtrl = bindingPath.Substring(slash + 1);
            return !string.IsNullOrEmpty(keyCtrl);
        }

        public static void CleanupDevices()
        {
            pendingReleases.Clear();
            heldKeys.Clear();
            keyReleaseFrame.Clear();
            mouseReleaseFrame.Clear();
            gpBtnReleaseFrame.Clear();
            heldMouseMask = 0;
            hasLastMousePos = false;
            gpButtons = 0;
            gpLeftStick = Vector2.zero;
            gpRightStick = Vector2.zero;
            gpLeftTrigger = 0f;
            gpRightTrigger = 0f;
            gpLsGen = gpRsGen = gpLtGen = gpRtGen = 0;
            if (ticker != null)
            {
                try { UnityEngine.Object.DestroyImmediate(ticker.gameObject); } catch (Exception ex) { DebugSwallow("SimInputSystem.CleanupDevices.ticker", ex); }
                ticker = null;
            }
            if (addedDevices.Count == 0 || mRemoveDevice == null) { addedDevices.Clear(); return; }
            foreach (var d in addedDevices)
            {
                try { mRemoveDevice.Invoke(null, new[] { d }); } catch (Exception ex) { DebugSwallow("SimInputSystem.CleanupDevices.remove", ex); }
            }
            addedDevices.Clear();
        }
    }
}
#endif
