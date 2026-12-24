// CompileGuard: chặn plugin / Editor script bên thứ ba tự gọi AssetDatabase.Refresh() hoặc CompilationPipeline.RequestScriptCompilation()
// làm kích biên dịch đủ + Domain Reload ngoài ý muốn khi đang dùng vá nóng (học theo disableCompilingFromEditorScripts của Hot Reload).
//   - Tắt mặc định (opt-in theo project trong EditorPrefs, bật/tắt trong UnityLab › Settings hoặc CompileGuard.Set(true)).
//   - Lệnh biên dịch tường minh của UnityLab (Commands.Compile, AssetSync) và lệnh nội bộ thuần của UnityEditor (menu Assets › Refresh,
//     Package Manager...) vẫn đi qua bình thường (CompileGuard.Allow() + kiểm tra ngăn xếp cuộc gọi).
//   - Gỡ sạch toàn bộ móc trước Domain Reload / khi tắt tùy chọn / khi tạm dừng AI (BridgeServer.IsPaused).
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using UnityEditor;
using UnityEditor.Compilation;
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace UnityLab
{
    [InitializeOnLoad]
    public static class CompileGuard
    {
        const string Pref = "UnityLab.CompileGuard";
        static string Key => Pref + "." + AtomicFile.StableHash(Application.dataPath);

        static bool installed;
        static int allowDepth;
        static int refreshOptsDepth;
        static int blockedCount;
        static string lastBlocked;
        static string lastError;
        static readonly HashSet<string> loggedCallers = new HashSet<string>(StringComparer.Ordinal);

        static readonly List<MethodBase> hooked = new List<MethodBase>();
        static ModuleBuilder module;
        static int copyGen;

        static MethodInfo mReqCompile0, mReqCompile1, mRefresh0, mRefresh1;
        static Action origReqCompile0, origRefresh0;
        static Action<RequestScriptCompilationOptions> origReqCompile1;
        static MethodInfo hookReqCompile0, hookReqCompile1, hookRefresh0, hookRefresh1;

        public static bool Enabled
        {
            get => EditorPrefs.GetBool(Key, false);
            set => Set(value);
        }

        public static bool Active => installed;
        public static int BlockedCount => blockedCount;
        public static string LastBlocked => lastBlocked;
        public static string Error => lastError;

        static CompileGuard()
        {
            if (!BridgeServer.ShouldRun()) return;
            if (Application.isBatchMode && !SessionState.GetBool("UnityLab.CompileGuard.AllowBatch", false)) return;
            AssemblyReloadEvents.beforeAssemblyReload += Uninstall;
            EditorApplication.quitting += Uninstall;
            EditorApplication.delayCall += Sync;
        }

        public static void Set(bool on)
        {
            EditorPrefs.SetBool(Key, on);
            Sync();
        }

        internal readonly struct AllowScope : IDisposable
        {
            public void Dispose() { if (allowDepth > 0) allowDepth--; }
        }

        internal static AllowScope Allow()
        {
            allowDepth++;
            return default;
        }

        internal static void Sync()
        {
            bool want = Enabled && !BridgeServer.IsPaused && !Mppm.IsClone
                        && (!Application.isBatchMode || SessionState.GetBool("UnityLab.CompileGuard.AllowBatch", false));
            if (want && !installed) Install();
            else if (!want && installed) Uninstall();
        }

        static void Install()
        {
            if (installed) return;
            lastError = null;
            if (!HotPatch.ActiveBackend.IsSupported(out var why)) { lastError = why; return; }
            if (!HotPatch.Visibility.Ready) { lastError = "Mono Visibility not ready: " + HotPatch.Visibility.Error; return; }
            try
            {
                mReqCompile0 = mReqCompile0 ?? typeof(CompilationPipeline).GetMethod("RequestScriptCompilation", BindingFlags.Public | BindingFlags.Static, null, Type.EmptyTypes, null);
                mReqCompile1 = mReqCompile1 ?? typeof(CompilationPipeline).GetMethod("RequestScriptCompilation", BindingFlags.Public | BindingFlags.Static, null, new[] { typeof(RequestScriptCompilationOptions) }, null);
                mRefresh0 = mRefresh0 ?? typeof(AssetDatabase).GetMethod("Refresh", BindingFlags.Public | BindingFlags.Static, null, Type.EmptyTypes, null);
                mRefresh1 = mRefresh1 ?? typeof(AssetDatabase).GetMethod("Refresh", BindingFlags.Public | BindingFlags.Static, null, new[] { typeof(ImportAssetOptions) }, null);

                hookReqCompile0 = hookReqCompile0 ?? typeof(CompileGuard).GetMethod(nameof(HookReqCompile0), BindingFlags.NonPublic | BindingFlags.Static);
                hookReqCompile1 = hookReqCompile1 ?? typeof(CompileGuard).GetMethod(nameof(HookReqCompile1), BindingFlags.NonPublic | BindingFlags.Static);
                hookRefresh0 = hookRefresh0 ?? typeof(CompileGuard).GetMethod(nameof(HookRefresh0), BindingFlags.NonPublic | BindingFlags.Static);
                hookRefresh1 = hookRefresh1 ?? typeof(CompileGuard).GetMethod(nameof(HookRefresh1), BindingFlags.NonPublic | BindingFlags.Static);

                if (mReqCompile0 != null && origReqCompile0 == null)
                    origReqCompile0 = BuildIlCopy<Action>(mReqCompile0);
                if (mReqCompile1 != null && origReqCompile1 == null)
                    origReqCompile1 = BuildIlCopy<Action<RequestScriptCompilationOptions>>(mReqCompile1);
                if (mRefresh0 != null && origRefresh0 == null)
                    origRefresh0 = BuildIlCopy<Action>(mRefresh0);

                if (mReqCompile0 != null && origReqCompile0 != null) { HotPatch.ActiveBackend.Redirect(mReqCompile0, hookReqCompile0, false); hooked.Add(mReqCompile0); }
                if (mReqCompile1 != null && origReqCompile1 != null) { HotPatch.ActiveBackend.Redirect(mReqCompile1, hookReqCompile1, false); hooked.Add(mReqCompile1); }
                if (mRefresh0 != null && origRefresh0 != null) { HotPatch.ActiveBackend.Redirect(mRefresh0, hookRefresh0, false); hooked.Add(mRefresh0); }
                if (mRefresh1 != null) { HotPatch.ActiveBackend.Redirect(mRefresh1, hookRefresh1, false); hooked.Add(mRefresh1); }

                installed = hooked.Count > 0;
            }
            catch (Exception e)
            {
                lastError = e.Message;
                Uninstall();
            }
        }

        static void Uninstall()
        {
            installed = false;
            foreach (var m in hooked)
                try { HotPatch.ActiveBackend.Restore(m); } catch (Exception ex) { LabDebug.Swallow("CompileGuard.Uninstall", ex); }
            hooked.Clear();
        }

        static TDelegate BuildIlCopy<TDelegate>(MethodInfo src) where TDelegate : Delegate
        {
            var body = src.GetMethodBody();
            if (body == null || body.ExceptionHandlingClauses.Count > 0) return null;
            if (module == null)
                module = System.Reflection.Emit.AssemblyBuilder.DefineDynamicAssembly(new AssemblyName("UnityLabCompileGuard"), AssemblyBuilderAccess.Run)
                    .DefineDynamicModule("UnityLabCompileGuard");
            var ps = src.GetParameters().Select(p => p.ParameterType).ToArray();
            var tb = module.DefineType("CG" + (++copyGen), TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed);
            var copy = tb.DefineMethod("Copy", MethodAttributes.Public | MethodAttributes.Static, src.ReturnType, ps);
            SpawnHook.CopyIl(src, copy.GetILGenerator());
            var t = tb.CreateType();
            var mi = t.GetMethod("Copy");
            HotPatch.ActiveBackend.SkipVisibility(mi);
            return (TDelegate)Delegate.CreateDelegate(typeof(TDelegate), mi);
        }

        static bool IsUnityInternalAssembly(string asmName)
        {
            if (string.IsNullOrEmpty(asmName)) return true;
            return asmName == "mscorlib"
                || asmName == "netstandard"
                || asmName == "System"
                || asmName.StartsWith("System.", StringComparison.Ordinal)
                || asmName == "UnityEditor"
                || asmName.StartsWith("UnityEditor.", StringComparison.Ordinal)
                || asmName == "UnityEngine"
                || asmName.StartsWith("UnityEngine.", StringComparison.Ordinal)
                || asmName.StartsWith("Unity.PackageManager", StringComparison.Ordinal)
                || asmName.StartsWith("UnityLab.", StringComparison.Ordinal)
                || asmName.StartsWith("UnityLabCompileGuard", StringComparison.Ordinal)
                || asmName.StartsWith("Unity.InternalAPIEditorBridge", StringComparison.Ordinal);
        }

        static bool ShouldAllow(string api)
        {
            if (!installed || allowDepth > 0) return true;
            string offender = null;
            try
            {
                var st = new StackTrace(2, false);
                int count = Math.Min(st.FrameCount, 24);
                for (int i = 0; i < count; i++)
                {
                    var m = st.GetFrame(i)?.GetMethod();
                    var dt = m?.DeclaringType;
                    if (dt == null) continue;
                    string an = dt.Assembly.GetName().Name;
                    if (IsUnityInternalAssembly(an)) continue;
                    offender = dt.FullName + "." + m.Name + " (" + an + ")";
                    break;
                }
            }
            catch (Exception ex) { LabDebug.Swallow("CompileGuard.StackTrace", ex); return true; }

            if (offender == null) return true; // gọi thuần từ menu / nội bộ UnityEditor: cho phép
            blockedCount++;
            lastBlocked = offender + " -> " + api;
            if (loggedCallers.Add(lastBlocked))
            {
                Debug.Log($"[UnityLab] CompileGuard blocked script-triggered {api} from {offender} (use Ctrl+R or UnityLab compile to run a full compile)");
                Activity.Add(ActivityLevel.Info, "Unity",
                    Lang.L($"Blocked plugin auto-compile ({api})", $"Đã chặn plugin tự biên dịch ({api})"),
                    offender, kind: "compile-guard");
            }
            return false;
        }

        static void HookReqCompile0()
        {
            if (!ShouldAllow("CompilationPipeline.RequestScriptCompilation")) return;
            using (Allow()) origReqCompile0?.Invoke();
        }

        static void HookReqCompile1(RequestScriptCompilationOptions opts)
        {
            if (!ShouldAllow("CompilationPipeline.RequestScriptCompilation")) return;
            using (Allow()) origReqCompile1?.Invoke(opts);
        }

        static void HookRefresh0()
        {
            if (!ShouldAllow("AssetDatabase.Refresh")) return;
            using (Allow()) origRefresh0?.Invoke();
        }

        static void HookRefresh1(ImportAssetOptions opts)
        {
            if (!ShouldAllow("AssetDatabase.Refresh")) return;
            refreshOptsDepth++;
            if (refreshOptsDepth == 1) HotPatch.ActiveBackend.Restore(mRefresh1);
            try { AssetDatabase.Refresh(opts); }
            finally
            {
                refreshOptsDepth--;
                if (refreshOptsDepth == 0 && installed)
                    try { HotPatch.ActiveBackend.Redirect(mRefresh1, hookRefresh1, false); }
                    catch (Exception ex) { LabDebug.Swallow("CompileGuard.RehookRefresh1", ex); }
            }
        }
    }
}
