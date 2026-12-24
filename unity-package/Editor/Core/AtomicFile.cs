// Ghi file trạng thái (bridge.json, token.txt, bản vá đã lưu...) qua file tạm rồi thay thế: tiến trình khác (client, external-tool) đọc cùng lúc
// thấy bản cũ hoặc bản mới, không bao giờ thấy file rỗng / ghi dở. Chạy được ở luồng nền (không gọi API Unity).
// Kèm vài tiện ích dùng chung không phụ thuộc Unity: so chuỗi thời gian hằng, băm ổn định giữa các tiến trình.
using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace UnityLab
{
    internal static class LabDebug
    {
        static readonly bool Enabled =
            string.Equals(Environment.GetEnvironmentVariable("UNITYLAB_DEBUG"), "1", StringComparison.Ordinal);

        internal static void Swallow(string tag, Exception ex)
        {
            if (Enabled && ex != null)
                UnityEngine.Debug.LogWarning("[UnityLab:" + tag + "] " + ex.GetType().Name + ": " + ex.Message);
        }
    }

    internal static class AtomicFile
    {
        static readonly Encoding Utf8NoBom = new UTF8Encoding(false);
        static readonly int SelfPid = System.Diagnostics.Process.GetCurrentProcess().Id;

        public static void WriteAllText(string path, string text) => WriteAllBytes(path, Utf8NoBom.GetBytes(text ?? ""));

        public static void WriteAllBytes(string path, byte[] data)
        {
            string dir = Path.GetDirectoryName(Path.GetFullPath(path));
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            string tmp = path + "." + SelfPid + "." + Guid.NewGuid().ToString("N").Substring(0, 8) + ".tmp";
            File.WriteAllBytes(tmp, data);
            try { Replace(tmp, path); }
            catch
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); }
                catch (Exception ex) { LabDebug.Swallow("AtomicFile.CleanupTmp", ex); }
                throw;
            }
        }

        // tmp -> path, thay bản cũ nếu có (chịu đua nhiều writer tạo file mới cùng lúc)
        public static void Replace(string tmp, string path)
        {
            for (int attempt = 0; attempt < 5; attempt++)
            {
                if (File.Exists(path))
                {
                    bool fallbackDelete = false;
                    try { File.Replace(tmp, path, null); return; }
                    catch (PlatformNotSupportedException) { fallbackDelete = true; }
                    catch (IOException ex)
                    {
                        LabDebug.Swallow("AtomicFile.Replace", ex);
                        if (!File.Exists(tmp)) throw;
                        if (attempt < 4) { System.Threading.Thread.Sleep(5 + attempt * 5); continue; }
                        fallbackDelete = true;
                    }
                    catch (UnauthorizedAccessException ex)
                    {
                        LabDebug.Swallow("AtomicFile.ReplaceAccess", ex);
                        if (!File.Exists(tmp)) throw;
                        if (attempt < 4) { System.Threading.Thread.Sleep(5 + attempt * 5); continue; }
                        fallbackDelete = true;
                    }
                    if (fallbackDelete)
                    {
                        try { File.Delete(path); }
                        catch (Exception ex)
                        {
                            LabDebug.Swallow("AtomicFile.DeleteOld", ex);
                            if (attempt < 4) { System.Threading.Thread.Sleep(5 + attempt * 5); continue; }
                            throw;
                        }
                    }
                }
                try { File.Move(tmp, path); return; }
                catch (IOException ex) when (attempt < 4 && File.Exists(tmp))
                {
                    LabDebug.Swallow("AtomicFile.MoveRace", ex);
                    System.Threading.Thread.Sleep(5 + attempt * 5);
                }
                catch (UnauthorizedAccessException ex) when (attempt < 4 && File.Exists(tmp))
                {
                    LabDebug.Swallow("AtomicFile.MoveAccessRace", ex);
                    System.Threading.Thread.Sleep(5 + attempt * 5);
                }
            }
            if (File.Exists(path)) File.Delete(path);
            File.Move(tmp, path);
        }

        // so token không lộ thời gian (độ dài khác thì vẫn chạy hết vòng của chuỗi mong đợi)
        public static bool FixedTimeEquals(string got, string want)
        {
            if (got == null || want == null) return false;
            int diff = got.Length ^ want.Length;
            for (int i = 0; i < want.Length; i++)
                diff |= (i < got.Length ? got[i] : 0) ^ want[i];
            return diff == 0;
        }

        // băm ổn định giữa các tiến trình / runtime (string.GetHashCode bị ngẫu nhiên hóa trên CoreCLR): 16 ký tự hex đầu của SHA1
        public static string StableHash(string s)
        {
            using (var sha = SHA1.Create())
            {
                var h = sha.ComputeHash(Encoding.UTF8.GetBytes(s ?? ""));
                var sb = new StringBuilder(16);
                for (int i = 0; i < 8; i++) sb.Append(h[i].ToString("x2"));
                return sb.ToString();
            }
        }
    }
}
