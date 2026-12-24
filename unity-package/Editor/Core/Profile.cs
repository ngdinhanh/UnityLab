// profile: tóm tắt hiệu năng N khung hình lúc Play, vài KB (thời gian khung, GC alloc, lệnh vẽ, các khoản tốn nhất của PlayerLoop), thay cho
// trace profiler hàng chục MB mà AI không đọc nổi.
//   POST /profile { frames?: 300 }   bắt đầu ghi (ProfilerRecorder), trả ngay { ok, started, frames }
//   POST /profile { read: true }     { ok, running } khi chưa đủ khung; đủ thì { ok, done, frames, frameMs: {avg, p50, p95, max}, worst: [...],
//                                     gcBytes: {total, perFrame, framesWithAlloc}, render: {batches, setPass, drawCalls}, top: [{name, msPerFrame, share}] }
// Chỉ lúc Play (cảnh đang chạy). Đọc xong thì tắt recorder.
using System;
using System.Collections.Generic;
using System.Linq;
using Unity.Profiling;
using Unity.Profiling.LowLevel.Unsafe;
using UnityEditor;
using UnityEngine;

namespace UnityLab
{
    internal static class Profile
    {
        // khoản của PlayerLoop hay tốn nhất trong game mobile / UI (thiếu marker nào trong bản Unity này thì bỏ qua)
        static readonly string[] Markers =
        {
            "Update.ScriptRunBehaviourUpdate", "PreLateUpdate.ScriptRunBehaviourLateUpdate", "FixedUpdate.ScriptRunBehaviourFixedUpdate",
            "Update.ScriptRunDelayedDynamicFrameRate", "FixedUpdate.PhysicsFixedUpdate", "FixedUpdate.Physics2DFixedUpdate",
            "PreLateUpdate.DirectorUpdateAnimationBegin", "PreLateUpdate.ParticleSystemBeginUpdateAll", "PostLateUpdate.PlayerUpdateCanvases",
            "PostLateUpdate.PlayerEmitCanvasGeometry", "PostLateUpdate.UpdateAllRenderers", "PostLateUpdate.FinishFrameRendering",
            "GC.Collect", "Loading.ReadObject", "Instantiate", "Destroy",
        };

        static int startFrame, wantFrames;
        static ProfilerRecorder main, gc, batches, setPass, drawCalls;
        static readonly List<(string name, ProfilerRecorder rec)> markers = new List<(string, ProfilerRecorder)>();
        static Dictionary<string, ProfilerRecorderHandle> cachedHandles;

        [InitializeOnLoadMethod]
        static void Init()
        {
            if (!BridgeServer.ShouldRun()) return;
            EditorApplication.playModeStateChanged += s => { if (s == PlayModeStateChange.ExitingPlayMode || s == PlayModeStateChange.EnteredEditMode) { Stop(); wantFrames = 0; } };
            AssemblyReloadEvents.beforeAssemblyReload += () => { Stop(); wantFrames = 0; };
            EditorApplication.quitting += () => { Stop(); wantFrames = 0; };
        }

