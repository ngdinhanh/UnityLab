// Mọi bản đóng của một class generic mà code của game có thể tạo ra, đọc thẳng metadata + IL của DLL (System.Reflection.Metadata).
// Dùng cho hàm của class generic không abstract có tham số kiểu tự do (Holder.GenericMethod): mỗi bản có đối số kiểu giá trị (Box<int>,
// Box<Vector3>) là một mã máy riêng, phải vá từng bản; sót một bản thì bản đó chạy code cũ không báo. Nên chỉ trả kết quả khi chắc đủ,
// còn lại trả lý do (biên dịch đủ).
//   - bản đóng xuất hiện ở chữ ký (field, tham số, biến cục bộ), kiểu cha / interface, toán hạng IL (TypeSpec, MemberRef có cha là
//     TypeSpec, MethodSpec), lồng trong đối số kiểu khác (List<Box<int>>);
//   - bản mở (Box<T> trong Other<T>, Box<U> trong M<U>): đi tiếp các bản đóng của Other / M (bao đóng, lặp tới khi không đổi);
//   - không chắc: MakeGenericMethod ở bất kỳ đâu trong DLL của game, MakeGenericType mà không chứng minh được từ IL rằng bên nhận là
//     typeof(<kiểu mở KHÔNG thuộc assembly game>), ldtoken / typeof / attribute của kiểu mở trên đường đi, hàm generic ảo (bản đóng tới
//     qua hàm cha / interface), đối số là struct generic / con trỏ, DLL ngoài game tham chiếu assembly của kiểu trên đường đi, IL không đọc được.
// Không thấy được: tên kiểu trong chuỗi (Type.GetType("Box`1[...]")) - giới hạn còn lại, ghi trong README.
using System.Collections.Immutable;
using System.Reflection;
using System.Reflection.Emit;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;

namespace HotPatch;

static class GenericInst
{
    // đối số kiểu như đọc từ chữ ký: N kiểu có tên không generic (Value: kiểu giá trị), V / M tham số kiểu của kiểu / hàm chứa,
    // R kiểu tham chiếu ghép (mảng, class generic), S struct generic, X thứ khác (con trỏ, con trỏ hàm)
    sealed record Arg(char K, string Name = null, bool Value = false, int I = 0);

    // một chỗ xuất hiện bản (đóng / mở) của kiểu / hàm generic: đối số + ngữ cảnh (kiểu / hàm chứa) để hiểu V / M
    sealed record Occ(Arg[] Args, string OwnerType, string OwnerMethod, string Where);

    sealed class Graph
    {
        public readonly Dictionary<string, List<Occ>> Occs = new();
        public readonly HashSet<string> VirtualGeneric = new();      // hàm generic ảo / abstract / của interface
        public readonly Dictionary<string, string> LdtokenOpen = new(); // kiểu generic mở dùng với ldtoken -> nơi dùng
        public readonly Dictionary<string, string> AsmOf = new();    // kiểu -> assembly định nghĩa
        public readonly HashSet<string> AsmNames = new(StringComparer.OrdinalIgnoreCase); // tên mọi assembly trong tập đang quét
        public readonly HashSet<string> DefinedTypes = new(StringComparer.Ordinal);       // mọi kiểu định nghĩa trong tập đang quét
        public readonly List<(string Where, string TypeName, string Asm)> PendingMakeGenericType = new(); // lời gọi MakeGenericType đã chứng minh bên nhận là typeof(<TypeRef mở>) -> đối chiếu với AsmNames / DefinedTypes sau khi quét hết
        public string MakeGeneric;                                   // nơi gọi MakeGenericMethod hoặc MakeGenericType chưa chứng minh được bên nhận ngoài game (null: không có)
        public string BadIL;                                         // hàm có IL không đọc được
        public readonly HashSet<string> Attr = new();                // tên kiểu generic ghi trong giá trị attribute (typeof(Box<>) -> "Ns.Box`1")
    }

    static readonly object cacheLock = new();
    static string cacheKey;
    static Graph cache;

