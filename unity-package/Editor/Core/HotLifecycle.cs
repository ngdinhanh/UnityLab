// Vòng đời của object đang chạy khi vá nóng lúc Play (HotPatch.Apply gọi Before / After quanh lúc ghi lệnh nhảy).
//
// Vá thân OnEnable / OnDisable thì object đang chạy giữ phần OnEnable CŨ đã làm (đăng ký sự kiện, += delegate...): lần tắt sau OnDisable MỚI
// gỡ theo danh sách mới, phần cũ thừa lại / phần mới thiếu. Nên khi thân OnEnable hoặc OnDisable của một MonoBehaviour đổi (so băm chuỗi
// token daemon gửi kèm, "life"), với mọi component đang bật của kiểu đó trong scene:
//   trước khi vá: enabled = false  -> Unity gọi OnDisable bằng code CŨ (gỡ đúng cái code cũ đã đăng ký)
//   sau khi vá:   enabled = true   -> Unity gọi OnEnable bằng code MỚI
// Chỉ làm khi kiểu (hoặc lớp cha) có OnDisable: không có OnDisable thì gọi lại OnEnable sẽ đăng ký trùng -> báo "stale" (scenario tự vào lại Play).
// Awake / Start đổi: không gọi lại (tạo object, nạp dữ liệu hai lần) -> báo "stale" kèm số object đang sống.
// Hook: kiểu có hàm vừa vá mà khai báo `void OnHotReload()` (không tham số, quyền gì cũng được): static thì gọi một lần, instance (MonoBehaviour /
// ScriptableObject) thì gọi trên từng object đang sống, sau khi bật lại. Game tự làm phần không tự động được (xóa cache, nạp lại dữ liệu).
// Kiểu có OnHotReload thì Awake / Start đổi không tính là stale (game tự lo).
// Tắt: body "reenable": false (CLI compile / scenario --no-reenable, UNITYLAB_REENABLE=0).
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using UnityEditor;
using UnityEngine;

namespace UnityLab
{
    internal static class HotLifecycle
    {
        // băm "life" của hàm vòng đời đang vá (asm|key -> băm); hàm về như gốc thì bỏ khỏi bảng. Mất khi nạp lại domain: object lúc đó đã chạy lại từ đầu
        static readonly Dictionary<string, (string life, string orig)> Applied = new Dictionary<string, (string, string)>();
        const BindingFlags All = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
        // băm thân của MỌI hàm đang vá (asm|key -> "body"): bản vá gửi lại mọi hàm đang vá mỗi lần, hook OnHotReload chỉ chạy cho kiểu có hàm đổi thật
        static readonly Dictionary<string, string> Bodies = new Dictionary<string, string>();

        internal sealed class Plan
        {
            public bool playing, reenable;
            public readonly HashSet<Type> enableTypes = new HashSet<Type>();   // OnEnable / OnDisable đổi
            public readonly Dictionary<Type, List<string>> stale = new Dictionary<Type, List<string>>(); // Awake / Start / OnEnable không có OnDisable
            public readonly HashSet<Type> patchedTypes = new HashSet<Type>();  // kiểu có hàm vừa vá / trả về gốc (hook OnHotReload)
            public readonly List<Behaviour> disabled = new List<Behaviour>();
            public readonly Dictionary<string, (string life, string orig)> next = new Dictionary<string, (string, string)>();
            public readonly List<string> gone = new List<string>();
            public readonly Dictionary<string, string> bodies = new Dictionary<string, string>();
        }

