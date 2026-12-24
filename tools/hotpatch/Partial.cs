// Áp một phần (dòng 3 của bảng ngang Hot Reload). Một lần compile có cả thay đổi vá được lẫn không vá được: trước đây cả lần biên dịch đủ.
// Giờ: thay đổi không vá được (UnsupportedException có Culprit: thành viên hoặc cả kiểu gây ra) được trả về bản mốc trong một bản "lai" của
// file (mã nguồn mới, riêng thủ phạm là mã Unity đang chạy), rồi chạy lại cả đường vá + kiểm nhanh trên bản lai: bản lai là chính chương
// trình sẽ chạy cho tới lần biên dịch đủ, nên mọi bước kiểm (gắn tên giống Unity, chỗ gọi đổi nghĩa...) vẫn đúng. Thủ phạm mới lộ ra (hàm
// đã sửa gọi tới thành viên vừa trả về bản cũ: kiểm nhanh báo lỗi trong nó...) thì trả nó về luôn, lặp lại. Không tách được thì cả lần biên
// dịch đủ như trước. Kết quả liệt kê từng thay đổi chờ biên dịch đủ kèm lý do; client áp phần vá được rồi biên dịch đủ chạy nền ngay, xong
// thì code chạy đúng bằng mã nguồn mới (bản vá bị bỏ cùng DLL cũ).
// Bản lai giữ đúng số dòng của file thật (đệm dòng trống, hoặc #line khi bản cũ dài hơn): stack trace, [CallerLineNumber] của phần đã vá đúng.
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;

namespace HotPatch;

sealed partial class Patcher
{
    Dictionary<string, string> hybrid; // áp một phần: file (Paths.Norm) -> mã nguồn lai; null: mã nguồn thật
    Dictionary<string, string> patchTextCache; // đệm đọc file trong một lượt PatchOnce (tránh đọc cùng file nhiều lần)

    // mã nguồn hiện tại của file (bản lai nếu đang thử áp một phần)
    string TextOf(string f)
    {
        if (hybrid != null && hybrid.TryGetValue(Paths.Norm(f), out var t)) return t;
        if (patchTextCache != null && patchTextCache.TryGetValue(f, out var c)) return c;
        var text = Shared.ReadAllText(f);
        if (patchTextCache != null) patchTextCache[f] = text;
        return text;
    }

    // một lần vá đủ: thử vá cả; có thay đổi không vá được mà tách riêng được thì áp một phần (gọi từ Patch và từ lượt vá đón đầu, Speculate.cs)
    PatchResult PatchCore(Request req, SourceScan scanIn, bool speculative)
    {
        var r = PatchOnce(req, scanIn, speculative, false, out var failed);
        if (r.Status == "patch") BuildResults(r);
        if (r.Status != "fallback" || failed?.Culprit == null || req.NoPartial || configDirty != null || ctx == null) return r;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var deferred = new List<(Culprit c, string why)> { (failed.Culprit, failed.Message) };
        foreach (var m in failed.More ?? new List<Culprit>())
            if (!deferred.Any(d => d.c.Key == m.Key)) deferred.Add((m, failed.Message));
        string stop = null;
        for (int i = 0; i < 12; i++)
        {
            hybrid = BuildHybrid(deferred.Select(d => d.c).ToList(), out stop);
            if (hybrid == null) break;
            PatchResult r2;
            UnsupportedException f2;
            try { r2 = PatchOnce(req, scanIn, speculative, true, out f2); }
            finally { hybrid = null; }
            if (r2.Status == "patch")
            {
                r2.Deferred = deferred.Select(d => new DeferredItem { What = Describe(d.c), Reason = d.why }).ToList();
                r2.Reason = r.Reason;
                r2.CheckNote = r.CheckNote; // kiểm nhanh trên mã nguồn THẬT (lần đầu): client biên dịch đủ nền khi nó không thấy lỗi
                r2.AnalyzerWarnings = r.AnalyzerWarnings;
                r2.AnalyzeNote = r.AnalyzeNote;
                foreach (var (k, v) in r.Timings) r2.Timings.TryAdd("first:" + k, v);
                r2.Timings["partial"] = sw.ElapsedMilliseconds;
                Log.Write($"partial patch: {r2.Patches?.Sum(p => p.Methods.Count) ?? 0} methods, deferred {string.Join(" | ", r2.Deferred.Select(d => d.What))}");
                BuildResults(r2);
                if (!speculative) Stats.Record(r2);
                return r2;
            }
            if (r2.Status == "nochange") { stop = "every change needs a full compile"; break; }
            if (r2.Status != "fallback" || f2?.Culprit == null) { stop = f2?.Message ?? r2.Status; break; }
            if (deferred.Any(d => d.c.Key == f2.Culprit.Key)) { stop = "could not separate " + Describe(f2.Culprit) + ": " + f2.Message; break; }
            deferred.Add((f2.Culprit, f2.Message));
            foreach (var m in f2.More ?? new List<Culprit>())
                if (!deferred.Any(d => d.c.Key == m.Key)) deferred.Add((m, f2.Message));
        }
        if (stop != null) Log.Write("partial patch not possible: " + stop);
        return r;
    }

    // thủ phạm -> chữ cho người đọc: Ns.Type::Foo(int), Ns.Type::hp (field), Ns.Type (cả kiểu)
    static string Describe(Culprit c)
    {
        if (c.Member == null) return c.Type + " (whole type)";
        int colon = c.Member.IndexOf(':');
        string kind = colon > 0 ? c.Member[..colon] : "", rest = colon > 0 ? c.Member[(colon + 1)..] : c.Member;
        switch (kind)
        {
            case "method":
                int tick = rest.IndexOf('`');
                return c.Type + "::" + (tick > 0 ? rest[..tick] + rest[rest.IndexOf('(')..] : rest);
            case "acc": return c.Type + "::" + rest.Replace(":", " ");
            case "ctor": return c.Type + " constructor" + rest;
            default: return c.Type + "::" + rest + " (" + kind + ")";
        }
    }

    // file -> bản lai (thủ phạm của file đó trả về bản mốc). null: không dựng được (file mới / mất mốc / kiểu bị xóa...)
    Dictionary<string, string> BuildHybrid(List<Culprit> culprits, out string why)
    {
        why = null;
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var g in culprits.GroupBy(c => Paths.Norm(c.File ?? ""), StringComparer.OrdinalIgnoreCase))
        {
            var file = g.Key;
            var a = ctx.Assemblies.FirstOrDefault(x => Editable(x) && x.Sources.Contains(file, StringComparer.OrdinalIgnoreCase));
            var b = a == null ? null : baselines.Peek(a);
            if (b == null || !b.Files.TryGetValue(file, out var st)) { why = $"{Paths.Rel(file)}: no compiled version to restore from"; return null; }
            var old = Baselines.TextOf(st, file, out _);
            if (old == null) { why = $"{Paths.Rel(file)}: no compiled version to restore from"; return null; }
            var h = SyntaxDiff.Hybrid(old, Shared.ReadAllText(file), g.ToList(), ParseOptions(a), file, out why);
            if (h == null) return null;
            result[file] = h;
        }
        return result;
    }

    // lỗi của kiểm nhanh trên bản lai -> thành viên chứa lỗi (thủ phạm tiếp theo). null: không xác định được
    static Culprit CulpritOf(Diagnostic d) =>
        d?.Location.SourceTree is { } t && t.FilePath != null ? SyntaxDiff.CulpritAt(t, d.Location.SourceSpan.Start) : null;
}

