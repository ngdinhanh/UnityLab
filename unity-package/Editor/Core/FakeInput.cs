// fakeinput: phím / trục / safe area giả cho code game đọc THẲNG UnityEngine.Input (Input Manager cũ) và Screen.safeArea, thứ EventSystem giả
// (InputSim.cs) không với tới. Lúc Play, chuyển các hàm đó của Unity sang hàm giả lập bằng cùng cơ chế với vá nóng (lệnh nhảy ở đầu mã máy,
// HotPatch.Detour); thoát Play hoặc clear thì trả mã gốc. Game không phải sửa gì.
//   POST /fakeinput { key: "Space", mode?: "press" | "down" | "up", frames? }   press: xuống ở khung sau, giữ frames khung (mặc định 2) rồi nhả
//   POST /fakeinput { axis: "Horizontal", value: 1 }                            GetAxis / GetAxisRaw trả value (null: bỏ)
//   POST /fakeinput { safeArea: [x, y, w, h] | null }                           Screen.safeArea (tai thỏ / thanh điều hướng giả)
//   POST /fakeinput { clear: true }                                              bỏ hết, trả mã gốc
// Phím giả cộng với phím thật (GetKey = giả || thật). Trục: đã giả một trục nào thì GetAxis của trục chưa giả trả 0 (hàm gốc là hàm nội bộ
// của Unity, không gọi lại được sau khi chuyển): Unity chạy ẩn vốn không có bàn phím / tay cầm thật nên không mất gì. Thử nghiệm: Windows x64, Mono.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using UnityEditor;
using UnityEngine;

namespace UnityLab
{
    internal static class FakeInput
    {
        static readonly Dictionary<KeyCode, (int down, int up)> keys = new Dictionary<KeyCode, (int, int)>();
        static readonly Dictionary<string, float> axes = new Dictionary<string, float>(StringComparer.Ordinal);
        static Rect? safeArea;
        static readonly List<MethodBase> redirected = new List<MethodBase>();
        static Func<KeyCode, bool> origKey, origKeyDown, origKeyUp;
        static Func<string, float> origAxis, origAxisRaw;

        [InitializeOnLoadMethod]
        static void Hook()
        {
            EditorApplication.playModeStateChanged += s => { if (s == PlayModeStateChange.ExitingPlayMode) Clear(); };
            AssemblyReloadEvents.beforeAssemblyReload += Clear;
        }

