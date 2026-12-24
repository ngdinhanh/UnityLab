// BridgeServer.Waiters.cs — long-poll POST /wait queue, ThreadPool response flushing, and /peek diagnostic JSON.
using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Threading;
using System.Threading.Tasks;

namespace UnityLab
{
    internal static partial class BridgeServer
    {
        // Long-poll POST /wait: giữ request không chặn luồng và trả ngay ở nhịp đầu tiên thỏa điều kiện (biên dịch xong, domain mới rảnh, lỗi...)
        // hoặc báo reloading: true ngay trước khi đóng cổng nạp lại domain, thay vì client ngủ 100–200 ms mỗi vòng dò.
        class Waiter
        {
            public HttpListenerContext ctx;
            public long deadlineTicks;
            public long startPump;
            public long finishedIdleTicks;
            public int lastFinished = -1;
            public int sincePid;
            public int sinceDomain = -1;
            public int sinceStarted = -1;
            public int sinceFinished = -1;
            public int sinceRequested = -1;
            public int minPumps;
            public int minIdleMs;
            public bool wantIdle;
            public bool expectCompile;
            public bool wantPlayReady;
            public bool wantHeld;
            public bool wantNotPlaying;
            public bool allowNotPlaying;
            public int minFrame = -1;
            public float minGameTime = float.NaN;
            public string wantScreen;
            public string wantScene;
            public bool wantWatchDone;
            public bool wantTraceDone;
            public bool onAnyChange;
            public int baseDomain = -1;
            public int baseCompileFinished = -1;
            public int baseLogErrors = -1;
            public int basePlaying = -1;
            public int baseCompiling = -1;
            public int baseHasErrors = -1;
            public string baseScene;
            public int done;
        }
        static readonly List<Waiter> Waiters = new List<Waiter>();
        static readonly object WaiterLock = new object();
        static Timer waiterTimer;

        internal static void OnCompileEvent()
        {
            Interlocked.Exchange(ref lastBusyTicks, DateTime.UtcNow.Ticks);
            NotifyWaiters();
        }

        internal static void NotifyWaiters()
        {
            bool hasWaiters;
            lock (WaiterLock) hasWaiters = Waiters.Count > 0;
            if (!hasWaiters) return;
            SnapshotStatus(force: true);
            FlushWaiters();
        }

        static bool MatchSceneName(string activeScene, string want)
        {
            if (string.IsNullOrEmpty(activeScene) || string.IsNullOrEmpty(want)) return false;
            string a = activeScene.Replace('\\', '/');
            string w = want.Replace('\\', '/');
            if (string.Equals(a, w, StringComparison.OrdinalIgnoreCase)) return true;
            string aName = Path.GetFileNameWithoutExtension(a);
            string wName = Path.GetFileNameWithoutExtension(w);
            return string.Equals(aName, wName, StringComparison.OrdinalIgnoreCase) || string.Equals(aName, w, StringComparison.OrdinalIgnoreCase);
        }

        static void CompleteWaiter(Waiter w, string body, int code = 200)
        {
            if (Interlocked.CompareExchange(ref w.done, 1, 0) != 0) return;
            Reply(w.ctx, code, body);
        }

        static void CompleteWaiterAsync(Waiter w, string body, int code = 200)
        {
            if (Interlocked.CompareExchange(ref w.done, 1, 0) != 0) return;
            var ctx = w.ctx;
            Task.Run(() => Reply(ctx, code, body));
        }