        // active: hàm đang vá của từng assembly (HotPatch.Active) TRƯỚC khi áp bản này
        public static Plan Before(Dictionary<string, object> a, List<object> patches, Dictionary<string, Dictionary<string, MethodBase>> active,
            Func<string, Assembly> findLoaded, Func<Dictionary<string, object>, string> keyOf)
        {
            var plan = new Plan
            {
                playing = EditorApplication.isPlaying,
                reenable = !(a.TryGetValue("reenable", out var rv) && rv is bool rb && !rb),
            };
            var changed = new List<MethodBase>();
            var inNew = new HashSet<string>();
            foreach (Dictionary<string, object> p in patches)
            {
                string asmName = (string)p["assembly"];
                var asm = findLoaded(asmName);
                if (asm == null) continue;
                foreach (Dictionary<string, object> m in (List<object>)p["methods"])
                {
                    string k = asmName + "|" + keyOf(m);
                    inNew.Add(k);
                    MethodBase target = null;
                    try { target = asm.ManifestModule.ResolveMethod(Convert.ToInt32(m["token"])); }
                    catch (Exception ex) { LabDebug.Swallow("HotLifecycle.Before.ResolveMethod", ex); }
                    string body = m.TryGetValue("body", out var bo) ? bo as string : null;
                    plan.bodies[k] = body;
                    // thân đổi so với bản đang chạy (hàm mới vào bản vá cũng tính: code chạy đổi); daemon cũ không gửi body: coi như đổi
                    if (target?.DeclaringType != null && (body == null || !Bodies.TryGetValue(k, out var pb) || pb != body)) plan.patchedTypes.Add(target.DeclaringType);
                    if (!(m.TryGetValue("life", out var lv) && lv is string life) || target == null) continue;
                    // bản gốc trong DLL (daemon băm thân trong mốc): hàm chỉ bị vá lại (const đổi, chỗ gọi gắn khác) mà thân y như gốc thì không tính là đổi
                    string orig = m.TryGetValue("lifeBase", out var bv) ? bv as string : null;
                    plan.next[k] = (life, orig);
                    string prev = Applied.TryGetValue(k, out var pa) ? pa.life : orig;
                    if (prev != life) changed.Add(target);
                }
            }
            // hàm vòng đời đang vá mà bản này không còn (sửa về như gốc): mã gốc chạy lại -> cũng là đổi
            // hàm thường về như gốc: kiểu đó cũng vừa đổi code
            foreach (var k in Bodies.Keys.Where(k => !inNew.Contains(k)).ToList())
            {
                int bar = k.IndexOf('|');
                if (bar > 0 && active.TryGetValue(k.Substring(0, bar), out var map) && map.TryGetValue(k.Substring(bar + 1), out var mb) && mb.DeclaringType != null)
                    plan.patchedTypes.Add(mb.DeclaringType);
            }
            foreach (var k in Applied.Keys.Where(k => !inNew.Contains(k)).ToList())
            {
                plan.gone.Add(k);
                if (Applied[k].life == Applied[k].orig && Applied[k].orig != null) continue;
                int bar = k.IndexOf('|');
                if (bar > 0 && active.TryGetValue(k.Substring(0, bar), out var map) && map.TryGetValue(k.Substring(bar + 1), out var mb))
                {
                    changed.Add(mb);
                    if (mb.DeclaringType != null) plan.patchedTypes.Add(mb.DeclaringType);
                }
            }
            if (!plan.playing) return plan;
            foreach (var mb in changed)
            {
                var t = mb.DeclaringType;
                if (t == null || !typeof(MonoBehaviour).IsAssignableFrom(t)) continue;
                bool hook = FindHook(t) != null;
                if (mb.Name == "OnEnable" || mb.Name == "OnDisable")
                {
                    if (plan.reenable && HasMessage(t, "OnDisable")) plan.enableTypes.Add(t);
                    else if (!hook) Stale(plan, t, mb.Name + (plan.reenable ? " (no OnDisable to undo the old OnEnable)" : " (re-enable is off)"));
                }
                else if (!hook) Stale(plan, t, mb.Name);
            }
            // trước khi vá: OnDisable bằng code CŨ
            foreach (var t in plan.enableTypes)
                foreach (var b in Live(t).OfType<Behaviour>())
                {
                    if (!b.isActiveAndEnabled) continue;
                    try { b.enabled = false; plan.disabled.Add(b); }
                    catch (Exception e) { Debug.LogWarning($"[UnityLab] hot reload: disabling {t.Name} on {b.name} failed: {e.Message}"); }
                }
            return plan;
        }

        // áp lại bản vá đã lưu sau khi nạp domain: object tạo sau đó đã chạy đúng bản này
        public static void Remember(string asmName, List<object> methods, Func<Dictionary<string, object>, string> keyOf)
        {
            foreach (Dictionary<string, object> m in methods)
            {
                string k = asmName + "|" + keyOf(m);
                if (m.TryGetValue("life", out var lv) && lv is string life) Applied[k] = (life, m.TryGetValue("lifeBase", out var bv) ? bv as string : null);
                if (m.TryGetValue("body", out var bo) && bo is string body) Bodies[k] = body;
            }
        }

        static void Stale(Plan plan, Type t, string what)
        {
            if (!plan.stale.TryGetValue(t, out var l)) plan.stale[t] = l = new List<string>();
            if (!l.Contains(what)) l.Add(what);
        }

