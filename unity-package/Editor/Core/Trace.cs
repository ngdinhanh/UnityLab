// trace (phía Unity): bộ thu nhận lời gọi cho logpoint hàm tạm thời qua vá nóng (tools/hotpatch POST /trace -> HotPatch.Apply ephemeral).
// Hàm thay thế gọi UnityLab.Trace.Begin / End trong try-finally. Khi đủ số lời gọi (calls) hoặc số khung / giây (frames / seconds),
// Trace khóa ghi ngay cuối khung đó (không lọt lời gọi khung kế tiếp) và client gọi untrace để trả hàm về mã gốc theo đĩa.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using UnityEditor;
using UnityEngine;
using UnityEngine.LowLevel;

namespace UnityLab
{
    [InitializeOnLoad]
    public static class Trace
    {
        struct TraceStep { }

        const int MaxDurationSamples = 50000;
        const long HardCapMs = 120000;

        static readonly object gate = new object();
        static readonly int mainThreadId;

        static volatile int volatileActiveId;
        static volatile bool volatileRecording;
        static long hardDeadlineTicks;
        static bool hooked;
        static bool active;
        static bool done;
        static bool inPlay;

        static string methodName;
        static string exprText;
        static bool wantArgs;
        static bool wantExpr;
        static int maxEntries = 50;
        static int wantFrames;
        static double wantSeconds;
        static int wantCalls;

        static int startFrame;
        static int endFrame;
        static int lastFrame;
        static int framesRun;
        static volatile int cachedFrame;
        static double startTime;
        static double endTime;
        static string stoppedBy;

        static volatile int volatileEntryCount;
        static int totalCalls;
        static int exceptionCount;
        static double sumMs;
        static double minMs;
        static double maxMs;
        static readonly List<double> durationsMs = new List<double>();
        static readonly List<object> entries = new List<object>();

        static int pendingHoldStop;
        static int pendingNotifyWaiters;

        static void DrainMainThreadSignals()
        {
            if (Interlocked.Exchange(ref pendingHoldStop, 0) != 0)
            {
                try { Hold.StopHere(); } catch (Exception ex) { LabDebug.Swallow("Trace.Drain.HoldStop", ex); }
            }
            if (Interlocked.Exchange(ref pendingNotifyWaiters, 0) != 0)
            {
                try { BridgeServer.NotifyWaiters(); } catch (Exception ex) { LabDebug.Swallow("Trace.Drain.Notify", ex); }
            }
        }

        static bool drainHooked;

        static void EnsureDrainHook()
        {
            if (drainHooked) return;
            drainHooked = true;
            EditorApplication.update += DrainMainThreadSignals;
        }

        static void RemoveDrainHook()
        {
            if (!drainHooked) return;
            drainHooked = false;
            EditorApplication.update -= DrainMainThreadSignals;
        }

        static Trace()
        {
            mainThreadId = Thread.CurrentThread.ManagedThreadId;
            if (!BridgeServer.ShouldRun()) return;
            AssemblyReloadEvents.beforeAssemblyReload += StopAll;
            UnityEditor.Compilation.CompilationPipeline.compilationStarted += _ => StopAll();
            EditorApplication.quitting += StopAll;
            EditorApplication.playModeStateChanged += s =>
            {
                if (s == PlayModeStateChange.ExitingPlayMode)
                {
                    lock (gate)
                    {
                        if (volatileRecording && (wantFrames > 0 || wantSeconds > 0))
                            FinishLocked("exited_play", cachedFrame, ReadCachedTime());
                    }
                    Unhook();
                }
            };
        }

        static void ExpireQuietly()
        {
            try
            {
                bool stopHold = false;
                lock (gate)
                {
                    if (volatileRecording)
                    {
                        FinishLocked("expired", cachedFrame, ReadCachedTime());
                        stopHold = inPlay;
                    }
                }
                if (stopHold) Interlocked.Exchange(ref pendingHoldStop, 1);
            }
            catch (Exception ex) { LabDebug.Swallow("Trace.ExpireQuietly", ex); }
        }

