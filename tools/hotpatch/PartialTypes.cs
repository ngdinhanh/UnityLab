using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;

namespace HotPatch;

// Kiểu partial trải nhiều file. Bản vá biên dịch file đã sửa kèm DLL gốc: kiểu trong file che kiểu gốc (CS0436), nên phần ở file KHÔNG sửa
// cũng phải có mặt (không thì thành viên của nó "không tồn tại" với code đã sửa). Các file đó chỉ là ngữ cảnh: không so, không vá.
sealed partial class Patcher
{
    // file -> (mtime, len, optsKey, các kiểu partial nó khai báo) — không giữ chuỗi mã nguồn toàn project trong RAM
    readonly Dictionary<string, (DateTime mtime, long len, string optsKey, List<(string key, bool ctorsOrInits)> types)> partialIndex = new(StringComparer.OrdinalIgnoreCase);

    List<(string key, bool ctorsOrInits)> PartialTypesIn(string file, CSharpParseOptions parse, string optsKey, SourceScan scan = null)
    {
        if (hybrid != null && hybrid.TryGetValue(Paths.Norm(file), out var hy))
            return !hy.Contains("partial", StringComparison.Ordinal)
                ? new List<(string, bool)>()
                : SyntaxDiff.PartialTypes(CSharpSyntaxTree.ParseText(SourceText.From(hy, Encoding.UTF8), parse, file).GetRoot());
        DateTime mtime;
        long len;
        var info = scan?.Stat(file);
        if (info != null) (mtime, len) = info.Value;
        else
        {
            var fi = new FileInfo(file);
            if (!fi.Exists) return new();
            mtime = fi.LastWriteTimeUtc; len = fi.Length;
        }
        if (partialIndex.TryGetValue(file, out var e) && e.mtime == mtime && e.len == len && e.optsKey == optsKey) return e.types;
        string text;
        try { text = TextOf(file); } catch { return new(); }
        var types = !text.Contains("partial", StringComparison.Ordinal)
            ? new List<(string, bool)>()
            : SyntaxDiff.PartialTypes(CSharpSyntaxTree.ParseText(SourceText.From(text, Encoding.UTF8), parse, file).GetRoot());
        partialIndex[file] = (mtime, len, optsKey, types);
        return types;
    }

    // mọi phần của kiểu partial key trong assembly (theo thứ tự file Unity truyền cho trình biên dịch + file partial mới)
    IEnumerable<(string file, bool ctorsOrInits)> PartsOf(AsmInfo asm, CSharpParseOptions parse, string key, IEnumerable<string> extraSources = null, SourceScan scan = null)
    {
        var optsKey = ParseOptsKey(asm);
        var all = extraSources != null ? asm.Sources.Concat(extraSources).Distinct(StringComparer.OrdinalIgnoreCase) : asm.Sources;
        foreach (var f in all)
            foreach (var t in PartialTypesIn(f, parse, optsKey, scan))
                if (t.key == key) yield return (f, t.ctorsOrInits);
    }

    // thêm cây của các file chứa phần khác của kiểu partial khai báo trong newTrees (chưa có mặt)
    void AddPartialContext(AsmInfo asm, CSharpParseOptions parse, List<SyntaxTree> newTrees, IEnumerable<string> extraSources = null, SourceScan scan = null)
    {
        var have = newTrees.Select(t => t.FilePath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var keys = newTrees.SelectMany(t => SyntaxDiff.PartialTypes(t.GetRoot()).Select(p => p.key)).ToHashSet();
        if (keys.Count == 0) return;
        var optsKey = ParseOptsKey(asm);
        var all = extraSources != null ? asm.Sources.Concat(extraSources).Distinct(StringComparer.OrdinalIgnoreCase) : asm.Sources;
        foreach (var f in all)
        {
            if (have.Contains(f) || !PartialTypesIn(f, parse, optsKey, scan).Any(t => keys.Contains(t.key))) continue;
            newTrees.Add(CSharpSyntaxTree.ParseText(SourceText.From(TextOf(f), Encoding.UTF8), parse, f));
            have.Add(f);
        }
    }
}
