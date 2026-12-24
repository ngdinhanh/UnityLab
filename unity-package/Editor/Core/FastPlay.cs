// Play nhanh: khi bridge bấm Play, tạm tắt domain reload (Enter Play Mode Options) — vào Play từ ~2,5 s còn ~0,1–0,3 s,
// bản vá nóng / field tạm sống qua Play. Cài đặt của người dùng được trả lại ngay khi đã vào Play (EnteredPlayMode), và cả khi
// domain lỡ nạp lại giữa chừng (static constructor của lớp này) — ProjectSettings/EditorSettings.asset không đổi.
//
// Không reload thì biến static của game giữ giá trị từ lần Play trước (singleton trỏ object đã hủy, bộ đếm chạy tiếp...).
// StaticReset đưa static của code trong Assets/ về như vừa nạp domain, ngay trước khi vào Play:
//   - kiểu không có static constructor: mọi field static về mặc định (đúng như sau reload)
//   - kiểu có static constructor "thuần" (phân tích IL: chỉ cấp phát, gán field của chính nó, gọi hàm thuần của System / vài hàm
//     Unity như Animator.StringToHash, hoặc hàm của game cũng thuần): field về mặc định rồi chạy lại constructor. Field readonly kiểu
//     tham chiếu giữ nguyên object (JIT có thể đã nhúng địa chỉ): collection thì xóa rồi chép nội dung mới vào
//   - static constructor khác (gọi code có tác dụng phụ: đăng ký sự kiện, tạo GameObject...): không đụng (đọc / gán field cũng làm nó
//     chạy ngay), báo tên kiểu + field để AI biết, cần thì play { fresh: true }
// Không reset: code trong Packages/ (Unity và gói ngoài tự lo Enter Play Mode Options), kiểu generic mở, [InitializeOnLoad],
// [ThreadStatic], bridge. Static của chính Unity (Application.logMessageReceived...) không reset được: game phải tự gỡ đăng ký.
// play { fresh: true } để vào Play có domain reload như thường.
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using UnityEditor;
using UnityEditor.Compilation;
using Assembly = System.Reflection.Assembly;

namespace UnityLab
{
    [InitializeOnLoad]
    public static class FastPlay
    {
        const string SavedKey = "UnityLab.FastPlay.Saved"; // "enabled|options" của người dùng trong lúc bridge đang ghi đè

        static FastPlay()
        {
            if (!BridgeServer.ShouldRun()) return;
            EditorApplication.playModeStateChanged += OnState;
            Restore(); // domain nạp lại lúc đang ghi đè (vd. play fresh, biên dịch): trả cài đặt ngay
        }

        static void OnState(PlayModeStateChange s)
        {
            if (s == PlayModeStateChange.ExitingEditMode) UnityEvents.EnsureBaseline();
            if (s == PlayModeStateChange.EnteredPlayMode || s == PlayModeStateChange.EnteredEditMode) Restore();
        }

        static void Restore()
        {
            string saved = SessionState.GetString(SavedKey, "");
            if (saved == "") return;
            SessionState.EraseString(SavedKey);
            var parts = saved.Split('|');
            EditorSettings.enterPlayModeOptionsEnabled = parts[0] == "1";
            EditorSettings.enterPlayModeOptions = (EnterPlayModeOptions)int.Parse(parts[1]);
            string disk = SessionState.GetString(DiskKey, "");
            SessionState.EraseString(DiskKey);
            if (disk != "") WriteDisk(disk);
        }

        // Unity có thể đã ghi giá trị tạm xuống đĩa trong lúc ghi đè (Test Runner gọi SaveAssets trước khi vào Play PlayMode test): trong bộ
        // nhớ đã trả lại nhưng file vẫn giữ "tắt domain reload" tới lần lưu sau; Unity bị tắt ngang (kill) thì file sai luôn (gặp trên Rap).
        // Chụp hai dòng đó trong file lúc ghi đè, trả lại y nguyên khi xong (không suy từ getter: Unity 6 báo enterPlayModeOptionsEnabled
        // khác cách file ghi cho cùng một cài đặt). File nhị phân / không có dòng thì bỏ qua.
        const string DiskKey = "UnityLab.FastPlay.Disk";
        const string SettingsFile = "ProjectSettings/EditorSettings.asset";
        static readonly System.Text.RegularExpressions.Regex EnabledLine = new System.Text.RegularExpressions.Regex(@"(?m)^([ \t]*m_EnterPlayModeOptionsEnabled:[ \t]*)(\d+)");
        static readonly System.Text.RegularExpressions.Regex OptionsLine = new System.Text.RegularExpressions.Regex(@"(?m)^([ \t]*m_EnterPlayModeOptions:[ \t]*)(\d+)");

        static string ReadDisk()
        {
            try
            {
                if (!System.IO.File.Exists(SettingsFile)) return "";
                string t = System.IO.File.ReadAllText(SettingsFile);
                var e = EnabledLine.Match(t);
                var o = OptionsLine.Match(t);
                return e.Success && o.Success ? e.Groups[2].Value + "|" + o.Groups[2].Value : "";
            }
            catch (Exception ex) { LabDebug.Swallow("FastPlay.ReadDisk", ex); return ""; }
        }

