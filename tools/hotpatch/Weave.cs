// IL weaver / ILPostProcessor (Netcode for GameObjects, Mirror, Burst, Collections, Entities...) viết lại IL của DLL SAU khi Roslyn biên
// dịch: chuyển thân hàm sang hàm khác, thay ghi field bằng setter đồng bộ, đổi lời gọi thành con trỏ hàm Burst... Bản vá biên dịch lại từ
// C# nên mất phần đó mà vẫn chạy được -> chạy sai mà không báo (Hot Reload for Unity lỗi #282). So IL của hàm gốc trong DLL với mã nguồn
// cũ của chính nó: IL gọi / đọc / ghi thành viên mà mã nguồn không nhắc tới (tên trình biên dịch C# không bao giờ sinh: có '$' ngoài <...>,
// bắt đầu "__", hay tên thành viên cùng assembly không xuất hiện trong mã nguồn hàm) -> hàm đã bị dệt: biên dịch đủ.
using System.Reflection.Emit;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Text.RegularExpressions;

namespace HotPatch;

sealed partial class Patcher
{
    string weaveKey;
    PEReader weavePe;
    MetadataReader weaveMd;

    // tên thành viên mà C# gọi ngầm (không viết ra trong mã nguồn): foreach, await, using, khởi tạo collection, deconstruct, delegate,
    // nối chuỗi, record / tuple
    static readonly HashSet<string> Implicit = new()
    {
        "GetEnumerator", "MoveNext", "Current", "Dispose", "Reset", "Add", "Deconstruct", "GetAwaiter", "GetResult", "IsCompleted", "OnCompleted",
        "UnsafeOnCompleted", "Invoke", "BeginInvoke", "EndInvoke", "Equals", "GetHashCode", "ToString", "Finalize", "Combine", "Remove", "Concat",
        "Format", "Item", "Length", "Count", "Slice", "GetPinnableReference", "Value", "HasValue", "GetValueOrDefault", "EqualityContract", "PrintMembers",
    };
    static readonly Regex Ident = new(@"[A-Za-z_][A-Za-z0-9_]*", RegexOptions.Compiled);
    static readonly (OpCode[] one, OpCode[] two) OpTables = BuildOpTables();

    static (OpCode[], OpCode[]) BuildOpTables()
    {
        var one = new OpCode[0x100];
        var two = new OpCode[0x100];
        foreach (var f in typeof(OpCodes).GetFields(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static))
            if (f.GetValue(null) is OpCode op)
            {
                if (op.Size == 1) one[op.Value & 0xFF] = op;
                else two[op.Value & 0xFF] = op;
            }
        return (one, two);
    }

    internal (PEReader pe, MetadataReader md) OpenAsmPe(AsmInfo asm)
    {
        if (weaveKey != asm.Output + "@" + asm.Stamp)
        {
            weavePe?.Dispose();
            weavePe = new PEReader(new MemoryStream(Shared.ReadAllBytes(asm.Output)));
            weaveMd = weavePe.GetMetadataReader();
            weaveKey = asm.Output + "@" + asm.Stamp;
        }
        return (weavePe, weaveMd);
    }

    // -> lý do hàm gốc (token) đã bị dệt, null nếu sạch. source: mã nguồn cũ của hàm (cả khởi tạo field với constructor)
    string Woven(AsmInfo asm, int token, string source)
    {
        if (source == null || !File.Exists(asm.Output)) return null;
        var (pe, md) = OpenAsmPe(asm);
        var handle = (MethodDefinitionHandle)MetadataTokens.EntityHandle(token);
        var def = md.GetMethodDefinition(handle);
        if (def.RelativeVirtualAddress == 0) return null;
        var il = pe.GetMethodBody(def.RelativeVirtualAddress).GetILBytes();
        if (il == null) return null;
        var words = Ident.Matches(source).Select(m => m.Value).ToHashSet();
        var (oneByte, twoByte) = OpTables;
        for (int pos = 0; pos < il.Length;)
        {
            OpCode op;
            if (il[pos] == 0xFE)
            {
                if (++pos >= il.Length) break;
                op = twoByte[il[pos] & 0xFF];
            }
            else op = oneByte[il[pos]];
            pos++;
            int size = op.OperandType switch
            {
                OperandType.InlineNone => 0,
                OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar => 1,
                OperandType.InlineVar => 2,
                OperandType.InlineI8 or OperandType.InlineR => 8,
                OperandType.InlineSwitch => pos + 4 <= il.Length && BitConverter.ToInt32(il, pos) is int cnt && cnt >= 0 ? 4 + 4 * cnt : -1,
                _ => 4,
            };
            if (size < 0 || pos + size > il.Length) break;
            if (op.OperandType is OperandType.InlineMethod or OperandType.InlineField or OperandType.InlineType or OperandType.InlineTok)
            {
                var h = MetadataTokens.EntityHandle(BitConverter.ToInt32(il, pos));
                if (Foreign(md, h, words) is string name)
                    return $"Unity post-processed it after compiling (an IL weaver / ILPostProcessor such as Netcode, Mirror or Burst made it use {name}, which is not in its source): a hot patch compiled from C# would lose that";
            }
            pos += size;
        }
        return null;
    }

