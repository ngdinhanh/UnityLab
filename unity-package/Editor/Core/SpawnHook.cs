// Bắt object vừa sinh lúc Play (Object.Instantiate mọi dạng, GameObject.AddComponent) NGAY khi hàm trả về, cho Unity message thêm bằng vá
// nóng (NewMessages.cs): Unity gọi Awake / OnEnable trong lúc Instantiate, nên chờ tới khung hình sau thì code ngay sau lời gọi đã thấy object
// chưa "Awake" (chạy khác biên dịch đủ). Hot Reload chờ tới cuối khung hình.
// Mọi dạng Instantiate / AddComponent của Unity 6 đi qua vài hàm nội bộ IL ngắn (Object.Internal_CloneSingle*, Internal_InstantiateSingle*,
// GameObject.Internal_AddComponentWithType) gọi thẳng native. Chép nguyên IL của mỗi hàm sang một hàm static trong assembly động, rồi vá hàm
// gốc thành hàm móc: gọi bản chép (= hàm gốc), báo object vừa sinh, trả kết quả. Chỉ cài lúc Play khi có message mới, gỡ khi thoát Play.
// Không cài được (bản Unity khác, IL có khối try...) thì thôi: NewMessages vẫn nhận object ở bước khung hình kế tiếp như trước.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace UnityLab
{
    [InitializeOnLoad]
    public static class SpawnHook
    {
        static SpawnHook()
        {
            AssemblyReloadEvents.beforeAssemblyReload += () => { Uninstall(); users.Clear(); };
        }
        public static Action<Object> Born;              // NewMessages gắn
        public static Action<Object, Object> Cloned;    // HotInspector gắn: (bản gốc, bản sao) của Instantiate: chép field mới của bản vá
        static readonly HashSet<string> users = new HashSet<string>(); // ai cần móc (message mới, field mới): gỡ khi không còn ai
        static readonly List<MethodBase> hooked = new List<MethodBase>();
        static readonly Dictionary<MethodBase, MethodInfo> made = new Dictionary<MethodBase, MethodInfo>(); // hàm gốc -> hàm móc (dựng một lần mỗi domain)
        static ModuleBuilder module;
        static int count;
        public static string Error;                     // lần cài gần nhất lỗi gì (null: không lỗi)

        // gọi từ hàm móc trong assembly động
        public static void NotifyClone(Object original, Object clone)
        {
            if (Cloned == null || ReferenceEquals(clone, null) || ReferenceEquals(original, null)) return;
            try { Cloned(original, clone); } catch (Exception e) { Debug.LogException(e); }
        }

        public static void Notify(Object o)
        {
            if (Born == null || ReferenceEquals(o, null)) return;
            try { Born(o); } catch (Exception e) { Debug.LogException(e); }
        }

        public static bool Installed => hooked.Count > 0;

        public static void Install(string who)
        {
            bool added = users.Add(who);
            if (hooked.Count > 0) return;
            Error = null;
            if (!HotPatch.IsSupported(out var why))
            {
                Error = why;
                if (added) users.Remove(who);
                return;
            }
            if (!HotPatch.Visibility.Ready)
            {
                Error = "Mono Visibility not ready: " + HotPatch.Visibility.Error;
                if (added) users.Remove(who);
                return;
            }
            try
            {
                var targets = typeof(Object).GetMethods(BindingFlags.Static | BindingFlags.NonPublic)
                    .Where(m => (m.Name.StartsWith("Internal_CloneSingle", StringComparison.Ordinal) || m.Name.StartsWith("Internal_InstantiateSingle", StringComparison.Ordinal))
                                && !m.Name.EndsWith("_Injected", StringComparison.Ordinal) && typeof(Object).IsAssignableFrom(m.ReturnType))
                    .Cast<MethodBase>().ToList();
                var add = typeof(GameObject).GetMethod("Internal_AddComponentWithType", BindingFlags.Instance | BindingFlags.NonPublic);
                if (add != null) targets.Add(add);
                if (targets.Count == 0)
                {
                    Error = "no Instantiate / AddComponent internals found";
                    if (added) users.Remove(who);
                    return;
                }
                // dựng hết trước, vá sau: lỗi ở hàm nào thì không vá gì (cài nửa vời thì object sinh theo đường chưa móc vẫn nhận muộn, khó đoán)
                var hooks = targets.Select(t => (t, made.TryGetValue(t, out var h) ? h : made[t] = MakeHook(t))).ToList();
                foreach (var (t, h) in hooks)
                {
                    HotPatch.ActiveBackend.Redirect(t, h, false);
                    hooked.Add(t);
                }
            }
            catch (Exception e)
            {
                Error = e.Message;
                if (added) users.Remove(who);
                Uninstall();
            }
        }

        public static void Uninstall(string who)
        {
            users.Remove(who);
            if (users.Count > 0) return;
            Uninstall();
        }

        static void Uninstall()
        {
            foreach (var t in hooked)
                try { HotPatch.ActiveBackend.Restore(t); } catch (Exception ex) { LabDebug.Swallow("SpawnHook.Uninstall", ex); }
            hooked.Clear();
        }

        // hàm móc static cùng cách truyền tham số với hàm gốc (hàm instance: this là tham số đầu): gọi bản chép IL, báo kết quả
        static MethodInfo MakeHook(MethodBase target)
        {
            var ret = ((MethodInfo)target).ReturnType;
            var ps = target.GetParameters().Select(p => p.ParameterType).ToList();
            if (!target.IsStatic) ps.Insert(0, target.DeclaringType);
            lock (hooked)
            {
                if (module == null)
                    module = AssemblyBuilder.DefineDynamicAssembly(new AssemblyName("UnityLabSpawnHook"), AssemblyBuilderAccess.Run).DefineDynamicModule("UnityLabSpawnHook");
                var tb = module.DefineType("H" + (++count), TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed);
                var copy = tb.DefineMethod("Copy", MethodAttributes.Public | MethodAttributes.Static, ret, ps.ToArray());
                CopyIl(target, copy.GetILGenerator());
                var hook = tb.DefineMethod("Hook", MethodAttributes.Public | MethodAttributes.Static, ret, ps.ToArray());
                var il = hook.GetILGenerator();
                for (short i = 0; i < ps.Count; i++) il.Emit(OpCodes.Ldarg, i);
                il.Emit(OpCodes.Call, copy);
                // Instantiate (tham số đầu là bản gốc): chép field mới sang bản sao TRƯỚC khi Notify chạy Awake / OnEnable mới
                if (target.IsStatic && ps.Count > 0 && typeof(Object).IsAssignableFrom(ps[0]) && typeof(Object).IsAssignableFrom(ret))
                {
                    var res = il.DeclareLocal(ret);
                    il.Emit(OpCodes.Stloc, res);
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldloc, res);
                    il.Emit(OpCodes.Call, typeof(SpawnHook).GetMethod(nameof(NotifyClone)));
                    il.Emit(OpCodes.Ldloc, res);
                }
                il.Emit(OpCodes.Dup);
                il.Emit(OpCodes.Call, typeof(SpawnHook).GetMethod(nameof(Notify)));
                il.Emit(OpCodes.Ret);
                var t = tb.CreateType();
                var c = t.GetMethod("Copy");
                var h = t.GetMethod("Hook");
                // gọi hàm nội bộ / native của UnityEngine: bỏ kiểm tra quyền truy cập như hàm của bản vá
                HotPatch.ActiveBackend.SkipVisibility(c);
                HotPatch.ActiveBackend.SkipVisibility(h);
                return h;
            }
        }

        // ---------- chép IL ----------
        static Dictionary<short, OpCode> opcodes;

        internal static void CopyIl(MethodBase src, ILGenerator il)
        {
            if (opcodes == null)
            {
                opcodes = new Dictionary<short, OpCode>();
                foreach (var f in typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static))
                    if (f.GetValue(null) is OpCode op) opcodes[op.Value] = op;
            }
            var body = src.GetMethodBody() ?? throw new NotSupportedException(src.Name + " has no IL body");
            if (body.ExceptionHandlingClauses.Count > 0) throw new NotSupportedException(src.Name + " has exception handlers");
            foreach (var lv in body.LocalVariables) il.DeclareLocal(lv.LocalType, lv.IsPinned);
            var code = body.GetILAsByteArray();
            var typeArgs = src.DeclaringType.IsGenericType ? src.DeclaringType.GetGenericArguments() : null;
            var methodArgs = src.IsGenericMethod ? src.GetGenericArguments() : null;
            var mod = src.Module;
            // lượt 1: giải mã, lấy đích nhảy
            var list = new List<(int at, OpCode op, object operand)>();
            var targets = new HashSet<int>();
            for (int pos = 0; pos < code.Length;)
            {
                int at = pos;
                short v = code[pos++];
                if (v == 0xFE) v = (short)(0xFE00 | code[pos++]);
                if (!opcodes.TryGetValue(v, out var op)) throw new NotSupportedException($"unknown opcode {v:X} in {src.Name}");
                object operand = null;
                switch (op.OperandType)
                {
                    case OperandType.InlineNone: break;
                    case OperandType.ShortInlineBrTarget: operand = pos + 1 + (sbyte)code[pos]; pos += 1; targets.Add((int)operand); break;
                    case OperandType.InlineBrTarget: operand = pos + 4 + BitConverter.ToInt32(code, pos); pos += 4; targets.Add((int)operand); break;
                    case OperandType.ShortInlineI: operand = op == OpCodes.Ldc_I4_S ? (object)(sbyte)code[pos] : code[pos]; pos += 1; break;
                    case OperandType.ShortInlineVar: operand = code[pos]; pos += 1; break;
                    case OperandType.InlineVar: operand = BitConverter.ToInt16(code, pos); pos += 2; break;
                    case OperandType.InlineI: operand = BitConverter.ToInt32(code, pos); pos += 4; break;
                    case OperandType.InlineI8: operand = BitConverter.ToInt64(code, pos); pos += 8; break;
                    case OperandType.ShortInlineR: operand = BitConverter.ToSingle(code, pos); pos += 4; break;
                    case OperandType.InlineR: operand = BitConverter.ToDouble(code, pos); pos += 8; break;
                    case OperandType.InlineString: operand = mod.ResolveString(BitConverter.ToInt32(code, pos)); pos += 4; break;
                    case OperandType.InlineMethod: operand = mod.ResolveMethod(BitConverter.ToInt32(code, pos), typeArgs, methodArgs); pos += 4; break;
                    case OperandType.InlineField: operand = mod.ResolveField(BitConverter.ToInt32(code, pos), typeArgs, methodArgs); pos += 4; break;
                    case OperandType.InlineType: operand = mod.ResolveType(BitConverter.ToInt32(code, pos), typeArgs, methodArgs); pos += 4; break;
                    case OperandType.InlineTok: operand = mod.ResolveMember(BitConverter.ToInt32(code, pos), typeArgs, methodArgs); pos += 4; break;
                    case OperandType.InlineSwitch:
                    {
                        int n = BitConverter.ToInt32(code, pos);
                        pos += 4;
                        int baseAt = pos + 4 * n;
                        var arr = new int[n];
                        for (int k = 0; k < n; k++) { arr[k] = baseAt + BitConverter.ToInt32(code, pos); pos += 4; targets.Add(arr[k]); }
                        operand = arr;
                        break;
                    }
                    default: throw new NotSupportedException($"operand {op.OperandType} in {src.Name}");
                }
                list.Add((at, op, operand));
            }
            // lượt 2: phát lại; nhảy ngắn đổi sang dạng dài (độ dài lệnh có thể khác bản gốc)
            var labels = targets.ToDictionary(t => t, t => il.DefineLabel());
            foreach (var (at, op, operand) in list)
            {
                if (labels.TryGetValue(at, out var here)) il.MarkLabel(here);
                switch (operand)
                {
                    case null: il.Emit(op); break;
                    case int target when op.OperandType == OperandType.ShortInlineBrTarget || op.OperandType == OperandType.InlineBrTarget:
                        il.Emit(LongForm(op), labels[target]);
                        break;
                    case int[] sw: il.Emit(op, sw.Select(x => labels[x]).ToArray()); break;
                    case sbyte sb: il.Emit(op, sb); break;
                    case byte b: il.Emit(op, b); break;
                    case short s: il.Emit(op, s); break;
                    case int i: il.Emit(op, i); break;
                    case long l: il.Emit(op, l); break;
                    case float f: il.Emit(op, f); break;
                    case double d: il.Emit(op, d); break;
                    case string str: il.Emit(op, str); break;
                    case ConstructorInfo ci: il.Emit(op, ci); break;
                    case MethodInfo mi: il.Emit(op, mi); break;
                    case FieldInfo fi: il.Emit(op, fi); break;
                    case Type ty: il.Emit(op, ty); break;
                    default: throw new NotSupportedException($"operand {operand.GetType()} in {src.Name}");
                }
            }
        }

        static OpCode LongForm(OpCode op)
        {
            if (op.OperandType != OperandType.ShortInlineBrTarget) return op;
            if (op == OpCodes.Br_S) return OpCodes.Br;
            if (op == OpCodes.Brfalse_S) return OpCodes.Brfalse;
            if (op == OpCodes.Brtrue_S) return OpCodes.Brtrue;
            if (op == OpCodes.Beq_S) return OpCodes.Beq;
            if (op == OpCodes.Bge_S) return OpCodes.Bge;
            if (op == OpCodes.Bgt_S) return OpCodes.Bgt;
            if (op == OpCodes.Ble_S) return OpCodes.Ble;
            if (op == OpCodes.Blt_S) return OpCodes.Blt;
            if (op == OpCodes.Bne_Un_S) return OpCodes.Bne_Un;
            if (op == OpCodes.Bge_Un_S) return OpCodes.Bge_Un;
            if (op == OpCodes.Bgt_Un_S) return OpCodes.Bgt_Un;
            if (op == OpCodes.Ble_Un_S) return OpCodes.Ble_Un;
            if (op == OpCodes.Blt_Un_S) return OpCodes.Blt_Un;
            if (op == OpCodes.Leave_S) return OpCodes.Leave;
            return op;
        }
    }
}
