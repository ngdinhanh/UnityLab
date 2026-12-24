// Unity message MỚI thêm bằng vá nóng vào MonoBehaviour có sẵn: Unity chỉ dò message của một kiểu lúc nạp code nên không gọi hàm mới.
// Lúc Play, bridge gọi thay (danh sách thay nguyên mỗi lần vá: lệnh hotmessages, tools/hotpatch/Messages.cs; giữ qua nạp lại domain bằng
// SessionState, hàm thay thế tìm lại theo tên assembly vá: bản vá không được áp lại thì bỏ):
//   - dò object của các kiểu có message mới: lúc vá, lúc scene nạp (sceneLoaded: cả scene mới / Additive), mỗi khung hình ngay sau bước Start
//     của Unity (EarlyUpdate.ScriptRunDelayedStartupFrame) -> object sinh sau (Instantiate, AddComponent) được nhận trước Update của nó;
//   - vòng đời như Unity: Awake khi GameObject bật lần đầu, OnEnable / OnDisable theo isActiveAndEnabled (GameObject bật / tắt: proxy báo
//     ngay; component tự bật / tắt: dò ở mỗi bước khung hình), Start một lần trước Update đầu, OnDestroy khi GameObject bị hủy (kèm OnDisable);
//     object đang có lúc vá cũng chạy Awake / OnEnable / Start mới (như vừa có message đó; giống Hot Reload);
//   - Update / LateUpdate / FixedUpdate: bước PlayerLoop ngay sau bước script tương ứng của Unity, cho object đang bật;
//   - message khác (va chạm, trigger, chuột, hiện / ẩn, OnGUI, OnApplicationPause...): proxy ẩn trên GameObject (UnityLab.Runtime/HotMessages,
//     mỗi message một lớp), Unity gọi proxy, proxy gọi hàm thay thế.
// Object thuộc lớp con đã tự có message đó thì bỏ (Unity gọi bản của lớp con). Kiểu thật đã có message (sau biên dịch đủ) thì bỏ.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using UnityEditor;
using UnityEngine;
using UnityEngine.LowLevel;
using UnityEngine.SceneManagement;
using UnityLab.HotMessages;
using Object = UnityEngine.Object;

namespace UnityLab
{
    [InitializeOnLoad]
    public static class NewMessages
    {
        sealed class Entry
        {
            public string Type, Asm, Message, PatchAsm, Holder, Method;
            public Type T, Proxy, Arg;
            public MethodInfo M;
            public Delegate Call;          // Action<MonoBehaviour> / Action<MonoBehaviour, Arg> / Func<MonoBehaviour, IEnumerator>
            public bool IsCoroutine;
            public bool Resolved, Dead;
            public string Error;
        }

        sealed class Tracked
        {
            public MonoBehaviour mb;
            public int id;
            public Dictionary<string, Entry> mine;   // message -> entry áp cho kiểu thật của object
            public List<HotMsgProxy> proxies;        // các proxy đã gắn cho component này (gỡ sạch khi message bị bỏ)
            public bool awake, started, on;
        }

        struct EarlyStep { }
        struct UpdateStep { }
        struct LateStep { }
        struct FixedStep { }

        const string Key = "UnityLab.NewMessages";
        // Multiplayer Play Mode: Editor chính ghi danh sách ra file; clone mở sau (tiến trình mới, SessionState trống) đọc lại (Mppm.cs).
        // Mục nào mà bản vá của nó không có trong clone thì Resolve không thấy hàm thay thế: bỏ, như sau biên dịch đủ
        static string SavedFile => System.IO.Path.Combine(Mppm.MainLabDir, "hotmessages.txt");
        static readonly HashSet<string> LifecycleNames = new HashSet<string> { "Awake", "OnEnable", "Start", "OnDisable", "OnDestroy" };
        static readonly HashSet<string> FrameNames = new HashSet<string> { "Update", "LateUpdate", "FixedUpdate" };
        static readonly HashSet<string> GizmoNames = new HashSet<string> { "OnDrawGizmos", "OnDrawGizmosSelected" };
        static List<Entry> entries = new List<Entry>();
        internal static int ActiveCount => entries != null ? entries.Count : 0;
        static List<Entry> gizmoEntries = new List<Entry>();
        static readonly Dictionary<Type, (Entry always, Entry selected)> gizmoByType = new Dictionary<Type, (Entry, Entry)>();
        static Type[] activeTypes;
        static readonly Dictionary<int, Tracked> tracked = new Dictionary<int, Tracked>();
        static readonly List<Tracked> stepBuf = new List<Tracked>();
        static readonly Dictionary<(Type, Type, string), bool> ownMessage = new Dictionary<(Type, Type, string), bool>();
        static bool hooked;

