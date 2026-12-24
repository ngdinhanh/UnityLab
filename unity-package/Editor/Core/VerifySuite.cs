// VerifySuite: bộ kiểm chứng chất lượng toàn diện cho AI — sanity, leaks, preflight (CompilePlayerScripts), fuzz (monkey fuzzer có seed), ui_sweep.
//   POST /verify { mode: "sanity" | "leaks" | "preflight" | "fuzz" | "ui_sweep", ... }
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using UnityEditor;
using UnityEditor.Build.Player;
using UnityEngine;
using UnityEngine.Profiling;
using UnityEngine.SceneManagement;

namespace UnityLab
{
    [InitializeOnLoad]
    internal static class VerifySuite
    {
        static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
        static string S(Dictionary<string, object> a, string k, string def = "") =>
            a != null && a.TryGetValue(k, out var v) && v != null ? Convert.ToString(v, Inv) : def;
        static int I(Dictionary<string, object> a, string k, int def) =>
            a != null && a.TryGetValue(k, out var v) && v != null ? Convert.ToInt32(v, Inv) : def;
        static bool B(Dictionary<string, object> a, string k, bool def = false) =>
            a != null && a.TryGetValue(k, out var v) && v is bool b ? b : def;

        static VerifySuite()
        {
            if (!BridgeServer.ShouldRun()) return;
            EditorApplication.playModeStateChanged += s => { if (s == PlayModeStateChange.ExitingPlayMode || s == PlayModeStateChange.EnteredEditMode) StopFuzz(); };
            AssemblyReloadEvents.beforeAssemblyReload += StopFuzz;
            EditorApplication.quitting += StopFuzz;
        }

        public static Dictionary<string, object> Run(Dictionary<string, object> a)
        {
            string mode = S(a, "mode", "sanity").Trim().ToLowerInvariant();
            switch (mode)
            {
                case "sanity": return RunSanity(a);
                case "leaks": return RunLeaks(a);
                case "preflight": return RunPreflight(a);
                case "fuzz": return RunFuzz(a);
                case "ui_sweep": return RunUiSweep(a);
                default:
                    return Commands.Err("unknown verify mode '" + mode + "' (expected sanity, leaks, preflight, fuzz, or ui_sweep)");
            }
        }

        static T[] FindObjects<T>(bool includeInactive = false) where T : UnityEngine.Object
        {
#if UNITY_2022_2_OR_NEWER
            return UnityEngine.Object.FindObjectsByType<T>(includeInactive ? FindObjectsInactive.Include : FindObjectsInactive.Exclude, FindObjectsSortMode.None);
#else
            return UnityEngine.Object.FindObjectsOfType<T>(includeInactive);
#endif
        }

        static UnityEngine.Object[] FindObjects(Type t, bool includeInactive = false)
        {
#if UNITY_2022_2_OR_NEWER
            return UnityEngine.Object.FindObjectsByType(t, includeInactive ? FindObjectsInactive.Include : FindObjectsInactive.Exclude, FindObjectsSortMode.None);
#else
            return UnityEngine.Object.FindObjectsOfType(t, includeInactive);
#endif
        }

