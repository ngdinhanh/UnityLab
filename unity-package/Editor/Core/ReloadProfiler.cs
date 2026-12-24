// ReloadProfiler: tự đo các nút thắt làm chậm Domain Reload và Asset Import mà không tự gây chậm:
//   - Ghi mốc trước/sau Domain Reload qua SessionState (~0,1 ms trong [InitializeOnLoad]).
//   - Trong AssemblyReloadEvents.afterAssemblyReload, bọc các callback EditorApplication.delayCall do [InitializeOnLoad] xếp hàng để đo
//     chính xác thời gian chạy từng callback khởi tạo chậm nhất.
//   - Sau nhịp delayCall đầu tiên (0 ms trong pha reload), gắn bộ đo nhẹ (Restore -> gọi -> Redirect) cho các hàm tĩnh OnPostprocessAllAssets
//     của AssetPostprocessor bên ngoài UnityEditor/UnityLab, cộng thêm 2 AssetPostprocessor mốc (int.MinValue / int.MaxValue) đo tổng thời gian.
//   - Thống kê các assembly ngoài Unity đăng ký nhiều [InitializeOnLoad] / [InitializeOnLoadMethod] nhất và ghi gọn ra
//     Library/UnityLab/last-reload-profile.json trên luồng nền (client CLI/MCP tự đọc và báo top nút thắt sau mỗi lần full compile).
//   - Đồng thời phục vụ POST /profile { kind: "reload" } (hoạt động ngay cả trong Edit mode).
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading;
using UnityEditor;
using UnityEngine;

namespace UnityLab
{
    [InitializeOnLoad]
    internal static class ReloadProfiler
    {
        const string BeforeTicksKey = "UnityLab.ReloadProf.BeforeTicks";
        const string PrevPostJsonKey = "UnityLab.ReloadProf.PrevPost";
        const string ProfileFile = "Library/UnityLab/last-reload-profile.json";
        const int MaxHookedPostprocessors = 64;

        sealed class TimingStat
        {
            public string Name;
            public long TotalMs;
            public long MaxMs;
            public int Calls;
        }

        sealed class PostHookSlot
        {
            public string Name;
            public MethodInfo Method;
            public MethodInfo Wrapper;
            public Action<string[], string[], string[], string[]> Del4;
            public Action<string[], string[], string[], string[], bool> Del5;
            public int Depth;
        }

        static readonly object statsLock = new object();
        static readonly Dictionary<string, TimingStat> initCallbacks = new Dictionary<string, TimingStat>(StringComparer.Ordinal);
        static readonly Dictionary<string, TimingStat> postprocessors = new Dictionary<string, TimingStat>(StringComparer.Ordinal);
        static List<(string asm, int count)> initOnLoadAssemblies = new List<(string, int)>();

        static long beforeReloadTicks;
        static int reloadToCtorMs;
        static int afterReloadMs;
        static int firstDelayMs;
        static long postprocessTotalMs;
        static int postprocessRuns;
        static Stopwatch activePostBatchSw;
        static long lastPersistTicks;

        static readonly List<PostHookSlot> hookSlots = new List<PostHookSlot>();
        static ModuleBuilder hookModule;
        static volatile bool hooksInstalled;
        static bool delayWrapped;

        static ReloadProfiler()
        {
            if (!BridgeServer.ShouldRun()) return;
            long now = DateTime.UtcNow.Ticks;
            if (long.TryParse(SessionState.GetString(BeforeTicksKey, ""), out long prevBefore) && prevBefore > 0 && now >= prevBefore)
            {
                beforeReloadTicks = prevBefore;
                reloadToCtorMs = (int)Math.Min(int.MaxValue, (now - prevBefore) / TimeSpan.TicksPerMillisecond);
            }
            LoadCarriedPostprocessors();
            AssemblyReloadEvents.beforeAssemblyReload += OnBeforeReload;
            AssemblyReloadEvents.afterAssemblyReload += OnAfterReload;
            EditorApplication.quitting += UninstallPostHooks;
            if (beforeReloadTicks == 0)
                EditorApplication.delayCall += OnFirstDelayDone;
        }

        static void OnBeforeReload()
        {
            UninstallPostHooks();
            SessionState.SetString(BeforeTicksKey, DateTime.UtcNow.Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture));
            SaveCarriedPostprocessors();
        }

        static void OnAfterReload()
        {
            long now = DateTime.UtcNow.Ticks;
            if (beforeReloadTicks > 0 && now >= beforeReloadTicks)
                afterReloadMs = (int)Math.Min(int.MaxValue, (now - beforeReloadTicks) / TimeSpan.TicksPerMillisecond);
            WrapPendingDelayCalls();
            EditorApplication.delayCall += OnFirstDelayDone;
        }

