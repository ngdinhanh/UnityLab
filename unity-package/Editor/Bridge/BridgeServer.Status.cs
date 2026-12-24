// BridgeServer.Status.cs — Status/Info DTOs, snapshot cache, bridge.json/token.txt I/O, menu items, and argument helpers.
using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using UnityEditor;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace UnityLab
{
    internal static partial class BridgeServer
    {
        // status trả ngay từ luồng HTTP: lệnh lên luồng chính phải chờ nhịp update kế tiếp (~16 ms, đo median 19 ms) trong khi dựng status
        // chưa tới 1 ms; client gọi status trước mỗi compile / tự áp. Trong 10 s sau lần hỏi gần nhất, mỗi nhịp dựng sẵn một bản chụp (cũ
        // nhất ~1 nhịp, như chờ nhịp kế tiếp); không có bản đủ mới (vừa nạp domain, lâu không hỏi) thì đi đường cũ qua luồng chính.
        // Đóng gói bất biến trong StatusSnap để luồng HTTP đọc nhất quán Obj + Json + AtTicks, không bị xé giữa hai bản chụp.
        sealed class StatusSnap
        {
            public readonly Status Obj;
            public readonly string Json;
            public readonly long AtTicks;
            public readonly bool Wanted;
            public readonly int LogEventSeq;
            public StatusSnap(Status obj, string json, long atTicks, bool wanted, int logEventSeq)
            { Obj = obj; Json = json; AtTicks = atTicks; Wanted = wanted; LogEventSeq = logEventSeq; }
        }
        static volatile StatusSnap lastSnap;
        static volatile string currentCommand; // lệnh đang thực thi trên luồng chính (null: không có)
        static readonly int SelfPid = System.Diagnostics.Process.GetCurrentProcess().Id;
        static long statusWantedUntil, lastPumpTicks, lastBusyTicks, lastImportTicks, pumpCount; // DateTime.UtcNow.Ticks / nhịp Pump (Interlocked)
        static int lastTrackedCompileFinished = -1, lastTrackedCompileStarted = -1, lastTrackedCompileRequested = -1, lastTrackedErrorSeq = -1;

        internal static void OnImportActivity()
        {
            Interlocked.Exchange(ref lastImportTicks, DateTime.UtcNow.Ticks);
        }

        internal static long ImportActivityAgoMs()
        {
            long imp = Interlocked.Read(ref lastImportTicks);
            return imp > 0 ? Math.Max(0L, (DateTime.UtcNow.Ticks - imp) / TimeSpan.TicksPerMillisecond) : -1L;
        }

        static void InvalidateStatusCache()
        {
            var prev = lastSnap;
            if (prev != null) lastSnap = new StatusSnap(prev.Obj, prev.Json, 0, false, -1);
        }

        static bool FreshStatus(out string json)
        {
            long now = DateTime.UtcNow.Ticks;
            Interlocked.Exchange(ref statusWantedUntil, now + TimeSpan.FromSeconds(10).Ticks);
            var snap = lastSnap;
            if (snap != null && snap.Wanted && snap.LogEventSeq == ConsoleLog.EventSeq && now - snap.AtTicks < TimeSpan.FromMilliseconds(100).Ticks)
            {
                json = snap.Json;
                return true;
            }
            json = null;
            return false;
        }

        static void SnapshotStatus(bool force = false)
        {
            long now = DateTime.UtcNow.Ticks;
            bool wanted = force || now <= Interlocked.Read(ref statusWantedUntil);
            var prev = lastSnap;
            long ageTicks = prev != null ? now - prev.AtTicks : long.MaxValue;
            // FreshStatus chấp nhận bản chụp <= 100 ms: tiết lưu 16 ms khi đang hoạt động (!force) và 1 s khi rảnh, còn sau lệnh / đổi trạng thái thì force = true
            if (!force && prev != null && prev.LogEventSeq == ConsoleLog.EventSeq && ageTicks < TimeSpan.FromMilliseconds(wanted ? 16 : 1000).Ticks) return;
            try
            {
                int logSeqBefore = ConsoleLog.EventSeq;
                var st = BuildStatus();
                var json = JsonUtility.ToJson(st);
                if (json.IndexOf("codeVersion", StringComparison.Ordinal) < 0) return;
                lastSnap = new StatusSnap(st, json, DateTime.UtcNow.Ticks, wanted, logSeqBefore);
            }
            catch (Exception ex) { LabDebug.Swallow("BridgeServer.SnapshotStatus", ex); }
        }

        // codeVersion: phiên bản đã biên dịch vào assembly đang chạy (đổi sau khi biên dịch + domain reload thành công).
        // packageVersion: phiên bản trong package.json mà Package Manager thấy (đổi ngay khi resolve, kể cả khi code mới lỗi).
        [Serializable]
        class Status
        {
            public bool ok = true;
            public string codeVersion;
            public string packageVersion;
            public string unityVersion;
            public string projectPath;
            public int processId;
            public bool batchMode;
            public bool isCompiling;
            public bool compileDeferred;  // đang Play, code đổi nhưng Unity hoãn biên dịch tới khi thoát Play (CompileWatch.Deferred)
            public bool isUpdating;
            public bool isPlaying;
            public bool hasCompileErrors;
            public string[] compileErrors;
            public int compileWarnings;
            public int domain;          // đổi sau mỗi lần nạp domain: code mới đã chạy
            public int compileStarted;  // số lần biên dịch bắt đầu / xong trong phiên Editor
            public int assembliesCompiled;
            public int compileFinished;
            public int compileRequested; // số lệnh compile đã chạy Refresh (biên dịch nền: lệnh đã tới Unity)
            public bool isFocused;      // cửa sổ Editor có đang active không (chẩn đoán kẹt Auto Refresh / focus)
            public bool willChangePlaymode; // đang chuyển vào / ra Play mà chưa xong
            public bool autoRefreshHeld; // DisallowAutoRefresh của HotOnSave đang bật
            public bool compileGuard;    // CompileGuard đang chặn plugin tự kích Refresh / RequestScriptCompilation
            public int compileGuardBlocked; // số lần gọi Refresh / RequestScriptCompilation từ script plugin bị chặn trong domain này
            public int hotApplied;       // số hàm đang vá nóng trong domain này (client: compile --no-hot gỡ bản vá mà khỏi hỏi hotctx)
            public int hotMessages;      // số Unity message mới đang chạy qua NewMessages (client: 0 thì được đẩy thẳng ULB1 không cần gọi hotmessages)
            public int logCount;         // tổng số dòng trong Unity Console hiện tại
            public int logErrors;        // số dòng lỗi/exception/assert trong Unity Console hiện tại
            public int logEventSeq;      // bộ đếm đơn điệu tăng mỗi khi có log mới (không giảm khi Clear Console)
            public bool messageDriver;   // bridge gọi được Unity message mới của bản vá (NewMessages.cs): daemon cho thêm Update / Start...
            public bool messageProxies;  // ... và mọi message khác (vòng đời theo enabled, va chạm / OnGUI... qua proxy ẩn)
            public int lastCompileMs;
            public int pendingCommands;
            public string codeOptimization; // Debug / Release: Release thì JIT inline hàm ngắn, vá nóng chỉ áp hàm không bị inline
            public bool playReady;      // đã vào Play hẳn (scene đã tải); isPlaying bật từ lúc bắt đầu chuyển
            public bool isPaused;
            public bool paused;         // công tắc Pause AI commands của UnityLab đang bật
            public int frame;           // Time.frameCount: chờ N frame lúc Play
            public string screen;       // Screen.width x height (chạy ẩn mặc định 640x480; gamesize đổi sau vài khung hình)
            public float gameTime;      // Time.time lúc Play: chờ theo giây thời gian game (time fixed: nhanh hơn thời gian thực)
            public float captureDeltaTime; // > 0: mỗi khung hình tiến đúng chừng đó giây game (time fixed)
            public bool held;           // time { hold }: game đứng yên giữa các lệnh, chỉ chạy đúng số khung một lệnh cần (Core/Hold.cs)
            public float timeScale;     // Time.timeScale lúc Play (wait seconds kẹt vì 0: báo rõ)
            public int keptRunning;     // số lần KeepRunning trả lại timeScale game tự đặt 0 khi Editor mất focus (scenario)
            public int assetsDirty;     // số file tài nguyên (không phải .cs) đổi trên đĩa từ lần assetsync trước (AssetSync.cs); -1: không theo dõi được
            public string assetWatch;   // native (ReadDirectoryChangesW, báo ngay) | managed (FileSystemWatcher của Mono, trễ tới ~1 s) | off
            public int keptPlayLeaseMs; // > 0: số ms còn lại trước khi Play do scenario giữ tự thoát nếu không có lệnh UnityLab
            public int idleDownMin;     // > 0: headless Editor tự thoát sau N phút rảnh để trả khóa project
            public int idleRemainingSec; // >= 0: số giây còn lại trước khi headless Editor tự thoát (-1: không bật)
            public string activeScene;  // scene đang hoạt động (đường dẫn hoặc tên)
            public string[] caps;       // năng lực giao thức v2 bridge hỗ trợ (client bật fast-path theo cờ này, vẫn tương thích bridge 0.6.0)
        }

        static readonly string[] BridgeCaps = { "batch", "wait2", "wait3", "wait4", "ctxDelta", "hit", "shot2", "bin1", "bin2", "rpc1" };

        static string ActiveScenePath()
        {
            var sc = SceneManager.GetActiveScene();
            return !string.IsNullOrEmpty(sc.path) ? sc.path : (sc.name ?? "");
        }

        static int HotApplied() => HotPatch.AppliedCount;

        static Status BuildStatus()
        {
            ConsoleLog.QuickStats(out int curLogCount, out int curLogErrors);
            return new Status
            {
                codeVersion = UnityLabVersion.Version,
                packageVersion = PackageVersion(),
                unityVersion = Application.unityVersion,
                projectPath = ProjectPath(),
                processId = SelfPid,
                batchMode = Application.isBatchMode,
                isCompiling = CompileWatch.Compiling,
                compileDeferred = CompileWatch.Deferred,
                isUpdating = EditorApplication.isUpdating,
                isPlaying = EditorApplication.isPlaying,
                hasCompileErrors = EditorUtility.scriptCompilationFailed || CompileWatch.Errors.Count > 0,
                compileErrors = CompileWatch.Errors.ToArray(),
                compileWarnings = CompileWatch.Warnings,
                domain = CompileWatch.Domain,
                compileStarted = CompileWatch.Started,
                assembliesCompiled = CompileWatch.Assemblies,
                compileFinished = CompileWatch.Finished,
                compileRequested = CompileWatch.Requested,
                isFocused = UnityEditorInternal.InternalEditorUtility.isApplicationActive,
                willChangePlaymode = EditorApplication.isPlayingOrWillChangePlaymode && !EditorApplication.isPlaying,
                autoRefreshHeld = HotOnSave.AutoRefreshHeld,
                compileGuard = CompileGuard.Active,
                compileGuardBlocked = CompileGuard.BlockedCount,
                hotApplied = HotApplied(),
                hotMessages = NewMessages.ActiveCount,
                logCount = curLogCount,
                logErrors = curLogErrors,
                logEventSeq = ConsoleLog.EventSeq,
                messageDriver = true,
                messageProxies = true,
                lastCompileMs = CompileWatch.LastMs,
                pendingCommands = PendingCount(),
                codeOptimization = UnityEditor.Compilation.CompilationPipeline.codeOptimization.ToString(),
                playReady = PlayBackground.Ready,
                isPaused = EditorApplication.isPaused,
                paused = isPaused,
                frame = Time.frameCount,
                screen = Screen.width + "x" + Screen.height,
                gameTime = EditorApplication.isPlaying ? Time.time : 0f,
                captureDeltaTime = Time.captureDeltaTime,
                held = Hold.On,
                timeScale = EditorApplication.isPlaying ? Time.timeScale : 1f,
                keptRunning = KeepRunning.Count,
                assetsDirty = AssetSync.Watching ? AssetSync.Dirty : -1,
                assetWatch = AssetSync.Mode,
                keptPlayLeaseMs = PlayKeepLease.RemainingMs(),
                idleDownMin = IdleDownMinutes,
                idleRemainingSec = IdleRemainingSeconds(),
                activeScene = ActiveScenePath(),
                caps = BridgeCaps,
            };
        }

        // ---------- Menu ----------

        const string PauseMenuPath = "Tools/UnityLab/Pause AI Commands";

        [MenuItem(PauseMenuPath, priority = 15)]
        internal static void TogglePauseMenu()
        {
            if (Application.isBatchMode) return;
            SetPaused(!isPaused);
        }

        [MenuItem(PauseMenuPath, validate = true)]
        static bool ValidatePauseMenu()
        {
            Menu.SetChecked(PauseMenuPath, isPaused);
            return !Application.isBatchMode;
        }

        [MenuItem("Tools/UnityLab/Show Status")]
        internal static void ShowStatus()
        {
            string where = listener != null ? $"127.0.0.1:{port}" : "no port open";
            Debug.Log($"[UnityLab] {where}\n{JsonUtility.ToJson(BuildStatus(), true)}");
        }

        [MenuItem("Tools/UnityLab/Restart")]
        internal static void Restart()
        {
            if (!ShouldRun()) return; // không bao giờ mở cổng khi chưa có token (worker / batchmode không bật bridge)
            Stop();
            Start();
        }

        // ---------- Tiện ích ----------

        [Serializable]
        class Info
        {
            public int port;
            public int binPort;
            public int binVer;
            public int processId;
            public string codeVersion;
            public string unityVersion;
            public string startedAtUtc;
            public bool paused;
        }

        static void WriteInfo()
        {
            Directory.CreateDirectory(InfoDir);
            var info = new Info
            {
                port = port,
                binPort = binPort,
                binVer = binPort > 0 ? 2 : 0,
                processId = SelfPid,
                codeVersion = UnityLabVersion.Version,
                unityVersion = Application.unityVersion,
                startedAtUtc = DateTime.UtcNow.ToString("o"),
                paused = isPaused,
            };
            AtomicFile.WriteAllText(Path.Combine(InfoDir, "bridge.json"), JsonUtility.ToJson(info, true)); // client đọc cùng lúc: không bao giờ thấy file rỗng
        }

        static string LoadOrCreateToken()
        {
            string file = Path.Combine(TokenDir, "token.txt");
            if (File.Exists(file))
            {
                string t = File.ReadAllText(file).Trim();
                if (t.Length >= 32) return t;
            }
            var bytes = new byte[16];
            using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(bytes);
            string tok = BitConverter.ToString(bytes).Replace("-", "").ToLowerInvariant();
            AtomicFile.WriteAllText(file, tok);
            return tok;
        }

        static string cachedRealProjectPath, cachedPackageVersion;
        static volatile string projectPathOverride;

        static void RefreshProjectPathOverride()
        {
            try
            {
                string f = Path.Combine(InfoDir, "project-path.txt");
                string v = File.Exists(f) ? File.ReadAllText(f).Trim().Replace('\\', '/').TrimEnd('/') : null;
                projectPathOverride = string.IsNullOrEmpty(v) ? null : v;
            }
            catch (Exception ex) { LabDebug.Swallow("BridgeServer.RefreshProjectPathOverride", ex); projectPathOverride = null; }
        }

        // nhớ lại: Application.dataPath chỉ gọi được trên luồng chính, mà đường dẫn này còn được đọc từ luồng HTTP (/peek)
        static string RealProjectPath() =>
            cachedRealProjectPath ?? (cachedRealProjectPath = Path.GetFullPath(Path.Combine(Application.dataPath, "..")).Replace('\\', '/').TrimEnd('/'));

        static string ProjectPath() => projectPathOverride ?? RealProjectPath();

        // Chỉ có giá trị khi bridge được cài dạng UPM package; cài vào Assets/ thì là "assets".
        static string PackageVersion() =>
            cachedPackageVersion ?? (cachedPackageVersion = UnityEditor.PackageManager.PackageInfo.FindForAssembly(typeof(BridgeServer).Assembly)?.version ?? "assets");

        // Băm ổn định giữa các tiến trình (string.GetHashCode bị ngẫu nhiên hóa trên CoreCLR).
        static uint Fnv1a(string s)
        {
            unchecked
            {
                uint h = 2166136261;
                foreach (byte b in Encoding.UTF8.GetBytes(s)) { h ^= b; h *= 16777619; }
                return h;
            }
        }

        static int IntArg(Dictionary<string, object> d, string k, int def)
        {
            if (d == null || !d.TryGetValue(k, out var v) || v == null) return def;
            try { return Convert.ToInt32(v, System.Globalization.CultureInfo.InvariantCulture); }
            catch (Exception ex) { LabDebug.Swallow("BridgeServer.IntArg", ex); return def; }
        }

        static bool BoolArg(Dictionary<string, object> d, string k, bool def = false)
        {
            if (d == null || !d.TryGetValue(k, out var v) || v == null) return def;
            return v is bool b ? b : string.Equals(v.ToString(), "true", StringComparison.OrdinalIgnoreCase);
        }

        static float FloatArg(Dictionary<string, object> d, string k, float def)
        {
            if (d == null || !d.TryGetValue(k, out var v) || v == null) return def;
            try { return Convert.ToSingle(v, System.Globalization.CultureInfo.InvariantCulture); }
            catch (Exception ex) { LabDebug.Swallow("BridgeServer.FloatArg", ex); return def; }
        }

        static string StrArg(Dictionary<string, object> d, string k)
        {
            if (d == null || !d.TryGetValue(k, out var v) || v == null) return null;
            return v.ToString();
        }
    }

    // Hook nhẹ cập nhật mốc import khi Unity chạy AssetDatabase bulk import (chặn EditorApplication.update nhiều chục giây)
    internal sealed class BridgeImportActivityHook : AssetPostprocessor
    {
        void OnPreprocessAsset() => BridgeServer.OnImportActivity();

        static void OnPostprocessAllAssets(string[] importedAssets, string[] deletedAssets, string[] movedAssets, string[] movedFromAssetPaths)
        {
            BridgeServer.OnImportActivity();
        }
    }
}
