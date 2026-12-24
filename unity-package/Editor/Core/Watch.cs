// watch: theo dõi danh sách biểu thức C# theo từng khung hình ngay trong PlayerLoop (PreLateUpdate) trên luồng chính,
// biên dịch 1 lần qua tools/hotpatch (/eval) rồi lấy mẫu trực tiếp không dò HTTP từng khung.
//   POST /watch { dll, pdb?, type, exprs: [...], frames?, seconds?, every?: 1, hasUntil?: bool, until?: "...", pause?: bool }
//   POST /watch { read: true }   -> { ok, running, frames, ... } hoặc { ok, done, rows (chỉ khung có đổi), summary, exceptions, ... }
//   POST /watch { cancel: true } -> dừng theo dõi
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEngine;
using UnityEngine.LowLevel;

namespace UnityLab
{
    [InitializeOnLoad]
    internal static class Watch
    {
        struct WatchStep { }

        const int MaxRows = 2000;
        const int MaxExceptions = 200;

        static bool hooked;
        static volatile bool active;
        static volatile bool running;
        static volatile bool done;
        internal static bool IsRunning => active && running && !done;

        static Func<object> sampler;
        static List<string> exprs = new List<string>();
        static bool hasUntil;
        static string untilExpr;
        static bool pauseOnStop;
        static int wantFrames;
        static double wantSeconds;
        static int every = 1;

        static int startFrame;
        static int endFrame;
        static int lastSampledFrame;
        static int framesRun;
        static int samples;
        static double startTime;
        static double endTime;

        static bool untilHit;
        static int hitFrame;
        static double hitTime;
        static int untilErrors;
        static string stoppedBy;

        static string[] firstVal, lastVal, prevVal, minStr, maxStr;
        static bool[] hasFirst, hasPrev, hasNum;
        static double[] minVal, maxVal;
        static int[] changes, errCount;

        static readonly List<object> rows = new List<object>();
        static readonly List<object> exceptions = new List<object>();
        static int droppedRows;
        static int totalExceptions;

        static Watch()
        {
            AssemblyReloadEvents.beforeAssemblyReload += Unhook;
            EditorApplication.quitting += Unhook;
            EditorApplication.playModeStateChanged += s =>
            {
                if (s == PlayModeStateChange.ExitingPlayMode)
                {
                    if (running) Finish("exited_play", false);
                    Unhook();
                }
            };
        }

        public static Dictionary<string, object> Run(Dictionary<string, object> a)
        {
            // no-eval: Commands.Run đã chặn (cancel / read vẫn cho); gọi thẳng (không qua Commands) thì vẫn kiểm
            if (!Bool(a, "cancel") && !Bool(a, "read") && Commands.EvalDisabled) return Commands.Err(Commands.NoEvalMessage("watch"));
            if (Bool(a, "cancel"))
            {
                Stop(unhook: true);
                return new Dictionary<string, object> { ["ok"] = true, ["cancelled"] = true };
            }
            if (Bool(a, "read")) return Read();
            if (!EditorApplication.isPlaying)
                return Commands.Err("watch only works in Play mode (run play first)");

            Stop(unhook: true);
            var method = Eval.Load(a);
            sampler = (Func<object>)Delegate.CreateDelegate(typeof(Func<object>), method);

            exprs = new List<string>();
            if (a.TryGetValue("exprs", out var ev) && ev is List<object> el)
                foreach (var x in el) exprs.Add(x?.ToString() ?? "");

            hasUntil = Bool(a, "hasUntil");
            untilExpr = Str(a, "until");
            pauseOnStop = Bool(a, "pause");
            every = Math.Max(1, Int(a, "every", 1));
            wantFrames = Math.Max(0, Math.Min(20000, Int(a, "frames", 0)));
            wantSeconds = Math.Max(0.0, Double(a, "seconds", 0.0));
            if (wantFrames <= 0 && wantSeconds <= 0.0)
            {
                if (hasUntil) wantSeconds = 10.0;
                else wantFrames = 60;
            }
            if (wantSeconds > 0.0 && wantFrames <= 0 && Time.timeScale <= 0f)
                return Commands.Err("Time.timeScale is 0: waiting for game seconds would never finish (use frames instead, or restore timeScale)");

            int n = exprs.Count;
            firstVal = new string[n];
            lastVal = new string[n];
            prevVal = new string[n];
            minStr = new string[n];
            maxStr = new string[n];
            hasFirst = new bool[n];
            hasPrev = new bool[n];
            hasNum = new bool[n];
            minVal = new double[n];
            maxVal = new double[n];
            changes = new int[n];
            errCount = new int[n];

            rows.Clear();
            exceptions.Clear();
            droppedRows = 0;
            totalExceptions = 0;
            untilHit = false;
            hitFrame = 0;
            hitTime = 0;
            untilErrors = 0;
            stoppedBy = null;

            startFrame = Time.frameCount;
            endFrame = startFrame;
            lastSampledFrame = startFrame;
            startTime = Time.time;
            endTime = startTime;
            framesRun = 0;
            samples = 0;

            Hook();
            bool wasPaused = EditorApplication.isPaused;
            if (wasPaused) EditorApplication.isPaused = false;
            // đang giữ (time { hold }): chạy đúng số khung của lượt watch rồi dừng (chia theo captureDeltaTime * timeScale để đúng khi slow-mo)
            if (Hold.On)
            {
                double dtPerFrame = Math.Max(1e-4, (Time.captureDeltaTime > 0 ? Time.captureDeltaTime : 1.0 / 60.0) * Math.Max(1e-4f, Time.timeScale));
                Hold.Need(wantFrames > 0 ? wantFrames : Math.Min(20000, (int)Math.Ceiling(wantSeconds / dtPerFrame) + 1));
            }

            active = true;
            done = false;
            running = true;

            return new Dictionary<string, object>
            {
                ["ok"] = true,
                ["started"] = startFrame,
                ["startTime"] = Math.Round(startTime, 4),
                ["frames"] = wantFrames,
                ["seconds"] = wantSeconds,
                ["every"] = every,
                ["resumed"] = wasPaused,
            };
        }

