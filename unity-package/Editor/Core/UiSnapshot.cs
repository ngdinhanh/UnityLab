// ui: ảnh chụp UI dạng ngữ nghĩa, để AI biết màn hình đang ra sao bằng chữ (rẻ hơn ảnh, bắt được lỗi vị trí / bị che / bấm không được).
//   POST /ui { root?, all?, max? }  -> { ok, screen, items: [{ id, role, text?, path, rect: [x, y, w, h], interactable, covered?, offscreen?, off? }] }
// Mỗi phần tử: nút / toggle / slider / thanh cuộn / ô nhập / dropdown / vùng cuộn (Selectable, ScrollRect) và chữ không nằm trong phần tử
// bấm được. rect: pixel trên màn hình (gốc dưới trái như input tap). covered: đường dẫn object nằm trên cùng ở tâm phần tử (raycast của
// EventSystem) khi đó không phải chính nó / con của nó: bấm vào đó sẽ trúng object kia. id: 4 ký tự băm từ đường dẫn, ổn định giữa các lần chụp
// (client dùng để so hai lần chụp, và input tap nhận "#id"). Chỉ object đang bật (all: true thì cả object tắt).
using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEngine;
#if UNITYLAB_UGUI
using UnityEngine.EventSystems;
using UnityEngine.UI;
#endif

