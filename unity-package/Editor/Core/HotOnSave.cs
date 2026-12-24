// "Hot reload on save" cho người dùng Editor có giao diện (cửa sổ UnityLab -> Settings): lưu file .cs là code mới chạy ngay, không chờ
// Unity biên dịch đủ. Bật thì:
//   - tắt Auto Refresh của RIÊNG Editor này bằng AssetDatabase.DisallowAutoRefresh (bộ đếm trong tiến trình Unity, không đổi EditorPrefs
//     kAutoRefresh dùng chung: Editor khác đang mở project khác không bị ảnh hưởng; Unity tắt là hết). Bật lại khi tắt tùy chọn.
//   - mở tiến trình `node tools/unitylab.mjs watch --game <project> --pid <Unity>`: theo dõi .cs / asmdef, chờ file yên rồi compile như agent
//     (vá nóng, không được thì biên dịch đủ như Auto Refresh). Kết quả vào nhật ký của cửa sổ UnityLab.
//   - file KHÔNG phải script (ảnh, prefab, scene...) đổi từ ngoài: Unity vẫn nhập ngay (ImportAsset từng file), như Auto Refresh.
// Số lần đã gọi DisallowAutoRefresh giữ ở SessionState (bộ đếm native sống qua domain reload, biến static thì không).
using System;
using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEngine;

namespace UnityLab
{
    [InitializeOnLoad]
    public static class HotOnSave
    {
        const string Pref = "UnityLab.HotOnSave";          // theo project (LabState.Pref ghép tên project)
        const string Held = "UnityLab.HotOnSave.Held";      // SessionState: số lần DisallowAutoRefresh của bridge trong tiến trình này
        static FileSystemWatcher assets;
        static bool subscribedToAssetSync;
        static readonly HashSet<string> pending = new HashSet<string>();
        static double nextCheck;
        static bool ticking;

        // khóa theo project: băm ổn định (string.GetHashCode bị ngẫu nhiên hóa trên CoreCLR -> tùy chọn sẽ mất mỗi lần mở Unity)
        static string Key => Pref + "." + AtomicFile.StableHash(Application.dataPath);
        static string LegacyKey => Pref + "." + Application.dataPath.GetHashCode().ToString("x"); // tới 0.9.7 (Mono: ổn định)
        public static bool Enabled
        {
            get
            {
                string k = Key;
                if (EditorPrefs.HasKey(k)) return EditorPrefs.GetBool(k, false);
                string old = LegacyKey;
                if (!EditorPrefs.HasKey(old)) return false;
                bool v = EditorPrefs.GetBool(old, false);
                EditorPrefs.SetBool(k, v);
                EditorPrefs.DeleteKey(old);
                return v;
            }
        }
        public static bool Watching => WatcherPid() > 0;
        public static string LastError;

        static HotOnSave()
        {
            if (!BridgeServer.ShouldRun()) return;
            // batchmode mặc định tắt HotOnSave: khỏi xếp delayCall + update vô ích sau mỗi lần nạp domain (trừ khi đang giữ cờ từ selftest)
            if (Application.isBatchMode && SessionState.GetInt(Held, 0) <= 0 && !SessionState.GetBool("UnityLab.HotOnSave.AllowBatch", false)) return;
            EditorApplication.delayCall += Sync;
            EditorApplication.quitting += () => { if (Enabled) StopWatcher(); };
            // FileSystemWatcher của domain cũ không được sống sót qua nạp lại domain (luồng / callback trỏ vào domain đã gỡ); domain mới tự mở lại
            AssemblyReloadEvents.beforeAssemblyReload += DisposeAssetWatcher;
        }

        static void DisposeAssetWatcher()
        {
            if (subscribedToAssetSync)
            {
                AssetSync.OnAssetChanged -= Queue;
                subscribedToAssetSync = false;
            }
            var w = assets;
            assets = null;
            if (w == null) return;
            try { w.EnableRaisingEvents = false; } catch (Exception ex) { LabDebug.Swallow("HotOnSave.DisposeDisable", ex); }
            try { w.Dispose(); } catch (Exception ex) { LabDebug.Swallow("HotOnSave.DisposeWatcher", ex); }
        }

