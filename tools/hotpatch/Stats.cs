// Thống kê kết quả vá nóng của project (Library/UnityLab/hotpatch-stats.json): bao nhiêu lần vá được / không đổi / phải biên dịch đủ /
// lỗi, và các lý do biên dịch đủ hay gặp nhất, gộp theo dạng (bỏ tên kiểu / thành viên / file / số). Để biết nên mở rộng vá nóng chỗ nào
// trước dựa trên việc thật của AI / người dùng, thay vì đoán. CLI: unitylab.mjs hotstats.
using System.Text.Json;
using System.Text.RegularExpressions;

namespace HotPatch;

static class Stats
{
    sealed class Data
    {
        public string Since { get; set; }
        public Dictionary<string, int> Status { get; set; } = new();
        public Dictionary<string, Reason> Reasons { get; set; } = new();
    }

    sealed class Reason
    {
        public int Count { get; set; }
        public string Example { get; set; }
        public string Last { get; set; }
    }

    static Data data;
    static readonly object gate = new();
    static string FileOf => Path.Combine(Paths.Data, "hotpatch-stats.json");

    public static void Record(PatchResult r)
    {
        if (r.Status is null or "needctx") return;
        try
        {
            lock (gate)
            {
                data ??= Load() ?? new Data { Since = DateTime.Now.ToString("s") };
                string status = r.Status == "patch" && (r.Methods == null || r.Methods.Count == 0) ? "restore" : r.Status;
                data.Status[status] = data.Status.GetValueOrDefault(status) + 1;
                if (r.Status == "fallback" && !string.IsNullOrEmpty(r.Reason))
                {
                    var key = Shape(r.Reason);
                    if (!data.Reasons.TryGetValue(key, out var e)) data.Reasons[key] = e = new Reason { Example = Trim(r.Reason) };
                    e.Count++;
                    e.Last = DateTime.Now.ToString("s");
                }
                // chặn phình: giữ 200 dạng lý do hay gặp nhất
                if (data.Reasons.Count > 250)
                    data.Reasons = data.Reasons.OrderByDescending(kv => kv.Value.Count).Take(200).ToDictionary(kv => kv.Key, kv => kv.Value);
                // ghi xuống đĩa sau (gộp các lần gần nhau), không trên đường trả kết quả của lệnh patch (~1–2 ms ghi + đổi tên file)
                if (!saveQueued) { saveQueued = true; Task.Delay(500).ContinueWith(_ => Flush()); }
            }
        }
        catch (Exception ex) { Log.Swallow("Stats.Record", ex); /* chỉ là thống kê */ }
    }

    static bool saveQueued;

    public static void Flush()
    {
        try
        {
            lock (gate)
            {
                if (!saveQueued || data == null) return;
                saveQueued = false;
                Directory.CreateDirectory(Path.GetDirectoryName(FileOf));
                File.WriteAllText(FileOf + ".tmp", JsonSerializer.Serialize(data, J.O));
                File.Move(FileOf + ".tmp", FileOf, true);
            }
        }
        catch (Exception ex) { Log.Swallow("Stats.Flush", ex); /* chỉ là thống kê */ }
    }

    static Data Load()
    {
        try { return File.Exists(FileOf) ? JsonSerializer.Deserialize<Data>(Shared.ReadAllText(FileOf), J.O) : null; }
        catch { return null; }
    }

    static string Trim(string s) => s.Length > 300 ? s[..297] + "..." : s;

    // từ tiếng Anh thường gặp trong lý do mà viết hoa: giữ nguyên khi gộp
    static readonly HashSet<string> Keep = new(StringComparer.Ordinal)
        { "Unity", "Burst", "Release", "Debug", "IL", "JIT", "PDB", "Inspector", "Play", "MonoBehaviour", "NetworkBehaviour", "SyncVar", "RPC", "Mono", "Editor", "C" };

    static readonly Regex rxFile = new(@"(?:[A-Za-z]:)?[\w./\\ -]*?[\w-]+\.(?:cs|asmdef|asmref|rsp|json)(?:\(\d+(?:,\d+)?\))?", RegexOptions.Compiled);
    static readonly Regex rxQuotes = new(@"""[^""]*""", RegexOptions.Compiled);
    static readonly Regex rxMember = new(@"[\w.+`<>]+::[\w.`<>]+", RegexOptions.Compiled);
    static readonly Regex rxKindName = new(@"\b(field|method|property|event|delegate|constructor|function|const|accessor|get|set|type|class|struct|enum|name)\s+(?!<)[A-Za-z_][\w`]*", RegexOptions.Compiled);
    static readonly Regex rxTypeQual = new(@"\b[A-Za-z_][\w`]*(?:\.[A-Za-z_][\w`]*)+\b", RegexOptions.Compiled);
    static readonly Regex rxId = new(@"\b[A-Za-z_]*[A-Z_][\w`]*\b", RegexOptions.Compiled);
    static readonly Regex rxDigits = new(@"\b\d+\b", RegexOptions.Compiled);

    // dạng chung của một lý do: bỏ phần riêng của từng lần (đường dẫn, số dòng, tên kiểu / thành viên, chuỗi, số) để các lần cùng loại gộp lại
    public static string Shape(string reason)
    {
        var s = reason;
        s = rxFile.Replace(s, "<file>");
        s = rxQuotes.Replace(s, "\"…\"");
        s = rxMember.Replace(s, "<member>");
        s = rxKindName.Replace(s, "$1 <name>");
        s = rxTypeQual.Replace(s, "<type>");
        s = rxId.Replace(s, m => Keep.Contains(m.Value) || m.Value.Length == 0 ? m.Value : "<id>");
        s = rxDigits.Replace(s, "N");
        return Trim(s);
    }
}
