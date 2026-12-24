// Tìm mọi hàm mà Burst biên dịch: job / system / hàm có [BurstCompile], và mọi hàm chúng gọi tới (Burst dịch cả cây gọi thành
// mã máy riêng). Vá nóng những hàm này chỉ đổi bản C#, còn game vẫn chạy bản Burst cũ -> phải biên dịch đủ, không được báo "đã vá".
// Đọc thẳng IL của DLL (System.Reflection.Metadata), không cần Unity. Khóa hàm: "Ns.Type+Nested::Method" (gộp overload: chặt hơn
// cần thiết một chút, nhưng chỉ dẫn tới biên dịch đủ, không bao giờ vá sai).
using System.Reflection.Emit;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;

namespace HotPatch;

static class BurstScan
{
    static readonly object gate = new();
    static string cacheKey;
    static HashSet<string> cache = new();

    static bool ReferencesBurst(MetadataReader md)
    {
        foreach (var h in md.TypeReferences)
            if (md.GetString(md.GetTypeReference(h).Name) == "BurstCompileAttribute") return true;
        foreach (var h in md.TypeDefinitions)
            if (md.GetString(md.GetTypeDefinition(h).Name) == "BurstCompileAttribute") return true;
        return false;
    }

    // dlls: các assembly của game (không gồm package trong PackageCache) -> tập khóa hàm Burst dịch tới
    public static HashSet<string> Reachable(IEnumerable<(string dll, string stamp)> dlls)
    {
        var input = dlls as IList<(string dll, string stamp)> ?? dlls.ToList();
        string key = string.Join("|", input.Select(d => d.dll + "@" + d.stamp));
        lock (gate)
        {
            if (key == cacheKey) return cache;
            var list = input.Where(d => File.Exists(d.dll)).ToList();

            var index = new Dictionary<string, List<(PEReader pe, MetadataReader md, MethodDefinitionHandle h)>>();
            var queue = new Queue<string>();
            var seen = new HashSet<string>();
            var readers = new List<(PEReader pe, MetadataReader md, bool hasBurstRef)>();
            try
            {
                bool anyBurst = false;
                foreach (var (dll, _) in list)
                {
                    var pe = new PEReader(new MemoryStream(Shared.ReadAllBytes(dll)));
                    if (!pe.HasMetadata) { pe.Dispose(); continue; }
                    var md = pe.GetMetadataReader();
                    bool hasBurstRef = ReferencesBurst(md);
                    if (hasBurstRef) anyBurst = true;
                    readers.Add((pe, md, hasBurstRef));
                }
                if (anyBurst)
                {
                    var subTypes = new Dictionary<string, List<string>>();
                    var explicitImpls = new Dictionary<string, List<string>>();
                    string ResolveEntityTypeName(MetadataReader rmd, EntityHandle eh) => eh.Kind switch
                    {
                        HandleKind.TypeDefinition => TypeName(rmd, (TypeDefinitionHandle)eh),
                        HandleKind.TypeReference => TypeRefName(rmd, (TypeReferenceHandle)eh),
                        HandleKind.TypeSpecification => TypeSpecName(rmd, (TypeSpecificationHandle)eh),
                        _ => null,
                    };
                    void AddSub(string baseT, string derivedT)
                    {
                        if (string.IsNullOrEmpty(baseT) || baseT == "System.Object" || baseT == "System.ValueType") return;
                        if (!subTypes.TryGetValue(baseT, out var sl)) subTypes[baseT] = sl = new();
                        sl.Add(derivedT);
                    }
                    foreach (var (pe, md, hasBurstRef) in readers)
                    {
                        foreach (var th in md.TypeDefinitions)
                        {
                            var td = md.GetTypeDefinition(th);
                            string tname = TypeName(md, th);
                            if (!td.BaseType.IsNil) AddSub(ResolveEntityTypeName(md, td.BaseType), tname);
                            foreach (var ii in td.GetInterfaceImplementations())
                                AddSub(ResolveEntityTypeName(md, md.GetInterfaceImplementation(ii).Interface), tname);
                            foreach (var mi in td.GetMethodImplementations())
                            {
                                var mImpl = md.GetMethodImplementation(mi);
                                var declK = MethodKey(md, mImpl.MethodDeclaration);
                                var bodyK = MethodKey(md, mImpl.MethodBody);
                                if (declK != null && bodyK != null)
                                {
                                    if (!explicitImpls.TryGetValue(declK, out var el)) explicitImpls[declK] = el = new();
                                    el.Add(bodyK);
                                }
                            }
                            bool burstType = hasBurstRef && HasBurst(md, td.GetCustomAttributes());
                            foreach (var mh in td.GetMethods())
                            {
                                var m = md.GetMethodDefinition(mh);
                                string mk = tname + "::" + md.GetString(m.Name);
                                if (!index.TryGetValue(mk, out var l)) index[mk] = l = new();
                                l.Add((pe, md, mh));
                                if ((burstType || hasBurstRef && HasBurst(md, m.GetCustomAttributes())) && seen.Add(mk)) queue.Enqueue(mk);
                            }
                        }
                    }
                    // lan theo lời gọi: call / callvirt / newobj / ldftn / ldvirtftn (bao gồm cả dispatch ảo / interface qua callvirt / ldvirtftn)
                    while (queue.Count > 0)
                    {
                        var mk = queue.Dequeue();
                        if (!index.TryGetValue(mk, out var defs)) continue;
                        foreach (var (pe, md, mh) in defs)
                            foreach (var (op, callee) in Calls(pe, md, mh))
                            {
                                if (index.ContainsKey(callee) && seen.Add(callee)) queue.Enqueue(callee);
                                if (op is 0x6F or unchecked((short)0xFE07))
                                {
                                    if (explicitImpls.TryGetValue(callee, out var impls))
                                        foreach (var ik in impls)
                                            if (index.ContainsKey(ik) && seen.Add(ik)) queue.Enqueue(ik);
                                    int sep = callee.LastIndexOf("::", StringComparison.Ordinal);
                                    if (sep > 0)
                                    {
                                        string declT = callee[..sep];
                                        string mName = callee[(sep + 2)..];
                                        if (subTypes.ContainsKey(declT))
                                        {
                                            var tq = new Queue<string>();
                                            var tvisited = new HashSet<string> { declT };
                                            tq.Enqueue(declT);
                                            while (tq.Count > 0)
                                            {
                                                var curT = tq.Dequeue();
                                                if (!subTypes.TryGetValue(curT, out var kids)) continue;
                                                foreach (var kid in kids)
                                                {
                                                    if (!tvisited.Add(kid)) continue;
                                                    tq.Enqueue(kid);
                                                    string ovk = kid + "::" + mName;
                                                    if (index.ContainsKey(ovk) && seen.Add(ovk)) queue.Enqueue(ovk);
                                                }
                                            }
                                        }
                                    }
                                }
                            }
                    }
                }
            }
            finally
            {
                foreach (var (r, _, _) in readers) r.Dispose();
            }
            cacheKey = key;
            cache = seen;
            return seen;
        }
    }

