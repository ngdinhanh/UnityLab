// Kiểu mới chạy ngay, không chờ Unity biên dịch đủ: file .cs MỚI (Unity chưa biết) của một assembly đã có được biên dịch riêng thành
// assembly "LabCodeNew_<assembly>_<thế hệ>" và nạp vào Editor cùng bản vá. Hàm đã vá ở file cũ và eval tham chiếu assembly này nên dùng
// được kiểu mới ngay. Lần biên dịch thật của Unity để sau (người dùng / agent gọi compile {wait} không hot, hoặc Unity tự refresh): khi đó
// kiểu thật có trong DLL của game, domain nạp lại, assembly phụ biến mất.
//
// Danh tính kiểu: file mới không đổi thì lần vá sau DÙNG LẠI đúng thế hệ đã nạp (không biên dịch lại: object / static tạo từ thế hệ đó vẫn
// đúng kiểu). File mới bị sửa / thêm / bớt -> thế hệ mới: kiểu được thay, object tạo từ thế hệ cũ giữ code cũ (ghi chú cho người dùng).
// Không làm (để Unity biên dịch đủ): file mới thuộc assembly mới (asmdef mới) hay không đoán được assembly, kiểu partial, kiểu trùng tên kiểu
// đã có, code cũ CHƯA sửa mà nhắc tên kiểu mới (sau khi Unity biên dịch nó sẽ gắn vào kiểu mới, bản vá thì không), quá nhiều file mới.
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Emit;
using Microsoft.CodeAnalysis.Text;

namespace HotPatch;

sealed class NewGen
{
    public string Assembly;        // assembly của game chứa các file mới (Assembly-CSharp...)
    public string Name;            // tên assembly phụ: LabCodeNew_<assembly>_<n>
    public string Key;             // file + checksum: giống thì dùng lại thế hệ này
    public byte[] Dll, Pdb;
    public MetadataReference Ref;
    public List<string> Types = new();
    public List<string> Files = new();
}

public sealed class NewTypesAsm
{
    public string Assembly { get; set; }
    public string Name { get; set; }
    public string Dll { get; set; }
    public string Pdb { get; set; }
    [System.Text.Json.Serialization.JsonIgnore] public byte[] DllBytes { get; set; }
    [System.Text.Json.Serialization.JsonIgnore] public byte[] PdbBytes { get; set; }
    public List<string> Types { get; set; }
    public List<string> Files { get; set; }
}

sealed partial class Patcher
{
    const int MaxNewFiles = 10;
    readonly Dictionary<string, NewGen> newGens = new(StringComparer.OrdinalIgnoreCase); // assembly game -> thế hệ đang nạp

    // tham chiếu tới mọi assembly kiểu mới đang nạp (hoặc đang dàn dựng trong lượt PatchOnce hiện tại)
    long newGensKey = -1; // phiên Unity (ctxKey) mà các thế hệ đang nạp thuộc về: domain mới thì assembly phụ đã mất
    Dictionary<string, NewGen> activeNewGens; // tạm trong PatchOnce (không làm bẩn newGens sống khi Speculate / probe lỗi)
    Dictionary<string, NewGen> EffectiveNewGens() => activeNewGens ?? (newGensKey == ctxKey ? newGens : null);
    IEnumerable<MetadataReference> NewTypeRefs(HashSet<string> excludeAsms = null) =>
        EffectiveNewGens() is { } map
            ? map.Where(kv => excludeAsms == null || !excludeAsms.Contains(kv.Key)).Select(kv => kv.Value.Ref)
            : Enumerable.Empty<MetadataReference>();

    // Unity vừa biên dịch đủ (snapshot) / ctx của domain mới: kiểu mới đã thành thật hoặc assembly phụ đã mất cùng domain cũ
    void ForgetNewTypes() => newGens.Clear();