        public static Dictionary<string, object> Run(Dictionary<string, object> a)
        {
            if (a.TryGetValue("clear", out var cv) && cv is bool c && c) { int n = redirected.Count; Clear(); return Ok("cleared, " + n + " Unity method(s) restored"); }
            if (!EditorApplication.isPlaying) return Commands.Err("fakeinput only works in Play mode");
            if (!HotPatch.IsSupported(out var why)) return Commands.Err("fake input uses the hot reload machinery, which does not work here: " + why);
            var notes = new List<object>();
            if (a.TryGetValue("key", out var kv) && kv != null)
            {
                string rawKey = Convert.ToString(kv, System.Globalization.CultureInfo.InvariantCulture);
                if (!Enum.TryParse(rawKey, true, out KeyCode key)) return Commands.Err("unknown KeyCode " + kv + " (e.g. Space, Escape, A, Alpha1, LeftArrow, Mouse0)");
                string mode = a.TryGetValue("mode", out var mv) && mv != null ? Convert.ToString(mv, System.Globalization.CultureInfo.InvariantCulture).ToLowerInvariant() : "press";
                int frames = Math.Max(1, a.TryGetValue("frames", out var fv) && fv != null ? Convert.ToInt32(fv, System.Globalization.CultureInfo.InvariantCulture) : 2);
                Need("GetKey", ref origKey, "GetKeyInt", nameof(GetKey), notes);
                Need("GetKeyDown", ref origKeyDown, "GetKeyDownInt", nameof(GetKeyDown), notes);
                Need("GetKeyUp", ref origKeyUp, "GetKeyUpInt", nameof(GetKeyUp), notes);
                int f = Time.frameCount + 1;
                if (mode == "press") keys[key] = (f, f + frames);
                else if (mode == "down") keys[key] = (f, int.MaxValue);
                else if (mode == "up") keys[key] = keys.TryGetValue(key, out var k0) ? (k0.down, f) : (f - 1, f);
                else return Commands.Err("mode: press | down | up");
                // Đồng thời đẩy sang Unity New Input System (Keyboard.current) nếu project có com.unity.inputsystem
                if (SimInputSystem.IsAvailable)
                {
                    if (mode == "press") SimInputSystem.QueueKeyPress(rawKey, frames);
                    else if (mode == "down") SimInputSystem.QueueKey(rawKey, true);
                    else if (mode == "up") SimInputSystem.QueueKey(rawKey, false);
                }
                Hold.Need(mode == "press" ? frames + 2 : 2); // đang giữ: chạy đúng số khung để phím xuống / nhả xong (phía gọi chờ frame + frames + 2)
                FlightRecorder.RecordInput($"key:{key} ({mode})");
            }
            if (a.TryGetValue("axis", out var av) && av is string axis)
            {
                if (a.TryGetValue("value", out var vv) && vv != null)
                {
                    // trục không giả vẫn đọc giá trị thật (chuột, tay cầm, người chơi): hàm gốc gọi qua hàm nội bộ mà Input.GetAxis bọc
                    NeedAxis("GetAxis", ref origAxis, nameof(GetAxis), notes);
                    NeedAxis("GetAxisRaw", ref origAxisRaw, nameof(GetAxisRaw), notes);
                    axes[axis] = Convert.ToSingle(vv, System.Globalization.CultureInfo.InvariantCulture);
                }
                else
                {
                    axes.Remove(axis);
                    // không còn trục giả nào: trả Input.GetAxis / GetAxisRaw về như cũ
                    if (axes.Count == 0) RestoreAxes(notes);
                }
            }
            if (a.ContainsKey("safeArea"))
            {
                if (a["safeArea"] is List<object> r && r.Count == 4)
                {
                    // getter gốc không gọi lại được sau khi chuyển; trong Editor (không Device Simulator) safe area thật là cả màn hình
                    Redirect(typeof(Screen).GetProperty("safeArea").GetGetMethod(), typeof(FakeInput).GetMethod(nameof(SafeArea), BindingFlags.NonPublic | BindingFlags.Static), notes);
                    var inv = System.Globalization.CultureInfo.InvariantCulture;
                    safeArea = new Rect(Convert.ToSingle(r[0], inv), Convert.ToSingle(r[1], inv), Convert.ToSingle(r[2], inv), Convert.ToSingle(r[3], inv));
                }
                else
                {
                    safeArea = null;
                    RestoreSafeArea(notes);
                }
            }
            var res = Ok("ok");
            res["frame"] = Time.frameCount;
            res["redirected"] = redirected.Select(m => (object)(m.DeclaringType.Name + "." + m.Name)).ToList();
            if (notes.Count > 0) res["notes"] = notes;
            res["safeArea"] = safeArea.HasValue ? $"{safeArea.Value.x},{safeArea.Value.y} {safeArea.Value.width}x{safeArea.Value.height}" : "real";
            return res;
        }

        // Input.<name>(KeyCode) -> FakeInput.<shim>; hàm gốc gọi qua hàm nội bộ <inner>(KeyCode) của Unity
        static void Need(string name, ref Func<KeyCode, bool> orig, string inner, string shim, List<object> notes)
        {
            var m = typeof(Input).GetMethod(name, BindingFlags.Public | BindingFlags.Static, null, new[] { typeof(KeyCode) }, null);
            if (orig == null)
            {
                var im = typeof(Input).GetMethod(inner, BindingFlags.NonPublic | BindingFlags.Static, null, new[] { typeof(KeyCode) }, null);
                if (im == null) throw new Exception($"this Unity has no Input.{inner}: keys cannot be faked");
                orig = (Func<KeyCode, bool>)Delegate.CreateDelegate(typeof(Func<KeyCode, bool>), im);
            }
            Redirect(m, typeof(FakeInput).GetMethod(shim, BindingFlags.NonPublic | BindingFlags.Static), notes);
        }

