// BridgeServer.Scheduler.cs — lifecycle, Main Thread command pump, heavy job scheduler, and pause state.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Threading;
using UnityEditor;
using UnityEngine;

namespace UnityLab
{
    [InitializeOnLoad]
    internal static partial class BridgeServer
    {
        const int PortBase = 47100;
        const int PortRange = 800;
        const int MaxTries = 20;
        // clone của Multiplayer Play Mode: bridge.json riêng ở <game>/Library/UnityLab/clones/<id>/, token của project chính (Mppm.cs)
        static readonly string InfoDir = Mppm.IsClone ? Mppm.CloneDir : "Library/UnityLab";
        static readonly string TokenDir = Mppm.MainLabDir;
        const string AssemblyName = "UnityLab.Editor";
        static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(120);
        static readonly TimeSpan HeavyTimeout = TimeSpan.FromMinutes(10);

        // Lệnh nhẹ (status...) chạy ngay ở nhịp kế tiếp. Lệnh nặng của pipeline (POST /cmd: import, bind, chụp...) chỉ chạy khi
        // Editor rảnh (như Bridge.cs): không biên dịch, không import asset, không đang chuyển Play; đang Play thì chỉ lệnh Play cho phép.
        class Job { public string cmd; public Action run; public volatile bool cancelled; }
        static readonly ConcurrentQueue<Action> MainThread = new ConcurrentQueue<Action>();
        // Lệnh nặng chờ: chạy lệnh ĐẦU TIÊN chạy được lúc này, không chỉ lệnh đứng đầu (một lệnh chưa chạy được lúc Play,
        // như menu, không được chặn stop / lệnh khác phía sau). Lệnh đã hết giờ chờ phía HTTP thì bỏ.
        static readonly List<Job> Heavy = new List<Job>();
        static readonly object HeavyLock = new object();
        const string QuitKey = "UnityLab.Quit";
        const string PauseKey = "UnityLab.Paused";
        internal const string PausedMessage = "the user paused UnityLab commands in this Editor; do not retry, ask the user";
        static volatile bool isPaused;
        static bool isBatchMode;
        static int idleDownMin;
        static long lastClientActivityTicks;
        static double nextIdleCheck;
        internal static bool IsPaused => isPaused;

        internal static void TouchClientActivity()
        {
            Interlocked.Exchange(ref lastClientActivityTicks, DateTime.UtcNow.Ticks);
        }

        static int ReadIdleDownMinutes()
        {
            if (!Application.isBatchMode) return 0;
            string raw = Environment.GetEnvironmentVariable("UNITYLAB_IDLE_DOWN_MIN");
            if (string.IsNullOrWhiteSpace(raw)) return 0;
            return int.TryParse(raw.Trim(), out int m) && m > 0 ? m : 0;
        }

        internal static int IdleDownMinutes => isBatchMode ? idleDownMin : 0;

        internal static int IdleRemainingSeconds()
        {
            if (!isBatchMode || idleDownMin <= 0) return -1;
            long elapsed = DateTime.UtcNow.Ticks - Interlocked.Read(ref lastClientActivityTicks);
            long rem = TimeSpan.FromMinutes(idleDownMin).Ticks - elapsed;
            return rem > 0 ? (int)Math.Ceiling(rem / (double)TimeSpan.TicksPerSecond) : 0;
        }
        static bool exitHooked;
        static volatile HttpListener listener;
        static volatile TcpListener binListener;
        static CancellationTokenSource stopCts;
        static int port, binPort;
        static IntPtr mainHwnd;
        static string token;
        static double nextInfoCheck;

        [DllImport("kernel32.dll")] static extern uint GetCurrentThreadId();
        delegate bool EnumThreadWndProc(IntPtr hWnd, IntPtr lParam);
        [DllImport("user32.dll")] static extern bool EnumThreadWindows(uint dwThreadId, EnumThreadWndProc lpfn, IntPtr lParam);
        [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr hWnd);
        [DllImport("user32.dll")] static extern IntPtr GetParent(IntPtr hWnd);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool PostMessageW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

        static void CaptureMainWindow()
        {
            if (isBatchMode || Application.platform != RuntimePlatform.WindowsEditor) return;
            try
            {
                uint tid = GetCurrentThreadId();
                IntPtr found = IntPtr.Zero;
                EnumThreadWindows(tid, (h, _) =>
                {
                    if (IsWindowVisible(h) && GetParent(h) == IntPtr.Zero) { found = h; return false; }
                    return true;
                }, IntPtr.Zero);
                mainHwnd = found;
            }
            catch (Exception ex) { LabDebug.Swallow("BridgeServer.CaptureMainWindow", ex); }
        }