        static void WriteDisk(string disk)
        {
            try
            {
                var parts = disk.Split('|');
                string t = System.IO.File.ReadAllText(SettingsFile);
                string n = EnabledLine.Replace(t, m => m.Groups[1].Value + parts[0], 1);
                n = OptionsLine.Replace(n, m => m.Groups[1].Value + parts[1], 1);
                if (n != t) System.IO.File.WriteAllText(SettingsFile, n);
            }
            catch (Exception ex) { LabDebug.Swallow("FastPlay.WriteDisk", ex); }
        }

        static bool ReloadsDomain() =>
            !EditorSettings.enterPlayModeOptionsEnabled || (EditorSettings.enterPlayModeOptions & EnterPlayModeOptions.DisableDomainReload) == 0;

        // gọi ngay trước EditorApplication.isPlaying = true. fresh: vào Play có domain reload (như Unity mặc định).
        // -> ghi chú cho kết quả lệnh play
        public static Dictionary<string, object> Prepare(bool fresh)
        {
            var info = new Dictionary<string, object>();
            if (fresh)
            {
                info["fastPlay"] = false;
                if (!ReloadsDomain()) info["note"] = "the project itself disables domain reload: fresh has no effect";
                return info;
            }
            if (!ReloadsDomain())
            {
                // project tự tắt domain reload: game đã lo static, không reset thêm
                info["fastPlay"] = true;
                info["note"] = "the project disables domain reload itself; statics not reset by UnityLab";
                return info;
            }
            UnityEvents.EnsureBaseline();
            var r = StaticReset.Run();
            foreach (var kv in r) info[kv.Key] = kv.Value;
            SessionState.SetString(SavedKey, (EditorSettings.enterPlayModeOptionsEnabled ? "1" : "0") + "|" + (int)EditorSettings.enterPlayModeOptions);
            SessionState.SetString(DiskKey, ReadDisk());
            EditorSettings.enterPlayModeOptionsEnabled = true;
            EditorSettings.enterPlayModeOptions = EnterPlayModeOptions.DisableDomainReload;
            // nếu vào Play bị hủy (lỗi biên dịch / người dùng hủy), EnteredPlayMode không nổ -> trả cài đặt ở nhịp kế tiếp
            EditorApplication.delayCall += () => { if (!EditorApplication.isPlayingOrWillChangePlaymode) Restore(); };
            info["fastPlay"] = true;
            return info;
        }
    }

    // Đọc cờ "static constructor đã chạy" của một kiểu mà KHÔNG làm nó chạy (đọc field static qua reflection thì làm nó chạy):
    // MonoVTable.initialized (Unity Mono x64: byte ở offset 45, sau klass, gc_descr, domain, type, interface_bitmap, max_interface_id, rank).
    // mono_unity_class_try_get_vtable không tạo vtable mới (chưa có vtable = chưa từng dùng). Lần đầu tự kiểm bằng kiểu đã chạy chắc chắn;
    // sai thì tắt (Works = false), StaticReset quay về cách cũ.
    public static class MonoRuntime
    {
        const string Dll = "mono-2.0-bdwgc";
        [System.Runtime.InteropServices.DllImport(Dll)] static extern IntPtr mono_domain_get();
        [System.Runtime.InteropServices.DllImport(Dll)] static extern IntPtr mono_class_from_mono_type(IntPtr type);
        [System.Runtime.InteropServices.DllImport(Dll)] static extern IntPtr mono_unity_class_try_get_vtable(IntPtr domain, IntPtr klass);
        [System.Runtime.InteropServices.DllImport(Dll)] static extern IntPtr mono_vtable_class(IntPtr vtable);
        const int InitializedOffset = 45, RankOffset = 44;
        static bool? works;

        public static bool Works
        {
            get
            {
                if (works == null)
                {
                    if (IntPtr.Size != 8 || Type.GetType("Mono.Runtime") == null)
                    {
                        works = false;
                        return false;
                    }
                    try
                    {
                        bool beforeTouch = Probe.Touch() == 1 && Read(typeof(Probe)) == true && Read(typeof(Untouched)) == false;
                        if (beforeTouch)
                        {
                            System.Runtime.CompilerServices.RuntimeHelpers.RunClassConstructor(typeof(Untouched).TypeHandle);
                            works = Read(typeof(Untouched)) == true;
                        }
                        else works = false;
                    }
                    catch (Exception ex) { LabDebug.Swallow("FastPlay.MonoRuntimeWorks", ex); works = false; }
                }
                return works.Value;
            }
        }

        static class Probe { public static int V = 1; public static int Touch() => V; }
        static class Untouched { public static int V = Environment.TickCount; }