#if UNITYLAB_SAT_UGUI
using UnityLab;
namespace UnityLab.SatUgui
#else
namespace UnityLab
#endif
{
#if UNITYLAB_SAT_UGUI
    [InitializeOnLoad]
    internal static class UiSnapshotHook
    {
        static UiSnapshotHook()
        {
            UguiHooks.UiSnapshotRun = UiSnapshot.Run;
            UguiHooks.UiHitRun = UiSnapshot.Hit;
        }
    }
#endif

    internal static class UiSnapshot
    {
        static readonly System.Globalization.CultureInfo Inv = System.Globalization.CultureInfo.InvariantCulture;
        static System.Reflection.MethodInfo s_playModeViewTargetSize;
        static bool s_playModeViewProbed;

        internal static Vector2 GetGameViewSize()
        {
            if (EditorApplication.isPlaying)
                return new Vector2(Math.Max(1, Screen.width), Math.Max(1, Screen.height));
            try
            {
                if (!s_playModeViewProbed)
                {
                    s_playModeViewProbed = true;
                    var tPmv = Type.GetType("UnityEditor.PlayModeView, UnityEditor");
                    s_playModeViewTargetSize = tPmv?.GetMethod("GetMainPlayModeViewTargetSize",
                        System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public);
                }
                if (s_playModeViewTargetSize != null && s_playModeViewTargetSize.Invoke(null, null) is Vector2 pmvSz && pmvSz.x >= 2f && pmvSz.y >= 2f)
                    return pmvSz;
            }
            catch (Exception ex) { LabDebug.Swallow("UiSnapshot.GetGameViewSize.pmv", ex); }
            try
            {
                var gvSz = Handles.GetMainGameViewSize();
                if (gvSz.x >= 2f && gvSz.y >= 2f) return gvSz;
            }
            catch (Exception ex) { LabDebug.Swallow("UiSnapshot.GetGameViewSize.handles", ex); }
            return new Vector2(Math.Max(1, PlayerSettings.defaultScreenWidth), Math.Max(1, PlayerSettings.defaultScreenHeight));
        }

        static HashSet<string> ParseFields(Dictionary<string, object> a)
        {
            if (a == null || !a.TryGetValue("fields", out var fv) || fv == null) return null;
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (fv is System.Collections.IEnumerable list && !(fv is string))
            {
                foreach (var item in list)
                {
                    string s = Convert.ToString(item, Inv)?.Trim();
                    if (!string.IsNullOrEmpty(s)) set.Add(s);
                }
            }
            else if (fv is string fs)
            {
                foreach (var part in fs.Split(','))
                {
                    string s = part.Trim();
                    if (!string.IsNullOrEmpty(s)) set.Add(s);
                }
            }
            return set.Count > 0 ? set : null;
        }

        static List<object> FilterRowList(List<object> items, HashSet<string> fields)
        {
            if (fields == null || items == null) return items;
            var filtered = new List<object>(items.Count);
            foreach (var item in items)
            {
                if (item is Dictionary<string, object> row)
                {
                    var nr = new Dictionary<string, object>(StringComparer.Ordinal);
                    foreach (var kv in row)
                        if (fields.Contains(kv.Key)) nr[kv.Key] = kv.Value;
                    filtered.Add(nr);
                }
                else filtered.Add(item);
            }
            return filtered;
        }

        public static Dictionary<string, object> Run(Dictionary<string, object> a)
        {
#if !UNITYLAB_UGUI
            if (UguiHooks.UiSnapshotRun != null) return UguiHooks.UiSnapshotRun(a);
            bool all = a.TryGetValue("all", out var av) && av is bool b && b;
            int max = a.TryGetValue("max", out var mv) && mv != null ? Convert.ToInt32(mv, Inv) : 300;
            string root = a.TryGetValue("root", out var rv) ? rv as string : null;
            var fields = ParseFields(a);
            var items = new List<object>();
            using (var t = Target.Open(a, false))
            {
                IEnumerable<GameObject> roots = string.IsNullOrEmpty(root) ? t.Roots : new[] { t.Find(root) };
                UiToolkitHelper.CollectItems(roots, all, max, items, Id);
            }
            var issues = AnnotateLayoutIssues(items);
            var gvSize = GetGameViewSize();
            int sw = Mathf.RoundToInt(gvSize.x), sh = Mathf.RoundToInt(gvSize.y);
            var safe = EditorApplication.isPlaying ? Screen.safeArea : new Rect(0, 0, sw, sh);
            return new Dictionary<string, object>
            {
                ["ok"] = true,
                ["screen"] = sw + "x" + sh,
                ["safeArea"] = new List<object> { Math.Round(safe.x), Math.Round(safe.y), Math.Round(safe.width), Math.Round(safe.height) },
                ["playing"] = EditorApplication.isPlaying,
                ["items"] = FilterRowList(items, fields),
                ["issues"] = issues,
                ["truncated"] = items.Count >= max,
            };
#else
            bool all = a.TryGetValue("all", out var av) && av is bool b && b;
            int max = a.TryGetValue("max", out var mv) && mv != null ? Convert.ToInt32(mv, Inv) : 300;
            string root = a.TryGetValue("root", out var rv) ? rv as string : null;
            var fields = ParseFields(a);
            var items = new List<object>();
            var seen = new HashSet<GameObject>();
            var es = EventSystem.current;
            var gvSize = GetGameViewSize();
            int sw = Mathf.RoundToInt(gvSize.x), sh = Mathf.RoundToInt(gvSize.y);
            var safe = EditorApplication.isPlaying ? Screen.safeArea : new Rect(0, 0, sw, sh);
            Canvas.ForceUpdateCanvases();
            using (var t = Target.Open(a, false))
            {
                IEnumerable<GameObject> roots = t.Roots;
                if (!string.IsNullOrEmpty(root)) roots = new[] { t.Find(root) };
                var rootList = roots.ToList();
                foreach (var r in rootList)
                {
                    foreach (var tr in r.GetComponentsInChildren<RectTransform>(all))
                    {
                        if (items.Count >= max) break;
                        var go = tr.gameObject;
                        if (seen.Contains(go)) continue;
                        string role = Role(go, out var label);
                        if (role == null) continue;
                        // chữ nằm trong phần tử bấm được: đã là nhãn của phần tử đó
                        if (role == "text" && go.GetComponentInParent<Selectable>(true) != null) continue;
                        seen.Add(go);
                        items.Add(Item(go, tr, role, label, es, sw, sh, safe));
                    }
                }
                if (items.Count < max)
                    UiToolkitHelper.CollectItems(rootList, all, max, items, Id);
            }
            var issues = AnnotateLayoutIssues(items);
            return new Dictionary<string, object>
            {
                ["ok"] = true,
                ["screen"] = sw + "x" + sh,
                ["safeArea"] = new List<object> { Math.Round(safe.x), Math.Round(safe.y), Math.Round(safe.width), Math.Round(safe.height) },
                ["playing"] = EditorApplication.isPlaying,
                ["items"] = FilterRowList(items, fields),
                ["issues"] = issues,
                ["truncated"] = items.Count >= max,
            };
#endif
        }

        // POST /hit { at: [x,y] | path | { path, offset }, physics?: bool }
        // Trả toàn bộ chồng raycast UI theo thứ tự (EventSystem.RaycastAll + UI Toolkit IPanel.PickAll) + chẩn đoán nguyên nhân vì sao một object không nhận click + physics raycast.
        public static Dictionary<string, object> Hit(Dictionary<string, object> a)
        {
#if !UNITYLAB_UGUI
            if (UguiHooks.UiHitRun != null) return UguiHooks.UiHitRun(a);
            return HitCore(a, withUgui: false);
#else
            return HitCore(a, withUgui: true);
#endif
        }

        static Dictionary<string, object> HitCore(Dictionary<string, object> a, bool withUgui)
        {
            var inv = System.Globalization.CultureInfo.InvariantCulture;
            if (a.TryGetValue("whyNoCollision", out var wncVal) && wncVal != null)
                return PhysicsDebug.WhyNoCollision(a, wncVal);
            if (a.ContainsKey("origin"))
                return PhysicsDebug.SpatialQuery(a);
            object atVal = a.TryGetValue("at", out var av) ? av : (a.TryGetValue("path", out var pv) ? pv : null);
            if (atVal == null) return Commands.Err("hit requires 'at' ([x,y] / GameObject path / ui:... / { path, offset }), 'origin' (+ dir/radius for spatial physics), or 'whyNoCollision' ([pathA, pathB])");
            bool wantPhysics = a.TryGetValue("physics", out var phv) && phv is bool phb && phb;

            GameObject targetGo = null;
            UnityEngine.UIElements.UIDocument targetUiDoc = null;
            UnityEngine.UIElements.VisualElement targetUiElem = null;
            Target openedTarget = null;
            try
            {
            Vector2 pt;
            if (atVal is List<object> coords && coords.Count == 2)
            {
                pt = new Vector2(Convert.ToSingle(coords[0], inv), Convert.ToSingle(coords[1], inv));
            }
            else
            {
                string tpath = atVal as string;
                Vector2 offset = Vector2.zero;
                if (atVal is Dictionary<string, object> d)
                {
                    tpath = d.TryGetValue("path", out var dp) ? Convert.ToString(dp, inv) : null;
                    if (d.TryGetValue("offset", out var dov) && dov is List<object> ol && ol.Count == 2)
                        offset = new Vector2(Convert.ToSingle(ol[0], inv), Convert.ToSingle(ol[1], inv));
                }
                if (string.IsNullOrEmpty(tpath)) return Commands.Err("hit 'at' needs [x, y], a GameObject path, or a UI Toolkit path");
                if (UiToolkitHelper.IsUiToolkitPath(tpath))
                {
                    if (!UiToolkitHelper.TryResolvePath(tpath, out targetUiDoc, out targetUiElem))
                        return Commands.Err("UI Toolkit element not found: " + tpath);
                    pt = UiToolkitHelper.PanelToScreenRect(targetUiElem).center + offset;
                }
                else
                {
                    openedTarget = Target.Open(a, false);
                    targetGo = openedTarget.Find(tpath);
#if UNITYLAB_UGUI
                    if (withUgui && targetGo.transform is RectTransform rt) pt = ScreenRect(rt).center + offset;
                    else
#endif
                    {
                        var cam = Camera.main ?? Camera.allCameras.FirstOrDefault();
                        if (cam == null) return Commands.Err("no camera to project " + tpath + " to screen");
                        var rs = targetGo.GetComponentsInChildren<Renderer>(false);
                        Vector3 world = targetGo.transform.position;
                        if (rs.Length > 0) { var b = rs[0].bounds; for (int i = 1; i < rs.Length; i++) b.Encapsulate(rs[i].bounds); world = b.center; }
                        Vector3 sp = cam.WorldToScreenPoint(world);
                        if (sp.z < 0f) return Commands.Err(tpath + " is behind camera " + cam.name);
                        pt = new Vector2(sp.x, sp.y) + offset;
                    }
                }
            }

            var uiHits = new List<object>();
            bool hasEventSystem = false;
#if UNITYLAB_UGUI
            var rawHits = new List<RaycastResult>();
            EventSystem es = null;
            if (withUgui)
            {
                Canvas.ForceUpdateCanvases();
                es = EventSystem.current;
                hasEventSystem = es != null;
                if (es != null)
                {
                    es.RaycastAll(new PointerEventData(es) { position = pt }, rawHits);
                    for (int i = 0; i < rawHits.Count; i++)
                    {
                        var hr = rawHits[i];
                        var go = hr.gameObject;
                        var canvas = go != null ? go.GetComponentInParent<Canvas>() : null;
                        var g = go != null ? go.GetComponent<Graphic>() : null;
                        uiHits.Add(new Dictionary<string, object>
                        {
                            ["rank"] = i + 1,
                            ["path"] = go != null ? Target.PathOf(go) : "(null)",
                            ["backend"] = "ugui",
                            ["depth"] = hr.depth,
                            ["sortingLayer"] = SortingLayer.IDToName(hr.sortingLayer),
                            ["sortingOrder"] = hr.sortingOrder,
                            ["canvas"] = canvas != null ? Target.PathOf(canvas.gameObject) : "",
                            ["raycastTarget"] = g != null && g.raycastTarget,
                            ["module"] = hr.module != null ? hr.module.GetType().Name : "",
                            ["distance"] = Math.Round(hr.distance, 3),
                        });
                    }
                }
            }
#endif
            UiToolkitHelper.CollectHits(pt, uiHits);

            var gvSz = GetGameViewSize();
            var fields = ParseFields(a);
            var res = new Dictionary<string, object>
            {
                ["ok"] = true,
                ["point"] = new List<object> { Math.Round(pt.x, 1), Math.Round(pt.y, 1) },
                ["screen"] = Mathf.RoundToInt(gvSz.x) + "x" + Mathf.RoundToInt(gvSz.y),
                ["hasEventSystem"] = hasEventSystem,
                ["uiHits"] = FilterRowList(uiHits, fields),
            };

            if (targetUiElem != null)
            {
                res["target"] = UiToolkitHelper.ElementPath(targetUiDoc, targetUiElem);
                res["targetDiagnosis"] = UiToolkitHelper.DiagnoseElement(targetUiDoc, targetUiElem);
            }
#if UNITYLAB_UGUI
            else if (targetGo != null && withUgui)
            {
                res["target"] = Target.PathOf(targetGo);
                res["targetDiagnosis"] = DiagnoseTarget(targetGo, pt, rawHits, es);
            }
#endif
            else if (targetGo != null)
            {
                res["target"] = Target.PathOf(targetGo);
            }

            if (wantPhysics || uiHits.Count == 0)
            {
                var phys = CollectPhysicsHits(pt);
                if (phys.Count > 0 || wantPhysics) res["physicsHits"] = FilterRowList(phys, fields);
            }
            return res;
            }
            finally { openedTarget?.Dispose(); }
        }

#if UNITYLAB_UGUI
        static string DiagnoseTarget(GameObject go, Vector2 pt, List<RaycastResult> hits, EventSystem es)
        {
            if (!go.activeInHierarchy) return "GameObject is inactive in hierarchy";
            if (!CanvasEnabled(go)) return "an ancestor Canvas component is disabled (Canvas.enabled == false)";
            bool groupsOk = GroupsAllow(go, out bool hiddenByAlpha);
            if (hiddenByAlpha) return "hidden by ancestor CanvasGroup (alpha == 0)";
            if (!groupsOk)
            {
                foreach (var g in go.GetComponentsInParent<CanvasGroup>())
                {
                    if (!g.blocksRaycasts) return "blocked by CanvasGroup.blocksRaycasts = false on " + Target.PathOf(g.gameObject);
                    if (!g.interactable) return "disabled by CanvasGroup.interactable = false on " + Target.PathOf(g.gameObject);
                    if (g.ignoreParentGroups) break;
                }
            }
            var sel = go.GetComponent<Selectable>();
            if (sel != null && !sel.interactable) return "Selectable.interactable is false on " + Target.PathOf(go);
            if (go.transform is RectTransform rt)
            {
                var rect = ScreenRect(rt);
                var gvSz = GetGameViewSize();
                if (rect.width <= 0 || rect.height <= 0 || !new Rect(0, 0, gvSz.x, gvSz.y).Overlaps(rect))
                    return $"offscreen or zero-sized rect [{Math.Round(rect.x)}, {Math.Round(rect.y)}, {Math.Round(rect.width)}, {Math.Round(rect.height)}]";
                if (ClippedByMask(rt, rect)) return "clipped outside an ancestor RectMask2D";
            }
            if (es == null) return "no EventSystem.current in scene (only active in Play mode or when an EventSystem exists)";
            var graphics = go.GetComponentsInChildren<Graphic>(false);
            bool anyRaycastGraphic = graphics.Any(g => g != null && g.isActiveAndEnabled && g.raycastTarget);
            if (!anyRaycastGraphic) return "no active Graphic with raycastTarget = true on target or its children";
            if (hits.Count == 0) return "EventSystem.RaycastAll returned 0 hits at center (check GraphicRaycaster on root Canvas or camera mismatch)";
            var top = hits[0].gameObject;
            if (top == go || (top != null && top.transform.IsChildOf(go.transform)))
                return "hit directly (rank 1" + (top != go ? " via child " + top.name : "") + ")";
            int selfRank = -1;
            for (int i = 0; i < hits.Count; i++)
                if (hits[i].gameObject == go || (hits[i].gameObject != null && hits[i].gameObject.transform.IsChildOf(go.transform))) { selfRank = i + 1; break; }
            string topInfo = $"{Target.PathOf(top)} (sortingOrder {hits[0].sortingOrder}, depth {hits[0].depth})";
            return selfRank > 0
                ? $"occluded by {topInfo}; target is behind at rank {selfRank}"
                : $"occluded by {topInfo}; target did not appear in RaycastAll stack";
        }
#endif

        // Chạy Physics.RaycastAll và Physics2D.GetRayIntersectionAll bằng reflection (không phụ thuộc cứng vào Physics module)
        static List<object> CollectPhysicsHits(Vector2 pt)
        {
            var outList = new List<object>();
            var cam = Camera.main ?? Camera.allCameras.FirstOrDefault(c => c != null && c.isActiveAndEnabled);
            if (cam == null) return outList;
            Ray ray = cam.ScreenPointToRay(pt);
            try
            {
                var tPhys = Type.GetType("UnityEngine.Physics, UnityEngine.PhysicsModule");
                var mAll = tPhys?.GetMethod("RaycastAll", new[] { typeof(Ray) });
                if (mAll?.Invoke(null, new object[] { ray }) is Array arr)
                {
                    foreach (var item in arr)
                    {
                        var ht = item.GetType();
                        var col = ht.GetProperty("collider")?.GetValue(item) as Component;
                        if (col == null) continue;
                        var dist = Convert.ToSingle(ht.GetProperty("distance")?.GetValue(item) ?? 0f, Inv);
                        var p = (Vector3)(ht.GetProperty("point")?.GetValue(item) ?? Vector3.zero);
                        outList.Add(new Dictionary<string, object>
                        {
                            ["kind"] = "3d",
                            ["path"] = Target.PathOf(col.gameObject),
                            ["collider"] = col.GetType().Name,
                            ["distance"] = Math.Round(dist, 3),
                            ["point"] = new List<object> { Math.Round(p.x, 3), Math.Round(p.y, 3), Math.Round(p.z, 3) },
                        });
                    }
                }
            }
            catch (Exception ex) { LabDebug.Swallow("UiSnapshot.CollectPhysicsHits.3d", ex); }
            try
            {
                var tPhys2D = Type.GetType("UnityEngine.Physics2D, UnityEngine.Physics2DModule");
                var mAll2D = tPhys2D?.GetMethod("GetRayIntersectionAll", new[] { typeof(Ray) });
                if (mAll2D?.Invoke(null, new object[] { ray }) is Array arr2)
                {
                    foreach (var item in arr2)
                    {
                        var ht = item.GetType();
                        var col = ht.GetProperty("collider")?.GetValue(item) as Component;
                        if (col == null) continue;
                        var dist = Convert.ToSingle(ht.GetProperty("distance")?.GetValue(item) ?? 0f, Inv);
                        var p = (Vector2)(ht.GetProperty("point")?.GetValue(item) ?? Vector2.zero);
                        outList.Add(new Dictionary<string, object>
                        {
                            ["kind"] = "2d",
                            ["path"] = Target.PathOf(col.gameObject),
                            ["collider"] = col.GetType().Name,
                            ["distance"] = Math.Round(dist, 3),
                            ["point"] = new List<object> { Math.Round(p.x, 3), Math.Round(p.y, 3) },
                        });
                    }
                }
            }
            catch (Exception ex) { LabDebug.Swallow("UiSnapshot.CollectPhysicsHits.2d", ex); }
            return outList;
        }

#if UNITYLAB_UGUI
        static readonly List<RaycastResult> rayHits = new List<RaycastResult>();
        static readonly Vector3[] cornersBuf = new Vector3[4];
        static readonly Dictionary<Type, System.Reflection.PropertyInfo> textProps = new Dictionary<Type, System.Reflection.PropertyInfo>();

        static bool GroupsAllow(GameObject go, out bool hiddenByAlpha)
        {
            hiddenByAlpha = false;
            bool allow = true;
            foreach (var g in go.GetComponentsInParent<CanvasGroup>())
            {
                if (g.alpha <= 0.001f) hiddenByAlpha = true;
                if (!g.interactable || !g.blocksRaycasts) allow = false;
                if (g.ignoreParentGroups) break;
            }
            return allow;
        }

        static bool CanvasEnabled(GameObject go)
        {
            foreach (var c in go.GetComponentsInParent<Canvas>(false))
                if (!c.enabled) return false;
            return true;
        }

        static bool ClippedByMask(RectTransform rt, Rect itemRect)
        {
            for (var p = rt.parent; p != null; p = p.parent)
            {
                var mask = p.GetComponent<RectMask2D>();
                if (mask == null || !mask.isActiveAndEnabled) continue;
                var maskRect = ScreenRect((RectTransform)p);
                if (!maskRect.Overlaps(itemRect)) return true;
            }
            return false;
        }

        static Dictionary<string, object> Item(GameObject go, RectTransform tr, string role, string label, EventSystem es, int sw, int sh, Rect safe)
        {
            string path = Target.PathOf(go);
            var d = new Dictionary<string, object> { ["id"] = Id(path), ["role"] = role, ["path"] = path };
            if (!string.IsNullOrEmpty(label)) d["text"] = label.Length > 80 ? label.Substring(0, 80) + "…" : label;
            var rect = ScreenRect(tr);
            d["rect"] = new List<object> { Math.Round(rect.x), Math.Round(rect.y), Math.Round(rect.width), Math.Round(rect.height) };
            if (!go.activeInHierarchy) { d["off"] = true; return d; }
            var sel = go.GetComponent<Selectable>();
            bool canvasOn = CanvasEnabled(go);
            bool groupsOk = GroupsAllow(go, out bool hiddenByAlpha);
            bool interactiveRole = sel != null || role == "scroll" || role == "clickable" || role == "draggable";
            d["interactable"] = canvasOn && groupsOk && (sel != null ? sel.IsInteractable() : interactiveRole);
            if (!canvasOn || hiddenByAlpha) d["hidden"] = true;
            var screen = new Rect(0, 0, sw, sh);
            if (rect.width <= 0 || rect.height <= 0 || !screen.Overlaps(rect)) d["offscreen"] = true;
            else
            {
                if (safe.width > 0 && safe.height > 0 && (safe.x > 1f || safe.y > 1f || safe.width < sw - 1f || safe.height < sh - 1f))
                {
                    if (rect.xMin < safe.xMin - 1f || rect.yMin < safe.yMin - 1f || rect.xMax > safe.xMax + 1f || rect.yMax > safe.yMax + 1f)
                        d["outsideSafeArea"] = true;
                }
                if (ClippedByMask(tr, rect)) d["clipped"] = true;
                else if (es != null && interactiveRole && canvasOn && !hiddenByAlpha)
                {
                    rayHits.Clear();
                    es.RaycastAll(new PointerEventData(es) { position = rect.center }, rayHits);
                    if (rayHits.Count == 0) d["covered"] = "(nothing receives clicks here: no Graphic with raycastTarget)";
                    else
                    {
                        var top = rayHits[0].gameObject;
                        if (top != go && !top.transform.IsChildOf(go.transform)) d["covered"] = Target.PathOf(top);
                    }
                }
            }
            if (HasTruncatedTmpText(go)) d["textTruncated"] = true;
            return d;
        }

        static readonly Dictionary<Type, System.Reflection.PropertyInfo> tmpTruncProps = new Dictionary<Type, System.Reflection.PropertyInfo>();

        static bool HasTruncatedTmpText(GameObject go)
        {
            foreach (var c in go.GetComponentsInChildren<Component>(false))
            {
                if (c == null) continue;
                var t = c.GetType();
                if (!tmpTruncProps.TryGetValue(t, out var p))
                    tmpTruncProps[t] = p = t.GetProperty("isTextTruncated", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
                if (p != null && p.PropertyType == typeof(bool))
                {
                    try { if ((bool)p.GetValue(c)) return true; } catch (Exception ex) { LabDebug.Swallow("UiSnapshot.HasTruncatedTmpText", ex); }
                }
            }
            return false;
        }
#endif

        static Dictionary<string, object> AnnotateLayoutIssues(List<object> items)
        {
            int outsideSafe = 0, textTrunc = 0, covered = 0, offscreen = 0, overlapping = 0;
            var visibleRects = new List<(Dictionary<string, object> d, string path, Rect r)>();
            foreach (var obj in items)
            {
                if (!(obj is Dictionary<string, object> d)) continue;
                if (d.ContainsKey("off") || d.ContainsKey("hidden")) continue;
                if (d.ContainsKey("outsideSafeArea")) outsideSafe++;
                if (d.ContainsKey("textTruncated")) textTrunc++;
                if (d.ContainsKey("covered")) covered++;
                if (d.ContainsKey("offscreen")) { offscreen++; continue; }
                if (d.ContainsKey("clipped")) continue;
                if (d.TryGetValue("rect", out var rv) && rv is List<object> rl && rl.Count == 4)
                {
                    var r = new Rect(Convert.ToSingle(rl[0], Inv), Convert.ToSingle(rl[1], Inv), Convert.ToSingle(rl[2], Inv), Convert.ToSingle(rl[3], Inv));
                    if (r.width >= 4f && r.height >= 4f)
                        visibleRects.Add((d, Convert.ToString(d["path"], Inv) ?? "", r));
                }
            }
            int lim = Math.Min(visibleRects.Count, 120);
            for (int i = 0; i < lim; i++)
            {
                var a = visibleRects[i];
                for (int j = i + 1; j < lim; j++)
                {
                    var b = visibleRects[j];
                    if (a.path.StartsWith(b.path + "/", StringComparison.Ordinal) || b.path.StartsWith(a.path + "/", StringComparison.Ordinal)) continue;
                    float ox = Math.Min(a.r.xMax, b.r.xMax) - Math.Max(a.r.xMin, b.r.xMin);
                    float oy = Math.Min(a.r.yMax, b.r.yMax) - Math.Max(a.r.yMin, b.r.yMin);
                    if (ox <= 2f || oy <= 2f) continue;
                    float inter = ox * oy;
                    float minArea = Math.Min(a.r.width * a.r.height, b.r.width * b.r.height);
                    if (minArea > 0f && inter / minArea >= 0.25f)
                    {
                        AddOverlap(a.d, b.path);
                        AddOverlap(b.d, a.path);
                        overlapping++;
                    }
                }
            }
            return new Dictionary<string, object>
            {
                ["outsideSafeArea"] = outsideSafe,
                ["textTruncated"] = textTrunc,
                ["covered"] = covered,
                ["offscreen"] = offscreen,
                ["overlappingPairs"] = overlapping,
            };
        }

        static void AddOverlap(Dictionary<string, object> d, string otherPath)
        {
            if (!d.TryGetValue("overlaps", out var ov) || !(ov is List<object> list))
                d["overlaps"] = list = new List<object>();
            if (list.Count < 5 && !list.Contains(otherPath)) list.Add(otherPath);
        }

#if UNITYLAB_UGUI
        // vai trò + chữ hiển thị (nút: gom các nhãn đang hiện; hỗ trợ thêm IPointerClickHandler / EventTrigger / IDragHandler)
        static string Role(GameObject go, out string label)
        {
            label = null;
            var sel = go.GetComponent<Selectable>();
            if (sel != null)
            {
                string n = sel.GetType().Name;
                if (sel is InputField || n.Contains("InputField"))
                {
                    var prop = sel.GetType().GetProperty("text", typeof(string));
                    string val = prop?.GetValue(sel) as string;
                    label = !string.IsNullOrEmpty(val) ? val.Replace("\n", " ").Trim() : TextOf(go, deep: true);
                    return "input";
                }
                label = TextOf(go, deep: true);
                if (sel is Button) return "button";
                if (sel is Toggle) { label = (label ?? "") + (((Toggle)sel).isOn ? " [on]" : " [off]"); return "toggle"; }
                if (sel is Slider s) { label = $"{s.value:0.##} ({s.minValue:0.##}..{s.maxValue:0.##})"; return "slider"; }
                if (sel is Scrollbar) return "scrollbar";
                if (sel is Dropdown || n.Contains("Dropdown")) return "dropdown";
                return n.ToLowerInvariant();
            }
            if (go.GetComponent<ScrollRect>() != null) return "scroll";
            if (go.GetComponent<IPointerClickHandler>() != null || go.GetComponent<EventTrigger>() != null)
            {
                label = TextOf(go, deep: true);
                return "clickable";
            }
            if (go.GetComponent<IDragHandler>() != null || go.GetComponent<IBeginDragHandler>() != null)
            {
                label = TextOf(go, deep: true);
                return "draggable";
            }
            var text = TextOf(go, deep: false);
            if (!string.IsNullOrWhiteSpace(text)) { label = text; return "text"; }
            return null;
        }

        // Text, TextMeshProUGUI... qua thuộc tính "text" (không cần tham chiếu TMP). Chỉ đọc Graphic đang bật để không lấy nhầm Placeholder ẩn.
        static string TextOf(GameObject go, bool deep)
        {
            var comps = deep ? go.GetComponentsInChildren<Graphic>(false) : go.GetComponents<Graphic>();
            List<string> parts = null;
            foreach (var c in comps)
            {
                if (c == null || !c.isActiveAndEnabled) continue;
                var ct = c.GetType();
                if (!textProps.TryGetValue(ct, out var p)) textProps[ct] = p = ct.GetProperty("text", typeof(string));
                if (p == null) continue;
                var s = p.GetValue(c) as string;
                if (string.IsNullOrWhiteSpace(s)) continue;
                var clean = s.Replace("\n", " ").Trim();
                if (!deep) return clean;
                if (parts == null) parts = new List<string> { clean };
                else if (!parts.Contains(clean))
                {
                    parts.Add(clean);
                    if (parts.Count >= 4) break;
                }
            }
            return parts == null ? null : string.Join(" · ", parts);
        }

        static Rect ScreenRect(RectTransform rt)
        {
            rt.GetWorldCorners(cornersBuf);
            var canvas = rt.GetComponentInParent<Canvas>();
            var cam = canvas == null || canvas.rootCanvas.renderMode == RenderMode.ScreenSpaceOverlay
                ? null
                : (canvas.rootCanvas.renderMode == RenderMode.ScreenSpaceCamera
                    ? canvas.rootCanvas.worldCamera
                    : canvas.rootCanvas.worldCamera ?? Camera.main);
            float minX = float.PositiveInfinity, minY = float.PositiveInfinity, maxX = float.NegativeInfinity, maxY = float.NegativeInfinity;
            for (int i = 0; i < 4; i++)
            {
                Vector2 p = RectTransformUtility.WorldToScreenPoint(cam, cornersBuf[i]);
                if (p.x < minX) minX = p.x;
                if (p.y < minY) minY = p.y;
                if (p.x > maxX) maxX = p.x;
                if (p.y > maxY) maxY = p.y;
            }
            return Rect.MinMaxRect(minX, minY, maxX, maxY);
        }
#endif

        // id ngắn ổn định từ đường dẫn (FNV-1a, 4 ký tự hex)
        public static string Id(string path)
        {
            uint h = 2166136261;
            foreach (char ch in path) { h ^= ch; h *= 16777619; }
            return ((h ^ (h >> 16)) & 0xFFFF).ToString("x4");
        }
    }
}