        // ---------- 1. Sanity: tổng kiểm tra scene/project trong 1 lượt ----------
        static Dictionary<string, object> RunSanity(Dictionary<string, object> a)
        {
            var sw = Stopwatch.StartNew();
            var issues = new List<object>();

            // a) Broken refs & missing scripts
            try
            {
                var rc = RefCheck.Run(new Dictionary<string, object> { ["brokenOnly"] = true, ["max"] = 50 });
                int broken = 0;
                if (rc != null)
                {
                    if (rc.TryGetValue("brokenCount", out var bcv) && bcv != null) broken = Convert.ToInt32(bcv, Inv);
                    else if (rc.TryGetValue("broken", out var bv) && bv is System.Collections.ICollection col) broken = col.Count;
                    else if (rc.TryGetValue("broken", out var bnum) && bnum != null) broken = Convert.ToInt32(bnum, Inv);
                }
                if (broken > 0)
                    issues.Add(new Dictionary<string, object> { ["kind"] = "broken_refs", ["severity"] = "error", ["count"] = broken, ["message"] = $"{broken} broken reference(s) / missing script(s) in active scene" });
            }
            catch (Exception ex) { LabDebug.Swallow("VerifySuite.RunSanity.refcheck", ex); }

            // b) Cameras & AudioListeners
            var cams = FindObjects<Camera>();
            if (cams.Length == 0)
                issues.Add(new Dictionary<string, object> { ["kind"] = "camera", ["severity"] = "warning", ["message"] = "No active Camera in scene" });
            var tAl = Type.GetType("UnityEngine.AudioListener, UnityEngine.AudioModule");
            if (tAl != null)
            {
                var listeners = FindObjects(tAl);
                if (listeners.Length > 1)
                    issues.Add(new Dictionary<string, object> { ["kind"] = "audio_listener", ["severity"] = "warning", ["count"] = listeners.Length, ["message"] = $"{listeners.Length} active AudioListeners in scene (Unity warns when >1)" });
            }

            // c) Canvas without EventSystem
            var canvases = FindObjects<Canvas>();
            if (canvases.Length > 0)
            {
                var tEs = Type.GetType("UnityEngine.EventSystems.EventSystem, UnityEngine.UI");
                bool hasEs = tEs != null && FindObjects(tEs).Length > 0;
                if (!hasEs)
                    issues.Add(new Dictionary<string, object> { ["kind"] = "eventsystem", ["severity"] = "warning", ["message"] = $"{canvases.Length} Canvas(es) present but no active EventSystem (UI clicks will not work)" });
            }

            // d) NaN / Infinity / zero-scale active transforms (separate uncapped nanErrors from capped zeroScaleWarnings)
            int nanErrors = 0, zeroScaleWarnings = 0;
            foreach (var tr in FindObjects<Transform>())
            {
                var p = tr.position; var s = tr.localScale;
                bool isNan = float.IsNaN(p.x) || float.IsNaN(p.y) || float.IsNaN(p.z) ||
                             float.IsInfinity(p.x) || float.IsInfinity(p.y) || float.IsInfinity(p.z) ||
                             float.IsNaN(s.x) || float.IsNaN(s.y) || float.IsNaN(s.z) ||
                             float.IsInfinity(s.x) || float.IsInfinity(s.y) || float.IsInfinity(s.z);
                if (isNan)
                {
                    nanErrors++;
                    issues.Add(new Dictionary<string, object> { ["kind"] = "nan_transform", ["severity"] = "error", ["path"] = Target.PathOf(tr.gameObject), ["message"] = $"NaN/Infinity transform on {Target.PathOf(tr.gameObject)}" });
                }
                else if (Mathf.Approximately(s.x, 0f) && Mathf.Approximately(s.y, 0f) && Mathf.Approximately(s.z, 0f) && tr.GetComponent<Renderer>() != null)
                {
                    zeroScaleWarnings++;
                    if (zeroScaleWarnings <= 10)
                        issues.Add(new Dictionary<string, object> { ["kind"] = "zero_scale", ["severity"] = "warning", ["path"] = Target.PathOf(tr.gameObject), ["message"] = $"Zero localScale on rendered object {Target.PathOf(tr.gameObject)}" });
                }
            }

            // e) Project shaders with compile errors (NEVER inspect unity_builtin_extra — avoids 21s UnityShaderCompiler stall)
            int badShaders = 0;
            foreach (var guid in AssetDatabase.FindAssets("t:Shader", new[] { "Assets" }))
            {
                var sp = AssetDatabase.GUIDToAssetPath(guid);
                var sh = AssetDatabase.LoadAssetAtPath<Shader>(sp);
                if (sh != null && ShaderUtil.ShaderHasError(sh))
                {
                    badShaders++;
                    if (badShaders <= 5)
                        issues.Add(new Dictionary<string, object> { ["kind"] = "shader_error", ["severity"] = "error", ["asset"] = sp, ["message"] = $"Shader compile error in {sp}" });
                }
            }

            // f) Recent Console errors / exceptions
            var logs = ConsoleLog.Read(new Dictionary<string, object> { ["types"] = "error,exception,compile-error", ["limit"] = 10 });
            int errCount = logs != null && logs.TryGetValue("entries", out var ev) && ev is System.Collections.ICollection el ? el.Count : 0;
            if (errCount > 0)
                issues.Add(new Dictionary<string, object> { ["kind"] = "console_errors", ["severity"] = "error", ["count"] = errCount, ["message"] = $"{errCount} error/exception entry(s) in Unity Console" });

            int errors = issues.OfType<Dictionary<string, object>>().Count(x => (string)x["severity"] == "error");
            int warnings = issues.Count - errors;
            var sb = new StringBuilder();
            sb.Append("sanity: ").Append(errors == 0 ? "PASS" : "FAIL").Append($" ({errors} error(s), {warnings} warning(s), {sw.ElapsedMilliseconds} ms)");
            foreach (Dictionary<string, object> iss in issues)
                sb.Append("\n  [").Append(iss["severity"]).Append('/').Append(iss["kind"]).Append("] ").Append(iss["message"]);

            return new Dictionary<string, object>
            {
                ["ok"] = true, ["mode"] = "sanity", ["passed"] = errors == 0,
                ["errors"] = errors, ["warnings"] = warnings, ["issues"] = issues,
                ["ms"] = sw.ElapsedMilliseconds, ["text"] = sb.ToString(),
            };
        }

