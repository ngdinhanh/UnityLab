// Dọn mục "UnityLab" mà lệnh gamesize thêm vào GameViewSizes.asset (%APPDATA%\Unity\Editor-5.x\Preferences, dùng chung mọi Unity Editor
// của người dùng). Lúc gamesize lần đầu trong phiên: chép file ra Library/UnityLab/GameViewSizes.before. Khi Unity tắt (quitting) hoặc
// lần mở sau (lỡ crash, còn dấu Library/UnityLab/gamesize.used): xóa mục qua API nội bộ GameViewSizes rồi lưu; file vẫn khác bản chép mà
// bản chép chính là nội dung trước khi bridge đụng tới, và từ đó file không đổi gì khác -> ghi lại nguyên bản chép (giống từng byte).
using System;
using System.IO;
using System.Linq;
using System.Reflection;
using UnityEditor;
using UnityEditorInternal;

namespace PsAssistant.UI.Editor
{
    [InitializeOnLoad]
    public static class GameSizeCleanup
    {
        public const string EntryName = "UnityLab";
        static string Dir => Path.Combine(Directory.GetCurrentDirectory(), "Library", "UnityLab");
        static string Marker => Path.Combine(Dir, "gamesize.used");
        static string BackupFile => Path.Combine(Dir, "GameViewSizes.before");
        static string Prefs => Path.Combine(InternalEditorUtility.unityPreferencesFolder, "GameViewSizes.asset");

        static GameSizeCleanup()
        {
            // AssetImportWorker (tự tắt định kỳ giữa phiên) và batchmode không bật bridge (CI build của game): không được đụng tới
            // GameViewSizes.asset dùng chung hay xóa dấu / bản chép của Editor chính đang dùng gamesize
            if (!UnityLab.BridgeServer.ShouldRun()) return;
            EditorApplication.quitting += Cleanup;
            // lần trước tắt không kịp dọn (crash, bị kill): dọn ngay khi mở lại, nếu phiên này chưa dùng gamesize
            if (File.Exists(Marker) && !SessionState.GetBool("UnityLab.GameSizeUsed", false)) EditorApplication.delayCall += Cleanup;
        }

        static string LockFile => Path.Combine(InternalEditorUtility.unityPreferencesFolder, "GameViewSizes.unitylab.lock");

        internal static IDisposable AcquireLock()
        {
            string lf = LockFile;
            string dir = Path.GetDirectoryName(lf);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            for (int attempt = 0; attempt < 40; attempt++)
            {
                try
                {
                    return new FileStream(lf, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
                }
                catch (IOException ex)
                {
                    UnityLab.LabDebug.Swallow("GameSizeCleanup.LockRetry", ex);
                    System.Threading.Thread.Sleep(25);
                }
                catch (UnauthorizedAccessException ex)
                {
                    UnityLab.LabDebug.Swallow("GameSizeCleanup.LockAccess", ex);
                    System.Threading.Thread.Sleep(25);
                }
            }
            return null;
        }

        public static void Backup()
        {
            if (File.Exists(BackupFile) || !File.Exists(Prefs)) return;
            Directory.CreateDirectory(Dir);
            File.Copy(Prefs, BackupFile);
        }

        public static void MarkUsed()
        {
            SessionState.SetBool("UnityLab.GameSizeUsed", true);
            Directory.CreateDirectory(Dir);
            File.WriteAllText(Marker, DateTime.Now.ToString("o"));
        }

        public static void Cleanup()
        {
            try
            {
                using (AcquireLock())
                {
                    RemoveOurSizes(save: true);
                    // chạy ẩn: GameView chỉ có vì gamesize tạo ra (SetCustomRenderingResolution); để lại thì Screen giữ cỡ khác 640x480 và Play tụt FPS
                    // cho cả phiên -> đóng
                    if (UnityEngine.Application.isBatchMode)
                    {
                        var gv = typeof(UnityEditor.Editor).Assembly.GetType("UnityEditor.GameView");
                        if (gv != null) foreach (var w in UnityEngine.Resources.FindObjectsOfTypeAll(gv)) (w as EditorWindow)?.Close();
                    }
                    if (File.Exists(BackupFile) && File.Exists(Prefs))
                    {
                        var before = File.ReadAllBytes(BackupFile);
                        var now = File.ReadAllBytes(Prefs);
                        // bỏ mục của mình mà file vẫn khác: do cách Unity ghi lại (thứ tự, định dạng). Chỉ ghi đè khi file không còn mục lạ nào
                        // khác bản chép ngoài mục của mình đã bỏ -> so số mục custom
                        if (!before.SequenceEqual(now) && CountEntries(now) == CountEntries(before)) File.WriteAllBytes(Prefs, before);
                    }
                    if (File.Exists(BackupFile)) File.Delete(BackupFile);
                    if (File.Exists(Marker)) File.Delete(Marker);
                    SessionState.EraseBool("UnityLab.GameSizeUsed");
                }
            }
            catch (Exception e) { UnityEngine.Debug.LogWarning("[UnityLab] could not clean up the Game view size entry: " + e.Message); }
        }

        static int CountEntries(byte[] yaml) => System.Text.Encoding.UTF8.GetString(yaml).Split('\n').Count(l => l.TrimStart().StartsWith("- m_BaseText:", StringComparison.Ordinal));

        // xóa mọi mục tên "UnityLab" ở mọi nhóm (Standalone, Android, iOS...) qua GameViewSizes (internal)
        public static int RemoveOurSizes(bool save)
        {
            var asm = typeof(UnityEditor.Editor).Assembly;
            var sizesType = asm.GetType("UnityEditor.GameViewSizes");
            var groupEnum = asm.GetType("UnityEditor.GameViewSizeGroupType");
            if (sizesType == null || groupEnum == null) return 0;
            var instance = typeof(ScriptableSingleton<>).MakeGenericType(sizesType).GetProperty("instance", BindingFlags.Public | BindingFlags.Static)?.GetValue(null);
            if (instance == null) return 0;
            var getGroup = sizesType.GetMethod("GetGroup", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            if (getGroup == null) return 0;
            int removed = 0;
            foreach (var g in Enum.GetValues(groupEnum))
            {
                object group;
                try { group = getGroup.Invoke(instance, new[] { g }); }
                catch (Exception ex) { UnityLab.LabDebug.Swallow("GameSizeCleanup.GetGroup", ex); continue; }
                if (group == null) continue;
                var gt = group.GetType();
                var getTotal = gt.GetMethod("GetTotalCount");
                var getBuiltin = gt.GetMethod("GetBuiltinCount");
                var getSize = gt.GetMethod("GetGameViewSize");
                var remove = gt.GetMethod("RemoveCustomSize");
                if (getTotal == null || getBuiltin == null || getSize == null || remove == null) continue;
                int total = (int)getTotal.Invoke(group, null);
                int builtin = (int)getBuiltin.Invoke(group, null);
                for (int i = total - 1; i >= builtin; i--)
                {
                    var size = getSize.Invoke(group, new object[] { i });
                    var text = size?.GetType().GetProperty("baseText")?.GetValue(size) as string;
                    if (text != EntryName) continue;
                    remove.Invoke(group, new object[] { i });
                    removed++;
                }
            }
            if (removed > 0 && save) sizesType.GetMethod("SaveToHDD", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)?.Invoke(instance, null);
            return removed;
        }
    }
}
