// hold: lúc time { fixed } game ĐỨNG YÊN giữa các lệnh, chỉ chạy đúng số khung hình mà một lệnh cần rồi dừng lại.
//   Vì sao: chạy ẩn với fixed, game chạy ~40 lần thời gian thực. Để nó chạy tự do thì giữa hai bước của một scenario (một eval mất ~100 ms thật)
//   game đã trôi vài giây, và "chờ N khung / N giây" do phía gọi hỏi vòng status luôn vượt quá một đoạn không cố định: mỗi lần chạy ra một
//   số khác (bench C9: 7 scenario hỏng vì vậy ở 4 / 10 việc). Giữ đứng thì mọi lần quan sát rơi đúng khung hình được hỏi.
//   Cách dừng: bỏ tạm dừng, một bước trong PlayerLoop (PreLateUpdate, như watch) đếm Time.frameCount, tới khung đích thì EditorApplication.isPaused
//   = true: khung đó chạy xong rồi game dừng (đo: +1 / +90 / +600 khung đúng tuyệt đối, mỗi khung đúng 1 / fps giây). Không dùng
//   EditorApplication.Step(): mỗi Step tiến 0,02 s bất kể captureDeltaTime (600 khung = 12 s thay vì 10 s lúc fixed 60).
//   time { fixed, hold: true }      bật (scenario gửi mặc định khi đặt fixed)        time { hold: false } / { fixed: 0 } / { pause: false }: thôi
//   time { advance: n }             chạy đúng n khung rồi dừng (cần fixed)
//   play { scene, fixed, seed, hold: true }   áp fixed / seed TRƯỚC khung hình đầu và đứng ngay khi vào Play (Awake / OnEnable đã chạy)
//   Lệnh cần khung hình (input, phím giả, gamesize, chụp Game view, watch / trace / profile có số khung) tự xin đúng số khung của nó (Need).
using System;
using System.Globalization;
using UnityEditor;
using UnityEngine;
using UnityEngine.LowLevel;

namespace UnityLab
{
    internal static class Hold
    {
        const string OnKey = "UnityLab.Hold.On";            // sống qua nạp lại domain giữa lúc Play
        const string PendingKey = "UnityLab.Hold.Pending";  // play { fixed, seed, hold }: "fps|seed|hold", áp ở EnteredPlayMode (sau nạp domain nếu có)
        static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        static bool on;        // đang giữ: tới runUntil thì dừng
        static bool once;      // không giữ, nhưng lượt chạy này dừng ở runUntil (time { step } / { advance } lúc fixed mà không hold)
        static int runUntil;   // Time.frameCount đích
        static bool seededInArm; // true nếu Arm đã gọi Random.InitState trong cùng domain (FastPlay không reload domain -> tránh reset RNG lần 2 sau Awake)
        struct HoldStep { }

        public static bool On => on;
        public static int RunUntil => runUntil;

        [InitializeOnLoadMethod]
        static void Init()
        {
            if (!BridgeServer.ShouldRun()) return;
            on = SessionState.GetBool(OnKey, false) && EditorApplication.isPlaying;
            if (on) { runUntil = Time.frameCount; Hook(); }
            AssemblyReloadEvents.beforeAssemblyReload += Unhook;
            EditorApplication.playModeStateChanged += s =>
            {
                if (s == PlayModeStateChange.EnteredPlayMode) ApplyPending();
                else if (s == PlayModeStateChange.ExitingPlayMode || s == PlayModeStateChange.EnteredEditMode)
                {
                    on = false; once = false; seededInArm = false;
                    Unhook();
                    SessionState.EraseBool(OnKey);
                    if (s == PlayModeStateChange.EnteredEditMode) SessionState.EraseString(PendingKey);
                }
            };
        }

        // play { fixed, seed, hold }: gọi ngay trước EditorApplication.isPlaying = true
        public static void Arm(float fps, int? seed, bool hold)
        {
            SessionState.SetString(PendingKey, fps.ToString("R", Inv) + "|" + (seed.HasValue ? seed.Value.ToString(Inv) : "") + "|" + (hold ? "1" : "0"));
            // áp luôn: Awake / OnEnable của game (chạy trước EnteredPlayMode) thấy đúng seed
            seededInArm = seed.HasValue;
            if (seed.HasValue) UnityEngine.Random.InitState(seed.Value);
        }

        static void ApplyPending()
        {
            string p = SessionState.GetString(PendingKey, "");
            SessionState.EraseString(PendingKey);
            bool alreadySeeded = seededInArm;
            seededInArm = false;
            if (p.Length == 0) return;
            var parts = p.Split('|');
            float fps = float.Parse(parts[0], Inv);
            if (parts.Length > 1 && parts[1].Length > 0 && !alreadySeeded) UnityEngine.Random.InitState(int.Parse(parts[1], Inv));
            if (fps <= 0) return;
            Time.captureDeltaTime = 1f / fps;
            InputSim.Uncap(true);
            if (parts.Length > 2 && parts[2] == "1") Set(true);
        }