        // ---------- 2. Leaks: kiểm tra rò rỉ Object runtime & zombie event subscribers ----------
        static Dictionary<string, object> RunLeaks(Dictionary<string, object> a)
        {
            var sw = Stopwatch.StartNew();
            var leakedObjects = new List<object>();
            var zombieEvents = new List<object>();

            // a) Runtime-allocated Textures / Materials / Meshes / RenderTextures not backed by an asset on disk
            void CheckLeakType<T>(string kind) where T : UnityEngine.Object
            {
                int count = 0;
                long bytes = 0;
                var samples = new List<object>();
                foreach (var o in Resources.FindObjectsOfTypeAll<T>())
                {
                    if (o == null) continue;
                    if ((o.hideFlags & (HideFlags.DontSave | HideFlags.DontUnloadUnusedAsset)) != 0) continue;
                    string ap = AssetDatabase.GetAssetPath(o);
                    if (!string.IsNullOrEmpty(ap)) continue;
                    if (o.name.StartsWith("UnityLab", StringComparison.Ordinal)) continue;
                    count++;
                    long sz = Profiler.GetRuntimeMemorySizeLong(o);
                    bytes += sz;
                    if (samples.Count < 8) samples.Add(string.IsNullOrEmpty(o.name) ? "(unnamed)" : o.name);
                }
                if (count > 0)
                    leakedObjects.Add(new Dictionary<string, object> { ["kind"] = kind, ["count"] = count, ["mb"] = Math.Round(bytes / (1024.0 * 1024.0), 2), ["samples"] = samples });
            }
            CheckLeakType<Texture2D>("RuntimeTexture2D");
            CheckLeakType<RenderTexture>("RuntimeRenderTexture");
            CheckLeakType<Material>("RuntimeMaterial");
            CheckLeakType<Mesh>("RuntimeMesh");

            // b) Zombie C# event/delegate subscribers (target is a destroyed UnityEngine.Object)
            var checkedStaticTypes = new HashSet<Type>();
            foreach (var mb in FindObjects<MonoBehaviour>(includeInactive: true))
            {
                if (mb == null) continue;
                var t = mb.GetType();
                string ns = t.Namespace ?? "";
                if (ns.StartsWith("UnityEngine", StringComparison.Ordinal) || ns.StartsWith("TMPro", StringComparison.Ordinal) || ns.StartsWith("UnityLab", StringComparison.Ordinal)) continue;
                // Duyệt cả lớp cha (private fields ở base MonoBehaviour) và chỉ kiểm static fields 1 lần cho mỗi Type
                for (var cur = t; cur != null && cur != typeof(MonoBehaviour) && cur != typeof(object); cur = cur.BaseType)
                {
                    bool checkStatic = checkedStaticTypes.Add(cur);
                    var bf = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly | (checkStatic ? BindingFlags.Static : 0);
                    foreach (var fi in cur.GetFields(bf))
                    {
                        if (!typeof(Delegate).IsAssignableFrom(fi.FieldType)) continue;
                        Delegate del = null;
                        try { del = fi.GetValue(fi.IsStatic ? null : (object)mb) as Delegate; } catch (Exception ex) { LabDebug.Swallow("VerifySuite.RunLeaks.field", ex); }
                        if (del == null) continue;
                        foreach (var d in del.GetInvocationList())
                        {
                            if (d.Target is UnityEngine.Object uo && uo == null)
                            {
                                zombieEvents.Add(new Dictionary<string, object>
                                {
                                    ["owner"] = fi.IsStatic ? "<static>" : Target.PathOf(mb.gameObject),
                                    ["component"] = cur.Name,
                                    ["field"] = fi.Name,
                                    ["method"] = d.Method?.DeclaringType?.Name + "." + d.Method?.Name,
                                });
                                if (zombieEvents.Count >= 30) break;
                            }
                        }
                        if (zombieEvents.Count >= 30) break;
                    }
                    if (zombieEvents.Count >= 30) break;
                }
                if (zombieEvents.Count >= 30) break;
            }

            double allocMb = Math.Round(Profiler.GetTotalAllocatedMemoryLong() / (1024.0 * 1024.0), 2);
            double monoMb = Math.Round(Profiler.GetMonoUsedSizeLong() / (1024.0 * 1024.0), 2);
            var sb = new StringBuilder();
            sb.Append($"leaks: allocated={allocMb} MB · mono={monoMb} MB · zombieListeners={zombieEvents.Count} · {sw.ElapsedMilliseconds} ms");
            foreach (Dictionary<string, object> l in leakedObjects)
                sb.Append("\n  ").Append(l["kind"]).Append(": ").Append(l["count"]).Append(" (").Append(l["mb"]).Append(" MB)  ").Append(string.Join(", ", (List<object>)l["samples"]));
            foreach (Dictionary<string, object> z in zombieEvents.Take(10))
                sb.Append("\n  ⚠ zombie listener on ").Append(z["owner"]).Append('.').Append(z["component"]).Append('.').Append(z["field"]).Append(" -> destroyed ").Append(z["method"]);

            return new Dictionary<string, object>
            {
                ["ok"] = true, ["mode"] = "leaks", ["passed"] = zombieEvents.Count == 0,
                ["allocatedMb"] = allocMb, ["monoUsedMb"] = monoMb,
                ["runtimeObjects"] = leakedObjects, ["zombieListeners"] = zombieEvents,
                ["ms"] = sw.ElapsedMilliseconds, ["text"] = sb.ToString(),
            };
        }