        static bool? Read(Type t)
        {
            var klass = mono_class_from_mono_type(t.TypeHandle.Value);
            if (klass == IntPtr.Zero) return null;
            var vt = mono_unity_class_try_get_vtable(mono_domain_get(), klass);
            if (vt == IntPtr.Zero) return false;
            if (mono_vtable_class(vt) != klass || System.Runtime.InteropServices.Marshal.ReadByte(vt, RankOffset) != 0) return null;
            return System.Runtime.InteropServices.Marshal.ReadByte(vt, InitializedOffset) != 0;
        }

        // null: không biết
        public static bool? CctorRan(Type t)
        {
            if (!Works) return null;
            try { return Read(t); }
            catch (Exception ex) { LabDebug.Swallow("FastPlay.CctorRan", ex); return null; }
        }
    }

    // Event / delegate static của chính Unity (Application.quitting, SceneManager.sceneLoaded, Camera.onPreCull, Canvas.willRenderCanvases...):
    // domain mới thì không còn handler nào của code game. Play nhanh: gỡ handler có hàm thuộc assembly game, trừ handler đã có lúc nạp domain
    // (đăng ký lúc Editor nạp code, vd. [InitializeOnLoadMethod]: không ai đăng ký lại) và handler do static constructor không chạy lại đăng ký.
    public static class UnityEvents
    {
        static List<FieldInfo> fields;
        static Dictionary<FieldInfo, Delegate[]> baseline;

        // Chụp lười ngay trước lần vào Play đầu tiên của domain (thay vì quét ~40 assembly UnityEngine* sau mỗi lần nạp domain dù không Play).
        // Bỏ qua kiểu chưa từng khởi tạo vtable (CctorRan == false) để GetValue(null) không kích chạy .cctor của các hệ thống Unity chưa dùng.
        public static void EnsureBaseline()
        {
            if (baseline != null) return;
            baseline = new Dictionary<FieldInfo, Delegate[]>();
            foreach (var f in Fields())
            {
                try
                {
                    if (MonoRuntime.CctorRan(f.DeclaringType) == false) continue;
                    var d = f.GetValue(null) as Delegate;
                    if (d != null) baseline[f] = d.GetInvocationList();
                }
                catch (Exception ex) { LabDebug.Swallow("FastPlay.EnsureBaselineField", ex); }
            }
        }

        static List<FieldInfo> Fields()
        {
            if (fields != null) return fields;
            fields = new List<FieldInfo>();
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                string n = asm.GetName().Name;
                if (!n.StartsWith("UnityEngine", StringComparison.Ordinal) || asm.IsDynamic) continue;
                Type[] ts;
                try { ts = asm.GetTypes(); } catch (ReflectionTypeLoadException e) { ts = e.Types.Where(t => t != null).ToArray(); }
                foreach (var t in ts)
                {
                    if (t.ContainsGenericParameters) continue;
                    foreach (var f in t.GetFields(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                        if (!f.IsLiteral && typeof(Delegate).IsAssignableFrom(f.FieldType)) fields.Add(f);
                }
            }
            return fields;
        }

        public static int RemoveGameHandlers(HashSet<Assembly> game, HashSet<MethodBase> keep)
        {
            EnsureBaseline();
            int removed = 0;
            foreach (var f in Fields())
            {
                try
                {
                    if (MonoRuntime.CctorRan(f.DeclaringType) == false) continue;
                    if (!(f.GetValue(null) is Delegate d)) continue;
                    var list = d.GetInvocationList();
                    Delegate[] at = null;
                    baseline?.TryGetValue(f, out at);
                    var kept = list.Where(x =>
                    {
                        var m = x.Method;
                        if (m == null || m.DeclaringType == null || !game.Contains(m.DeclaringType.Assembly)) return true;
                        if (keep.Contains(m)) return true;
                        return at != null && at.Any(b => b.Method == m && ReferenceEquals(b.Target, x.Target));
                    }).ToArray();
                    if (kept.Length == list.Length) continue;
                    removed += list.Length - kept.Length;
                    f.SetValue(null, kept.Length == 0 ? null : Delegate.Combine(kept));
                }
                catch (Exception ex) { LabDebug.Swallow("FastPlay.RemoveGameHandlerField", ex); }
            }
            return removed;
        }
    }

    public static class StaticReset
    {
        // kế hoạch reset theo kiểu, tính một lần cho mỗi domain (code đổi cấu trúc = biên dịch đủ = domain mới)
        class Plan
        {
            public Type Type;
            public bool HasCctor, Pure;       // Pure: static constructor chạy lại không tác dụng phụ
            public FieldInfo[] ToDefault;     // về mặc định (kiểu không thuần: chỉ field static constructor không gán)
            public FieldInfo[] KeepIdentity;  // readonly kiểu tham chiếu do cctor gán: giữ object cũ, chép nội dung collection
            public string[] Skipped;          // field do cctor không thuần gán: không reset được
            public string Reason;             // vì sao không thuần
            public FieldInfo[] Foreign = new FieldInfo[0];      // kiểu không thuần: field kiểu khác static constructor của nó ghi
            public MethodBase[] Handlers = new MethodBase[0];   // kiểu không thuần: handler static constructor của nó đăng ký
            public FieldInfo[] LoadForeign = new FieldInfo[0];  // field kiểu khác mà hàm [InitializeOnLoadMethod] / [DidReloadScripts] ghi
            public MethodBase[] LoadHandlers = new MethodBase[0]; // handler mà hàm đó đăng ký
        }