        // Gọi từ đầu hàm đã vá nóng: trả false ngay (không cấp phát, không ném ngoại lệ) nếu phiên trace không còn active.
        public static bool Begin(int id, out long t0)
        {
            if (!volatileRecording || id != volatileActiveId || id <= 0)
            {
                t0 = 0;
                return false;
            }
            long nowTicks = Stopwatch.GetTimestamp();
            long dl = Interlocked.Read(ref hardDeadlineTicks);
            if (dl > 0 && nowTicks > dl)
            {
                ExpireQuietly();
                t0 = 0;
                return false;
            }
            t0 = nowTicks;
            return true;
        }

        [ThreadStatic] static bool formatting;
        static long cachedTimeBits;
        static double ReadCachedTime() => BitConverter.Int64BitsToDouble(Interlocked.Read(ref cachedTimeBits));
        static void WriteCachedTime(double v) => Interlocked.Exchange(ref cachedTimeBits, BitConverter.DoubleToInt64Bits(v));

        // Gọi trong finally của hàm đã vá nóng: no-op rẻ và tuyệt đối không ném ngoại lệ khi traceId không active.
        public static void End(int id, long t0, object[] args, object exprVal, string exprErr, object ret, bool hasRet, Exception ex)
        {
            if (formatting || !volatileRecording || id != volatileActiveId || id <= 0) return;
            try
            {
                long endTicks = Stopwatch.GetTimestamp();
                long dl = Interlocked.Read(ref hardDeadlineTicks);
                if (dl > 0 && endTicks > dl)
                {
                    ExpireQuietly();
                    return;
                }
                double ms = (endTicks - t0) * 1000.0 / Stopwatch.Frequency;
                bool isMain = Thread.CurrentThread.ManagedThreadId == mainThreadId;
                int f = isMain ? (inPlay ? Time.frameCount : 0) : cachedFrame;
                double now = isMain ? (inPlay ? (double)Time.time : EditorApplication.timeSinceStartup) : ReadCachedTime();

                // định dạng NGOÀI lock (gate) để tránh deadlock nếu ToString() của game gọi đệ quy hoặc giữ khóa khác
                List<object> formattedArgs = null;
                string formattedExpr = null;
                string formattedEx = null;
                string formattedRet = null;
                bool needEntry = volatileEntryCount < maxEntries;
                if (needEntry)
                {
                    formatting = true;
                    try
                    {
                        if (wantArgs && args != null)
                        {
                            formattedArgs = new List<object>(args.Length);
                            for (int i = 0; i < args.Length; i++) formattedArgs.Add(FormatVal(args[i], isMain));
                        }
                        if (wantExpr)
                            formattedExpr = exprErr != null ? "!" + exprErr : FormatVal(exprVal, isMain);
                        if (ex != null)
                            formattedEx = ShortEx(ex);
                        else if (hasRet)
                            formattedRet = FormatVal(ret, isMain);
                    }
                    finally { formatting = false; }
                }

                bool stopHold = false;
                lock (gate)
                {
                    if (!volatileRecording || id != volatileActiveId) return;
                    totalCalls++;
                    sumMs += ms;
                    if (totalCalls == 1 || ms < minMs) minMs = ms;
                    if (totalCalls == 1 || ms > maxMs) maxMs = ms;
                    if (durationsMs.Count < MaxDurationSamples) durationsMs.Add(ms);
                    if (ex != null) exceptionCount++;

                    if (entries.Count < maxEntries)
                    {
                        var item = new Dictionary<string, object>
                        {
                            ["call"] = totalCalls,
                            ["frame"] = f,
                            ["step"] = inPlay ? f - startFrame : 0,
                            ["t"] = Math.Round(now - startTime, 4),
                            ["ms"] = Math.Round(ms, 4),
                        };
                        if (formattedArgs != null) item["args"] = formattedArgs;
                        if (wantExpr && formattedExpr != null) item["expr"] = formattedExpr;
                        if (formattedEx != null) item["exception"] = formattedEx;
                        else if (hasRet && formattedRet != null) item["return"] = formattedRet;
                        entries.Add(item);
                        volatileEntryCount = entries.Count;
                    }

                    if (wantCalls > 0 && totalCalls >= wantCalls)
                    {
                        FinishLocked("calls", f, now);
                        stopHold = inPlay;
                    }
                }
                if (stopHold)
                {
                    if (isMain) Hold.StopHere();
                    else Interlocked.Exchange(ref pendingHoldStop, 1);
                }
            }
            catch (Exception wrapEx)
            {
                // Không bao giờ ném ngoại lệ ra khỏi finally của hàm người dùng
                LabDebug.Swallow("Trace.Exit", wrapEx);
            }
        }