        static Type[] ActiveTypes()
        {
            if (activeTypes != null) return activeTypes;
            var set = new HashSet<Type>();
            foreach (var e in entries) if (!GizmoNames.Contains(e.Message) && Resolve(e) && e.T != null) set.Add(e.T);
            activeTypes = set.ToArray();
            return activeTypes;
        }

        static void DetachProxies(Tracked tr)
        {
            if (tr.proxies == null) return;
            foreach (var p in tr.proxies)
            {
                if (p == null) continue;
                p.Remove(tr.mb);
                // Hủy proxy khi không còn đích nào để Unity không giữ hành vi đặc biệt của OnAnimatorMove / OnGUI / OnCollisionStay trên GameObject
                if (p.Targets.Count == 0)
                {
                    try { UnityEngine.Object.Destroy(p); } catch (Exception ex) { LabDebug.Swallow("NewMessages.DetachProxies", ex); }
                }
            }
            tr.proxies.Clear();
        }

        static NewMessages()
        {
            if (!BridgeServer.ShouldRun()) return;
            EditorApplication.playModeStateChanged += s =>
            {
                if (s == PlayModeStateChange.EnteredPlayMode) { if (entries.Count > 0) { Hook(); Discover(); } }
                else if (s == PlayModeStateChange.ExitingPlayMode) { Unhook(); tracked.Clear(); }
            };
            // scene mới (LoadScene / Additive), cả scene đầu lúc vào Play: object của nó đã Awake / OnEnable xong, chưa Start
            SceneManager.sceneLoaded += (sc, mode) => { if (EditorApplication.isPlaying && entries.Count > 0) { Hook(); Discover(); } };
            HotMsgProxy.LifecycleSink = OnProxyLifecycle;
            SpawnHook.Born = OnBorn; // Instantiate / AddComponent: nhận object ngay khi hàm trả về (SpawnHook.cs)
            // lần nạp domain đầu của tiến trình (mở lại Unity: bản vá đã lưu được áp lại; clone MPPM mở sau): danh sách từ file
            if (!SessionState.GetBool(Key + ".FromFile", false))
            {
                SessionState.SetBool(Key + ".FromFile", true);
                try { if (System.IO.File.Exists(SavedFile)) SessionState.SetString(Key, System.IO.File.ReadAllText(SavedFile)); }
                catch (Exception ex) { LabDebug.Swallow("NewMessages.LoadSavedFile", ex); }
            }
            try { entries = Parse(SessionState.GetString(Key, "")); }
            catch (Exception ex) { LabDebug.Swallow("NewMessages.ParseSessionState", ex); entries = new List<Entry>(); }
            RebuildGizmos();
            if (entries.Count > 0) EditorApplication.delayCall += () => { if (EditorApplication.isPlaying) { Hook(); Discover(); } };
        }