        // sau khi vá (kể cả vá hỏng một phần: object đã tắt thì phải bật lại): OnEnable bằng code MỚI, rồi hook OnHotReload
        public static List<object> After(Plan plan, List<object> warnings, bool applySucceeded = true)
        {
            var report = new List<object>();
            var reenabled = new Dictionary<Type, int>();
            foreach (var b in plan.disabled)
            {
                if (b == null) continue;
                try { b.enabled = true; }
                catch (Exception e) { warnings.Add($"re-enabling {b.GetType().Name} on {b.name} failed: {e.Message}"); continue; }
                var t = plan.enableTypes.FirstOrDefault(x => x.IsInstanceOfType(b)) ?? b.GetType();
                reenabled[t] = reenabled.TryGetValue(t, out var n) ? n + 1 : 1;
            }
            if (!applySucceeded) return report;
            foreach (var kv in plan.next) Applied[kv.Key] = kv.Value;
            foreach (var k in plan.gone) Applied.Remove(k);
            Bodies.Clear();
            foreach (var kv in plan.bodies) if (kv.Value != null) Bodies[kv.Key] = kv.Value;
            foreach (var kv in reenabled)
            {
                report.Add(new Dictionary<string, object> { ["type"] = kv.Key.FullName, ["action"] = "reenabled", ["live"] = kv.Value });
                warnings.Add($"{kv.Key.Name}: OnEnable / OnDisable changed, so {kv.Value} live object(s) were disabled with the old code and enabled again with the new code (OnDisable -> OnEnable; --no-reenable to skip)");
            }
            // hook do game viết: chạy sau khi bật lại (khử trùng khi cả Base và Derived đều nằm trong patchedTypes)
            var calledInstances = new HashSet<UnityEngine.Object>();
            var calledStatic = new HashSet<MethodInfo>();
            foreach (var t in plan.patchedTypes)
            {
                var h = FindHook(t);
                if (h == null) continue;
                int calls = 0;
                try
                {
                    if (h.IsStatic)
                    {
                        if (calledStatic.Add(h)) { h.Invoke(null, null); calls = 1; }
                    }
                    else if (plan.playing && typeof(UnityEngine.Object).IsAssignableFrom(t))
                        foreach (var o in Live(t))
                        {
                            if (o is Behaviour bh && !bh.isActiveAndEnabled) continue;
                            if (!calledInstances.Add(o)) continue;
                            h.Invoke(o, null);
                            calls++;
                        }
                }
                catch (Exception e)
                {
                    var ie = e is TargetInvocationException && e.InnerException != null ? e.InnerException : e;
                    warnings.Add($"{t.Name}.OnHotReload() threw {ie.GetType().Name}: {ie.Message}");
                    Debug.LogException(ie);
                }
                if (calls > 0)
                {
                    report.Add(new Dictionary<string, object> { ["type"] = t.FullName, ["action"] = "hook", ["live"] = calls });
                    warnings.Add($"{t.Name}.OnHotReload() called {(h.IsStatic ? "once (static)" : $"on {calls} live object(s)")} after the patch");
                }
            }
            InvokeMetadataUpdateHandlers(plan.patchedTypes, report, warnings);
            foreach (var kv in plan.stale)
            {
                int live = Live(kv.Key).Count;
                if (live == 0) continue;
                report.Add(new Dictionary<string, object> { ["type"] = kv.Key.FullName, ["action"] = "stale", ["live"] = live, ["what"] = string.Join(", ", kv.Value) });
                warnings.Add($"{kv.Key.Name}: {string.Join(", ", kv.Value)} changed, but {live} live object(s) already ran the old version (their state comes from the old code): " +
                             "re-enter Play to run it again (scenario does this by itself), or add `void OnHotReload()` to the type to redo that setup on hot reload");
            }
            return report;
        }

        // Hỗ trợ chuẩn .NET [assembly: MetadataUpdateHandler(typeof(Handler))] (ClearCache / UpdateApplication)
        static int cachedAsmCount = -1;
        static List<(Type handler, MethodInfo clearCache, MethodInfo updateApp)> cachedMetaHandlers;

