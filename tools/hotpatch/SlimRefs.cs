// Biên dịch bản vá với bộ tham chiếu gọn. Đo (14/11/2026, Roslyn đã ấm, một class bản vá nhỏ): emit với đủ 261 tham chiếu của assembly
// 7,6 ms, bỏ ~120 shim của netstandard 4,7 ms, chỉ 6 tham chiếu cần thiết 2,7 ms: Roslyn tốn theo số tham chiếu (gộp namespace, tra tên
// qua từng assembly) chứ không theo cỡ bản vá.
//
// Bộ gọn = assembly của mọi symbol / kiểu mà phần code đổi dùng, theo semantic model của bản biên dịch đủ (self), kèm lớp cha, interface,
// kiểu tham số / trả về / đối số generic của chúng; DLL gốc; netstandard + mscorlib; tham chiếu không có file (kiểu mới của phiên). Vì sao
// không đổi nghĩa: overload / extension / kiểu mà bản đủ đã chọn đều còn trong bộ gọn, mà bỏ bớt ứng viên thua thì C# vẫn chọn đúng ứng
// viên đó (ứng viên tốt nhất tốt hơn từng ứng viên kia; tra extension dừng ở tầng có ứng viên dùng được, tầng đó vẫn còn). Thiếu tham
// chiếu Roslyn cần (CS0012: kiểu nằm ở assembly chưa tham chiếu) thì thêm đúng assembly đó rồi thử lại; lỗi khác thì dùng bộ đủ như cũ.
// Tắt: HOTPATCH_SLIM=0.
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Emit;

namespace HotPatch;

sealed partial class Patcher
{
    // Cache theo từng đối tượng template: DLL biên dịch lại không đổi đường dẫn nhưng Template(a) tạo đối tượng mới, tự bỏ bộ gọn cũ
    readonly System.Runtime.CompilerServices.ConditionalWeakTable<CSharpCompilation, Dictionary<string, CSharpCompilation>> slimTemplates = new();
    static readonly bool slimOff = Environment.GetEnvironmentVariable("HOTPATCH_SLIM") == "0";