    // thành viên / kiểu IL tham chiếu tới mà mã nguồn không có -> tên để báo; null: bình thường
    static string Foreign(MetadataReader md, EntityHandle h, HashSet<string> words)
    {
        string type = null, name = null;
        bool local = false;
        switch (h.Kind)
        {
            case HandleKind.MethodDefinition:
            {
                var m = md.GetMethodDefinition((MethodDefinitionHandle)h);
                name = md.GetString(m.Name); type = TypeOf(md, m.GetDeclaringType()); local = true;
                break;
            }
            case HandleKind.FieldDefinition:
            {
                var f = md.GetFieldDefinition((FieldDefinitionHandle)h);
                name = md.GetString(f.Name); type = TypeOf(md, f.GetDeclaringType()); local = true;
                break;
            }
            case HandleKind.TypeDefinition:
                type = TypeOf(md, (TypeDefinitionHandle)h);
                break;
            case HandleKind.MemberReference:
            {
                var r = md.GetMemberReference((MemberReferenceHandle)h);
                name = md.GetString(r.Name);
                if (r.Parent.Kind == HandleKind.TypeDefinition) { type = TypeOf(md, (TypeDefinitionHandle)r.Parent); local = true; }
                break;
            }
            case HandleKind.MethodSpecification:
                return Foreign(md, md.GetMethodSpecification((MethodSpecificationHandle)h).Method, words);
            default:
                return null;
        }
        // kiểu do weaver sinh: '$' ngoài phần <...> của trình biên dịch (Burst: X$BurstDirectCall, $BurstManaged)
        if (type != null && type.Replace("<", "\u0001").Split('\u0001')[0].Contains('$')) return type + (name != null ? "::" + name : "");
        if (name != null && name.Contains('$') && !name.Contains('<')) return (type != null ? type + "::" : "") + name; // Burst: M$BurstManaged
        if (type != null && type.Contains('<')) return null; // kiểu trình biên dịch sinh (<>c, <PrivateImplementationDetails>...)
        if (name == null || name.Contains('<')) return null;
        // thành viên "__..." (Netcode: __beginSendServerRpc, __rpc_exec_stage...) mà mã nguồn không viết
        if (name.StartsWith("__") && !words.Contains(name)) return (type != null ? type + "::" : "") + name;
        if (!local) return null;
        // thành viên cùng assembly: tên (bỏ get_ / set_ / add_ / remove_) phải xuất hiện trong mã nguồn của hàm
        string bare = name;
        foreach (var p in new[] { "get_", "set_", "add_", "remove_" })
            if (bare.StartsWith(p, StringComparison.Ordinal)) { bare = bare[p.Length..]; break; }
        if (bare is ".ctor" or ".cctor" || bare.StartsWith("op_", StringComparison.Ordinal) || Implicit.Contains(bare) || bare.Contains('.')) return null;
        if (words.Contains(bare)) return null;
        return (type != null ? type + "::" : "") + name;
    }

    static string TypeOf(MetadataReader md, TypeDefinitionHandle th)
    {
        if (th.IsNil) return null;
        var t = md.GetTypeDefinition(th);
        string n = md.GetString(t.Name);
        var outer = t.GetDeclaringType();
        if (!outer.IsNil) return TypeOf(md, outer) + "+" + n;
        string ns = md.GetString(t.Namespace);
        return ns.Length > 0 ? ns + "." + n : n;
    }
}