        public static Dictionary<string, object> Run(Dictionary<string, object> a)
        {
            if (a != null && a.TryGetValue("kind", out var kv) && string.Equals(Convert.ToString(kv), "reload", StringComparison.OrdinalIgnoreCase))
                return ReloadProfiler.Snapshot();
            if (a.TryGetValue("read", out var rv) && rv is bool read && read) return Read();
            if (!EditorApplication.isPlaying) return Commands.Err("profile only works in Play mode (run play first)");
            Stop();
            // Editor chạy ẩn: Profiler tắt thì recorder của marker / "Main Thread" không có dữ liệu -> bật trong lúc ghi, trả lại khi xong
            profilerWas = UnityEngine.Profiling.Profiler.enabled;
            UnityEngine.Profiling.Profiler.enabled = true;
            // thời gian khung tự đo (dự phòng khi bản Unity không có recorder "Main Thread"): mỗi nhịp Editor lúc Play là một khung
            frameMs.Clear();
            lastFrame = Time.frameCount; lastTime = Time.realtimeSinceStartupAsDouble;
            EditorApplication.update -= Tick;
            EditorApplication.update += Tick;
            wantFrames = Math.Max(10, Math.Min(5000, a.TryGetValue("frames", out var fv) && fv != null ? Convert.ToInt32(fv) : 300));
            int cap = wantFrames + 5;
            if (cachedHandles == null)
            {
                cachedHandles = new Dictionary<string, ProfilerRecorderHandle>();
                var handles = new List<ProfilerRecorderHandle>();
                ProfilerRecorderHandle.GetAvailable(handles);
                foreach (var h in handles)
                {
                    var d = ProfilerRecorderHandle.GetDescription(h);
                    if (!cachedHandles.ContainsKey(d.Name)) cachedHandles[d.Name] = h;
                }
            }
            ProfilerRecorder Rec(string name) => cachedHandles.TryGetValue(name, out var h)
                ? new ProfilerRecorder(h, cap, ProfilerRecorderOptions.Default | ProfilerRecorderOptions.StartImmediately)
                : default;
            main = Rec("Main Thread");
            gc = Rec("GC Allocated In Frame");
            batches = Rec("Batches Count");
            setPass = Rec("SetPass Calls Count");
            drawCalls = Rec("Draw Calls Count");
            foreach (var m in Markers)
            {
                var r = Rec(m);
                if (r.Valid && r.IsRunning) markers.Add((m, r));
                else if (r.Valid) r.Dispose();
            }
            if (a.TryGetValue("markers", out var mv) && mv is List<object> extraMarkers)
            {
                var seen = new HashSet<string>(markers.Select(x => x.name), StringComparer.Ordinal);
                foreach (var item in extraMarkers)
                {
                    string name = Convert.ToString(item)?.Trim() ?? "";
                    if (name == "" || !seen.Add(name)) continue;
                    var r = Rec(name);
                    if (r.Valid && r.IsRunning) markers.Add((name, r));
                    else if (r.Valid) r.Dispose();
                }
            }
            startFrame = Time.frameCount;
            Hold.Need(wantFrames); // đang giữ (time { hold }): chạy đúng số khung cần đo rồi dừng
            return new Dictionary<string, object> { ["ok"] = true, ["started"] = startFrame, ["frames"] = wantFrames, ["markers"] = markers.Count, ["mainThread"] = main.Valid && main.IsRunning };
        }