    CSharpCompilation SlimTemplate(AsmInfo asm, CSharpCompilation template, CSharpCompilation self,
        List<(SyntaxTree tree, List<Change> changes, string rel)> changesByTree, Dictionary<SyntaxTree, SemanticModel> models, string asmName = null)
    {
        if (slimOff) return null;
        try
        {
            var asms = new HashSet<IAssemblySymbol>(SymbolEqualityComparer.Default);
            var seen = new HashSet<ITypeSymbol>(SymbolEqualityComparer.Default);
            void AddType(ITypeSymbol t)
            {
                if (t == null || !seen.Add(t)) return;
                if (t.ContainingAssembly != null) asms.Add(t.ContainingAssembly);
                for (var b = t.BaseType; b != null; b = b.BaseType) AddType(b);
                foreach (var i in t.AllInterfaces) AddType(i);
                switch (t)
                {
                    case INamedTypeSymbol n: foreach (var a in n.TypeArguments) AddType(a); if (n.ContainingType != null) AddType(n.ContainingType); break;
                    case IArrayTypeSymbol arr: AddType(arr.ElementType); break;
                    case IPointerTypeSymbol p: AddType(p.PointedAtType); break;
                }
            }
            void AddSym(ISymbol s)
            {
                if (s == null) return;
                if (s.ContainingAssembly != null) asms.Add(s.ContainingAssembly);
                AddType(s.ContainingType);
                switch (s)
                {
                    case IMethodSymbol m:
                        AddType(m.ReturnType);
                        foreach (var p in m.Parameters) AddType(p.Type);
                        foreach (var a in m.TypeArguments) AddType(a);
                        if (m.ReducedFrom != null) AddSym(m.ReducedFrom); // extension gọi kiểu x.M()
                        break;
                    case IPropertySymbol p: AddType(p.Type); foreach (var q in p.Parameters) AddType(q.Type); break;
                    case IFieldSymbol f: AddType(f.Type); break;
                    case IEventSymbol e: AddType(e.Type); break;
                    case ILocalSymbol l: AddType(l.Type); break;
                    case IParameterSymbol pa: AddType(pa.Type); break;
                    case ITypeSymbol t: AddType(t); break;
                }
            }
            foreach (var (tree, changes, _) in changesByTree)
            {
                var model = models[tree];
                var visitedNodes = new HashSet<SyntaxNode>();
                foreach (var c in changes)
                {
                    AddSym(model.GetDeclaredSymbol(c.Decl));
                    foreach (var root in c.ScopeNodes)
                        if (root != null)
                            foreach (var n in root.DescendantNodesAndSelf())
                            {
                                if (!visitedNodes.Add(n)) continue;
                                var si = model.GetSymbolInfo(n);
                                AddSym(si.Symbol);
                                foreach (var cs in si.CandidateSymbols) AddSym(cs);
                                var ti = model.GetTypeInfo(n);
                                AddType(ti.Type);
                                AddType(ti.ConvertedType);
                            }
                    if (c.Decl != null)
                        foreach (var n in c.Decl.DescendantNodesAndSelf())
                        {
                            if (!visitedNodes.Add(n)) continue;
                            var si = model.GetSymbolInfo(n);
                            AddSym(si.Symbol);
                            foreach (var cs in si.CandidateSymbols) AddSym(cs);
                            var ti = model.GetTypeInfo(n);
                            AddType(ti.Type);
                            AddType(ti.ConvertedType);
                        }
                }
            }
            var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { asm.Output };
            foreach (var a in asms)
                if (self.GetMetadataReference(a) is MetadataReference mr && PathOf(mr) is string p) paths.Add(p);
            // kiểu cơ bản (object, string, Exception...) và kiểu Roslyn tự dùng khi dựng mã (bản vá dùng thêm reflection / Unsafe...)
            foreach (var r in template.References)
                if (PathOf(r) is string p && (p.EndsWith("/netstandard.dll", StringComparison.OrdinalIgnoreCase) || p.EndsWith("/mscorlib.dll", StringComparison.OrdinalIgnoreCase)
                    || p.EndsWith("/UnityEngine.CoreModule.dll", StringComparison.OrdinalIgnoreCase))) paths.Add(p);
            if (ctx.HotFields && ctx.BridgeAssembly?.Output is string bridge) paths.Add(bridge);
            return Slim(template, paths, asmName);
        }
        catch (Exception e)
        {
            Log.Write("slim refs: " + e.Message);
            return null;
        }
    }

    CSharpCompilation Slim(CSharpCompilation template, HashSet<string> paths, string asmName = null)
    {
        var list = template.References.Where(r => PathOf(r) is not string p || paths.Contains(p)).ToList();
        string targetName = string.IsNullOrEmpty(asmName) ? template.AssemblyName : asmName;
        string key = targetName + "|" + template.References.Count() + "|" + string.Join("|", list.Select(r => PathOf(r) ?? r.Display).OrderBy(x => x, StringComparer.OrdinalIgnoreCase));
        var dict = slimTemplates.GetOrCreateValue(template);
        if (dict.TryGetValue(key, out var t)) return t;
        if (dict.Count > 64) dict.Clear();
        var slim = template.WithReferences(list);
        if (!string.Equals(slim.AssemblyName, targetName, StringComparison.Ordinal)) slim = slim.WithAssemblyName(targetName);
        return dict[key] = slim;
    }

    // CS0012 ("kiểu X nằm ở assembly 'Tên, Version=...' chưa tham chiếu"): thêm đúng assembly đó. Không có gì để thêm -> null (dùng bộ đủ)
    CSharpCompilation WithMissingRefs(CSharpCompilation slim, EmitResult emit, CSharpCompilation template, string asmName = null)
    {
        var names = emit.Diagnostics.Where(d => d.Id == "CS0012").Select(d => System.Text.RegularExpressions.Regex.Match(d.GetMessage(), @"assembly '([^,']+)").Groups[1].Value)
            .Where(n => n != "").ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (names.Count == 0 || emit.Diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error && d.Id != "CS0012")) return null;
        var paths = slim.References.Select(PathOf).Where(p => p != null).ToHashSet(StringComparer.OrdinalIgnoreCase);
        int before = paths.Count;
        foreach (var r in template.References)
            if (PathOf(r) is string p && template.GetAssemblyOrModuleSymbol(r) is IAssemblySymbol a && names.Contains(a.Identity.Name)) paths.Add(p);
        return paths.Count == before ? null : Slim(template, paths, asmName);
    }
}