        // lệnh hotmessages { messages: [{ type, asm, message, patchAsm, holder, method }] }: thay nguyên danh sách
        public static Dictionary<string, object> Set(Dictionary<string, object> a)
        {
            var list = new List<Entry>();
            if (a.TryGetValue("messages", out var mv) && mv is List<object> items)
                foreach (var o in items)
                    if (o is Dictionary<string, object> d)
                        list.Add(new Entry { Type = S(d, "type"), Asm = S(d, "asm"), Message = S(d, "message"), PatchAsm = S(d, "patchAsm"), Holder = S(d, "holder"), Method = S(d, "method") });
            entries = list;
            activeTypes = null;
            ownMessage.Clear();
            string saved = string.Join("\u001e", list.Select(e => string.Join("\u001f", e.Type, e.Asm, e.Message, e.PatchAsm, e.Holder, e.Method)));
            SessionState.SetString(Key, saved);
            if (!Mppm.IsClone)
                try { if (saved.Length > 0) { System.IO.Directory.CreateDirectory(Mppm.MainLabDir); System.IO.File.WriteAllText(SavedFile, saved); } else System.IO.File.Delete(SavedFile); }
                catch (Exception ex) { LabDebug.Swallow("NewMessages.SaveFile", ex); }
            // tìm sẵn hàm thay thế: lỗi báo ngay cho client (biên dịch đủ) thay vì lặng lẽ không gọi
            var bad = list.Where(e => !Resolve(e) && !string.IsNullOrEmpty(e.Error)).Select(e => $"{e.Type}.{e.Message}" + (e.Error != null ? " (" + e.Error + ")" : "")).ToList();
            bool anyLive = list.Any(e => !e.Dead);
            int prevGizmos = gizmoEntries.Count;
            RebuildGizmos();
            if (gizmoEntries.Count > 0 || prevGizmos > 0) SceneView.RepaintAll();
            int adopted = 0;
            if (EditorApplication.isPlaying)
            {
                // danh sách message đổi: gỡ proxy cũ để message đã bỏ không tiếp tục chạy
                foreach (var tr in tracked.Values) { DetachProxies(tr); tr.mine = null; }
                if (!anyLive)
                {
                    tracked.Clear();
                    Unhook();
                }
                else
                {
                    Hook();
                    adopted = Discover();
                    // Dọn bỏ các đối tượng không còn message nào để tránh ghim tham chiếu MonoBehaviour trong tracked
                    var staleIds = tracked.Where(kv => kv.Value.mine == null || kv.Value.mb == null).Select(kv => kv.Key).ToList();
                    foreach (var sid in staleIds) tracked.Remove(sid);
                }
            }
            return new Dictionary<string, object>
            {
                ["ok"] = bad.Count == 0, ["count"] = list.Count, ["objects"] = adopted,
                ["error"] = bad.Count == 0 ? null : "could not set up the new messages " + string.Join(", ", bad),
            };
        }

        static string S(Dictionary<string, object> d, string k) => d.TryGetValue(k, out var v) && v != null ? v.ToString() : "";

        static List<Entry> Parse(string saved)
        {
            var list = new List<Entry>();
            if (string.IsNullOrEmpty(saved)) return list;
            foreach (var row in saved.Split('\u001e'))
            {
                var p = row.Split('\u001f');
                if (p.Length == 6) list.Add(new Entry { Type = p[0], Asm = p[1], Message = p[2], PatchAsm = p[3], Holder = p[4], Method = p[5] });
            }
            return list;
        }

        static Assembly Loaded(string name)
        {
            Assembly found = null;
            foreach (var x in AppDomain.CurrentDomain.GetAssemblies())
                if (x.GetName().Name == name) found = x; // bản nạp sau cùng
            return found;
        }