        // Input.GetAxis(string) của Unity 6 là hàm bọc 7 byte IL: ldarg.0; call <hàm nội bộ>; ret (InputUnsafeUtility.GetAxis). Hàm nội bộ đó
        // chính là hàm gốc: giữ delegate tới nó rồi mới chuyển Input.GetAxis sang shim. Thân khác (Unity 2021 / 2022: hàm extern gọi thẳng vào
        // native, không có thân IL): vẫn giả như các bản trước, nhưng trục không giả đọc 0 trong lúc giả (ghi chú trong kết quả).
        static readonly HashSet<string> noOrigAxis = new HashSet<string>();
        static void NeedAxis(string name, ref Func<string, float> orig, string shim, List<object> notes)
        {
            var m = typeof(Input).GetMethod(name, BindingFlags.Public | BindingFlags.Static, null, new[] { typeof(string) }, null)
                    ?? throw new Exception("this Unity has no Input." + name + "(string): axes cannot be faked");
            if (orig == null && !noOrigAxis.Contains(name))
            {
                MethodBase inner = null;
                try
                {
                    var il = m.GetMethodBody()?.GetILAsByteArray();
                    if (il != null && il.Length == 7 && il[0] == 0x02 && il[1] == 0x28 && il[6] == 0x2A)
                        inner = m.Module.ResolveMethod(BitConverter.ToInt32(il, 2));
                }
                catch (Exception ex) { LabDebug.Swallow("FakeInput.NeedAxis", ex); inner = null; }
                if (inner is MethodInfo mi && mi.IsStatic && mi.ReturnType == typeof(float) && mi.GetParameters().Length == 1 && mi.GetParameters()[0].ParameterType == typeof(string))
                    orig = (Func<string, float>)Delegate.CreateDelegate(typeof(Func<string, float>), mi);
                else noOrigAxis.Add(name);
            }
            if (orig == null && !redirected.Contains(m))
                notes.Add("this Unity's Input." + name + " cannot call the real input while faked: axes that are not faked read 0 until the fake is removed");
            Redirect(m, typeof(FakeInput).GetMethod(shim, BindingFlags.NonPublic | BindingFlags.Static), notes);
        }

        static void RestoreAxes(List<object> notes)
        {
            foreach (var name in new[] { "GetAxis", "GetAxisRaw" })
            {
                var m = typeof(Input).GetMethod(name, BindingFlags.Public | BindingFlags.Static, null, new[] { typeof(string) }, null);
                if (m == null || !redirected.Contains(m)) continue;
                try { HotPatch.ActiveBackend.Restore(m); } catch (Exception ex) { LabDebug.Swallow("FakeInput.RestoreAxes", ex); }
                redirected.Remove(m);
                notes.Add("restored Input." + name);
            }
        }

        static void RestoreSafeArea(List<object> notes)
        {
            var m = typeof(Screen).GetProperty("safeArea")?.GetGetMethod();
            if (m == null || !redirected.Contains(m)) return;
            try { HotPatch.ActiveBackend.Restore(m); } catch (Exception ex) { LabDebug.Swallow("FakeInput.RestoreSafeArea", ex); }
            redirected.Remove(m);
            notes.Add("restored Screen.safeArea");
        }

        static void Redirect(MethodBase from, MethodBase to, List<object> notes)
        {
            if (from == null || redirected.Contains(from)) return;
            HotPatch.ActiveBackend.Redirect(from, to, false);
            redirected.Add(from);
            notes.Add("redirected " + from.DeclaringType.Name + "." + from.Name);
        }

        static void Clear()
        {
            foreach (var m in redirected) { try { HotPatch.ActiveBackend.Restore(m); } catch (Exception ex) { LabDebug.Swallow("FakeInput.Clear", ex); } }
            redirected.Clear();
            keys.Clear();
            axes.Clear();
            safeArea = null;
        }

        static bool Held(KeyCode k) => keys.TryGetValue(k, out var s) && Time.frameCount >= s.down && Time.frameCount < s.up;
        static bool GetKey(KeyCode k) => Held(k) || origKey(k);
        static bool GetKeyDown(KeyCode k) => (keys.TryGetValue(k, out var s) && Time.frameCount == s.down) || origKeyDown(k);
        static bool GetKeyUp(KeyCode k) => (keys.TryGetValue(k, out var s) && Time.frameCount == s.up) || origKeyUp(k);
        static float GetAxis(string name) => axes.TryGetValue(name, out var v) ? v : origAxis != null ? origAxis(name) : 0f;
        static float GetAxisRaw(string name) => axes.TryGetValue(name, out var v) ? v : origAxisRaw != null ? origAxisRaw(name) : 0f;
        static Rect SafeArea()
        {
            return safeArea ?? new Rect(0, 0, Screen.width, Screen.height);
        }

        static Dictionary<string, object> Ok(string text) => new Dictionary<string, object> { ["ok"] = true, ["text"] = text };
    }
}