    // File .cs mới mà MỌI kiểu cấp cao nhất đều là phần `partial` của kiểu đã có trong DLL của assembly -> vá nóng như phần mở rộng của kiểu cũ
    Dictionary<string, List<string>> FindNewPartialFiles(SourceScan scan)
    {
        var res = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        var byAsm = NewFilesByAssembly(scan);
        foreach (var (asmName, nfiles) in byAsm)
        {
            var asm = ctx.Assemblies.FirstOrDefault(a => a.Name == asmName);
            if (asm == null || !Editable(asm) || !File.Exists(asm.Output)) continue;
            var parse = ParseOptions(asm);
            var template = Template(asm);
            foreach (var nf in nfiles)
            {
                string text;
                try { text = TextOf(nf); } catch (Exception ex) { Log.Swallow("NewTypes.ReadFile", ex); continue; }
                if (!text.Contains("partial", StringComparison.Ordinal)) continue;
                var tree = CSharpSyntaxTree.ParseText(SourceText.From(text, Encoding.UTF8), parse, nf);
                if (tree.GetDiagnostics().Any(d => d.Severity == DiagnosticSeverity.Error)) continue;
                var root = tree.GetRoot();
                if (root.DescendantNodes().OfType<DelegateDeclarationSyntax>().Any(d => d.Parent is not BaseTypeDeclarationSyntax)) continue;
                var topTypes = root.DescendantNodes().OfType<BaseTypeDeclarationSyntax>().Where(td => td.Parent is not BaseTypeDeclarationSyntax).ToList();
                if (topTypes.Count == 0) continue;
                if (topTypes.All(td => td is TypeDeclarationSyntax tds && tds.Modifiers.Any(SyntaxKind.PartialKeyword) && template.GetTypeByMetadataName(FullName(td)) != null))
                {
                    if (!res.TryGetValue(asmName, out var list)) res[asmName] = list = new List<string>();
                    list.Add(nf);
                }
            }
        }
        return res;
    }

    // cfgWhy là "new file ...": thử đưa mọi file mới vào assembly phụ. Không được thì ném UnsupportedException (biên dịch đủ như cũ).
    // -> danh sách thế hệ cần gửi Unity (cả thế hệ dùng lại: Unity bỏ qua cái đã nạp)
    List<NewGen> PrepareNewTypes(SourceScan scan, string cfgWhy, Dictionary<string, List<(string path, string text)>> extra, PatchResult r,
        List<string> errors, Dictionary<string, NewGen> stagedNewGens, Dictionary<string, List<string>> partialNewByAsm = null)
    {
        var byAsm = cfgWhy != null ? NewFilesByAssembly(scan) : new Dictionary<string, List<string>>();
        var mapped = byAsm.Values.SelectMany(x => x).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var known = KnownSources();
        var unmapped = scan.Cs.Where(f => !known.Contains(f) && !IgnoredByUnity(f) && !mapped.Contains(f)).ToList();
        if (unmapped.Count > 0) throw new UnsupportedException($"new file {Paths.Rel(unmapped[0])} (could not tell which assembly it belongs to, e.g. a new .asmdef): needs a full compile");
        if (mapped.Count > MaxNewFiles) throw new UnsupportedException($"{mapped.Count} new files at once: needs a full compile");
        if (partialNewByAsm is { Count: > 0 })
        {
            foreach (var (asmName, pfiles) in partialNewByAsm)
                if (byAsm.TryGetValue(asmName, out var list))
                {
                    list.RemoveAll(f => pfiles.Contains(f, StringComparer.OrdinalIgnoreCase));
                    if (list.Count == 0) byAsm.Remove(asmName);
                }
        }
        if (byAsm.Count == 0 && extra.Count == 0)
        {
            stagedNewGens.Clear();
            return new List<NewGen>();
        }
        string why = cfgWhy ?? ("added type " + extra.Values.First()[0].path.Split('#').Last());
        if (!ctx.NewTypes) throw new UnsupportedException(why + " (the bridge in Unity cannot load new types yet: sync / publish a newer one)");
        var gens = new List<NewGen>();
        var asmNameSet = byAsm.Keys.Union(extra.Keys, StringComparer.OrdinalIgnoreCase).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var orderedAsms = OrderByDeps(ctx.Assemblies.Where(a => asmNameSet.Contains(a.Name)));
        foreach (var asmName in asmNameSet.Where(n => !orderedAsms.Any(a => a.Name.Equals(n, StringComparison.OrdinalIgnoreCase))))
            throw new UnsupportedException($"{why}: assembly {asmName} not found");
        foreach (var asm in orderedAsms)
        {
            var asmName = asm.Name;
            byAsm.TryGetValue(asmName, out var files);
            files ??= new List<string>();
            extra.TryGetValue(asmName, out var more);
            if (!Editable(asm)) throw new UnsupportedException($"{why} in a read-only package");
            var sources = files.Select(x => (x, TextOf(x))).Concat(more ?? new List<(string, string)>()).ToList();
            var g = Generation(asm, sources, files, r, errors, stagedNewGens);
            if (g != null) gens.Add(g);
        }
        foreach (var k in stagedNewGens.Keys.Where(k => !asmNameSet.Contains(k)).ToList()) stagedNewGens.Remove(k);
        return gens;
    }