        static bool IsWaiterReady(Waiter w, Status st, long curPump)
        {
            if (st == null) return false;
            if (w.onAnyChange)
            {
                if (w.baseDomain >= 0 && st.domain != w.baseDomain) return true;
                if (w.baseCompileFinished >= 0 && st.compileFinished != w.baseCompileFinished) return true;
                if (w.baseLogErrors >= 0 && st.logErrors != w.baseLogErrors) return true;
                if (w.basePlaying >= 0 && (st.isPlaying ? 1 : 0) != w.basePlaying) return true;
                if (w.baseCompiling >= 0 && (st.isCompiling ? 1 : 0) != w.baseCompiling) return true;
                if (w.baseHasErrors >= 0 && (st.hasCompileErrors ? 1 : 0) != w.baseHasErrors) return true;
                if (w.baseScene != null && !string.Equals(st.activeScene ?? "", w.baseScene, StringComparison.Ordinal)) return true;
                return false;
            }
            if (HasPendingWork()) return false;
            if (w.wantWatchDone)
                return !Watch.IsRunning;
            if (w.wantTraceDone)
                return !Trace.IsRunning;
            if (!string.IsNullOrEmpty(w.wantScene))
                return MatchSceneName(st.activeScene, w.wantScene);
            if (w.wantNotPlaying)
                return !st.isPlaying && !st.isCompiling && !st.isUpdating && curPump - w.startPump >= w.minPumps;
            if (w.wantPlayReady)
                return st.isPlaying && !st.isCompiling && !st.isUpdating && st.playReady && (!w.wantHeld || st.held)
                    && (w.minFrame < 0 || st.frame >= w.minFrame) && curPump - w.startPump >= w.minPumps;
            if (!string.IsNullOrEmpty(w.wantScreen))
                return string.Equals(st.screen, w.wantScreen, StringComparison.Ordinal);
            if (w.minFrame >= 0)
                return (w.allowNotPlaying && !st.isPlaying) || st.frame >= w.minFrame;
            if (!float.IsNaN(w.minGameTime))
                return (w.allowNotPlaying && !st.isPlaying) || (st.isPlaying && st.gameTime >= w.minGameTime);
            if (w.sincePid > 0 && st.processId != w.sincePid)
                return curPump >= 1 && !st.isCompiling && !st.isUpdating;
            if (w.wantIdle)
                return curPump >= Math.Max(1L, w.startPump + w.minPumps) && !st.isCompiling && !st.isUpdating;
            if (w.sinceDomain >= 0)
            {
                if (st.domain != w.sinceDomain)
                    return curPump >= 1 && !st.isCompiling && !st.isUpdating;
                if (w.sinceRequested >= 0 && st.compileRequested <= w.sinceRequested) return false;
                if (st.isCompiling || st.isUpdating) { w.finishedIdleTicks = 0; return false; }
                if (w.lastFinished != st.compileFinished) { w.lastFinished = st.compileFinished; w.finishedIdleTicks = 0; }
                bool started = w.sinceStarted >= 0 && st.compileStarted > w.sinceStarted;
                bool finished = w.sinceFinished >= 0 && st.compileFinished > w.sinceFinished;
                // Lỗi mới của chính lượt biên dịch này: trả ngay 0 ms. Nếu chỉ còn cờ scriptCompilationFailed của lần lỗi trước
                // (Unity chưa kịp xóa tại thời điểm compilationFinished nổ ngay trước khi nạp lại domain), chờ ngắn 400 ms để
                // AssemblyReloadEvents.beforeAssemblyReload kịp chạy thay vì báo nhầm lỗi cũ.
                if (finished && st.compileErrors != null && st.compileErrors.Length > 0) return true;
                if (st.compileDeferred) return true;
                int holdMs = (finished && st.hasCompileErrors) ? 400 : (started || finished || w.expectCompile) ? 3000 : w.minIdleMs;
                if (holdMs > 0)
                {
                    // Dùng lastBusyTicks toàn server thay vì bộ đếm riêng của từng POST /wait: client gọi nhiều lát 1,5 s liên tiếp
                    // vẫn tích lũy đủ thời gian rảnh liên tục (holdMs = 3000 ms) thay vì đặt lại về 0 mỗi lát.
                    long now = DateTime.UtcNow.Ticks;
                    long busyAt = Interlocked.Read(ref lastBusyTicks);
                    if (busyAt <= 0)
                    {
                        if (w.finishedIdleTicks == 0) w.finishedIdleTicks = now;
                        busyAt = w.finishedIdleTicks;
                    }
                    return now - busyAt >= TimeSpan.FromMilliseconds(holdMs).Ticks && curPump - w.startPump >= Math.Max(1, w.minPumps);
                }
                return curPump - w.startPump >= Math.Max(1, w.minPumps);
            }
            return curPump - w.startPump >= Math.Max(1, w.minPumps);
        }

        static void FlushWaiters()
        {
            var snap = lastSnap;
            if (snap == null) return;
            var st = snap.Obj;
            var json = snap.Json;
            long curPump = Interlocked.Read(ref pumpCount);
            List<Waiter> ready = null;
            lock (WaiterLock)
            {
                for (int i = Waiters.Count - 1; i >= 0; i--)
                {
                    if (IsWaiterReady(Waiters[i], st, curPump))
                    {
                        (ready ?? (ready = new List<Waiter>())).Add(Waiters[i]);
                        Waiters.RemoveAt(i);
                    }
                }
            }
            if (ready == null) return;
            string body = $"{{\"ok\":true,\"ready\":true,\"status\":{json}}}";
            // Đẩy việc ghi mạng + đóng OutputStream ra khỏi Main Thread lên ThreadPool
            var claimed = new List<Waiter>(ready.Count);
            foreach (var w in ready)
                if (Interlocked.CompareExchange(ref w.done, 1, 0) == 0) claimed.Add(w);
            if (claimed.Count == 0) return;
            Task.Run(() =>
            {
                for (int i = 0; i < claimed.Count; i++) Reply(claimed[i].ctx, 200, body);
            });
        }

