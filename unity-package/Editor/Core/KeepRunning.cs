// Giữ game chạy khi Editor mất focus trong lúc scenario chạy.
//
// Editor có giao diện: người dùng chuyển sang cửa sổ khác thì Unity gửi OnApplicationFocus(false) cho game; nhiều game tự dừng bằng
// Time.timeScale = 0 (Rap: TimerManager.OnAppPaused). Bước `wait {seconds}` của scenario chờ thời gian game, nên kẹt tới hết giờ
// ("game time did not reach"). Không chặn được message của Unity, nên: lúc bật (scenario gửi keeprunning {on: true} khi bắt đầu, tắt khi xong),
// mỗi nhịp Editor nhớ timeScale khi Editor còn focus; trong 2 s sau lúc mất focus mà timeScale thành 0 (do game) thì trả lại giá trị cũ, đếm số
// lần (status.keptRunning) để scenario báo rõ. Bước eval tự đặt timeScale = 0 lúc Editor không focus (ngoài 2 s đó) thì giữ nguyên.
// Chạy ẩn (batchmode) không có focus: không làm gì.
using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;

namespace UnityLab
{
    [InitializeOnLoad]
    internal static class KeepRunning
    {
        const string OnKey = "UnityLab.KeepRunning.On";
        const string CountKey = "UnityLab.KeepRunning.Count";
        static float lastScale = 1f;   // timeScale lần cuối thấy lúc Editor còn focus
        static double lostAt = -1;     // giờ Editor (s) lúc vừa mất focus; -1: không trong cửa sổ theo dõi
        static bool wasFocused = true;
        internal static bool? fakeFocus; // selftest: giả Editor mất / có focus (chạy ẩn không có focus thật)

        static bool isOn, tickHooked;
        static long untilTicks;
        static int count;

        static KeepRunning()
        {
            if (!BridgeServer.ShouldRun()) return;
            isOn = SessionState.GetBool(OnKey, false);
            long.TryParse(SessionState.GetString(UntilKey, ""), out untilTicks);
            count = SessionState.GetInt(CountKey, 0);
            if (On) EnsureTick(true);
        }

        static void EnsureTick(bool enable)
        {
            if (enable == tickHooked) return;
            tickHooked = enable;
            if (enable) EditorApplication.update += Tick;
            else EditorApplication.update -= Tick;
        }

        const string UntilKey = "UnityLab.KeepRunning.Until"; // scenario hỏng giữa chừng không tắt: tự hết hạn sau 30 phút (giờ UTC, ticks)
        public static bool On => isOn && DateTime.UtcNow.Ticks < untilTicks;
        public static int Count => count;

        public static Dictionary<string, object> Cmd(Dictionary<string, object> a)
        {
            if (a.TryGetValue("fakeFocus", out var fv)) { fakeFocus = fv is bool fb ? fb : (bool?)null; return new Dictionary<string, object> { ["ok"] = true }; }
            bool on = a.TryGetValue("on", out var ov) && ov is bool b && b;
            int before = count;
            isOn = on;
            SessionState.SetBool(OnKey, on);
            if (on)
            {
                count = 0;
                untilTicks = DateTime.UtcNow.AddMinutes(30).Ticks;
                SessionState.SetInt(CountKey, 0);
                SessionState.SetString(UntilKey, untilTicks.ToString());
            }
            EnsureTick(on);
            bool focused = fakeFocus ?? UnityEditorInternal.InternalEditorUtility.isApplicationActive;
            wasFocused = focused;
            lostAt = on && !focused && EditorApplication.isPlaying ? EditorApplication.timeSinceStartup : -1;
            if (EditorApplication.isPlaying && Time.timeScale > 0) lastScale = Time.timeScale;
            return new Dictionary<string, object> { ["ok"] = true, ["on"] = on, ["restored"] = on ? 0 : before };
        }

        static void Tick()
        {
            if (!On) { wasFocused = true; lostAt = -1; EnsureTick(false); return; }
            if (!EditorApplication.isPlaying || (Application.isBatchMode && fakeFocus == null)) { wasFocused = true; lostAt = -1; return; }
            bool focused = fakeFocus ?? UnityEditorInternal.InternalEditorUtility.isApplicationActive;
            double now = EditorApplication.timeSinceStartup;
            if (focused)
            {
                if (Time.timeScale > 0) lastScale = Time.timeScale;
                lostAt = -1;
            }
            else if (wasFocused) lostAt = now;
            wasFocused = focused;
            if (lostAt < 0) return;
            if (now - lostAt > 2) { lostAt = -1; return; }
            if (Time.timeScale == 0f && lastScale > 0f && !EditorApplication.isPaused)
            {
                Time.timeScale = lastScale;
                SessionState.SetInt(CountKey, ++count);
                Debug.Log($"[UnityLab] the game set Time.timeScale = 0 when the Editor lost focus (OnApplicationFocus(false)); restored it to {lastScale} so the running scenario keeps going");
            }
        }
    }
}