        static Dictionary<string, object> Read()
        {
            if (!active) return Commands.Err("no watch running: start one with watch {exprs, frames|seconds}");
            if (running && !EditorApplication.isPlaying) Finish("exited_play", false);
            if (running && !done)
            {
                return new Dictionary<string, object>
                {
                    ["ok"] = true,
                    ["running"] = true,
                    ["frames"] = framesRun,
                    ["wantFrames"] = wantFrames,
                    ["elapsedSeconds"] = Math.Round(Time.time - startTime, 4),
                    ["wantSeconds"] = wantSeconds,
                };
            }

            Unhook();
            var summary = new List<object>(exprs.Count);
            for (int i = 0; i < exprs.Count; i++)
            {
                var item = new Dictionary<string, object>
                {
                    ["expr"] = exprs[i],
                    ["first"] = hasFirst[i] ? firstVal[i] : (hasPrev[i] ? prevVal[i] : null),
                    ["last"] = lastVal[i] ?? (hasPrev[i] ? prevVal[i] : null),
                    ["min"] = hasNum[i] ? minStr[i] : null,
                    ["max"] = hasNum[i] ? maxStr[i] : null,
                    ["changes"] = changes[i],
                    ["errors"] = errCount[i],
                };
                summary.Add(item);
            }

            var res = new Dictionary<string, object>
            {
                ["ok"] = true,
                ["done"] = true,
                ["startFrame"] = startFrame,
                ["endFrame"] = endFrame,
                ["frames"] = framesRun,
                ["samples"] = samples,
                ["every"] = every,
                ["elapsedSeconds"] = Math.Round(endTime - startTime, 4),
                ["fixedFps"] = Time.captureDeltaTime > 0 ? Math.Round(1.0 / Time.captureDeltaTime, 3) : 0.0,
                ["stoppedBy"] = stoppedBy ?? "frames",
                ["paused"] = EditorApplication.isPaused,
                ["exprs"] = exprs.Cast<object>().ToList(),
                ["summary"] = summary,
                ["rows"] = rows.ToList(),
                ["droppedRows"] = droppedRows,
                ["exceptions"] = exceptions.ToList(),
                ["totalExceptions"] = totalExceptions,
            };
            if (hasUntil)
            {
                res["until"] = untilExpr;
                res["untilHit"] = untilHit;
                if (untilHit)
                {
                    res["hitFrame"] = hitFrame;
                    res["hitStep"] = hitFrame - startFrame;
                    res["hitTime"] = Math.Round(hitTime - startTime, 4);
                }
                if (untilErrors > 0) res["untilErrors"] = untilErrors;
            }
            active = false;
            sampler = null;
            return res;
        }