        static List<Plan> plans;
        static int analyzedTypes, closedGenerics;
        static double analyzeMs;

        public static Dictionary<string, object> Run()
        {
            var sw = Stopwatch.StartNew();
            if (plans == null) Analyze();
            int fields = 0, cctors = 0, kept = 0, types = 0, fresh = 0;
            var notReset = new List<string>();
            var errors = new List<string>();
            // static constructor không thuần đã chạy sẽ KHÔNG chạy lại: tác dụng phụ của nó (đăng ký handler vào event của kiểu khác, ghi field
            // kiểu khác) phải còn nguyên như sau lần chạy đó, nếu không trạng thái lệch với domain mới (Localization đăng ký LocalizationIO.sheetChanged)
            var keepFields = new HashSet<FieldInfo>();
            var keepHandlers = new HashSet<MethodBase>();
            foreach (var p in plans)
                if (p.HasCctor && !p.Pure && MonoRuntime.CctorRan(p.Type) == true)
                {
                    foreach (var f in p.Foreign) keepFields.Add(f);
                    foreach (var h in p.Handlers) keepHandlers.Add(h);
                }
            foreach (var p in plans)
            {
                foreach (var f in p.LoadForeign) keepFields.Add(f);
                foreach (var h in p.LoadHandlers) keepHandlers.Add(h);
            }
            int unityHandlers = 0;
            foreach (var p in plans)
            {
                try
                {
                    // static constructor chưa chạy lần nào: kiểu còn nguyên như sau khi nạp domain, để runtime tự chạy lúc Play như thường
                    bool? ran = p.HasCctor ? MonoRuntime.CctorRan(p.Type) : null;
                    if (ran == false) { fresh++; continue; }
                    bool unknown = p.HasCctor && ran == null; // không đọc được cờ (Mono khác): như bản trước, kiểu không thuần thì không đụng
                    if (p.HasCctor && !p.Pure && unknown)
                    {
                        notReset.Add(p.Type.FullName + " (" + string.Join(", ", p.Skipped.Concat(p.ToDefault.Select(x => x.Name)).Distinct()) + ")" + (p.Reason != null ? " · " + p.Reason : ""));
                        continue;
                    }
                    bool touched = false;
                    foreach (var f in p.ToDefault)
                    {
                        if (typeof(Delegate).IsAssignableFrom(f.FieldType))
                        {
                            // event / delegate: về rỗng, trừ handler do static constructor không chạy lại đăng ký
                            var d = f.GetValue(null) as Delegate;
                            if (d == null) continue;
                            f.SetValue(null, Delegate.Combine(d.GetInvocationList().Where(x => keepHandlers.Contains(x.Method)).ToArray()));
                        }
                        else if (keepFields.Contains(f)) continue;
                        else f.SetValue(null, f.FieldType.IsValueType ? Activator.CreateInstance(f.FieldType) : null);
                        fields++; touched = true;
                    }
                    if (p.HasCctor && p.Pure)
                    {
                        var old = p.KeepIdentity.Select(f => f.GetValue(null)).ToArray();
                        p.Type.TypeInitializer.Invoke(null, null);
                        for (int i = 0; i < p.KeepIdentity.Length; i++)
                        {
                            var f = p.KeepIdentity[i];
                            var now = f.GetValue(null);
                            if (old[i] == null || ReferenceEquals(old[i], now)) continue;
                            if (now != null && now.GetType() == old[i].GetType()) CopyContents(now, old[i]);
                            f.SetValue(null, old[i]);
                            kept++;
                        }
                        cctors++;
                        touched = true;
                    }
                    if (p.Skipped.Length > 0) notReset.Add(p.Type.FullName + " (" + string.Join(", ", p.Skipped) + ")" + (p.Reason != null ? " · " + p.Reason : ""));
                    if (touched) types++;
                }
                catch (Exception e)
                {
                    var inner = e is TargetInvocationException t && t.InnerException != null ? t.InnerException : e;
                    errors.Add(p.Type.FullName + ": " + inner.GetType().Name + ": " + inner.Message);
                }
            }
            try { unityHandlers = UnityEvents.RemoveGameHandlers(gameAssemblies, keepHandlers); }
            catch (Exception e) { errors.Add("Unity events: " + e.GetType().Name + ": " + e.Message); }
            var r = new Dictionary<string, object>
            {
                ["staticsReset"] = new Dictionary<string, object>
                {
                    ["unityHandlersRemoved"] = unityHandlers,
                    ["types"] = types, ["fields"] = fields, ["cctorsRerun"] = cctors, ["collectionsRefilled"] = kept, ["untouched"] = fresh,
                    ["ms"] = (int)sw.ElapsedMilliseconds, ["analyzedTypes"] = analyzedTypes, ["closedGenerics"] = closedGenerics, ["analyzeMs"] = (int)analyzeMs, ["cctorFlag"] = MonoRuntime.Works,
                },
            };
            if (notReset.Count > 0) r["staticsNotReset"] = notReset.Take(20).Cast<object>().ToList();
            if (notReset.Count > 20) r["staticsNotResetMore"] = notReset.Count - 20;
            if (errors.Count > 0) r["staticsErrors"] = errors.Take(10).Cast<object>().ToList();
            return r;
        }