        // ---------- 3. Preflight: biên dịch thử Player Scripts (không có UNITY_EDITOR!) + kiểm tra Build Settings ----------
        static Dictionary<string, object> RunPreflight(Dictionary<string, object> a)
        {
            if (EditorApplication.isPlaying)
                return Commands.Err("preflight cannot run in Play mode (stop Play first)");
            var sw = Stopwatch.StartNew();
            var target = ParseBuildTarget(S(a, "target"));
            var group = BuildPipeline.GetBuildTargetGroup(target);
            var buildIssues = new List<object>();

            // Check enabled build scenes
            var scenes = EditorBuildSettings.scenes;
            int enabledScenes = 0;
            foreach (var sc in scenes)
            {
                if (!sc.enabled) continue;
                enabledScenes++;
                if (string.IsNullOrEmpty(sc.path) || !File.Exists(sc.path))
                    buildIssues.Add($"Build Settings enabled scene missing on disk: {sc.path}");
            }
            if (enabledScenes == 0) buildIssues.Add("EditorBuildSettings has 0 enabled scenes");

            // Compile real player scripts via PlayerBuildInterface.CompilePlayerScripts
            var compileErrors = new List<object>();
            var compileWarnings = new List<object>();
            string outDir = Path.Combine("Temp", "UnityLabPreflight_" + Guid.NewGuid().ToString("N").Substring(0, 8));
            Application.LogCallback cb = (msg, stack, type) =>
            {
                if (type == LogType.Error || type == LogType.Exception) compileErrors.Add(msg);
                else if (type == LogType.Warning && compileWarnings.Count < 30) compileWarnings.Add(msg);
            };
            ScriptCompilationResult res = default;
            Application.logMessageReceived += cb;
            try
            {
                var settings = new ScriptCompilationSettings
                {
                    target = target,
                    group = group,
                    options = ScriptCompilationOptions.None,
                };
                res = PlayerBuildInterface.CompilePlayerScripts(settings, outDir);
            }
            catch (Exception e)
            {
                compileErrors.Add(e.GetType().Name + ": " + e.Message);
            }
            finally
            {
                Application.logMessageReceived -= cb;
                try { if (Directory.Exists(outDir)) Directory.Delete(outDir, true); } catch (Exception ex) { LabDebug.Swallow("VerifySuite.RunPreflight.cleanup", ex); }
            }

            int asmCount = res.assemblies != null ? res.assemblies.Count : 0;
            bool compiledOk = asmCount > 0 && compileErrors.Count == 0;
            var sb = new StringBuilder();
            sb.Append("preflight [").Append(target).Append("]: ").Append(compiledOk && buildIssues.Count == 0 ? "PASS" : "FAIL")
              .Append($" · {asmCount} player assemblies · {compileErrors.Count} error(s) · {buildIssues.Count} build issue(s) · {sw.ElapsedMilliseconds} ms");
            foreach (string bi in buildIssues) sb.Append("\n  ⚠ ").Append(bi);
            foreach (string ce in compileErrors.Take(15)) sb.Append("\n  ✘ ").Append(ce);

            return new Dictionary<string, object>
            {
                ["ok"] = true, ["mode"] = "preflight", ["target"] = target.ToString(),
                ["passed"] = compiledOk && buildIssues.Count == 0,
                ["compiledOk"] = compiledOk, ["assemblies"] = asmCount,
                ["errors"] = compileErrors, ["warnings"] = compileWarnings,
                ["buildIssues"] = buildIssues, ["ms"] = sw.ElapsedMilliseconds, ["text"] = sb.ToString(),
            };
        }