        static string PausedReplyJson() =>
            "{\"ok\":false,\"code\":\"paused\",\"paused\":true,\"error\":\"" + PausedMessage + "\",\"message\":\"" + PausedMessage + "\"}";

        static void FlushWaitersOnPause()
        {
            List<Waiter> list = null;
            lock (WaiterLock)
            {
                if (Waiters.Count > 0) { list = new List<Waiter>(Waiters); Waiters.Clear(); }
            }
            if (list == null) return;
            string body = PausedReplyJson();
            var claimed = new List<Waiter>(list.Count);
            foreach (var w in list)
                if (Interlocked.CompareExchange(ref w.done, 1, 0) == 0) claimed.Add(w);
            if (claimed.Count == 0) return;
            Task.Run(() =>
            {
                for (int i = 0; i < claimed.Count; i++) Reply(claimed[i].ctx, 423, body);
            });
        }

        static void FlushWaitersOnReload()
        {
            List<Waiter> list = null;
            lock (WaiterLock)
            {
                if (Waiters.Count > 0) { list = new List<Waiter>(Waiters); Waiters.Clear(); }
            }
            if (list == null) return;
            string body = $"{{\"ok\":true,\"reloading\":true,\"processId\":{SelfPid},\"domain\":{CompileWatch.Domain}}}";
            var tasks = new List<Task>(list.Count);
            foreach (var w in list)
            {
                if (Interlocked.CompareExchange(ref w.done, 1, 0) != 0) continue;
                var ctx = w.ctx;
                tasks.Add(Task.Run(() =>
                {
                    try { ctx.Response.KeepAlive = false; }
                    catch (Exception ex) { LabDebug.Swallow("BridgeServer.ReloadKeepAlive", ex); }
                    Reply(ctx, 200, body);
                }));
            }
            if (tasks.Count > 0)
            {
                try { Task.WhenAll(tasks).Wait(250); }
                catch (Exception ex) { LabDebug.Swallow("BridgeServer.FlushWaitersOnReloadWait", ex); }
            }
        }

        static void OnWaiterTimer(object _)
        {
            long now = DateTime.UtcNow.Ticks;
            List<Waiter> expired = null;
            lock (WaiterLock)
            {
                for (int i = Waiters.Count - 1; i >= 0; i--)
                {
                    if (now >= Waiters[i].deadlineTicks)
                    {
                        (expired ?? (expired = new List<Waiter>())).Add(Waiters[i]);
                        Waiters.RemoveAt(i);
                    }
                }
                if (Waiters.Count == 0 && waiterTimer != null)
                {
                    try { waiterTimer.Dispose(); }
                    catch (Exception ex) { LabDebug.Swallow("BridgeServer.WaiterTimerDispose", ex); }
                    waiterTimer = null;
                }
            }
            if (expired == null) return;
            string body = BuildPeekJson("\"timeout\":true,");
            foreach (var w in expired) CompleteWaiter(w, body);
        }