        // nội dung collection fresh -> old (cùng kiểu): Array 1D, IList, IDictionary, Queue, Stack, hoặc ICollection<T> (HashSet...)
        static void CopyContents(object fresh, object old)
        {
            if (old is Array oa && fresh is Array fa && oa.Rank == 1 && fa.Rank == 1 && oa.Length == fa.Length) { Array.Copy(fa, oa, oa.Length); return; }
            if (old is IList ol && fresh is IList fl && !ol.IsFixedSize && !ol.IsReadOnly) { ol.Clear(); foreach (var x in fl) ol.Add(x); return; }
            if (old is IDictionary od && fresh is IDictionary fd && !od.IsReadOnly) { od.Clear(); foreach (DictionaryEntry e in fd) od[e.Key] = e.Value; return; }
            var t = old.GetType();
            var clear = t.GetMethod("Clear", Type.EmptyTypes);
            if (clear == null || !(fresh is IEnumerable fe)) return;
            var add = t.GetMethods().FirstOrDefault(m => m.Name == "Add" && m.GetParameters().Length == 1);
            if (add != null) { clear.Invoke(old, null); foreach (var x in fe) add.Invoke(old, new[] { x }); return; }
            var enqueue = t.GetMethods().FirstOrDefault(m => m.Name == "Enqueue" && m.GetParameters().Length == 1);
            if (enqueue != null) { clear.Invoke(old, null); foreach (var x in fe) enqueue.Invoke(old, new[] { x }); return; }
            var push = t.GetMethods().FirstOrDefault(m => m.Name == "Push" && m.GetParameters().Length == 1);
            if (push != null)
            {
                clear.Invoke(old, null);
                var items = new List<object>();
                foreach (var x in fe) items.Add(x);
                for (int i = items.Count - 1; i >= 0; i--) push.Invoke(old, new[] { items[i] });
            }
            // kiểu khác (object cấu hình...): giữ object cũ, không chép được nội dung
        }

        // ---------- phân tích ----------

        static HashSet<Assembly> gameAssemblies;