        static void WrapPendingDelayCalls()
        {
            if (delayWrapped) return;
            delayWrapped = true;
            try
            {
                var cur = EditorApplication.delayCall;
                if (cur == null) return;
                var list = cur.GetInvocationList();
                if (list == null || list.Length == 0) return;
                EditorApplication.delayCall = null;
                foreach (var del in list)
                {
                    if (!(del is EditorApplication.CallbackFunction cb)) continue;
                    var m = cb.Method;
                    var ns = m?.DeclaringType?.Namespace ?? "";
                    if (ns.StartsWith("UnityLab", StringComparison.Ordinal))
                    {
                        EditorApplication.delayCall += cb;
                        continue;
                    }
                    string label = FormatMethodName(m);
                    var captured = cb;
                    EditorApplication.delayCall += () =>
                    {
                        var sw = Stopwatch.StartNew();
                        try { captured(); }
                        finally
                        {
                            long ms = sw.ElapsedMilliseconds;
                            if (ms >= 1) RecordInitCallback(label, ms);
                        }
                    };
                }
            }
            catch (Exception ex) { LabDebug.Swallow("ReloadProfiler.WrapDelayCalls", ex); }
        }

        static void OnFirstDelayDone()
        {
            long now = DateTime.UtcNow.Ticks;
            if (beforeReloadTicks > 0 && now >= beforeReloadTicks)
                firstDelayMs = (int)Math.Min(int.MaxValue, (now - beforeReloadTicks) / TimeSpan.TicksPerMillisecond);
            CollectInitOnLoadSummary();
            InstallPostHooks();
            PersistAsync(force: true);
        }

        static string FormatMethodName(MethodBase m)
        {
            if (m == null) return "<unknown>";
            var dt = m.DeclaringType;
            string tName = dt != null ? (string.IsNullOrEmpty(dt.Namespace) ? dt.Name : dt.Namespace + "." + dt.Name) : "";
            return string.IsNullOrEmpty(tName) ? m.Name : tName + "." + m.Name;
        }

        static bool IsCoreUnityAssembly(string asmName)
        {
            if (string.IsNullOrEmpty(asmName)) return true;
            return asmName == "UnityEditor"
                || asmName.StartsWith("UnityEditor.", StringComparison.Ordinal)
                || asmName == "UnityEngine"
                || asmName.StartsWith("UnityEngine.", StringComparison.Ordinal)
                || asmName == "mscorlib"
                || asmName == "netstandard"
                || asmName.StartsWith("System", StringComparison.Ordinal);
        }

        static void CollectInitOnLoadSummary()
        {
            try
            {
                var counts = new Dictionary<string, int>(StringComparer.Ordinal);
                foreach (var t in TypeCache.GetTypesWithAttribute<InitializeOnLoadAttribute>())
                {
                    if (t == null) continue;
                    string an = t.Assembly.GetName().Name;
                    if (IsCoreUnityAssembly(an) || an.StartsWith("UnityLab.", StringComparison.Ordinal)) continue;
                    counts[an] = counts.TryGetValue(an, out var c) ? c + 1 : 1;
                }
                foreach (var m in TypeCache.GetMethodsWithAttribute<InitializeOnLoadMethodAttribute>())
                {
                    if (m?.DeclaringType == null) continue;
                    string an = m.DeclaringType.Assembly.GetName().Name;
                    if (IsCoreUnityAssembly(an) || an.StartsWith("UnityLab.", StringComparison.Ordinal)) continue;
                    counts[an] = counts.TryGetValue(an, out var c) ? c + 1 : 1;
                }
                initOnLoadAssemblies = counts
                    .OrderByDescending(kv => kv.Value)
                    .Take(6)
                    .Select(kv => (kv.Key, kv.Value))
                    .ToList();
            }
            catch (Exception ex) { LabDebug.Swallow("ReloadProfiler.InitSummary", ex); }
        }

        static void RecordInitCallback(string name, long ms)
        {
            lock (statsLock)
            {
                if (!initCallbacks.TryGetValue(name, out var s))
                    initCallbacks[name] = s = new TimingStat { Name = name };
                s.TotalMs += ms;
                if (ms > s.MaxMs) s.MaxMs = ms;
                s.Calls++;
            }
        }