        // bật / tắt (cửa sổ UnityLab, selftest)
        public static void Set(bool on)
        {
            EditorPrefs.SetBool(Key, on);
            Sync();
        }

        internal static void Sync()
        {
            // Editor chạy ẩn do AI điều khiển: agent tự gọi compile; selftest bật được bằng Set(true) (SessionState ép)
            // clone của Multiplayer Play Mode: Editor chính vá khi lưu rồi gửi bản vá sang (Mppm.cs), clone không tự vá
            // Khi người dùng bật "Pause AI commands": nhả DisallowAutoRefresh và dừng watch để Unity tự Auto Refresh như thường; tiếp tục thì lấy lại.
            bool on = Enabled && !BridgeServer.IsPaused && !Mppm.IsClone && (!Application.isBatchMode || SessionState.GetBool("UnityLab.HotOnSave.AllowBatch", false));
            int held = SessionState.GetInt(Held, 0);
            if (on && held == 0) { AssetDatabase.DisallowAutoRefresh(); SessionState.SetInt(Held, 1); }
            if (!on && held > 0) { for (int i = 0; i < held; i++) AssetDatabase.AllowAutoRefresh(); SessionState.SetInt(Held, 0); }
            if (on) { StartWatcher(); WatchAssets(true); }
            else { StopWatcher(); WatchAssets(false); }
        }

        public static bool AutoRefreshHeld => SessionState.GetInt(Held, 0) > 0;

        // ---------- tiến trình watch ----------
        const string SpawnedPidKey = "UnityLab.HotOnSave.SpawnedPid";
        const string SpawnedStartKey = "UnityLab.HotOnSave.SpawnedStart";
        const string VerifiedCmdPrefix = "UnityLab.HotOnSave.Verified.";
        static string LockFile => Path.Combine("Library", "UnityLab", "watch.json");

        static int cachedVerifiedPid;
        static long cachedVerifiedStartTicks;
        static bool cachedVerifiedMatch;
        internal static int DebugCommandLineQueryCount;