        static void WakeMainThread()
        {
            var h = mainHwnd;
            if (h == IntPtr.Zero) return;
            try { PostMessageW(h, 0u /* WM_NULL */, IntPtr.Zero, IntPtr.Zero); }
            catch (Exception ex) { LabDebug.Swallow("BridgeServer.WakeMainThread", ex); }
        }

        internal static string Token => token; // Mppm.Forward gửi lệnh vá tới clone (cùng token)

        static void ScheduleBatchExit()
        {
            SessionState.SetBool(QuitKey, true);
            if (exitHooked) return;
            exitHooked = true;
            EditorApplication.CallbackFunction tick = null;
            tick = () =>
            {
                if (EditorApplication.isPaused) EditorApplication.isPaused = false;
                if (EditorApplication.isPlaying) { EditorApplication.isPlaying = false; return; }
                if (EditorApplication.isPlayingOrWillChangePlaymode || EditorApplication.isCompiling) return;
                EditorApplication.update -= tick;
                EditorApplication.Exit(0);
            };
            EditorApplication.update += tick;
            EditorApplication.delayCall += () =>
            {
                if (!EditorApplication.isPlaying && !EditorApplication.isPlayingOrWillChangePlaymode && !EditorApplication.isCompiling)
                    EditorApplication.Exit(0);
            };
        }

        static BridgeServer()
        {
            // AssetImportWorker là tiến trình Unity phụ (batchmode) cũng chạy [InitializeOnLoad]: không được mở cổng / ghi đè bridge.json,
            // nếu không lệnh sẽ bị gửi nhầm vào worker (không bao giờ chạy). Biến môi trường được worker thừa hưởng nên phải chặn riêng.
            if (!ShouldRun()) return;
            isBatchMode = Application.isBatchMode;
            idleDownMin = ReadIdleDownMinutes();
            TouchClientActivity();

            // quit gửi ngay trước một lần nạp lại domain (hoặc thoát Play kéo theo biên dịch hoãn) thì delayCall cũ bị xóa: cờ trong SessionState giữ lời hẹn thoát
            if (isBatchMode && SessionState.GetBool(QuitKey, false))
            {
                ScheduleBatchExit();
                return;
            }

            isPaused = SessionState.GetBool(PauseKey, false);
            token = LoadOrCreateToken();
            CaptureMainWindow();
            LoadRequests();
            Start();

            EditorApplication.update += Pump;
            AssemblyReloadEvents.beforeAssemblyReload += Stop;
            EditorApplication.quitting += Stop;
        }

        // Không chạy trong AssetImportWorker, và ở batchmode chỉ khi có UNITYLAB=1 (CI build của game không mở cổng).
        internal static bool ShouldRun()
        {
            if (AssetDatabase.IsAssetImportWorkerProcess() || Array.IndexOf(Environment.GetCommandLineArgs(), "AssetImportWorker") >= 0)
                return false;
            return !Application.isBatchMode || Environment.GetEnvironmentVariable("UNITYLAB") == "1" || Environment.GetEnvironmentVariable("PSD_UI_BRIDGE") == "1"; // PSD_UI_BRIDGE: tên cũ (tới 0.5.0)
        }

        // ---------- Vòng đời ----------

        static void Start()
        {
            RefreshProjectPathOverride();
            int offset = (int)(Fnv1a(RealProjectPath().ToLowerInvariant()) % PortRange);
            for (int i = 0; i < MaxTries; i++)
            {
                int p = PortBase + (offset + i) % PortRange;
                var l = new HttpListener();
                l.Prefixes.Add($"http://127.0.0.1:{p}/");
                try { l.Start(); }
                catch (Exception ex)
                {
                    LabDebug.Swallow("BridgeServer.StartPort", ex);
                    try { l.Close(); } catch (Exception cex) { LabDebug.Swallow("BridgeServer.CloseFailedListener", cex); }
                    continue;
                }

                listener = l;
                stopCts = new CancellationTokenSource();
                port = p;
                StartBinaryListener();
                WriteInfo();
                listener.BeginGetContext(OnContext, listener);
                long nowTicks = DateTime.UtcNow.Ticks;
                Interlocked.Exchange(ref lastPumpTicks, nowTicks);
                Interlocked.Exchange(ref lastBusyTicks, nowTicks);
                SnapshotStatus(force: true);

                if (!SessionState.GetBool("UnityLab.Announced", false))
                {
                    SessionState.SetBool("UnityLab.Announced", true);
                    Debug.Log($"[UnityLab] {UnityLabVersion.Version} listening on 127.0.0.1:{port}");
                }
                return;
            }
            Debug.LogWarning($"[UnityLab] Could not open any port in the range {PortBase}-{PortBase + PortRange - 1}.");
        }