        internal static Dictionary<string, object> Run(Dictionary<string, object> a)
        {
            // no-eval: Commands.Run đã chặn (stop / read vẫn cho)
            string action = Str(a, "action");
            if (action == "stop" || Bool(a, "cancel"))
            {
                int stopId = Int(a, "id", 0);
                bool onlyIfExpired = Bool(a, "expired");
                long dl = Interlocked.Read(ref hardDeadlineTicks);
                bool isExpired = dl > 0 && Stopwatch.GetTimestamp() >= dl;
                if ((stopId <= 0 || volatileActiveId == stopId || volatileActiveId == 0) && (!onlyIfExpired || isExpired))
                    StopAll();
                return new Dictionary<string, object> { ["ok"] = true, ["stopped"] = true };
            }
            if (action == "read" || Bool(a, "read"))
                return Read(Bool(a, "forceDone"));

            int reqFrames = Math.Max(0, Math.Min(20000, Int(a, "frames", 0)));
            double reqSeconds = Math.Max(0.0, Double(a, "seconds", 0.0));
            int reqCalls = Math.Max(0, Int(a, "calls", 0));

            bool playing = EditorApplication.isPlaying;
            if ((reqFrames > 0 || reqSeconds > 0.0) && !playing)
                return Commands.Err("trace with frames or seconds requires Play mode (in EditMode, specify calls: N)");
            if (reqSeconds > 0.0 && reqFrames <= 0 && reqCalls <= 0 && playing && Time.timeScale <= 0f)
                return Commands.Err("Time.timeScale is 0: tracing for game seconds would never finish (use frames or calls instead, or restore timeScale)");
            if (reqFrames <= 0 && reqSeconds <= 0.0 && reqCalls <= 0)
            {
                if (playing) reqFrames = 60;
                else reqCalls = 20;
            }

            int id = Int(a, "id", 1);
            long curDl = Interlocked.Read(ref hardDeadlineTicks);
            if (volatileRecording && volatileActiveId != 0 && volatileActiveId != id && (curDl <= 0 || Stopwatch.GetTimestamp() < curDl))
                return Commands.Err($"another trace is already active on {methodName}; wait for it to finish or untrace first");

            long reqTtlMs = (long)Double(a, "ttlMs", 0.0);
            if (reqTtlMs <= 0)
            {
                long baseMs = reqSeconds > 0 ? (long)Math.Ceiling(reqSeconds * 1000.0)
                    : reqFrames > 0 ? Math.Max(1000L, reqFrames * 100L)
                    : reqCalls > 0 ? 15000L : 10000L;
                long marginMs = Math.Max(2000L, Math.Min(15000L, baseMs));
                reqTtlMs = baseMs + marginMs;
            }
            reqTtlMs = Math.Max(200L, Math.Min(HardCapMs, reqTtlMs));
            long deadline = Stopwatch.GetTimestamp() + (long)(reqTtlMs * (Stopwatch.Frequency / 1000.0));

            StopAll();
            lock (gate)
            {
                methodName = Str(a, "method");
                wantArgs = Bool(a, "hasArgs");
                wantExpr = Bool(a, "hasExpr");
                exprText = Str(a, "expr");
                maxEntries = Math.Max(1, Math.Min(500, Int(a, "max", 50)));
                wantFrames = reqFrames;
                wantSeconds = reqSeconds;
                wantCalls = reqCalls;
                inPlay = playing;

                startFrame = playing ? Time.frameCount : 0;
                endFrame = startFrame;
                lastFrame = startFrame;
                cachedFrame = startFrame;
                startTime = Time.realtimeSinceStartupAsDouble;
                startGameTime = playing ? (double)Time.time : startTime;
                endTime = startTime;
                WriteCachedTime(startTime);
                framesRun = 0;
                stoppedBy = null;

                totalCalls = 0;
                exceptionCount = 0;
                sumMs = 0;
                minMs = 0;
                maxMs = 0;
                durationsMs.Clear();
                entries.Clear();
                volatileEntryCount = 0;

                active = true;
                done = false;
                Interlocked.Exchange(ref hardDeadlineTicks, deadline);
                volatileActiveId = id;
                volatileRecording = true;
            }

            EnsureDrainHook();
            bool wasPaused = false;
            if (playing)
            {
                Hook();
                bool wantsTime = reqFrames > 0 || reqSeconds > 0.0;
                if (wantsTime && EditorApplication.isPaused)
                {
                    wasPaused = true;
                    EditorApplication.isPaused = false;
                }
                // đang giữ (time { hold }): chạy đủ số khung của lượt ghi rồi dừng; với calls-only trong Hold, chạy tối đa theo TTL rồi FinishLocked -> Hold.StopHere() dừng ngay khi đủ calls.
                // Lưu ý: khi người dùng tự pause thủ công (!Hold.On) với calls-only, giữ nguyên trạng thái pause để time step / eval tự điều khiển.
                if (Hold.On && (wantsTime || reqCalls > 0))
                {
                    double dtPerFrame = Math.Max(1e-4, (Time.captureDeltaTime > 0 ? Time.captureDeltaTime : 1.0 / 60.0) * Math.Max(1e-4f, Time.timeScale));
                    int budget = reqFrames > 0
                        ? reqFrames
                        : reqSeconds > 0.0
                            ? (int)Math.Min(20000.0, Math.Ceiling(reqSeconds / dtPerFrame) + 1.0)
                            : (int)Math.Min(20000.0, Math.Ceiling((reqTtlMs / 1000.0) / dtPerFrame) + 1.0);
                    Hold.Need(budget);
                }
            }

            return new Dictionary<string, object>
            {
                ["ok"] = true,
                ["id"] = id,
                ["started"] = startFrame,
                ["frames"] = wantFrames,
                ["seconds"] = wantSeconds,
                ["calls"] = wantCalls,
                ["resumed"] = wasPaused,
            };
        }

