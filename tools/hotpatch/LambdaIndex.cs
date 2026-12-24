// Danh mục hàm lambda / hàm cục bộ trong DLL Unity đã biên dịch (đọc metadata + PDB của chính DLL đó): token, tên (<Update>b__12_0,
// <Start>g__Local|5_0), kiểu chứa, chữ ký, điểm dòng đầu (file, dòng, cột) và field của lớp closure (<>c__DisplayClass...). Dùng để vá
// thẳng hàm lambda GỐC (Lambdas.cs): delegate đã đăng ký từ trước (AddListener trong Start, gán vào field / event) trỏ vào hàm lambda gốc,
// nên chỉ vá hàm chứa thì nó vẫn chạy code cũ.
// Điểm dòng đầu nằm trong thân lambda trong mã nguồn mốc (bản Unity đã biên dịch) -> biết hàm sinh nào ứng với lambda nào, khỏi đoán thứ tự
// đánh số của trình biên dịch. Lambda async không có điểm dòng ở hàm khởi động: lấy của MoveNext trong state machine <tên>d__N.
using System.Collections.Immutable;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;

namespace HotPatch;

sealed class DllLambda
{
    public int Token;
    public string Name;        // <Update>b__12_0, <Update>b__0 (trong closure), <Start>g__Local|5_0
    public string Owner;       // tên metadata kiểu chứa hàm sinh: Ns.Player, Ns.Player+<>c, Ns.Player+<>c__DisplayClass12_0
    public string UserType;    // kiểu người dùng ngoài cùng (bỏ các kiểu sinh): Ns.Player
    public string Kind;        // this (hàm instance của kiểu người dùng) | static | cache (<>c) | closure (lớp <>c__DisplayClass) | structclosure
    public bool Generic;       // kiểu chứa / hàm có tham số kiểu
    public string Return;      // dạng chuẩn (LambdaIndex.Canon)
    public List<string> Params = new();
    public string Doc;         // đường dẫn file (như trong PDB)
    public int Line, Col;      // điểm dòng đầu, đếm từ 1
}

sealed class DllStateMachine
{
    public int MoveNextToken;
    public string StateMachineType;  // Ns.Player+<Loop>d__5
    public string UserType;          // Ns.Player
    public string MethodName;        // Loop
    public bool IsValueType;         // true: async struct state machine; false: iterator class state machine
    public bool Generic;
    public Dictionary<string, string> Fields = new(StringComparer.Ordinal);
    public string Doc;
    public int Line;
}

sealed class LambdaIndex
{
    public readonly List<DllLambda> Lambdas = new();
    public readonly List<DllStateMachine> StateMachines = new();
    public readonly Dictionary<string, List<DllLambda>> ByDoc = new(StringComparer.OrdinalIgnoreCase);
    // closure: kiểu -> field (tên -> kiểu dạng chuẩn); field nối closure ngoài: CS$<>8__locals1...
    public readonly Dictionary<string, Dictionary<string, string>> Fields = new();

    static readonly Dictionary<string, (string stamp, LambdaIndex index)> cache = new(StringComparer.OrdinalIgnoreCase);

    // null: không đọc được (không có PDB...)
    public static LambdaIndex For(string dll, string stamp)
    {
        lock (cache)
        {
            if (cache.TryGetValue(dll, out var c) && c.stamp == stamp) return c.index;
            LambdaIndex idx = null;
            try { idx = Read(dll); }
            catch (Exception e) { Log.Write($"lambda index {dll}: {e.Message}"); }
            cache[dll] = (stamp, idx);
            return idx;
        }
    }

    // tìm field tên name trong closure kiểu owner, theo cả chuỗi closure ngoài (CS$<>8__locals*) -> kiểu dạng chuẩn, null: không có
    public string FindField(string owner, string name, int depth = 0)
    {
        if (depth > 16 || !Fields.TryGetValue(owner, out var fs)) return null;
        if (fs.TryGetValue(name, out var t)) return t;
        foreach (var (fn, ft) in fs)
            if (fn.StartsWith("CS$<>8__locals", StringComparison.Ordinal) && FindField(ft, name, depth + 1) is string found) return found;
        return null;
    }