    // tên các assembly mà một DLL tham chiếu (chỉ đọc metadata), nhớ theo giờ ghi: DLL ngoài game hiếm khi đổi
    static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (DateTime time, string[] refs)> asmRefs = new(StringComparer.OrdinalIgnoreCase);
    // null: không đọc được (DLL đang bị ghi / khóa): không biết nó tham chiếu gì -> người gọi coi như không chắc (biên dịch đủ), không nhớ
    static string[] AsmRefs(string dll)
    {
        DateTime t;
        try { if (!File.Exists(dll)) return Array.Empty<string>(); t = File.GetLastWriteTimeUtc(dll); } catch { return null; }
        if (asmRefs.TryGetValue(dll, out var c) && c.time == t) return c.refs;
        string[] refs;
        try
        {
            using var fs = new FileStream(dll, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var pe = new PEReader(fs);
            if (!pe.HasMetadata) refs = Array.Empty<string>();
            else
            {
                var md = pe.GetMetadataReader();
                refs = md.AssemblyReferences.Select(h => md.GetString(md.GetAssemblyReference(h).Name)).ToArray();
            }
        }
        catch (BadImageFormatException) { refs = Array.Empty<string>(); } // không phải assembly .NET (DLL native): không tham chiếu gì
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
        asmRefs[dll] = (t, refs);
        return refs;
    }

    // gameDlls: DLL của các assembly game (ctx); externalDlls: DLL tham chiếu không phải của game (package dựng sẵn, plugin, Unity...)
    // -> (mọi bản đóng: mỗi bản một danh sách tên kiểu metadata theo thứ tự tham số, "#ref" = kiểu tham chiếu không có tên dùng được,
    //     null nếu không chắc đủ), lý do khi null
    // extras: ảnh DLL đang chạy mà không phải bản Unity biên dịch (bản vá đang áp của assembly khác, assembly kiểu mới, bản vá vừa dựng):
    // code trong đó cũng tạo được bản đóng (new Box<long>() trong hàm vừa sửa). Hàm điều phối của bản vá (*_mk: typeof(Box<>) +
    // MakeGenericMethod trên thân generic của chính bản vá) không tạo bản đóng nào của kiểu game, bỏ qua.
    public static (List<List<string>> found, string why) Find(string typeMeta, IEnumerable<(string dll, string stamp)> gameDlls, IEnumerable<string> externalDlls,
        IEnumerable<byte[]> extras = null)
    {
        var game = gameDlls.Where(d => File.Exists(d.dll)).ToList();
        string key = string.Join("|", game.Select(d => d.dll + "@" + d.stamp));
        Graph g;
        lock (cacheLock)
        {
            if (key == cacheKey) g = cache;
            else
            {
                g = new Graph();
                foreach (var (dll, _) in game) Scan(Shared.ReadAllBytes(dll), g, false);
                cacheKey = key;
                cache = g;
            }
        }
        var ex = new Graph();
        foreach (var img in extras ?? Enumerable.Empty<byte[]>()) Scan(img, ex, true);
        List<Occ> OccsOf(string e) => (g.Occs.GetValueOrDefault(e) ?? new()).Concat(ex.Occs.GetValueOrDefault(e) ?? new()).ToList();

        string UnsafeMakeGeneric()
        {
            if (g.MakeGeneric != null) return g.MakeGeneric;
            if (ex.MakeGeneric != null) return ex.MakeGeneric;
            foreach (var c in g.PendingMakeGenericType.Concat(ex.PendingMakeGenericType))
            {
                if (string.IsNullOrEmpty(c.Asm)
                    || g.AsmNames.Contains(c.Asm) || ex.AsmNames.Contains(c.Asm)
                    || g.DefinedTypes.Contains(c.TypeName) || ex.DefinedTypes.Contains(c.TypeName))
                    return c.Where;
            }
            return null;
        }
        if (UnsafeMakeGeneric() is string mg) return (null, $"MakeGenericType / MakeGenericMethod is used ({mg}), so closed types made at run time cannot be known");
        if ((g.BadIL ?? ex.BadIL) is string bad) return (null, "could not read the IL of " + bad);

        // các nút (kiểu / hàm, vị trí tham số) mà đối số của typeMeta phụ thuộc: đi ngược từ typeMeta qua đối số V / M
        var direct = OccsOf(typeMeta);
        var sets = new Dictionary<(string e, int i), HashSet<string>>();
        var queue = new Queue<(string e, int i)>();
        var visited = new HashSet<string> { typeMeta };
        void Need(string e, int i)
        {
            if (e == null) return;
            if (sets.TryAdd((e, i), new HashSet<string>())) { queue.Enqueue((e, i)); visited.Add(e); }
        }
        int arity = direct.Count > 0 ? direct[0].Args.Length : 0;
        for (int i = 0; i < arity; i++) Need(typeMeta, i);
        string why = null;
        while (queue.Count > 0 && why == null)
        {
            var (e, i) = queue.Dequeue();
            if (g.VirtualGeneric.Contains(e) || ex.VirtualGeneric.Contains(e)) { why = $"{Short(e)} is a virtual / interface generic method, its closed versions come through overrides"; break; }
            foreach (var o in OccsOf(e))
            {
                if (i >= o.Args.Length) { why = $"{Short(e)}: unexpected number of type arguments in {o.Where}"; break; }
                var a = o.Args[i];
                if (a.K == 'V') { if (o.OwnerType == null) { why = "a type parameter without a declaring type in " + o.Where; break; } Need(o.OwnerType, a.I); }
                else if (a.K == 'M') { if (o.OwnerMethod == null) { why = "a method type parameter outside a method in " + o.Where; break; } Need(o.OwnerMethod, a.I); }
                else if (a.K is 'S' or 'X') { why = $"{Short(e)} gets a generic struct / pointer type argument in {o.Where}"; break; }
            }
        }
        if (why != null) return (null, why);
        foreach (var e in visited)
        {
            var typeName = e.Contains("::") ? e[..e.IndexOf("::")] : e;
            if (g.LdtokenOpen.TryGetValue(e, out var at) || ex.LdtokenOpen.TryGetValue(e, out at)) return (null, $"typeof / ldtoken of the open type {Short(e)} in {at}");
            // typeof(Box<>) trong attribute ghi dạng chuỗi "Ns.Box`1"
            if (g.Attr.Contains(typeName) || ex.Attr.Contains(typeName)) return (null, $"an attribute names the open type {Short(typeName)}");
        }
        // DLL ngoài game (dựng sẵn) tham chiếu assembly của một kiểu trên đường đi: nó có thể tạo bản đóng mà ta không đọc
        var asms = visited.Select(e => g.AsmOf.GetValueOrDefault(e.Contains("::") ? e[..e.IndexOf("::")] : e)).Where(x => x != null).ToHashSet();
        foreach (var ext in externalDlls.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var extRefs = AsmRefs(ext);
            if (extRefs == null) return (null, $"could not read the references of {Path.GetFileName(ext)} (file busy?)");
            foreach (var r in extRefs)
                if (asms.Contains(r)) return (null, $"{Path.GetFileName(ext)} (not compiled by the game) references {r}");
        }
        if (direct.Count == 0) return (new List<List<string>>(), null); // không ai dùng: không có bản nào

        // lan giá trị cụ thể theo worklist + đồ thị phụ thuộc ngược (O(V + E), không lặp lại hằng hay cấp phát List mỗi vòng)
        var dependents = new Dictionary<(string e, int i), List<(string e, int i)>>();
        var work = new Queue<(string e, int i)>();
        var inWork = new HashSet<(string e, int i)>();
        foreach (var (node, set) in sets)
        {
            foreach (var o in OccsOf(node.e))
            {
                var a = o.Args[node.i];
                if (a.K == 'N')
                {
                    if (set.Add((a.Value ? "v:" : "r:") + a.Name) && inWork.Add(node)) work.Enqueue(node);
                }
                else if (a.K == 'R')
                {
                    if (set.Add("r:#ref") && inWork.Add(node)) work.Enqueue(node);
                }
                else if (a.K is 'V' or 'M')
                {
                    var src = (a.K == 'V' ? o.OwnerType : o.OwnerMethod, a.I);
                    if (!dependents.TryGetValue(src, out var dl)) dependents[src] = dl = new();
                    if (!dl.Contains(node)) dl.Add(node);
                }
            }
        }
        while (work.Count > 0)
        {
            var src = work.Dequeue();
            inWork.Remove(src);
            if (!dependents.TryGetValue(src, out var dl)) continue;
            var srcSet = sets[src];
            foreach (var dst in dl)
            {
                var dstSet = sets[dst];
                bool addedAny = false;
                foreach (var x in srcSet)
                    if (dstSet.Add(x)) addedAny = true;
                if (addedAny && inWork.Add(dst)) work.Enqueue(dst);
            }
        }

        // bản đóng của typeMeta: mỗi chỗ xuất hiện một tích các tập đối số
        var res = new List<List<string>>();
        var seen = new HashSet<string>();
        foreach (var o in direct)
        {
            var combos = new List<List<string>> { new() };
            for (int i = 0; i < arity; i++)
            {
                var a = o.Args[i];
                var opts = a.K switch
                {
                    'N' => new List<string> { (a.Value ? "v:" : "r:") + a.Name },
                    'R' => new List<string> { "r:#ref" },
                    'V' => sets[(o.OwnerType, a.I)].ToList(),
                    'M' => sets[(o.OwnerMethod, a.I)].ToList(),
                    _ => new List<string>(),
                };
                combos = combos.SelectMany(c => opts.Select(x => new List<string>(c) { x })).ToList();
                if (combos.Count > 256) return (null, $"too many closed versions of {Short(typeMeta)}");
            }
            foreach (var c in combos)
                if (seen.Add(string.Join(",", c))) res.Add(c);
        }
        return (res, null);
    }

    static readonly System.Text.RegularExpressions.Regex TickArity = new(@"`[0-9]+", System.Text.RegularExpressions.RegexOptions.Compiled);
    internal static string Short(string e) => TickArity.Replace(e, "<>").Replace("+", ".");

    // ---------- đọc một DLL ----------
    // extra: ảnh không phải của Unity (bản vá / kiểu mới): không ghi assembly của kiểu, bỏ qua hàm điều phối *_mk của bản vá
    static void Scan(byte[] image, Graph g, bool extra)
    {
        using var pe = new PEReader(new MemoryStream(image));
        if (!pe.HasMetadata) return;
        var md = pe.GetMetadataReader();
        string asmName = md.IsAssembly ? md.GetString(md.GetAssemblyDefinition().Name) : null;
        if (!string.IsNullOrEmpty(asmName)) g.AsmNames.Add(asmName);
        var p = new Provider(md, g);
        foreach (var th in md.TypeDefinitions)
        {
            var td = md.GetTypeDefinition(th);
            string tname = BurstScan.TypeName(md, th);
            if (!string.IsNullOrEmpty(tname)) g.DefinedTypes.Add(tname);
            if (!extra && asmName != null) g.AsmOf.TryAdd(tname, asmName);
            p.OwnerType = tname; p.OwnerMethod = null; p.Where = tname;
            if (td.BaseType.Kind == HandleKind.TypeSpecification) p.Spec((TypeSpecificationHandle)td.BaseType);
            foreach (var ih in td.GetInterfaceImplementations())
                if (md.GetInterfaceImplementation(ih).Interface is { Kind: HandleKind.TypeSpecification } ifs) p.Spec((TypeSpecificationHandle)ifs);
            foreach (var fh in td.GetFields()) md.GetFieldDefinition(fh).DecodeSignature(p, 0);
            foreach (var mh in td.GetMethods())
            {
                var m = md.GetMethodDefinition(mh);
                int ar = m.GetGenericParameters().Count;
                string mid = tname + "::" + md.GetString(m.Name) + "`" + ar;
                if (ar > 0 && ((m.Attributes & MethodAttributes.Virtual) != 0 || (m.Attributes & MethodAttributes.Abstract) != 0)) g.VirtualGeneric.Add(mid);
                p.OwnerMethod = mid; p.Where = tname + "::" + md.GetString(m.Name);
                m.DecodeSignature(p, 0);
                if (m.RelativeVirtualAddress == 0) continue;
                if (extra && asmName != null && asmName.StartsWith("LabCodeHotPatch_", StringComparison.Ordinal) && md.GetString(m.Name).EndsWith("_mk", StringComparison.Ordinal)) continue;
                var body = pe.GetMethodBody(m.RelativeVirtualAddress);
                if (!body.LocalSignature.IsNil) md.GetStandaloneSignature(body.LocalSignature).DecodeLocalSignature(p, 0);
                foreach (var er in body.ExceptionRegions)
                    if (er.Kind == ExceptionRegionKind.Catch && er.CatchType.Kind == HandleKind.TypeSpecification) p.Spec((TypeSpecificationHandle)er.CatchType);
                Il(md, body, p, g);
            }
        }
        // giá trị attribute: typeof(X) ghi dạng tên kiểu trong blob
        foreach (var ah in md.CustomAttributes)
        {
            var text = System.Text.Encoding.UTF8.GetString(md.GetBlobBytes(md.GetCustomAttribute(ah).Value));
            foreach (System.Text.RegularExpressions.Match mt in AttrType.Matches(text)) g.Attr.Add(mt.Value);
        }
    }

    // tên kiểu generic trong chuỗi attribute: "Ns.Box`1", "Ns.Outer+Inner`1", "Ns.Outer`1+Inner" (sau tên có thể là ", Assembly..." hay "[[...]]")
    static readonly System.Text.RegularExpressions.Regex AttrType = new(@"[A-Za-z_][\w.]*(?:\+[A-Za-z_]\w*)*`\d+(?:\+[\w`]+)*", System.Text.RegularExpressions.RegexOptions.Compiled);

    static int OperandLen(OperandType ot, byte[] il, int pos) => ot switch
    {
        OperandType.InlineNone => 0,
        OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar => 1,
        OperandType.InlineVar => 2,
        OperandType.InlineI8 or OperandType.InlineR => 8,
        OperandType.InlineSwitch => pos + 4 <= il.Length && BitConverter.ToInt32(il, pos) >= 0 ? 4 + 4 * BitConverter.ToInt32(il, pos) : -1,
        _ => 4,
    };

    static void Il(MetadataReader md, MethodBodyBlock body, Provider p, Graph g)
    {
        var il = body.GetILBytes();
        for (int i = 0; i < il.Length;)
        {
            int insOffset = i;
            short code = il[i++];
            if (code == 0xFE) { if (i >= il.Length) { g.BadIL ??= p.Where; return; } code = (short)(0xFE00 | il[i++]); }
            if (!OperandTypes.TryGetValue(code, out var ot)) { g.BadIL ??= p.Where; return; }
            int len = OperandLen(ot, il, i);
            if (len < 0 || i + len > il.Length) { g.BadIL ??= p.Where; return; }
            if (ot is OperandType.InlineType or OperandType.InlineTok or OperandType.InlineMethod or OperandType.InlineField)
            {
                var h = MetadataTokens.EntityHandle(BitConverter.ToInt32(il, i));
                Token(md, body, il, insOffset, code, h, p, g);
            }
            else if (ot == OperandType.InlineSig && MetadataTokens.EntityHandle(BitConverter.ToInt32(il, i)) is { Kind: HandleKind.StandaloneSignature } sh)
                md.GetStandaloneSignature((StandaloneSignatureHandle)sh).DecodeMethodSignature(p, 0);
            i += len;
        }
    }

    static void Token(MetadataReader md, MethodBodyBlock body, byte[] il, int insOffset, short code, EntityHandle h, Provider p, Graph g)
    {
        bool ldtoken = code == 0xD0;
        switch (h.Kind)
        {
            case HandleKind.TypeSpecification:
                p.Spec((TypeSpecificationHandle)h);
                break;
            case HandleKind.TypeDefinition or HandleKind.TypeReference when ldtoken:
            {
                // typeof(Box<>): token là kiểu mở (TypeDef / TypeRef), không phải TypeSpec
                string n = h.Kind == HandleKind.TypeDefinition ? BurstScan.TypeName(md, (TypeDefinitionHandle)h) : Provider.RefName(md, (TypeReferenceHandle)h);
                if (n.Contains('`')) g.LdtokenOpen.TryAdd(n, p.Where);
                break;
            }
            case HandleKind.MemberReference:
            {
                var r = md.GetMemberReference((MemberReferenceHandle)h);
                string name = md.GetString(r.Name);
                if (name == "MakeGenericMethod") g.MakeGeneric ??= p.Where;
                else if (name == "MakeGenericType")
                {
                    if (TryProveOpenTypeRefMakeGenericType(md, body, il, insOffset, code, (MemberReferenceHandle)h, out var recvType, out var recvAsm))
                        g.PendingMakeGenericType.Add((p.Where, recvType, recvAsm));
                    else
                        g.MakeGeneric ??= p.Where;
                }
                if (r.Parent.Kind == HandleKind.TypeSpecification) p.Spec((TypeSpecificationHandle)r.Parent);
                if (ldtoken && r.GetKind() == MemberReferenceKind.Method && MethodId(md, h, p) is string mid && !mid.EndsWith("`0", StringComparison.Ordinal))
                    g.LdtokenOpen.TryAdd(mid, p.Where);
                break;
            }
            case HandleKind.MethodSpecification:
            {
                var ms = md.GetMethodSpecification((MethodSpecificationHandle)h);
                string target = MethodId(md, ms.Method, p);
                var args = ms.DecodeSignature(p, 0);
                if (target != null) p.Add(target, args.ToArray());
                break;
            }
            case HandleKind.MethodDefinition when ldtoken:
            {
                var m = md.GetMethodDefinition((MethodDefinitionHandle)h);
                if (m.GetGenericParameters().Count > 0)
                    g.LdtokenOpen.TryAdd(BurstScan.TypeName(md, m.GetDeclaringType()) + "::" + md.GetString(m.Name) + "`" + m.GetGenericParameters().Count, p.Where);
                break;
            }
        }
    }

    // Chứng minh từ IL rằng một lời gọi MakeGenericType có đối tượng nhận chắc chắn là typeof(<kiểu mở từ assembly khác>):
    //   1. Lệnh ở callOffset phải là `callvirt System.Type::MakeGenericType(System.Type[])` (1 tham số, instance). Lấy delegate
    //      (`ldftn` / `ldvirtftn`) hay `MakeGenericMethod` không bao giờ đi qua đây.
    //   2. Cửa sổ lệnh `[startIdx .. callIdx]` thẳng tắp, không có đích nhảy của bất kỳ `br*` / `leave*` / `switch` hay biên vùng ngoại lệ
    //      (`try` / `catch` / `finally` / `filter`) rơi vào `(startOffset, callOffset]`: mọi luồng chạy tới `callOffset` buộc phải đi từ `startOffset`.
    //   3. Đầu cửa sổ là `ldtoken <TypeReference>` (tên có `` ` `` = kiểu generic mở, gốc ResolutionScope là AssemblyReference) rồi tới
    //      `call System.Type::GetTypeFromHandle(RuntimeTypeHandle)`. Sau khi quét hết mọi DLL game + extras, `UnsafeMakeGeneric()` đối chiếu
    //      tên assembly gốc và tên kiểu với `AsmNames` / `DefinedTypes`: chỉ bỏ qua khi kiểu mở KHÔNG thuộc bất kỳ assembly game / bản vá nào.
    //   4. Giữa `GetTypeFromHandle` và `callvirt MakeGenericType` chỉ cho phép dựng mảng đối số trên ngăn xếp tương đối bắt đầu bằng `[Receiver]`:
    //      `nop`, `ldc.i4*` (>= 0), `newarr System.Type`, `dup` (trên mảng), `ldloc*` / `ldarg*`, `ldtoken` + `call Type.GetTypeFromHandle`,
    //      `stelem.ref`; ngăn xếp không bao giờ tụt dưới 1 (`stack[0]` luôn giữ nguyên `Receiver`) và kết thúc đúng ở `[Receiver, Arr/Elem]`.
    // Vì sao an toàn (không làm sót bản đóng kiểu game):
    //   - Bản thân kiểu ngoài game (vd. `UnityEditor.ScriptableSingleton<>`, `List<>`) không tham chiếu assembly game nên mã của nó không thể
    //     tạo `GenBox<...>`; nếu một DLL ngoài trong project tham chiếu assembly trên đường đi thì kiểm tra `AsmRefs(ext)` ở `Find` đã chặn riêng.
    //   - Đối số kiểu truyền vào `MakeGenericType`: nếu viết trực tiếp bản đóng kiểu game (`typeof(GenBox<int>)`) thì `ldtoken` mang `TypeSpec`,
    //     vẫn được `Token(...)` ghi nhận vào `Occs`; nếu tạo động bằng một `MakeGenericType` khác trên chính `GenBox<>` (hoặc bên nhận lấy từ
    //     biến / tham số / trường / hàm) thì lời gọi kia KHÔNG qua được chứng minh này nên toàn lần vá vẫn rơi về biên dịch đủ.
    enum StackVal : byte { Receiver, Int, Arr, Tok, Elem }

    static bool TryProveOpenTypeRefMakeGenericType(MetadataReader md, MethodBodyBlock body, byte[] il, int callOffset, short callCode,
        MemberReferenceHandle callHandle, out string recvType, out string recvAsm)
    {
        recvType = null;
        recvAsm = null;
        if (callCode != 0x6F || !IsSystemTypeMethod(md, callHandle, "MakeGenericType", isInstance: true, paramCount: 1))
            return false;

        var insns = new List<(int Offset, short Code, OperandType OpType, int OperandPos, int NextOffset)>();
        int callIdx = -1;
        for (int i = 0; i < il.Length;)
        {
            int off = i;
            short c = il[i++];
            if (c == 0xFE) { if (i >= il.Length) return false; c = (short)(0xFE00 | il[i++]); }
            if (!OperandTypes.TryGetValue(c, out var ot)) return false;
            int len = OperandLen(ot, il, i);
            if (len < 0 || i + len > il.Length) return false;
            int next = i + len;
            if (off == callOffset) callIdx = insns.Count;
            insns.Add((off, c, ot, i, next));
            i = next;
        }
        if (callIdx < 2) return false;

        var targets = new HashSet<int>();
        foreach (var ins in insns)
        {
            if (ins.OpType == OperandType.ShortInlineBrTarget)
                targets.Add(ins.NextOffset + (sbyte)il[ins.OperandPos]);
            else if (ins.OpType == OperandType.InlineBrTarget)
                targets.Add(ins.NextOffset + BitConverter.ToInt32(il, ins.OperandPos));
            else if (ins.OpType == OperandType.InlineSwitch)
            {
                int n = BitConverter.ToInt32(il, ins.OperandPos);
                for (int k = 0; k < n; k++)
                    targets.Add(ins.NextOffset + BitConverter.ToInt32(il, ins.OperandPos + 4 + 4 * k));
            }
        }
        foreach (var er in body.ExceptionRegions)
        {
            targets.Add(er.TryOffset);
            targets.Add(er.TryOffset + er.TryLength);
            targets.Add(er.HandlerOffset);
            targets.Add(er.HandlerOffset + er.HandlerLength);
            if (er.Kind == ExceptionRegionKind.Filter) targets.Add(er.FilterOffset);
        }

        if (targets.Contains(callOffset)) return false;
        var stack = new List<StackVal>(8);
        int minStart = Math.Max(0, callIdx - 128);
        for (int s = callIdx - 2; s >= minStart; s--)
        {
            if (targets.Contains(insns[s + 1].Offset)) break; // có nhãn nhảy vào giữa (s, callIdx]: lùi nữa vẫn dính nhãn này
            if (insns[s].Code != 0xD0) continue;
            var tok = MetadataTokens.EntityHandle(BitConverter.ToInt32(il, insns[s].OperandPos));
            if (!IsOpenTypeRef(md, tok, out var candType, out var candAsm)) continue;

            int k = s + 1;
            while (k < callIdx && insns[k].Code == 0x00) k++; // nop
            if (k >= callIdx || insns[k].Code != 0x28) continue;
            var gth = MetadataTokens.EntityHandle(BitConverter.ToInt32(il, insns[k].OperandPos));
            if (gth.Kind != HandleKind.MemberReference || !IsSystemTypeMethod(md, (MemberReferenceHandle)gth, "GetTypeFromHandle", isInstance: false, paramCount: 1))
                continue;

            stack.Clear();
            stack.Add(StackVal.Receiver);
            bool ok = true;
            for (k++; k < callIdx && ok; k++)
            {
                var ins = insns[k];
                switch (ins.Code)
                {
                    case 0x00: // nop
                        break;
                    case >= 0x16 and <= 0x1E: // ldc.i4.0 .. ldc.i4.8
                        stack.Add(StackVal.Int);
                        break;
                    case 0x1F when (sbyte)il[ins.OperandPos] >= 0: // ldc.i4.s (>= 0)
                        stack.Add(StackVal.Int);
                        break;
                    case 0x20 when BitConverter.ToInt32(il, ins.OperandPos) >= 0: // ldc.i4 (>= 0)
                        stack.Add(StackVal.Int);
                        break;
                    case 0x8D: // newarr System.Type
                    {
                        var arrElem = MetadataTokens.EntityHandle(BitConverter.ToInt32(il, ins.OperandPos));
                        if (stack.Count < 2 || stack[^1] != StackVal.Int || !IsSystemTypeRef(md, arrElem)) { ok = false; break; }
                        stack[^1] = StackVal.Arr;
                        break;
                    }
                    case 0x25: // dup (chỉ trên mảng đối số Type[])
                        if (stack.Count < 2 || stack[^1] != StackVal.Arr) { ok = false; break; }
                        stack.Add(StackVal.Arr);
                        break;
                    case 0x02 or 0x03 or 0x04 or 0x05 or 0x0E or unchecked((short)0xFE09)  // ldarg.0..3, ldarg.s, ldarg
                      or 0x06 or 0x07 or 0x08 or 0x09 or 0x11 or unchecked((short)0xFE0C): // ldloc.0..3, ldloc.s, ldloc
                        stack.Add(StackVal.Elem);
                        break;
                    case 0xD0: // ldtoken (đối số typeof(...) trong mảng; bản đóng kiểu game đã được Token(...) ghi qua TypeSpec)
                    {
                        var argTok = MetadataTokens.EntityHandle(BitConverter.ToInt32(il, ins.OperandPos));
                        if (argTok.Kind is not (HandleKind.TypeReference or HandleKind.TypeDefinition or HandleKind.TypeSpecification)) { ok = false; break; }
                        stack.Add(StackVal.Tok);
                        break;
                    }
                    case 0x28: // call System.Type::GetTypeFromHandle cho đối số typeof(...)
                    {
                        var callTok = MetadataTokens.EntityHandle(BitConverter.ToInt32(il, ins.OperandPos));
                        if (stack.Count < 2 || stack[^1] != StackVal.Tok || callTok.Kind != HandleKind.MemberReference
                            || !IsSystemTypeMethod(md, (MemberReferenceHandle)callTok, "GetTypeFromHandle", isInstance: false, paramCount: 1))
                        { ok = false; break; }
                        stack[^1] = StackVal.Elem;
                        break;
                    }
                    case 0xA2: // stelem.ref
                        if (stack.Count < 4 || stack[^3] != StackVal.Arr || stack[^2] != StackVal.Int || stack[^1] != StackVal.Elem) { ok = false; break; }
                        stack.RemoveRange(stack.Count - 3, 3);
                        break;
                    default:
                        ok = false;
                        break;
                }
                if (stack.Count < 1 || stack[0] != StackVal.Receiver || stack.Count > 16) ok = false;
            }
            if (ok && stack.Count == 2 && stack[0] == StackVal.Receiver && stack[1] is StackVal.Arr or StackVal.Elem)
            {
                recvType = candType;
                recvAsm = candAsm;
                return true;
            }
        }
        return false;
    }

    static bool IsSystemTypeRef(MetadataReader md, EntityHandle h) =>
        h.Kind == HandleKind.TypeReference && Provider.RefName(md, (TypeReferenceHandle)h) == "System.Type";

    static bool IsSystemTypeMethod(MetadataReader md, MemberReferenceHandle h, string methodName, bool isInstance, int paramCount)
    {
        var mr = md.GetMemberReference(h);
        if (mr.GetKind() != MemberReferenceKind.Method || md.GetString(mr.Name) != methodName || !IsSystemTypeRef(md, mr.Parent))
            return false;
        var sig = md.GetBlobReader(mr.Signature);
        var header = sig.ReadSignatureHeader();
        if (header.Kind != SignatureKind.Method || header.IsGeneric || header.IsInstance != isInstance)
            return false;
        return sig.ReadCompressedInteger() == paramCount;
    }

    static bool IsOpenTypeRef(MetadataReader md, EntityHandle h, out string typeName, out string asmName)
    {
        typeName = null;
        asmName = null;
        if (h.Kind != HandleKind.TypeReference) return false;
        var trh = (TypeReferenceHandle)h;
        var name = Provider.RefName(md, trh);
        if (!name.Contains('`')) return false;
        var scope = md.GetTypeReference(trh).ResolutionScope;
        while (scope.Kind == HandleKind.TypeReference)
            scope = md.GetTypeReference((TypeReferenceHandle)scope).ResolutionScope;
        if (scope.Kind != HandleKind.AssemblyReference) return false;
        var asm = md.GetString(md.GetAssemblyReference((AssemblyReferenceHandle)scope).Name);
        if (string.IsNullOrEmpty(asm)) return false;
        typeName = name;
        asmName = asm;
        return true;
    }

    // khóa hàm generic: Ns.Type::Tên`số tham số kiểu (gộp overload: thừa một chút, chỉ làm tập bản đóng rộng hơn)
    static string MethodId(MetadataReader md, EntityHandle h, Provider p)
    {
        switch (h.Kind)
        {
            case HandleKind.MethodDefinition:
            {
                var m = md.GetMethodDefinition((MethodDefinitionHandle)h);
                return BurstScan.TypeName(md, m.GetDeclaringType()) + "::" + md.GetString(m.Name) + "`" + m.GetGenericParameters().Count;
            }
            case HandleKind.MemberReference:
            {
                var r = md.GetMemberReference((MemberReferenceHandle)h);
                string type = r.Parent.Kind switch
                {
                    HandleKind.TypeDefinition => BurstScan.TypeName(md, (TypeDefinitionHandle)r.Parent),
                    HandleKind.TypeReference => Provider.RefName(md, (TypeReferenceHandle)r.Parent),
                    HandleKind.TypeSpecification => p.Spec((TypeSpecificationHandle)r.Parent).Name,
                    _ => null,
                };
                if (type == null) return null;
                var sig = md.GetBlobReader(r.Signature);
                var header = sig.ReadSignatureHeader();
                int ar = header.IsGeneric ? sig.ReadCompressedInteger() : 0;
                return type + "::" + md.GetString(r.Name) + "`" + ar;
            }
        }
        return null;
    }

    // đọc chữ ký thành Arg, ghi lại mọi bản (đóng / mở) của kiểu generic gặp trên đường
    sealed class Provider : ISignatureTypeProvider<Arg, int>
    {
        readonly MetadataReader md;
        readonly Graph g;
        public string OwnerType, OwnerMethod, Where;
        public Provider(MetadataReader md, Graph g) { this.md = md; this.g = g; }

        public Arg Spec(TypeSpecificationHandle h) => md.GetTypeSpecification(h).DecodeSignature(this, 0);

        public void Add(string entity, Arg[] args)
        {
            if (!g.Occs.TryGetValue(entity, out var l)) g.Occs[entity] = l = new();
            l.Add(new Occ(args, OwnerType, OwnerMethod, Where));
        }

        public static string RefName(MetadataReader md, TypeReferenceHandle h)
        {
            var tr = md.GetTypeReference(h);
            if (tr.ResolutionScope.Kind == HandleKind.TypeReference) return RefName(md, (TypeReferenceHandle)tr.ResolutionScope) + "+" + md.GetString(tr.Name);
            string ns = md.GetString(tr.Namespace);
            return ns.Length > 0 ? ns + "." + md.GetString(tr.Name) : md.GetString(tr.Name);
        }

        public Arg GetPrimitiveType(PrimitiveTypeCode c) => c switch
        {
            PrimitiveTypeCode.String or PrimitiveTypeCode.Object => new Arg('N', "System." + c, false),
            PrimitiveTypeCode.TypedReference => new Arg('X'),
            _ => new Arg('N', "System." + c, true),
        };
        public Arg GetTypeFromDefinition(MetadataReader r, TypeDefinitionHandle h, byte kind) =>
            new('N', BurstScan.TypeName(r, h), kind == (byte)SignatureTypeKind.ValueType);
        public Arg GetTypeFromReference(MetadataReader r, TypeReferenceHandle h, byte kind) =>
            new('N', RefName(r, h), kind == (byte)SignatureTypeKind.ValueType);
        public Arg GetTypeFromSpecification(MetadataReader r, int ctx, TypeSpecificationHandle h, byte kind) => r.GetTypeSpecification(h).DecodeSignature(this, ctx);
        public Arg GetGenericInstantiation(Arg generic, ImmutableArray<Arg> args)
        {
            Add(generic.Name, args.ToArray());
            return new Arg(generic.Value ? 'S' : 'R', generic.Name);
        }
        public Arg GetGenericTypeParameter(int ctx, int index) => new('V', I: index);
        public Arg GetGenericMethodParameter(int ctx, int index) => new('M', I: index);
        public Arg GetSZArrayType(Arg e) => new('R');
        public Arg GetArrayType(Arg e, ArrayShape s) => new('R');
        public Arg GetByReferenceType(Arg e) => e;
        public Arg GetPointerType(Arg e) => new('X');
        public Arg GetPinnedType(Arg e) => e;
        public Arg GetModifiedType(Arg mod, Arg unmod, bool req) => unmod;
        public Arg GetFunctionPointerType(MethodSignature<Arg> s) => new('X');
    }

    static readonly Dictionary<short, OperandType> OperandTypes = typeof(OpCodes)
        .GetFields(BindingFlags.Public | BindingFlags.Static)
        .Select(f => (OpCode)f.GetValue(null))
        .GroupBy(o => o.Value).ToDictionary(g => g.Key, g => g.First().OperandType);
}