        static Dictionary<string, object> Read()
        {
            if (wantFrames == 0) return Commands.Err("no profile running: start one with profile {frames}");
            int done = Time.frameCount - startFrame;
            if (done < wantFrames && EditorApplication.isPlaying)
                return new Dictionary<string, object> { ["ok"] = true, ["running"] = true, ["frames"] = done, ["want"] = wantFrames };
            var r = new Dictionary<string, object> { ["ok"] = true, ["done"] = true };
            var frameNs = Samples(main);
            if (frameNs.Count == 0 && frameMs.Count > 0) { frameNs = frameMs.Select(x => (long)(x * 1e6)).ToList(); r["frameSource"] = "measured (wall clock per frame, includes rendering / Editor)"; }
            if (frameNs.Count > wantFrames) frameNs = frameNs.GetRange(0, wantFrames);
            r["frames"] = frameNs.Count;
            if (frameNs.Count > 0)
            {
                var ms = frameNs.Select(x => x / 1e6).ToList();
                var sorted = ms.OrderBy(x => x).ToList();
                double P(double q) => sorted[Math.Min(sorted.Count - 1, (int)Math.Floor(q * sorted.Count))];
                r["frameMs"] = new Dictionary<string, object> { ["avg"] = R(ms.Average()), ["p50"] = R(P(0.5)), ["p95"] = R(P(0.95)), ["max"] = R(sorted.Last()) };
                r["worst"] = ms.Select((v, i) => (v, i)).OrderByDescending(x => x.v).Take(5)
                    .Select(x => (object)$"frame {startFrame + x.i}: {R(x.v)} ms").ToList();
            }
            int limit = frameNs.Count > 0 ? frameNs.Count : wantFrames;
            var gcB = Samples(gc, limit);
            if (gcB.Count > 0)
                r["gcBytes"] = new Dictionary<string, object> { ["total"] = gcB.Sum(), ["perFrame"] = (long)gcB.Average(), ["framesWithAlloc"] = gcB.Count(x => x > 0) };
            var render = new Dictionary<string, object>();
            void Avg(string k, ProfilerRecorder rec) { var s = Samples(rec, limit); if (s.Count > 0) render[k] = R(s.Average()); }
            Avg("batches", batches); Avg("setPass", setPass); Avg("drawCalls", drawCalls);
            if (render.Count > 0) r["render"] = render;
            double total = frameNs.Count > 0 ? frameNs.Sum() : 0;
            r["top"] = markers.Select(m => (m.name, s: Samples(m.rec, limit))).Where(x => x.s.Count > 0)
                .Select(x => (x.name, sum: (double)x.s.Sum(), n: x.s.Count)).OrderByDescending(x => x.sum).Take(8)
                .Select(x => (object)new Dictionary<string, object>
                {
                    ["name"] = x.name, ["msPerFrame"] = R(x.sum / Math.Max(1, x.n) / 1e6), ["share"] = total > 0 ? R(x.sum / total * 100) + "%" : "?",
                }).ToList();
            r["memory"] = new Dictionary<string, object>
            {
                ["totalAllocatedMB"] = R(UnityEngine.Profiling.Profiler.GetTotalAllocatedMemoryLong() / (1024.0 * 1024.0)),
                ["totalReservedMB"] = R(UnityEngine.Profiling.Profiler.GetTotalReservedMemoryLong() / (1024.0 * 1024.0)),
                ["monoUsedMB"] = R(UnityEngine.Profiling.Profiler.GetMonoUsedSizeLong() / (1024.0 * 1024.0)),
                ["monoHeapMB"] = R(UnityEngine.Profiling.Profiler.GetMonoHeapSizeLong() / (1024.0 * 1024.0)),
            };
            Stop();
            wantFrames = 0;
            return r;
        }

        static List<long> Samples(ProfilerRecorder rec, int maxCount = 0)
        {
            var list = new List<long>();
            if (!rec.Valid || (!rec.IsRunning && rec.Count == 0)) return list;
            var buf = new List<ProfilerRecorderSample>();
            rec.CopyTo(buf);
            int n = maxCount > 0 && buf.Count > maxCount ? maxCount : buf.Count;
            for (int i = 0; i < n; i++) list.Add(buf[i].Value);
            return list;
        }

        static double R(double v) => Math.Round(v, 2);

        static bool? profilerWas;
        static readonly List<double> frameMs = new List<double>();
        static int lastFrame;
        static double lastTime;

        static void Tick()
        {
            if (!EditorApplication.isPlaying || frameMs.Count >= wantFrames + 5) { EditorApplication.update -= Tick; return; }
            int f = Time.frameCount;
            double t = Time.realtimeSinceStartupAsDouble;
            if (f > lastFrame) { frameMs.Add((t - lastTime) * 1000.0 / (f - lastFrame)); lastFrame = f; lastTime = t; }
        }

        static void Stop()
        {
            EditorApplication.update -= Tick;
            if (profilerWas.HasValue) { UnityEngine.Profiling.Profiler.enabled = profilerWas.Value; profilerWas = null; }
            foreach (var r in new[] { main, gc, batches, setPass, drawCalls }) if (r.Valid) r.Dispose();
            foreach (var m in markers) if (m.rec.Valid) m.rec.Dispose();
            markers.Clear();
            main = gc = batches = setPass = drawCalls = default;
        }
    }
}