        static void Stop()
        {
            SaveRequests();
            var cts = Interlocked.Exchange(ref stopCts, null);
            try { cts?.Cancel(); } catch (Exception ex) { LabDebug.Swallow("BridgeServer.CancelCts", ex); }
            var bl = binListener;
            binListener = null;
            binPort = 0;
            try { bl?.Stop(); } catch (Exception ex) { LabDebug.Swallow("BridgeServer.StopBinListener", ex); }
            var l = listener;
            listener = null;
            InvalidateStatusCache();
            FlushWaitersOnReload();
            Timer wt;
            lock (WaiterLock) { wt = waiterTimer; waiterTimer = null; }
            try { wt?.Dispose(); } catch (Exception ex) { LabDebug.Swallow("BridgeServer.DisposeWaiterTimer", ex); }
            if (l == null) return;
            try { l.Close(); } catch (Exception ex) { LabDebug.Swallow("BridgeServer.CloseHttpListener", ex); }
        }

        static bool HasPendingWork()
        {
            if (currentCommand != null || !MainThread.IsEmpty) return true;
            lock (HeavyLock)
            {
                for (int i = 0; i < Heavy.Count; i++)
                    if (!Heavy[i].cancelled) return true;
            }
            return false;
        }

        internal static bool IsBusyWithCommand => HasPendingWork();