        static void OnPreLateUpdate()
        {
            if (!running) return;
            if (!EditorApplication.isPlaying)
            {
                Finish("exited_play", false);
                return;
            }
            int f = Time.frameCount;
            if (f <= lastSampledFrame) return;
            lastSampledFrame = f;
            framesRun++;
            double t = Time.time - startTime;

            object[] vals;
            bool[] errs;
            try
            {
                var raw = (object[])sampler();
                vals = (object[])raw[0];
                errs = (bool[])raw[1];
            }
            catch (Exception e)
            {
                RecordException(f, f - startFrame, t, "watch", e);
                Finish("error", false);
                return;
            }

            int n = exprs.Count;
            bool hitNow = false;
            if (hasUntil && vals.Length > n)
            {
                if (errs[n])
                {
                    untilErrors++;
                    RecordException(f, f - startFrame, t, "until", vals[n] as Exception);
                }
                else if (vals[n] is bool ub && ub)
                {
                    hitNow = true;
                    untilHit = true;
                    hitFrame = f;
                    hitTime = Time.time;
                }
            }

            bool due = ((framesRun - 1) % every) == 0 || hitNow;
            if (due)
            {
                samples++;
                var cells = new List<object>(n);
                bool rowChanged = rows.Count == 0;
                for (int i = 0; i < n; i++)
                {
                    string cell;
                    if (errs[i])
                    {
                        errCount[i]++;
                        var ex = vals[i] as Exception;
                        cell = "!" + (ex != null ? ex.GetType().Name : "Error");
                        RecordException(f, f - startFrame, t, exprs[i], ex);
                    }
                    else
                    {
                        cell = FormatCell(vals[i]);
                        if (!hasFirst[i]) { hasFirst[i] = true; firstVal[i] = cell; }
                        lastVal[i] = cell;
                        if (TryNumber(vals[i], out double num))
                        {
                            if (!hasNum[i] || num < minVal[i]) { minVal[i] = num; minStr[i] = cell; }
                            if (!hasNum[i] || num > maxVal[i]) { maxVal[i] = num; maxStr[i] = cell; }
                            hasNum[i] = true;
                        }
                    }

                    if (!hasPrev[i])
                    {
                        hasPrev[i] = true;
                        prevVal[i] = cell;
                    }
                    else if (!string.Equals(cell, prevVal[i], StringComparison.Ordinal))
                    {
                        changes[i]++;
                        prevVal[i] = cell;
                        rowChanged = true;
                    }
                    cells.Add(cell);
                }

                if (rowChanged || hitNow)
                {
                    if (rows.Count < MaxRows)
                    {
                        rows.Add(new Dictionary<string, object>
                        {
                            ["frame"] = f,
                            ["step"] = f - startFrame,
                            ["t"] = Math.Round(t, 4),
                            ["values"] = cells,
                        });
                    }
                    else droppedRows++;
                }
            }

            if (hitNow)
                Finish("until", pauseOnStop);
            else if (wantFrames > 0 && framesRun >= wantFrames)
                Finish("frames", pauseOnStop && !hasUntil);
            else if (wantSeconds > 0.0 && t + 1e-5 >= wantSeconds)
                Finish("seconds", pauseOnStop && !hasUntil);
        }

        static void Finish(string why, bool shouldPause)
        {
            running = false;
            done = true;
            endFrame = Time.frameCount;
            endTime = Time.time;
            stoppedBy = why;
            if (shouldPause && EditorApplication.isPlaying)
                EditorApplication.isPaused = true;
            Hold.StopHere(); // đang giữ: dừng ở khung này
            DeferUnhook();
            BridgeServer.NotifyWaiters();
        }

        static bool unhookQueued;
        static void OnDeferredUnhook()
        {
            unhookQueued = false;
            if (!running) Unhook();
        }

        static void DeferUnhook()
        {
            if (!hooked || unhookQueued) return;
            unhookQueued = true;
            EditorApplication.delayCall += OnDeferredUnhook;
        }

        static void Stop(bool unhook)
        {
            running = false;
            done = false;
            active = false;
            sampler = null;
            if (unhook) Unhook();
        }