        static Dictionary<string, object> Read(bool forceDone)
        {
            if (!active) return Commands.Err("no trace running");
            int curFrame = inPlay && EditorApplication.isPlaying ? Time.frameCount : cachedFrame;
            double curTime = Time.realtimeSinceStartupAsDouble;

            lock (gate)
            {
                if (volatileRecording && inPlay && !EditorApplication.isPlaying && (wantFrames > 0 || wantSeconds > 0))
                    FinishLocked("exited_play", curFrame, curTime);
                if (volatileRecording && forceDone)
                {
                    FinishLocked("timeout", curFrame, curTime);
                    if (inPlay) Interlocked.Exchange(ref pendingHoldStop, 1);
                }

                if (volatileRecording && !done)
                {
                    return new Dictionary<string, object>
                    {
                        ["ok"] = true,
                        ["running"] = true,
                        ["frames"] = framesRun,
                        ["wantFrames"] = wantFrames,
                        ["elapsedSeconds"] = Math.Round(curTime - startTime, 4),
                        ["wantSeconds"] = wantSeconds,
                        ["totalCalls"] = totalCalls,
                        ["wantCalls"] = wantCalls,
                    };
                }
            }

            DrainMainThreadSignals();
            RemoveDrainHook();
            Unhook();
            lock (gate)
            {
                var timing = new Dictionary<string, object>();
                if (totalCalls > 0 && durationsMs.Count > 0)
                {
                    durationsMs.Sort();
                    double P(double q) => durationsMs[Math.Min(durationsMs.Count - 1, (int)Math.Floor(q * durationsMs.Count))];
                    timing["totalMs"] = Math.Round(sumMs, 4);
                    timing["avgMs"] = Math.Round(sumMs / totalCalls, 4);
                    timing["minMs"] = Math.Round(minMs, 4);
                    timing["p50Ms"] = Math.Round(P(0.5), 4);
                    timing["p95Ms"] = Math.Round(P(0.95), 4);
                    timing["maxMs"] = Math.Round(maxMs, 4);
                }

                var res = new Dictionary<string, object>
                {
                    ["ok"] = true,
                    ["done"] = true,
                    ["method"] = methodName,
                    ["startFrame"] = startFrame,
                    ["endFrame"] = endFrame,
                    ["frames"] = framesRun,
                    ["elapsedSeconds"] = Math.Round(endTime - startTime, 4),
                    ["stoppedBy"] = stoppedBy ?? "done",
                    ["totalCalls"] = totalCalls,
                    ["exceptions"] = exceptionCount,
                    ["shownCalls"] = entries.Count,
                    ["max"] = maxEntries,
                    ["timing"] = timing,
                    ["entries"] = entries.ToList(),
                };
                if (wantExpr) res["expr"] = exprText;
                active = false;
                volatileActiveId = 0;
                return res;
            }
        }

