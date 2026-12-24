// Field mới thêm bằng vá nóng (giá trị ở bảng phụ HotFields) hiện và sửa được trong Inspector cho tới lần biên dịch đủ: daemon sinh cho
// mỗi field mới Unity serialize (public / [SerializeField] của MonoBehaviour / ScriptableObject) một hàm đọc và một hàm ghi trong bản vá
// (đọc lần đầu chạy khởi tạo đúng như code đọc nó). Ô vẽ ngay dưới component trong cửa sổ Inspector (chèn vào cây UI Toolkit của
// InspectorWindow, chạy cho cả editor IMGUI lẫn UI Toolkit). Giá trị chưa lưu vào scene / prefab tới lần biên dịch đủ (Unity chưa biết field).
// Instantiate: chép giá trị field mới từ bản gốc sang bản sao (như Unity chép field serialize), qua SpawnHook.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using UnityEditor;
using UnityEditor.UIElements;
using UnityEngine;
using UnityEngine.UIElements;
using Object = UnityEngine.Object;

namespace UnityLab
{
    // Không gắn [InitializeOnLoad] / update vô điều kiện: chỉ đăng ký Tick khi thật sự có field mới của bản vá trong Editor có giao diện
    public static class HotInspector
    {
        sealed class Entry
        {
            public string Type, Name, Header, Tooltip;
            public Type FieldType;
            public float RangeMin, RangeMax;
            public bool HasRange, Hide;
            public Func<object, object> Read;
            public Action<object, object> Write;
        }

        static readonly Dictionary<string, List<Entry>> ByAsm = new Dictionary<string, List<Entry>>();
        static Dictionary<Type, List<Entry>> byType;  // kiểu runtime -> field mới của nó và các kiểu cha (dựng lại khi đăng ký đổi)
        static double next;
        static bool ticking;
        static PropertyInfo editorProp;
        const string Mark = "unitylab-hotfields";

        static bool Any => ByAsm.Values.Any(l => l.Count > 0);