        static void EnqueueWaiter(HttpListenerContext ctx, string input)
        {
            var d = string.IsNullOrWhiteSpace(input) ? null : PsAssistant.UI.Editor.Json.Parse(input) as Dictionary<string, object>;
            int timeoutMs = Math.Max(50, Math.Min(60000, IntArg(d, "timeoutMs", 1500)));
            long now = DateTime.UtcNow.Ticks;
            Interlocked.Exchange(ref statusWantedUntil, now + TimeSpan.FromSeconds(10).Ticks);
            long curPump = Interlocked.Read(ref pumpCount);
            var w = new Waiter
            {
                ctx = ctx,
                deadlineTicks = now + TimeSpan.FromMilliseconds(timeoutMs).Ticks,
                startPump = curPump,
                sincePid = IntArg(d, "sincePid", 0),
                sinceDomain = IntArg(d, "sinceDomain", -1),
                sinceStarted = IntArg(d, "sinceStarted", -1),
                sinceFinished = IntArg(d, "sinceFinished", -1),
                sinceRequested = IntArg(d, "sinceRequested", -1),
                minPumps = Math.Max(0, IntArg(d, "minPumps", 0)),
                minIdleMs = Math.Max(0, IntArg(d, "minIdleMs", 0)),
                wantIdle = BoolArg(d, "wantIdle", false),
                expectCompile = BoolArg(d, "expectCompile", false),
                wantPlayReady = BoolArg(d, "wantPlayReady", false),
                wantHeld = BoolArg(d, "wantHeld", false),
                wantNotPlaying = BoolArg(d, "wantNotPlaying", false),
                allowNotPlaying = BoolArg(d, "allowNotPlaying", false),
                minFrame = IntArg(d, "minFrame", -1),
                minGameTime = FloatArg(d, "minGameTime", float.NaN),
                wantScreen = StrArg(d, "wantScreen"),
                wantScene = StrArg(d, "wantScene"),
                wantWatchDone = BoolArg(d, "wantWatchDone", false),
                wantTraceDone = BoolArg(d, "wantTraceDone", false),
                onAnyChange = BoolArg(d, "onAnyChange", false),
                baseDomain = IntArg(d, "baseDomain", -1),
                baseCompileFinished = IntArg(d, "baseCompileFinished", -1),
                baseLogErrors = IntArg(d, "baseLogErrors", -1),
                basePlaying = d != null && d.ContainsKey("basePlaying") ? (BoolArg(d, "basePlaying") ? 1 : 0) : -1,
                baseCompiling = d != null && d.ContainsKey("baseCompiling") ? (BoolArg(d, "baseCompiling") ? 1 : 0) : -1,
                baseHasErrors = d != null && d.ContainsKey("baseHasErrors") ? (BoolArg(d, "baseHasErrors") ? 1 : 0) : -1,
                baseScene = StrArg(d, "baseScene"),
            };
            var snap = lastSnap;
            var st = snap?.Obj;
            var json = snap?.Json;
            bool fresh = snap != null && now - snap.AtTicks < TimeSpan.FromMilliseconds(120).Ticks;
            if (fresh && w.minPumps == 0 && (w.minIdleMs == 0 || (st != null && w.sinceDomain >= 0 && st.domain != w.sinceDomain)) && IsWaiterReady(w, st, curPump))
            {
                CompleteWaiter(w, $"{{\"ok\":true,\"ready\":true,\"status\":{json}}}");
                return;
            }
            lock (WaiterLock)
            {
                if (listener == null)
                {
                    CompleteWaiter(w, $"{{\"ok\":true,\"reloading\":true,\"processId\":{SelfPid},\"domain\":{CompileWatch.Domain}}}");
                    return;
                }
                Waiters.Add(w);
                if (waiterTimer == null) waiterTimer = new Timer(OnWaiterTimer, null, 100, 100);
            }
        }

        static string BuildPeekJson(string extra = "")
        {
            long pump = Interlocked.Read(ref lastPumpTicks);
            long lagMs = pump > 0 ? Math.Max(0L, (DateTime.UtcNow.Ticks - pump) / TimeSpan.TicksPerMillisecond) : -1L;
            long impAgo = ImportActivityAgoMs();
            bool recentImport = impAgo >= 0 && impAgo < 15000 && lagMs > 1000;
            var snap = lastSnap;
            var st = snap?.Obj;
            string cur = currentCommand;
            string curJson = cur == null ? "null" : PsAssistant.UI.Editor.Json.Write(cur);
            int dom = st != null ? st.domain : CompileWatch.Domain;
            string B(bool v) => v ? "true" : "false";
            return $"{{\"ok\":true,{extra}\"processId\":{SelfPid},\"domain\":{dom},\"stalledMs\":{lagMs},\"mainThreadLagMs\":{lagMs}," +
                   $"\"importActivityAgoMs\":{impAgo},\"pendingCommands\":{PendingCount()},\"currentCommand\":{curJson}," +
                   $"\"isCompiling\":{B(st != null && st.isCompiling)},\"compileDeferred\":{B(st != null && st.compileDeferred)}," +
                   $"\"isUpdating\":{B((st != null && st.isUpdating) || recentImport)},\"isPlaying\":{B(st != null && st.isPlaying)}," +
                   $"\"keptPlayLeaseMs\":{PlayKeepLease.RemainingMs()}," +
                   $"\"lastStatus\":{snap?.Json ?? "null"}}}";
        }
    }
}
