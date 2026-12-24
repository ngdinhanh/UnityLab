// Hỗ trợ đầy đủ Unity 6 UI Toolkit (UIDocument / VisualElement) cho ui, hit, input và headless playshot.
// Không phụ thuộc com.unity.ugui (chỉ dùng UnityEngine.UIElements có sẵn trong UnityEngine.UIElementsModule),
// hoạt động cả ở bản source, bản protected DLL và dự án không cài uGUI.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using UnityEditor;
using UnityEngine;
using UnityEngine.UIElements;

namespace UnityLab
{
    internal static class UiToolkitHelper
    {
        static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        internal static List<UIDocument> FindDocuments(IEnumerable<GameObject> roots, bool includeInactive)
        {
            var list = new List<UIDocument>();
            if (roots != null)
            {
                var seen = new HashSet<UIDocument>();
                foreach (var r in roots)
                {
                    if (r == null) continue;
                    foreach (var d in r.GetComponentsInChildren<UIDocument>(includeInactive))
                        if (d != null && seen.Add(d)) list.Add(d);
                }
            }
            else
            {
#if UNITY_2022_2_OR_NEWER
                var found = UnityEngine.Object.FindObjectsByType<UIDocument>(
                    includeInactive ? FindObjectsInactive.Include : FindObjectsInactive.Exclude, FindObjectsSortMode.None);
#else
                var found = UnityEngine.Object.FindObjectsOfType<UIDocument>(includeInactive);
#endif
                list.AddRange(found);
            }
            list.Sort((a, b) =>
            {
                int cmp = b.sortingOrder.CompareTo(a.sortingOrder);
                if (cmp != 0) return cmp;
                float pa = a.panelSettings != null ? a.panelSettings.sortingOrder : 0f;
                float pb = b.panelSettings != null ? b.panelSettings.sortingOrder : 0f;
                return pb.CompareTo(pa);
            });
            return list;
        }

