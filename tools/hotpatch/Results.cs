// Kết quả theo từng hàm (dòng 13 của bảng ngang Hot Reload): mỗi thay đổi một dòng — vá / thêm / xóa / lambda vá thẳng / Unity message mới /
// chờ biên dịch đủ (lý do) — kèm lưu ý gắn đúng hàm đó (vòng đời: Awake / Start đã chạy; coroutine / async đang chạy giữ code cũ; constructor:
// object đã có giữ trạng thái; lambda đã đăng ký...). Dựng từ các danh sách sẵn có của PatchResult (Methods, Lambdas, Messages, Lifecycle,
// Coroutines, Notes, Deferred) ở cuối lần vá, để AI / người đọc khỏi đoán "vá rồi mà không thấy gì" là lỗi hay là đúng.
namespace HotPatch;

public sealed class MethodResult
{
    public string Name { get; set; }     // Ns.Type::Method, Ns.Type::field, Ns.Type (kiểu mới)...
    public string Status { get; set; }   // patched | new | new field | new type | new message | removed | removed field | lambda | deferred | warning
    public List<string> Notes { get; set; }
    public bool Lifecycle { get; set; }  // Awake / Start / OnEnable của MonoBehaviour: lúc Play, object đang có đã chạy bản cũ
    public bool Coroutine { get; set; }  // coroutine / async: lượt đang chạy giữ code cũ
}

sealed partial class Patcher
{
    static void BuildResults(PatchResult r)
    {
        var list = new List<MethodResult>();
        var byName = new Dictionary<string, MethodResult>();
        MethodResult Add(string name, string status)
        {
            if (byName.TryGetValue(name, out var have)) return have;
            var m = new MethodResult { Name = name, Status = status };
            list.Add(m);
            byName[name] = m;
            return m;
        }
        var messages = new HashSet<string>((r.Messages ?? new()).Select(m => m.Type + "::" + m.Message));
        foreach (var raw in r.Methods ?? new())
        {
            if (raw.StartsWith("+ type ")) { Add(raw[7..], "new type"); continue; }
            if (raw.StartsWith("~ decl ")) { Add(raw[7..], "declaration changed"); continue; }
            if (raw.StartsWith("~ type ")) { Add(raw[7..], "modifiers changed"); continue; }
            if (raw.StartsWith("~ const ")) { Add(raw[8..], "value changed"); continue; }
            if (raw.StartsWith("~ defaults ")) { Add(raw[11..], "defaults changed"); continue; }
            if (raw.StartsWith("~ access ")) { Add(raw[9..], "access changed"); continue; }
            if (raw.StartsWith("+ field ")) { Add(raw[8..], "new field"); continue; }
            if (raw.StartsWith("- field ")) { Add(raw[8..], "removed field"); continue; }
            if (raw.StartsWith("- method ")) { Add(raw[9..], "removed"); continue; }
            if (raw.StartsWith("+ ")) { var n = raw[2..]; Add(n, messages.Contains(n) ? "new message" : "new"); continue; }
            int paren = raw.IndexOf(" (generic:", StringComparison.Ordinal);
            var name = paren > 0 ? raw[..paren] : raw;
            var m = Add(name, "patched");
            if (paren > 0) (m.Notes ??= new()).Add(raw[(paren + 2)..^1]);
        }
        foreach (var l in r.Lambdas ?? new())
        {
            // Ns.Type::<Update>b__12_0 -> Ns.Type::Update lambda
            int c = l.IndexOf("::<", StringComparison.Ordinal);
            int gt = c > 0 ? l.IndexOf('>', c) : -1;
            string shown = c > 0 && gt > c ? l[..c] + "::" + l[(c + 3)..gt] + " lambda" : l;
            var m = Add(shown, "lambda");
            (m.Notes ??= new()).Add($"{l[(c > 0 ? c + 2 : 0)..]}: delegates registered before the patch run the new code");
        }
        foreach (var d in r.Deferred ?? new())
            (Add(d.What, "deferred").Notes ??= new()).Add(d.Reason);
        foreach (var n in r.Lifecycle ?? new()) if (byName.TryGetValue(n, out var m)) m.Lifecycle = true;
        foreach (var n in r.Coroutines ?? new()) if (byName.TryGetValue(n, out var m)) m.Coroutine = true;
        // lưu ý chung có tên thành viên ở đầu ("Ns.Type::M: ...") -> gắn vào thành viên đó
        foreach (var note in r.Notes ?? new())
        {
            var hit = list.Where(m => note.StartsWith(m.Name + ":", StringComparison.Ordinal) || note.StartsWith(m.Name + " ", StringComparison.Ordinal))
                .OrderByDescending(m => m.Name.Length).FirstOrDefault();
            if (hit != null) (hit.Notes ??= new()).Add(note[hit.Name.Length..].TrimStart(':', ' '));
            else if (note.Contains("OLD lambda") && note.IndexOf(':') is var k and > 0)
                (Add(note[..k], "warning").Notes ??= new()).Add(note[(k + 1)..].Trim());
        }
        // message mới: cách bridge gọi nó (Messages.CheckMessage ghi "new Update() on Type: ...")
        foreach (var e in r.Messages ?? new())
        {
            var key = e.Type + "::" + e.Message;
            var note = (r.Notes ?? new()).FirstOrDefault(n => n.StartsWith($"new {e.Message}() on ", StringComparison.Ordinal) && n.Contains(e.Type.Split('.', '+').Last()));
            if (note != null && byName.TryGetValue(key, out var m)) (m.Notes ??= new()).Add(note[(note.IndexOf(": ", StringComparison.Ordinal) + 2)..]);
        }
        r.Results = list.Count > 0 ? list : null;
    }
}