        static void RecordPostprocessor(string name, long ms)
        {
            if (ms <= 0) return;
            lock (statsLock)
            {
                if (!postprocessors.TryGetValue(name, out var s))
                    postprocessors[name] = s = new TimingStat { Name = name };
                s.TotalMs += ms;
                if (ms > s.MaxMs) s.MaxMs = ms;
                s.Calls++;
            }
        }

        static void SaveCarriedPostprocessors()
        {
            try
            {
                List<TimingStat> top;
                lock (statsLock)
                    top = postprocessors.Values.Where(s => s.TotalMs >= 5).OrderByDescending(s => s.TotalMs).Take(8).ToList();
                if (top.Count == 0) { SessionState.EraseString(PrevPostJsonKey); return; }
                var arr = top.Select(s => (object)new Dictionary<string, object>
                {
                    ["name"] = s.Name, ["ms"] = s.TotalMs, ["maxMs"] = s.MaxMs, ["calls"] = s.Calls,
                }).ToList();
                SessionState.SetString(PrevPostJsonKey, PsAssistant.UI.Editor.Json.Write(new Dictionary<string, object>
                {
                    ["totalMs"] = postprocessTotalMs, ["runs"] = postprocessRuns, ["items"] = arr,
                }));
            }
            catch (Exception ex) { LabDebug.Swallow("ReloadProfiler.SaveCarried", ex); }
        }

        static void LoadCarriedPostprocessors()
        {
            try
            {
                string raw = SessionState.GetString(PrevPostJsonKey, "");
                if (string.IsNullOrEmpty(raw)) return;
                SessionState.EraseString(PrevPostJsonKey);
                var doc = PsAssistant.UI.Editor.Json.Parse(raw) as Dictionary<string, object>;
                if (doc == null) return;
                if (doc.TryGetValue("totalMs", out var tv) && tv != null) postprocessTotalMs = Convert.ToInt64(tv);
                if (doc.TryGetValue("runs", out var rv) && rv != null) postprocessRuns = Convert.ToInt32(rv);
                if (doc.TryGetValue("items", out var iv) && iv is List<object> list)
                {
                    lock (statsLock)
                    {
                        foreach (Dictionary<string, object> item in list.OfType<Dictionary<string, object>>())
                        {
                            string n = item.TryGetValue("name", out var nv) ? nv as string : null;
                            if (string.IsNullOrEmpty(n)) continue;
                            postprocessors[n] = new TimingStat
                            {
                                Name = n,
                                TotalMs = item.TryGetValue("ms", out var mv) && mv != null ? Convert.ToInt64(mv) : 0,
                                MaxMs = item.TryGetValue("maxMs", out var xmv) && xmv != null ? Convert.ToInt64(xmv) : 0,
                                Calls = item.TryGetValue("calls", out var cv) && cv != null ? Convert.ToInt32(cv) : 1,
                            };
                        }
                    }
                }
            }
            catch (Exception ex) { LabDebug.Swallow("ReloadProfiler.LoadCarried", ex); }
        }

        // ---------- Gắn móc đo nhẹ cho các AssetPostprocessor.OnPostprocessAllAssets (Restore -> gọi thật -> Redirect, không đụng IL) ----------

