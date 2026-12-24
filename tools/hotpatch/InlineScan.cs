// Editor ở Release: JIT của Mono chép thẳng hàm ngắn vào chỗ gọi (inline). Vá hàm đó chỉ đổi bản gốc, chỗ gọi đã JIT vẫn chạy
// bản chép cũ mà vẫn báo "đã vá". Đo trên Unity 6000.3 (Mono, Release): hàm < 20 byte IL không có try/catch bị inline (19 byte có,
// 20 byte không; 18 byte có try/catch không), [MethodImpl(AggressiveInlining)] bị inline cả khi dài (41 byte), NoInlining thì không.
// Hàm ngắn mà không chỗ nào trong IL của game gọi thẳng (call / callvirt) - vd. Update() chỉ engine gọi, hàm chỉ dùng qua delegate -
// thì không thể đã bị chép: vẫn vá được. Còn lại: biên dịch đủ.
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;

namespace HotPatch;

static class InlineScan
{
    const int InlineLimit = 20; // INLINE_LENGTH_LIMIT của Mono (mini/method-to-ir.c), khớp số đo

    static readonly object gate = new();
    static string cacheKey;
    static HashSet<string> cache = new();

    // khóa "Ns.Type+Nested::Tên" của mọi hàm được gọi thẳng (call / callvirt) ở đâu đó trong các DLL này (gộp overload: chặt hơn
    // cần thiết một chút, chỉ dẫn tới biên dịch đủ, không bao giờ vá sai)
    public static HashSet<string> CalledDirectly(IEnumerable<(string dll, string stamp)> dlls)
    {
        var list = dlls.Where(d => File.Exists(d.dll)).ToList();
        string key = string.Join("|", list.Select(d => d.dll + "@" + d.stamp));
        lock (gate)
        {
            if (key == cacheKey) return cache;
            var called = new HashSet<string>();
            foreach (var (dll, _) in list)
            {
                using var pe = new PEReader(new MemoryStream(Shared.ReadAllBytes(dll)));
                if (!pe.HasMetadata) continue;
                var md = pe.GetMetadataReader();
                foreach (var mh in md.MethodDefinitions)
                    foreach (var (op, callee) in BurstScan.Calls(pe, md, mh))
                        if (op is 0x28 or 0x6F or 0x73) called.Add(callee);
            }
            cacheKey = key;
            cache = called;
            return called;
        }
    }

    // hàm (token trong dll) có thể đã bị chép vào chỗ gọi không: null = không thể, khác null = lý do. Bridge mới kiểm tiếp lúc áp bằng
    // bit inline_info của Mono (HotPatch.cs, InlineInfo): bit tắt thì vá được dù hàm ngắn.
    public static string Reason(string dll, int token, string methodKey, HashSet<string> called)
    {
        using var pe = new PEReader(new MemoryStream(Shared.ReadAllBytes(dll)));
        return Reason(pe, pe.GetMetadataReader(), token, methodKey, called);
    }

    public static string Reason(PEReader pe, MetadataReader md, int token, string methodKey, HashSet<string> called)
    {
        var m = md.GetMethodDefinition((MethodDefinitionHandle)MetadataTokens.EntityHandle(token));
        var impl = m.ImplAttributes;
        if ((impl & MethodImplAttributes.NoInlining) != 0 || m.RelativeVirtualAddress == 0) return null;
        bool aggressive = (impl & MethodImplAttributes.AggressiveInlining) != 0;
        var body = pe.GetMethodBody(m.RelativeVirtualAddress);
        int size = body.GetILBytes().Length;
        if (!aggressive && (size >= InlineLimit || body.ExceptionRegions.Length > 0)) return null;
        if (called != null && !called.Contains(methodKey)) return null; // called null: coi như có chỗ gọi
        return aggressive ? "has [AggressiveInlining]" : $"is short ({size} bytes of IL)";
    }

    internal readonly record struct InlineCaller(string Assembly, int Token, string TypeName, string MethodName);

