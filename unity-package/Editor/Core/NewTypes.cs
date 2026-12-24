// Kiểu mới chạy ngay (tools/hotpatch/NewTypes.cs): file .cs mới được daemon biên dịch thành assembly "LabCodeNew_<assembly>_<n>"; lệnh
// hotpatch gửi kèm (newTypes) và Unity nạp TRƯỚC bản vá, vì hàm thay thế trong bản vá tham chiếu tới nó. Runtime tìm assembly nạp từ byte
// qua AssemblyResolve. Thế hệ đã nạp thì bỏ qua (giữ danh tính kiểu: object / static tạo từ thế hệ đó vẫn đúng kiểu).
//
// MonoBehaviour / ScriptableObject mới: AddComponent / CreateInstance chạy được, nhưng Unity không có MonoScript cho kiểu này: lưu scene /
// prefab / asset chứa nó sẽ thành "missing script" sau lần biên dịch thật. Edit / set gọi CheckSavable trước khi lưu.
// Assembly phụ mất cùng domain (biên dịch đủ, vào Play có reload): khi đó kiểu thật đã có trong DLL của game.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using UnityEditor;

namespace UnityLab
{
    [InitializeOnLoad]
    public static class NewTypes
    {
        public const string Prefix = "LabCodeNew_";
        static readonly Dictionary<string, Assembly> loaded = new Dictionary<string, Assembly>(StringComparer.OrdinalIgnoreCase);

        static NewTypes()
        {
            AppDomain.CurrentDomain.AssemblyResolve += (s, e) =>
            {
                var name = new AssemblyName(e.Name).Name;
                lock (loaded) return loaded.TryGetValue(name, out var a) ? a : null;
            };
        }

        // Lab (nhiều phiên AI chung Editor): tiền tố tên assembly kiểu mới của phiên đang có bản vá ("s1a2b3c4_"); "": không phải lab
        public static string ActiveTag = "";

        // kiểu trong assembly kiểu mới theo tên ngắn / đầy đủ (null: không có). Lab: chỉ kiểu mới của phiên đang có bản vá
        public static Type Find(string name)
        {
            lock (loaded)
                foreach (var kv in loaded.Reverse())
                    if (ActiveTag == "" || kv.Key.StartsWith(Prefix + ActiveTag, StringComparison.OrdinalIgnoreCase))
                    foreach (var t in kv.Value.GetTypes())
                        if (t.Name == name || t.FullName == name) return t;
            return null;
        }

        public static bool IsNewTypeAssembly(Assembly a) => a != null && a.GetName().Name.StartsWith(Prefix, StringComparison.Ordinal);

        // lệnh hotpatch: newTypes [{ assembly, name, dll, pdb, types, files }] -> nạp cái chưa có. -> danh sách đã nạp lần này
        public static List<object> Load(Dictionary<string, object> a)
        {
            var result = new List<object>();
            if (!(a.TryGetValue("newTypes", out var v) && v is List<object> list)) return result;
            foreach (Dictionary<string, object> n in list)
            {
                string name = (string)n["name"];
                lock (loaded) if (loaded.ContainsKey(name)) continue;
                byte[] dll = n.TryGetValue("__dllBytes", out var dv) && dv is byte[] rawDll
                    ? rawDll
                    : Convert.FromBase64String((string)n["dll"]);
                byte[] pdb = n.TryGetValue("__pdbBytes", out var pbv) && pbv is byte[] rawPdb && rawPdb.Length > 0
                    ? rawPdb
                    : (n.TryGetValue("pdb", out var pb) && pb is string ps && ps != "" ? Convert.FromBase64String(ps) : null);
                var asm = pdb != null ? Assembly.Load(dll, pdb) : Assembly.Load(dll);
                // kiểu mới dùng được cả private của assembly gốc (daemon biên dịch với IgnoreAccessibility): bỏ kiểm quyền truy cập TRƯỚC khi đăng ký vào loaded
                foreach (var t in asm.GetTypes())
                    foreach (var m in t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly).Cast<MethodBase>()
                                 .Concat(t.GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly)))
                        if (!m.IsAbstract)
                        {
                            if (!m.ContainsGenericParameters) HotPatch.ActiveBackend.SkipVisibility(m);
                            else try { HotPatch.ActiveBackend.SkipVisibility(m); } catch (Exception ex) { LabDebug.Swallow("NewTypes.Load.SkipVis", ex); }
                        }
                lock (loaded) loaded[name] = asm;
                result.Add(name);
            }
            return result;
        }

        // object sắp lưu có component / asset thuộc kiểu mới chưa biên dịch thật -> lỗi (null: lưu được)
        public static string CheckSavable(IEnumerable<UnityEngine.Object> roots)
        {
            if (loaded.Count == 0) return null;
            foreach (var root in roots)
            {
                if (root == null) continue;
                IEnumerable<UnityEngine.Object> all = root is UnityEngine.GameObject go
                    ? go.GetComponentsInChildren<UnityEngine.Component>(true).Cast<UnityEngine.Object>()
                    : new[] { root };
                foreach (var o in all)
                    if (o != null && IsNewTypeAssembly(o.GetType().Assembly))
                        return $"{o.GetType().FullName} is a new script that is running from a hot patch, not compiled by Unity yet: saving it now " +
                               "would leave a missing script. Compile for real first (unity_compile {hot: false, wait: true}), or edit with save: false";
            }
            return null;
        }
    }
}
