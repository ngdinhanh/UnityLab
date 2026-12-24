// tree / get / set: AI đọc và sửa scene, prefab, component bằng chữ ngắn thay vì sửa YAML (giống .tscn của Godot).
//
// tree { scene? | prefab?, root?: đường dẫn, depth?: 12, find?: "chữ" | "t:Kiểu", components?: true, maxNodes?: 400 }
//   Mỗi dòng: tên  [component]  (off) = activeSelf false, @Assets/..prefab = gốc của prefab con.
//   Component bỏ Transform / RectTransform / CanvasRenderer; Image(tên sprite), Text / TMP("chữ").
//   find: in danh sách đường dẫn đầy đủ của các node có tên chứa chữ đó, hoặc có component kiểu đó (t:Button).
//
// get { scene? | prefab?, path, component?: "Image" | "Image#1" | "GameObject", props?: ["m_Color", ...], maxLines?: 600 }
//   In thuộc tính đã serialize như Inspector: "tên = giá trị" (giá trị dạng JSON, chép thẳng vào set được).
//   Mảng: "m_List.size = 3", "m_List[0].x = ...". Tham chiếu: "Assets/a.png:tên" (asset phụ), "Assets/b.mat", "go:Canvas/Panel" (object
//   trong cùng scene / prefab), null.
//
// set { scene? | prefab?, path, component?, values: { "m_Color": [1, 0, 0, 1], "m_Sprite": "Assets/ui/a.png", ... }, save?: true }
//   Tên thuộc tính như get in ra; viết tắt được: "color" -> m_Color, "text" -> m_text, "anchoredPosition" -> m_AnchoredPosition.
//   Không có component: tìm component duy nhất có thuộc tính đó (nhiều cái thì báo để chọn).
//   Giá trị: số, true/false, chuỗi, enum theo tên, [x, y(, z, w)], màu [r, g, b(, a)] hoặc "#RRGGBB(AA)", Quaternion 3 số = góc Euler,
//   object {"x": ...} cho struct / class, mảng JSON cho List / mảng (đặt luôn độ dài).
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Text;
using UnityEditor;
using UnityEngine;

namespace UnityLab
{
    internal static partial class Inspector
    {
        static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
        static readonly HashSet<string> SkipProps = new HashSet<string>
        {
            "m_Script", "m_ObjectHideFlags", "m_CorrespondingSourceObject", "m_PrefabInstance", "m_PrefabAsset", "m_GameObject",
            "m_EditorHideFlags", "m_EditorClassIdentifier", "m_Father", "m_Children", "m_Component",
        };
        const int MaxArrayItems = 20, MaxString = 300;

        // ---------- tree ----------

        public static Dictionary<string, object> Tree(Dictionary<string, object> a)
        {
            if (IsAsset(a)) return AssetTree(a); // asset / thư mục ngoài scene (Assets.cs)
            using (var t = Target.Open(a, false))
            {
                int depth = Int(a, "depth", 12), maxNodes = Int(a, "maxNodes", 400);
                bool comps = !a.TryGetValue("components", out var cv) || !(cv is bool b) || b;
                string find = Str(a, "find"), root = Str(a, "root");
                var sb = new StringBuilder();
                int nodes = 0;
                bool cut = false;

                if (find != "")
                {
                    IEnumerable<GameObject> starts = root != "" ? new[] { t.Find(root) } : t.Roots;
                    foreach (var go in starts.SelectMany(r => r.GetComponentsInChildren<Transform>(true)).Select(x => x.gameObject))
                    {
                        if (!MatchesFind(go, find)) continue;
                        if (++nodes > maxNodes) { cut = true; break; }
                        sb.Append(Target.PathOf(go)).Append(Line(go, comps)).Append('\n');
                    }
                    return Ok(sb, nodes, cut, t);
                }

                void Walk(GameObject go, int level)
                {
                    if (cut) return;
                    if (++nodes > maxNodes) { cut = true; return; }
                    sb.Append(' ', level * 2).Append(Target.Segment(go)).Append(Line(go, comps)).Append('\n');
                    if (level + 1 >= depth)
                    {
                        if (go.transform.childCount > 0) sb.Append(' ', (level + 1) * 2).Append("… ").Append(go.transform.childCount).Append(" children (raise depth or use root)\n");
                        return;
                    }
                    foreach (Transform c in go.transform) Walk(c.gameObject, level + 1);
                }

                if (root != "")
                {
                    var go = t.Find(root);
                    sb.Append("# ").Append(Target.PathOf(go)).Append('\n');
                    Walk(go, 0);
                }
                else
                {
                    foreach (var s in t.Sections)
                    {
                        sb.Append("# ").Append(s.Header).Append('\n');
                        foreach (var r in s.Roots) Walk(r, 0);
                    }
                }
                return Ok(sb, nodes, cut, t);
            }
        }