        static BuildTarget ParseBuildTarget(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return EditorUserBuildSettings.activeBuildTarget;
            switch (raw.Trim().ToLowerInvariant())
            {
                case "android": return BuildTarget.Android;
                case "ios": return BuildTarget.iOS;
                case "windows": case "win64": case "standalonewindows64": return BuildTarget.StandaloneWindows64;
                case "macos": case "osx": return BuildTarget.StandaloneOSX;
                case "linux": return BuildTarget.StandaloneLinux64;
                case "webgl": return BuildTarget.WebGL;
                default:
                    if (Enum.TryParse<BuildTarget>(raw, true, out var bt)) return bt;
                    return EditorUserBuildSettings.activeBuildTarget;
            }
        }

        // ---------- 4. Fuzz: Headless Monkey Fuzzer có seed + FlightRecorder auto-dump ----------
        static bool fuzzRunning;
        static System.Random fuzzRng;
        static int fuzzSeed, fuzzTotalSteps, fuzzDoneSteps, fuzzStepFrames, fuzzWaitUntilFrame;
        static List<object> fuzzLog = new List<object>();
        static string fuzzCrash;
        static Dictionary<string, object> fuzzCrashRecorder;

        static void StopFuzz()
        {
            if (!fuzzRunning) return;
            fuzzRunning = false;
            EditorApplication.update -= FuzzTick;
            Application.logMessageReceived -= OnFuzzLog;
            if (Hold.On) Hold.StopHere();
        }

        static void OnFuzzLog(string condition, string stackTrace, LogType type)
        {
            if (!fuzzRunning) return;
            if (type == LogType.Exception || type == LogType.Assert || type == LogType.Error)
            {
                if (fuzzCrash == null)
                {
                    fuzzCrash = type.ToString().ToLowerInvariant() + ": " + (condition ?? "");
                    fuzzCrashRecorder = FlightRecorder.Run(new Dictionary<string, object> { ["crash"] = true, ["frames"] = 40 });
                    StopFuzz();
                }
            }
        }