        // Xác minh dòng lệnh tiến trình thực sự là `unitylab.mjs watch --game <project>` của đúng project hiện tại (tránh giết nhầm hoặc nhận nhầm khi PID bị node.exe khác dùng lại).
        internal static bool IsMatchingWatchCommandLine(string cmdLine, string projectPath)
        {
            if (string.IsNullOrWhiteSpace(cmdLine) || string.IsNullOrWhiteSpace(projectPath)) return false;
            string normCmd = cmdLine.Replace('\\', '/');
            if (normCmd.IndexOf("unitylab.mjs", StringComparison.OrdinalIgnoreCase) < 0
                && normCmd.IndexOf("unitylab.exe", StringComparison.OrdinalIgnoreCase) < 0)
                return false;

            bool hasWatchToken = false;
            int searchFrom = 0;
            while (searchFrom < normCmd.Length)
            {
                int w = normCmd.IndexOf("watch", searchFrom, StringComparison.OrdinalIgnoreCase);
                if (w < 0) break;
                bool leftOk = w == 0 || char.IsWhiteSpace(normCmd[w - 1]) || normCmd[w - 1] == '"' || normCmd[w - 1] == '\'';
                int wr = w + 5;
                bool rightOk = wr == normCmd.Length || char.IsWhiteSpace(normCmd[wr]) || normCmd[wr] == '"' || normCmd[wr] == '\'';
                if (leftOk && rightOk) { hasWatchToken = true; break; }
                searchFrom = w + 1;
            }
            if (!hasWatchToken) return false;

            string normProj = Path.GetFullPath(projectPath).Replace('\\', '/').TrimEnd('/');
            int pIdx = 0;
            while (pIdx < normCmd.Length)
            {
                int hit = normCmd.IndexOf(normProj, pIdx, StringComparison.OrdinalIgnoreCase);
                if (hit < 0) break;
                int after = hit + normProj.Length;
                bool boundaryOk = after == normCmd.Length
                    || normCmd[after] == '"'
                    || normCmd[after] == '\''
                    || char.IsWhiteSpace(normCmd[after])
                    || (normCmd[after] == '/' && (after + 1 == normCmd.Length || normCmd[after + 1] == '"' || normCmd[after + 1] == '\'' || char.IsWhiteSpace(normCmd[after + 1])));
                if (boundaryOk) return true;
                pIdx = hit + 1;
            }
            return false;
        }

        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
        struct PbiNative { public IntPtr R1, PebBaseAddress, R2, R3, Pid, R4; }
        [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
        static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);
        [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
        static extern bool ReadProcessMemory(IntPtr h, IntPtr addr, byte[] buf, int size, out IntPtr read);
        [System.Runtime.InteropServices.DllImport("kernel32.dll")]
        static extern bool CloseHandle(IntPtr h);
        [System.Runtime.InteropServices.DllImport("ntdll.dll")]
        static extern int NtQueryInformationProcess(IntPtr h, int cls, ref PbiNative pbi, int len, out int retLen);

        // Đọc CommandLine trực tiếp từ PEB (~0,5 ms, không treo luồng chính GUI Editor 4 s bằng PowerShell); rơi về PowerShell nếu bị chặn quyền
        static string ReadWindowsProcessCommandLineNative(int pid)
        {
            if (IntPtr.Size != 8 || pid <= 0) return null;
            IntPtr h = OpenProcess(0x1010 /* QUERY_LIMITED | VM_READ */, false, (uint)pid);
            if (h == IntPtr.Zero) return null;
            try
            {
                var pbi = new PbiNative();
                if (NtQueryInformationProcess(h, 0, ref pbi, System.Runtime.InteropServices.Marshal.SizeOf(typeof(PbiNative)), out _) != 0 || pbi.PebBaseAddress == IntPtr.Zero)
                    return null;
                var ptrBuf = new byte[8];
                if (!ReadProcessMemory(h, new IntPtr(pbi.PebBaseAddress.ToInt64() + 0x20), ptrBuf, 8, out _)) return null;
                long procParams = BitConverter.ToInt64(ptrBuf, 0);
                if (procParams == 0) return null;
                var usBuf = new byte[16];
                if (!ReadProcessMemory(h, new IntPtr(procParams + 0x70), usBuf, 16, out _)) return null;
                ushort len = BitConverter.ToUInt16(usBuf, 0);
                long strPtr = BitConverter.ToInt64(usBuf, 8);
                if (len == 0 || strPtr == 0) return "";
                if (len > 65534) return null;
                var strBytes = new byte[len];
                if (!ReadProcessMemory(h, new IntPtr(strPtr), strBytes, len, out _)) return null;
                return System.Text.Encoding.Unicode.GetString(strBytes).Trim();
            }
            catch { return null; }
            finally { CloseHandle(h); }
        }

        static string ReadProcessCommandLine(int pid)
        {
            if (Application.platform == RuntimePlatform.WindowsEditor)
            {
                var fast = ReadWindowsProcessCommandLineNative(pid);
                if (fast != null) return fast;
                try
                {
                    var psi = new System.Diagnostics.ProcessStartInfo("powershell.exe",
                        $"-NoProfile -NonInteractive -Command \"(Get-CimInstance Win32_Process -Filter 'ProcessId = {pid}' | Select-Object -ExpandProperty CommandLine)\"")
                    {
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                    };
                    using (var p = System.Diagnostics.Process.Start(psi))
                    {
                        if (p == null) return null;
                        var outTask = p.StandardOutput.ReadToEndAsync();
                        var errTask = p.StandardError.ReadToEndAsync();
                        if (!p.WaitForExit(4000))
                        {
                            try { p.Kill(); } catch (Exception ex) { LabDebug.Swallow("HotOnSave.KillWmic", ex); }
                            return null;
                        }
                        System.Threading.Tasks.Task.WaitAll(new System.Threading.Tasks.Task[] { outTask, errTask }, 500);
                        return outTask.Status == System.Threading.Tasks.TaskStatus.RanToCompletion ? outTask.Result?.Trim() : null;
                    }
                }
                catch { return null; }
            }
            // Linux: /proc/<pid>/cmdline; macOS: ps -p <pid> -o args=
            try
            {
                string procFile = $"/proc/{pid}/cmdline";
                if (File.Exists(procFile))
                {
                    var raw = File.ReadAllBytes(procFile);
                    if (raw.Length > 0) return System.Text.Encoding.UTF8.GetString(raw).Replace('\0', ' ').Trim();
                }
            }
            catch (Exception ex) { LabDebug.Swallow("HotOnSave.ProcCmdline", ex); }
            try
            {
                var psi = new System.Diagnostics.ProcessStartInfo("ps", $"-p {pid} -o args=")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                };
                using (var p = System.Diagnostics.Process.Start(psi))
                {
                    if (p == null) return null;
                    var outTask = p.StandardOutput.ReadToEndAsync();
                    if (!p.WaitForExit(3000)) { try { p.Kill(); } catch (Exception ex) { LabDebug.Swallow("HotOnSave.KillPs", ex); } return null; }
                    return outTask.Result?.Trim();
                }
            }
            catch { return null; }
        }