        static void Analyze()
        {
            var sw = Stopwatch.StartNew();
            plans = new List<Plan>();
            analyzedTypes = 0; closedGenerics = 0;
            gameAssemblies = GameAssemblies();
            // tra sẵn mọi hàm [InitializeOnLoadMethod] / [DidReloadScripts] qua TypeCache C++ gốc (<0,1 ms thay vì reflection từng type)
            var loadMethodsByType = new Dictionary<Type, List<MethodInfo>>();
            void IndexLoadAttr<TAttr>() where TAttr : Attribute
            {
                foreach (var m in TypeCache.GetMethodsWithAttribute<TAttr>())
                {
                    if (!m.IsStatic || m.DeclaringType == null) continue;
                    if (!loadMethodsByType.TryGetValue(m.DeclaringType, out var list)) loadMethodsByType[m.DeclaringType] = list = new List<MethodInfo>();
                    if (!list.Contains(m)) list.Add(m);
                }
            }
            IndexLoadAttr<InitializeOnLoadMethodAttribute>();
            IndexLoadAttr<UnityEditor.Callbacks.DidReloadScripts>();
            var seenTypes = new HashSet<Type>();
            foreach (var asm in gameAssemblies)
            {
                Type[] types;
                try { types = asm.GetTypes(); } catch (ReflectionTypeLoadException e) { types = e.Types.Where(t => t != null).ToArray(); }
                // kiểu generic đóng trong chuỗi kiểu cha (class ConfigManager : Singleton<ConfigManager>): GetTypes() không có, static của
                // nó (instance của singleton) lại là của từng kiểu đóng
                var closed = new HashSet<Type>();
                foreach (var t in types)
                    for (var b = t.BaseType; b != null && b != typeof(object); b = b.BaseType)
                        if (b.IsGenericType && !b.ContainsGenericParameters && (gameAssemblies.Contains(b.Assembly) || IsPackageCode(b.Assembly))) closed.Add(b);
                foreach (var t in types.Concat(closed))
                {
                    if (!seenTypes.Add(t)) continue;
                    if (closed.Contains(t)) closedGenerics++;
                    if (t.ContainsGenericParameters || t.IsEnum || t.IsInterface) continue;
                    if (t.IsDefined(typeof(InitializeOnLoadAttribute), false)) continue;
                    var fs = t.GetFields(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)
                        .Where(f => !f.IsLiteral && !f.IsDefined(typeof(ThreadStaticAttribute), false)).ToArray();
                    if (fs.Length == 0) continue;
                    analyzedTypes++;
                    var cctor = t.TypeInitializer;
                    var plan = new Plan { Type = t, HasCctor = cctor != null, KeepIdentity = new FieldInfo[0], Skipped = new string[0] };
                    // hàm Editor gọi lúc nạp code ([InitializeOnLoadMethod], [DidReloadScripts]): domain mới thì chạy lại, Play nhanh thì không ->
                    // field nó gán là trạng thái Editor (Feel MMExecutionOrderAttribute), giữ; handler / field kiểu khác nó đăng ký cũng giữ
                    var load = new Scan { Owner = t };
                    if (loadMethodsByType.TryGetValue(t, out var lms))
                        foreach (var lm in lms) Walk(lm, load, 0);
                    plan.LoadForeign = load.Foreign.ToArray();
                    plan.LoadHandlers = load.Handlers.ToArray();
                    var loadKeep = load.Stored;
                    if (cctor == null)
                    {
                        plan.ToDefault = fs.Where(f => !f.IsInitOnly && !loadKeep.Contains(f)).ToArray();
                    }
                    else
                    {
                        var scan = new Scan { Owner = t };
                        Walk(cctor, scan, 0);
                        plan.Pure = scan.Reason == null;
                        plan.Reason = scan.Reason;
                        if (plan.Pure)
                        {
                            plan.ToDefault = fs.Where(f => !f.IsInitOnly && !loadKeep.Contains(f)).ToArray();
                            plan.KeepIdentity = fs.Where(f => f.IsInitOnly && !f.FieldType.IsValueType).ToArray();
                        }
                        else
                        {
                            // không thuần: field nó KHÔNG gán thì sau reload là mặc định -> reset được (chỉ khi cctor đã chạy, xem Run);
                            // không biết đủ field nó gán (gọi qua delegate / quá sâu) thì không đụng gì
                            plan.ToDefault = scan.Complete ? fs.Where(f => !f.IsInitOnly && !scan.Stored.Contains(f) && !loadKeep.Contains(f)).ToArray() : new FieldInfo[0];
                            plan.Foreign = scan.Foreign.ToArray();
                            plan.Handlers = scan.Handlers.ToArray();
                            plan.Skipped = fs.Where(f => (!scan.Complete || scan.Stored.Contains(f)) && (!f.IsInitOnly || IsCollection(f.FieldType))).Select(f => f.Name).ToArray();
                        }
                    }
                    if (plan.ToDefault.Length > 0 || plan.HasCctor && plan.Pure || plan.Skipped.Length > 0 || plan.LoadForeign.Length > 0 || plan.LoadHandlers.Length > 0) plans.Add(plan);
                }
            }
            analyzeMs = sw.Elapsed.TotalMilliseconds;
        }

        static bool IsCollection(Type t) => typeof(ICollection).IsAssignableFrom(t) || t.GetInterfaces().Any(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(ICollection<>));

        // assembly của người chơi biên dịch từ code trong Assets/ (không phải Packages/, không phải test, không phải bridge)
        static HashSet<Assembly> GameAssemblies()
        {
            var names = new HashSet<string>();
            foreach (var a in CompilationPipeline.GetAssemblies(AssembliesType.PlayerWithoutTestAssemblies))
            {
                if (a.name.StartsWith("UnityLab", StringComparison.Ordinal)) continue;
                if (a.sourceFiles.Length > 0 && a.sourceFiles.All(f => f.StartsWith("Packages/", StringComparison.Ordinal))) continue;
                names.Add(a.name);
            }
            return new HashSet<Assembly>(AppDomain.CurrentDomain.GetAssemblies().Where(x => names.Contains(x.GetName().Name)));
        }

        // ---------- IL: hàm "thuần" (chạy lại không gây tác dụng phụ ngoài field static của chính kiểu đó) ----------

        static readonly Dictionary<short, OpCode> Ops = typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static)
            .Select(f => (OpCode)f.GetValue(null)).GroupBy(o => o.Value).ToDictionary(g => g.Key, g => g.First());