        static void InstallPostHooks()
        {
            if (hooksInstalled) return;
            if (!HotPatch.ActiveBackend.IsSupported(out _) || !HotPatch.Visibility.Ready) return;
            try
            {
                var types = TypeCache.GetTypesDerivedFrom<AssetPostprocessor>();
                var cands = new List<(MethodInfo m, bool has5)>();
                foreach (var t in types)
                {
                    if (t == null || t.IsAbstract || t.IsGenericTypeDefinition || t.ContainsGenericParameters) continue;
                    string an = t.Assembly.GetName().Name;
                    if (IsCoreUnityAssembly(an) || an.StartsWith("UnityLab.", StringComparison.Ordinal)) continue;
                    foreach (var m in t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.DeclaredOnly))
                    {
                        if (m.Name != "OnPostprocessAllAssets" || m.IsAbstract || m.IsGenericMethod || m.ReturnType != typeof(void)) continue;
                        var ps = m.GetParameters();
                        bool is4 = ps.Length == 4 && ps[0].ParameterType == typeof(string[]) && ps[1].ParameterType == typeof(string[])
                                   && ps[2].ParameterType == typeof(string[]) && ps[3].ParameterType == typeof(string[]);
                        bool is5 = ps.Length == 5 && ps[0].ParameterType == typeof(string[]) && ps[1].ParameterType == typeof(string[])
                                   && ps[2].ParameterType == typeof(string[]) && ps[3].ParameterType == typeof(string[]) && ps[4].ParameterType == typeof(bool);
                        if (is4 || is5)
                        {
                            cands.Add((m, is5));
                            if (cands.Count >= MaxHookedPostprocessors) break;
                        }
                    }
                    if (cands.Count >= MaxHookedPostprocessors) break;
                }
                if (cands.Count == 0) return;

                if (hookModule == null)
                    hookModule = AssemblyBuilder.DefineDynamicAssembly(new AssemblyName("UnityLabReloadProf"), AssemblyBuilderAccess.Run)
                        .DefineDynamicModule("UnityLabReloadProf");
                var invoke4 = typeof(ReloadProfiler).GetMethod(nameof(InvokePost4), BindingFlags.Public | BindingFlags.Static);
                var invoke5 = typeof(ReloadProfiler).GetMethod(nameof(InvokePost5), BindingFlags.Public | BindingFlags.Static);

                foreach (var (m, has5) in cands)
                {
                    try
                    {
                        int idx = hookSlots.Count;
                        var tb = hookModule.DefineType("PP" + idx, TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed);
                        var pTypes = has5
                            ? new[] { typeof(string[]), typeof(string[]), typeof(string[]), typeof(string[]), typeof(bool) }
                            : new[] { typeof(string[]), typeof(string[]), typeof(string[]), typeof(string[]) };
                        var mb = tb.DefineMethod("W", MethodAttributes.Public | MethodAttributes.Static, typeof(void), pTypes);
                        var il = mb.GetILGenerator();
                        il.Emit(OpCodes.Ldc_I4, idx);
                        il.Emit(OpCodes.Ldarg_0);
                        il.Emit(OpCodes.Ldarg_1);
                        il.Emit(OpCodes.Ldarg_2);
                        il.Emit(OpCodes.Ldarg_3);
                        if (has5) il.Emit(OpCodes.Ldarg_S, (byte)4);
                        il.Emit(OpCodes.Call, has5 ? invoke5 : invoke4);
                        il.Emit(OpCodes.Ret);
                        var wt = tb.CreateType();
                        var wrapper = wt.GetMethod("W");
                        HotPatch.ActiveBackend.SkipVisibility(wrapper);

                        var slot = new PostHookSlot
                        {
                            Name = FormatMethodName(m),
                            Method = m,
                            Wrapper = wrapper,
                            Del4 = has5 ? null : (Action<string[], string[], string[], string[]>)Delegate.CreateDelegate(typeof(Action<string[], string[], string[], string[]>), m),
                            Del5 = has5 ? (Action<string[], string[], string[], string[], bool>)Delegate.CreateDelegate(typeof(Action<string[], string[], string[], string[], bool>), m) : null,
                        };
                        hookSlots.Add(slot);
                    }
                    catch (Exception ex) { LabDebug.Swallow("ReloadProfiler.BuildPostHook", ex); }
                }

                hooksInstalled = true;
                foreach (var slot in hookSlots)
                {
                    try { HotPatch.ActiveBackend.Redirect(slot.Method, slot.Wrapper, false); }
                    catch (Exception ex) { LabDebug.Swallow("ReloadProfiler.RedirectPost", ex); }
                }
            }
            catch (Exception ex)
            {
                LabDebug.Swallow("ReloadProfiler.InstallPostHooks", ex);
                UninstallPostHooks();
            }
        }

        static void UninstallPostHooks()
        {
            hooksInstalled = false;
            foreach (var slot in hookSlots)
                try { HotPatch.ActiveBackend.Restore(slot.Method); } catch (Exception ex) { LabDebug.Swallow("ReloadProfiler.UninstallPost", ex); }
            hookSlots.Clear();
        }

        public static void InvokePost4(int idx, string[] imported, string[] deleted, string[] moved, string[] movedFrom)
        {
            if ((uint)idx >= (uint)hookSlots.Count) return;
            var slot = hookSlots[idx];
            slot.Depth++;
            if (slot.Depth == 1) HotPatch.ActiveBackend.Restore(slot.Method);
            var sw = Stopwatch.StartNew();
            try { slot.Del4(imported, deleted, moved, movedFrom); }
            finally
            {
                long ms = sw.ElapsedMilliseconds;
                slot.Depth--;
                if (slot.Depth == 0 && hooksInstalled)
                    try { HotPatch.ActiveBackend.Redirect(slot.Method, slot.Wrapper, false); }
                    catch (Exception ex) { LabDebug.Swallow("ReloadProfiler.RehookPost4", ex); }
                RecordPostprocessor(slot.Name, ms);
            }
        }

        public static void InvokePost5(int idx, string[] imported, string[] deleted, string[] moved, string[] movedFrom, bool didDomainReload)
        {
            if ((uint)idx >= (uint)hookSlots.Count) return;
            var slot = hookSlots[idx];
            slot.Depth++;
            if (slot.Depth == 1) HotPatch.ActiveBackend.Restore(slot.Method);
            var sw = Stopwatch.StartNew();
            try { slot.Del5(imported, deleted, moved, movedFrom, didDomainReload); }
            finally
            {
                long ms = sw.ElapsedMilliseconds;
                slot.Depth--;
                if (slot.Depth == 0 && hooksInstalled)
                    try { HotPatch.ActiveBackend.Redirect(slot.Method, slot.Wrapper, false); }
                    catch (Exception ex) { LabDebug.Swallow("ReloadProfiler.RehookPost5", ex); }
                RecordPostprocessor(slot.Name, ms);
            }
        }

        internal static void OnPostBatchBegin()
        {
            activePostBatchSw = Stopwatch.StartNew();
        }

        internal static void OnPostBatchEnd()
        {
            var sw = activePostBatchSw;
            activePostBatchSw = null;
            if (sw == null) return;
            long ms = sw.ElapsedMilliseconds;
            postprocessTotalMs += ms;
            postprocessRuns++;
            if (ms >= 15) PersistAsync(force: false);
        }

        public static Dictionary<string, object> Snapshot()
        {
            List<object> topInit;
            List<object> topPost;
            lock (statsLock)
            {
                topInit = initCallbacks.Values
                    .Where(s => s.TotalMs >= 5)
                    .OrderByDescending(s => s.TotalMs)
                    .Take(5)
                    .Select(s => (object)new Dictionary<string, object> { ["name"] = s.Name, ["ms"] = s.TotalMs, ["calls"] = s.Calls })
                    .ToList();
                topPost = postprocessors.Values
                    .Where(s => s.TotalMs >= 5)
                    .OrderByDescending(s => s.TotalMs)
                    .Take(5)
                    .Select(s => (object)new Dictionary<string, object> { ["name"] = s.Name, ["ms"] = s.TotalMs, ["maxMs"] = s.MaxMs, ["calls"] = s.Calls })
                    .ToList();
            }
            var topAsms = initOnLoadAssemblies
                .Select(x => (object)new Dictionary<string, object> { ["assembly"] = x.asm, ["count"] = x.count })
                .ToList();

            return new Dictionary<string, object>
            {
                ["ok"] = true,
                ["kind"] = "reload",
                ["domain"] = CompileWatch.Domain,
                ["atUtcMs"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                ["reloadToInitMs"] = reloadToCtorMs,
                ["afterReloadMs"] = afterReloadMs,
                ["firstDelayMs"] = firstDelayMs,
                ["postprocessTotalMs"] = postprocessTotalMs,
                ["postprocessRuns"] = postprocessRuns,
                ["hookedPostprocessors"] = hookSlots.Count,
                ["slowInitCallbacks"] = topInit,
                ["slowPostprocessors"] = topPost,
                ["initOnLoadAssemblies"] = topAsms,
            };
        }

        static void PersistAsync(bool force)
        {
            if (Mppm.IsClone) return;
            long now = DateTime.UtcNow.Ticks;
            if (!force && now - Interlocked.Read(ref lastPersistTicks) < TimeSpan.FromMilliseconds(500).Ticks) return;
            Interlocked.Exchange(ref lastPersistTicks, now);
            var snap = Snapshot();
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try { AtomicFile.WriteAllText(ProfileFile, PsAssistant.UI.Editor.Json.Write(snap)); }
                catch (Exception ex) { LabDebug.Swallow("ReloadProfiler.Persist", ex); }
            });
        }
    }

    // Hai AssetPostprocessor mốc (thứ tự thấp nhất / cao nhất) đo tổng thời gian OnPostprocessAllAssets kể cả khi không móc chi tiết
    internal sealed class ReloadProfilerPostBegin : AssetPostprocessor
    {
        public override int GetPostprocessOrder() => int.MinValue;
        static void OnPostprocessAllAssets(string[] imported, string[] deleted, string[] moved, string[] movedFrom) => ReloadProfiler.OnPostBatchBegin();
    }

    internal sealed class ReloadProfilerPostEnd : AssetPostprocessor
    {
        public override int GetPostprocessOrder() => int.MaxValue;
        static void OnPostprocessAllAssets(string[] imported, string[] deleted, string[] moved, string[] movedFrom) => ReloadProfiler.OnPostBatchEnd();
    }
}