        static bool Resolve(Entry e)
        {
            if (e.Resolved) return !e.Dead;
            e.Resolved = true;
            try
            {
                e.T = Loaded(e.Asm)?.GetType(e.Type);
                var holder = Loaded(e.PatchAsm)?.GetType(e.Holder);
                e.M = holder?.GetMethod(e.Method, BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                if (e.T == null || e.M == null) { e.Error = e.T == null ? "type not loaded" : "patched method not found"; e.Dead = true; return false; }
                var ps = e.M.GetParameters();
                e.Arg = ps.Length > 1 ? ps[1].ParameterType : null;
                // kiểu thật đã có message (biên dịch đủ xong): Unity tự gọi, không gọi thêm
                var argTypes = e.Arg == null ? Type.EmptyTypes : new[] { e.Arg };
                if (e.T.GetMethod(e.Message, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly, null, argTypes, null) != null)
                {
                    e.Dead = true;
                    e.Error = null;
                    return false; // không lỗi: Unity gọi bản đã biên dịch
                }
                if (!LifecycleNames.Contains(e.Message) && !FrameNames.Contains(e.Message) && !GizmoNames.Contains(e.Message))
                {
                    e.Proxy = Type.GetType("UnityLab.HotMessages.HotMsg" + e.Message + ", UnityLab.Runtime");
                    if (e.Proxy == null) { e.Error = "no proxy for " + e.Message + " (Unity module not installed?)"; e.Dead = true; return false; }
                }
                e.IsCoroutine = e.M.ReturnType == typeof(System.Collections.IEnumerator);
                e.Call = Bind(e.M, e.Arg, e.IsCoroutine);
            }
            catch (Exception ex) { e.Error = ex.Message; e.Dead = true; }
            return !e.Dead;
        }

        // hàm thay thế static (Kiểu this[, tham số]) -> Action<MonoBehaviour[, tham số]> (hoặc Func<MonoBehaviour[, tham số], IEnumerator>) không qua reflection mỗi lần gọi
        static Delegate Bind(MethodInfo m, Type arg, bool isCoroutine)
        {
            var ps = m.GetParameters();
            var types = arg == null ? new[] { typeof(MonoBehaviour) } : new[] { typeof(MonoBehaviour), arg };
            var retType = isCoroutine ? typeof(System.Collections.IEnumerator) : typeof(void);
            var dm = new DynamicMethod("UnityLabMessage_" + m.Name, retType, types, typeof(NewMessages).Module, true);
            var il = dm.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0);
            if (ps[0].ParameterType != typeof(object)) il.Emit(OpCodes.Castclass, ps[0].ParameterType);
            if (arg != null) il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Call, m);
            if (!isCoroutine && m.ReturnType != typeof(void)) il.Emit(OpCodes.Pop);
            il.Emit(OpCodes.Ret);
            var delType = isCoroutine
                ? (arg == null
                    ? typeof(Func<MonoBehaviour, System.Collections.IEnumerator>)
                    : typeof(Func<,,>).MakeGenericType(typeof(MonoBehaviour), arg, typeof(System.Collections.IEnumerator)))
                : (arg == null ? typeof(Action<MonoBehaviour>) : typeof(Action<,>).MakeGenericType(typeof(MonoBehaviour), arg));
            return dm.CreateDelegate(delType);
        }

        static void Call(Entry e, MonoBehaviour mb)
        {
            if (e?.Call == null || mb == null) return;
            try
            {
                if (e.IsCoroutine)
                {
                    var en = ((Func<MonoBehaviour, System.Collections.IEnumerator>)e.Call)(mb);
                    if (en != null && mb != null && mb.isActiveAndEnabled) mb.StartCoroutine(en);
                    return;
                }
                ((Action<MonoBehaviour>)e.Call)(mb);
            }
            catch (Exception ex) { Debug.LogException(ex, mb); }
        }

        static void RebuildGizmos()
        {
            gizmoEntries = entries.Where(e => GizmoNames.Contains(e.Message)).ToList();
            gizmoByType.Clear();
        }

        static (Entry always, Entry selected) FindGizmos(Type actual)
        {
            Entry always = null, selected = null;
            foreach (var e in gizmoEntries)
            {
                if (!Resolve(e) || e.Call == null || !e.T.IsAssignableFrom(actual) || OwnBelow(actual, e.T, e.Message, e.Arg)) continue;
                if (e.Message == "OnDrawGizmos")
                {
                    if (always == null || always.T.IsAssignableFrom(e.T)) always = e;
                }
                else if (e.Message == "OnDrawGizmosSelected")
                {
                    if (selected == null || selected.T.IsAssignableFrom(e.T)) selected = e;
                }
            }
            return (always, selected);
        }