        static void RecordException(int frame, int step, double t, string expr, Exception ex)
        {
            totalExceptions++;
            if (exceptions.Count >= MaxExceptions) return;
            string msg = ex != null ? ex.GetType().Name + ": " + ex.Message : "Unknown error";
            if (msg.Length > 200) msg = msg.Substring(0, 197) + "...";
            exceptions.Add(new Dictionary<string, object>
            {
                ["frame"] = frame,
                ["step"] = step,
                ["t"] = Math.Round(t, 4),
                ["expr"] = expr,
                ["error"] = msg,
            });
        }

        static string FormatCell(object v)
        {
            try
            {
                if (v == null) return "null";
                if (v is UnityEngine.Object uo && uo == null) return "null (destroyed)";
                if (v is long lv) return lv.ToString(CultureInfo.InvariantCulture);
                if (v is int iv) return iv.ToString(CultureInfo.InvariantCulture);
                if (v is float fl)
                {
                    if (float.IsNaN(fl) || float.IsInfinity(fl)) return fl.ToString(CultureInfo.InvariantCulture);
                    if (Math.Abs(fl) < 1e-6f) return "0";
                    if (Math.Abs(fl) >= 1e-4f && Math.Abs(fl) < 1e7f)
                        return Math.Round((double)fl, 5).ToString("G", CultureInfo.InvariantCulture);
                    return fl.ToString("G7", CultureInfo.InvariantCulture);
                }
                if (v is double db)
                {
                    if (double.IsNaN(db) || double.IsInfinity(db)) return db.ToString(CultureInfo.InvariantCulture);
                    if (Math.Abs(db) < 1e-9) return "0";
                    if (Math.Abs(db) >= 1e-5 && Math.Abs(db) < 1e9)
                        return Math.Round(db, 6).ToString("G", CultureInfo.InvariantCulture);
                    return db.ToString("G12", CultureInfo.InvariantCulture);
                }
                if (v is string s)
                {
                    string clean = s.Replace("\r", "").Replace("\n", "\\n");
                    return clean.Length > 100 ? clean.Substring(0, 97) + "..." : clean;
                }
                string shown = Eval.Show(v, 1).Replace("\r", "").Replace("\n", " ");
                return shown.Length > 100 ? shown.Substring(0, 97) + "..." : shown;
            }
            catch (Exception ex)
            {
                LabDebug.Swallow("Watch.FormatCell", ex);
                return "<!" + ex.GetType().Name + ">";
            }
        }

        static bool TryNumber(object v, out double num)
        {
            num = 0;
            if (v == null || v is Enum || v is bool) return false;
            var tc = Type.GetTypeCode(v.GetType());
            if (tc < TypeCode.SByte || tc > TypeCode.Decimal) return false;
            try
            {
                num = Convert.ToDouble(v, CultureInfo.InvariantCulture);
                return !double.IsNaN(num) && !double.IsInfinity(num);
            }
            catch (Exception ex) { LabDebug.Swallow("Watch.TryNumber", ex); return false; }
        }

        static void Hook()
        {
            var loop = PlayerLoop.GetCurrentPlayerLoop();
            if (hooked && ContainsStep(loop)) return;
            if (!AppendToPreLateUpdate(ref loop, new PlayerLoopSystem { type = typeof(WatchStep), updateDelegate = OnPreLateUpdate }))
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

        static bool ContainsStep(PlayerLoopSystem sys)
        {
            if (sys.type == typeof(WatchStep)) return true;
            if (sys.subSystemList == null) return false;
            for (int i = 0; i < sys.subSystemList.Length; i++)
                if (ContainsStep(sys.subSystemList[i])) return true;
            return false;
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
            var subs = sys.subSystemList.Where(x => x.type != typeof(WatchStep)).ToArray();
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
            try { return Convert.ToInt32(v, CultureInfo.InvariantCulture); } catch (Exception ex) { LabDebug.Swallow("Watch.Int", ex); return def; }
        }

        static double Double(Dictionary<string, object> d, string k, double def = 0.0)
        {
            if (d == null || !d.TryGetValue(k, out var v) || v == null) return def;
            try { return Convert.ToDouble(v, CultureInfo.InvariantCulture); } catch (Exception ex) { LabDebug.Swallow("Watch.Double", ex); return def; }
        }

        static string Str(Dictionary<string, object> d, string k, string def = "")
        {
            return d != null && d.TryGetValue(k, out var v) && v != null ? v.ToString() : def;
        }
    }
}
