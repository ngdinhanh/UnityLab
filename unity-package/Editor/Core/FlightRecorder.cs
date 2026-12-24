// FlightRecorder: bộ ghi vòng đệm 180 khung hình luôn bật khi Play (~40 KB RAM, 0 eval, không ảnh hưởng FPS).
// Ghi lại từng khung: frame, gameTime, dt, frameMs, gcAllocBytes, scene, inputs giả đã gửi, log cảnh báo/lỗi.
// Khi có Exception / Assert lúc Play: tự chụp đông lạnh vòng đệm vào lastCrashSnapshot để AI truy ngược đúng 180 khung dẫn tới crash.
//   POST /recorder { frames?: 60, crash?: false, clear?: false, enable?: bool }
using System;
using System.Collections.Generic;
using System.Text;
using Unity.Profiling;
using UnityEditor;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace UnityLab
{
    [InitializeOnLoad]
    internal static class FlightRecorder
    {
        const int Capacity = 180;
        const int MaxPendingInputs = 16;
        const int MaxPendingLogs = 12;

        sealed class Slot
        {
            public int frame;
            public float gameTime;
            public float dt;
            public double frameMs;
            public long gcBytes;
            public string scene;
            public List<string> inputs;
            public List<string> logs;
        }

        static readonly Slot[] Ring = new Slot[Capacity];
        static int head, count, totalCaptured;
        static int lastRecordedFrame = -1;
        static double lastTickTime;
        static bool enabled = true;
        static bool active;
        static ProfilerRecorder gcAllocRec;

        static readonly object PendingLock = new object();
        static readonly List<string> PendingInputs = new List<string>();
        static readonly List<string> PendingLogs = new List<string>();

        static List<Dictionary<string, object>> lastCrashSnapshot;
        static string lastCrashReason;
        static int lastCrashFrame;

        static FlightRecorder()
        {
            if (!BridgeServer.ShouldRun()) return;
            EditorApplication.playModeStateChanged += OnPlayState;
            AssemblyReloadEvents.beforeAssemblyReload += StopRecording;
            EditorApplication.quitting += StopRecording;
            if (EditorApplication.isPlaying) StartRecording();
        }

        static void EnsureRing()
        {
            if (Ring[0] != null) return;
            for (int i = 0; i < Capacity; i++) Ring[i] = new Slot();
        }

        static void OnPlayState(PlayModeStateChange s)
        {
            if (s == PlayModeStateChange.EnteredPlayMode) StartRecording();
            else if (s == PlayModeStateChange.ExitingPlayMode || s == PlayModeStateChange.EnteredEditMode) StopRecording();
        }

        static void StartRecording()
        {
            if (!enabled || active) return;
            EnsureRing();
            active = true;
            head = 0; count = 0; totalCaptured = 0;
            lastRecordedFrame = -1;
            lastTickTime = EditorApplication.timeSinceStartup;
            lastCrashSnapshot = null;
            lastCrashReason = null;
            lastCrashFrame = 0;
            crashCaptured = false;
            cachedScene = default;
            cachedSceneName = null;
            lock (PendingLock) { PendingInputs.Clear(); PendingLogs.Clear(); }
            try { gcAllocRec = ProfilerRecorder.StartNew(ProfilerCategory.Memory, "GC Allocated In Frame"); }
            catch (Exception ex) { LabDebug.Swallow("FlightRecorder.StartRecording.gcAlloc", ex); gcAllocRec = default; }
            Application.logMessageReceived -= OnLog;
            Application.logMessageReceived += OnLog;
            EditorApplication.update -= Tick;
            EditorApplication.update += Tick;
        }

        static void StopRecording()
        {
            if (!active) return;
            active = false;
            EditorApplication.update -= Tick;
            Application.logMessageReceived -= OnLog;
            try { if (gcAllocRec.Valid) gcAllocRec.Dispose(); } catch (Exception ex) { LabDebug.Swallow("FlightRecorder.StopRecording.dispose", ex); }
            gcAllocRec = default;
            cachedScene = default;
            cachedSceneName = null;
        }

        internal static void RecordInput(string summary)
        {
            if (!active || string.IsNullOrEmpty(summary)) return;
            lock (PendingLock)
            {
                if (PendingInputs.Count < MaxPendingInputs)
                    PendingInputs.Add(summary.Length > 120 ? summary.Substring(0, 120) : summary);
            }
        }

        static void OnLog(string condition, string stackTrace, LogType type)
        {
            if (!active) return;
            if (type != LogType.Error && type != LogType.Exception && type != LogType.Assert && type != LogType.Warning) return;
            string msg = condition ?? "";
            int nl = msg.IndexOf('\n');
            if (nl >= 0) msg = msg.Substring(0, nl);
            if (msg.Length > 160) msg = msg.Substring(0, 160) + "…";
            string entry = type.ToString().ToLowerInvariant() + ": " + msg;
            lock (PendingLock)
            {
                if (PendingLogs.Count < MaxPendingLogs) PendingLogs.Add(entry);
            }
            if ((type == LogType.Exception || type == LogType.Assert) && !crashCaptured && lastCrashSnapshot == null)
            {
                crashCaptured = true;
                // Chốt khung hiện tại và chụp vòng đệm trước khi crash trôi mất khỏi bộ đệm 180 khung
                FlushFrame(force: true);
                lastCrashReason = entry;
                lastCrashFrame = Time.frameCount;
                lastCrashSnapshot = ExportFrames(Capacity);
            }
        }

        static bool crashCaptured;
        static Scene cachedScene;
        static string cachedSceneName;

        static string GetCachedSceneName()
        {
            var act = SceneManager.GetActiveScene();
            if (act != cachedScene)
            {
                cachedScene = act;
                cachedSceneName = act.name;
            }
            return cachedSceneName;
        }

        static void Tick()
        {
            if (!active || !EditorApplication.isPlaying) return;
            FlushFrame(force: false);
        }

        static void FlushFrame(bool force)
        {
            int f = Time.frameCount;
            if (f == lastRecordedFrame)
            {
                if (!force || count == 0) return;
                var cur = Ring[(head - 1 + Capacity) % Capacity];
                cur.scene = GetCachedSceneName();
                lock (PendingLock)
                {
                    if (PendingInputs.Count > 0)
                    {
                        if (cur.inputs == null) cur.inputs = new List<string>(PendingInputs);
                        else cur.inputs.AddRange(PendingInputs);
                        PendingInputs.Clear();
                    }
                    if (PendingLogs.Count > 0)
                    {
                        if (cur.logs == null) cur.logs = new List<string>(PendingLogs);
                        else cur.logs.AddRange(PendingLogs);
                        PendingLogs.Clear();
                    }
                }
                return;
            }
            double now = EditorApplication.timeSinceStartup;
            double fms = lastRecordedFrame >= 0 ? Math.Max(0.0, (now - lastTickTime) * 1000.0) : 0.0;
            lastTickTime = now;
            lastRecordedFrame = f;

            var s = Ring[head];
            head = (head + 1) % Capacity;
            if (count < Capacity) count++;
            totalCaptured++;

            s.frame = f;
            s.gameTime = Time.time;
            s.dt = Time.deltaTime;
            s.frameMs = fms;
            s.gcBytes = gcAllocRec.Valid ? gcAllocRec.LastValue : 0;
            s.scene = GetCachedSceneName();
            lock (PendingLock)
            {
                if (PendingInputs.Count > 0) { s.inputs = new List<string>(PendingInputs); PendingInputs.Clear(); }
                else s.inputs = null;
                if (PendingLogs.Count > 0) { s.logs = new List<string>(PendingLogs); PendingLogs.Clear(); }
                else s.logs = null;
            }
        }

        static List<Dictionary<string, object>> ExportFrames(int maxFrames)
        {
            int take = Math.Min(count, Math.Max(1, maxFrames));
            var list = new List<Dictionary<string, object>>(take);
            int start = (head - take + Capacity) % Capacity;
            for (int i = 0; i < take; i++)
            {
                var s = Ring[(start + i) % Capacity];
                var d = new Dictionary<string, object>
                {
                    ["frame"] = s.frame,
                    ["t"] = Math.Round(s.gameTime, 3),
                    ["dt"] = Math.Round(s.dt, 4),
                    ["ms"] = Math.Round(s.frameMs, 2),
                    ["gc"] = s.gcBytes,
                    ["scene"] = s.scene ?? "",
                };
                if (s.inputs != null && s.inputs.Count > 0) d["inputs"] = new List<object>(s.inputs);
                if (s.logs != null && s.logs.Count > 0) d["logs"] = new List<object>(s.logs);
                list.Add(d);
            }
            return list;
        }

        public static Dictionary<string, object> Run(Dictionary<string, object> a)
        {
            if (a != null && a.TryGetValue("enable", out var ev) && ev is bool eb)
            {
                enabled = eb;
                if (!eb) StopRecording();
                else if (EditorApplication.isPlaying) StartRecording();
            }
            if (a != null && a.TryGetValue("clear", out var cv) && cv is bool cb && cb)
            {
                head = 0; count = 0; lastCrashSnapshot = null; lastCrashReason = null; lastCrashFrame = 0;
                lock (PendingLock) { PendingInputs.Clear(); PendingLogs.Clear(); }
            }
            bool wantCrash = a != null && a.TryGetValue("crash", out var crv) && crv is bool crb && crb;
            int wantFrames = a != null && a.TryGetValue("frames", out var fv) && fv != null ? Math.Max(1, Math.Min(Capacity, Convert.ToInt32(fv))) : 60;

            List<Dictionary<string, object>> frames;
            bool fromCrash = false;
            if (wantCrash && lastCrashSnapshot != null)
            {
                fromCrash = true;
                int skip = Math.Max(0, lastCrashSnapshot.Count - wantFrames);
                frames = lastCrashSnapshot.GetRange(skip, lastCrashSnapshot.Count - skip);
            }
            else
            {
                frames = ExportFrames(wantFrames);
            }

            // Chỉ xuất dòng tóm tắt gọn (khung có input/log/spike hoặc 10 khung cuối) để tiết kiệm token cho AI
            var sb = new StringBuilder();
            sb.Append("FlightRecorder: ").Append(frames.Count).Append(" frame(s)");
            if (fromCrash) sb.Append(" [CRASH SNAPSHOT @ f").Append(lastCrashFrame).Append(": ").Append(lastCrashReason).Append(']');
            else if (lastCrashReason != null) sb.Append(" (crash captured @ f").Append(lastCrashFrame).Append(')');
            sb.Append('\n');
            int tailStart = Math.Max(0, frames.Count - 12);
            for (int i = 0; i < frames.Count; i++)
            {
                var fr = frames[i];
                bool interesting = i >= tailStart || fr.ContainsKey("inputs") || fr.ContainsKey("logs") || Convert.ToDouble(fr["ms"]) >= 33.3;
                if (!interesting) continue;
                sb.Append("  f").Append(fr["frame"]).Append(" t=").Append(fr["t"]).Append("s ").Append(fr["ms"]).Append("ms");
                long gc = Convert.ToInt64(fr["gc"]);
                if (gc > 0) sb.Append(" gc=").Append(gc).Append('B');
                if (fr.TryGetValue("inputs", out var iv) && iv is List<object> il && il.Count > 0)
                    sb.Append("  in=[").Append(string.Join("; ", il)).Append(']');
                if (fr.TryGetValue("logs", out var lv) && lv is List<object> ll && ll.Count > 0)
                    sb.Append("  log=[").Append(string.Join("; ", ll)).Append(']');
                sb.Append('\n');
            }

            var res = new Dictionary<string, object>
            {
                ["ok"] = true,
                ["enabled"] = enabled,
                ["recording"] = active,
                ["capacity"] = Capacity,
                ["totalCaptured"] = totalCaptured,
                ["hasCrashSnapshot"] = lastCrashSnapshot != null,
                ["fromCrashSnapshot"] = fromCrash,
                ["frames"] = new List<object>(frames),
                ["text"] = sb.ToString().TrimEnd(),
            };
            if (lastCrashReason != null)
            {
                res["crashReason"] = lastCrashReason;
                res["crashFrame"] = lastCrashFrame;
            }
            return res;
        }
    }
}
