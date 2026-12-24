// Nạp lại tài nguyên đã sửa trên đĩa (ngoài code C#) khi compile / scenario, kể cả lúc Play, và cập nhật object đang chạy.
//
// Vì sao: Editor chạy ẩn / không focus không tự nhập file đổi (Auto Refresh chỉ chạy khi Editor được focus), còn đường vá nóng không gọi
// AssetDatabase.Refresh (Refresh lúc Play có thể kích biên dịch script). Nên bridge tự theo dõi Assets (FileSystemWatcher, bỏ .cs / .meta)
// và khi được hỏi (POST /assetsync, client gọi trong compile khi status.assetsDirty > 0) thì ImportAsset từng file đã đổi, rồi:
//   - shader / .hlsl / .cginc / .compute đổi: mọi material đang có trong bộ nhớ (cả bản clone lúc chạy `new Material(...)`) gán lại shader
//     (m.shader = m.shader) để dùng bản vừa biên dịch;
//   - .mat đổi: asset cập nhật; bản sao lúc chạy (renderer.material, new Material(asset)) giữ giá trị cũ -> báo "stale";
//   - prefab đổi lúc Play: instance đang chạy (instance nối prefab trong scene, hoặc "Tên(Clone)") nhận phần THÊM: node / nhánh con mới
//     (Instantiate dưới một cha tạm đang tắt, nối lại tham chiếu trỏ vào prefab sang object tương ứng của instance, rồi gắn vào đúng chỗ:
//     Awake / OnEnable chạy với giá trị đúng), và field tham chiếu đang trống của component có sẵn được nối tới node mới. Phần không đồng bộ
//     an toàn được (component mới trên node có sẵn, node bị xóa) -> "stale" (scenario tự vào lại Play). Giá trị đổi trên node có sẵn không
//     chép (node đang chạy có thể giữ trạng thái lúc chạy), có ghi chú;
//   - file của Spine (SkeletonDataAsset: .json / .skel.bytes / .atlas.txt / ảnh atlas) đổi: xóa dữ liệu đã nạp và dựng lại mọi skeleton đang
//     dùng nó, giữ skin + anim + thời điểm của từng track. { spine: true }: dựng lại mọi skeleton đang chạy (khi code sửa dữ liệu lúc nạp).
// Không phụ thuộc Spine lúc biên dịch: tìm kiểu Spine.Unity.* qua reflection.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Text;
using Microsoft.Win32.SafeHandles;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace UnityLab
{
    [InitializeOnLoad]
    internal static class AssetSync
    {
        static volatile FileSystemWatcher watcher;
        static readonly HashSet<string> dirty = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        static readonly object gate = new object();
        static string root;
        static string rootPrefix;

        static volatile bool stopped;
        static readonly object watchLock = new object();
        const string SceneHashesKey = "UnityLab.AssetSync.SceneHashes";
        const string TestRunKey = "UnityLab.TestRun";
        static long lastSceneTouchUtcTicks;
        static double nextAutoReloadCheck;
        static readonly Dictionary<string, string> skippedDirtySceneHashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        static readonly Dictionary<string, DateTime> recentlyAutoReloaded = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);

        static readonly MethodInfo ReloadSceneMethod = typeof(EditorSceneManager).GetMethod("ReloadScene", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static, null, new[] { typeof(Scene) }, null);
        static readonly MethodInfo ClearOpenScenesChangedMethod = typeof(EditorSceneManager).GetMethod("ClearOpenScenesChangedOnDisk", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static, null, Type.EmptyTypes, null);
        static readonly MethodInfo ClearSceneDirtinessMethod = typeof(EditorSceneManager).GetMethod("ClearSceneDirtiness", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static, null, new[] { typeof(Scene) }, null);

        static AssetSync()
        {
            if (!BridgeServer.ShouldRun()) return;
            root = Path.GetFullPath("Assets").TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            rootPrefix = root + Path.DirectorySeparatorChar;
            LoadPersistedSceneHashes();
            EditorSceneManager.sceneOpened += OnSceneOpened;
            EditorSceneManager.sceneSaved += OnSceneSaved;
            EditorApplication.update += AutoReloadTick;
            EditorApplication.playModeStateChanged += OnPlayModeStateChanged;
            AssemblyReloadEvents.beforeAssemblyReload += Stop;
            EditorApplication.quitting += Stop;
            LoadDeferredPlayImports();
            if (!EditorApplication.isPlaying && deferredPlayImports.Count > 0)
                EditorApplication.delayCall += FlushDeferredPlayImports;
            try
            {
                native = NativeWatcher.TryStart(root, AddPath, Overflow, () =>
                {
                    lock (watchLock)
                    {
                        if (stopped) return;
                        native = null;
                        StartManagedLocked();
                    }
                });
            }
            catch (Exception ex) { LabDebug.Swallow("AssetSync.NativeStart", ex); native = null; }
            lock (watchLock)
            {
                if (!stopped && native == null) StartManagedLocked();
            }
        }

        // FileSystemWatcher của Mono (dự phòng khi không mở được watcher của Windows): báo trễ tới ~1 s
        static void StartManagedLocked()
        {
            if (stopped || watcher != null) return;
            try
            {
                var w = new FileSystemWatcher(root)
                {
                    IncludeSubdirectories = true,
                    NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.Size,
                };
                w.Changed += (s, e) => Add(e.FullPath);
                w.Created += (s, e) => AddPath(e.FullPath, expandDir: true);
                w.Renamed += (s, e) => AddPath(e.FullPath, expandDir: true);
                w.Error += (s, e) => Overflow(); // InternalBufferOverflowException: mất sự kiện
                w.EnableRaisingEvents = true;
                watcher = w;
            }
            catch (Exception e) { watcher = null; Debug.LogWarning("[UnityLab] asset watcher not started: " + e.Message); }
        }

        static void Stop()
        {
            EditorSceneManager.sceneOpened -= OnSceneOpened;
            EditorSceneManager.sceneSaved -= OnSceneSaved;
            EditorApplication.update -= AutoReloadTick;
            EditorApplication.playModeStateChanged -= OnPlayModeStateChanged;
            TextAssetHook.Uninstall();
            NativeWatcher n;
            FileSystemWatcher w;
            lock (watchLock)
            {
                stopped = true;
                n = native; native = null;
                w = watcher; watcher = null;
            }
            try { n?.Dispose(); } catch (Exception ex) { LabDebug.Swallow("AssetSync.DisposeNative", ex); }
            try { if (w != null) { w.EnableRaisingEvents = false; w.Dispose(); } } catch (Exception ex) { LabDebug.Swallow("AssetSync.DisposeManaged", ex); }
        }

        static volatile NativeWatcher native;

        // Theo dõi thư mục bằng ReadDirectoryChangesW (báo ngay khi file đổi). FileSystemWatcher của Mono trong Unity trên Windows quét định kỳ:
        // đo 27/11/2026 trên SampleGame báo trễ 0,57–1,17 s, nên file vừa sửa rồi compile ngay có thể chưa được nhập ở lượt đó.
        // Luồng nền chờ I/O overlapped theo từng nhịp 200 ms để dừng được trước khi nạp lại domain (không kẹt trong lời gọi native).
        sealed class NativeWatcher : IDisposable
        {
            [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
            struct OVERLAPPED { public IntPtr Internal, InternalHigh; public uint Offset, OffsetHigh; public IntPtr hEvent; }

            [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
            static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr sec, uint disposition, uint flags, IntPtr template);
            [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
            static extern bool ReadDirectoryChangesW(SafeFileHandle dir, IntPtr buf, uint len, bool subtree, uint filter, IntPtr returned, IntPtr ov, IntPtr routine);
            [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
            static extern bool GetOverlappedResult(SafeFileHandle h, IntPtr ov, out uint bytes, bool wait);
            [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
            static extern bool CancelIoEx(SafeFileHandle h, IntPtr ov);
            [System.Runtime.InteropServices.DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
            [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)] static extern IntPtr CreateEventW(IntPtr sec, bool manual, bool initial, IntPtr name);
            [System.Runtime.InteropServices.DllImport("kernel32.dll")] static extern bool ResetEvent(IntPtr h);
            [System.Runtime.InteropServices.DllImport("kernel32.dll")] static extern uint WaitForSingleObject(IntPtr h, uint ms);

            const int BufLen = 64 * 1024;
            const uint Filter = 0x1 /* FILE_NAME */ | 0x2 /* DIR_NAME: thư mục chuyển / đổi tên vào */ | 0x8 /* SIZE */ | 0x10 /* LAST_WRITE */;
            const uint WaitFailed = 0xFFFFFFFF;
            readonly SafeFileHandle dir;
            readonly IntPtr ev, buf, ov;
            readonly string root, rootPrefix;
            readonly Action<string, bool> onPath;
            readonly Action onOverflow;
            readonly Action onFail;
            readonly System.Threading.Thread thread;
            volatile bool stop;
            readonly object handleGate = new object();
            bool closed; // handle đã đóng: Dispose không được CancelIoEx

            public static NativeWatcher TryStart(string root, Action<string, bool> onPath, Action onOverflow, Action onFail)
            {
                if (Application.platform != RuntimePlatform.WindowsEditor) return null;
                // FILE_LIST_DIRECTORY, chia sẻ đọc / ghi / xóa, OPEN_EXISTING, BACKUP_SEMANTICS (mở thư mục) | OVERLAPPED
                SafeFileHandle h = CreateFileW(root, 0x1, 0x7, IntPtr.Zero, 3, 0x02000000 | 0x40000000, IntPtr.Zero);
                if (h == null || h.IsInvalid) { h?.Dispose(); return null; }
                return new NativeWatcher(h, root, onPath, onOverflow, onFail);
            }

            NativeWatcher(SafeFileHandle h, string root, Action<string, bool> onPath, Action onOverflow, Action onFail)
            {
                dir = h;
                this.root = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                this.rootPrefix = this.root + Path.DirectorySeparatorChar;
                this.onPath = onPath;
                this.onOverflow = onOverflow;
                this.onFail = onFail;
                try
                {
                    ev = CreateEventW(IntPtr.Zero, true, false, IntPtr.Zero);
                    if (ev == IntPtr.Zero) throw new InvalidOperationException("CreateEventW failed");
                    buf = System.Runtime.InteropServices.Marshal.AllocHGlobal(BufLen);
                    ov = System.Runtime.InteropServices.Marshal.AllocHGlobal(System.Runtime.InteropServices.Marshal.SizeOf(typeof(OVERLAPPED)));
                    thread = new System.Threading.Thread(Loop) { IsBackground = true, Name = "UnityLab asset watcher" };
                    thread.Start();
                }
                catch
                {
                    CleanupUnmanaged();
                    throw;
                }
            }

            void CleanupUnmanaged()
            {
                lock (handleGate) { closed = true; dir.Dispose(); }
                if (ev != IntPtr.Zero) CloseHandle(ev);
                if (buf != IntPtr.Zero) System.Runtime.InteropServices.Marshal.FreeHGlobal(buf);
                if (ov != IntPtr.Zero) System.Runtime.InteropServices.Marshal.FreeHGlobal(ov);
            }

            void Loop()
            {
                bool failed = false;
                try
                {
                    while (!stop)
                    {
                        ResetEvent(ev);
                        System.Runtime.InteropServices.Marshal.StructureToPtr(new OVERLAPPED { hEvent = ev }, ov, false);
                        if (!ReadDirectoryChangesW(dir, buf, BufLen, true, Filter, IntPtr.Zero, ov, IntPtr.Zero)) { failed = !stop; return; }
                        uint waitRes;
                        while ((waitRes = WaitForSingleObject(ev, 200)) != 0)
                        {
                            if (waitRes == WaitFailed)
                            {
                                CancelIoEx(dir, ov);
                                GetOverlappedResult(dir, ov, out _, true);
                                failed = !stop;
                                return;
                            }
                            if (stop)
                            {
                                CancelIoEx(dir, ov);
                                GetOverlappedResult(dir, ov, out _, true);
                                return;
                            }
                        }
                        if (!GetOverlappedResult(dir, ov, out uint n, false))
                        {
                            if (stop) return;
                            int err = System.Runtime.InteropServices.Marshal.GetLastWin32Error();
                            if (err == 1022 /* ERROR_NOTIFY_ENUM_DIR */) { onOverflow(); continue; }
                            failed = true;
                            return;
                        }
                        if (n == 0) { onOverflow(); continue; } // tràn bộ đệm (hàng nghìn file đổi một lúc, vd. git checkout): lần assetsync sau quét lại
                        Parse((int)Math.Min(n, (uint)BufLen));
                    }
                }
                catch (Exception ex)
                {
                    LabDebug.Swallow("AssetSync.NativeLoop", ex);
                    failed = !stop;
                }
                finally
                {
                    CleanupUnmanaged();
                    if (failed)
                    {
                        try { onFail?.Invoke(); }
                        catch (Exception ex) { LabDebug.Swallow("AssetSync.OnFail", ex); }
                    }
                }
            }

            // FILE_NOTIFY_INFORMATION: NextEntryOffset, Action, FileNameLength (byte), FileName (UTF-16, không có \0)
            void Parse(int bytesReturned)
            {
                if (bytesReturned < 12 || bytesReturned > BufLen) return;
                long basePtr = buf.ToInt64();
                int offset = 0;
                for (int guard = 0; guard < 10000 && !stop && offset + 12 <= bytesReturned; guard++)
                {
                    var e = new IntPtr(basePtr + offset);
                    int next = System.Runtime.InteropServices.Marshal.ReadInt32(e, 0);
                    int action = System.Runtime.InteropServices.Marshal.ReadInt32(e, 4);
                    int len = System.Runtime.InteropServices.Marshal.ReadInt32(e, 8);
                    if (len < 0 || (len & 1) != 0 || (long)offset + 12L + len > bytesReturned) break;
                    // 1 thêm, 3 sửa, 5 tên mới sau đổi tên (2 xóa, 4 tên cũ: chỉ báo cho OnAssetChanged của HotOnSave để không bỏ sót xóa/đổi tên)
                    // Chỉ mở rộng thư mục con ở 1 / 5 (thư mục mới / chuyển vào / đổi tên): 3 (MODIFIED) trên thư mục cha chỉ là NTFS đổi mtime khi 1 file bên trong thay đổi
                    if (action >= 1 && action <= 5 && len > 0)
                    {
                        string rel = System.Runtime.InteropServices.Marshal.PtrToStringUni(new IntPtr(basePtr + offset + 12), len / 2);
                        string fullPath;
                        try
                        {
                            fullPath = Path.GetFullPath(Path.Combine(root, rel));
                        }
                        catch (Exception ex)
                        {
                            LabDebug.Swallow("AssetSync.ParsePath", ex);
                            fullPath = null;
                        }
                        if (fullPath != null && fullPath.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
                        {
                            if (action == 1 || action == 3 || action == 5)
                                onPath(fullPath, action == 1 || action == 5);
                            else
                                NotifyRawAssetChanged(fullPath);
                        }
                    }
                    if (next <= 0 || next < 12 || (long)offset + next > bytesReturned) break;
                    offset += next;
                }
            }

            public void Dispose()
            {
                stop = true;
                // hủy lệnh đọc đang chờ: luồng thức dậy ngay và tự đợi GetOverlappedResult trước khi giải phóng buf/ov
                lock (handleGate)
                {
                    if (!closed && !dir.IsInvalid && !dir.IsClosed)
                        CancelIoEx(dir, IntPtr.Zero);
                }
                if (thread != null && thread.IsAlive) thread.Join(2000);
            }
        }

        static bool IsIgnoredSegment(string name) => string.IsNullOrEmpty(name) || name[0] == '.' || name[name.Length - 1] == '~';

        static int pendingExpansions;

        // Thư mục mới / chuyển vào / đổi tên (Windows chỉ báo thư mục, không báo từng file bên trong): mở rộng ngoài luồng ReadDirectoryChangesW để tránh tràn buffer OS
        static void AddPath(string full, bool expandDir)
        {
            try
            {
                if (!expandDir) { Add(full); return; }
                if (!Directory.Exists(full)) { Add(full); return; }
                System.Threading.Interlocked.Increment(ref pendingExpansions);
                System.Threading.ThreadPool.QueueUserWorkItem(_ =>
                {
                    try { ExpandDirSync(full); }
                    finally { System.Threading.Interlocked.Decrement(ref pendingExpansions); }
                });
            }
            catch (Exception ex) { LabDebug.Swallow("AssetSync.AddPath", ex); }
        }

        static void ExpandDirSync(string full)
        {
            try
            {
                string fullCanon = Path.GetFullPath(full);
                if (!fullCanon.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase)) return;
                string relDir = fullCanon.Substring(rootPrefix.Length).Replace('\\', '/').TrimStart('/');
                if (relDir.Length > 0)
                    foreach (var part in relDir.Split('/')) if (IsIgnoredSegment(part)) return;
                int n = 0;
                var stack = new Stack<DirectoryInfo>();
                stack.Push(new DirectoryInfo(fullCanon));
                while (stack.Count > 0 && !stopped)
                {
                    var dir = stack.Pop();
                    IEnumerable<FileSystemInfo> entries;
                    try { entries = dir.EnumerateFileSystemInfos(); }
                    catch (Exception ex) { LabDebug.Swallow("AssetSync.EnumerateDir", ex); continue; }
                    foreach (var entry in entries)
                    {
                        if (stopped) return;
                        if (IsIgnoredSegment(entry.Name)) continue;
                        if ((entry.Attributes & FileAttributes.Directory) != 0)
                        {
                            if (entry is DirectoryInfo sub) stack.Push(sub);
                            continue;
                        }
                        string ext = entry.Extension;
                        if (ext.Length == 0) continue;
                        string relEntry = entry.FullName.Substring(rootPrefix.Length).Replace('\\', '/').TrimStart('/');
                        if (IsTestRunnerInitScene("Assets/" + relEntry)) continue;
                        NotifyRawAssetChanged(entry.FullName);
                        if (Skip.Contains(ext)) continue;
                        if (++n > MaxDirty) { Overflow(); return; }
                        Add(entry.FullName, notifyRaw: false);
                    }
                }
            }
            catch (Exception ex) { LabDebug.Swallow("AssetSync.ExpandDirSync", ex); }
        }

        // Mất sự kiện (bộ đệm của Windows tràn, quá MaxDirty file): lần assetsync sau quét Assets tìm file sửa từ lúc đó
        static long rescanSince; // DateTime.UtcNow.Ticks lúc bắt đầu mất sự kiện (trừ 5 s cho chắc), 0: không cần quét
        const int MaxDirty = 5000;

        static void Overflow()
        {
            lock (gate) { if (rescanSince == 0) rescanSince = DateTime.UtcNow.AddSeconds(-5).Ticks; }
        }

        // Cho phép HotOnSave dùng chung luồng ReadDirectoryChangesW duy nhất thay vì mở thêm FileSystemWatcher thứ hai
        internal static event Action<string> OnAssetChanged;

        static void NotifyRawAssetChanged(string full)
        {
            if (IsTestRunnerInitScene(full)) return;
            var cb = OnAssetChanged;
            if (cb != null)
            {
                try { cb(full); }
                catch (Exception ex) { LabDebug.Swallow("AssetSync.NotifyRawAssetChanged", ex); }
            }
        }

        internal static bool IsTestRunnerInitScene(string path)
        {
            if (string.IsNullOrEmpty(path)) return false;
            string name = Path.GetFileName(path.Replace('\\', '/'));
            if (!name.StartsWith("InitTestScene", StringComparison.OrdinalIgnoreCase)
                || !name.EndsWith(".unity", StringComparison.OrdinalIgnoreCase))
                return false;
            string stem = name.Substring("InitTestScene".Length, name.Length - "InitTestScene".Length - ".unity".Length);
            if (stem.Length < 32) return false;
            for (int i = 0; i < stem.Length; i++)
            {
                char c = stem[i];
                if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F') || c == '-'))
                    return false;
            }
            return true;
        }

        static string NormAssetPath(string p) => (p ?? "").Trim().Replace('\\', '/');

        static void LoadPersistedSceneHashes()
        {
            string raw = SessionState.GetString(SceneHashesKey, "");
            if (string.IsNullOrEmpty(raw)) return;
            lock (gate)
            {
                foreach (var entry in raw.Split(new[] { '\n' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    int sep = entry.IndexOf('|');
                    if (sep <= 0 || sep + 1 >= entry.Length) continue;
                    string p = entry.Substring(0, sep);
                    string h = entry.Substring(sep + 1);
                    if (!string.IsNullOrEmpty(p) && !string.IsNullOrEmpty(h)) seen[p] = h;
                }
            }
        }

        static void PersistSceneHashes()
        {
            List<string> lines;
            lock (gate)
            {
                lines = seen.Where(kv => kv.Key.EndsWith(".unity", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(kv.Value))
                    .Select(kv => kv.Key + "|" + kv.Value)
                    .ToList();
            }
            SessionState.SetString(SceneHashesKey, string.Join("\n", lines));
        }

        static void OnSceneOpened(Scene sc, OpenSceneMode mode) => RecordSceneHash(sc);
        static void OnSceneSaved(Scene sc) => RecordSceneHash(sc);

        static void RecordSceneHash(Scene sc)
        {
            if (!sc.IsValid() || string.IsNullOrEmpty(sc.path)) return;
            string p = NormAssetPath(sc.path);
            if (IsTestRunnerInitScene(p) || !File.Exists(p)) return;
            string h = Hash(p);
            if (h == null) return;
            lock (gate)
            {
                seen[p] = h;
                dirty.Remove(p);
                skippedDirtySceneHashes.Remove(p);
            }
            PersistSceneHashes();
        }

        static Scene FindLoadedSceneByPath(string path)
        {
            string norm = NormAssetPath(path);
            for (int i = 0; i < SceneManager.sceneCount; i++)
            {
                var sc = SceneManager.GetSceneAt(i);
                if (sc.IsValid() && sc.isLoaded && string.Equals(NormAssetPath(sc.path), norm, StringComparison.OrdinalIgnoreCase))
                    return sc;
            }
            return default;
        }

        static bool HasTestRunnerSceneLoaded()
        {
            if (!string.IsNullOrEmpty(SessionState.GetString(TestRunKey, ""))) return true;
            for (int i = 0; i < SceneManager.sceneCount; i++)
            {
                var sc = SceneManager.GetSceneAt(i);
                if (sc.IsValid() && IsTestRunnerInitScene(sc.path)) return true;
            }
            return false;
        }

        internal static void ClearOpenScenesChangedOnDisk()
        {
            try { ClearOpenScenesChangedMethod?.Invoke(null, null); }
            catch (Exception ex) { LabDebug.Swallow("AssetSync.ClearOpenScenesChanged", ex); }
        }

        static bool TryReloadOpenScene(string path, bool force, out string statusMsg)
        {
            statusMsg = null;
            string p = NormAssetPath(path);
            if (IsTestRunnerInitScene(p)) return false;
            var sc = FindLoadedSceneByPath(p);
            if (!sc.IsValid()) return false;
            if (!File.Exists(p)) { statusMsg = "missing"; return false; }
            if (sc.isDirty && !force && !Application.isBatchMode)
            {
                statusMsg = "dirty";
                return false;
            }
            if (sc.isDirty)
            {
                try { ClearSceneDirtinessMethod?.Invoke(null, new object[] { sc }); }
                catch (Exception ex) { LabDebug.Swallow("AssetSync.ClearSceneDirtiness", ex); }
            }
            AssetDatabase.ImportAsset(p, ImportAssetOptions.ForceSynchronousImport);
            bool reloaded = false;
            if (ReloadSceneMethod != null)
            {
                try
                {
                    object res = ReloadSceneMethod.Invoke(null, new object[] { sc });
                    reloaded = res is bool b ? b : true;
                }
                catch (Exception ex) { LabDebug.Swallow("AssetSync.ReloadSceneMethod", ex); }
            }
            if (!reloaded)
            {
                if (SceneManager.sceneCount == 1)
                {
                    EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                    EditorSceneManager.OpenScene(p, OpenSceneMode.Single);
                    reloaded = true;
                }
                else
                {
                    var setup = EditorSceneManager.GetSceneManagerSetup();
                    EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                    if (setup != null && setup.Length > 0) EditorSceneManager.RestoreSceneManagerSetup(setup);
                    reloaded = true;
                }
            }
            ClearOpenScenesChangedOnDisk();
            string h = Hash(p);
            lock (gate)
            {
                if (h != null) seen[p] = h;
                dirty.Remove(p);
                skippedDirtySceneHashes.Remove(p);
            }
            if (h != null) PersistSceneHashes();
            statusMsg = "reloaded";
            return reloaded;
        }

        // Cho phép HotOnSave xử lý file .unity đổi trên đĩa mà không bật hộp thoại modal
        internal static void HandleSceneChangeFromWatcher(string fullOrAssetPath)
        {
            if (EditorApplication.isPlaying || EditorApplication.isPlayingOrWillChangePlaymode || EditorApplication.isCompiling || EditorApplication.isUpdating) return;
            if (HasTestRunnerSceneLoaded()) return;
            string p = NormAssetPath(fullOrAssetPath);
            string projRoot = Path.GetFullPath(Path.Combine(root, "..")).Replace('\\', '/').TrimEnd('/') + "/";
            if (p.StartsWith(projRoot, StringComparison.OrdinalIgnoreCase)) p = p.Substring(projRoot.Length);
            if (!p.StartsWith("Assets/", StringComparison.OrdinalIgnoreCase) || IsTestRunnerInitScene(p) || !File.Exists(p)) return;
            string h = Hash(p);
            if (h == null) return;
            lock (gate)
            {
                if (seen.TryGetValue(p, out var prev) && prev == h) return;
            }
            var sc = FindLoadedSceneByPath(p);
            if (sc.IsValid())
            {
                if (TryReloadOpenScene(p, force: false, out var msg) && msg == "reloaded")
                {
                    lock (gate) recentlyAutoReloaded[p] = DateTime.UtcNow;
                    Activity.Add(ActivityLevel.Ok, "UnityLab", Lang.L($"Reloaded scene {Path.GetFileName(p)}", $"Đã nạp lại scene {Path.GetFileName(p)}"), p, 0);
                }
            }
            else
            {
                AssetDatabase.ImportAsset(p, ImportAssetOptions.Default);
                if (h != null) { lock (gate) seen[p] = h; PersistSceneHashes(); }
            }
        }

        internal static Dictionary<string, object> ReloadOpenScenes(string sceneArg, bool force)
        {
            if (EditorApplication.isPlaying) throw new Exception("reloadScene cannot run during Play mode");
            var targets = new List<Scene>();
            if (!string.IsNullOrWhiteSpace(sceneArg))
            {
                string resolved = Target.ResolveScenePath(sceneArg);
                if (string.IsNullOrEmpty(resolved)) throw new Exception("Scene not found: " + sceneArg);
                var sc = FindLoadedSceneByPath(resolved);
                if (!sc.IsValid()) throw new Exception("Scene is not open in Editor: " + resolved);
                targets.Add(sc);
            }
            else
            {
                for (int i = 0; i < SceneManager.sceneCount; i++)
                {
                    var sc = SceneManager.GetSceneAt(i);
                    if (sc.IsValid() && sc.isLoaded && !string.IsNullOrEmpty(sc.path) && !IsTestRunnerInitScene(sc.path))
                        targets.Add(sc);
                }
            }
            if (targets.Count == 0) throw new Exception("No saved scene is currently open to reload");
            var reloaded = new List<object>();
            var dirtySkipped = new List<object>();
            foreach (var sc in targets)
            {
                string p = NormAssetPath(sc.path);
                if (TryReloadOpenScene(p, force, out var msg) && msg == "reloaded")
                    reloaded.Add(p);
                else if (msg == "dirty")
                    dirtySkipped.Add(p);
            }
            if (dirtySkipped.Count > 0 && reloaded.Count == 0)
                throw new Exception("Scene has unsaved changes in Editor: " + string.Join(", ", dirtySkipped.Cast<string>()) + " (pass force: true to discard and reload)");
            return new Dictionary<string, object>
            {
                ["ok"] = true,
                ["action"] = "reloadScene",
                ["reloadedScenes"] = reloaded,
                ["skippedDirty"] = dirtySkipped,
            };
        }

        static void AutoReloadTick()
        {
            if (stopped || EditorApplication.timeSinceStartup < nextAutoReloadCheck) return;
            nextAutoReloadCheck = EditorApplication.timeSinceStartup + 0.2;
            if (EditorApplication.isCompiling || EditorApplication.isUpdating || EditorApplication.isPlaying || EditorApplication.isPlayingOrWillChangePlaymode) return;
            if (HasTestRunnerSceneLoaded()) return;
            long lastTouch = System.Threading.Volatile.Read(ref lastSceneTouchUtcTicks);
            if (lastTouch > 0 && (DateTime.UtcNow.Ticks - lastTouch) < TimeSpan.FromMilliseconds(150).Ticks) return;

            var candidates = new List<string>();
            lock (gate)
            {
                foreach (var p in dirty)
                {
                    if (p.EndsWith(".unity", StringComparison.OrdinalIgnoreCase) && !IsTestRunnerInitScene(p))
                        candidates.Add(p);
                }
            }
            if (candidates.Count == 0) return;

            foreach (var p in candidates)
            {
                if (!File.Exists(p)) { lock (gate) dirty.Remove(p); continue; }
                var sc = FindLoadedSceneByPath(p);
                if (!sc.IsValid()) continue; // closed scene: imported on compile/assetsync or HotOnSave
                string h = Hash(p);
                if (h == null) continue; // file temporarily locked by writer: retry next tick
                lock (gate)
                {
                    if (seen.TryGetValue(p, out var prev) && prev == h)
                    {
                        dirty.Remove(p);
                        continue;
                    }
                    if (sc.isDirty && !Application.isBatchMode)
                    {
                        if (skippedDirtySceneHashes.TryGetValue(p, out var sh) && sh == h)
                        {
                            dirty.Remove(p);
                            continue;
                        }
                        skippedDirtySceneHashes[p] = h;
                        dirty.Remove(p);
                        continue;
                    }
                }
                if (TryReloadOpenScene(p, force: Application.isBatchMode, out var msg) && msg == "reloaded")
                {
                    lock (gate) recentlyAutoReloaded[p] = DateTime.UtcNow;
                    Activity.Add(ActivityLevel.Ok, "UnityLab", Lang.L($"Reloaded scene {Path.GetFileName(p)}", $"Đã nạp lại scene {Path.GetFileName(p)}"), p, 0);
                }
            }
        }

        static void Add(string full, bool notifyRaw = true)
        {
            try
            {
                string fullCanon = Path.GetFullPath(full);
                if (!fullCanon.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase)) return;
                string rel = fullCanon.Substring(rootPrefix.Length).Replace('\\', '/').TrimStart('/');
                if (rel.Length == 0) return;
                string ext = Path.GetExtension(rel);
                if (ext.Length == 0 || rel.EndsWith("~", StringComparison.Ordinal)) return;
                // thư mục Unity bỏ qua: .xxx, xxx~
                foreach (var part in rel.Split('/')) if (IsIgnoredSegment(part)) return;
                string assetPath = "Assets/" + rel;
                if (IsTestRunnerInitScene(assetPath)) return;
                // Bắn cho HotOnSave TRƯỚC khi lọc Skip (.dll / .so / .aar...) để HotOnSave vẫn nhập tài nguyên ngoài như Auto Refresh
                if (notifyRaw) NotifyRawAssetChanged(fullCanon);
                // code / cấu hình biên dịch / plugin (nhập là Unity tự biên dịch + nạp domain: việc của compile)
                if (Skip.Contains(ext)) return;
                bool full2 = false;
                lock (gate) { if (dirty.Count < MaxDirty) dirty.Add(assetPath); else full2 = true; }
                if (ext.Equals(".unity", StringComparison.OrdinalIgnoreCase))
                    System.Threading.Volatile.Write(ref lastSceneTouchUtcTicks, DateTime.UtcNow.Ticks);
                if (full2) Overflow();
            }
            catch (Exception ex) { LabDebug.Swallow("AssetSync.Add", ex); }
        }

        // file (trừ loại bỏ qua) sửa từ mốc since: quét Assets sau khi mất sự kiện (dùng DirectoryInfo tránh syscall riêng từng file và bỏ qua .xxx / xxx~)
        static List<string> ChangedSince(long since)
        {
            var list = new List<string>();
            var t0 = new DateTime(since, DateTimeKind.Utc);
            var stack = new Stack<DirectoryInfo>();
            stack.Push(new DirectoryInfo(root));
            while (stack.Count > 0)
            {
                var dir = stack.Pop();
                IEnumerable<FileSystemInfo> entries;
                try { entries = dir.EnumerateFileSystemInfos(); }
                catch (Exception ex) { LabDebug.Swallow("AssetSync.ChangedSinceEnum", ex); continue; }
                foreach (var entry in entries)
                {
                    if (IsIgnoredSegment(entry.Name)) continue;
                    if ((entry.Attributes & FileAttributes.Directory) != 0)
                    {
                        if (entry is DirectoryInfo sub) stack.Push(sub);
                        continue;
                    }
                    string ext = entry.Extension;
                    if (Skip.Contains(ext) || ext.Length == 0) continue;
                    DateTime w;
                    try { w = entry.LastWriteTimeUtc; }
                    catch (Exception ex) { LabDebug.Swallow("AssetSync.ChangedSinceTime", ex); continue; }
                    if (w < t0) continue;
                    string rel = entry.FullName.Substring(rootPrefix.Length).Replace('\\', '/').TrimStart('/');
                    string assetPath = "Assets/" + rel;
                    if (IsTestRunnerInitScene(assetPath)) continue;
                    list.Add(assetPath);
                }
            }
            return list;
        }

        // băm nội dung lúc nhập gần nhất (path -> MD5): sự kiện ghi mà nội dung không đổi thì bỏ
        static readonly Dictionary<string, string> seen = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        static string Hash(string p)
        {
            try
            {
                using (var md5 = System.Security.Cryptography.MD5.Create())
                using (var fs = new FileStream(p, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                    return Convert.ToBase64String(md5.ComputeHash(fs));
            }
            catch (Exception ex) { LabDebug.Swallow("AssetSync.Hash", ex); return null; }
        }

        // Chia sẻ bảng băm MD5 giữa HotOnSave và AssetSync để tránh nhập lại cùng một file không đổi hoặc nhập trùng hai lần
        internal static bool TryIsSameHash(string assetPath, out string hash)
        {
            hash = Hash(assetPath);
            if (hash == null) return false;
            lock (gate) return seen.TryGetValue(assetPath, out var prev) && prev == hash;
        }

        internal static void MarkSynced(string assetPath, string hash)
        {
            if (string.IsNullOrEmpty(assetPath)) return;
            string p = NormAssetPath(assetPath);
            lock (gate)
            {
                if (!string.IsNullOrEmpty(hash)) seen[p] = hash;
                dirty.Remove(p);
            }
        }

        public static int Dirty { get { lock (gate) return dirty.Count + (rescanSince != 0 ? 1 : 0); } }
        public static bool Watching => native != null || watcher != null;
        public static string Mode => native != null ? "native" : watcher != null ? "managed" : "off";

        static readonly HashSet<string> Skip = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".cs", ".meta", ".tmp", ".asmdef", ".asmref", ".rsp", ".dll", ".pdb", ".mdb", ".so", ".aar", ".jar", ".bundle", ".lock" };
        static readonly string[] ShaderExt = { ".shader", ".hlsl", ".cginc", ".compute", ".shadergraph", ".shadersubgraph" };
        static readonly HashSet<string> HotTexExt = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".png", ".jpg", ".jpeg" };
        static readonly HashSet<string> HotTextExt = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".json", ".txt", ".xml", ".csv", ".bytes", ".md", ".ini", ".cfg", ".toml" };
        const string DeferredPlayImportsKey = "UnityLab.AssetSync.DeferredPlayImports";
        static readonly HashSet<string> deferredPlayImports = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        static void LoadDeferredPlayImports()
        {
            try
            {
                string raw = SessionState.GetString(DeferredPlayImportsKey, "");
                if (string.IsNullOrEmpty(raw)) return;
                foreach (var p in raw.Split('\n'))
                    if (!string.IsNullOrEmpty(p)) deferredPlayImports.Add(p);
            }
            catch (Exception ex) { LabDebug.Swallow("AssetSync.LoadDeferredPlay", ex); }
        }

        static void SaveDeferredPlayImports()
        {
            try
            {
                if (deferredPlayImports.Count == 0) SessionState.EraseString(DeferredPlayImportsKey);
                else SessionState.SetString(DeferredPlayImportsKey, string.Join("\n", deferredPlayImports));
            }
            catch (Exception ex) { LabDebug.Swallow("AssetSync.SaveDeferredPlay", ex); }
        }

        static void OnPlayModeStateChanged(PlayModeStateChange s)
        {
            if (s == PlayModeStateChange.ExitingPlayMode)
                TextAssetHook.Uninstall();
            else if (s == PlayModeStateChange.EnteredEditMode)
                FlushDeferredPlayImports();
        }

        static void FlushDeferredPlayImports()
        {
            if (EditorApplication.isPlaying || deferredPlayImports.Count == 0) return;
            var list = deferredPlayImports.Where(File.Exists).ToList();
            deferredPlayImports.Clear();
            SaveDeferredPlayImports();
            if (list.Count == 0) return;
            bool batched = list.Count >= 2;
            if (batched) AssetDatabase.StartAssetEditing();
            try
            {
                foreach (var p in list)
                {
                    try
                    {
                        AssetDatabase.ImportAsset(p, ImportAssetOptions.ForceSynchronousImport);
                        string h = Hash(p);
                        if (h != null) { lock (gate) seen[p] = h; }
                    }
                    catch (Exception ex) { LabDebug.Swallow("AssetSync.FlushDeferredImport", ex); }
                }
            }
            finally
            {
                if (batched) AssetDatabase.StopAssetEditing();
            }
        }

        static bool TryReadImageSize(byte[] data, out int width, out int height)
        {
            width = 0; height = 0;
            if (data == null || data.Length < 24) return false;
            // PNG signature + IHDR chunk
            if (data[0] == 0x89 && data[1] == 0x50 && data[2] == 0x4E && data[3] == 0x47
                && data[12] == (byte)'I' && data[13] == (byte)'H' && data[14] == (byte)'D' && data[15] == (byte)'R')
            {
                width = (data[16] << 24) | (data[17] << 16) | (data[18] << 8) | data[19];
                height = (data[20] << 24) | (data[21] << 16) | (data[22] << 8) | data[23];
                return width > 0 && height > 0;
            }
            // JPEG SOF marker scan
            if (data[0] == 0xFF && data[1] == 0xD8)
            {
                int i = 2;
                while (i + 9 < data.Length)
                {
                    if (data[i] != 0xFF) { i++; continue; }
                    while (i < data.Length && data[i] == 0xFF) i++;
                    if (i >= data.Length) break;
                    byte marker = data[i++];
                    if (marker == 0xD9 || marker == 0xDA) break;
                    if (i + 2 > data.Length) break;
                    int segLen = (data[i] << 8) | data[i + 1];
                    if (segLen < 2 || i + segLen > data.Length) break;
                    if ((marker >= 0xC0 && marker <= 0xC3) || (marker >= 0xC5 && marker <= 0xC7)
                        || (marker >= 0xC9 && marker <= 0xCB) || (marker >= 0xCD && marker <= 0xCF))
                    {
                        if (i + 7 <= data.Length)
                        {
                            height = (data[i + 3] << 8) | data[i + 4];
                            width = (data[i + 5] << 8) | data[i + 6];
                            return width > 0 && height > 0;
                        }
                    }
                    i += segLen;
                }
            }
            return false;
        }

        static bool TryHotReloadTextureInPlay(string assetPath, out string detail)
        {
            detail = null;
            try
            {
                var tex = AssetDatabase.LoadAssetAtPath<Texture2D>(assetPath);
                if (tex == null) return false;
                var ti = AssetImporter.GetAtPath(assetPath) as TextureImporter;
                if (ti != null && ti.textureType == TextureImporterType.NormalMap) return false;
                byte[] raw = File.ReadAllBytes(assetPath);
                if (raw.Length == 0) return false;
                if (ti != null && ti.textureType == TextureImporterType.Sprite)
                {
                    if (!TryReadImageSize(raw, out int nw, out int nh) || nw != tex.width || nh != tex.height)
                        return false;
                }
                if (!ImageConversion.LoadImage(tex, raw, markNonReadable: false)) return false;
                detail = $"hot-reloaded texture {assetPath} in memory ({tex.width}x{tex.height}, skipped AssetImport; full import deferred until Play exits)";
                return true;
            }
            catch (Exception ex) { LabDebug.Swallow("AssetSync.HotReloadTexture", ex); return false; }
        }

        static bool TryHotReloadTextAssetInPlay(string assetPath, out string detail)
        {
            detail = null;
            try
            {
                if (assetPath.EndsWith(".atlas.txt", StringComparison.OrdinalIgnoreCase)
                    || assetPath.EndsWith(".skel.bytes", StringComparison.OrdinalIgnoreCase))
                    return false;
                var ta = AssetDatabase.LoadAssetAtPath<TextAsset>(assetPath);
                if (ta == null) return false;
                byte[] raw = File.ReadAllBytes(assetPath);
                if (assetPath.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                {
                    int headLen = Math.Min(raw.Length, 256);
                    string head = Encoding.UTF8.GetString(raw, 0, headLen);
                    if (head.IndexOf("\"skeleton\"", StringComparison.Ordinal) >= 0) return false; // để Spine hot-reload xử lý
                }
                if (!TextAssetHook.SetOverride(ta, raw)) return false;
                detail = $"hot-reloaded TextAsset {assetPath} in memory ({raw.Length} bytes, .text/.bytes return new content immediately; full import deferred until Play exits)";
                return true;
            }
            catch (Exception ex) { LabDebug.Swallow("AssetSync.HotReloadTextAsset", ex); return false; }
        }

        internal static class TextAssetHook
        {
            static readonly ConcurrentDictionary<int, (byte[] bytes, string text)> overrides = new ConcurrentDictionary<int, (byte[], string)>();
            static MethodInfo mGetText, mGetBytes;
            static Func<TextAsset, string> origGetText;
            static Func<TextAsset, byte[]> origGetBytes;
            static ModuleBuilder module;
            static int copyGen;
            static bool installed;

            static string DecodeUtf8(byte[] raw)
            {
                if (raw == null || raw.Length == 0) return "";
                int off = raw.Length >= 3 && raw[0] == 0xEF && raw[1] == 0xBB && raw[2] == 0xBF ? 3 : 0;
                return Encoding.UTF8.GetString(raw, off, raw.Length - off);
            }

            static TDelegate BuildInstanceCopy<TDelegate>(MethodInfo src) where TDelegate : Delegate
            {
                var body = src.GetMethodBody();
                if (body == null || body.ExceptionHandlingClauses.Count > 0) return null;
                if (module == null)
                    module = AssemblyBuilder.DefineDynamicAssembly(new AssemblyName("UnityLabTextAssetHook"), AssemblyBuilderAccess.Run)
                        .DefineDynamicModule("UnityLabTextAssetHook");
                var ps = new[] { src.DeclaringType }.Concat(src.GetParameters().Select(p => p.ParameterType)).ToArray();
                var tb = module.DefineType("TA" + (++copyGen), TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed);
                var copy = tb.DefineMethod("Copy", MethodAttributes.Public | MethodAttributes.Static, src.ReturnType, ps);
                SpawnHook.CopyIl(src, copy.GetILGenerator());
                var t = tb.CreateType();
                var mi = t.GetMethod("Copy");
                HotPatch.ActiveBackend.SkipVisibility(mi);
                return (TDelegate)Delegate.CreateDelegate(typeof(TDelegate), mi);
            }

            static bool EnsureInstalled()
            {
                if (installed) return true;
                if (!HotPatch.ActiveBackend.IsSupported(out _) || !HotPatch.Visibility.Ready) return false;
                try
                {
                    mGetText = mGetText ?? typeof(TextAsset).GetProperty("text", BindingFlags.Public | BindingFlags.Instance)?.GetGetMethod();
                    mGetBytes = mGetBytes ?? typeof(TextAsset).GetProperty("bytes", BindingFlags.Public | BindingFlags.Instance)?.GetGetMethod();
                    if (mGetText == null || mGetBytes == null) return false;
                    if (origGetText == null) origGetText = BuildInstanceCopy<Func<TextAsset, string>>(mGetText);
                    if (origGetBytes == null) origGetBytes = BuildInstanceCopy<Func<TextAsset, byte[]>>(mGetBytes);
                    if (origGetText == null || origGetBytes == null) return false;
                    var hookText = typeof(TextAssetHook).GetMethod(nameof(HookGetText), BindingFlags.NonPublic | BindingFlags.Static);
                    var hookBytes = typeof(TextAssetHook).GetMethod(nameof(HookGetBytes), BindingFlags.NonPublic | BindingFlags.Static);
                    HotPatch.ActiveBackend.Redirect(mGetText, hookText, false);
                    HotPatch.ActiveBackend.Redirect(mGetBytes, hookBytes, false);
                    installed = true;
                    return true;
                }
                catch (Exception ex)
                {
                    LabDebug.Swallow("AssetSync.TextAssetHook.Install", ex);
                    Uninstall();
                    return false;
                }
            }

            public static bool SetOverride(TextAsset ta, byte[] raw)
            {
                if (ta == null || raw == null || !EnsureInstalled()) return false;
                overrides[ta.GetInstanceID()] = (raw, DecodeUtf8(raw));
                return true;
            }

            public static void Uninstall()
            {
                if (installed)
                {
                    installed = false;
                    if (mGetText != null) try { HotPatch.ActiveBackend.Restore(mGetText); } catch (Exception ex) { LabDebug.Swallow("AssetSync.RestoreGetText", ex); }
                    if (mGetBytes != null) try { HotPatch.ActiveBackend.Restore(mGetBytes); } catch (Exception ex) { LabDebug.Swallow("AssetSync.RestoreGetBytes", ex); }
                }
                overrides.Clear();
            }

            static string HookGetText(TextAsset self)
            {
                if (!ReferenceEquals(self, null) && overrides.TryGetValue(self.GetInstanceID(), out var ov))
                    return ov.text;
                return origGetText(self);
            }

            static byte[] HookGetBytes(TextAsset self)
            {
                if (!ReferenceEquals(self, null) && overrides.TryGetValue(self.GetInstanceID(), out var ov))
                {
                    var copy = new byte[ov.bytes.Length];
                    Buffer.BlockCopy(ov.bytes, 0, copy, 0, ov.bytes.Length);
                    return copy;
                }
                return origGetBytes(self);
            }
        }

        public static Dictionary<string, object> Run(Dictionary<string, object> a)
        {
            a = a ?? new Dictionary<string, object>();
            var sw = System.Diagnostics.Stopwatch.StartNew();
            // Đợi ngắn (tối đa 500 ms) nếu vừa có thư mục chuyển vào đang mở rộng trên ThreadPool
            while (System.Threading.Volatile.Read(ref pendingExpansions) > 0 && sw.ElapsedMilliseconds < 500)
                System.Threading.Thread.Sleep(2);
            bool force = a.TryGetValue("force", out var fv) && fv is bool fb && fb;
            var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var explicitPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            long since;
            lock (gate) { foreach (var p in dirty) paths.Add(p); dirty.Clear(); since = rescanSince; rescanSince = 0; }
            var notesEarly = new List<object>();
            var reloadedScenes = new List<object>();
            if (since != 0)
            {
                // mất sự kiện: quét lại. Nhiều file (git checkout...) mà không Play: một lần Refresh của Unity nhanh hơn nhập từng file
                var found = ChangedSince(since);
                if (found.Count > 200 && !EditorApplication.isPlaying)
                {
                    var openInFound = found.Where(p => p.EndsWith(".unity", StringComparison.OrdinalIgnoreCase) && !IsTestRunnerInitScene(p) && FindLoadedSceneByPath(p).IsValid()).ToList();
                    using (CompileGuard.Allow()) AssetDatabase.Refresh();
                    foreach (var sp in openInFound)
                        if (TryReloadOpenScene(sp, force, out var sm) && sm == "reloaded") reloadedScenes.Add(sp);
                    ClearOpenScenesChangedOnDisk();
                    notesEarly.Add($"the file watcher missed events (too many changes at once): refreshed the whole Assets folder ({found.Count} changed files)");
                    paths.Clear();
                }
                else
                {
                    foreach (var p in found) paths.Add(p);
                    notesEarly.Add($"the file watcher missed events (too many changes at once): rescanned Assets, {found.Count} file(s) changed");
                }
            }
            if (a.TryGetValue("paths", out var pv) && pv is List<object> extra)
            {
                string projRoot = Path.GetFullPath(Path.Combine(root, "..")).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                string assetsPrefix = Path.Combine(projRoot, "Assets") + Path.DirectorySeparatorChar;
                string packagesPrefix = Path.Combine(projRoot, "Packages") + Path.DirectorySeparatorChar;
                foreach (var raw in extra.OfType<string>())
                {
                    string p = raw.Trim().Replace('\\', '/');
                    if (p.Length == 0 || p.IndexOf("..", StringComparison.Ordinal) >= 0) continue;
                    bool inAssets = p.StartsWith("Assets/", StringComparison.OrdinalIgnoreCase);
                    bool inPackages = p.StartsWith("Packages/", StringComparison.OrdinalIgnoreCase);
                    if (!inAssets && !inPackages) continue;
                    try
                    {
                        string canon = Path.GetFullPath(Path.Combine(projRoot, p.Replace('/', Path.DirectorySeparatorChar)));
                        if (inAssets && !canon.StartsWith(assetsPrefix, StringComparison.OrdinalIgnoreCase)) continue;
                        if (inPackages && !canon.StartsWith(packagesPrefix, StringComparison.OrdinalIgnoreCase)) continue;
                    }
                    catch (Exception ex) { LabDebug.Swallow("AssetSync.ValidateExtraPath", ex); continue; }
                    string ext = Path.GetExtension(p);
                    if (ext.Length > 0 && !Skip.Contains(ext) && !IsTestRunnerInitScene(p))
                    {
                        paths.Add(p);
                        explicitPaths.Add(p);
                    }
                }
            }
            bool spineAll = a.TryGetValue("spine", out var sv) && sv is bool sb && sb;
            bool playing = EditorApplication.isPlaying;
            var imported = new List<object>();
            var hotAssets = new List<object>();
            var notes = new List<object>(notesEarly);
            var stale = new List<object>();
            var prefabs = new List<object>();
            var changed = new List<string>();
            var nonScene = new List<(string path, string ext, string hash, Hash128 before)>();
            foreach (var p in paths)
            {
                if (!File.Exists(p) || IsTestRunnerInitScene(p)) continue;
                string ext = Path.GetExtension(p).ToLowerInvariant();
                if (ext == ".unity")
                {
                    var openSc = FindLoadedSceneByPath(p);
                    if (playing)
                    {
                        lock (gate) dirty.Add(p);
                        if (openSc.IsValid())
                            stale.Add(new Dictionary<string, object> { ["what"] = $"scene {p}", ["live"] = 1, ["why"] = "cannot reload open scene during Play mode" });
                        continue;
                    }
                    string sh = Hash(p);
                    bool sameHash;
                    lock (gate) sameHash = sh != null && seen.TryGetValue(p, out var prevScene) && prevScene == sh;
                    if (openSc.IsValid())
                    {
                        if (sameHash && !(force && explicitPaths.Contains(p)))
                        {
                            if (explicitPaths.Contains(p))
                            {
                                DateTime autoAt;
                                bool hadAuto;
                                lock (gate) hadAuto = recentlyAutoReloaded.TryGetValue(p, out autoAt);
                                if (hadAuto && (DateTime.UtcNow - autoAt).TotalSeconds < 10)
                                    notes.Add($"scene {p} was already auto-reloaded {(DateTime.UtcNow - autoAt).TotalSeconds:0.0}s ago");
                            }
                            continue;
                        }
                        try
                        {
                            if (TryReloadOpenScene(p, force, out var msg))
                            {
                                if (msg == "reloaded")
                                {
                                    reloadedScenes.Add(p);
                                    imported.Add(p);
                                }
                            }
                            else if (msg == "dirty")
                            {
                                stale.Add(new Dictionary<string, object> { ["what"] = $"scene {p}", ["live"] = 1, ["why"] = "scene has unsaved changes in Editor (pass force: true to discard and reload)" });
                                notes.Add($"scene {p} has unsaved changes in Editor: save/discard or pass force: true to reload");
                            }
                        }
                        catch (Exception e) { notes.Add($"reloading scene {p} failed: {e.Message}"); }
                        continue;
                    }
                    if (sameHash) continue;
                    try
                    {
                        var before = AssetDatabase.GetAssetDependencyHash(p);
                        AssetDatabase.ImportAsset(p, ImportAssetOptions.ForceSynchronousImport);
                        var after = AssetDatabase.GetAssetDependencyHash(p);
                        if (sh != null) { lock (gate) seen[p] = sh; PersistSceneHashes(); }
                        if (!before.isValid || before != after) imported.Add(p);
                    }
                    catch (Exception e) { notes.Add($"importing {p} failed: {e.Message}"); }
                    continue;
                }
                // nội dung y như lần nhập trước (Unity tự ghi lại file sau khi nhập / lưu): bỏ, không thì mỗi lần compile lại nhập + đồng bộ lại
                string h = Hash(p);
                bool sameNonScene;
                lock (gate) sameNonScene = h != null && seen.TryGetValue(p, out var prev) && prev == h;
                if (sameNonScene) continue;
                // Lúc Play: nạp thẳng Texture2D (PNG/JPG) hoặc TextAsset (JSON/TXT/XML/CSV/BYTES) vào bộ nhớ, né 0,5–3 s ImportAsset/nén ảnh
                if (playing && !force)
                {
                    string hotDetail = null;
                    bool hotOk = HotTexExt.Contains(ext) ? TryHotReloadTextureInPlay(p, out hotDetail)
                        : HotTextExt.Contains(ext) && TryHotReloadTextAssetInPlay(p, out hotDetail);
                    if (hotOk)
                    {
                        if (h != null) { lock (gate) seen[p] = h; }
                        deferredPlayImports.Add(p);
                        SaveDeferredPlayImports();
                        imported.Add(p);
                        hotAssets.Add(p);
                        if (!string.IsNullOrEmpty(hotDetail)) notes.Add(hotDetail);
                        continue;
                    }
                }
                nonScene.Add((p, ext, h, AssetDatabase.GetAssetDependencyHash(p)));
            }
            if (nonScene.Count > 0)
            {
                // Gom nhiều asset vào một khối StartAssetEditing/StopAssetEditing duy nhất để tận dụng AssetImportWorker song song
                // và chỉ chạy OnPostprocessAllAssets / ghi LMDB một lần thay vì N giao dịch tuần tự.
                bool batched = nonScene.Count >= 2;
                var failed = new HashSet<int>();
                if (batched) AssetDatabase.StartAssetEditing();
                try
                {
                    for (int i = 0; i < nonScene.Count; i++)
                    {
                        try { AssetDatabase.ImportAsset(nonScene[i].path, ImportAssetOptions.ForceSynchronousImport); }
                        catch (Exception e) { failed.Add(i); notes.Add($"importing {nonScene[i].path} failed: {e.Message}"); }
                    }
                }
                finally
                {
                    if (batched) AssetDatabase.StopAssetEditing();
                }
                for (int i = 0; i < nonScene.Count; i++)
                {
                    if (failed.Contains(i)) continue;
                    var item = nonScene[i];
                    var after = AssetDatabase.GetAssetDependencyHash(item.path);
                    if (item.hash != null) { lock (gate) seen[item.path] = item.hash; }
                    bool real = !item.before.isValid || item.before != after;
                    if (real || item.ext == ".prefab" || item.ext == ".mat") changed.Add(item.path);
                    if (real) imported.Add(item.path);
                }
            }
            var r = new Dictionary<string, object> { ["ok"] = true, ["imported"] = imported, ["playing"] = playing };
            if (hotAssets.Count > 0) r["hotAssets"] = hotAssets;
            if (reloadedScenes.Count > 0) r["reloadedScenes"] = reloadedScenes;
            // shader: Unity dựng object Shader MỚI khi nhập lại; material trong bộ nhớ (cả bản clone lúc chạy) còn giữ object cũ -> gán object
            // hiện tại cùng tên (Shader.Find), cả shader phụ thuộc file .hlsl / .cginc vừa đổi
            if (changed.Any(p => ShaderExt.Contains(Path.GetExtension(p).ToLowerInvariant())))
            {
                int mats = 0, runtime = 0;
                var current = new Dictionary<string, Shader>();
                foreach (var p in changed) { var s = AssetDatabase.LoadAssetAtPath<Shader>(p); if (s != null) current[s.name] = s; }
                foreach (var m in Resources.FindObjectsOfTypeAll<Material>())
                {
                    if (m == null || m.shader == null) continue;
                    string name = m.shader.name;
                    if (!current.TryGetValue(name, out var sh)) current[name] = sh = Shader.Find(name);
                    if (sh == null) continue;
                    m.shader = sh;
                    mats++;
                    if (!EditorUtility.IsPersistent(m)) runtime++;
                }
                r["materialsRefreshed"] = mats;
                if (runtime > 0) notes.Add($"shader changed: re-assigned the shader of {mats} material(s) in memory, {runtime} of them created at runtime (new Material / renderer.material)");
            }
            if (playing)
            {
                var changedMats = changed.Where(p => p.EndsWith(".mat", StringComparison.OrdinalIgnoreCase)).ToList();
                if (changedMats.Count > 0)
                {
                    var runtimeMats = Resources.FindObjectsOfTypeAll<Material>().Where(m => m != null && !EditorUtility.IsPersistent(m)).ToList();
                    foreach (var p in changedMats)
                    {
                        var mat = AssetDatabase.LoadAssetAtPath<Material>(p);
                        if (mat == null) continue;
                        int copies = runtimeMats.Count(m => m != mat && m.shader == mat.shader
                            && (m.name == mat.name || m.name == mat.name + " (Instance)"));
                        if (copies > 0) stale.Add(new Dictionary<string, object> { ["what"] = $"material {p}", ["live"] = copies,
                            ["why"] = "runtime copies (renderer.material / new Material(asset)) keep the old values" });
                    }
                }
                foreach (var p in changed.Where(p => p.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase)))
                {
                    try { var pr = SyncPrefab(p, stale); if (pr != null) prefabs.Add(pr); }
                    catch (Exception e) { notes.Add($"syncing prefab {p} into live objects failed: {e.Message}"); stale.Add(new Dictionary<string, object> { ["what"] = $"prefab {p}", ["live"] = 1, ["why"] = e.Message }); }
                }
            }
            var spine = Spine.Reload(changed, spineAll, notes);
            if (spine != null) r["spine"] = spine;
            if (prefabs.Count > 0) r["prefabs"] = prefabs;
            r["stale"] = stale;
            r["notes"] = notes;
            r["ms"] = sw.ElapsedMilliseconds;
            return r;
        }

        // ---------- prefab: đồng bộ phần THÊM vào instance đang chạy ----------

        static Dictionary<string, object> SyncPrefab(string path, List<object> stale)
        {
            var asset = AssetDatabase.LoadAssetAtPath<GameObject>(path);
            if (asset == null) return null;
            var roots = new List<GameObject>();
            foreach (var t in Resources.FindObjectsOfTypeAll<Transform>())
            {
                if (t == null) continue;
                var go = t.gameObject;
                if (EditorUtility.IsPersistent(go) || !go.scene.IsValid() || (go.hideFlags & HideFlags.HideAndDontSave) == HideFlags.HideAndDontSave) continue;
                bool linked = PrefabUtility.GetNearestPrefabInstanceRoot(go) == go && PrefabUtility.GetPrefabAssetPathOfNearestInstanceRoot(go) == path;
                if (linked || go.name == asset.name + "(Clone)") roots.Add(go);
            }
            int added = 0, wired = 0;
            var notSynced = new List<string>();
            foreach (var inst in roots)
            {
                var map = new Dictionary<Object, Object>();       // object trong prefab -> object tương ứng của instance
                var addedSrc = new List<GameObject>();
                var pairs = new List<(GameObject src, GameObject dst)>();
                Match(asset.transform, inst.transform, map, addedSrc, pairs, notSynced);
                // nhánh con mới: Instantiate dưới cha tạm ĐANG TẮT (chưa Awake), nối lại tham chiếu, rồi gắn vào cha thật
                var holder = new GameObject("__UnityLabPrefabSync") { hideFlags = HideFlags.HideAndDontSave };
                holder.SetActive(false);
                var clones = new List<(GameObject src, GameObject clone)>();
                try
                {
                    foreach (var src in addedSrc)
                    {
                        var clone = Object.Instantiate(src, holder.transform, false);
                        clone.name = src.name;
                        clones.Add((src, clone));
                        MapTree(src.transform, clone.transform, map);
                    }
                    foreach (var (src, clone) in clones)
                        foreach (var c in clone.GetComponentsInChildren<Component>(true)) Remap(c, path, map);
                    foreach (var (src, clone) in clones)
                    {
                        var parent = (Transform)map[src.transform.parent];
                        clone.transform.SetParent(parent, false);
                        clone.transform.SetSiblingIndex(Math.Min(src.transform.GetSiblingIndex(), parent.childCount - 1));
                        added++;
                    }
                }
                finally { Object.DestroyImmediate(holder); }
                // component có sẵn: field tham chiếu đang trống mà trong prefab trỏ tới node mới -> nối
                var fresh = new HashSet<Object>(clones.SelectMany(x => x.src.GetComponentsInChildren<Component>(true).Cast<Object>()
                    .Concat(x.src.GetComponentsInChildren<Transform>(true).Select(t => (Object)t.gameObject))));
                if (fresh.Count > 0)
                    foreach (var (src, dst) in pairs)
                        foreach (var (sc, dc) in ComponentPairs(src, dst))
                        {
                        using (var so = new SerializedObject(sc))
                        using (var dso = new SerializedObject(dc))
                        {
                            var it = so.GetIterator();
                            bool any = false;
                            while (it.Next(true))
                            {
                                if (it.propertyType != SerializedPropertyType.ObjectReference || it.objectReferenceValue == null) continue;
                                if (!fresh.Contains(it.objectReferenceValue) || !map.TryGetValue(it.objectReferenceValue, out var to)) continue;
                                var dp = dso.FindProperty(it.propertyPath);
                                if (dp == null || dp.objectReferenceValue != null) continue;
                                dp.objectReferenceValue = to;
                                any = true;
                                wired++;
                            }
                            if (any) dso.ApplyModifiedPropertiesWithoutUndo();
                        }
                        }
            }
            if (roots.Count > 0 && notSynced.Count > 0)
                stale.Add(new Dictionary<string, object> { ["what"] = $"prefab {path}", ["live"] = roots.Count, ["why"] = string.Join("; ", notSynced.Distinct().Take(8)) });
            return new Dictionary<string, object>
            {
                ["path"] = path, ["instances"] = roots.Count, ["addedNodes"] = added, ["wiredFields"] = wired,
                ["notSynced"] = notSynced.Distinct().Take(20).Cast<object>().ToList(),
            };
        }

        // ghép cây prefab với cây instance theo tên con (k-th con trùng tên ghép với k-th); con chỉ có trong prefab -> addedSrc
        static void Match(Transform src, Transform dst, Dictionary<Object, Object> map, List<GameObject> addedSrc, List<(GameObject, GameObject)> pairs, List<string> notSynced)
        {
            map[src] = dst;
            map[src.gameObject] = dst.gameObject;
            pairs.Add((src.gameObject, dst.gameObject));
            foreach (var (sc, dc) in ComponentPairs(src.gameObject, dst.gameObject)) map[sc] = dc;
            var srcTypes = src.GetComponents<Component>().Where(c => c != null).GroupBy(c => c.GetType());
            foreach (var g in srcTypes)
            {
                int have = dst.GetComponents(g.Key).Length;
                if (g.Count() > have) notSynced.Add($"new component {g.Key.Name} on existing node {RelPath(src)}");
            }
            var used = new HashSet<Transform>();
            var dstKids = Enumerable.Range(0, dst.childCount).Select(dst.GetChild).ToList();
            var srcKids = Enumerable.Range(0, src.childCount).Select(src.GetChild).ToList();
            foreach (var c in srcKids)
            {
                var d = dstKids.FirstOrDefault(x => !used.Contains(x) && x.name == c.name);
                if (d == null) { addedSrc.Add(c.gameObject); continue; }
                used.Add(d);
                Match(c, d, map, addedSrc, pairs, notSynced);
            }
            // con chỉ có ở instance: có thể do game tạo lúc chạy -> không coi là "bị xóa khỏi prefab"
        }

        static void MapTree(Transform src, Transform clone, Dictionary<Object, Object> map)
        {
            map[src] = clone;
            map[src.gameObject] = clone.gameObject;
            foreach (var (sc, cc) in ComponentPairs(src.gameObject, clone.gameObject)) map[sc] = cc;
            for (int i = 0; i < src.childCount && i < clone.childCount; i++) MapTree(src.GetChild(i), clone.GetChild(i), map);
        }

        static IEnumerable<(Component, Component)> ComponentPairs(GameObject src, GameObject dst)
        {
            foreach (var g in src.GetComponents<Component>().Where(c => c != null).GroupBy(c => c.GetType()))
            {
                var d = dst.GetComponents(g.Key);
                int i = 0;
                foreach (var c in g) { if (i < d.Length) yield return (c, d[i]); i++; }
            }
        }

        // tham chiếu còn trỏ vào object trong prefab (ngoài nhánh vừa chép) -> object tương ứng của instance
        static void Remap(Component c, string prefabPath, Dictionary<Object, Object> map)
        {
            if (c == null || c is Transform) return;
            using (var so = new SerializedObject(c))
            {
                var it = so.GetIterator();
                bool any = false;
                while (it.Next(true))
                {
                    if (it.propertyType != SerializedPropertyType.ObjectReference) continue;
                    var v = it.objectReferenceValue;
                    if (v == null || !EditorUtility.IsPersistent(v) || AssetDatabase.GetAssetPath(v) != prefabPath) continue;
                    if (map.TryGetValue(v, out var to)) { it.objectReferenceValue = to; any = true; }
                }
                if (any) so.ApplyModifiedPropertiesWithoutUndo();
            }
        }

        static string RelPath(Transform t)
        {
            var parts = new List<string>();
            for (var x = t; x != null && x.parent != null; x = x.parent) parts.Insert(0, x.name);
            return parts.Count == 0 ? "(root)" : string.Join("/", parts);
        }

        // ---------- Spine (qua reflection) ----------

        internal static class Spine
        {
            const BindingFlags All = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

            static bool typesResolved;
            static Type cachedDataType;
            static Type[] cachedRendererTypes;

            static Type Find(string name) => AppDomain.CurrentDomain.GetAssemblies().Select(x => { try { return x.GetType(name, false); } catch (Exception ex) { LabDebug.Swallow("AssetSync.SpineFindType", ex); return null; } }).FirstOrDefault(t => t != null);

            static void EnsureTypes()
            {
                if (typesResolved) return;
                typesResolved = true;
                cachedDataType = Find("Spine.Unity.SkeletonDataAsset");
                if (cachedDataType != null)
                    cachedRendererTypes = new[] { Find("Spine.Unity.SkeletonRenderer"), Find("Spine.Unity.SkeletonGraphic") }.Where(t => t != null).ToArray();
            }

            public static Dictionary<string, object> Reload(List<string> changed, bool all, List<object> notes)
            {
                if (!all && (changed == null || changed.Count == 0)) return null;
                EnsureTypes();
                if (cachedDataType == null || cachedRendererTypes == null || cachedRendererTypes.Length == 0) return null;
                var rendererTypes = cachedRendererTypes;
                var live = rendererTypes.SelectMany(t => Resources.FindObjectsOfTypeAll(t)).OfType<Component>()
                    .Where(c => c != null && !EditorUtility.IsPersistent(c) && c.gameObject.scene.IsValid()).ToList();
                var byData = live.GroupBy(c => Get(c, "skeletonDataAsset") as Object).Where(g => g.Key != null).ToList();
                var targets = new List<IGrouping<Object, Component>>();
                foreach (var g in byData)
                {
                    if (all) { targets.Add(g); continue; }
                    var files = DataFiles(g.Key);
                    if (changed.Any(p => files.Contains(p, StringComparer.OrdinalIgnoreCase))) targets.Add(g);
                }
                if (!all && targets.Count == 0) return null;
                int rebuilt = 0;
                foreach (var g in targets)
                {
                    var states = g.Select(c => (c, Capture(c))).ToList();
                    foreach (var atlas in (Get(g.Key, "atlasAssets") as Array ?? Array.Empty<object>()).Cast<object>())
                        if (atlas != null) Call(atlas, "Clear");
                    Call(g.Key, "Clear");
                    foreach (var (c, st) in states)
                    {
                        try
                        {
                            var init = c.GetType().GetMethods(All).FirstOrDefault(m => m.Name == "Initialize" && m.GetParameters().Length >= 1 && m.GetParameters()[0].ParameterType == typeof(bool));
                            if (init == null) continue;
                            var ps = init.GetParameters();
                            var args = new object[ps.Length];
                            args[0] = true;
                            for (int i = 1; i < ps.Length; i++) args[i] = ps[i].HasDefaultValue ? ps[i].DefaultValue : (ps[i].ParameterType.IsValueType ? Activator.CreateInstance(ps[i].ParameterType) : null);
                            init.Invoke(c, args);
                            Restore(c, st);
                            rebuilt++;
                        }
                        catch (Exception e)
                        {
                            var ie = e is TargetInvocationException && e.InnerException != null ? e.InnerException : e;
                            notes.Add($"rebuilding Spine skeleton on {c.name} failed: {ie.Message}");
                        }
                    }
                }
                if (rebuilt > 0) notes.Add($"Spine: reloaded {targets.Count} skeleton data asset(s) and rebuilt {rebuilt} live skeleton(s), keeping skin, animation and track time");
                return new Dictionary<string, object> { ["dataAssets"] = targets.Count, ["skeletons"] = rebuilt };
            }

            static HashSet<string> DataFiles(Object data)
            {
                var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                void AddObj(object o) { if (o is Object uo && uo != null) { var p = AssetDatabase.GetAssetPath(uo); if (!string.IsNullOrEmpty(p)) set.Add(p); } }
                AddObj(data);
                AddObj(Get(data, "skeletonJSON"));
                foreach (var atlas in (Get(data, "atlasAssets") as Array ?? Array.Empty<object>()).Cast<object>())
                {
                    AddObj(atlas);
                    AddObj(Get(atlas, "atlasFile"));
                    foreach (var m in (Get(atlas, "materials") as Array ?? Array.Empty<object>()).Cast<object>())
                    {
                        AddObj(m);
                        if (m is Material mm && mm != null) AddObj(mm.mainTexture);
                    }
                }
                return set;
            }

            sealed class State { public string skin; public List<(int track, string anim, bool loop, float time, float timeScale, float alpha)> tracks = new List<(int, string, bool, float, float, float)>(); }

            static State Capture(Component c)
            {
                var st = new State();
                try
                {
                    var skel = Get(c, "Skeleton");
                    st.skin = Get(Get(skel, "Skin"), "Name") as string;
                    var tracks = Get(Get(c, "AnimationState"), "Tracks");
                    var items = Get(tracks, "Items") as Array;
                    int count = Get(tracks, "Count") is int n ? n : 0;
                    for (int i = 0; i < count && items != null && i < items.Length; i++)
                    {
                        var e = items.GetValue(i);
                        if (e == null) continue;
                        var anim = Get(Get(e, "Animation"), "Name") as string;
                        if (anim == null) continue;
                        st.tracks.Add((i, anim, Get(e, "Loop") is bool l && l, F(Get(e, "TrackTime")), F(Get(e, "TimeScale"), 1), F(Get(e, "Alpha"), 1)));
                    }
                }
                catch (Exception ex) { LabDebug.Swallow("AssetSync.SpineCapture", ex); }
                return st;
            }

            static void Restore(Component c, State st)
            {
                var skel = Get(c, "Skeleton");
                if (skel != null && !string.IsNullOrEmpty(st.skin))
                {
                    try { Call(skel, "SetSkin", st.skin); Call(skel, "SetSlotsToSetupPose"); }
                    catch (Exception ex) { LabDebug.Swallow("AssetSync.SpineSetSkin", ex); }
                }
                var state = Get(c, "AnimationState");
                if (state == null) return;
                var set = state.GetType().GetMethod("SetAnimation", new[] { typeof(int), typeof(string), typeof(bool) });
                foreach (var t in st.tracks)
                {
                    try
                    {
                        var e = set?.Invoke(state, new object[] { t.track, t.anim, t.loop });
                        if (e == null) continue;
                        SetP(e, "TrackTime", t.time);
                        SetP(e, "TimeScale", t.timeScale);
                        SetP(e, "Alpha", t.alpha);
                    }
                    catch (Exception ex) { LabDebug.Swallow("AssetSync.SpineRestoreTrack", ex); }
                }
            }

            static float F(object o, float def = 0) => o is float f ? f : def;

            static object Get(object o, string name)
            {
                if (o == null) return null;
                var t = o.GetType();
                var p = t.GetProperty(name, All);
                if (p != null && p.GetIndexParameters().Length == 0) { try { return p.GetValue(o); } catch (Exception ex) { LabDebug.Swallow("AssetSync.SpineGetProp", ex); return null; } }
                var f = t.GetField(name, All);
                return f?.GetValue(o);
            }

            static void SetP(object o, string name, object v)
            {
                var p = o.GetType().GetProperty(name, All);
                if (p != null && p.CanWrite) p.SetValue(o, v);
            }

            static void Call(object o, string name, params object[] args)
            {
                var m = o.GetType().GetMethods(All).FirstOrDefault(x => x.Name == name && x.GetParameters().Length == args.Length);
                m?.Invoke(o, args);
            }
        }
    }
}