    static bool HasBurst(MetadataReader md, CustomAttributeHandleCollection attrs)
    {
        foreach (var ah in attrs)
        {
            var ctor = md.GetCustomAttribute(ah).Constructor;
            EntityHandle parent = ctor.Kind switch
            {
                HandleKind.MemberReference => md.GetMemberReference((MemberReferenceHandle)ctor).Parent,
                HandleKind.MethodDefinition => md.GetMethodDefinition((MethodDefinitionHandle)ctor).GetDeclaringType(),
                _ => default,
            };
            string name = parent.Kind switch
            {
                HandleKind.TypeReference => md.GetString(md.GetTypeReference((TypeReferenceHandle)parent).Name),
                HandleKind.TypeDefinition => md.GetString(md.GetTypeDefinition((TypeDefinitionHandle)parent).Name),
                _ => null,
            };
            if (name == "BurstCompileAttribute") return true;
        }
        return false;
    }

    // tên kiểu dạng metadata của Roslyn: Ns.Outer+Inner
    internal static string TypeName(MetadataReader md, TypeDefinitionHandle h)
    {
        var td = md.GetTypeDefinition(h);
        var declaring = td.GetDeclaringType();
        if (!declaring.IsNil) return TypeName(md, declaring) + "+" + md.GetString(td.Name);
        string ns = md.GetString(td.Namespace);
        return ns.Length > 0 ? ns + "." + md.GetString(td.Name) : md.GetString(td.Name);
    }

    static string TypeRefName(MetadataReader md, TypeReferenceHandle h)
    {
        var tr = md.GetTypeReference(h);
        if (tr.ResolutionScope.Kind == HandleKind.TypeReference)
            return TypeRefName(md, (TypeReferenceHandle)tr.ResolutionScope) + "+" + md.GetString(tr.Name);
        string ns = md.GetString(tr.Namespace);
        return ns.Length > 0 ? ns + "." + md.GetString(tr.Name) : md.GetString(tr.Name);
    }