    static LambdaIndex Read(string dll)
    {
        var pdbPath = Path.ChangeExtension(dll, ".pdb");
        if (!File.Exists(pdbPath)) return null;
        // đọc hết vào bộ nhớ: không giữ khóa file (Unity ghi đè DLL khi biên dịch), dùng MemoryStream tránh thêm bản sao ImmutableArray trên LOH
        using var pe = new PEReader(new MemoryStream(Shared.ReadAllBytes(dll)));
        var md = pe.GetMetadataReader();
        using var pdbProvider = MetadataReaderProvider.FromPortablePdbStream(new MemoryStream(Shared.ReadAllBytes(pdbPath)));
        var pdb = pdbProvider.GetMetadataReader();
        var idx = new LambdaIndex();
        var provider = new CanonProvider();
        var typeNames = new Dictionary<TypeDefinitionHandle, string>();
        string TypeName(TypeDefinitionHandle h)
        {
            if (typeNames.TryGetValue(h, out var n)) return n;
            var t = md.GetTypeDefinition(h);
            var decl = t.GetDeclaringType();
            n = decl.IsNil ? Join(md.GetString(t.Namespace), md.GetString(t.Name)) : TypeName(decl) + "+" + md.GetString(t.Name);
            return typeNames[h] = n;
        }
        (string doc, int line, int col)? FirstPoint(MethodDefinitionHandle h)
        {
            foreach (var sp in pdb.GetMethodDebugInformation(h).GetSequencePoints())
                if (!sp.IsHidden) return (pdb.GetString(pdb.GetDocument(sp.Document).Name), sp.StartLine, sp.StartColumn);
            return null;
        }
        foreach (var th in md.TypeDefinitions)
        {
            var t = md.GetTypeDefinition(th);
            string owner = TypeName(th);
            string shortName = md.GetString(t.Name);
            bool ownerGenerated = shortName.StartsWith("<", StringComparison.Ordinal);
            if (shortName.StartsWith("<>c__DisplayClass", StringComparison.Ordinal))
            {
                var fs = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var fh in t.GetFields())
                {
                    var f = md.GetFieldDefinition(fh);
                    fs[md.GetString(f.Name)] = f.DecodeSignature(provider, null);
                }
                idx.Fields[owner] = fs;
            }
            bool ownerGeneric = t.GetGenericParameters().Count > 0;
            for (var d = t.GetDeclaringType(); !d.IsNil && !ownerGeneric; d = md.GetTypeDefinition(d).GetDeclaringType())
                ownerGeneric = md.GetTypeDefinition(d).GetGenericParameters().Count > 0;
            // Iterator state machine (<Method>d__N): ghi lại MoveNext token + field để detour sống coroutine đang chạy
            if (shortName.StartsWith("<", StringComparison.Ordinal) && shortName.Contains(">d__", StringComparison.Ordinal))
            {
                int gt = shortName.IndexOf(">d__", StringComparison.Ordinal);
                string mname = gt > 1 ? shortName[1..gt] : null;
                if (!string.IsNullOrEmpty(mname) && !mname.Contains('<') && !mname.Contains('>'))
                {
                    foreach (var smh in t.GetMethods())
                    {
                        var sm = md.GetMethodDefinition(smh);
                        if (md.GetString(sm.Name) != "MoveNext") continue;
                        var sp = FirstPoint(smh);
                        if (sp == null) continue;
                        var u = th;
                        while (md.GetString(md.GetTypeDefinition(u).Name).StartsWith("<", StringComparison.Ordinal) && !md.GetTypeDefinition(u).GetDeclaringType().IsNil)
                            u = md.GetTypeDefinition(u).GetDeclaringType();
                        var smFields = new Dictionary<string, string>(StringComparer.Ordinal);
                        foreach (var fh in t.GetFields())
                        {
                            var fd = md.GetFieldDefinition(fh);
                            smFields[md.GetString(fd.Name)] = fd.DecodeSignature(provider, null);
                        }
                        idx.StateMachines.Add(new DllStateMachine
                        {
                            MoveNextToken = MetadataTokens.GetToken(smh),
                            StateMachineType = owner,
                            UserType = TypeName(u),
                            MethodName = mname,
                            IsValueType = IsValueType(md, t),
                            Generic = ownerGeneric,
                            Fields = smFields,
                            Doc = sp.Value.doc,
                            Line = sp.Value.line,
                        });
                        break;
                    }
                }
            }
            foreach (var mh in t.GetMethods())
            {
                var m = md.GetMethodDefinition(mh);
                string name = md.GetString(m.Name);
                if (!name.StartsWith("<", StringComparison.Ordinal) || !(name.Contains(">b__") || name.Contains(">g__"))) continue;
                var sig = m.DecodeSignature(provider, null);
                bool isStatic = (m.Attributes & System.Reflection.MethodAttributes.Static) != 0;
                var l = new DllLambda
                {
                    Token = MetadataTokens.GetToken(mh), Name = name, Owner = owner, Return = sig.ReturnType, Params = sig.ParameterTypes.ToList(),
                    Generic = ownerGeneric || sig.GenericParameterCount > 0,
                };
                // kiểu người dùng ngoài cùng
                var u = th;
                while (md.GetString(md.GetTypeDefinition(u).Name).StartsWith("<", StringComparison.Ordinal) && !md.GetTypeDefinition(u).GetDeclaringType().IsNil)
                    u = md.GetTypeDefinition(u).GetDeclaringType();
                l.UserType = TypeName(u);
                bool valueOwner = IsValueType(md, t);
                if (shortName == "<>c") l.Kind = "cache";
                else if (shortName.StartsWith("<>c__DisplayClass", StringComparison.Ordinal)) l.Kind = valueOwner ? "structclosure" : "closure";
                else if (ownerGenerated) l.Kind = "other";
                else if (isStatic) l.Kind = l.Params.Count > 0 && l.Params[^1].EndsWith("&", StringComparison.Ordinal) && l.Params[^1].Contains("<>c__DisplayClass") ? "structclosure" : "static";
                else l.Kind = "this";
                var p = FirstPoint(mh);
                if (p == null)
                {
                    // async lambda / hàm cục bộ async hay iterator: điểm dòng nằm ở MoveNext của state machine lồng trong cùng kiểu (<tên>d__N)
                    foreach (var nh in t.GetNestedTypes())
                    {
                        var nt = md.GetTypeDefinition(nh);
                        var nn = md.GetString(nt.Name);
                        if (!nn.StartsWith("<" + name + ">d", StringComparison.Ordinal)) continue;
                        foreach (var smh in nt.GetMethods())
                            if (md.GetString(md.GetMethodDefinition(smh).Name) == "MoveNext") p = FirstPoint(smh);
                        if (p != null) break;
                    }
                }
                if (p == null) continue;
                (l.Doc, l.Line, l.Col) = p.Value;
                idx.Lambdas.Add(l);
                try
                {
                    var fullDoc = Path.GetFullPath(l.Doc);
                    if (!idx.ByDoc.TryGetValue(fullDoc, out var dl)) idx.ByDoc[fullDoc] = dl = new List<DllLambda>();
                    dl.Add(l);
                }
                catch (Exception ex) { Log.Swallow("LambdaIndex.FullPath", ex); }
            }
        }
        return idx;
    }

    static bool IsValueType(MetadataReader md, TypeDefinition t)
    {
        var bt = t.BaseType;
        if (bt.IsNil || bt.Kind != HandleKind.TypeReference) return false;
        var r = md.GetTypeReference((TypeReferenceHandle)bt);
        return md.GetString(r.Namespace) == "System" && md.GetString(r.Name) is "ValueType" or "Enum";
    }

    static string Join(string ns, string name) => string.IsNullOrEmpty(ns) ? name : ns + "." + name;

    // ---------- dạng chuẩn của kiểu: giống nhau từ metadata và từ Roslyn ----------
    // Ns.Outer+Inner`1[System.Int32], mảng T[] / T[,], con trỏ T*, ref T&, tham số kiểu !0 (của kiểu) / !!0 (của hàm)

    public static string Canon(Microsoft.CodeAnalysis.ITypeSymbol t)
    {
        switch (t)
        {
            case Microsoft.CodeAnalysis.IArrayTypeSymbol a: return Canon(a.ElementType) + (a.Rank == 1 ? "[]" : "[" + new string(',', a.Rank - 1) + "]");
            case Microsoft.CodeAnalysis.IPointerTypeSymbol p: return Canon(p.PointedAtType) + "*";
            case Microsoft.CodeAnalysis.IDynamicTypeSymbol: return "System.Object";
            case Microsoft.CodeAnalysis.ITypeParameterSymbol tp:
                return tp.TypeParameterKind == Microsoft.CodeAnalysis.TypeParameterKind.Method ? "!!" + tp.Ordinal : "!" + TypeParamIndex(tp);
            case Microsoft.CodeAnalysis.INamedTypeSymbol n:
            {
                string name = MetaName(n.OriginalDefinition);
                var args = new List<Microsoft.CodeAnalysis.ITypeSymbol>();
                for (var x = n; x != null; x = x.ContainingType) args.InsertRange(0, x.TypeArguments);
                bool open = n.IsUnboundGenericType;
                return args.Count == 0 || open ? name : name + "[" + string.Join(",", args.Select(Canon)) + "]";
            }
            default: return t.ToDisplayString();
        }
    }

    // vị trí tham số kiểu trong cả chuỗi kiểu chứa (metadata đánh số phẳng)
    static int TypeParamIndex(Microsoft.CodeAnalysis.ITypeParameterSymbol tp)
    {
        if (tp.DeclaringType is not { } dt) return tp.Ordinal;
        int before = 0;
        for (var x = dt.ContainingType; x != null; x = x.ContainingType) before += x.Arity;
        return before + tp.Ordinal;
    }

    public static string MetaName(Microsoft.CodeAnalysis.INamedTypeSymbol t) => t.ContainingType != null ? MetaName(t.ContainingType) + "+" + t.MetadataName
        : t.ContainingNamespace is { IsGlobalNamespace: false } ns ? ns.ToDisplayString() + "." + t.MetadataName : t.MetadataName;

    sealed class CanonProvider : ISignatureTypeProvider<string, object>
    {
        public string GetPrimitiveType(PrimitiveTypeCode c) => c switch
        {
            PrimitiveTypeCode.Void => "System.Void", PrimitiveTypeCode.Boolean => "System.Boolean", PrimitiveTypeCode.Char => "System.Char",
            PrimitiveTypeCode.SByte => "System.SByte", PrimitiveTypeCode.Byte => "System.Byte", PrimitiveTypeCode.Int16 => "System.Int16",
            PrimitiveTypeCode.UInt16 => "System.UInt16", PrimitiveTypeCode.Int32 => "System.Int32", PrimitiveTypeCode.UInt32 => "System.UInt32",
            PrimitiveTypeCode.Int64 => "System.Int64", PrimitiveTypeCode.UInt64 => "System.UInt64", PrimitiveTypeCode.Single => "System.Single",
            PrimitiveTypeCode.Double => "System.Double", PrimitiveTypeCode.String => "System.String", PrimitiveTypeCode.Object => "System.Object",
            PrimitiveTypeCode.IntPtr => "System.IntPtr", PrimitiveTypeCode.UIntPtr => "System.UIntPtr", PrimitiveTypeCode.TypedReference => "System.TypedReference",
            _ => c.ToString(),
        };
        public string GetTypeFromDefinition(MetadataReader r, TypeDefinitionHandle h, byte kind)
        {
            var t = r.GetTypeDefinition(h);
            var decl = t.GetDeclaringType();
            return decl.IsNil ? Join(r.GetString(t.Namespace), r.GetString(t.Name)) : GetTypeFromDefinition(r, decl, 0) + "+" + r.GetString(t.Name);
        }
        public string GetTypeFromReference(MetadataReader r, TypeReferenceHandle h, byte kind)
        {
            var t = r.GetTypeReference(h);
            return t.ResolutionScope.Kind == HandleKind.TypeReference
                ? GetTypeFromReference(r, (TypeReferenceHandle)t.ResolutionScope, 0) + "+" + r.GetString(t.Name)
                : Join(r.GetString(t.Namespace), r.GetString(t.Name));
        }
        public string GetTypeFromSpecification(MetadataReader r, object ctx, TypeSpecificationHandle h, byte kind) => r.GetTypeSpecification(h).DecodeSignature(this, ctx);
        public string GetSZArrayType(string e) => e + "[]";
        public string GetArrayType(string e, ArrayShape s) => e + "[" + new string(',', s.Rank - 1) + "]";
        public string GetByReferenceType(string e) => e + "&";
        public string GetPointerType(string e) => e + "*";
        public string GetPinnedType(string e) => e;
        public string GetGenericInstantiation(string g, ImmutableArray<string> args) => g + "[" + string.Join(",", args) + "]";
        public string GetGenericTypeParameter(object ctx, int i) => "!" + i;
        public string GetGenericMethodParameter(object ctx, int i) => "!!" + i;
        public string GetModifiedType(string mod, string t, bool required) => t;
        public string GetFunctionPointerType(MethodSignature<string> s) => "fnptr";
    }
}