        static void FuzzTick()
        {
            if (!fuzzRunning || !EditorApplication.isPlaying) { StopFuzz(); return; }
            if (Time.frameCount < fuzzWaitUntilFrame) return;
            if (fuzzDoneSteps >= fuzzTotalSteps)
            {
                StopFuzz();
                return;
            }
            try
            {
                var snap = UiSnapshot.Run(new Dictionary<string, object> { ["max"] = 120 });
                if (!fuzzRunning) { if (Hold.On) Hold.StopHere(); return; }
                var candidates = new List<Dictionary<string, object>>();
                if (snap.TryGetValue("items", out var iv) && iv is List<object> items)
                {
                    foreach (Dictionary<string, object> it in items.OfType<Dictionary<string, object>>())
                    {
                        if (it.ContainsKey("off") || it.ContainsKey("hidden") || it.ContainsKey("offscreen") || it.ContainsKey("covered")) continue;
                        if (it.TryGetValue("interactable", out var ia) && ia is bool ib && ib) candidates.Add(it);
                    }
                }
                fuzzDoneSteps++;
                if (candidates.Count > 0)
                {
                    var pick = candidates[fuzzRng.Next(candidates.Count)];
                    string path = Convert.ToString(pick["path"]);
                    string role = Convert.ToString(pick["role"]);
                    var rect = pick["rect"] as List<object>;
                    var pt = new List<object> { Convert.ToDouble(rect[0]) + Convert.ToDouble(rect[2]) * 0.5, Convert.ToDouble(rect[1]) + Convert.ToDouble(rect[3]) * 0.5 };
                    InputSim.Input(new Dictionary<string, object> { ["action"] = "tap", ["at"] = pt, ["hold"] = 1 });
                    fuzzLog.Add($"#{fuzzDoneSteps} f{Time.frameCount} tap [{role}] {path}");
                }
                else
                {
                    // Fallback: tap a random point on screen
                    int rx = fuzzRng.Next(20, Math.Max(40, Screen.width - 20));
                    int ry = fuzzRng.Next(20, Math.Max(40, Screen.height - 20));
                    InputSim.Input(new Dictionary<string, object> { ["action"] = "tap", ["at"] = new List<object> { rx, ry }, ["hold"] = 1 });
                    fuzzLog.Add($"#{fuzzDoneSteps} f{Time.frameCount} tap ({rx},{ry})");
                }
                if (!fuzzRunning) { if (Hold.On) Hold.StopHere(); return; }
                fuzzWaitUntilFrame = Time.frameCount + fuzzStepFrames;
                if (Hold.On) Hold.Need(fuzzStepFrames + 2);
            }
            catch (Exception e)
            {
                fuzzCrash = "fuzzer exception: " + e.Message;
                StopFuzz();
            }
        }