        // bản vá của assembly vừa nạp (cả lúc áp lại sau domain reload): fields = danh sách daemon gửi (có thể null)
        public static void Register(string assembly, Assembly patch, List<object> fields)
        {
            var list = new List<Entry>();
            foreach (Dictionary<string, object> f in fields ?? new List<object>())
            {
                try
                {
                    var holder = patch.GetType((string)f["holder"], true);
                    var read = holder.GetMethod((string)f["read"], BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                    var write = holder.GetMethod((string)f["write"], BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                    if (read == null || write == null) continue;
                    HotPatch.ActiveBackend.SkipVisibility(read);
                    HotPatch.ActiveBackend.SkipVisibility(write);
                    object rminObj = null, rmaxObj = null;
                    bool hasRange = f.TryGetValue("rangeMin", out rminObj) && rminObj != null && f.TryGetValue("rangeMax", out rmaxObj) && rmaxObj != null;
                    list.Add(new Entry
                    {
                        Type = (string)f["type"], Name = (string)f["name"],
                        Header = f.TryGetValue("header", out var hv) && hv is string hs ? hs : null,
                        Tooltip = f.TryGetValue("tooltip", out var tv) && tv is string ts ? ts : null,
                        HasRange = hasRange,
                        RangeMin = hasRange ? Convert.ToSingle(rminObj, System.Globalization.CultureInfo.InvariantCulture) : 0f,
                        RangeMax = hasRange ? Convert.ToSingle(rmaxObj, System.Globalization.CultureInfo.InvariantCulture) : 0f,
                        Hide = f.TryGetValue("hide", out var hdv) && hdv is bool hdb && hdb,
                        FieldType = f.TryGetValue("fieldType", out var ft) && ft is string fts ? System.Type.GetType(fts, false) : null,
                        Read = o => read.Invoke(null, new[] { o }),
                        Write = (o, v) => write.Invoke(null, new[] { o, v }),
                    });
                }
                catch (Exception e) { Debug.LogWarning("[UnityLab] new field " + f["name"] + " cannot be shown in the Inspector: " + e.Message); }
            }
            ByAsm[assembly] = list;
            byType = null;
            SpawnHook.Cloned = OnCloned;
            // Instantiate (cả lúc không Play: Unity chép field serialize mọi lúc) -> chép field mới sang bản sao
            if (Any)
            {
                SpawnHook.Install("fields");
                if (!Application.isBatchMode && !ticking) { ticking = true; EditorApplication.update += Tick; }
            }
            else
            {
                SpawnHook.Uninstall("fields");
                if (ticking) { ticking = false; EditorApplication.update -= Tick; }
            }
        }

        public static void Clear(string assembly)
        {
            if (ByAsm.Remove(assembly)) byType = null;
            if (!Any)
            {
                SpawnHook.Uninstall("fields");
                if (ticking) { ticking = false; EditorApplication.update -= Tick; }
                RemoveAllContainers();
            }
        }

        static void RemoveAllContainers()
        {
            try
            {
                var windowType = typeof(Editor).Assembly.GetType("UnityEditor.InspectorWindow");
                if (windowType == null) return;
                foreach (EditorWindow w in Resources.FindObjectsOfTypeAll(windowType))
                {
                    var root = w.rootVisualElement;
                    if (root == null) continue;
                    foreach (var box in root.Query<IMGUIContainer>(Mark).ToList())
                        box.RemoveFromHierarchy();
                }
            }
            catch (Exception ex) { LabDebug.Swallow("HotInspector.RemoveAllContainers", ex); }
        }

        static List<Entry> For(Type t)
        {
            if (byType == null) byType = new Dictionary<Type, List<Entry>>();
            if (byType.TryGetValue(t, out var l)) return l;
            l = new List<Entry>();
            for (var b = t; b != null && b != typeof(MonoBehaviour) && b != typeof(ScriptableObject); b = b.BaseType)
            {
                string name = b.FullName;
                l.InsertRange(0, ByAsm.Values.SelectMany(x => x).Where(e => e.Type == name));
            }
            return byType[t] = l;
        }

        // field mới của object (tên = giá trị): selftest / công cụ đọc
        public static List<string> Describe(Object o)
        {
            var list = new List<string>();
            if (o == null) return list;
            foreach (var e in For(o.GetType()))
                try { list.Add(e.Name + "=" + e.Read(o)); } catch (Exception ex) { list.Add(e.Name + "=error: " + (ex.InnerException ?? ex).Message); }
            return list;
        }

        // ---------- Instantiate: chép field mới sang bản sao ----------
        static void OnCloned(Object original, Object clone)
        {
            if (!Any || original == null || clone == null) return;
            try
            {
                Component[] a, b;
                if (original is GameObject og && clone is GameObject cg) { a = og.GetComponentsInChildren<Component>(true); b = cg.GetComponentsInChildren<Component>(true); }
                else if (original is Component oc && clone is Component cc) { a = oc.gameObject.GetComponentsInChildren<Component>(true); b = cc.gameObject.GetComponentsInChildren<Component>(true); }
                else { Copy(original, clone); return; }
                if (a.Length != b.Length) return;
                for (int i = 0; i < a.Length; i++)
                    if (a[i] != null && b[i] != null && a[i].GetType() == b[i].GetType()) Copy(a[i], b[i]);
            }
            catch (Exception e) { Debug.LogWarning("[UnityLab] copying new fields to an Instantiated object failed: " + e.Message); }
        }

        static void Copy(Object from, Object to)
        {
            foreach (var e in For(from.GetType()))
                try { e.Write(to, e.Read(from)); }
                catch (Exception ex) { Debug.LogWarning($"[UnityLab] new field {e.Name}: copying it to the Instantiated object failed: {(ex.InnerException ?? ex).Message}"); }
        }

        // ---------- Inspector ----------
        static void Tick()
        {
            if (EditorApplication.timeSinceStartup < next) return;
            next = EditorApplication.timeSinceStartup + 0.3;
            if (!Any) return;
            var windowType = typeof(Editor).Assembly.GetType("UnityEditor.InspectorWindow");
            if (windowType == null) return;
            if (editorProp == null) editorProp = typeof(InspectorElement).GetProperty("editor", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (editorProp == null) return;
            foreach (EditorWindow w in Resources.FindObjectsOfTypeAll(windowType))
            {
                var root = w.rootVisualElement;
                if (root == null) continue;
                root.Query<InspectorElement>().ForEach(ie =>
                {
                    if (!(editorProp.GetValue(ie) is Editor ed) || ed.target == null || For(ed.target.GetType()).Count == 0) return;
                    var parent = ie.parent;
                    if (parent == null || parent.Q<IMGUIContainer>(Mark) != null) return;
                    var box = new IMGUIContainer(() => Draw(ie)) { name = Mark };
                    box.style.marginLeft = 15;
                    box.style.marginRight = 4;
                    box.style.marginBottom = 4;
                    parent.Insert(parent.IndexOf(ie) + 1, box);
                });
            }
        }

        static void Draw(InspectorElement ie)
        {
            if (!(editorProp.GetValue(ie) is Editor ed) || ed.targets == null || ed.target == null) return;
            var entries = For(ed.target.GetType());
            if (entries.Count == 0) return;
            EditorGUILayout.LabelField(new GUIContent("New fields (hot reload)", "Added by a hot patch: kept until the next full compile, not saved to the scene / prefab before that"), EditorStyles.miniBoldLabel);
            foreach (var e in entries)
            {
                if (e.Hide) continue;
                if (!string.IsNullOrEmpty(e.Header))
                {
                    EditorGUILayout.Space(4);
                    EditorGUILayout.LabelField(e.Header, EditorStyles.boldLabel);
                }
                object v;
                try { v = e.Read(ed.target); }
                catch (Exception ex) { EditorGUILayout.LabelField(ObjectNames.NicifyVariableName(e.Name), "error: " + (ex.InnerException ?? ex).Message); continue; }
                EditorGUI.BeginChangeCheck();
                var label = new GUIContent(ObjectNames.NicifyVariableName(e.Name), e.Tooltip ?? "");
                var nv = Field(label, e.FieldType ?? v?.GetType(), v, e, out bool editable);
                if (EditorGUI.EndChangeCheck() && editable)
                    foreach (var t in ed.targets)
                        try { e.Write(t, nv); } catch (Exception ex) { Debug.LogWarning($"[UnityLab] setting new field {e.Name} failed: {(ex.InnerException ?? ex).Message}"); }
            }
        }

        static object Field(GUIContent label, Type t, object v, Entry e, out bool editable)
        {
            editable = true;
            if (t == typeof(int)) return e.HasRange ? EditorGUILayout.IntSlider(label, (int)v, Mathf.RoundToInt(e.RangeMin), Mathf.RoundToInt(e.RangeMax)) : EditorGUILayout.IntField(label, (int)v);
            if (t == typeof(long)) return EditorGUILayout.LongField(label, (long)v);
            if (t == typeof(float)) return e.HasRange ? EditorGUILayout.Slider(label, (float)v, e.RangeMin, e.RangeMax) : EditorGUILayout.FloatField(label, (float)v);
            if (t == typeof(double)) return EditorGUILayout.DoubleField(label, (double)v);
            if (t == typeof(bool)) return EditorGUILayout.Toggle(label, (bool)v);
            if (t == typeof(string)) return EditorGUILayout.TextField(label, (string)v ?? "");
            if (t == typeof(Vector2)) return EditorGUILayout.Vector2Field(label, (Vector2)v);
            if (t == typeof(Vector3)) return EditorGUILayout.Vector3Field(label, (Vector3)v);
            if (t == typeof(Vector4)) return EditorGUILayout.Vector4Field(label, (Vector4)v);
            if (t == typeof(Vector2Int)) return EditorGUILayout.Vector2IntField(label, (Vector2Int)v);
            if (t == typeof(Vector3Int)) return EditorGUILayout.Vector3IntField(label, (Vector3Int)v);
            if (t == typeof(Color)) return EditorGUILayout.ColorField(label, (Color)v);
            if (t == typeof(Rect)) return EditorGUILayout.RectField(label, (Rect)v);
            if (t == typeof(Bounds)) return EditorGUILayout.BoundsField(label, (Bounds)v);
            if (t == typeof(AnimationCurve)) return EditorGUILayout.CurveField(label, (AnimationCurve)v ?? new AnimationCurve());
            if (t == typeof(LayerMask))
            {
                int concat = UnityEditorInternal.InternalEditorUtility.LayerMaskToConcatenatedLayersMask((LayerMask)v);
                int next = EditorGUILayout.MaskField(label, concat, UnityEditorInternal.InternalEditorUtility.layers);
                return (LayerMask)UnityEditorInternal.InternalEditorUtility.ConcatenatedLayersMaskToLayerMask(next);
            }
            if (t != null && t.IsEnum)
                return t.IsDefined(typeof(FlagsAttribute), false) ? EditorGUILayout.EnumFlagsField(label, (Enum)v) : EditorGUILayout.EnumPopup(label, (Enum)v);
            if (t != null && typeof(Object).IsAssignableFrom(t)) return EditorGUILayout.ObjectField(label, (Object)v, t, true);
            editable = false;
            EditorGUILayout.LabelField(label, new GUIContent(v == null ? "null" : v.ToString() + " (not editable here)"));
            return v;
        }

        // ---------- Bảo toàn giá trị HotFields qua domain reload (Enter Play / biên dịch đủ) ----------
        const string PersistKey = "UnityLab.HotFieldsPersist";

        [InitializeOnLoad]
        static class HotFieldsPersistence
        {
            static readonly System.Globalization.CultureInfo Inv = System.Globalization.CultureInfo.InvariantCulture;

            static HotFieldsPersistence()
            {
                AssemblyReloadEvents.beforeAssemblyReload += SaveBeforeReload;
                EditorApplication.playModeStateChanged += OnPlayModeChanged;
                ObjectChangeEvents.changesPublished += OnObjectChanges;
                // Hydrate ngay trong [InitializeOnLoad] trước Awake/OnEnable của scene khi reload domain
                HydrateAfterReload(eraseUnresolved: false);
                EditorApplication.delayCall += () => HydrateAfterReload(eraseUnresolved: true);
            }

            static void OnPlayModeChanged(PlayModeStateChange state)
            {
                if (state == PlayModeStateChange.EnteredPlayMode)
                    HydrateAfterReload(eraseUnresolved: false);
            }

            static void OnObjectChanges(ref ObjectChangeEventStream stream)
            {
                if (!string.IsNullOrEmpty(SessionState.GetString(PersistKey, "")))
                    HydrateAfterReload(eraseUnresolved: false);
            }

            static void SaveBeforeReload()
            {
                try
                {
                    if (!Any) return;
                    var objs = HotFields.LiveTrackedUnityObjects();
                    if (objs.Count == 0) return;
                    var records = new List<object>();
                    foreach (var o in objs)
                    {
                        if (o == null) continue;
                        var entries = For(o.GetType());
                        if (entries.Count == 0) continue;
                        var gid = GlobalObjectId.GetGlobalObjectIdSlow(o);
                        if (gid.identifierType == 0) continue;
                        var vals = new Dictionary<string, object>();
                        foreach (var e in entries)
                        {
                            try
                            {
                                var v = e.Read(o);
                                var encoded = EncodeVal(v);
                                if (encoded != null) vals[e.Name] = encoded;
                            }
                            catch (Exception ex) { LabDebug.Swallow("HotInspector.SaveBeforeReload.Read", ex); }
                        }
                        if (vals.Count > 0)
                            records.Add(new Dictionary<string, object> { ["gid"] = gid.ToString(), ["fields"] = vals });
                    }
                    if (records.Count > 0)
                        SessionState.SetString(PersistKey, PsAssistant.UI.Editor.Json.Write(records));
                }
                catch (Exception ex) { LabDebug.Swallow("HotInspector.SaveBeforeReload", ex); }
            }

            static void HydrateAfterReload(bool eraseUnresolved)
            {
                try
                {
                    string raw = SessionState.GetString(PersistKey, "");
                    if (string.IsNullOrEmpty(raw)) return;
                    var records = PsAssistant.UI.Editor.Json.Parse(raw) as List<object>;
                    if (records == null || records.Count == 0) { SessionState.EraseString(PersistKey); return; }
                    int hydratedReal = 0, hydratedHot = 0;
                    var remaining = new List<object>();
                    foreach (var item in records)
                    {
                        if (!(item is Dictionary<string, object> rec)) continue;
                        if (!rec.TryGetValue("gid", out var gv) || !(gv is string gs)) continue;
                        if (!GlobalObjectId.TryParse(gs, out var gid)) continue;
                        var obj = GlobalObjectId.GlobalObjectIdentifierToObjectSlow(gid);
                        if (obj == null) { remaining.Add(rec); continue; }
                        if (!rec.TryGetValue("fields", out var fv) || !(fv is Dictionary<string, object> fields)) continue;
                        var t = obj.GetType();
                        var hotEntries = For(t);
                        bool dirtied = false;
                        foreach (var kv in fields)
                        {
                            if (!(kv.Value is Dictionary<string, object> enc)) continue;
                            var fi = FindInstanceField(t, kv.Key);
                            if (fi != null)
                            {
                                if (TryDecodeVal(enc, fi.FieldType, out var val))
                                {
                                    fi.SetValue(obj, val);
                                    dirtied = true;
                                    hydratedReal++;
                                }
                                continue;
                            }
                            var he = hotEntries.FirstOrDefault(x => x.Name == kv.Key);
                            if (he != null && he.FieldType != null && TryDecodeVal(enc, he.FieldType, out var hval))
                            {
                                try { he.Write(obj, hval); hydratedHot++; }
                                catch (Exception ex) { LabDebug.Swallow("HotInspector.Hydrate.WriteHot", ex); }
                            }
                        }
                        if (dirtied)
                        {
                            PrefabUtility.RecordPrefabInstancePropertyModifications(obj);
                            EditorUtility.SetDirty(obj);
                        }
                    }
                    if (!eraseUnresolved && remaining.Count > 0)
                        SessionState.SetString(PersistKey, PsAssistant.UI.Editor.Json.Write(remaining));
                    else
                        SessionState.EraseString(PersistKey);
                    if (hydratedReal + hydratedHot > 0)
                        Debug.Log($"[UnityLab] preserved {hydratedReal + hydratedHot} HotFields value(s) across domain reload ({hydratedReal} promoted to real fields, {hydratedHot} kept in HotFields)");
                }
                catch (Exception ex) { LabDebug.Swallow("HotInspector.HydrateAfterReload", ex); }
            }

            static FieldInfo FindInstanceField(Type t, string name)
            {
                for (var cur = t; cur != null && cur != typeof(MonoBehaviour) && cur != typeof(ScriptableObject) && cur != typeof(object); cur = cur.BaseType)
                {
                    var fi = cur.GetField(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly);
                    if (fi != null) return fi;
                }
                return null;
            }

            static Dictionary<string, object> EncodeVal(object v)
            {
                if (v == null) return new Dictionary<string, object> { ["k"] = "null" };
                switch (v)
                {
                    case int i: return new Dictionary<string, object> { ["k"] = "int", ["v"] = i };
                    case long l: return new Dictionary<string, object> { ["k"] = "long", ["v"] = l };
                    case float f: return new Dictionary<string, object> { ["k"] = "float", ["v"] = (double)f };
                    case double d: return new Dictionary<string, object> { ["k"] = "double", ["v"] = d };
                    case bool b: return new Dictionary<string, object> { ["k"] = "bool", ["v"] = b };
                    case string s: return new Dictionary<string, object> { ["k"] = "string", ["v"] = s };
                    case Vector2 v2: return new Dictionary<string, object> { ["k"] = "v2", ["v"] = new List<object> { (double)v2.x, (double)v2.y } };
                    case Vector3 v3: return new Dictionary<string, object> { ["k"] = "v3", ["v"] = new List<object> { (double)v3.x, (double)v3.y, (double)v3.z } };
                    case Vector4 v4: return new Dictionary<string, object> { ["k"] = "v4", ["v"] = new List<object> { (double)v4.x, (double)v4.y, (double)v4.z, (double)v4.w } };
                    case Vector2Int v2i: return new Dictionary<string, object> { ["k"] = "v2i", ["v"] = new List<object> { v2i.x, v2i.y } };
                    case Vector3Int v3i: return new Dictionary<string, object> { ["k"] = "v3i", ["v"] = new List<object> { v3i.x, v3i.y, v3i.z } };
                    case Bounds bnd:
                        return new Dictionary<string, object>
                        {
                            ["k"] = "bounds",
                            ["v"] = new List<object> { (double)bnd.center.x, (double)bnd.center.y, (double)bnd.center.z, (double)bnd.size.x, (double)bnd.size.y, (double)bnd.size.z }
                        };
                    case LayerMask lm: return new Dictionary<string, object> { ["k"] = "layermask", ["v"] = lm.value };
                    case AnimationCurve ac:
                    {
                        var kfs = new List<object>(ac.length);
                        foreach (var kf in ac.keys)
                            kfs.Add(new List<object> { (double)kf.time, (double)kf.value, (double)kf.inTangent, (double)kf.outTangent, (double)kf.inWeight, (double)kf.outWeight });
                        return new Dictionary<string, object> { ["k"] = "curve", ["v"] = kfs };
                    }
                    case Color c: return new Dictionary<string, object> { ["k"] = "color", ["v"] = new List<object> { (double)c.r, (double)c.g, (double)c.b, (double)c.a } };
                    case Rect r: return new Dictionary<string, object> { ["k"] = "rect", ["v"] = new List<object> { (double)r.x, (double)r.y, (double)r.width, (double)r.height } };
                    case Quaternion q: return new Dictionary<string, object> { ["k"] = "quat", ["v"] = new List<object> { (double)q.x, (double)q.y, (double)q.z, (double)q.w } };
                    case Enum e: return new Dictionary<string, object> { ["k"] = "enum", ["v"] = Convert.ToInt64(e, Inv) };
                    case Object uo:
                        if (uo == null) return new Dictionary<string, object> { ["k"] = "null" };
                        var ogid = GlobalObjectId.GetGlobalObjectIdSlow(uo);
                        return ogid.identifierType != 0 ? new Dictionary<string, object> { ["k"] = "obj", ["v"] = ogid.ToString() } : null;
                    default: return null;
                }
            }

            static bool TryDecodeVal(Dictionary<string, object> enc, Type targetType, out object val)
            {
                val = null;
                string k = enc.TryGetValue("k", out var kv) ? kv as string : "";
                enc.TryGetValue("v", out var raw);
                try
                {
                    if (k == "null") { val = null; return !targetType.IsValueType; }
                    if (k == "int" && targetType == typeof(int)) { val = Convert.ToInt32(raw, Inv); return true; }
                    if (k == "long" && targetType == typeof(long)) { val = Convert.ToInt64(raw, Inv); return true; }
                    if (k == "float" && targetType == typeof(float)) { val = Convert.ToSingle(raw, Inv); return true; }
                    if (k == "double" && targetType == typeof(double)) { val = Convert.ToDouble(raw, Inv); return true; }
                    if (k == "bool" && targetType == typeof(bool)) { val = Convert.ToBoolean(raw, Inv); return true; }
                    if (k == "string" && targetType == typeof(string)) { val = Convert.ToString(raw, Inv); return true; }
                    if (k == "layermask" && targetType == typeof(LayerMask)) { val = (LayerMask)Convert.ToInt32(raw, Inv); return true; }
                    if (k == "enum" && targetType.IsEnum) { val = Enum.ToObject(targetType, Convert.ToInt64(raw, Inv)); return true; }
                    if (k == "obj" && typeof(Object).IsAssignableFrom(targetType) && raw is string gs && GlobalObjectId.TryParse(gs, out var ogid))
                    {
                        var o = GlobalObjectId.GlobalObjectIdentifierToObjectSlow(ogid);
                        if (o != null && targetType.IsInstanceOfType(o)) { val = o; return true; }
                    }
                    if (k == "curve" && targetType == typeof(AnimationCurve) && raw is List<object> kfs)
                    {
                        var keys = new Keyframe[kfs.Count];
                        for (int i = 0; i < kfs.Count; i++)
                        {
                            if (!(kfs[i] is List<object> kd) || kd.Count < 4) return false;
                            var kf = new Keyframe(Convert.ToSingle(kd[0], Inv), Convert.ToSingle(kd[1], Inv), Convert.ToSingle(kd[2], Inv), Convert.ToSingle(kd[3], Inv));
                            if (kd.Count >= 6) { kf.inWeight = Convert.ToSingle(kd[4], Inv); kf.outWeight = Convert.ToSingle(kd[5], Inv); }
                            keys[i] = kf;
                        }
                        val = new AnimationCurve(keys);
                        return true;
                    }
                    if (raw is List<object> arr)
                    {
                        float F(int idx) => Convert.ToSingle(arr[idx], Inv);
                        int I(int idx) => Convert.ToInt32(arr[idx], Inv);
                        if (k == "v2" && targetType == typeof(Vector2) && arr.Count >= 2) { val = new Vector2(F(0), F(1)); return true; }
                        if (k == "v3" && targetType == typeof(Vector3) && arr.Count >= 3) { val = new Vector3(F(0), F(1), F(2)); return true; }
                        if (k == "v4" && targetType == typeof(Vector4) && arr.Count >= 4) { val = new Vector4(F(0), F(1), F(2), F(3)); return true; }
                        if (k == "v2i" && targetType == typeof(Vector2Int) && arr.Count >= 2) { val = new Vector2Int(I(0), I(1)); return true; }
                        if (k == "v3i" && targetType == typeof(Vector3Int) && arr.Count >= 3) { val = new Vector3Int(I(0), I(1), I(2)); return true; }
                        if (k == "bounds" && targetType == typeof(Bounds) && arr.Count >= 6) { val = new Bounds(new Vector3(F(0), F(1), F(2)), new Vector3(F(3), F(4), F(5))); return true; }
                        if (k == "color" && targetType == typeof(Color) && arr.Count >= 4) { val = new Color(F(0), F(1), F(2), F(3)); return true; }
                        if (k == "rect" && targetType == typeof(Rect) && arr.Count >= 4) { val = new Rect(F(0), F(1), F(2), F(3)); return true; }
                        if (k == "quat" && targetType == typeof(Quaternion) && arr.Count >= 4) { val = new Quaternion(F(0), F(1), F(2), F(3)); return true; }
                    }
                }
                catch (Exception ex) { LabDebug.Swallow("HotInspector.TryDecodeVal", ex); }
                return false;
            }
        }
    }
}