        [DrawGizmo(GizmoType.NonSelected | GizmoType.Selected | GizmoType.Active | GizmoType.InSelectionHierarchy | GizmoType.NotInSelectionHierarchy)]
        static void DrawHotGizmos(MonoBehaviour mb, GizmoType gizmoType)
        {
            if (gizmoEntries.Count == 0 || mb == null) return;
            var t = mb.GetType();
            if (!gizmoByType.TryGetValue(t, out var pair)) gizmoByType[t] = pair = FindGizmos(t);
            if (pair.always != null) Call(pair.always, mb);
            if ((gizmoType & (GizmoType.Selected | GizmoType.Active)) != 0 && pair.selected != null) Call(pair.selected, mb);
        }

        // ---------- theo dõi object ----------

        // dò object của các kiểu có message mới, nhận object chưa theo dõi (gắn proxy, Awake / OnEnable mới). -> số object mới nhận
        static int Discover()
        {
            if (!EditorApplication.isPlaying || entries.Count == 0) return 0;
            int n = 0;
            foreach (var t in ActiveTypes())
            {
#if UNITY_2022_2_OR_NEWER
                var found = Object.FindObjectsByType(t, FindObjectsInactive.Include, FindObjectsSortMode.None);
#else
                var found = Object.FindObjectsOfType(t, true);
#endif
                foreach (var o in found)
                {
                    if (!(o is MonoBehaviour mb) || mb == null || EditorUtility.IsPersistent(mb)) continue;
                    if (!tracked.TryGetValue(mb.GetInstanceID(), out var tr)) { tracked[mb.GetInstanceID()] = tr = new Tracked { mb = mb, id = mb.GetInstanceID() }; n++; }
                    Adopt(tr);
                }
            }
            return n;
        }

        static void Adopt(Tracked tr)
        {
            var mb = tr.mb;
            if (tr.mine == null)
            {
                tr.mine = Applicable(mb.GetType());
                if (tr.proxies == null) tr.proxies = new List<HotMsgProxy>();
                void Attach(Type pt, Delegate call)
                {
                    var p = Proxy(mb, pt);
                    p.Set(mb, call);
                    if (!tr.proxies.Contains(p)) tr.proxies.Add(p);
                }
                // proxy cho message cần Unity gọi (va chạm, OnGUI...), và proxy vòng đời (GameObject bật / tắt / bị hủy)
                foreach (var e in tr.mine.Values) if (e.Proxy != null) Attach(e.Proxy, e.Call);
                if (tr.mine.ContainsKey("Awake") || tr.mine.ContainsKey("OnEnable"))
                {
                    Attach(typeof(HotMsgOnEnable), null);
                    // Gắn thêm HotMsgOnDisable để bắt cả trường hợp SetActive(false); SetActive(true) trong cùng 1 khung hình
                    Attach(typeof(HotMsgOnDisable), null);
                }
                if (tr.mine.ContainsKey("OnDisable") || tr.mine.ContainsKey("OnDestroy")) { Attach(typeof(HotMsgOnDisable), null); Attach(typeof(HotMsgOnDestroy), null); }
            }
            Sync(tr);
        }

        // Awake (GameObject đã bật), OnEnable / OnDisable theo isActiveAndEnabled
        static void Sync(Tracked tr)
        {
            var mb = tr.mb;
            if (mb == null) return;
            if (!tr.awake && mb.gameObject.activeInHierarchy)
            {
                tr.awake = true;
                if (tr.mine.TryGetValue("Awake", out var aw)) Call(aw, mb);
            }
            bool on = mb.isActiveAndEnabled;
            if (on == tr.on || !tr.awake) return;
            tr.on = on;
            if (tr.mine.TryGetValue(on ? "OnEnable" : "OnDisable", out var e)) Call(e, mb);
        }