        static readonly PropertyInfo s_renderModeProp = typeof(PanelSettings).GetProperty("renderMode", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        static readonly PropertyInfo s_panelProp = typeof(PanelSettings).GetProperty("panel", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        static readonly MethodInfo s_applyPanelSettings = typeof(PanelSettings).GetMethod("ApplyPanelSettings", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

        static bool IsWorldSpacePanel(PanelSettings ps)
        {
            if (ps == null) return false;
            try
            {
                if (s_renderModeProp != null)
                {
                    var rm = s_renderModeProp.GetValue(ps);
                    if (rm != null && string.Equals(rm.ToString(), "WorldSpace", StringComparison.OrdinalIgnoreCase))
                        return true;
                }
                var panelObj = s_panelProp?.GetValue(ps);
                if (panelObj != null)
                {
                    var drawsProp = panelObj.GetType().GetProperty("drawsInCameras", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                    if (drawsProp != null && drawsProp.GetValue(panelObj) is bool dib && dib)
                        return true;
                }
            }
            catch (Exception ex) { LabDebug.Swallow("UiToolkitHelper.IsWorldSpacePanel", ex); }
            return false;
        }

        internal static bool IsScreenSpace(UIDocument doc) =>
            doc != null && (doc.panelSettings == null || (doc.panelSettings.targetTexture == null && !IsWorldSpacePanel(doc.panelSettings)));

        internal static Rect PanelToScreenRect(VisualElement ve)
        {
            if (ve == null) return Rect.zero;
            Rect wb = ve.worldBound;
            if (float.IsNaN(wb.x) || float.IsNaN(wb.y) || float.IsNaN(wb.width) || float.IsNaN(wb.height))
                return Rect.zero;
            var gv = UiSnapshot.GetGameViewSize();
            float sw = gv.x, sh = gv.y;
            var root = ve.panel?.visualTree;
            Rect pb = root != null ? root.worldBound : new Rect(0, 0, sw, sh);
            float pw = pb.width > 0.001f ? pb.width : Math.Max(1f, sw);
            float ph = pb.height > 0.001f ? pb.height : Math.Max(1f, sh);
            float sx = sw / pw;
            float sy = sh / ph;
            float x = wb.x * sx;
            float w = wb.width * sx;
            float h = wb.height * sy;
            float yTop = wb.y * sy;
            float y = sh - (yTop + h);
            return new Rect(x, y, w, h);
        }

        internal static Vector2 ScreenToPanelPoint(IPanel panel, Vector2 screenPt)
        {
            var gv = UiSnapshot.GetGameViewSize();
            float sw = gv.x, sh = gv.y;
            var root = panel?.visualTree;
            Rect pb = root != null ? root.worldBound : new Rect(0, 0, sw, sh);
            float pw = pb.width > 0.001f ? pb.width : Math.Max(1f, sw);
            float ph = pb.height > 0.001f ? pb.height : Math.Max(1f, sh);
            float px = screenPt.x * (pw / Math.Max(1f, sw));
            float py = (sh - screenPt.y) * (ph / Math.Max(1f, sh));
            return new Vector2(px, py);
        }

        internal static string ElementPath(UIDocument doc, VisualElement ve)
        {
            string docPath = doc != null ? Target.PathOf(doc.gameObject) : "UIDocument";
            var parts = new List<string>();
            var root = doc?.rootVisualElement;
            for (var cur = ve; cur != null && cur != root; cur = cur.parent)
            {
                if (!string.IsNullOrEmpty(cur.name))
                {
                    parts.Add(cur.name);
                }
                else
                {
                    int idx = cur.parent != null ? cur.parent.IndexOf(cur) : 0;
                    parts.Add(cur.GetType().Name + "#" + idx);
                }
            }
            parts.Reverse();
            return "ui:" + docPath + (parts.Count > 0 ? "/" + string.Join("/", parts) : "");
        }

        internal static bool IsUiToolkitPath(string path) =>
            !string.IsNullOrEmpty(path) && path.StartsWith("ui:", StringComparison.OrdinalIgnoreCase);

        internal static bool TryResolvePath(string path, out UIDocument doc, out VisualElement ve)
        {
            doc = null;
            ve = null;
            if (!IsUiToolkitPath(path)) return false;
            string rest = path.Substring(3).TrimStart('/');
            var docs = FindDocuments(null, true);
            UIDocument bestDoc = null;
            string bestRel = null;
            int bestLen = -1;
            foreach (var d in docs)
            {
                if (d == null || d.rootVisualElement == null) continue;
                string dp = Target.PathOf(d.gameObject);
                if (string.Equals(rest, dp, StringComparison.OrdinalIgnoreCase))
                {
                    bestDoc = d; bestRel = ""; bestLen = dp.Length; break;
                }
                if (rest.StartsWith(dp + "/", StringComparison.OrdinalIgnoreCase) && dp.Length > bestLen)
                {
                    bestDoc = d; bestRel = rest.Substring(dp.Length + 1); bestLen = dp.Length;
                }
                else if (rest.StartsWith(d.gameObject.name + "/", StringComparison.OrdinalIgnoreCase) && d.gameObject.name.Length > bestLen)
                {
                    bestDoc = d; bestRel = rest.Substring(d.gameObject.name.Length + 1); bestLen = d.gameObject.name.Length;
                }
            }
            if (bestDoc == null)
            {
                // Fallback: tìm theo tên phần tử trực tiếp trên mọi UIDocument (vd. "ui:StartButton")
                foreach (var d in docs)
                {
                    if (d?.rootVisualElement == null) continue;
                    var hit = d.rootVisualElement.Q(rest);
                    if (hit != null) { doc = d; ve = hit; return true; }
                }
                return false;
            }
            doc = bestDoc;
            if (string.IsNullOrEmpty(bestRel)) { ve = doc.rootVisualElement; return true; }
            var cur = doc.rootVisualElement;
            var segs = bestRel.Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries);
            foreach (var seg in segs)
            {
                VisualElement next = null;
                int hash = seg.LastIndexOf('#');
                if (hash > 0 && int.TryParse(seg.Substring(hash + 1), NumberStyles.Integer, Inv, out int childIdx))
                {
                    string typeName = seg.Substring(0, hash);
                    if (childIdx >= 0 && childIdx < cur.childCount && string.Equals(cur[childIdx].GetType().Name, typeName, StringComparison.Ordinal))
                        next = cur[childIdx];
                }
                if (next == null)
                {
                    for (int i = 0; i < cur.childCount; i++)
                        if (string.Equals(cur[i].name, seg, StringComparison.Ordinal)) { next = cur[i]; break; }
                }
                if (next == null) next = cur.Q(seg);
                if (next == null) return false;
                cur = next;
            }
            ve = cur;
            return ve != null;
        }

        internal static bool TryResolveScreenPoint(string path, out Vector2 pt)
        {
            pt = Vector2.zero;
            if (!TryResolvePath(path, out _, out var ve)) return false;
            var rect = PanelToScreenRect(ve);
            if (rect.width <= 0f && rect.height <= 0f) return false;
            pt = rect.center;
            return true;
        }

        internal static bool TryPickAtScreenPoint(Vector2 screenPt, out UIDocument doc, out VisualElement ve)
        {
            doc = null;
            ve = null;
            foreach (var d in FindDocuments(null, false))
            {
                if (!d.isActiveAndEnabled || d.rootVisualElement?.panel == null || !IsScreenSpace(d)) continue;
                var panel = d.rootVisualElement.panel;
                var ppt = ScreenToPanelPoint(panel, screenPt);
                var picked = panel.Pick(ppt);
                if (picked != null && picked != d.rootVisualElement && picked != panel.visualTree)
                {
                    doc = d;
                    ve = picked;
                    return true;
                }
            }
            return false;
        }

        // Thu thập danh sách phần tử UI Toolkit thành cùng schema với UiSnapshot (uGUI)
        internal static void CollectItems(IEnumerable<GameObject> roots, bool all, int max, List<object> items, Func<string, string> idFn)
        {
            var docs = FindDocuments(roots, all);
            var gv = UiSnapshot.GetGameViewSize();
            var screen = new Rect(0, 0, gv.x, gv.y);
            foreach (var doc in docs)
            {
                if (items.Count >= max) break;
                if (doc == null || doc.rootVisualElement == null) continue;
                bool docActive = doc.isActiveAndEnabled && doc.gameObject.activeInHierarchy;
                if (!all && !docActive) continue;

                void Walk(VisualElement ve, bool insideInteractive)
                {
                    if (ve == null || items.Count >= max) return;
                    bool dispNone = ve.resolvedStyle.display == DisplayStyle.None;
                    bool visHidden = ve.resolvedStyle.visibility == Visibility.Hidden || ve.resolvedStyle.opacity <= 0.001f;
                    bool visible = docActive && !dispNone && !visHidden;
                    if (!all && dispNone) return;

                    string role = Classify(ve, out string label, out bool isInteractive);
                    bool emit = role != null && !(role == "text" && insideInteractive);
                    if (emit && (all || visible))
                    {
                        string path = ElementPath(doc, ve);
                        var rect = PanelToScreenRect(ve);
                        var d = new Dictionary<string, object>
                        {
                            ["id"] = idFn(path),
                            ["role"] = role,
                            ["path"] = path,
                            ["backend"] = "uitoolkit",
                            ["rect"] = new List<object> { Math.Round(rect.x), Math.Round(rect.y), Math.Round(rect.width), Math.Round(rect.height) },
                        };
                        if (!string.IsNullOrEmpty(label)) d["text"] = label.Length > 80 ? label.Substring(0, 80) + "…" : label;
                        if (!docActive || dispNone) { d["off"] = true; }
                        else
                        {
                            if (visHidden) d["hidden"] = true;
                            d["interactable"] = isInteractive && ve.enabledInHierarchy && !visHidden && ve.pickingMode == PickingMode.Position;
                            if (!IsScreenSpace(doc)) d["worldSpace"] = true;
                            else if (rect.width <= 0 || rect.height <= 0 || !screen.Overlaps(rect)) d["offscreen"] = true;
                            else if (isInteractive && !visHidden && ve.panel != null)
                            {
                                var ppt = ScreenToPanelPoint(ve.panel, rect.center);
                                var top = ve.panel.Pick(ppt);
                                if (top == null) d["covered"] = "(nothing receives pointer events here: pickingMode=Ignore)";
                                else if (top != ve && !ve.Contains(top)) d["covered"] = ElementPath(doc, top);
                            }
                        }
                        items.Add(d);
                    }

                    bool nextInside = insideInteractive || isInteractive;
                    for (int i = 0; i < ve.childCount; i++) Walk(ve[i], nextInside);
                }

                Walk(doc.rootVisualElement, false);
            }
        }

        static string Classify(VisualElement ve, out string label, out bool isInteractive)
        {
            label = null;
            isInteractive = false;
            if (ve is Button btn)
            {
                isInteractive = true;
                label = CleanText(btn.text) ?? DeepText(btn);
                return "button";
            }
            if (ve is Toggle tog)
            {
                isInteractive = true;
                string lt = CleanText(tog.label) ?? CleanText(tog.text) ?? DeepText(tog);
                label = (lt ?? "") + (tog.value ? " [on]" : " [off]");
                return "toggle";
            }
            if (ve is Slider sl)
            {
                isInteractive = true;
                label = $"{sl.value:0.##} ({sl.lowValue:0.##}..{sl.highValue:0.##})";
                return "slider";
            }
            if (ve is SliderInt sli)
            {
                isInteractive = true;
                label = $"{sli.value} ({sli.lowValue}..{sli.highValue})";
                return "slider";
            }
            if (ve is TextField tf)
            {
                isInteractive = true;
                label = CleanText(tf.value) ?? CleanText(tf.label);
                return "input";
            }
            if (ve is DropdownField dd)
            {
                isInteractive = true;
                label = CleanText(dd.value) ?? CleanText(dd.label);
                return "dropdown";
            }
            if (ve is ScrollView)
            {
                isInteractive = true;
                return "scroll";
            }
            if (ve is ListView lv)
            {
                isInteractive = true;
                int count = lv.itemsSource != null ? lv.itemsSource.Count : 0;
                label = count + " item(s)";
                return "listview";
            }
            string tn = ve.GetType().Name;
            if (tn.IndexOf("TextField", StringComparison.OrdinalIgnoreCase) >= 0 || tn.IndexOf("TextInput", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                isInteractive = true;
                var vp = ve.GetType().GetProperty("value");
                label = CleanText(vp?.GetValue(ve)?.ToString());
                return "input";
            }
            if (ve is TextElement te)
            {
                string t = CleanText(te.text);
                if (!string.IsNullOrEmpty(t)) { label = t; return "text"; }
            }
            return null;
        }

        static string CleanText(string s) => string.IsNullOrWhiteSpace(s) ? null : s.Replace("\n", " ").Trim();

        static string DeepText(VisualElement ve)
        {
            List<string> parts = null;
            void Scan(VisualElement x)
            {
                if (x == null || x.resolvedStyle.display == DisplayStyle.None) return;
                if (x is TextElement te)
                {
                    var t = CleanText(te.text);
                    if (t != null)
                    {
                        if (parts == null) parts = new List<string> { t };
                        else if (!parts.Contains(t) && parts.Count < 4) parts.Add(t);
                    }
                }
                for (int i = 0; i < x.childCount; i++) Scan(x[i]);
            }
            Scan(ve);
            return parts == null ? null : string.Join(" · ", parts);
        }

        // Chồng hit-test của UI Toolkit tại điểm màn hình (bổ sung vào POST /hit)
        internal static void CollectHits(Vector2 screenPt, List<object> uiHits)
        {
            var picked = new List<VisualElement>();
            foreach (var doc in FindDocuments(null, false))
            {
                if (!doc.isActiveAndEnabled || doc.rootVisualElement?.panel == null || !IsScreenSpace(doc)) continue;
                var panel = doc.rootVisualElement.panel;
                var ppt = ScreenToPanelPoint(panel, screenPt);
                picked.Clear();
                panel.PickAll(ppt, picked);
                for (int i = 0; i < picked.Count; i++)
                {
                    var ve = picked[i];
                    if (ve == panel.visualTree) continue;
                    uiHits.Add(new Dictionary<string, object>
                    {
                        ["rank"] = uiHits.Count + 1,
                        ["path"] = ElementPath(doc, ve),
                        ["backend"] = "uitoolkit",
                        ["type"] = ve.GetType().Name,
                        ["pickingMode"] = ve.pickingMode.ToString(),
                        ["enabled"] = ve.enabledInHierarchy,
                        ["sortingOrder"] = doc.sortingOrder,
                        ["document"] = Target.PathOf(doc.gameObject),
                    });
                }
            }
        }

        internal static string DiagnoseElement(UIDocument doc, VisualElement ve)
        {
            if (doc == null || ve == null) return "UI Toolkit element not found";
            if (!doc.gameObject.activeInHierarchy || !doc.enabled) return "UIDocument GameObject or component is inactive";
            if (ve.resolvedStyle.display == DisplayStyle.None) return "element has display: none";
            if (ve.resolvedStyle.visibility == Visibility.Hidden) return "element has visibility: hidden";
            if (ve.resolvedStyle.opacity <= 0.001f) return "element is hidden by opacity == 0";
            if (!ve.enabledInHierarchy) return "element is disabled (enabledInHierarchy == false)";
            if (ve.pickingMode == PickingMode.Ignore) return "element has pickingMode == PickingMode.Ignore";
            var rect = PanelToScreenRect(ve);
            var gv = UiSnapshot.GetGameViewSize();
            if (rect.width <= 0 || rect.height <= 0 || !new Rect(0, 0, gv.x, gv.y).Overlaps(rect))
                return $"offscreen or zero-sized rect [{Math.Round(rect.x)}, {Math.Round(rect.y)}, {Math.Round(rect.width)}, {Math.Round(rect.height)}]";
            if (ve.panel == null) return "element is not attached to a live IPanel";
            var ppt = ScreenToPanelPoint(ve.panel, rect.center);
            var top = ve.panel.Pick(ppt);
            if (top == null) return "IPanel.Pick returned null at element center";
            if (top == ve || ve.Contains(top)) return "hit directly (rank 1, UI Toolkit)";
            return $"occluded by {ElementPath(doc, top)} (UI Toolkit)";
        }

        // Gửi tương tác (tap / click / type / scroll) tới phần tử UI Toolkit (hoạt động cả trong headless Unity)
        internal static Dictionary<string, object> HandleInput(string action, Dictionary<string, object> a, UIDocument doc, VisualElement ve, Vector2 screenPt)
        {
            if (ve == null) return Commands.Err("UI Toolkit target element not found");
            if (action == "type")
            {
                string text = a.TryGetValue("text", out var tv) && tv != null ? Convert.ToString(tv, Inv) : null;
                if (text == null) return Commands.Err("type requires text");
                bool clear = !a.TryGetValue("clear", out var cv) || !(cv is bool cb) || cb;
                bool submit = !a.TryGetValue("submit", out var sv) || !(sv is bool sb) || sb;

                var tf = FindAncestorOrSelf<TextField>(ve);
                VisualElement targetField = tf;
                PropertyInfo valProp = null;
                if (tf == null)
                {
                    for (var cur = ve; cur != null; cur = cur.parent)
                    {
                        var p = cur.GetType().GetProperty("value", typeof(string));
                        if (p != null && p.CanWrite && (cur.GetType().Name.IndexOf("TextField", StringComparison.OrdinalIgnoreCase) >= 0 || cur.GetType().Name.IndexOf("TextInput", StringComparison.OrdinalIgnoreCase) >= 0))
                        {
                            targetField = cur;
                            valProp = p;
                            break;
                        }
                    }
                }
                if (targetField == null) return Commands.Err(ElementPath(doc, ve) + " is not a UI Toolkit TextField");
                targetField.Focus();
                string prev = tf != null ? (tf.value ?? "") : (valProp.GetValue(targetField) as string ?? "");
                string next = clear ? text : prev + text;
                if (tf != null) tf.value = next;
                else valProp.SetValue(targetField, next);
                if (submit)
                {
                    using (var ke = KeyDownEvent.GetPooled('\n', KeyCode.Return, EventModifiers.None))
                    {
                        ke.target = targetField;
                        targetField.SendEvent(ke);
                    }
                    targetField.Blur();
                }
                Hold.Need(3);
                return new Dictionary<string, object>
                {
                    ["ok"] = true,
                    ["action"] = "type",
                    ["backend"] = "uitoolkit",
                    ["path"] = ElementPath(doc, targetField),
                    ["component"] = targetField.GetType().Name,
                    ["value"] = next,
                    ["startFrame"] = Time.frameCount,
                    ["frames"] = 1,
                    ["screen"] = Screen.width + "x" + Screen.height,
                    ["text"] = $"typed \"{next}\" into {ElementPath(doc, targetField)} (UI Toolkit)",
                };
            }

            if (action == "scroll")
            {
                var sv = FindAncestorOrSelf<ScrollView>(ve);
                Vector2 delta = new Vector2(0, -1);
                if (a.TryGetValue("delta", out var dv) && dv is List<object> dl && dl.Count == 2)
                    delta = new Vector2(Convert.ToSingle(dl[0], Inv), Convert.ToSingle(dl[1], Inv));
                if (sv != null)
                {
                    var cur = sv.scrollOffset;
                    sv.scrollOffset = new Vector2(Math.Max(0f, cur.x + delta.x * 40f), Math.Max(0f, cur.y - delta.y * 40f));
                }
                else
                {
                    var ppt = ve.panel != null ? ScreenToPanelPoint(ve.panel, screenPt) : Vector2.zero;
                    var imEv = new Event { type = EventType.ScrollWheel, mousePosition = ppt, delta = new Vector2(delta.x, -delta.y) };
                    using (var we = WheelEvent.GetPooled(imEv))
                    {
                        we.target = ve;
                        ve.SendEvent(we);
                    }
                }
                Hold.Need(3);
                return new Dictionary<string, object>
                {
                    ["ok"] = true,
                    ["action"] = "scroll",
                    ["backend"] = "uitoolkit",
                    ["path"] = ElementPath(doc, sv ?? ve),
                    ["startFrame"] = Time.frameCount,
                    ["frames"] = 1,
                    ["from"] = new List<object> { (double)screenPt.x, (double)screenPt.y },
                    ["to"] = new List<object> { (double)screenPt.x, (double)screenPt.y },
                    ["screen"] = Screen.width + "x" + Screen.height,
                };
            }

            if (action == "tap" || action == "click")
            {
                var target = FindInteractiveTarget(ve);
                var rect = PanelToScreenRect(target);
                if (screenPt == Vector2.zero && (rect.width > 0 || rect.height > 0)) screenPt = rect.center;
                var ppt = target.panel != null ? ScreenToPanelPoint(target.panel, screenPt) : target.worldBound.center;
                target.Focus();
                var evDown = new Event { type = EventType.MouseDown, button = 0, mousePosition = ppt, clickCount = 1 };
                var evUp = new Event { type = EventType.MouseUp, button = 0, mousePosition = ppt, clickCount = 1 };
                bool hasLayout = target.panel != null && target.worldBound.width > 0f && target.worldBound.height > 0f;
                if (hasLayout)
                {
                    // PointerDown + PointerUp tai dung toa do panel `ppt` di qua EventDispatcher day du:
                    // Clickable.OnPointerUp kich hoat Button.clicked / Toggle.ToggleValue() DUNG 1 LAN,
                    // va PointerUpEvent.PostDispatch tu ban ClickEvent DUNG 1 LAN qua m_ClickDetector (khong ban trung ClickEvent hay NavigationSubmitEvent).
                    using (var down = PointerDownEvent.GetPooled(evDown))
                    {
                        down.target = target;
                        target.SendEvent(down);
                    }
                    using (var up = PointerUpEvent.GetPooled(evUp))
                    {
                        up.target = target;
                        target.SendEvent(up);
                    }
                }
                else
                {
                    // Du phong khi phan tu chua duoc bo tri layout (worldBound = 0): kich hoat truc tiep 1 lan
                    if (target is Button || target is Toggle)
                    {
                        using (var nav = NavigationSubmitEvent.GetPooled())
                        {
                            nav.target = target;
                            target.SendEvent(nav);
                        }
                    }
                    else
                    {
                        using (var up = PointerUpEvent.GetPooled(evUp))
                        using (var click = ClickEvent.GetPooled(up))
                        {
                            click.target = target;
                            target.SendEvent(click);
                        }
                    }
                }
                Hold.Need(3);
                return new Dictionary<string, object>
                {
                    ["ok"] = true,
                    ["action"] = action,
                    ["backend"] = "uitoolkit",
                    ["hitFrom"] = ElementPath(doc, target),
                    ["startFrame"] = Time.frameCount,
                    ["frames"] = 1,
                    ["from"] = new List<object> { (double)screenPt.x, (double)screenPt.y },
                    ["to"] = new List<object> { (double)screenPt.x, (double)screenPt.y },
                    ["screen"] = Screen.width + "x" + Screen.height,
                };
            }
            return null;
        }

        static T FindAncestorOrSelf<T>(VisualElement ve) where T : VisualElement
        {
            for (var cur = ve; cur != null; cur = cur.parent)
                if (cur is T hit) return hit;
            return null;
        }

        static VisualElement FindInteractiveTarget(VisualElement ve)
        {
            for (var cur = ve; cur != null; cur = cur.parent)
                if (cur is Button || cur is Toggle || cur is TextField || cur is DropdownField || cur is Slider || cur is SliderInt)
                    return cur;
            return ve;
        }

        internal static bool TryFindFocusedTextField(out UIDocument doc, out VisualElement ve)
        {
            doc = null;
            ve = null;
            foreach (var d in FindDocuments(null, false))
            {
                var foc = d.rootVisualElement?.panel?.focusController?.focusedElement as VisualElement;
                if (foc != null) { doc = d; ve = foc; return true; }
            }
            return false;
        }

        // Vẽ các UIDocument screen-space chồng lên Texture2D chụp headless (Play.RenderFrame) bằng cách tạm gắn PanelSettings.targetTexture
        // sang RenderTexture trong suốt rồi khôi phục nguyên trạng trong finally.
        internal static void CompositeRuntimePanels(Texture2D targetTex, int w, int h)
        {
            var docs = FindDocuments(null, false);
            var settingsList = new List<PanelSettings>();
            var seen = new HashSet<PanelSettings>();
            foreach (var d in docs)
            {
                if (!d.isActiveAndEnabled || d.rootVisualElement == null || d.panelSettings == null) continue;
                if (d.panelSettings.targetTexture != null || IsWorldSpacePanel(d.panelSettings)) continue; // world-space / custom RT đã do camera vẽ
                if (seen.Add(d.panelSettings)) settingsList.Add(d.panelSettings);
            }
            if (settingsList.Count == 0) return;
            settingsList.Sort((a, b) => a.sortingOrder.CompareTo(b.sortingOrder));

            var rtUtilType = typeof(UIDocument).Assembly.GetType("UnityEngine.UIElements.UIElementsRuntimeUtility");
            var mRepaintOffscreen = rtUtilType?.GetMethod("RepaintOffscreenPanels", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
            var mRepaintPanel = rtUtilType?.GetMethod("RepaintOverlayPanel", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);

            var prevActive = RenderTexture.active;
            foreach (var ps in settingsList)
            {
                var uiRt = RenderTexture.GetTemporary(w, h, 24, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB);
                var prevTarget = ps.targetTexture;
                bool prevClear = ps.clearColor;
                Color prevColor = ps.colorClearValue;
                Texture2D over = null;
                try
                {
                    RenderTexture.active = uiRt;
                    GL.Clear(true, true, new Color(0, 0, 0, 0));
                    ps.clearColor = true;
                    ps.colorClearValue = new Color(0, 0, 0, 0);
                    ps.targetTexture = uiRt;
                    s_applyPanelSettings?.Invoke(ps, null);

                    // Ép panel của PanelSettings cập nhật layout & repaint vào uiRt ngay trong lệnh đồng bộ
                    bool painted = false;
                    var panelObj = s_panelProp?.GetValue(ps);
                    if (panelObj != null)
                    {
                        var pt = panelObj.GetType();
                        var drawsProp = pt.GetProperty("drawsInCameras", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                        if (drawsProp != null && drawsProp.GetValue(panelObj) is bool dib && dib)
                            continue;
                        pt.GetMethod("ValidateLayout", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.Invoke(panelObj, null);
                        pt.GetMethod("UpdateBindings", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.Invoke(panelObj, null);
                        var mRender = pt.GetMethod("Render", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, Type.EmptyTypes, null);
                        if (mRender != null)
                        {
                            mRender.Invoke(panelObj, null);
                            painted = true;
                        }
                        else if (mRepaintPanel != null)
                        {
                            mRepaintPanel.Invoke(null, new[] { panelObj });
                            painted = true;
                        }
                    }
                    if (!painted && mRepaintOffscreen != null)
                        mRepaintOffscreen.Invoke(null, null);

                    RenderTexture.active = uiRt;
                    over = new Texture2D(w, h, TextureFormat.RGBA32, false);
                    over.ReadPixels(new Rect(0, 0, w, h), 0, 0);
                    AlphaBlendOnto(targetTex, over);
                }
                catch (Exception ex) { LabDebug.Swallow("UiToolkitHelper.RenderOffscreenPanels", ex); }
                finally
                {
                    ps.targetTexture = prevTarget;
                    ps.clearColor = prevClear;
                    ps.colorClearValue = prevColor;
                    try { s_applyPanelSettings?.Invoke(ps, null); } catch (Exception ex) { LabDebug.Swallow("UiToolkitHelper.RenderOffscreenPanels.restore", ex); }
                    if (over != null) UnityEngine.Object.DestroyImmediate(over);
                    RenderTexture.active = prevActive;
                    RenderTexture.ReleaseTemporary(uiRt);
                }
            }
        }

        static void AlphaBlendOnto(Texture2D under, Texture2D over)
        {
            var b = under.GetPixels32();
            var o = over.GetPixels32();
            if (b.Length != o.Length) return;
            for (int i = 0; i < b.Length; i++)
            {
                int a = o[i].a;
                if (a == 0) continue;
                if (a == 255) { b[i] = o[i]; continue; }
                int invA = 255 - a;
                // uiRt đã xóa về (0,0,0,0) và UI Toolkit vẽ bằng Blend SrcAlpha OneMinusSrcAlpha nên o.rgb đã nhân sẵn alpha (premultiplied)
                b[i].r = (byte)Math.Min(255, o[i].r + b[i].r * invA / 255);
                b[i].g = (byte)Math.Min(255, o[i].g + b[i].g * invA / 255);
                b[i].b = (byte)Math.Min(255, o[i].b + b[i].b * invA / 255);
                b[i].a = 255;
            }
            under.SetPixels32(b);
        }
    }
}