        static void Pump()
        {
            Interlocked.Exchange(ref lastPumpTicks, DateTime.UtcNow.Ticks);
            Interlocked.Increment(ref pumpCount);
            // bridge.json / token.txt bị xóa (dọn Library, công cụ khác...) khi bridge đang chạy: ghi lại, không thì client không tìm được cổng
            if (listener != null && EditorApplication.timeSinceStartup > nextInfoCheck)
            {
                nextInfoCheck = EditorApplication.timeSinceStartup + 2;
                try
                {
                    if (!System.IO.File.Exists(System.IO.Path.Combine(TokenDir, "token.txt")))
                        AtomicFile.WriteAllText(System.IO.Path.Combine(TokenDir, "token.txt"), token);
                    if (!System.IO.File.Exists(System.IO.Path.Combine(InfoDir, "bridge.json")))
                        WriteInfo();
                    RefreshProjectPathOverride();
                }
                catch (Exception ex) { LabDebug.Swallow("BridgeServer.PumpInfoCheck", ex); }
            }
            bool ranCmd = false;
            var pumpSw = System.Diagnostics.Stopwatch.StartNew();
            for (int n = 0; n < 64 && (n == 0 || pumpSw.ElapsedMilliseconds < 8) && MainThread.TryDequeue(out var action); n++)
            {
                action();
                ranCmd = true;
            }
            // Lệnh nặng không thay đổi trạng thái (tree, get, check, ui, hit, logs...) được gom tối đa trong ngân sách 8 ms;
            // lệnh ghi / import / compile / play vẫn chạy tối đa 1 lệnh mỗi nhịp để Unity có cơ hội xử lý import / chuyển trạng thái.
            for (int hn = 0; hn < 16 && (hn == 0 || pumpSw.ElapsedMilliseconds < 8); hn++)
            {
                Job job = null;
                lock (HeavyLock)
                {
                    Heavy.RemoveAll(j => j.cancelled);
                    int i = Heavy.FindIndex(j => CanRunHeavy(j.cmd));
                    if (i >= 0) { job = Heavy[i]; Heavy.RemoveAt(i); }
                }
                if (job == null) break;
                job.run();
                ranCmd = true;
                if (IsMutatingHeavy(job.cmd)) break;
            }
            PlayKeepLease.Tick();
            int curCF = CompileWatch.Finished, curCS = CompileWatch.Started, curCR = CompileWatch.Requested;
            bool compileCountersChanged = curCF != lastTrackedCompileFinished || curCS != lastTrackedCompileStarted || curCR != lastTrackedCompileRequested;
            if (compileCountersChanged)
            {
                lastTrackedCompileFinished = curCF;
                lastTrackedCompileStarted = curCS;
                lastTrackedCompileRequested = curCR;
            }
            bool pendingWork = HasPendingWork();
            if (ranCmd || CompileWatch.Compiling || EditorApplication.isUpdating || pendingWork || compileCountersChanged)
            {
                Interlocked.Exchange(ref lastBusyTicks, DateTime.UtcNow.Ticks);
                if (isBatchMode) TouchClientActivity();
            }
            if (isBatchMode && idleDownMin > 0 && !exitHooked && EditorApplication.timeSinceStartup > nextIdleCheck)
            {
                nextIdleCheck = EditorApplication.timeSinceStartup + 5;
                if (EditorApplication.isPlaying || EditorApplication.isPlayingOrWillChangePlaymode || HasPendingWork())
                {
                    TouchClientActivity();
                }
                else
                {
                    bool anyWaiter = false;
                    lock (WaiterLock) { anyWaiter = Waiters.Count > 0; }
                    if (anyWaiter)
                    {
                        TouchClientActivity();
                    }
                    else if (DateTime.UtcNow.Ticks - Interlocked.Read(ref lastClientActivityTicks) >= TimeSpan.FromMinutes(idleDownMin).Ticks)
                    {
                        Debug.Log($"[UnityLab] Headless Editor idle for {idleDownMin} min with no commands; shutting down cleanly to release project lock.");
                        HotPatch.QuitDaemon();
                        ScheduleBatchExit();
                        return;
                    }
                }
            }
            bool hasWaiters;
            bool hasActiveWaiters = false;
            lock (WaiterLock)
            {
                hasWaiters = Waiters.Count > 0;
                for (int wi = 0; wi < Waiters.Count; wi++)
                    if (!Waiters[wi].onAnyChange) { hasActiveWaiters = true; break; }
            }
            int curErrSeq = ConsoleLog.ErrorSeq;
            bool errSeqChanged = curErrSeq != lastTrackedErrorSeq;
            if (errSeqChanged) lastTrackedErrorSeq = curErrSeq;
            var prevSnap = lastSnap?.Obj;
            int curAssetsDirty = AssetSync.Watching ? AssetSync.Dirty : -1;
            string curActiveScene = ActiveScenePath();
            bool stateChanged = errSeqChanged || (prevSnap != null && (
                prevSnap.isPaused != EditorApplication.isPaused ||
                prevSnap.isPlaying != EditorApplication.isPlaying ||
                prevSnap.playReady != PlayBackground.Ready ||
                prevSnap.isCompiling != CompileWatch.Compiling ||
                prevSnap.isUpdating != EditorApplication.isUpdating ||
                prevSnap.assetsDirty != curAssetsDirty ||
                !string.Equals(prevSnap.activeScene, curActiveScene, StringComparison.Ordinal)));
            SnapshotStatus(force: hasActiveWaiters || ranCmd || stateChanged); // sau mọi lệnh hoặc khi đổi trạng thái: bản chụp thấy ngay trạng thái mới nhất
            if (hasWaiters) FlushWaiters();
            // Giữ nhịp vòng lặp khi GUI Editor mất focus mà đang có lệnh chờ / long-poll tích cực / vừa bận trong 4 s gần đây (không spin idle vì onAnyChange)
            bool recentlyBusy = DateTime.UtcNow.Ticks - Interlocked.Read(ref lastBusyTicks) < TimeSpan.FromSeconds(4).Ticks;
            if (!isBatchMode && (hasActiveWaiters || pendingWork || recentlyBusy))
                EditorApplication.QueuePlayerLoopUpdate();
        }

        static bool IsMutatingHeavy(string cmd)
        {
            if (string.IsNullOrEmpty(cmd)) return true;
            switch (cmd)
            {
                case "tree":
                case "get":
                case "check":
                case "ui":
                case "hit":
                case "logs":
                case "hotctx":
                case "profile":
                case "watch":
                case "trace":
                case "spy":
                    return false;
                default:
                    return true;
            }
        }