        static void OnPreLateUpdate()
        {
            if (!volatileRecording) { DeferUnhook(); return; }
            long dl = Interlocked.Read(ref hardDeadlineTicks);
            if (dl > 0 && Stopwatch.GetTimestamp() > dl)
            {
                ExpireQuietly();
                DrainMainThreadSignals();
                DeferUnhook();
                return;
            }
            if (!EditorApplication.isPlaying)
            {
                lock (gate)
                {
                    if (volatileRecording) FinishLocked("exited_play", cachedFrame, ReadCachedTime());
                }
                DeferUnhook();
                return;
            }
            int f = Time.frameCount;
            double now = Time.realtimeSinceStartupAsDouble;
            double nowGame = Time.time;
            cachedFrame = f;
            WriteCachedTime(now);
            if (f <= lastFrame) return;
            lastFrame = f;
            framesRun++;
            double dt = nowGame - startGameTime;

            if ((wantFrames > 0 && framesRun >= wantFrames) || (wantSeconds > 0.0 && dt + 1e-5 >= wantSeconds))
            {
                bool finished = false;
                lock (gate)
                {
                    if (volatileRecording)
                    {
                        FinishLocked(wantFrames > 0 && framesRun >= wantFrames ? "frames" : "seconds", f, now);
                        finished = true;
                    }
                }
                if (finished) { Hold.StopHere(); DeferUnhook(); BridgeServer.NotifyWaiters(); }
            }
        }

        static double startGameTime;
        static bool unhookQueued;
        static void OnDeferredUnhook()
        {
            unhookQueued = false;
            if (!volatileRecording) Unhook();
        }

        static void DeferUnhook()
        {
            if (!hooked || unhookQueued) return;
            unhookQueued = true;
            EditorApplication.delayCall += OnDeferredUnhook;
        }

        internal static bool IsRunning => volatileRecording;

        static void FinishLocked(string why, int f, double now)
        {
            volatileRecording = false;
            Interlocked.Exchange(ref hardDeadlineTicks, 0);
            done = true;
            stoppedBy = why;
            endFrame = f;
            endTime = now;
            Interlocked.Exchange(ref pendingNotifyWaiters, 1);
        }

        static void StopAll()
        {
            bool stopHold;
            lock (gate)
            {
                stopHold = volatileRecording && inPlay;
                volatileRecording = false;
                volatileActiveId = 0;
                Interlocked.Exchange(ref hardDeadlineTicks, 0);
                active = false;
                done = false;
                entries.Clear();
                volatileEntryCount = 0;
                durationsMs.Clear();
            }
            if (stopHold) Interlocked.Exchange(ref pendingHoldStop, 1);
            DrainMainThreadSignals();
            RemoveDrainHook();
            Unhook();
        }