        internal static bool VerifyWatcherWithCache(int pid, long startTicks, string projectPath, Func<int, string> readCmdLine)
        {
            if (pid <= 0 || startTicks <= 0) return false;
            if (pid == cachedVerifiedPid && startTicks == cachedVerifiedStartTicks)
                return cachedVerifiedMatch;

            string sessKey = VerifiedCmdPrefix + pid;
            string saved = SessionState.GetString(sessKey, "");
            if (!string.IsNullOrEmpty(saved))
            {
                int sep = saved.IndexOf(':');
                if (sep > 0 && long.TryParse(saved.Substring(0, sep), out long savedTicks) && savedTicks == startTicks)
                {
                    bool savedMatch = saved.Substring(sep + 1) == "1";
                    cachedVerifiedPid = pid;
                    cachedVerifiedStartTicks = startTicks;
                    cachedVerifiedMatch = savedMatch;
                    return savedMatch;
                }
            }

            int spPid = SessionState.GetInt(SpawnedPidKey, 0);
            string spTicksStr = SessionState.GetString(SpawnedStartKey, "");
            if (pid == spPid && long.TryParse(spTicksStr, out long spTicks) && spTicks == startTicks)
            {
                SessionState.SetString(sessKey, startTicks + ":1");
                cachedVerifiedPid = pid;
                cachedVerifiedStartTicks = startTicks;
                cachedVerifiedMatch = true;
                return true;
            }

            DebugCommandLineQueryCount++;
            string cmdLine = readCmdLine != null ? readCmdLine(pid) : null;
            bool match = IsMatchingWatchCommandLine(cmdLine, projectPath);
            SessionState.SetString(sessKey, startTicks + ":" + (match ? "1" : "0"));
            cachedVerifiedPid = pid;
            cachedVerifiedStartTicks = startTicks;
            cachedVerifiedMatch = match;
            return match;
        }

        static bool IsLiveProjectWatcher(int pid)
        {
            if (pid <= 0) return false;
            try
            {
                using (var proc = System.Diagnostics.Process.GetProcessById(pid))
                {
                    if (proc.HasExited
                        || (proc.ProcessName.IndexOf("node", StringComparison.OrdinalIgnoreCase) < 0
                            && proc.ProcessName.IndexOf("unitylab", StringComparison.OrdinalIgnoreCase) < 0))
                        return false;
                    long startTicks = proc.StartTime.Ticks;
                    return VerifyWatcherWithCache(pid, startTicks, LabSetup.ProjectPath, ReadProcessCommandLine);
                }
            }
            catch { return false; }
        }

        static int WatcherPid()
        {
            try
            {
                if (!File.Exists(LockFile)) return 0;
                var st = PsAssistant.UI.Editor.Json.Parse(File.ReadAllText(LockFile)) as Dictionary<string, object>;
                int pid = st != null && st.TryGetValue("pid", out var p) ? Convert.ToInt32(p) : 0;
                return IsLiveProjectWatcher(pid) ? pid : 0;
            }
            catch { return 0; }
        }