        static List<(Type handler, MethodInfo clearCache, MethodInfo updateApp)> DiscoverMetadataUpdateHandlers()
        {
            var asms = AppDomain.CurrentDomain.GetAssemblies();
            if (cachedMetaHandlers != null && cachedAsmCount == asms.Length) return cachedMetaHandlers;
            var list = new List<(Type, MethodInfo, MethodInfo)>();
            var seen = new HashSet<Type>();
            foreach (var asm in asms)
            {
                string an = asm.GetName().Name ?? "";
                if (an.StartsWith("System", StringComparison.Ordinal) || an.StartsWith("UnityEngine", StringComparison.Ordinal)
                    || an.StartsWith("UnityEditor", StringComparison.Ordinal) || an.StartsWith("Mono.", StringComparison.Ordinal)
                    || an == "mscorlib" || an == "netstandard" || an.StartsWith("Microsoft.", StringComparison.Ordinal)) continue;
                IList<CustomAttributeData> attrs;
                try { attrs = CustomAttributeData.GetCustomAttributes(asm); }
                catch (Exception ex) { LabDebug.Swallow("HotLifecycle.DiscoverMetadataHandlers", ex); continue; }
                foreach (var cad in attrs)
                {
                    if (cad.AttributeType?.Name != "MetadataUpdateHandlerAttribute") continue;
                    Type ht = null;
                    if (cad.ConstructorArguments.Count > 0 && cad.ConstructorArguments[0].Value is Type t0) ht = t0;
                    if (ht == null)
                        foreach (var na in cad.NamedArguments)
                            if (na.MemberName == "HandlerType" && na.TypedValue.Value is Type tn) ht = tn;
                    if (ht == null || !seen.Add(ht)) continue;
                    var clear = ht.GetMethod("ClearCache", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static, null, new[] { typeof(Type[]) }, null);
                    var update = ht.GetMethod("UpdateApplication", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static, null, new[] { typeof(Type[]) }, null);
                    if (clear != null || update != null) list.Add((ht, clear, update));
                }
            }
            cachedAsmCount = asms.Length;
            cachedMetaHandlers = list;
            return list;
        }

        static void InvokeMetadataUpdateHandlers(HashSet<Type> patchedTypes, List<object> report, List<object> warnings)
        {
            if (patchedTypes == null || patchedTypes.Count == 0) return;
            var handlers = DiscoverMetadataUpdateHandlers();
            if (handlers.Count == 0) return;
            var updated = patchedTypes.ToArray();
            var args = new object[] { updated };
            foreach (var (handler, clear, update) in handlers)
            {
                bool invoked = false;
                try
                {
                    if (clear != null) { clear.Invoke(null, args); invoked = true; }
                    if (update != null) { update.Invoke(null, args); invoked = true; }
                }
                catch (Exception e)
                {
                    var ie = e is TargetInvocationException && e.InnerException != null ? e.InnerException : e;
                    warnings.Add($"[MetadataUpdateHandler] {handler.Name} threw {ie.GetType().Name}: {ie.Message}");
                    Debug.LogException(ie);
                }
                if (invoked)
                    report.Add(new Dictionary<string, object> { ["type"] = handler.FullName, ["action"] = "metadataUpdateHandler", ["live"] = updated.Length });
            }
        }

        static MethodInfo FindHook(Type t)
        {
            for (var x = t; x != null && x != typeof(object) && x != typeof(MonoBehaviour) && x != typeof(ScriptableObject); x = x.BaseType)
            {
                var m = x.GetMethod("OnHotReload", All | BindingFlags.DeclaredOnly, null, Type.EmptyTypes, null);
                if (m != null && !m.IsAbstract && !m.ContainsGenericParameters) return m;
            }
            return null;
        }

        static bool HasMessage(Type t, string name)
        {
            for (var x = t; x != null && x != typeof(MonoBehaviour); x = x.BaseType)
                if (x.GetMethod(name, All | BindingFlags.DeclaredOnly, null, Type.EmptyTypes, null) != null) return true;
            return false;
        }

        // object đang sống của kiểu t trong scene (cả DontDestroyOnLoad), không tính prefab / asset trên đĩa
        static List<UnityEngine.Object> Live(Type t)
        {
            var list = new List<UnityEngine.Object>();
            if (!typeof(UnityEngine.Object).IsAssignableFrom(t)) return list;
            foreach (var o in Resources.FindObjectsOfTypeAll(t))
            {
                if (o == null || EditorUtility.IsPersistent(o)) continue;
                if (o is Component c && (c.gameObject.hideFlags & HideFlags.HideAndDontSave) == HideFlags.HideAndDontSave) continue;
                if (o is Component c2 && !c2.gameObject.scene.IsValid()) continue;
                list.Add(o);
            }
            return list;
        }
    }
}