    // sources: (đường dẫn, nội dung) của file mới và của kiểu tách từ file cũ ("<file>#<kiểu>"); newFiles: chỉ file mới (để bỏ qua khi dò chữ)
    NewGen Generation(AsmInfo asm, List<(string path, string text)> sources, List<string> newFiles, PatchResult r, List<string> errors, Dictionary<string, NewGen> stagedNewGens)
    {
        var files = newFiles;
        var texts = sources.OrderBy(x => x.path, StringComparer.OrdinalIgnoreCase).Select(x => (f: x.path, x.text)).ToList();
        // lọc NewGen theo đúng các assembly mà asm thực sự tham chiếu (và đưa tên thế hệ phụ thuộc vào khóa cache tránh tách danh tính kiểu)
        var depOutSet = asm.References.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var depAsms = ctx.Assemblies.Where(a => !a.Name.Equals(asm.Name, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(a.Output) && depOutSet.Contains(a.Output))
            .Select(a => a.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var depGens = stagedNewGens.Where(kv => depAsms.Contains(kv.Key)).OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase).Select(kv => kv.Value).ToList();
        string depKey = string.Join(",", depGens.Select(d => d.Name));
        string key = depKey + "#" + string.Join("|", texts.Select(t => t.f + ":" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(t.text)))));
        if (stagedNewGens.TryGetValue(asm.Name, out var cur) && cur.Key == key) return cur; // không đổi: dùng lại đúng thế hệ đã nạp
        var parse = ParseOptions(asm);
        var trees = new List<SyntaxTree>(); // nguồn tách từ file cũ: đường dẫn "<file>#<kiểu>"
        foreach (var (f, text) in texts)
        {
            var tree = CSharpSyntaxTree.ParseText(SourceText.From(text, Encoding.UTF8), parse, f);
            var syn = tree.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
            if (syn.Count > 0) { errors.AddRange(syn.Take(20).Select(Format)); continue; }
            trees.Add(tree);
        }
        if (errors.Count > 0) return null;
        var template = Template(asm);
        var types = new List<string>();
        foreach (var tree in trees)
        {
            var root = tree.GetRoot();
            foreach (var td in root.DescendantNodes().OfType<BaseTypeDeclarationSyntax>())
            {
                if (td is TypeDeclarationSyntax t && t.Modifiers.Any(SyntaxKind.PartialKeyword))
                    throw new UnsupportedException($"new partial type {td.Identifier.Text} in {Paths.Rel(tree.FilePath)}: needs a full compile");
                if (td.Parent is BaseTypeDeclarationSyntax) continue; // kiểu lồng: theo kiểu ngoài
                string full = FullName(td);
                if (template.GetTypeByMetadataName(full) != null)
                    throw new UnsupportedException($"new file {Paths.Rel(tree.FilePath)} declares {full}, which already exists: needs a full compile");
                types.Add(full);
            }
            foreach (var dd in root.DescendantNodes().OfType<DelegateDeclarationSyntax>())
            {
                if (dd.Parent is BaseTypeDeclarationSyntax) continue;
                string full = FullName(dd);
                if (template.GetTypeByMetadataName(full) != null)
                    throw new UnsupportedException($"new file {Paths.Rel(tree.FilePath)} declares {full}, which already exists: needs a full compile");
                types.Add(full);
            }
        }
        if (types.Count == 0) throw new UnsupportedException($"new file {Paths.Rel(texts[0].f.Split('#')[0])} declares no type: needs a full compile");
        // code cũ chưa sửa mà nhắc tên kiểu mới: sau khi Unity biên dịch, chỗ đó gắn vào kiểu mới (che kiểu khác / using), bản vá thì không
        CheckOldCodeMentions(asm, types, files);
        string name = $"LabCodeNew_{Paths.Tag}{asm.Name.Replace('.', '_')}_{NextGen()}";
        // chỉ tham chiếu thế hệ kiểu mới của các assembly mà asm thực sự tham chiếu
        var comp = template.AddReferences(depGens.Select(d => d.Ref))
            .AddSyntaxTrees(trees).WithAssemblyName(name);
        using var pe = new MemoryStream();
        using var pdb = new MemoryStream();
        var emit = comp.Emit(pe, pdb, options: new EmitOptions(debugInformationFormat: DebugInformationFormat.PortablePdb));
        if (!emit.Success)
        {
            var diags = emit.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
            string fileRel = Paths.Rel(texts[0].f.Split('#')[0]);
            if (diags.Any(d => d.Id == "CS0509"))
                throw new UnsupportedException($"removed sealed from a base type that now has a derived type in {fileRel} (the loaded runtime type is still sealed): needs a full compile");
            throw new UnsupportedException($"new type in {fileRel} cannot be compiled against the currently loaded assembly ({diags[0].Id}: {diags[0].GetMessage()}): needs a full compile");
        }
        var g = new NewGen
        {
            Assembly = asm.Name, Name = name, Key = key, Dll = pe.ToArray(), Pdb = pdb.ToArray(), Types = types,
            Files = texts.Select(t => Paths.Rel(t.f.Split('#')[0])).Distinct().ToList(),
        };
        g.Ref = MetadataReference.CreateFromImage(g.Dll);
        if (cur != null) (r.Notes ??= new()).Add($"new types in {asm.Name} reloaded ({string.Join(", ", types)}): objects created before keep the previous version of the type until a full compile");
        stagedNewGens[asm.Name] = g;
        return g;
    }

    static string FullName(MemberDeclarationSyntax td)
    {
        string id = td switch
        {
            BaseTypeDeclarationSyntax bt => bt.Identifier.Text + ((bt as TypeDeclarationSyntax)?.TypeParameterList is { } tp ? "`" + tp.Parameters.Count : ""),
            DelegateDeclarationSyntax dd => dd.Identifier.Text + (dd.TypeParameterList is { } dtp ? "`" + dtp.Parameters.Count : ""),
            _ => "",
        };
        var parts = new List<string> { id };
        foreach (var ns in td.Ancestors().OfType<BaseNamespaceDeclarationSyntax>()) parts.Insert(0, ns.Name.ToString());
        return string.Join(".", parts);
    }

    // tên ngắn của kiểu mới xuất hiện như một từ trong file CŨ không sửa của cùng assembly (hoặc assembly tham chiếu nó) -> biên dịch đủ.
    // So chữ (nhanh, có thể chặn oan khi trùng tên trong chuỗi / chú thích: khi đó chỉ là biên dịch đủ như trước)
    void CheckOldCodeMentions(AsmInfo asm, List<string> types, List<string> newFiles)
    {
        var names = types.Select(t => t.Split('.').Last().Split('`')[0]).Distinct().ToList();
        var re = new Regex(@"\b(" + string.Join("|", names.Select(Regex.Escape)) + @")\b", RegexOptions.None);
        var dependents = ctx.Assemblies.Where(a => a == asm || a.References.Any(x => string.Equals(x, asm.Output, StringComparison.OrdinalIgnoreCase)));
        foreach (var a in dependents.Where(Editable))
        {
            var b = baselines.Peek(a);
            foreach (var s in a.Sources)
            {
                if (newFiles.Contains(s, StringComparer.OrdinalIgnoreCase)) continue;
                // file đã sửa so với mốc: phần đó được vá (biên dịch lại cùng kiểu mới) -> không tính
                string text;
                if (b != null && b.Files.TryGetValue(s, out var st) && st.Text != null && st.Mtime.Year >= 2000 && File.GetLastWriteTimeUtc(s) == st.Mtime)
                    text = st.Text;
                else
                {
                    text = TextOf(s);
                    if (b != null && b.Files.TryGetValue(s, out var st2) && st2.Text != null && st2.Text != text) continue;
                }
                var m = re.Match(text);
                if (m.Success) throw new UnsupportedException($"{Paths.Rel(s)} (unchanged) mentions {m.Value}, which a new type defines: needs a full compile so that code binds to it");
            }
        }
    }

    // file .cs chưa có .meta: Unity chưa import (ghi sau lần Refresh của lần biên dịch vừa xong, vd. agent ghi tiếp trong lúc Unity biên
    // dịch nền) -> KHÔNG phải file Unity cố ý bỏ qua: không ghi vào dấu cấu hình, để lần sau vẫn là file mới. File Unity bỏ qua thật (asmdef
    // có defineConstraints chưa thỏa...) đã được import nên có .meta.
    Dictionary<string, string> WithoutUnimported(Dictionary<string, string> now)
    {
        foreach (var k in now.Keys.Where(k => k.StartsWith(CsPrefix) && !File.Exists(FullOf(k[CsPrefix.Length..]) + ".meta")).ToList()) now.Remove(k);
        return now;
    }

    // file CŨ đổi có kiểu cấp cao nhất mới (so với mốc): -> assembly -> nguồn tách (đường dẫn "<file>#<kiểu>", using + namespace + khai báo).
    // Ghi handledNewTypes[file] = khóa các kiểu đó để SyntaxDiff bỏ qua. Kiểu lồng mới trong kiểu cũ: không tách được (để Diff báo, biên dịch đủ).
    readonly Dictionary<string, HashSet<string>> handledNewTypes = new(StringComparer.OrdinalIgnoreCase);

    Dictionary<string, List<(string path, string text)>> AddedTypesInChangedFiles(List<(AsmInfo asm, AsmBaseline b, List<string> files)> changed)
    {
        handledNewTypes.Clear();
        var result = new Dictionary<string, List<(string path, string text)>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (asm, b, files) in changed)
        {
            var parse = ParseOptions(asm);
            var optsKey = ParseOptsKey(asm);
            foreach (var f in files)
            {
                if (!b.Files.TryGetValue(f, out var st)) continue;
                var oldText = Baselines.TextOf(st, f, out _);
                if (oldText == null) continue;
                string newText = TextOf(f);
                SyntaxNode oldRoot, newRoot;
                if (TryGetPatchTrees(f, out var ptc) && ptc.OptsKey == optsKey && ptc.OldTxt == oldText && ptc.NewTxt == newText)
                {
                    oldRoot = ptc.OldTree.GetRoot();
                    newRoot = ptc.NewTree.GetRoot();
                }
                else
                {
                    oldRoot = CSharpSyntaxTree.ParseText(oldText, parse).GetRoot();
                    newRoot = CSharpSyntaxTree.ParseText(newText, parse).GetRoot();
                }
                var oldKeys = oldRoot.DescendantNodes().OfType<BaseTypeDeclarationSyntax>().Select(TypeKey).ToHashSet();
                var oldDelKeys = oldRoot.DescendantNodes().OfType<DelegateDeclarationSyntax>().Where(d => d.Parent is not BaseTypeDeclarationSyntax).Select(FullName).ToHashSet();
                var activeDirs = ActiveDirectivesText(newRoot);
                var candidates = newRoot.DescendantNodes().OfType<BaseTypeDeclarationSyntax>().Where(td => td.Parent is not BaseTypeDeclarationSyntax)
                    .Cast<MemberDeclarationSyntax>()
                    .Concat(newRoot.DescendantNodes().OfType<DelegateDeclarationSyntax>().Where(d => d.Parent is not BaseTypeDeclarationSyntax));
                foreach (var td in candidates)
                {
                    var key = td is BaseTypeDeclarationSyntax bt ? TypeKey(bt) : FullName(td);
                    if (td is BaseTypeDeclarationSyntax ? oldKeys.Contains(key) : oldDelKeys.Contains(key)) continue;
                    var sb = new StringBuilder();
                    if (!string.IsNullOrEmpty(activeDirs)) sb.AppendLine(activeDirs);
                    var unit = (CompilationUnitSyntax)newRoot;
                    foreach (var e in unit.Externs) sb.AppendLine(e.ToString());
                    foreach (var u in unit.Usings) sb.AppendLine(u.ToString());
                    var nss = td.Ancestors().OfType<BaseNamespaceDeclarationSyntax>().Reverse().ToList();
                    foreach (var ns in nss)
                    {
                        sb.Append("namespace ").Append(ns.Name).AppendLine(" {");
                        foreach (var e in ns.Externs) sb.AppendLine(e.ToString());
                        foreach (var u in ns.Usings) sb.AppendLine(u.ToString());
                    }
                    var cleanTd = td
                        .WithLeadingTrivia(td.GetLeadingTrivia().Where(tr => !tr.IsDirective))
                        .WithTrailingTrivia(td.GetTrailingTrivia().Where(tr => !tr.IsDirective));
                    sb.AppendLine(cleanTd.ToFullString());
                    foreach (var _ in nss) sb.AppendLine("}");
                    if (!result.TryGetValue(asm.Name, out var list)) result[asm.Name] = list = new();
                    list.Add((f + "#" + key, sb.ToString()));
                    if (!handledNewTypes.TryGetValue(f, out var set)) handledNewTypes[f] = set = new HashSet<string>();
                    set.Add(key);
                }
            }
        }
        return result;
    }

    // khóa kiểu như SyntaxDiff: Ns.Name`n, kiểu lồng Outer+Inner
    static string TypeKey(BaseTypeDeclarationSyntax td)
    {
        string Name(BaseTypeDeclarationSyntax t) => t.Identifier.Text + ((t as TypeDeclarationSyntax)?.TypeParameterList is { } tp ? "`" + tp.Parameters.Count : "");
        var parts = new List<string>();
        var outer = td.Ancestors().OfType<BaseTypeDeclarationSyntax>().Reverse().Select(Name).ToList();
        string ns = string.Join(".", td.Ancestors().OfType<BaseNamespaceDeclarationSyntax>().Reverse().Select(n => n.Name.ToString()));
        string head = outer.Count > 0 ? string.Join("+", outer) + "+" + Name(td) : Name(td);
        return ns == "" ? head : ns + "." + head;
    }

    static NewTypesAsm ToWire(NewGen g) => new()
    {
        Assembly = g.Assembly, Name = g.Name, DllBytes = g.Dll, PdbBytes = g.Pdb, Types = g.Types, Files = g.Files,
    };
}