        static readonly HashSet<string> PureNamespaces = new HashSet<string>(StringComparer.Ordinal) { "System", "System.Collections", "System.Collections.Generic", "System.Collections.Concurrent", "System.Collections.ObjectModel",
            "System.Text", "System.Text.RegularExpressions", "System.Linq", "System.Globalization" };
        static readonly HashSet<string> PureSystemTypesBlock = new HashSet<string>(StringComparer.Ordinal)
        {
            "System.Environment", "System.Console", "System.GC", "System.AppDomain", "System.Activator",
            "System.Random", "System.TimeZoneInfo", "System.Buffer", "System.Runtime.InteropServices.Marshal"
        };
        static readonly HashSet<string> PureUnity = new HashSet<string> {
            "UnityEngine.Animator.StringToHash", "UnityEngine.Shader.PropertyToID", "UnityEngine.LayerMask.NameToLayer", "UnityEngine.LayerMask.GetMask",
            "UnityEngine.Mathf.*", "UnityEngine.Vector2.*", "UnityEngine.Vector3.*", "UnityEngine.Vector4.*", "UnityEngine.Vector2Int.*", "UnityEngine.Vector3Int.*",
            "UnityEngine.Quaternion.*", "UnityEngine.Color.*", "UnityEngine.Color32.*", "UnityEngine.Rect.*", "UnityEngine.Bounds.*", "UnityEngine.Matrix4x4.*",
            "UnityEngine.AnimationCurve..ctor", "UnityEngine.Keyframe..ctor", "UnityEngine.WaitForSeconds..ctor", "UnityEngine.WaitForEndOfFrame..ctor",
            "UnityEngine.WaitForFixedUpdate..ctor", "UnityEngine.WaitForSecondsRealtime..ctor", "UnityEngine.Gradient..ctor",
            "UnityEngine.Resources.Load", "UnityEngine.Application.get_isPlaying", "UnityEngine.Application.get_isEditor", "UnityEngine.Application.get_platform",
        };

        // đọc metadata qua reflection (tên, attribute, tìm thành viên): không tác dụng phụ. Invoke / InvokeMember / SetValue / Activator thì không
        static readonly string[] ReflectionReads = { "get_", "GetType", "GetMethod", "GetField", "GetProperty", "GetCustomAttribute", "IsDefined", "GetTypeFromHandle", "GetMethodFromHandle", "GetFieldFromHandle" };

        static bool PureExternal(MethodBase m)
        {
            var t = m.DeclaringType;
            if (t == null) return false;
            if (t.FullName == "System.Runtime.CompilerServices.RuntimeHelpers")
                return m.Name == "InitializeArray" || m.Name == "GetHashCode";
            if (t == typeof(Type) || t.Namespace == "System.Reflection")
            {
                if (m.Name == "InvokeMember" || m.Name == "Invoke" || m.Name.StartsWith("Set", StringComparison.Ordinal)) return false;
                return ReflectionReads.Any(p => m.Name.StartsWith(p, StringComparison.Ordinal));
            }
            if (m.IsConstructor && (t.Namespace == "UnityEngine.Events" || t.Namespace == "System.Timers")) return true; // UnityEvent, Timer chưa Start: chỉ cấp phát
            if (t.IsSubclassOf(typeof(Delegate)) || t == typeof(Delegate) || t == typeof(MulticastDelegate)) return m.IsConstructor; // tạo delegate: được; Invoke: không
            string ns = t.Namespace ?? "";
            if (ns == "UnityEngine")
                return PureUnity.Contains(t.FullName + "." + m.Name) || PureUnity.Contains(t.FullName + ".*");
            if (PureNamespaces.Contains(ns))
            {
                if (PureSystemTypesBlock.Contains(t.FullName)) return false;
                if (m.Name == "InvokeMember" || m.Name == "RunClassConstructor") return false;
                return true;
            }
            return false;
        }

        class Scan
        {
            public Type Owner;
            public readonly HashSet<FieldInfo> Stored = new HashSet<FieldInfo>(); // field static của Owner mà static constructor (và hàm nó gọi) gán
            public readonly HashSet<MethodBase> Seen = new HashSet<MethodBase>();
            public string Reason;        // lý do không thuần đầu tiên (null: thuần)
            public bool Complete = true; // biết đủ mọi field được gán
            public void Impure(string why) { if (Reason == null) Reason = why; }
            public readonly HashSet<FieldInfo> Foreign = new HashSet<FieldInfo>();   // field static của kiểu KHÁC mà nó ghi (vd. backing field event += )
            public readonly HashSet<MethodBase> Handlers = new HashSet<MethodBase>(); // hàm nó lấy địa chỉ (ldftn): handler nó đăng ký vào event
        }

        static readonly Dictionary<Assembly, bool> packageCode = new Dictionary<Assembly, bool>();
        static bool IsPackageCode(Assembly a)
        {
            if (packageCode.TryGetValue(a, out var v)) return v;
            string n = a.GetName().Name;
            v = !(n == "mscorlib" || n == "netstandard" || n.StartsWith("System", StringComparison.Ordinal) || n.StartsWith("Mono.", StringComparison.Ordinal)
                  || n.StartsWith("UnityEngine", StringComparison.Ordinal) || n.StartsWith("UnityEditor", StringComparison.Ordinal) || a.IsDynamic);
            return packageCode[a] = v;
        }

        static string Name(MethodBase m) => (m.DeclaringType != null ? m.DeclaringType.Name + "." : "") + m.Name;