        static HotMsgProxy Proxy(MonoBehaviour mb, Type proxy)
        {
            var p = (HotMsgProxy)mb.gameObject.GetComponent(proxy);
            if (p != null) return p;
            p = (HotMsgProxy)mb.gameObject.AddComponent(proxy);
            p.hideFlags = HideFlags.HideAndDontSave;
            p.Attached = true; // OnEnable / Awake của chính lúc gắn đã qua
            return p;
        }

        // message mới áp cho kiểu thật: kiểu khai báo gần nhất (lớp con cũng thêm cùng message thì lấy bản lớp con); lớp con đã tự có message
        // đó (đã biên dịch) thì Unity gọi bản đó
        static Dictionary<string, Entry> Applicable(Type actual)
        {
            var map = new Dictionary<string, Entry>();
            foreach (var e in entries)
            {
                if (!Resolve(e) || e.Call == null || !e.T.IsAssignableFrom(actual) || OwnBelow(actual, e.T, e.Message, e.Arg)) continue;
                if (map.TryGetValue(e.Message, out var have) && have.T.IsAssignableFrom(e.T) == false) continue;
                map[e.Message] = e;
            }
            return map;
        }

        static bool OwnBelow(Type actual, Type t, string message, Type arg)
        {
            if (actual == t) return false;
            if (ownMessage.TryGetValue((actual, t, message), out var own)) return own;
            own = false;
            for (var x = actual; x != null && x != t; x = x.BaseType)
                if (x.GetMethod(message, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly, null,
                        arg == null ? Type.EmptyTypes : new[] { arg }, null) != null)
                    own = true;
            ownMessage[(actual, t, message)] = own;
            return own;
        }

        // object vừa sinh (Instantiate / AddComponent, SpawnHook): nhận ngay, Awake / OnEnable mới chạy trước khi lời gọi trả về như Unity
        static void OnBorn(Object o)
        {
            if (!EditorApplication.isPlaying || entries.Count == 0) return;
            var go = o as GameObject ?? (o as Component)?.gameObject;
            if (go == null) return;
            foreach (var t in ActiveTypes())
                foreach (var c in go.GetComponentsInChildren(t, true))
                {
                    if (!(c is MonoBehaviour mb) || mb == null) continue;
                    if (!tracked.TryGetValue(mb.GetInstanceID(), out var tr)) tracked[mb.GetInstanceID()] = tr = new Tracked { mb = mb, id = mb.GetInstanceID() };
                    Adopt(tr);
                }
        }

        // proxy vòng đời: GameObject vừa bật / tắt / bị hủy (gọi đồng bộ trong SetActive / Destroy như Unity)
        static void OnProxyLifecycle(HotMsgProxy p, string message)
        {
            foreach (var mb in p.Targets.ToList())
            {
                if (ReferenceEquals(mb, null) || !tracked.TryGetValue(mb.GetInstanceID(), out var tr) || tr.mine == null) continue;
                if (message == "OnDestroy")
                {
                    tracked.Remove(mb.GetInstanceID());
                    if (tr.on && tr.mine.TryGetValue("OnDisable", out var dis)) { tr.on = false; Call(dis, mb); }
                    if (tr.awake && tr.mine.TryGetValue("OnDestroy", out var des)) Call(des, mb);
                    continue;
                }
                Sync(tr);
            }
        }

        // ---------- PlayerLoop ----------
        static void Hook()
        {
            if (hooked || entries.Count == 0) return;
            var loop = PlayerLoop.GetCurrentPlayerLoop();
            bool e = Insert(ref loop, typeof(UnityEngine.PlayerLoop.EarlyUpdate.ScriptRunDelayedStartupFrame), new PlayerLoopSystem { type = typeof(EarlyStep), updateDelegate = Early });
            bool a = Insert(ref loop, typeof(UnityEngine.PlayerLoop.Update.ScriptRunBehaviourUpdate), new PlayerLoopSystem { type = typeof(UpdateStep), updateDelegate = () => Run("Update") });
            bool b = Insert(ref loop, typeof(UnityEngine.PlayerLoop.PreLateUpdate.ScriptRunBehaviourLateUpdate), new PlayerLoopSystem { type = typeof(LateStep), updateDelegate = () => Run("LateUpdate") });
            bool c = Insert(ref loop, typeof(UnityEngine.PlayerLoop.FixedUpdate.ScriptRunBehaviourFixedUpdate), new PlayerLoopSystem { type = typeof(FixedStep), updateDelegate = () => Run("FixedUpdate") });
            if (!(e || a || b || c)) return;
            PlayerLoop.SetPlayerLoop(loop);
            hooked = true;
            SpawnHook.Install("messages");
            if (SpawnHook.Error != null) Debug.LogWarning("[UnityLab] new Unity messages: could not hook Instantiate / AddComponent (" + SpawnHook.Error + "); objects created in Play get them at the next frame step");
        }