        static Dictionary<string, object> RunFuzz(Dictionary<string, object> a)
        {
            if (B(a, "cancel"))
            {
                bool was = fuzzRunning;
                StopFuzz();
                return new Dictionary<string, object> { ["ok"] = true, ["mode"] = "fuzz", ["cancelled"] = was, ["done"] = true };
            }
            if (B(a, "read"))
            {
                if (fuzzRunning) return new Dictionary<string, object> { ["ok"] = true, ["mode"] = "fuzz", ["running"] = true, ["done"] = false, ["stepsDone"] = fuzzDoneSteps, ["totalSteps"] = fuzzTotalSteps };
                bool passed = fuzzCrash == null;
                var sb = new StringBuilder();
                sb.Append($"fuzz (seed={fuzzSeed}): ").Append(passed ? "PASS" : "CRASH").Append($" · {fuzzDoneSteps}/{fuzzTotalSteps} steps");
                if (fuzzCrash != null) sb.Append("\n  ✘ ").Append(fuzzCrash);
                if (fuzzLog.Count > 0) sb.Append("\n  last actions:\n    ").Append(string.Join("\n    ", fuzzLog.Skip(Math.Max(0, fuzzLog.Count - 8))));
                var r = new Dictionary<string, object>
                {
                    ["ok"] = true, ["mode"] = "fuzz", ["running"] = false, ["done"] = true,
                    ["passed"] = passed, ["seed"] = fuzzSeed, ["stepsDone"] = fuzzDoneSteps, ["totalSteps"] = fuzzTotalSteps,
                    ["actions"] = fuzzLog, ["text"] = sb.ToString(),
                };
                if (fuzzCrash != null) r["crash"] = fuzzCrash;
                if (fuzzCrashRecorder != null) r["flightRecorder"] = fuzzCrashRecorder;
                return r;
            }
            if (!EditorApplication.isPlaying) return Commands.Err("verify fuzz requires Play mode (run play first)");
            StopFuzz();
            fuzzSeed = I(a, "seed", 1337);
            fuzzTotalSteps = Math.Max(1, Math.Min(120, I(a, "steps", 30)));
            fuzzStepFrames = Math.Max(1, Math.Min(30, I(a, "stepFrames", 3)));
            fuzzRng = new System.Random(fuzzSeed);
            fuzzDoneSteps = 0;
            fuzzCrash = null;
            fuzzCrashRecorder = null;
            fuzzLog = new List<object>();
            fuzzWaitUntilFrame = Time.frameCount + 1;
            fuzzRunning = true;
            Application.logMessageReceived += OnFuzzLog;
            EditorApplication.update += FuzzTick;
            if (Hold.On) Hold.Need(2);
            else if (EditorApplication.isPaused) EditorApplication.isPaused = false;
            return new Dictionary<string, object> { ["ok"] = true, ["mode"] = "fuzz", ["started"] = true, ["seed"] = fuzzSeed, ["totalSteps"] = fuzzTotalSteps };
        }

        // ---------- 5. UI Sweep: kiểm tra UI hiện tại (và các safeArea / layout issue) ----------
        static Dictionary<string, object> RunUiSweep(Dictionary<string, object> a)
        {
            var snap = UiSnapshot.Run(new Dictionary<string, object> { ["max"] = 250 });
            var issues = snap.TryGetValue("issues", out var iv) && iv is Dictionary<string, object> id ? id : new Dictionary<string, object>();
            int totalIssues = 0;
            foreach (var kv in issues) totalIssues += Convert.ToInt32(kv.Value ?? 0);
            var flagged = new List<object>();
            if (snap.TryGetValue("items", out var itv) && itv is List<object> items)
            {
                foreach (Dictionary<string, object> it in items.OfType<Dictionary<string, object>>())
                {
                    var flags = new List<string>();
                    if (it.ContainsKey("outsideSafeArea")) flags.Add("outsideSafeArea");
                    if (it.ContainsKey("textTruncated")) flags.Add("textTruncated");
                    if (it.ContainsKey("covered")) flags.Add("covered:" + it["covered"]);
                    if (it.ContainsKey("offscreen")) flags.Add("offscreen");
                    if (it.TryGetValue("overlaps", out var ov) && ov is List<object> ol && ol.Count > 0) flags.Add("overlaps:" + string.Join(",", ol));
                    if (flags.Count > 0)
                        flagged.Add(new Dictionary<string, object> { ["path"] = it["path"], ["role"] = it["role"], ["flags"] = flags });
                }
            }
            var sb = new StringBuilder();
            sb.Append("ui_sweep [").Append(snap.TryGetValue("screen", out var sc) ? sc : "?").Append("]: ")
              .Append(totalIssues == 0 ? "PASS" : $"{totalIssues} issue(s)").Append($" ({flagged.Count} element(s) flagged)");
            foreach (Dictionary<string, object> f in flagged.Take(20))
                sb.Append("\n  [").Append(f["role"]).Append("] ").Append(f["path"]).Append(" -> ").Append(string.Join(", ", (List<string>)f["flags"]));

            return new Dictionary<string, object>
            {
                ["ok"] = true, ["mode"] = "ui_sweep", ["passed"] = totalIssues == 0,
                ["screen"] = snap.TryGetValue("screen", out var sc2) ? sc2 : "",
                ["issues"] = issues, ["flagged"] = flagged, ["text"] = sb.ToString(),
            };
        }
    }
}