    // Quét IL toàn bộ assembly của project (gồm cả assembly không sửa được) để tìm MỌI hàm gọi trực tiếp (call/callvirt/newobj) tới hàm bị inline.
    // An toàn tuyệt đối: chỉ trả true khi mọi caller đều nằm trong assembly sửa được, không phải .cctor / lambda / async / iterator / generic / virtual,
    // số lượng trong giới hạn (<= maxCallers) và tìm thấy >= 1 caller (0 caller nghĩa là bị inline bởi mã ngoài/động không kiểm soát được -> biên dịch đủ).
    public static bool FindDirectCallers(
        IEnumerable<(string asmName, string dll, string stamp, bool editable)> allAsms,
        string targetAsm, int targetToken,
        out string targetKey, out List<InlineCaller> callers, out string refuseReason, int maxCallers = 40)
    {
        targetKey = null;
        callers = new List<InlineCaller>();
        refuseReason = null;

        var asmList = allAsms.Where(a => !string.IsNullOrEmpty(a.dll) && File.Exists(a.dll)).ToList();
        var targetEntry = asmList.FirstOrDefault(a => string.Equals(a.asmName, targetAsm, StringComparison.OrdinalIgnoreCase));
        if (string.IsNullOrEmpty(targetEntry.dll))
        {
            refuseReason = $"assembly {targetAsm} DLL not found on disk";
            return false;
        }

        try
        {
            using var tpe = new PEReader(new MemoryStream(Shared.ReadAllBytes(targetEntry.dll)));
            if (!tpe.HasMetadata) { refuseReason = $"assembly {targetAsm} has no metadata"; return false; }
            var tmd = tpe.GetMetadataReader();
            var tmh = (MethodDefinitionHandle)MetadataTokens.EntityHandle(targetToken);
            var tm = tmd.GetMethodDefinition(tmh);
            var tth = tm.GetDeclaringType();
            var tt = tmd.GetTypeDefinition(tth);
            string tTypeName = BurstScan.TypeName(tmd, tth);
            string tMethodName = tmd.GetString(tm.Name);
            targetKey = tTypeName + "::" + tMethodName;
            if (tm.RelativeVirtualAddress == 0) { refuseReason = $"{targetKey} has no IL body"; return false; }
            if (tMethodName == ".cctor") { refuseReason = $"{targetKey} is a static constructor"; return false; }
            if (tTypeName.IndexOfAny(new[] { '<', '>' }) >= 0 || tMethodName.IndexOfAny(new[] { '<', '>' }) >= 0)
            { refuseReason = $"{targetKey} is compiler-generated"; return false; }
            if (tm.GetGenericParameters().Count > 0 || tt.GetGenericParameters().Count > 0)
            { refuseReason = $"{targetKey} is generic"; return false; }
            if ((tm.Attributes & MethodAttributes.Virtual) != 0)
            { refuseReason = $"{targetKey} is virtual/interface (call sites may dispatch polymorphically)"; return false; }
        }
        catch (Exception ex)
        {
            refuseReason = $"failed to inspect inlined target metadata ({ex.Message})";
            return false;
        }

        var seen = new HashSet<(string asm, int tok)>();
        foreach (var (asmName, dll, _, editable) in asmList)
        {
            try
            {
                using var pe = new PEReader(new MemoryStream(Shared.ReadAllBytes(dll)));
                if (!pe.HasMetadata) continue;
                var md = pe.GetMetadataReader();
                foreach (var mh in md.MethodDefinitions)
                {
                    bool callsTarget = false;
                    foreach (var (op, callee) in BurstScan.Calls(pe, md, mh))
                    {
                        if (op is 0x28 or 0x6F or 0x73 && callee == targetKey)
                        {
                            callsTarget = true;
                            break;
                        }
                    }
                    if (!callsTarget) continue;

                    int cToken = MetadataTokens.GetToken(mh);
                    if (string.Equals(asmName, targetAsm, StringComparison.OrdinalIgnoreCase) && cToken == targetToken)
                        continue; // tự đệ quy

                    var cm = md.GetMethodDefinition(mh);
                    var cth = cm.GetDeclaringType();
                    var ct = md.GetTypeDefinition(cth);
                    string cTypeName = BurstScan.TypeName(md, cth);
                    string cMethodName = md.GetString(cm.Name);
                    string cKey = cTypeName + "::" + cMethodName;

                    if (!editable)
                    { refuseReason = $"inlined {targetKey} is called by {cKey} in non-editable assembly {asmName}"; return false; }
                    if (cm.RelativeVirtualAddress == 0)
                    { refuseReason = $"caller {cKey} has no IL body"; return false; }
                    if (cMethodName == ".cctor")
                    { refuseReason = $"caller {cKey} is a static constructor"; return false; }
                    if (cTypeName.IndexOfAny(new[] { '<', '>' }) >= 0 || cMethodName.IndexOfAny(new[] { '<', '>' }) >= 0)
                    { refuseReason = $"caller {cKey} is compiler-generated (lambda / async / iterator / local function)"; return false; }
                    if (cm.GetGenericParameters().Count > 0 || ct.GetGenericParameters().Count > 0)
                    { refuseReason = $"caller {cKey} is generic"; return false; }

                    if (seen.Add((asmName, cToken)))
                    {
                        if (callers.Count >= maxCallers)
                        { refuseReason = $"inlined {targetKey} has more than {maxCallers} direct callers"; return false; }
                        callers.Add(new InlineCaller(asmName, cToken, cTypeName, cMethodName));
                    }
                }
            }
            catch (Exception ex)
            {
                refuseReason = $"failed scanning callers in {asmName} ({ex.Message})";
                return false;
            }
        }

        if (callers.Count == 0)
        {
            refuseReason = $"no direct managed callers found in project assemblies for inlined {targetKey}";
            return false;
        }
        return true;
    }
}