        static string FormatVal(object v, bool isMain)
        {
            if (v == null) return "null";
            if (!isMain)
            {
                // UnityEngine.Object.ToString() ném lỗi nếu gọi trên luồng nền
                if (v is UnityEngine.Object) return $"<{v.GetType().Name} (bg-thread)>";
                if (v is IFormattable f) return f.ToString(null, CultureInfo.InvariantCulture);
                string t = v.ToString() ?? "null";
                return t.Length > 120 ? t.Substring(0, 117) + "..." : t;
            }
            if (v is UnityEngine.Object uo && uo == null) return "null (destroyed)";
            if (v is float fl && !float.IsNaN(fl) && !float.IsInfinity(fl))
            {
                if (Math.Abs(fl) < 1e-6f) return "0";
                if (Math.Abs(fl) >= 1e-4f && Math.Abs(fl) < 1e7f)
                    return Math.Round((double)fl, 5).ToString("G", CultureInfo.InvariantCulture);
            }
            string s = Eval.Show(v, 1).Replace("\r", "").Replace("\n", " ");
            return s.Length > 120 ? s.Substring(0, 117) + "..." : s;
        }

        static string ShortEx(Exception ex)
        {
            string s = ex.GetType().Name + ": " + ex.Message;
            return s.Length > 200 ? s.Substring(0, 197) + "..." : s;
        }

        static void Hook()
        {
            if (hooked) return;
            var loop = PlayerLoop.GetCurrentPlayerLoop();
            if (!AppendToPreLateUpdate(ref loop, new PlayerLoopSystem { type = typeof(TraceStep), updateDelegate = OnPreLateUpdate }))
                return;
            PlayerLoop.SetPlayerLoop(loop);
            hooked = true;
        }

        static void Unhook()
        {
            EditorApplication.delayCall -= OnDeferredUnhook;
            unhookQueued = false;
            if (!hooked) return;
            var loop = PlayerLoop.GetCurrentPlayerLoop();
            RemoveStep(ref loop);
            PlayerLoop.SetPlayerLoop(loop);
            hooked = false;
        }

        static bool AppendToPreLateUpdate(ref PlayerLoopSystem sys, PlayerLoopSystem step)
        {
            if (sys.type == typeof(UnityEngine.PlayerLoop.PreLateUpdate))
            {
                var subs = (sys.subSystemList ?? Array.Empty<PlayerLoopSystem>()).ToList();
                if (!subs.Any(x => x.type == step.type))
                {
                    subs.Add(step);
                    sys.subSystemList = subs.ToArray();
                }
                return true;
            }
            if (sys.subSystemList == null) return false;
            for (int i = 0; i < sys.subSystemList.Length; i++)
            {
                var child = sys.subSystemList[i];
                if (AppendToPreLateUpdate(ref child, step))
                {
                    sys.subSystemList[i] = child;
                    return true;
                }
            }
            return false;
        }

        static void RemoveStep(ref PlayerLoopSystem sys)
        {
            if (sys.subSystemList == null) return;
            var subs = sys.subSystemList.Where(x => x.type != typeof(TraceStep)).ToArray();
            for (int i = 0; i < subs.Length; i++)
            {
                var child = subs[i];
                RemoveStep(ref child);
                subs[i] = child;
            }
            sys.subSystemList = subs;
        }

        static bool Bool(Dictionary<string, object> d, string k, bool def = false)
        {
            if (d == null || !d.TryGetValue(k, out var v) || v == null) return def;
            return v is bool b ? b : string.Equals(v.ToString(), "true", StringComparison.OrdinalIgnoreCase);
        }

        static int Int(Dictionary<string, object> d, string k, int def = 0)
        {
            if (d == null || !d.TryGetValue(k, out var v) || v == null) return def;
            try { return Convert.ToInt32(v, CultureInfo.InvariantCulture); } catch (Exception ex) { LabDebug.Swallow("Trace.Int", ex); return def; }
        }

        static double Double(Dictionary<string, object> d, string k, double def = 0.0)
        {
            if (d == null || !d.TryGetValue(k, out var v) || v == null) return def;
            try { return Convert.ToDouble(v, CultureInfo.InvariantCulture); } catch (Exception ex) { LabDebug.Swallow("Trace.Double", ex); return def; }
        }

        static string Str(Dictionary<string, object> d, string k, string def = "")
        {
            return d != null && d.TryGetValue(k, out var v) && v != null ? v.ToString() : def;
        }
    }
}
