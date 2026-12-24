// Đọc file mà không chặn người khác ghi / xóa cùng lúc. File.ReadAllText / ReadAllBytes mở với FileShare.Read: agent / IDE / Unity ghi đúng
// lúc daemon đang đọc (vá đón đầu chạy 40 ms sau khi file đổi, tự áp chạy ngay) thì bị từ chối (Node báo EBUSY, selftest 14/11/2026 hỏng
// hai bước vì vậy); DLL / PDB Unity đang ghi lúc biên dịch cũng vậy. Đọc trúng lúc file đang ghi dở: dấu (giờ ghi + cỡ) đổi tiếp, lần sau
// đọc lại.
using System.Text;

namespace HotPatch;

static class Shared
{
    public static FileStream Open(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.SequentialScan);

    public static byte[] ReadAllBytes(string path)
    {
        using var fs = Open(path);
        if (fs.CanSeek)
        {
            long len64 = fs.Length;
            if (len64 == 0) return Array.Empty<byte>();
            if (len64 > 0 && len64 <= int.MaxValue)
            {
                int len = (int)len64;
                var buf = new byte[len];
                int pos = 0;
                while (pos < len)
                {
                    int r = fs.Read(buf, pos, len - pos);
                    if (r == 0) return buf[..pos];
                    pos += r;
                }
                // File có thể đang được ghi thêm giữa chừng: thử đọc nốt nếu còn byte
                int extra = fs.ReadByte();
                if (extra < 0) return buf;
                using var msGrow = new MemoryStream(len + 4096);
                msGrow.Write(buf, 0, len);
                msGrow.WriteByte((byte)extra);
                fs.CopyTo(msGrow);
                return msGrow.ToArray();
            }
        }
        using var ms = new MemoryStream();
        fs.CopyTo(ms);
        return ms.ToArray();
    }

    public static string ReadAllText(string path)
    {
        using var r = new StreamReader(Open(path), Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return r.ReadToEnd();
    }

    public static string[] ReadAllLines(string path) => ReadAllText(path).Split('\n').Select(l => l.TrimEnd('\r')).ToArray() is var a && a.Length > 0 && a[^1] == "" ? a[..^1] : a;
}