    static string TypeSpecName(MetadataReader md, TypeSpecificationHandle h)
    {
        try
        {
            var blob = md.GetBlobReader(md.GetTypeSpecification(h).Signature);
            byte code = blob.ReadByte();
            if (code == (byte)SignatureTypeCode.GenericTypeInstance)
            {
                blob.ReadByte(); // Class (0x12) or ValueType (0x11)
                var defOrRef = blob.ReadTypeHandle();
                return defOrRef.Kind switch
                {
                    HandleKind.TypeDefinition => TypeName(md, (TypeDefinitionHandle)defOrRef),
                    HandleKind.TypeReference => TypeRefName(md, (TypeReferenceHandle)defOrRef),
                    HandleKind.TypeSpecification => TypeSpecName(md, (TypeSpecificationHandle)defOrRef),
                    _ => null,
                };
            }
        }
        catch (Exception ex) { Log.Swallow("BurstScan.TypeSpecName", ex); }
        return null;
    }

    // khóa hàm của một token trong IL (giải cả TypeSpecification của kiểu generic đã đóng để không đứt nhánh gọi Burst)
    static string MethodKey(MetadataReader md, EntityHandle h)
    {
        switch (h.Kind)
        {
            case HandleKind.MethodDefinition:
            {
                var m = md.GetMethodDefinition((MethodDefinitionHandle)h);
                return TypeName(md, m.GetDeclaringType()) + "::" + md.GetString(m.Name);
            }
            case HandleKind.MemberReference:
            {
                var r = md.GetMemberReference((MemberReferenceHandle)h);
                if (r.GetKind() != MemberReferenceKind.Method) return null;
                string type = r.Parent.Kind switch
                {
                    HandleKind.TypeReference => TypeRefName(md, (TypeReferenceHandle)r.Parent),
                    HandleKind.TypeDefinition => TypeName(md, (TypeDefinitionHandle)r.Parent),
                    HandleKind.TypeSpecification => TypeSpecName(md, (TypeSpecificationHandle)r.Parent),
                    _ => null,
                };
                return type == null ? null : type + "::" + md.GetString(r.Name);
            }
            case HandleKind.MethodSpecification:
                return MethodKey(md, md.GetMethodSpecification((MethodSpecificationHandle)h).Method);
        }
        return null;
    }

    static IEnumerable<string> Callees(PEReader pe, MetadataReader md, MethodDefinitionHandle mh) =>
        Calls(pe, md, mh).Where(c => c.op is 0x28 or 0x6F or 0x73 or unchecked((short)0xFE06) or unchecked((short)0xFE07)).Select(c => c.key);

    // mọi lệnh gọi / lấy hàm trong IL của một hàm: (opcode, khóa hàm đích)
    internal static IEnumerable<(short op, string key)> Calls(PEReader pe, MetadataReader md, MethodDefinitionHandle mh)
    {
        var m = md.GetMethodDefinition(mh);
        if (m.RelativeVirtualAddress == 0) yield break;
        var il = pe.GetMethodBody(m.RelativeVirtualAddress).GetILBytes();
        for (int i = 0; i < il.Length;)
        {
            short code = il[i++];
            if (code == 0xFE) code = (short)(0xFE00 | il[i++]);
            if (!OperandTypes.TryGetValue(code, out var ot)) yield break; // IL lạ: dừng đọc hàm này
            if (code is 0x28 or 0x6F or 0x73 or unchecked((short)0xFE06) or unchecked((short)0xFE07)) // call callvirt newobj ldftn ldvirtftn
            {
                var key = MethodKey(md, MetadataTokens.EntityHandle(BitConverter.ToInt32(il, i)));
                if (key != null) yield return (code, key);
            }
            i += ot switch
            {
                OperandType.InlineNone => 0,
                OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar => 1,
                OperandType.InlineVar => 2,
                OperandType.InlineI8 or OperandType.InlineR => 8,
                OperandType.InlineSwitch => 4 + 4 * BitConverter.ToInt32(il, i),
                _ => 4,
            };
        }
    }

    // bảng opcode -> kiểu toán hạng, lấy từ System.Reflection.Emit.OpCodes (khỏi tự chép bảng)
    static readonly Dictionary<short, OperandType> OperandTypes = typeof(OpCodes)
        .GetFields(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)
        .Select(f => (OpCode)f.GetValue(null))
        .GroupBy(o => o.Value).ToDictionary(g => g.Key, g => g.First().OperandType);
}