        internal static bool MatchesFind(GameObject go, string find)
        {
            if (go == null || string.IsNullOrEmpty(find)) return false;
            if (find.StartsWith("t:", StringComparison.OrdinalIgnoreCase))
            {
                string q = find.Substring(2).Trim().ToLowerInvariant();
                return go.GetComponents<Component>().Any(c => c != null && TypeNames(c.GetType()).Any(n => n.ToLowerInvariant() == q));
            }
            if (find.StartsWith("tag:", StringComparison.OrdinalIgnoreCase))
            {
                string q = find.Substring(4).Trim();
                try { return string.Equals(go.tag, q, StringComparison.OrdinalIgnoreCase); } catch (Exception ex) { LabDebug.Swallow("Inspector.MatchesFind.tag", ex); return false; }
            }
            if (find.StartsWith("layer:", StringComparison.OrdinalIgnoreCase))
            {
                string q = find.Substring(6).Trim();
                if (int.TryParse(q, NumberStyles.Integer, Inv, out int li)) return go.layer == li;
                return string.Equals(LayerMask.LayerToName(go.layer), q, StringComparison.OrdinalIgnoreCase);
            }
            if (string.Equals(find, "missing", StringComparison.OrdinalIgnoreCase) || string.Equals(find, "is:missing", StringComparison.OrdinalIgnoreCase))
                return go.GetComponents<Component>().Any(c => c == null);
            if (string.Equals(find, "inactive", StringComparison.OrdinalIgnoreCase) || string.Equals(find, "is:inactive", StringComparison.OrdinalIgnoreCase))
                return !go.activeSelf;
            return go.name.IndexOf(find, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        static Dictionary<string, object> Ok(StringBuilder sb, int nodes, bool cut, Target t)
        {
            if (cut) sb.Append("… stopped at maxNodes (narrow with root / find / depth)\n");
            return new Dictionary<string, object>
            {
                ["ok"] = true, ["nodes"] = cut ? nodes - 1 : nodes, ["truncated"] = cut, ["live"] = t.Live, ["text"] = sb.ToString(),
            };
        }

        static string Line(GameObject go, bool comps)
        {
            var sb = new StringBuilder();
            if (!go.activeSelf) sb.Append(" (off)");
            if (comps)
            {
                var labels = new List<string>();
                foreach (var c in go.GetComponents<Component>())
                {
                    if (c == null) { labels.Add("<missing script>"); continue; }
                    if (c is Transform || c is CanvasRenderer) continue;
                    labels.Add(Label(c));
                }
                if (labels.Count > 0) sb.Append("  [").Append(string.Join(", ", labels)).Append(']');
            }
            if (PrefabUtility.IsAnyPrefabInstanceRoot(go))
            {
                var p = PrefabUtility.GetPrefabAssetPathOfNearestInstanceRoot(go);
                if (!string.IsNullOrEmpty(p)) sb.Append("  @").Append(p);
            }
            return sb.ToString();
        }

        static string Label(Component c)
        {
            string name = c.GetType().Name;
            if (c is Behaviour bh && !bh.enabled) name += "(disabled)";
            switch (c)
            {
#if UNITYLAB_UGUI
                case UnityEngine.UI.Image img when img.sprite != null: return name + "(" + img.sprite.name + ")";
#endif
                case SpriteRenderer sr when sr.sprite != null: return name + "(" + sr.sprite.name + ")";
#if UNITYLAB_UGUI
                case UnityEngine.UI.Graphic g:
                    // Text, TextMeshProUGUI... (không cần tham chiếu TMP)
                    var p = g.GetType().GetProperty("text", typeof(string));
                    var s = p?.GetValue(g) as string;
                    if (s != null) return name + "(\"" + Short(s.Replace("\n", "⏎"), 40) + "\")";
                    break;
#endif
            }
            return name;
        }


        // ---------- get ----------

        public static Dictionary<string, object> Get(Dictionary<string, object> a)
        {
            if (a.TryGetValue("overrides", out var ovv) && ovv is bool ovb && ovb)
                return GetPrefabOverrides(a);
            if (IsAsset(a)) return AssetGet(a);
            using (var t = Target.Open(a, false))
            {
                var go = t.Find(Str(a, "path"));
                var objs = Pick(go, Str(a, "component"));
                var props = new HashSet<string>((Arr(a, "props") ?? new List<object>()).Select(x => x?.ToString() ?? "").Where(x => x != "")
                    .SelectMany(x => new[] { x, Unpretty(x) }.Concat(Aliases(x))));
                int maxLines = Int(a, "maxLines", 600);
                int arrayOffset = Math.Max(0, Int(a, "arrayOffset", 0));
                int arrayLimit = Math.Max(1, Math.Min(200, Int(a, "arrayLimit", MaxArrayItems)));
                bool wantLive = a.TryGetValue("live", out var lv) && lv is bool lb && lb;
                var sb = new StringBuilder();
                sb.Append("# ").Append(Target.PathOf(go)).Append("  (").Append(t.Sections.Count == 1 ? t.Sections[0].Header : "open scenes").Append(")\n");
                int lines = 0;
                bool cut = false;
                foreach (var (label, obj) in objs)
                {
                    var part = new StringBuilder();
                    using (var so = new SerializedObject(obj))
                    {
                        var it = so.GetIterator();
                        if (it.NextVisible(true))
                        {
                            do
                            {
                                if (SkipProps.Contains(it.name)) continue;
                                if (props.Count > 0 && !PropMatchesFilter(it.propertyPath, props)) continue;
                                Dump(it.Copy(), part, ref lines, maxLines, ref cut, 0, props, arrayOffset, arrayLimit);
                            } while (!cut && it.NextVisible(false));
                        }
                    }
                    // có props: bỏ component không có thuộc tính nào khớp
                    if (part.Length > 0 || (props.Count == 0 && !wantLive)) sb.Append('[').Append(label).Append("]\n").Append(part);
                    if (wantLive && !cut && obj != null)
                    {
                        var livePart = new StringBuilder();
                        DumpLiveRuntime(obj, livePart, ref lines, maxLines, ref cut, props);
                        if (livePart.Length > 0) sb.Append('[').Append(label).Append(" (live)]\n").Append(livePart);
                    }
                    if (cut) break;
                }
                if (cut) sb.Append("… stopped at maxLines (pick a component or props)\n");
                return new Dictionary<string, object> { ["ok"] = true, ["path"] = Target.PathOf(go), ["activeSelf"] = go.activeSelf, ["activeInHierarchy"] = go.activeInHierarchy, ["live"] = t.Live, ["liveRuntime"] = wantLive, ["truncated"] = cut, ["text"] = sb.ToString() };
            }
        }

        // ---------- Prefab Overrides & Variant Diff (get { overrides: true }) ----------
        static Dictionary<string, object> GetPrefabOverrides(Dictionary<string, object> a)
        {
            using (var t = Target.Open(a, false))
            {
                string reqPath = Str(a, "path");
                GameObject go = !string.IsNullOrEmpty(reqPath) ? t.Find(reqPath) : t.Roots.FirstOrDefault();
                if (go == null) return Commands.Err("no GameObject found to inspect prefab overrides");
                GameObject root = PrefabUtility.GetNearestPrefabInstanceRoot(go) ?? go;
                bool isInstance = PrefabUtility.IsPartOfPrefabInstance(root);
                string sourcePath = PrefabUtility.GetPrefabAssetPathOfNearestInstanceRoot(root) ?? "";
                if (!isInstance && Str(a, "prefab") != "")
                {
                    var assetGo = AssetDatabase.LoadAssetAtPath<GameObject>(Str(a, "prefab"));
                    if (assetGo != null && PrefabUtility.IsPartOfVariantPrefab(assetGo))
                    {
                        root = assetGo;
                        isInstance = true;
                        sourcePath = AssetDatabase.GetAssetPath(PrefabUtility.GetCorrespondingObjectFromSource(assetGo)) ?? "";
                    }
                }
                var propMods = new List<object>();
                var addedComps = new List<object>();
                var removedComps = new List<object>();
                var addedGos = new List<object>();
                if (isInstance)
                {
                    bool includeRoot = a.TryGetValue("includeRootTransform", out var irv) && irv != null
                        && (irv is bool irb ? irb : string.Equals(Convert.ToString(irv, Inv).Trim(), "true", StringComparison.OrdinalIgnoreCase));
                    var rootSrc = PrefabUtility.GetCorrespondingObjectFromSource(root.transform);
                    var rootOrig = PrefabUtility.GetCorrespondingObjectFromOriginalSource(root.transform);
                    foreach (var pm in PrefabUtility.GetPropertyModifications(root) ?? Array.Empty<PropertyModification>())
                    {
                        if (pm == null || pm.target == null) continue;
                        if (!includeRoot && (pm.propertyPath == "m_LocalPosition.x" || pm.propertyPath == "m_LocalPosition.y" || pm.propertyPath == "m_LocalPosition.z" || pm.propertyPath == "m_RootOrder"))
                            if (pm.target is Transform tr && (tr == root.transform || tr == rootSrc || tr == rootOrig)) continue;
                        propMods.Add(new Dictionary<string, object>
                        {
                            ["target"] = pm.target.name + " (" + pm.target.GetType().Name + ")",
                            ["property"] = pm.propertyPath,
                            ["value"] = pm.objectReference != null ? pm.objectReference.name : (pm.value ?? ""),
                        });
                    }
                    var acList = PrefabUtility.GetAddedComponents(root);
                    if (acList != null)
                        foreach (var ac in acList)
                            if (ac?.instanceComponent != null)
                                addedComps.Add(Target.PathOf(ac.instanceComponent.gameObject) + " + " + ac.instanceComponent.GetType().Name);
                    var rcList = PrefabUtility.GetRemovedComponents(root);
                    if (rcList != null)
                        foreach (var rc in rcList)
                            if (rc?.assetComponent != null)
                                removedComps.Add((rc.containingInstanceGameObject != null ? Target.PathOf(rc.containingInstanceGameObject) : "?") + " - " + rc.assetComponent.GetType().Name);
                    var agList = PrefabUtility.GetAddedGameObjects(root);
                    if (agList != null)
                        foreach (var ag in agList)
                            if (ag?.instanceGameObject != null)
                                addedGos.Add(Target.PathOf(ag.instanceGameObject));
                }
                var sb = new StringBuilder();
                sb.Append("# Prefab Overrides: ").Append(Target.PathOf(root));
                if (!string.IsNullOrEmpty(sourcePath)) sb.Append("  <-  ").Append(sourcePath);
                sb.Append('\n');
                if (!isInstance) sb.Append("(not a Prefab Instance or Prefab Variant)\n");
                else if (propMods.Count == 0 && addedComps.Count == 0 && removedComps.Count == 0 && addedGos.Count == 0)
                    sb.Append("(no overrides — identical to base prefab)\n");
                else
                {
                    foreach (Dictionary<string, object> m in propMods.Take(80))
                        sb.Append("  ~ ").Append(m["target"]).Append('.').Append(m["property"]).Append(" = ").Append(m["value"]).Append('\n');
                    foreach (string s in addedComps) sb.Append("  + component ").Append(s).Append('\n');
                    foreach (string s in removedComps) sb.Append("  - component ").Append(s).Append('\n');
                    foreach (string s in addedGos) sb.Append("  + GameObject ").Append(s).Append('\n');
                }
                return new Dictionary<string, object>
                {
                    ["ok"] = true, ["path"] = Target.PathOf(root), ["isPrefabInstance"] = isInstance, ["sourcePrefab"] = sourcePath,
                    ["propertyOverrides"] = propMods, ["addedComponents"] = addedComps, ["removedComponents"] = removedComps, ["addedGameObjects"] = addedGos,
                    ["text"] = sb.ToString().TrimEnd(),
                };
            }
        }

        // ---------- Live Runtime Inspector (get --live) ----------
        // Đọc trạng thái runtime không serialize: vận tốc vật lý, trạng thái Animator/NavMeshAgent/Audio/Particle/Renderer,
        // cộng thêm các field runtime & getter an toàn của MonoBehaviour / ScriptableObject dự án (dùng reflection cho module tùy chọn).
        static void DumpLiveRuntime(UnityEngine.Object obj, StringBuilder sb, ref int lines, int maxLines, ref bool cut, HashSet<string> props)
        {
            if (obj == null || cut) return;
            var t = obj.GetType();
            string full = t.FullName ?? t.Name;
            var visited = new HashSet<object>(ReferenceEqualityComparer.Instance);
            int curLines = lines;
            bool isCut = cut;

            void Emit(string name, object val)
            {
                if (isCut) return;
                if (props.Count > 0 && !PropMatchesFilter(name, props)) return;
                if (++curLines > maxLines) { isCut = true; return; }
                sb.Append("  ").Append(name).Append(" = ").Append(FormatLiveValue(val, 0, visited)).Append('\n');
            }

            void EmitProp(object target, string propName, string alias = null)
            {
                if (target == null || isCut) return;
                var p = target.GetType().GetProperty(propName, BindingFlags.Instance | BindingFlags.Public);
                if (p == null || !p.CanRead || p.GetIndexParameters().Length != 0) return;
                try { Emit(alias ?? propName, p.GetValue(target)); }
                catch (Exception e) { Emit(alias ?? propName, "<!" + (e.InnerException ?? e).GetType().Name + ">"); }
            }

            void EmitMethod0(object target, string methodName, string alias = null)
            {
                if (target == null || isCut) return;
                var m = target.GetType().GetMethod(methodName, BindingFlags.Instance | BindingFlags.Public, null, Type.EmptyTypes, null);
                if (m == null) return;
                try { Emit(alias ?? methodName, m.Invoke(target, null)); }
                catch (Exception e) { Emit(alias ?? methodName, "<!" + (e.InnerException ?? e).GetType().Name + ">"); }
            }

            try
            {

            if (obj is GameObject gobj)
            {
                Emit("activeSelf", gobj.activeSelf);
                Emit("activeInHierarchy", gobj.activeInHierarchy);
                Emit("layer", $"{gobj.layer} ({LayerMask.LayerToName(gobj.layer)})");
                Emit("tag", gobj.tag);
                Emit("scene", gobj.scene.path != "" ? gobj.scene.path : gobj.scene.name);
                return;
            }
            if (obj is Transform tr)
            {
                Emit("worldPosition", tr.position);
                Emit("worldEulerAngles", tr.eulerAngles);
                Emit("lossyScale", tr.lossyScale);
                if (tr is RectTransform rt)
                {
                    Emit("rect", rt.rect);
                    Emit("anchoredPosition3D", rt.anchoredPosition3D);
                    Emit("sizeDelta", rt.sizeDelta);
                }
                return;
            }
            if (full == "UnityEngine.Rigidbody")
            {
                if (t.GetProperty("linearVelocity") != null) EmitProp(obj, "linearVelocity");
                else EmitProp(obj, "velocity");
                EmitProp(obj, "angularVelocity");
                EmitMethod0(obj, "IsSleeping", "isSleeping");
                EmitProp(obj, "isKinematic");
                EmitProp(obj, "useGravity");
                EmitProp(obj, "mass");
                EmitProp(obj, "position");
                return;
            }
            if (full == "UnityEngine.Rigidbody2D")
            {
                if (t.GetProperty("linearVelocity") != null) EmitProp(obj, "linearVelocity");
                else EmitProp(obj, "velocity");
                EmitProp(obj, "angularVelocity");
                EmitMethod0(obj, "IsSleeping", "isSleeping");
                EmitProp(obj, "bodyType");
                EmitProp(obj, "gravityScale");
                EmitProp(obj, "mass");
                EmitProp(obj, "position");
                return;
            }
            if (full == "UnityEngine.CharacterController")
            {
                EmitProp(obj, "isGrounded");
                EmitProp(obj, "velocity");
                EmitProp(obj, "collisionFlags");
                EmitProp(obj, "height");
                EmitProp(obj, "radius");
                return;
            }
            if (full == "UnityEngine.Animator")
            {
                EmitProp(obj, "enabled");
                EmitProp(obj, "speed");
                EmitProp(obj, "isInitialized");
                EmitProp(obj, "hasRootMotion");
                try
                {
                    int lc = Convert.ToInt32(t.GetProperty("layerCount")?.GetValue(obj) ?? 0, Inv);
                    Emit("layerCount", lc);
                    var mState = t.GetMethod("GetCurrentAnimatorStateInfo", new[] { typeof(int) });
                    var mTrans = t.GetMethod("IsInTransition", new[] { typeof(int) });
                    var mLayerName = t.GetMethod("GetLayerName", new[] { typeof(int) });
                    for (int i = 0; i < lc && !isCut; i++)
                    {
                        string lname = mLayerName?.Invoke(obj, new object[] { i }) as string ?? ("Layer" + i);
                        bool inTrans = mTrans != null && Convert.ToBoolean(mTrans.Invoke(obj, new object[] { i }), Inv);
                        var si = mState?.Invoke(obj, new object[] { i });
                        if (si != null)
                        {
                            var st = si.GetType();
                            int hash = Convert.ToInt32(st.GetProperty("shortNameHash")?.GetValue(si) ?? 0, Inv);
                            float nt = Convert.ToSingle(st.GetProperty("normalizedTime")?.GetValue(si) ?? 0f, Inv);
                            float len = Convert.ToSingle(st.GetProperty("length")?.GetValue(si) ?? 0f, Inv);
                            bool loop = Convert.ToBoolean(st.GetProperty("loop")?.GetValue(si) ?? false, Inv);
                            Emit($"layer[{i}:{lname}]", $"shortHash={hash}, normalizedTime={nt.ToString("0.###", Inv)}, length={len.ToString("0.###", Inv)}s, loop={loop}, inTransition={inTrans}");
                        }
                    }
                    var pArr = t.GetProperty("parameters")?.GetValue(obj) as Array;
                    if (pArr != null && pArr.Length > 0)
                    {
                        var mBool = t.GetMethod("GetBool", new[] { typeof(string) });
                        var mInt = t.GetMethod("GetInteger", new[] { typeof(string) });
                        var mFloat = t.GetMethod("GetFloat", new[] { typeof(string) });
                        foreach (var ap in pArr)
                        {
                            if (isCut) break;
                            var apt = ap.GetType();
                            string pn = apt.GetProperty("name")?.GetValue(ap) as string;
                            string pk = apt.GetProperty("type")?.GetValue(ap)?.ToString() ?? "";
                            if (string.IsNullOrEmpty(pn)) continue;
                            object pv = pk == "Bool" || pk == "Trigger" ? mBool?.Invoke(obj, new object[] { pn })
                                : pk == "Int" ? mInt?.Invoke(obj, new object[] { pn })
                                : pk == "Float" ? mFloat?.Invoke(obj, new object[] { pn })
                                : null;
                            Emit($"param.{pn} ({pk})", pv);
                        }
                    }
                }
                catch (Exception ex) { LabDebug.Swallow("Inspector.DumpLiveRuntime.animatorParams", ex); }
                return;
            }
            if (full == "UnityEngine.AI.NavMeshAgent")
            {
                EmitProp(obj, "isOnNavMesh");
                EmitProp(obj, "hasPath");
                EmitProp(obj, "pathPending");
                EmitProp(obj, "pathStatus");
                EmitProp(obj, "remainingDistance");
                EmitProp(obj, "stoppingDistance");
                EmitProp(obj, "velocity");
                EmitProp(obj, "desiredVelocity");
                EmitProp(obj, "isStopped");
                EmitProp(obj, "destination");
                return;
            }
            if (full == "UnityEngine.AudioSource")
            {
                EmitProp(obj, "isPlaying");
                EmitProp(obj, "time");
                EmitProp(obj, "volume");
                EmitProp(obj, "pitch");
                EmitProp(obj, "loop");
                EmitProp(obj, "clip");
                return;
            }
            if (full == "UnityEngine.ParticleSystem")
            {
                EmitProp(obj, "isPlaying");
                EmitProp(obj, "isPaused");
                EmitProp(obj, "isEmitting");
                EmitProp(obj, "particleCount");
                EmitProp(obj, "time");
                return;
            }
            if (obj is Renderer rend)
            {
                Emit("enabled", rend.enabled);
                Emit("isVisible", rend.isVisible);
                Emit("boundsCenter", rend.bounds.center);
                Emit("boundsSize", rend.bounds.size);
                Emit("sortingLayer", $"{rend.sortingLayerName} (order {rend.sortingOrder})");
                var mats = rend.sharedMaterials;
                Emit("sharedMaterials.count", mats.Length);
                for (int i = 0; i < mats.Length && !isCut; i++)
                {
                    var m = mats[i];
                    if (m == null) Emit($"sharedMaterials[{i}]", "null (MISSING MATERIAL)");
                    else
                    {
                        string sn = m.shader != null ? m.shader.name : "(null shader)";
                        bool err = m.shader == null || sn == "Hidden/InternalErrorShader";
                        Emit($"sharedMaterials[{i}]", $"{m.name} [shader: {sn}{(err ? " — ERROR/PINK" : "")}]");
                    }
                }
                return;
            }
            if (obj is Camera cam)
            {
                Emit("enabled", cam.enabled);
                Emit("depth", cam.depth);
                Emit("orthographic", cam.orthographic);
                Emit(cam.orthographic ? "orthographicSize" : "fieldOfView", cam.orthographic ? cam.orthographicSize : cam.fieldOfView);
                Emit("nearClipPlane", cam.nearClipPlane);
                Emit("farClipPlane", cam.farClipPlane);
                Emit("cullingMask", $"0x{cam.cullingMask:X8}");
                Emit("pixelRect", cam.pixelRect);
                return;
            }
            if (full == "UnityEngine.UIElements.UIDocument")
            {
                EmitProp(obj, "enabled");
                EmitProp(obj, "sortingOrder");
                var rve = t.GetProperty("rootVisualElement")?.GetValue(obj);
                Emit("hasRootVisualElement", rve != null);
                if (rve != null)
                {
                    Emit("rootChildCount", rve.GetType().GetProperty("childCount")?.GetValue(rve));
                    Emit("hasPanel", rve.GetType().GetProperty("panel")?.GetValue(rve) != null);
                }
                return;
            }

            // Script dự án (MonoBehaviour / ScriptableObject): chỉ phản xạ assembly không phải UnityEngine/UnityEditor/System để tránh side-effect
            if (!(obj is MonoBehaviour || obj is ScriptableObject)) return;
            string asmName = t.Assembly.GetName().Name ?? "";
            if (IsEngineAssembly(asmName)) return;

            var emittedNames = new HashSet<string>(StringComparer.Ordinal);
            for (var cur = t; cur != null && cur != typeof(MonoBehaviour) && cur != typeof(ScriptableObject) && cur != typeof(Behaviour) && cur != typeof(Component) && cur != typeof(UnityEngine.Object); cur = cur.BaseType)
            {
                if (IsEngineAssembly(cur.Assembly.GetName().Name ?? "")) break;
                foreach (var f in cur.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                {
                    if (isCut) break;
                    if (f.Name.EndsWith("k__BackingField", StringComparison.Ordinal)) continue;
                    if (f.IsDefined(typeof(ObsoleteAttribute), false)) continue;
                    if (!emittedNames.Add(f.Name)) continue;
                    try { Emit(f.Name, f.GetValue(obj)); }
                    catch (Exception e) { Emit(f.Name, "<!" + (e.InnerException ?? e).GetType().Name + ">"); }
                }
                foreach (var p in cur.GetProperties(BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly))
                {
                    if (isCut) break;
                    if (!p.CanRead || p.GetIndexParameters().Length != 0) continue;
                    if (string.Equals(p.Name, "material", StringComparison.Ordinal) ||
                        string.Equals(p.Name, "materials", StringComparison.Ordinal) ||
                        string.Equals(p.Name, "mesh", StringComparison.Ordinal)) continue;
                    if (p.IsDefined(typeof(ObsoleteAttribute), false)) continue;
                    if (!emittedNames.Add(p.Name)) continue;
                    try { Emit(p.Name, p.GetValue(obj)); }
                    catch (Exception e) { Emit(p.Name, "<!" + (e.InnerException ?? e).GetType().Name + ">"); }
                }
            }
            }
            finally
            {
                lines = curLines;
                cut = isCut;
            }
        }

        static bool IsEngineAssembly(string asmName) =>
            asmName.StartsWith("UnityEngine", StringComparison.Ordinal) ||
            asmName.StartsWith("UnityEditor", StringComparison.Ordinal) ||
            asmName.StartsWith("System", StringComparison.Ordinal) ||
            asmName == "mscorlib" || asmName == "netstandard";

        static string FormatLiveValue(object val, int depth, HashSet<object> visited)
        {
            if (val == null) return "null";
            if (val is UnityEngine.Object uo)
            {
                if (uo == null) return "null (destroyed)";
                if (uo is GameObject go) return "\"go:" + Target.PathOf(go) + "\"";
                if (uo is Component c) return "\"go:" + Target.PathOf(c.gameObject) + " (" + c.GetType().Name + ")\"";
                string ap = AssetDatabase.GetAssetPath(uo);
                return string.IsNullOrEmpty(ap) ? $"\"{uo.name} ({uo.GetType().Name})\"" : $"\"{ap}\"";
            }
            if (val is string s)
            {
                string clean = s.Replace("\r", "").Replace("\n", "\\n");
                if (clean.Length > 160) clean = clean.Substring(0, 157) + "…";
                return "\"" + clean.Replace("\"", "\\\"") + "\"";
            }
            if (val is bool b) return b ? "true" : "false";
            if (val is float fl) return fl.ToString("0.####", Inv);
            if (val is double db) return db.ToString("0.####", Inv);
            if (val is Vector2 v2) return $"[{v2.x.ToString("0.###", Inv)}, {v2.y.ToString("0.###", Inv)}]";
            if (val is Vector3 v3) return $"[{v3.x.ToString("0.###", Inv)}, {v3.y.ToString("0.###", Inv)}, {v3.z.ToString("0.###", Inv)}]";
            if (val is Vector4 v4) return $"[{v4.x.ToString("0.###", Inv)}, {v4.y.ToString("0.###", Inv)}, {v4.z.ToString("0.###", Inv)}, {v4.w.ToString("0.###", Inv)}]";
            if (val is Quaternion q) { var e = q.eulerAngles; return $"[{e.x.ToString("0.##", Inv)}, {e.y.ToString("0.##", Inv)}, {e.z.ToString("0.##", Inv)}]"; }
            if (val is Color col) return $"[{col.r.ToString("0.###", Inv)}, {col.g.ToString("0.###", Inv)}, {col.b.ToString("0.###", Inv)}, {col.a.ToString("0.###", Inv)}]";
            if (val is Rect r) return $"[{r.x.ToString("0.##", Inv)}, {r.y.ToString("0.##", Inv)}, {r.width.ToString("0.##", Inv)}, {r.height.ToString("0.##", Inv)}]";
            if (val is Bounds bd) return $"center=[{bd.center.x.ToString("0.##", Inv)},{bd.center.y.ToString("0.##", Inv)},{bd.center.z.ToString("0.##", Inv)}] size=[{bd.size.x.ToString("0.##", Inv)},{bd.size.y.ToString("0.##", Inv)},{bd.size.z.ToString("0.##", Inv)}]";
            if (val is Enum || val is int || val is long || val is uint || val is short || val is byte || val is decimal)
                return Convert.ToString(val, Inv);
            if (val is System.Collections.IEnumerable en)
            {
                if (!val.GetType().IsValueType && !visited.Add(val)) return "<cycle>";
                try
                {
                    if (depth >= 2) return $"<{val.GetType().Name}>";
                    var parts = new List<string>();
                    int count = 0;
                    foreach (var item in en)
                    {
                        if (count < 10) parts.Add(FormatLiveValue(item, depth + 1, visited));
                        count++;
                        if (count > 50) break;
                    }
                    string more = count > 10 ? (count > 50 ? ", … (50+)" : $", … (+{count - 10})") : "";
                    return "[" + string.Join(", ", parts) + more + "]";
                }
                finally { if (!val.GetType().IsValueType) visited.Remove(val); }
            }
            string str = val.ToString();
            if (str != null && str.Length > 160) str = str.Substring(0, 157) + "…";
            return str ?? "null";
        }

        sealed class ReferenceEqualityComparer : IEqualityComparer<object>
        {
            public static readonly ReferenceEqualityComparer Instance = new ReferenceEqualityComparer();
            public new bool Equals(object x, object y) => ReferenceEquals(x, y);
            public int GetHashCode(object obj) => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(obj);
        }

        static bool PropMatchesFilter(string path, HashSet<string> props) =>
            props.Count == 0 || props.Any(p => path == p || p.StartsWith(path + ".", StringComparison.Ordinal) || path.StartsWith(p + ".", StringComparison.Ordinal));

        static void Dump(SerializedProperty p, StringBuilder sb, ref int lines, int maxLines, ref bool cut, int depth, HashSet<string> props, int arrayOffset = 0, int arrayLimit = MaxArrayItems)
        {
            if (cut) return;
            if (++lines > maxLines) { cut = true; return; }
            string indent = new string(' ', 2 + depth * 2);
            string name = Pretty(p.propertyPath);
            if (p.isArray && p.propertyType != SerializedPropertyType.String)
            {
                int n = p.arraySize;
                sb.Append(indent).Append(name).Append(".size = ").Append(n).Append('\n');
                int start = Math.Min(Math.Max(0, arrayOffset), n);
                int end = Math.Min(n, start + Math.Max(1, arrayLimit));
                if (start > 0 && !cut) sb.Append(indent).Append("  … skipped ").Append(start).Append(" items\n");
                for (int i = start; i < end && !cut; i++)
                {
                    var elem = p.GetArrayElementAtIndex(i);
                    if (props.Count > 0 && !PropMatchesFilter(elem.propertyPath, props)) continue;
                    Dump(elem, sb, ref lines, maxLines, ref cut, depth + 1, props, 0, arrayLimit);
                }
                if (end < n && !cut) sb.Append(indent).Append("  … +").Append(n - end).Append(" items\n");
                return;
            }
            if (p.propertyType == SerializedPropertyType.Generic || p.propertyType == SerializedPropertyType.ManagedReference)
            {
                var child = p.Copy();
                var end = p.GetEndProperty();
                bool any = false;
                if (child.NextVisible(true))
                {
                    while (!SerializedProperty.EqualContents(child, end))
                    {
                        if (props.Count > 0 && !PropMatchesFilter(child.propertyPath, props))
                        {
                            if (!child.NextVisible(false)) break;
                            continue;
                        }
                        if (!any)
                        {
                            any = true;
                            string kind = p.propertyType == SerializedPropertyType.ManagedReference ? " (" + p.managedReferenceFullTypename + ")" : "";
                            sb.Append(indent).Append(name).Append(':').Append(kind).Append('\n');
                        }
                        Dump(child.Copy(), sb, ref lines, maxLines, ref cut, depth + 1, props, 0, arrayLimit);
                        if (cut || !child.NextVisible(false)) break;
                    }
                }
                if (!any) sb.Append(indent).Append(name).Append(" = {}\n");
                return;
            }
            sb.Append(indent).Append(name).Append(" = ").Append(Format(p, out var hint));
            if (hint != null) sb.Append("  (").Append(hint).Append(')');
            sb.Append('\n');
        }

        // ---------- set ----------

        public static Dictionary<string, object> Set(Dictionary<string, object> a)
        {
            var values = a.TryGetValue("values", out var v) ? v as Dictionary<string, object> : null;
            if (values == null || values.Count == 0) throw new Exception("values required: { \"property name\": value }");
            bool save = !a.TryGetValue("save", out var sv) || !(sv is bool sb) || sb;
            bool strict = a.TryGetValue("strict", out var stv) && stv != null
                && (stv is bool stb ? stb : string.Equals(Convert.ToString(stv, CultureInfo.InvariantCulture).Trim(), "true", StringComparison.OrdinalIgnoreCase));
            if (IsAsset(a)) return AssetSet(a, values, save, strict);
            using (var t = Target.Open(a, true))
            {
                var go = t.Find(Str(a, "path"));
                t.CheckEditable(go, save);
                bool checkAfter = save && !t.Live;
                bool wasDirty = go.scene.IsValid() && go.scene.isDirty;
                var preKeys = checkAfter ? RefCheck.SnapshotObjectKeys(go) : null;
                var snapshots = strict && checkAfter
                    ? new List<(UnityEngine.Object obj, SerializedObject snap, bool wasDirty)>()
                    : null;
                try
                {
                    // Có Undo thì Unity ghi nhận thay đổi ở cuối khung hình, SAU khi đã lưu, và đánh dấu scene bẩn lại: chỉ dùng Undo khi
                    // không lưu (người dùng còn xem / hoàn tác trong Editor)
                    bool recordedUndo = !save && t.PrefabPath == null && !t.Live;
                    var changes = ApplyValues(go, Str(a, "component"), values, t, recordedUndo, snapshots);
                    RefCheck.PostCheckDiff diff = null;
                    if (checkAfter)
                    {
                        var preMap = new Dictionary<int, HashSet<string>> { [go.GetInstanceID()] = preKeys };
                        diff = RefCheck.DiffAfterEdit(new[] { go }, null, preMap, null, null, null, null);
                        if (strict && diff.NewBroken.Count > 0)
                        {
                            if (snapshots != null)
                            {
                                foreach (var s in snapshots)
                                    RefCheck.RestoreSerializedSnapshot(s.snap, s.obj, s.wasDirty);
                                RefCheck.ClearSceneDirtyIfWasClean(go.scene, wasDirty);
                            }
                            var err = Commands.Err("strict check failed: " + diff.NewBroken.Count + " broken reference" + (diff.NewBroken.Count == 1 ? "" : "s") + " introduced by this set");
                            err["rolledBack"] = true;
                            err["broken"] = diff.NewBroken.Select(x => (object)x.ToDict(false)).ToList();
                            err["warnings"] = diff.ToWarningsDict("set");
                            return err;
                        }
                    }
                    string saved = t.Save(new[] { go }, save);
                    var res = new Dictionary<string, object> { ["ok"] = true, ["path"] = Target.PathOf(go), ["live"] = t.Live, ["changes"] = changes, ["saved"] = saved, ["undoRecorded"] = recordedUndo };
                    if (diff != null && diff.HasAnyWarning) res["warnings"] = diff.ToWarningsDict("set");
                    return res;
                }
                finally
                {
                    if (snapshots != null)
                        foreach (var s in snapshots) s.snap?.Dispose();
                }
            }
        }

        // Gán values vào GameObject / component của go qua SerializedObject (dùng chung cho set và edit). Gán hết vào SerializedObject
        // trước rồi mới áp: một giá trị lỗi thì không object nào bị sửa. -> mỗi thuộc tính một dòng "Component.tên: cũ -> mới"
        internal static List<object> ApplyValues(GameObject go, string compSpec, Dictionary<string, object> values, Target t, bool undo,
            List<(UnityEngine.Object obj, SerializedObject snap, bool wasDirty)> snapshots = null)
        {
            var probed = new Dictionary<UnityEngine.Object, SerializedObject>();
            var touched = new HashSet<UnityEngine.Object>();
            var plan = new List<(string label, SerializedObject so, string path, string before)>();
            var worldOps = new List<Func<string>>();
            bool canWorldTransform = string.IsNullOrEmpty(compSpec)
                || string.Equals(compSpec, "Transform", StringComparison.OrdinalIgnoreCase)
                || string.Equals(compSpec, "RectTransform", StringComparison.OrdinalIgnoreCase);
            try
            {
                foreach (var kv in values)
                {
                    if (canWorldTransform && (kv.Key == "worldPosition" || kv.Key == "worldRotation"))
                    {
                        var tr = go.transform;
                        if (kv.Key == "worldPosition")
                        {
                            var f = Floats(kv.Value, 3, kv.Key);
                            var targetPos = new Vector3(f[0], f[1], f[2]);
                            worldOps.Add(() =>
                            {
                                var b = tr.position;
                                if (undo) Undo.RecordObject(tr, "set worldPosition");
                                tr.position = targetPos;
                                var aPos = tr.position;
                                return tr.GetType().Name + ".worldPosition: " + Vec(b.x, b.y, b.z) + " -> " + Vec(aPos.x, aPos.y, aPos.z);
                            });
                        }
                        else
                        {
                            var qVal = ParseQuaternion(kv.Value, kv.Key);
                            worldOps.Add(() =>
                            {
                                var b = tr.rotation;
                                if (undo) Undo.RecordObject(tr, "set worldRotation");
                                tr.rotation = qVal;
                                var aRot = tr.rotation;
                                return tr.GetType().Name + ".worldRotation: " + Vec(b.x, b.y, b.z, b.w) + " -> " + Vec(aRot.x, aRot.y, aRot.z, aRot.w);
                            });
                        }
                        continue;
                    }
                    var (label, obj, prop) = Resolve(go, compSpec ?? "", kv.Key, probed);
                    string before = FormatDeep(prop);
                    Assign(prop, kv.Value, t, kv.Key);
                    touched.Add(obj);
                    plan.Add((label, probed[obj], prop.propertyPath, before));
                }
                if (snapshots != null)
                {
                    var snapTargets = new HashSet<UnityEngine.Object>(touched);
                    if (worldOps.Count > 0) snapTargets.Add(go.transform);
                    foreach (var uo in snapTargets)
                        snapshots.Add((uo, new SerializedObject(uo), EditorUtility.IsDirty(uo)));
                }
                foreach (var uo in touched)
                    if (undo) probed[uo].ApplyModifiedProperties(); else probed[uo].ApplyModifiedPropertiesWithoutUndo();
                var changes = new List<object>();
                foreach (var (label, so, path, before) in plan)
                {
                    so.Update();
                    changes.Add(label + "." + Pretty(path) + ": " + before + " -> " + FormatDeep(so.FindProperty(path)));
                }
                foreach (var op in worldOps) changes.Add(op());
                return changes;
            }
            finally
            {
                foreach (var so in probed.Values) so.Dispose();
            }
        }

        static (string label, UnityEngine.Object obj, SerializedProperty prop) Resolve(GameObject go, string compSpec, string name,
            Dictionary<UnityEngine.Object, SerializedObject> cache)
        {
            var candidates = compSpec != "" ? Pick(go, compSpec) : Pick(go, "");
            var hits = new List<(string, UnityEngine.Object, SerializedProperty)>();
            // tên đúng trước, viết tắt sau: "icon" của script không bị lẫn với m_Icon (ẩn) của GameObject
            foreach (bool exact in new[] { true, false })
            {
                foreach (var (label, obj) in candidates)
                {
                    if (!cache.TryGetValue(obj, out var so)) cache[obj] = so = new SerializedObject(obj);
                    var p = FindProp(so, name, exact);
                    if (p == null) continue;
                    hits.Add((label, obj, p));
                }
                if (hits.Count > 0) break;
            }
            if (hits.Count == 0)
                throw new Exception("No property " + name + " in " + string.Join(", ", candidates.Select(c => c.label)) + " (see names with get)");
            if (hits.Count > 1)
                throw new Exception("Property " + name + " exists on several components: " + string.Join(", ", hits.Select(h => h.Item1)) + " (send component)");
            return hits[0];
        }

        static SerializedProperty FindProp(SerializedObject so, string name, bool exact)
        {
            foreach (var n in exact ? new[] { name, Unpretty(name) } : Aliases(name))
            {
                var p = so.FindProperty(n);
                if (p != null) return p;
            }
            return null;
        }

        static IEnumerable<string> Aliases(string name)
        {
            if (name.StartsWith("m_") || name == "") yield break;
            var u = Unpretty(name);
            var cap = char.ToUpperInvariant(u[0]) + u.Substring(1);
            yield return "m_" + u;
            yield return "m_" + cap;
            yield return "m_FontData.m_" + cap;
            switch (name)
            {
                case "active": yield return "m_IsActive"; break;
                case "tag": yield return "m_TagString"; break;
                case "position": yield return "m_LocalPosition"; break;
                case "rotation":
                case "eulerAngles":
                case "localEulerAngles": yield return "m_LocalRotation"; break;
                case "scale": yield return "m_LocalScale"; break;
                case "size":
                case "orthographicSize": yield return "orthographic size"; break;
                case "backgroundColor": yield return "m_BackGroundColor"; break;
                case "fieldOfView":
                case "fov": yield return "field of view"; break;
                case "nearClipPlane": yield return "near clip plane"; break;
                case "farClipPlane": yield return "far clip plane"; break;
                case "supportRichText": yield return "m_FontData.m_RichText"; break;
                case "resizeTextForBestFit": yield return "m_FontData.m_BestFit"; break;
                case "resizeTextMinSize": yield return "m_FontData.m_MinSize"; break;
                case "resizeTextMaxSize": yield return "m_FontData.m_MaxSize"; break;
            }
        }

        internal static Font BuiltinFont() =>
            Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf") ?? Resources.GetBuiltinResource<Font>("Arial.ttf");

        static string NormEnum(string s) => (s ?? "").Replace(" ", "").Replace("-", "").Replace("_", "");

        static bool TrySpecialIntEnum(SerializedProperty p, string raw, out int val)
        {
            val = 0;
            string k = NormEnum(raw);
            if (p.propertyPath == "m_ClearFlags" && p.serializedObject.targetObject is Camera)
            {
                if (string.Equals(k, "Skybox", StringComparison.OrdinalIgnoreCase)) { val = (int)CameraClearFlags.Skybox; return true; }
                if (string.Equals(k, "SolidColor", StringComparison.OrdinalIgnoreCase) || string.Equals(k, "Color", StringComparison.OrdinalIgnoreCase) || string.Equals(k, "BackgroundColor", StringComparison.OrdinalIgnoreCase)) { val = (int)CameraClearFlags.SolidColor; return true; }
                if (string.Equals(k, "Depth", StringComparison.OrdinalIgnoreCase) || string.Equals(k, "DepthOnly", StringComparison.OrdinalIgnoreCase)) { val = (int)CameraClearFlags.Depth; return true; }
                if (string.Equals(k, "Nothing", StringComparison.OrdinalIgnoreCase) || string.Equals(k, "DontClear", StringComparison.OrdinalIgnoreCase)) { val = (int)CameraClearFlags.Nothing; return true; }
            }
            if (p.propertyPath == "m_RenderMode" && p.serializedObject.targetObject is Canvas && Enum.TryParse<RenderMode>(k, true, out var rm))
            {
                val = (int)rm;
                return true;
            }
            return false;
        }

        static void Assign(SerializedProperty p, object v, Target t, string name)
        {
            if (p.isArray && p.propertyType != SerializedPropertyType.String)
            {
                if (!(v is List<object> list)) throw new Exception(name + " is an array: needs a value like [ ... ] (or set single elements " + Pretty(p.propertyPath) + "[i] / .size)");
                p.arraySize = list.Count;
                for (int i = 0; i < list.Count; i++) Assign(p.GetArrayElementAtIndex(i), list[i], t, name + "[" + i + "]");
                return;
            }
            switch (p.propertyType)
            {
                case SerializedPropertyType.Integer:
                    if (v is string ies && TrySpecialIntEnum(p, ies, out var iv)) { p.intValue = iv; break; }
                    p.longValue = (long)Num(v, name); break;
                case SerializedPropertyType.LayerMask:
                    p.intValue = ParseLayerMask(v, name); break;
                case SerializedPropertyType.ArraySize:
                    p.longValue = (long)Num(v, name); break;
                case SerializedPropertyType.Boolean:
                    p.boolValue = v is bool b ? b : v is long lv ? lv != 0 : v is int iiv ? iiv != 0 : v is double d ? d != 0 : v is string s && (s == "true" || s == "1"); break;
                case SerializedPropertyType.Float:
                    if (p.type == "double") p.doubleValue = Num(v, name); else p.floatValue = (float)Num(v, name); break;
                case SerializedPropertyType.String:
                    p.stringValue = v == null ? "" : v is string str ? str : Convert.ToString(v, Inv); break;
                case SerializedPropertyType.Character:
                    p.intValue = v is string cs && cs.Length > 0 ? cs[0] : (int)Num(v, name); break;
                case SerializedPropertyType.Enum:
                    if (v is string en)
                    {
                        if (TrySpecialIntEnum(p, en, out var sev)) { p.intValue = sev; break; }
                        if (en.IndexOfAny(new[] { ',', '|' }) >= 0)
                        {
                            var enumType = TryGetEnumType(p);
                            if (enumType != null)
                            {
                                try { p.intValue = Convert.ToInt32(Enum.Parse(enumType, en.Replace('|', ','), true), Inv); break; }
                                catch (Exception ex) { LabDebug.Swallow("Inspector.EnumFlags.parse", ex); /* rơi xuống phân tách từng phần */ }
                            }
                            int mask = 0;
                            bool hasZeroAt0 = p.enumNames.Length > 0 && (string.Equals(p.enumNames[0], "Nothing", StringComparison.OrdinalIgnoreCase) || string.Equals(p.enumNames[0], "None", StringComparison.OrdinalIgnoreCase));
                            foreach (var rawPart in en.Split(new[] { ',', '|' }, StringSplitOptions.RemoveEmptyEntries))
                            {
                                string part = rawPart.Trim();
                                if (part == "" || string.Equals(part, "Nothing", StringComparison.OrdinalIgnoreCase) || string.Equals(part, "None", StringComparison.OrdinalIgnoreCase)) continue;
                                if (string.Equals(part, "Everything", StringComparison.OrdinalIgnoreCase) || string.Equals(part, "All", StringComparison.OrdinalIgnoreCase)) { mask = -1; continue; }
                                if (enumType != null)
                                {
                                    var names = Enum.GetNames(enumType);
                                    var vals = Enum.GetValues(enumType);
                                    int matched = Array.FindIndex(names, x => string.Equals(NormEnum(x), NormEnum(part), StringComparison.OrdinalIgnoreCase));
                                    if (matched >= 0) { mask |= Convert.ToInt32(vals.GetValue(matched), Inv); continue; }
                                }
                                int fIdx = FindEnumIndex(p, part);
                                if (fIdx < 0) throw new Exception(name + ": enum has no flag '" + part + "' (available: " + string.Join(", ", p.enumNames) + ")");
                                int bit = hasZeroAt0 ? (fIdx == 0 ? 0 : 1 << (fIdx - 1)) : (1 << fIdx);
                                mask |= bit;
                            }
                            p.intValue = mask;
                            break;
                        }
                        int idx = FindEnumIndex(p, en);
                        if (idx < 0)
                        {
                            var enumType = TryGetEnumType(p);
                            if (enumType != null && Enum.TryParse(enumType, en, true, out var parsed))
                            {
                                p.intValue = Convert.ToInt32(parsed, Inv);
                                break;
                            }
                            throw new Exception(name + ": enum has no '" + en + "' (available: " + string.Join(", ", p.enumNames) + ")");
                        }
                        p.enumValueIndex = idx;
                    }
                    else p.intValue = (int)Num(v, name);
                    break;
                case SerializedPropertyType.Color:
                    p.colorValue = ColorOf(v, name); break;
                case SerializedPropertyType.Vector2: { var f = Floats(v, 2, name); p.vector2Value = new Vector2(f[0], f[1]); break; }
                case SerializedPropertyType.Vector3: { var f = Floats(v, 3, name); p.vector3Value = new Vector3(f[0], f[1], f[2]); break; }
                case SerializedPropertyType.Vector4: { var f = Floats(v, 4, name); p.vector4Value = new Vector4(f[0], f[1], f[2], f[3]); break; }
                case SerializedPropertyType.Vector2Int: { var f = Floats(v, 2, name); p.vector2IntValue = new Vector2Int((int)f[0], (int)f[1]); break; }
                case SerializedPropertyType.Vector3Int: { var f = Floats(v, 3, name); p.vector3IntValue = new Vector3Int((int)f[0], (int)f[1], (int)f[2]); break; }
                case SerializedPropertyType.Rect: { var f = Floats(v, 4, name); p.rectValue = new Rect(f[0], f[1], f[2], f[3]); break; }
                case SerializedPropertyType.RectInt: { var f = Floats(v, 4, name); p.rectIntValue = new RectInt((int)f[0], (int)f[1], (int)f[2], (int)f[3]); break; }
                case SerializedPropertyType.Quaternion:
                    p.quaternionValue = ParseQuaternion(v, name); break;
                case SerializedPropertyType.Bounds:
                {
                    var bd = v as Dictionary<string, object> ?? throw new Exception(name + ": needs {\"center\": [x,y,z], \"size\": [x,y,z]}");
                    var c = Floats(bd.TryGetValue("center", out var cv) ? cv : null, 3, name + ".center");
                    var sz = bd.TryGetValue("size", out var szv) ? Floats(szv, 3, name + ".size") : Floats(bd.TryGetValue("extents", out var ex) ? ex : null, 3, name + ".extents").Select(x => x * 2).ToArray();
                    p.boundsValue = new Bounds(new Vector3(c[0], c[1], c[2]), new Vector3(sz[0], sz[1], sz[2]));
                    break;
                }
                case SerializedPropertyType.BoundsInt:
                {
                    var bd = v as Dictionary<string, object> ?? throw new Exception(name + ": needs {\"position\": [x,y,z], \"size\": [x,y,z]}");
                    var pos = Floats(bd.TryGetValue("position", out var pv) ? pv : null, 3, name + ".position");
                    var sz = Floats(bd.TryGetValue("size", out var szv) ? szv : null, 3, name + ".size");
                    p.boundsIntValue = new BoundsInt(new Vector3Int((int)pos[0], (int)pos[1], (int)pos[2]), new Vector3Int((int)sz[0], (int)sz[1], (int)sz[2]));
                    break;
                }
                case SerializedPropertyType.Hash128:
                    p.hash128Value = Hash128.Parse(v == null ? "" : Convert.ToString(v, Inv)); break;
                case SerializedPropertyType.AnimationCurve:
                    p.animationCurveValue = ParseCurve(v, name); break;
                case SerializedPropertyType.Gradient:
                    p.gradientValue = ParseGradient(v, name); break;
                case SerializedPropertyType.ObjectReference:
                    AssignRef(p, v, t, name); break;
                case SerializedPropertyType.Generic:
                case SerializedPropertyType.ManagedReference:
                {
                    if (p.propertyType == SerializedPropertyType.ManagedReference && v == null)
                    {
                        p.managedReferenceValue = null;
                        break;
                    }
                    var fields = v as Dictionary<string, object> ?? throw new Exception(name + " is a struct / class: needs { \"field name\": value }");
                    if (p.propertyType == SerializedPropertyType.ManagedReference && fields.TryGetValue("$type", out var tv))
                    {
                        if (tv == null || (tv is string ts && (ts == "" || ts == "null")))
                        {
                            p.managedReferenceValue = null;
                            break;
                        }
                        var mType = ResolveManagedRefType(Convert.ToString(tv, Inv).Trim(), name);
                        p.managedReferenceValue = Activator.CreateInstance(mType, true);
                    }
                    foreach (var kv in fields)
                    {
                        if (kv.Key == "$type" && p.propertyType == SerializedPropertyType.ManagedReference) continue;
                        var child = p.FindPropertyRelative(kv.Key) ?? p.FindPropertyRelative(Unpretty(kv.Key))
                            ?? throw new Exception(name + " has no " + kv.Key);
                        Assign(child, kv.Value, t, name + "." + kv.Key);
                    }
                    break;
                }
                default:
                    throw new Exception(name + ": setting type " + p.propertyType + " (" + p.type + ") is not supported yet");
            }
        }

        // "Assets/a.png" (asset chính, hoặc asset phụ đầu tiên đúng kiểu: ảnh -> Sprite), "Assets/a.png:tên", "go:Canvas/Panel", null
        static void AssignRef(SerializedProperty p, object v, Target t, string name)
        {
            if (v == null || v is string e && (e == "" || e == "null")) { p.objectReferenceValue = null; return; }
            string s = v as string ?? throw new Exception(name + ": a reference needs a string \"Assets/...\", \"Assets/...:name\", \"go:path/to/object\" or null");
            string want = RefType(p);
            UnityEngine.Object found;
            if (s.StartsWith("go:"))
            {
                if (t == null) throw new Exception(name + ": \"go:...\" only works in a scene / prefab; from an asset, reference \"Assets/...\"");
                var go = t.Find(s.Substring(3));
                found = want == "GameObject" || want == "Object" ? go
                    : (UnityEngine.Object)go.GetComponents<Component>().FirstOrDefault(c => c != null && TypeNames(c.GetType()).Contains(want))
                      ?? throw new Exception(name + ": " + s + " has no component " + want);
            }
            else if (want == "Font" && (string.Equals(s, "LegacyRuntime.ttf", StringComparison.OrdinalIgnoreCase) || string.Equals(s, "Arial.ttf", StringComparison.OrdinalIgnoreCase)))
            {
                found = BuiltinFont() ?? throw new Exception(name + ": builtin font not found");
            }
            else
            {
                string path = s, sub = null;
                int startIdx = s.StartsWith("Assets/") || s.StartsWith("Packages/") ? 0 : (s.Length > 2 ? 2 : 0);
                int colon = s.IndexOf(':', startIdx); // bỏ qua "C:" nếu có
                if (colon > 0) { path = s.Substring(0, colon); sub = s.Substring(colon + 1); }
                var all = AssetDatabase.LoadAllAssetsAtPath(path);
                if (all == null || all.Length == 0) throw new Exception(name + ": no asset at " + path);
                var main = AssetDatabase.LoadMainAssetAtPath(path);
                var pool = sub != null ? all.Where(o => o != null && o.name == sub).ToList() : new[] { main }.Concat(all.Where(o => o != main)).Where(o => o != null).ToList();
                if (pool.Count == 0) throw new Exception(name + ": " + path + " has no sub-asset '" + sub + "' (available: " + string.Join(", ", all.Where(o => o != null).Select(o => o.name).Distinct().Take(20)) + ")");
                found = want == "Object" ? pool[0] : pool.FirstOrDefault(o => TypeNames(o.GetType()).Contains(want));
                if (found == null && pool.FirstOrDefault() is GameObject pg && want != "GameObject")
                    found = pg.GetComponents<Component>().FirstOrDefault(c => c != null && TypeNames(c.GetType()).Contains(want)); // prefab -> component trên gốc
                if (found == null) throw new Exception(name + ": " + s + " has no asset of type " + want + " (available: " + string.Join(", ", pool.Select(o => o.GetType().Name).Distinct()) + ")");
            }
            p.objectReferenceValue = found;
            if (p.objectReferenceValue != found) throw new Exception(name + ": Unity rejected " + found.GetType().Name + " for a field of type " + want);
        }

        // "PPtr<Sprite>" / "PPtr<$Sprite>" -> "Sprite"
        static string RefType(SerializedProperty p)
        {
            string t = p.type;
            int a = t.IndexOf('<'), b = t.LastIndexOf('>');
            return a >= 0 && b > a ? t.Substring(a + 1, b - a - 1).TrimStart('$') : "Object";
        }

        // ---------- định dạng giá trị ----------

        // giá trị trên một dòng: struct thành {"tên": giá trị}, mảng thành [..] (tối đa 10 phần tử, cắt ở ~300 ký tự)
        static string FormatDeep(SerializedProperty p, int depth = 0)
        {
            string s;
            if (p.isArray && p.propertyType != SerializedPropertyType.String)
            {
                int n = p.arraySize;
                if (depth > 2) return "[" + n + " items]";
                var items = new List<string>();
                for (int i = 0; i < n && i < 10; i++) items.Add(FormatDeep(p.GetArrayElementAtIndex(i), depth + 1));
                s = "[" + string.Join(", ", items) + (n > 10 ? ", … +" + (n - 10) : "") + "]";
            }
            else if (p.propertyType == SerializedPropertyType.Generic || p.propertyType == SerializedPropertyType.ManagedReference)
            {
                if (depth > 2) return "{…}";
                var parts = new List<string>();
                var child = p.Copy();
                var end = p.GetEndProperty();
                if (child.NextVisible(true))
                    while (!SerializedProperty.EqualContents(child, end))
                    {
                        parts.Add(Quote(child.name) + ": " + FormatDeep(child.Copy(), depth + 1));
                        if (!child.NextVisible(false)) break;
                    }
                s = "{" + string.Join(", ", parts) + "}";
            }
            else return Format(p, out _);
            return s.Length <= 300 ? s : s.Substring(0, 300) + "…";
        }

        static string Format(SerializedProperty p, out string hint)
        {
            hint = null;
            switch (p.propertyType)
            {
                case SerializedPropertyType.Integer:
                case SerializedPropertyType.ArraySize:
                    return p.longValue.ToString(Inv);
                case SerializedPropertyType.LayerMask:
                {
                    int mask = p.intValue;
                    if (mask == 0) hint = "Nothing";
                    else if (mask == -1) hint = "Everything";
                    else
                    {
                        var names = new List<string>();
                        for (int i = 0; i < 32; i++)
                            if ((mask & (1 << i)) != 0)
                            {
                                string ln = LayerMask.LayerToName(i);
                                names.Add(string.IsNullOrEmpty(ln) ? i.ToString(Inv) : ln);
                            }
                        if (names.Count > 0) hint = string.Join("|", names);
                    }
                    return mask.ToString(Inv);
                }
                case SerializedPropertyType.Boolean: return p.boolValue ? "true" : "false";
                case SerializedPropertyType.Float: return p.type == "double" ? p.doubleValue.ToString("R", Inv) : F(p.floatValue);
                case SerializedPropertyType.String: return Quote(Short(p.stringValue, MaxString));
                case SerializedPropertyType.Character: return Quote(((char)p.intValue).ToString());
                case SerializedPropertyType.Enum:
                    if (p.enumValueIndex >= 0 && p.enumValueIndex < p.enumNames.Length) return Quote(p.enumNames[p.enumValueIndex]);
                    hint = "flags enum, " + string.Join("|", p.enumNames);
                    return p.intValue.ToString(Inv);
                case SerializedPropertyType.Color: { var c = p.colorValue; return Vec(c.r, c.g, c.b, c.a); }
                case SerializedPropertyType.Vector2: { var x = p.vector2Value; return Vec(x.x, x.y); }
                case SerializedPropertyType.Vector3: { var x = p.vector3Value; return Vec(x.x, x.y, x.z); }
                case SerializedPropertyType.Vector4: { var x = p.vector4Value; return Vec(x.x, x.y, x.z, x.w); }
                case SerializedPropertyType.Vector2Int: { var x = p.vector2IntValue; return Vec(x.x, x.y); }
                case SerializedPropertyType.Vector3Int: { var x = p.vector3IntValue; return Vec(x.x, x.y, x.z); }
                case SerializedPropertyType.Rect: { var x = p.rectValue; hint = "x, y, w, h"; return Vec(x.x, x.y, x.width, x.height); }
                case SerializedPropertyType.RectInt: { var x = p.rectIntValue; hint = "x, y, w, h"; return Vec(x.x, x.y, x.width, x.height); }
                case SerializedPropertyType.Quaternion:
                {
                    var q = p.quaternionValue;
                    var e = q.eulerAngles;
                    hint = "euler " + Vec(e.x, e.y, e.z);
                    return Vec(q.x, q.y, q.z, q.w);
                }
                case SerializedPropertyType.Bounds:
                {
                    var b = p.boundsValue;
                    return "{\"center\": " + Vec(b.center.x, b.center.y, b.center.z) + ", \"size\": " + Vec(b.size.x, b.size.y, b.size.z) + "}";
                }
                case SerializedPropertyType.BoundsInt:
                {
                    var b = p.boundsIntValue;
                    return "{\"position\": " + Vec(b.position.x, b.position.y, b.position.z) + ", \"size\": " + Vec(b.size.x, b.size.y, b.size.z) + "}";
                }
                case SerializedPropertyType.Hash128:
                    return Quote(p.hash128Value.ToString());
                case SerializedPropertyType.ObjectReference:
                {
                    var o = p.objectReferenceValue;
                    hint = RefType(p);
                    if (o == null) return p.objectReferenceInstanceIDValue != 0 ? "null  (missing reference)" : "null";
                    hint = o.GetType().Name;
                    return Quote(RefString(o));
                }
                case SerializedPropertyType.AnimationCurve: return FormatCurve(p.animationCurveValue);
                case SerializedPropertyType.Gradient: return FormatGradient(p.gradientValue);
                default: hint = p.type; return "\"(" + p.propertyType + ")\"";
            }
        }

        static string RefString(UnityEngine.Object o)
        {
            string path = AssetDatabase.GetAssetPath(o);
            if (!string.IsNullOrEmpty(path))
                return AssetDatabase.IsMainAsset(o) ? path : path + ":" + o.name;
            var go = o as GameObject ?? (o as Component)?.gameObject;
            return go != null ? "go:" + Target.PathOf(go) : o.name;
        }

        // ---------- chọn component ----------

        // "" = GameObject + mọi component; "Image" / "UnityEngine.UI.Image" / "Image#1" (cái thứ 2 cùng kiểu) / "GameObject"
        internal static List<(string label, UnityEngine.Object obj)> Pick(GameObject go, string spec)
        {
            var all = new List<(string, UnityEngine.Object)> { ("GameObject", go) };
            var count = new Dictionary<string, int>();
            foreach (var c in go.GetComponents<Component>())
            {
                if (c == null) continue;
                string n = c.GetType().Name;
                count.TryGetValue(n, out var k);
                count[n] = k + 1;
                all.Add((k == 0 ? n : n + "#" + k, c));
            }
            if (spec == "") return all;
            string typeName = spec, idx = null;
            int hash = spec.IndexOf('#');
            if (hash > 0) { typeName = spec.Substring(0, hash); idx = spec.Substring(hash + 1); }
            var hits = all.Where(x => TypeNames(x.Item2.GetType()).Any(n => string.Equals(n, typeName, StringComparison.OrdinalIgnoreCase))).ToList();
            if (idx != null) hits = int.TryParse(idx, out var i) && i >= 0 && i < hits.Count ? new List<(string, UnityEngine.Object)> { hits[i] } : new List<(string, UnityEngine.Object)>();
            if (hits.Count == 0) throw new Exception(Target.PathOf(go) + " has no component " + spec + " (available: " + string.Join(", ", all.Select(x => x.Item1)) + ")");
            return hits;
        }

        // tên ngắn và đầy đủ của kiểu và các lớp cha (để "Graphic" khớp Image, "Behaviour" khớp script...)
        static IEnumerable<string> TypeNames(Type type)
        {
            for (var x = type; x != null && x != typeof(object); x = x.BaseType)
            {
                yield return x.Name;
                if (x.FullName != null) yield return x.FullName;
            }
        }

        // ---------- tiện ích ----------

        // m_List.Array.data[3].x <-> m_List[3].x ; m_List.Array.size <-> m_List.size
        static readonly System.Text.RegularExpressions.Regex UnprettyRx = new System.Text.RegularExpressions.Regex(@"(?<!\.Array\.data)\[(\d+)\]", System.Text.RegularExpressions.RegexOptions.Compiled);
        static string Pretty(string path) => path.Replace(".Array.data[", "[").Replace(".Array.size", ".size");
        static string Unpretty(string path)
        {
            var s = path.IndexOf('[') >= 0 ? UnprettyRx.Replace(path, ".Array.data[$1]") : path;
            return s.EndsWith(".size", StringComparison.Ordinal) && !s.EndsWith(".Array.size", StringComparison.Ordinal) ? s.Substring(0, s.Length - 5) + ".Array.size" : s;
        }

        static string F(float f) => float.IsNaN(f) || float.IsInfinity(f) ? Quote(f.ToString(Inv)) : f.ToString("R", Inv);
        static string Vec(params float[] f) => "[" + string.Join(", ", f.Select(F)) + "]";
        static string Vec(params int[] f) => "[" + string.Join(", ", f.Select(x => x.ToString(Inv))) + "]";
        static string Quote(string s) => PsAssistant.UI.Editor.Json.Write(s);
        static string Short(string s, int max) => s == null ? "" : s.Length <= max ? s : s.Substring(0, max) + "…";

        static double Num(object v, string name)
        {
            if (v is double d) return d;
            if (v is long lv) return lv;
            if (v is int iv) return iv;
            if (v is float fv) return fv;
            if (v is bool b) return b ? 1 : 0;
            if (v is string s && double.TryParse(s, NumberStyles.Float, Inv, out var x)) return x;
            throw new Exception(name + ": expected a number, got " + PsAssistant.UI.Editor.Json.Write(v));
        }

        static List<double> FloatList(object v, string name)
        {
            if (v is List<object> l) return l.Select(x => Num(x, name)).ToList();
            if (v is Dictionary<string, object> d)
                return new[] { "x", "y", "z", "w" }.TakeWhile(d.ContainsKey).Select(k => Num(d[k], name)).ToList();
            throw new Exception(name + ": expected a number array [x, y, ...], got " + PsAssistant.UI.Editor.Json.Write(v));
        }

        static float[] Floats(object v, int n, string name)
        {
            var l = FloatList(v, name);
            if (l.Count != n) throw new Exception(name + ": expected " + n + " numbers, got " + l.Count);
            return l.Select(x => (float)x).ToArray();
        }

        static Color ColorOf(object v, string name)
        {
            if (v is string s)
            {
                if (ColorUtility.TryParseHtmlString(s, out var c)) return c;
                throw new Exception(name + ": cannot parse color '" + s + "' (use [r, g, b, a] 0..1 or \"#RRGGBBAA\")");
            }
            if (v is Dictionary<string, object> d)
                return new Color((float)Num(d["r"], name), (float)Num(d["g"], name), (float)Num(d["b"], name), d.ContainsKey("a") ? (float)Num(d["a"], name) : 1f);
            var l = FloatList(v, name);
            if (l.Count != 3 && l.Count != 4) throw new Exception(name + ": a color needs 3 or 4 numbers (0..1)");
            return new Color((float)l[0], (float)l[1], (float)l[2], l.Count == 4 ? (float)l[3] : 1f);
        }

        static Quaternion ParseQuaternion(object v, string name)
        {
            var src = v is Dictionary<string, object> qd && qd.TryGetValue("euler", out var e) ? e : v;
            var f = FloatList(src, name);
            if (f.Count == 3 || !ReferenceEquals(src, v)) { var eu = Floats(src, 3, name); return Quaternion.Euler(eu[0], eu[1], eu[2]); }
            var q = Floats(v, 4, name);
            return new Quaternion(q[0], q[1], q[2], q[3]);
        }

        static int FindEnumIndex(SerializedProperty p, string en)
        {
            int idx = Array.FindIndex(p.enumNames, x => string.Equals(x, en, StringComparison.OrdinalIgnoreCase));
            if (idx < 0) idx = Array.FindIndex(p.enumDisplayNames, x => string.Equals(x, en, StringComparison.OrdinalIgnoreCase));
            if (idx < 0) idx = Array.FindIndex(p.enumNames, x => string.Equals(NormEnum(x), NormEnum(en), StringComparison.OrdinalIgnoreCase));
            if (idx < 0) idx = Array.FindIndex(p.enumDisplayNames, x => string.Equals(NormEnum(x), NormEnum(en), StringComparison.OrdinalIgnoreCase));
            return idx;
        }

        static Type TryGetEnumType(SerializedProperty p)
        {
            try
            {
                var cur = p.serializedObject.targetObject?.GetType();
                if (cur == null) return null;
                var segs = p.propertyPath.Replace(".Array.data[", "[").Split('.');
                foreach (var raw in segs)
                {
                    int br = raw.IndexOf('[');
                    string fname = br >= 0 ? raw.Substring(0, br) : raw;
                    FieldInfo fi = null;
                    for (var t = cur; t != null && fi == null; t = t.BaseType)
                        fi = t.GetField(fname, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
                    if (fi == null) return null;
                    cur = fi.FieldType;
                    if (br >= 0)
                    {
                        if (cur.IsArray) cur = cur.GetElementType();
                        else if (cur.IsGenericType) cur = cur.GetGenericArguments()[0];
                    }
                }
                return cur != null && cur.IsEnum ? cur : null;
            }
            catch (Exception ex) { LabDebug.Swallow("Inspector.TryGetEnumType", ex); return null; }
        }

        static int ParseLayerMask(object v, string name)
        {
            if (v is List<object> list)
            {
                int mask = 0;
                foreach (var item in list) mask |= ParseSingleLayerBit(item, name);
                return mask;
            }
            if (v is string s)
            {
                s = s.Trim();
                if (s == "" || string.Equals(s, "Nothing", StringComparison.OrdinalIgnoreCase) || string.Equals(s, "None", StringComparison.OrdinalIgnoreCase)) return 0;
                if (string.Equals(s, "Everything", StringComparison.OrdinalIgnoreCase) || string.Equals(s, "All", StringComparison.OrdinalIgnoreCase)) return -1;
                if (int.TryParse(s, NumberStyles.Integer, Inv, out int raw)) return raw;
                int mask = 0;
                foreach (var part in s.Split(new[] { '|', ',' }, StringSplitOptions.RemoveEmptyEntries))
                    mask |= ParseSingleLayerBit(part.Trim(), name);
                return mask;
            }
            return (int)Num(v, name);
        }

        static int ParseSingleLayerBit(object item, string name)
        {
            if (item is long lv) { int li = (int)lv; if (li < 0 || li > 31) throw new Exception(name + ": layer index must be 0..31"); return 1 << li; }
            if (item is int ii) { if (ii < 0 || ii > 31) throw new Exception(name + ": layer index must be 0..31"); return 1 << ii; }
            if (item is double d) { int li = (int)d; if (li < 0 || li > 31) throw new Exception(name + ": layer index must be 0..31"); return 1 << li; }
            string s = Convert.ToString(item, Inv)?.Trim() ?? "";
            if (string.Equals(s, "Everything", StringComparison.OrdinalIgnoreCase)) return -1;
            if (string.Equals(s, "Nothing", StringComparison.OrdinalIgnoreCase)) return 0;
            if (int.TryParse(s, NumberStyles.Integer, Inv, out int idx) && idx >= 0 && idx <= 31) return 1 << idx;
            int layer = LayerMask.NameToLayer(s);
            if (layer < 0) throw new Exception(name + ": unknown layer '" + s + "'");
            return 1 << layer;
        }

        static string FormatCurve(AnimationCurve c)
        {
            if (c == null || c.length == 0) return "[]";
            var parts = new List<string>(c.length);
            foreach (var k in c.keys)
                parts.Add("{\"time\": " + F(k.time) + ", \"value\": " + F(k.value) + ", \"inTangent\": " + F(k.inTangent) + ", \"outTangent\": " + F(k.outTangent) + "}");
            return "[" + string.Join(", ", parts) + "]";
        }

        static AnimationCurve ParseCurve(object v, string name)
        {
            var list = v as List<object> ?? throw new Exception(name + ": AnimationCurve needs [{\"time\":0,\"value\":0,\"inTangent\"?:0,\"outTangent\"?:0}, ...] or [[t,v], ...]");
            var keys = new Keyframe[list.Count];
            for (int i = 0; i < list.Count; i++)
            {
                if (list[i] is Dictionary<string, object> kd)
                {
                    float t = (float)Num(kd.TryGetValue("time", out var tv) ? tv : 0d, name + "[" + i + "].time");
                    float val = (float)Num(kd.TryGetValue("value", out var vv) ? vv : 0d, name + "[" + i + "].value");
                    float inT = kd.TryGetValue("inTangent", out var itv) ? (float)Num(itv, name + "[" + i + "].inTangent") : 0f;
                    float outT = kd.TryGetValue("outTangent", out var otv) ? (float)Num(otv, name + "[" + i + "].outTangent") : 0f;
                    var kf = new Keyframe(t, val, inT, outT);
                    if (kd.TryGetValue("inWeight", out var iwv)) kf.inWeight = (float)Num(iwv, name + "[" + i + "].inWeight");
                    if (kd.TryGetValue("outWeight", out var owv)) kf.outWeight = (float)Num(owv, name + "[" + i + "].outWeight");
                    keys[i] = kf;
                }
                else
                {
                    var pair = Floats(list[i], 2, name + "[" + i + "]");
                    keys[i] = new Keyframe(pair[0], pair[1]);
                }
            }
            return new AnimationCurve(keys);
        }

        static string FormatGradient(Gradient g)
        {
            if (g == null) return "null";
            var cks = g.colorKeys.Select(k => "{\"color\": " + Vec(k.color.r, k.color.g, k.color.b, 1f) + ", \"time\": " + F(k.time) + "}");
            var aks = g.alphaKeys.Select(k => "{\"alpha\": " + F(k.alpha) + ", \"time\": " + F(k.time) + "}");
            return "{\"mode\": " + Quote(g.mode.ToString()) + ", \"colorKeys\": [" + string.Join(", ", cks) + "], \"alphaKeys\": [" + string.Join(", ", aks) + "]}";
        }

        static Gradient ParseGradient(object v, string name)
        {
            var d = v as Dictionary<string, object> ?? throw new Exception(name + ": Gradient needs {\"colorKeys\": [{\"color\":[r,g,b],\"time\":0}], \"alphaKeys\": [{\"alpha\":1,\"time\":0}], \"mode\"?: \"Blend\"}");
            var g = new Gradient();
            if (d.TryGetValue("mode", out var mv) && mv is string ms && Enum.TryParse<GradientMode>(ms, true, out var gm)) g.mode = gm;
            GradientColorKey[] cks = g.colorKeys;
            if (d.TryGetValue("colorKeys", out var ckv) && ckv is List<object> cl)
            {
                cks = new GradientColorKey[cl.Count];
                for (int i = 0; i < cl.Count; i++)
                {
                    var kd = cl[i] as Dictionary<string, object> ?? throw new Exception(name + ".colorKeys[" + i + "] needs {\"color\": ..., \"time\": ...}");
                    var col = ColorOf(kd.TryGetValue("color", out var colv) ? colv : null, name + ".colorKeys[" + i + "].color");
                    float time = (float)Num(kd.TryGetValue("time", out var tv) ? tv : 0d, name + ".colorKeys[" + i + "].time");
                    cks[i] = new GradientColorKey(col, time);
                }
            }
            GradientAlphaKey[] aks = g.alphaKeys;
            if (d.TryGetValue("alphaKeys", out var akv) && akv is List<object> al)
            {
                aks = new GradientAlphaKey[al.Count];
                for (int i = 0; i < al.Count; i++)
                {
                    var kd = al[i] as Dictionary<string, object> ?? throw new Exception(name + ".alphaKeys[" + i + "] needs {\"alpha\": ..., \"time\": ...}");
                    float alpha = (float)Num(kd.TryGetValue("alpha", out var av) ? av : 1d, name + ".alphaKeys[" + i + "].alpha");
                    float time = (float)Num(kd.TryGetValue("time", out var tv) ? tv : 0d, name + ".alphaKeys[" + i + "].time");
                    aks[i] = new GradientAlphaKey(alpha, time);
                }
            }
            g.SetKeys(cks, aks);
            return g;
        }

        static Dictionary<string, List<Type>> managedRefTypes;
        static Type ResolveManagedRefType(string typeName, string propName)
        {
            if (string.IsNullOrEmpty(typeName)) throw new Exception(propName + ".$type cannot be empty");
            if (managedRefTypes == null)
            {
                managedRefTypes = new Dictionary<string, List<Type>>(StringComparer.OrdinalIgnoreCase);
                foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
                {
                    if (asm.IsDynamic) continue;
                    Type[] ts;
                    try { ts = asm.GetTypes(); } catch (ReflectionTypeLoadException e) { ts = e.Types.Where(x => x != null).ToArray(); }
                    foreach (var t in ts)
                    {
                        if (t.IsAbstract || t.IsInterface || t.IsGenericTypeDefinition || typeof(UnityEngine.Object).IsAssignableFrom(t)) continue;
                        if (!t.IsSerializable && !t.IsValueType) continue;
                        foreach (var key in new[] { t.Name, t.FullName }.Where(k => !string.IsNullOrEmpty(k)).Distinct())
                        {
                            if (!managedRefTypes.TryGetValue(key, out var l)) managedRefTypes[key] = l = new List<Type>();
                            l.Add(t);
                        }
                    }
                }
            }
            if (!managedRefTypes.TryGetValue(typeName, out var hits) || hits.Count == 0)
                throw new Exception(propName + ".$type: serializable type '" + typeName + "' not found");
            var exact = hits.FirstOrDefault(x => string.Equals(x.FullName, typeName, StringComparison.OrdinalIgnoreCase));
            if (exact != null) return exact;
            if (hits.Count == 1) return hits[0];
            var nonEd = hits.Where(x => !x.Assembly.GetName().Name.Contains("Editor")).ToList();
            if (nonEd.Count == 1) return nonEd[0];
            throw new Exception(propName + ".$type: '" + typeName + "' is ambiguous: " + string.Join(", ", hits.Select(x => x.FullName)));
        }

        static string Str(Dictionary<string, object> a, string k) => a.TryGetValue(k, out var v) && v != null ? Convert.ToString(v, Inv).Trim() : "";
        static int Int(Dictionary<string, object> a, string k, int def) => a.TryGetValue(k, out var v) ? (v is long lv ? (int)lv : v is int iv ? iv : v is double d ? (int)d : v is string str && int.TryParse(str, NumberStyles.Integer, Inv, out var n) ? n : def) : def;
        static List<object> Arr(Dictionary<string, object> a, string k) => a.TryGetValue(k, out var v) ? v as List<object> ?? (v is string s && s != "" ? s.Split(',').Select(x => (object)x.Trim()).ToList() : null) : null;
    }
}