        static void StartWatcher()
        {
            if (WatcherPid() > 0) return;
            int prevSpawned = SessionState.GetInt(SpawnedPidKey, 0);
            if (IsLiveProjectWatcher(prevSpawned)) return;
            // watch.json cũ mà PID đã chết hoặc thuộc tiến trình khác -> xóa trước khi mở watcher mới (R3)
            try { if (File.Exists(LockFile)) File.Delete(LockFile); } catch (Exception ex) { LabDebug.Swallow("HotOnSave.DeleteStaleLock", ex); }
            if (LabSetup.Tools(out var root, out _) == null) { LastError = "UnityLab tools not found (install from the repo or import the full package)"; return; }
            try
            {
                string nativeExe = LabSetup.NativeExe(root), cli = LabSetup.CliScript(root), project = LabSetup.ProjectPath;
                int unity = System.Diagnostics.Process.GetCurrentProcess().Id;
                var watchPsi = !string.IsNullOrEmpty(nativeExe)
                    ? new System.Diagnostics.ProcessStartInfo(nativeExe, $"watch --game \"{project}\" --pid {unity}")
                    : new System.Diagnostics.ProcessStartInfo(LabSetup.NodeForCli(cli), $"\"{cli}\" watch --game \"{project}\" --pid {unity}");
                watchPsi.UseShellExecute = false;
                watchPsi.CreateNoWindow = true;
                watchPsi.WorkingDirectory = project;
                using (var proc = System.Diagnostics.Process.Start(watchPsi))
                {
                    if (proc != null)
                    {
                        long startTicks = 0;
                        try { startTicks = proc.StartTime.Ticks; } catch (Exception ex) { LabDebug.Swallow("HotOnSave.StartTime", ex); }
                        SessionState.SetInt(SpawnedPidKey, proc.Id);
                        SessionState.SetString(SpawnedStartKey, startTicks > 0 ? startTicks.ToString() : "");
                        if (startTicks > 0)
                        {
                            SessionState.SetString(VerifiedCmdPrefix + proc.Id, startTicks + ":1");
                            cachedVerifiedPid = proc.Id;
                            cachedVerifiedStartTicks = startTicks;
                            cachedVerifiedMatch = true;
                        }
                    }
                }
                LastError = null;
            }
            catch (Exception e) { LastError = "could not start the watcher: " + e.Message; }
        }

        // xóa watch.json + dừng ngay tiến trình watch (chỉ khi xác minh đúng tiến trình watch của project này, kể cả khi vừa spawn chưa kịp ghi watch.json)
        static void StopWatcher()
        {
            int lockPid = WatcherPid();
            int spawnedPid = SessionState.GetInt(SpawnedPidKey, 0);
            try { if (File.Exists(LockFile)) File.Delete(LockFile); } catch (Exception ex) { LabDebug.Swallow("HotOnSave.StopDeleteLock", ex); }
            var candidates = lockPid == spawnedPid ? new[] { lockPid } : new[] { lockPid, spawnedPid };
            foreach (int kp in candidates)
            {
                if (kp <= 0) continue;
                if (!IsLiveProjectWatcher(kp)) continue;
                try
                {
                    using (var proc = System.Diagnostics.Process.GetProcessById(kp))
                    {
                        if (!proc.HasExited) proc.Kill();
                    }
                }
                catch (Exception ex) { LabDebug.Swallow("HotOnSave.StopKill", ex); }
            }
            SessionState.SetInt(SpawnedPidKey, 0);
            SessionState.SetString(SpawnedStartKey, "");
            cachedVerifiedPid = 0;
            cachedVerifiedStartTicks = 0;
            cachedVerifiedMatch = false;
        }

        // ---------- file không phải script: nhập ngay như Auto Refresh ----------
        static void WatchAssets(bool on)
        {
            if (!on)
            {
                if (ticking) { ticking = false; EditorApplication.update -= Tick; }
                DisposeAssetWatcher();
                return;
            }
            if (!ticking) { ticking = true; EditorApplication.update += Tick; }
            if (subscribedToAssetSync || assets != null) return;
            // Dùng chung luồng ReadDirectoryChangesW của AssetSync (0 watcher trùng, báo tức thì thay vì trễ ~1 s của Mono FSW)
            if (AssetSync.Watching)
            {
                AssetSync.OnAssetChanged += Queue;
                subscribedToAssetSync = true;
                return;
            }
            try
            {
                assets = new FileSystemWatcher(Application.dataPath) { IncludeSubdirectories = true, NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.DirectoryName };
                FileSystemEventHandler h = (_, e) => Queue(e.FullPath);
                assets.Changed += h;
                assets.Created += h;
                assets.Renamed += (_, e) => Queue(e.FullPath);
                assets.EnableRaisingEvents = true;
            }
            catch (Exception e) { LastError = "could not watch Assets: " + e.Message; assets = null; }
        }