        static bool CanRunHeavy(string cmd)
        {
            if (CompileWatch.Compiling || EditorApplication.isUpdating) return false; // biên dịch bị hoãn tới khi thoát Play: vẫn chạy lệnh
            if (EditorApplication.isPlayingOrWillChangePlaymode && !EditorApplication.isPlaying) return false;
            // menu item chạy được cả lúc Play (công cụ Editor, cheat, kiểm thử)
            return !EditorApplication.isPlaying || PsAssistant.UI.Editor.Play.WhilePlaying(cmd) || Commands.WhilePlaying(cmd) || cmd == "menu";
        }

        static int PendingCount()
        {
            lock (HeavyLock) return Heavy.Count;
        }

        // cho cửa sổ trạng thái (StatusWindow.cs)
        internal static bool Listening => listener != null;
        internal static int Port => port;
        internal static int Pending => PendingCount();

        internal static void SetPaused(bool on)
        {
            isPaused = on;
            SessionState.SetBool(PauseKey, on);
            HotOnSave.Sync();
            CompileGuard.Sync();
            InvalidateStatusCache();
            try { if (listener != null) WriteInfo(); }
            catch (Exception ex) { LabDebug.Swallow("BridgeServer.SetPausedWriteInfo", ex); }
            SnapshotStatus(force: true);
            if (on) FlushWaitersOnPause();
            LabState.Invalidate();
        }

        sealed class RunGate { public int state; } // 0 chờ, 1 đang / đã chạy, 2 phía HTTP bỏ chờ trước khi chạy

        // heavyCmd: null = lệnh nhẹ; khác null = lệnh nặng của pipeline (tên lệnh, để biết có chạy được lúc đang Play không)
        static bool RunOnMainThread(Func<string> f, string heavyCmd, TimeSpan timeout, out string result, out bool failed, ReqEntry req = null, CancellationToken cancelToken = default, Func<int> successCode = null)
        {
            string r = null;
            Exception error = null;
            var done = new ManualResetEventSlim(false); // không Dispose: lệnh có thể chạy xong sau khi đã hết giờ chờ
            var gate = new RunGate();
            Action run = () =>
            {
                // 0 -> 1: bắt đầu chạy. Phía HTTP đã bỏ chờ trước đó (2) thì không chạy nữa
                if (Interlocked.CompareExchange(ref gate.state, 1, 0) != 0) return;
                try { r = f(); }
                catch (Exception e) { error = e; }
                finally
                {
                    // B4: lệnh xong (kể cả sau khi luồng HTTP đã trả 504): ghi kết quả để lần gửi lại cùng mã nhận đúng kết quả này
                    int finalCode = error != null ? 500 : (successCode != null ? successCode() : 200);
                    CompleteRequest(req, finalCode, error != null ? Msg(false, error.Message) : r);
                    done.Set();
                }
            };
            Job job = null;
            if (heavyCmd == null) MainThread.Enqueue(run);
            else lock (HeavyLock) Heavy.Add(job = new Job { cmd = heavyCmd, run = run });
            WakeMainThread();

            bool signalled;
            var tok = cancelToken.CanBeCanceled ? cancelToken : (stopCts?.Token ?? new CancellationToken(true));
            try { signalled = done.Wait(timeout, tok); }
            catch (OperationCanceledException)
            {
                if (job != null)
                {
                    job.cancelled = true;
                    if (Interlocked.CompareExchange(ref gate.state, 2, 0) == 0) DropRequest(req, 503, "the Editor is reloading code");
                }
                else if (Interlocked.CompareExchange(ref gate.state, 2, 0) == 0) DropRequest(req, 503, "the Editor is reloading code");
                result = null;
                failed = true; // 503: đang nạp lại domain
                return false;
            }
            if (!signalled)
            {
                // lệnh nặng chưa chạy thì bỏ khỏi hàng (và khỏi sổ mã: gửi lại thì chạy), đang chạy thì kệ. Lệnh nhẹ vẫn chạy khi luồng
                // chính rảnh (như trước): mã giữ trong sổ để lần gửi lại nhận đúng kết quả đó
                if (job != null)
                {
                    job.cancelled = true;
                    if (Interlocked.CompareExchange(ref gate.state, 2, 0) == 0) DropRequest(req, 504);
                }
                result = null;
                failed = false;
                return false;
            }
            failed = error != null;
            result = failed ? Msg(false, error.Message) : r;
            return true;
        }
    }
}