        // quét IL của m (đệ quy vào hàm của game, tối đa 6 tầng): gán static của kiểu khác, gọi hàm không thuần -> không thuần (vẫn quét tiếp
        // để biết đủ field của Owner được gán)
        static void Walk(MethodBase m, Scan sc, int depth)
        {
            if (!sc.Seen.Add(m)) return;
            if (depth > 6) { sc.Impure("call chain too deep: " + Name(m)); sc.Complete = false; return; }
            MethodBody body;
            try { body = m.GetMethodBody(); } catch { body = null; }
            // không có IL: abstract / interface / extern. Gọi qua interface vào code game hiếm khi gán static của Owner (thường là private):
            // coi là không thuần nhưng vẫn biết đủ field được gán
            if (body == null) { sc.Impure("calls " + Name(m)); return; }
            var il = body.GetILAsByteArray();
            if (il == null) { sc.Impure("calls " + Name(m)); return; }
            var mod = m.Module;
            Type[] targs = m.DeclaringType != null && m.DeclaringType.IsGenericType ? m.DeclaringType.GetGenericArguments() : null;
            Type[] margs = m.IsGenericMethod ? m.GetGenericArguments() : null;
            for (int i = 0; i < il.Length;)
            {
                short code = il[i++];
                if (code == 0xFE) code = unchecked((short)(0xFE00 | il[i++]));
                if (!Ops.TryGetValue(code, out var op)) { sc.Impure("unknown IL in " + Name(m)); sc.Complete = false; return; }
                int token = 0;
                switch (op.OperandType)
                {
                    case OperandType.InlineNone: break;
                    case OperandType.ShortInlineBrTarget: case OperandType.ShortInlineI: case OperandType.ShortInlineVar: i += 1; break;
                    case OperandType.InlineVar: i += 2; break;
                    case OperandType.InlineI8: case OperandType.InlineR: i += 8; break;
                    case OperandType.InlineSwitch: { int n = BitConverter.ToInt32(il, i); i += 4 + 4 * n; break; }
                    default: token = BitConverter.ToInt32(il, i); i += 4; break; // InlineMethod, InlineField, InlineType, InlineTok, InlineString, InlineSig, InlineI, InlineBrTarget, ShortInlineR
                }
                if (op == OpCodes.Stsfld || op == OpCodes.Ldsflda)
                {
                    FieldInfo f;
                    try { f = mod.ResolveField(token, targs, margs); } catch (Exception ex) { LabDebug.Swallow("FastPlay.ResolveField", ex); sc.Impure("unresolved field in " + Name(m)); sc.Complete = false; continue; }
                    if (f.DeclaringType == sc.Owner) sc.Stored.Add(f); // ldsflda: lấy địa chỉ để ghi qua ref -> coi như gán
                    else if (op == OpCodes.Stsfld) { sc.Impure("writes static " + f.DeclaringType?.Name + "." + f.Name); sc.Foreign.Add(f); }
                    else
                    {
                        sc.Impure("takes address of external static " + f.DeclaringType?.Name + "." + f.Name);
                        if (typeof(Delegate).IsAssignableFrom(f.FieldType)) sc.Foreign.Add(f); // event += (Interlocked.CompareExchange(ref field...))
                    }
                }
                else if (op == OpCodes.Ldsfld)
                {
                    FieldInfo f;
                    try { f = mod.ResolveField(token, targs, margs); } catch (Exception ex) { LabDebug.Swallow("FastPlay.ResolveLdsfld", ex); sc.Impure("unresolved field in " + Name(m)); sc.Complete = false; continue; }
                    if (f.DeclaringType != null && f.DeclaringType != sc.Owner
                        && (gameAssemblies.Contains(f.DeclaringType.Assembly) || IsPackageCode(f.DeclaringType.Assembly))
                        && (IsCollection(f.FieldType) || (!f.IsInitOnly && !f.FieldType.IsValueType && f.FieldType != typeof(string))))
                    {
                        sc.Impure("reads mutable external static " + f.DeclaringType.Name + "." + f.Name);
                    }
                }
                else if (op == OpCodes.Ldftn || op == OpCodes.Ldvirtftn)
                {
                    try { var h = mod.ResolveMethod(token, targs, margs); if (h != null) sc.Handlers.Add(h); }
                    catch (Exception ex) { LabDebug.Swallow("FastPlay.ResolveLdftn", ex); }
                }
                else if (op == OpCodes.Call || op == OpCodes.Callvirt || op == OpCodes.Newobj)
                {
                    MethodBase callee;
                    try { callee = mod.ResolveMethod(token, targs, margs); } catch (Exception ex) { LabDebug.Swallow("FastPlay.ResolveMethod", ex); sc.Impure("unresolved call in " + Name(m)); sc.Complete = false; continue; }
                    // hàm của game hoặc của package (không phải UnityEngine / UnityEditor / thư viện .NET): xem thân nó, cùng luật
                    if (gameAssemblies.Contains(callee.Module.Assembly) || IsPackageCode(callee.Module.Assembly)) Walk(callee, sc, depth + 1);
                    else if (!PureExternal(callee))
                    {
                        // gọi delegate (Invoke): thường là báo sự kiện cho nơi khác, hiếm khi gán static của Owner -> không thuần, vẫn biết đủ field
                        sc.Impure("calls " + Name(callee));
                    }
                }
                else if (op == OpCodes.Calli) { sc.Impure("calli in " + Name(m)); sc.Complete = false; }
            }
        }
    }
}
