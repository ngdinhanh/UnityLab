// Biến bắt giữ của lambda GỐC (tools/hotpatch Lambdas.cs). Delegate đăng ký từ trước khi vá trỏ vào hàm lambda trong DLL với closure cũ
// (<>c__DisplayClassN_M: mỗi biến bắt giữ là một field cùng tên, this là <>4__this, biến của phạm vi ngoài nằm ở closure ngoài qua field
// CS$<>8__locals*). Hàm thay thế (static, nhận closure làm tham số đầu) đọc / ghi đúng field đó qua ref: biến dùng chung với hàm chứa và các
// lambda khác vẫn là một. Mỗi chỗ dùng nhớ sẵn hàm đọc (dựng một lần cho kiểu closure đó). DynamicMethod của Mono không cho trả ref ("Return
// type can't be a byref type"), nên hàm đọc là hàm static của một kiểu trong assembly động (TypeBuilder), bật bit skip_visibility trước
// khi JIT để đọc field private của closure (như hàm của bản vá, HotPatch.Visibility).
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;

namespace UnityLab
{
    public delegate ref T HotRefGetter<T>(object closure);

    public static class HotRef
    {
        const BindingFlags Fields = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        static readonly ConcurrentDictionary<(Type closure, string name, Type fieldType), Delegate> Cache =
            new ConcurrentDictionary<(Type, string, Type), Delegate>();

        // ref tới field name của closure o (đi theo chuỗi closure ngoài); cache: field static của chỗ dùng
        public static ref T F<T>(ref HotRefGetter<T> cache, object o, string name)
        {
            if (o == null) throw new NullReferenceException("closure of a patched lambda is null");
            var t = o.GetType();
            if (!t.IsGenericType && !typeof(T).IsGenericType)
            {
                var g = cache;
                if (g == null) cache = g = GetOrMake<T>(t, name);
                return ref g(o);
            }
            return ref GetOrMake<T>(t, name)(o);
        }

        static HotRefGetter<T> GetOrMake<T>(Type t, string name)
        {
            var key = (t, name, typeof(T));
            if (Cache.TryGetValue(key, out var existing)) return (HotRefGetter<T>)existing;
            var path = Path(t, name, 0) ?? throw new MissingFieldException(t.FullName, name);
            var last = path[path.Count - 1];
            if (last.FieldType != typeof(T)) throw new InvalidCastException($"captured {name} of {t.FullName} is {last.FieldType}, the patch expects {typeof(T)}");
            lock (Gate)
            {
                if (Cache.TryGetValue(key, out existing)) return (HotRefGetter<T>)existing;
                if (module == null)
                    module = AssemblyBuilder.DefineDynamicAssembly(new AssemblyName("UnityLabHotRef"), AssemblyBuilderAccess.Run).DefineDynamicModule("UnityLabHotRef");
                var tb = module.DefineType("G" + (++count), TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed);
                var mb = tb.DefineMethod("Get", MethodAttributes.Public | MethodAttributes.Static, typeof(T).MakeByRefType(), new[] { typeof(object) });
                var il = mb.GetILGenerator();
                il.Emit(OpCodes.Ldarg_0);
                if (t.IsValueType) il.Emit(OpCodes.Unbox, t);
                else il.Emit(OpCodes.Castclass, t);
                for (int i = 0; i < path.Count - 1; i++)
                    il.Emit(path[i].FieldType.IsValueType ? OpCodes.Ldflda : OpCodes.Ldfld, path[i]);
                il.Emit(OpCodes.Ldflda, last);
                il.Emit(OpCodes.Ret);
                var mi = tb.CreateType().GetMethod("Get");
                HotPatch.ActiveBackend.SkipVisibility(mi); // field private của closure (kiểu lồng private của assembly khác)
                var del = (HotRefGetter<T>)Delegate.CreateDelegate(typeof(HotRefGetter<T>), mi);
                Cache[key] = del;
                return del;
            }
        }

        static readonly object Gate = new object();
        static ModuleBuilder module;
        static int count;

        // chuỗi field từ closure t tới field name: [CS$<>8__locals1, ..., name]; null: không có
        static List<FieldInfo> Path(Type t, string name, int depth)
        {
            if (depth > 16) return null;
            var f = t.GetField(name, Fields | BindingFlags.DeclaredOnly);
            if (f != null) return new List<FieldInfo> { f };
            foreach (var link in t.GetFields(Fields | BindingFlags.DeclaredOnly))
            {
                if (!link.Name.StartsWith("CS$<>8__locals", StringComparison.Ordinal)) continue;
                var rest = Path(link.FieldType, name, depth + 1);
                if (rest == null) continue;
                rest.Insert(0, link);
                return rest;
            }
            return null;
        }
    }
}