        // bật: dừng ngay ở khung hiện tại. Tắt: thôi giữ (resume: cho game chạy tiếp)
        public static void Set(bool hold, bool resume = false)
        {
            on = hold; once = false;
            if (hold) SessionState.SetBool(OnKey, true); else SessionState.EraseBool(OnKey);
            if (!EditorApplication.isPlaying) return;
            if (hold)
            {
                runUntil = Time.frameCount;
                Hook();
                EditorApplication.isPaused = true;
            }
            else
            {
                Unhook();
                if (resume) EditorApplication.isPaused = false;
            }
        }

        // một lệnh cần thêm `frames` khung hình kể từ bây giờ (chỉ có tác dụng lúc đang giữ): chạy tới đó rồi dừng. Gọi nhiều lần: lấy đích xa nhất
        public static void Need(int frames)
        {
            if (!on || frames <= 0 || !EditorApplication.isPlaying) return;
            runUntil = Math.Max(runUntil, Time.frameCount + frames);
            Hook();
            EditorApplication.isPaused = false;
        }

        // time { advance: n } / { step: n } lúc fixed: chạy đúng n khung rồi dừng, kể cả khi không giữ. Trả khung đích
        public static int Advance(int frames)
        {
            if (!EditorApplication.isPlaying || frames <= 0) return Time.frameCount;
            // đang chạy dở một lượt trước (runUntil còn ở phía trước): nối thêm; không thì tính từ khung hiện tại
            runUntil = Math.Max(runUntil, Time.frameCount) + frames;
            if (!on) once = true;
            Hook();
            EditorApplication.isPaused = false;
            return runUntil;
        }

        // watch / trace dừng sớm (until đúng): dừng ở khung này thay vì chạy hết số khung đã xin
        public static void StopHere()
        {
            if (!on || !EditorApplication.isPlaying) return;
            runUntil = Time.frameCount;
            EditorApplication.isPaused = true;
        }

        static void OnFrame()
        {
            if ((!on && !once) || !EditorApplication.isPlaying)
            {
                if (!on && !once) Unhook();
                return;
            }
            if (Time.frameCount < runUntil) return;
            once = false;
            EditorApplication.isPaused = true;
            if (!on) Unhook();
        }

        // Bước trong PreLateUpdate. Unity / game có thể đặt lại PlayerLoop (vào Play, SetPlayerLoop của game): kiểm bước còn đó mỗi lần cần
        static void Hook()
        {
            var loop = PlayerLoop.GetCurrentPlayerLoop();
            if (Has(loop)) return;
            if (Append(ref loop)) PlayerLoop.SetPlayerLoop(loop);
        }

        static void Unhook()
        {
            var loop = PlayerLoop.GetCurrentPlayerLoop();
            if (!Has(loop)) return;
            if (Remove(ref loop)) PlayerLoop.SetPlayerLoop(loop);
        }

        static bool Remove(ref PlayerLoopSystem sys)
        {
            if (sys.subSystemList == null) return false;
            bool changed = false;
            int keep = 0;
            for (int i = 0; i < sys.subSystemList.Length; i++)
                if (sys.subSystemList[i].type != typeof(HoldStep)) keep++;
            if (keep != sys.subSystemList.Length)
            {
                var next = new PlayerLoopSystem[keep];
                int k = 0;
                for (int i = 0; i < sys.subSystemList.Length; i++)
                    if (sys.subSystemList[i].type != typeof(HoldStep)) next[k++] = sys.subSystemList[i];
                sys.subSystemList = next;
                changed = true;
            }
            for (int i = 0; i < sys.subSystemList.Length; i++)
            {
                var c = sys.subSystemList[i];
                if (Remove(ref c)) { sys.subSystemList[i] = c; changed = true; }
            }
            return changed;
        }

        static bool Has(PlayerLoopSystem sys)
        {
            if (sys.type == typeof(HoldStep)) return true;
            if (sys.subSystemList == null) return false;
            foreach (var c in sys.subSystemList) if (Has(c)) return true;
            return false;
        }

        static bool Append(ref PlayerLoopSystem sys)
        {
            if (sys.type == typeof(UnityEngine.PlayerLoop.PreLateUpdate))
            {
                var list = sys.subSystemList ?? new PlayerLoopSystem[0];
                var next = new PlayerLoopSystem[list.Length + 1];
                Array.Copy(list, next, list.Length);
                next[list.Length] = new PlayerLoopSystem { type = typeof(HoldStep), updateDelegate = OnFrame };
                sys.subSystemList = next;
                return true;
            }
            if (sys.subSystemList == null) return false;
            for (int i = 0; i < sys.subSystemList.Length; i++)
            {
                var c = sys.subSystemList[i];
                if (Append(ref c)) { sys.subSystemList[i] = c; return true; }
            }
            return false;
        }
    }
}