        static void Unhook()
        {
            SpawnHook.Uninstall("messages");
            if (!hooked) return;
            var loop = PlayerLoop.GetCurrentPlayerLoop();
            Remove(ref loop);
            PlayerLoop.SetPlayerLoop(loop);
            hooked = false;
        }

        static bool Insert(ref PlayerLoopSystem sys, Type after, PlayerLoopSystem step)
        {
            if (sys.subSystemList == null) return false;
            var subs = sys.subSystemList.ToList();
            int i = subs.FindIndex(x => x.type == after);
            if (i >= 0)
            {
                if (subs.Any(x => x.type == step.type)) return true;
                subs.Insert(i + 1, step);
                sys.subSystemList = subs.ToArray();
                return true;
            }
            for (int k = 0; k < subs.Count; k++)
            {
                var child = subs[k];
                if (Insert(ref child, after, step)) { subs[k] = child; sys.subSystemList = subs.ToArray(); return true; }
            }
            return false;
        }

        static void Remove(ref PlayerLoopSystem sys)
        {
            if (sys.subSystemList == null) return;
            var mine = new[] { typeof(EarlyStep), typeof(UpdateStep), typeof(LateStep), typeof(FixedStep) };
            var subs = sys.subSystemList.Where(x => !mine.Contains(x.type)).ToList();
            for (int k = 0; k < subs.Count; k++)
            {
                var child = subs[k];
                Remove(ref child);
                subs[k] = child;
            }
            sys.subSystemList = subs.ToArray();
        }

        static void SnapshotTracked()
        {
            stepBuf.Clear();
            foreach (var tr in tracked.Values) stepBuf.Add(tr);
        }

        // đầu khung hình, ngay sau bước Start của Unity: nhận object mới, Start mới (một lần, trước Update đầu), bật / tắt component
        static void Early()
        {
            if (entries.Count == 0 || !EditorApplication.isPlaying) return;
            if (!SpawnHook.Installed || (Time.frameCount % 30) == 0) Discover();
            if (entries.All(e => e.Resolved && e.Dead)) { tracked.Clear(); Unhook(); return; }
            SnapshotTracked();
            for (int i = 0; i < stepBuf.Count; i++)
            {
                var tr = stepBuf[i];
                if (tr.mb == null) { tracked.Remove(tr.id); continue; }
                Sync(tr);
                if (!tr.started && tr.on && tr.mine != null && tr.mine.TryGetValue("Start", out var st)) { tr.started = true; Call(st, tr.mb); }
            }
            stepBuf.Clear();
        }

        static void Run(string phase)
        {
            if (entries.Count == 0 || !EditorApplication.isPlaying) return;
            SnapshotTracked();
            for (int i = 0; i < stepBuf.Count; i++)
            {
                var tr = stepBuf[i];
                var mb = tr.mb;
                if (mb == null || tr.mine == null) continue;
                Sync(tr);
                if (!tr.on || !tr.mine.TryGetValue(phase, out var e)) continue;
                // Unity gọi Start trước Update đầu tiên: object nhận giữa khung hình chờ Start ở đầu khung hình sau
                if (tr.mine.ContainsKey("Start") && !tr.started) continue;
                Call(e, mb);
            }
            stepBuf.Clear();
        }
    }
}