        static void Queue(string full)
        {
            string ext = Path.GetExtension(full).ToLowerInvariant();
            if (ext == ".cs" || ext == ".asmdef" || ext == ".asmref" || ext == ".rsp" || ext == ".meta" || ext == ".tmp" || full.EndsWith("~")) return;
            if (AssetSync.IsTestRunnerInitScene(full)) return;
            lock (pending) pending.Add(full);
        }

        static void Tick()
        {
            if (EditorApplication.timeSinceStartup < nextCheck) return;
            nextCheck = EditorApplication.timeSinceStartup + 0.5;
            if ((!subscribedToAssetSync && assets == null) || EditorApplication.isCompiling || EditorApplication.isUpdating) return;
            if (EditorApplication.isPlayingOrWillChangePlaymode || !string.IsNullOrEmpty(SessionState.GetString("UnityLab.TestRun", ""))) return;
            List<string> todo;
            lock (pending) { if (pending.Count == 0) return; todo = new List<string>(pending); pending.Clear(); }
            string root = Path.GetFullPath(Application.dataPath + "/..").Replace('\\', '/').TrimEnd('/') + "/";
            var toImport = new List<(string rel, string hash)>();
            var toDelete = new List<string>();
            foreach (var f in todo)
            {
                var p = Path.GetFullPath(f).Replace('\\', '/');
                if (!p.StartsWith(root, StringComparison.OrdinalIgnoreCase)) continue;
                string rel = p.Substring(root.Length);
                if (AssetSync.IsTestRunnerInitScene(rel)) continue;
                if (!File.Exists(p))
                {
                    // Tuyệt đối KHÔNG gọi AssetDatabase.Refresh() khi HotOnSave đang giữ DisallowAutoRefresh:
                    // file tạm (Photoshop/IDE) hoặc 1 ảnh bị xóa sẽ kích biên dịch đủ + nạp lại domain toàn bộ script .cs đang vá nóng.
                    // Chỉ xóa đúng asset đó nếu nó thực sự đang được theo dõi trong AssetDatabase.
                    if (!string.IsNullOrEmpty(AssetDatabase.AssetPathToGUID(rel)))
                        toDelete.Add(rel);
                    continue;
                }
                if (rel.EndsWith(".unity", StringComparison.OrdinalIgnoreCase))
                {
                    try { AssetSync.HandleSceneChangeFromWatcher(rel); } catch (Exception ex) { LabDebug.Swallow("HotOnSave.ReloadScene", ex); }
                    continue;
                }
                if (AssetSync.TryIsSameHash(rel, out string hash))
                {
                    AssetSync.MarkSynced(rel, hash);
                    continue;
                }
                toImport.Add((rel, hash));
            }
            int totalOps = toImport.Count + toDelete.Count;
            if (totalOps == 0) return;
            // Gom nhiều lệnh ImportAsset / DeleteAsset vào một khối StartAssetEditing/StopAssetEditing duy nhất:
            // một giao dịch LMDB, một lần OnPostprocessAllAssets, và cho phép AssetImportWorker nhập song song.
            bool batched = totalOps >= 2;
            if (batched) AssetDatabase.StartAssetEditing();
            try
            {
                for (int i = 0; i < toDelete.Count; i++)
                {
                    string rel = toDelete[i];
                    try { AssetDatabase.DeleteAsset(rel); } catch (Exception ex) { LabDebug.Swallow("HotOnSave.DeleteAsset", ex); }
                    AssetSync.MarkSynced(rel, null);
                }
                for (int i = 0; i < toImport.Count; i++)
                {
                    var item = toImport[i];
                    try
                    {
                        AssetDatabase.ImportAsset(item.rel, ImportAssetOptions.Default);
                        AssetSync.MarkSynced(item.rel, item.hash);
                    }
                    catch (Exception ex) { LabDebug.Swallow("HotOnSave.ImportAsset", ex); }
                }
            }
            finally
            {
                if (batched) AssetDatabase.StopAssetEditing();
            }
        }
    }
}
