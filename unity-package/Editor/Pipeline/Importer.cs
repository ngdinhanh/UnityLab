// Dựng prefab uGUI từ thư mục xuất của plugin PSD → Unity UI (hoặc của ExportUIPro): <Screen>.layout.txt (schema 0.6 / 0.7)
// + <Screen>/*.png. Toạ độ theo contract layout 0.7: góc trên trái px, y hướng xuống; tâm canvas = info.canvas.base.
// Mọi node đặt anchor / pivot ở giữa; vị trí = tâm vùng của nó trừ tâm vùng cha (y đảo). Group lấy vùng bao các con.
// Image, Text (TMP nếu project có, không thì UI.Text), Group, Button, List (ScrollRect + RectMask2D); Toggle / Slider / Scrollbar / Mask
// dựng như Group / Image và ghi cảnh báo. Trường thêm của plugin (psd-optimize.js): ảnh "slice" [l, b, r, t] -> spriteBorder + Sliced,
// ảnh "asset" -> dùng sprite có sẵn của game (không chép, không đổi cài đặt), nhóm "layout" -> Grid / Horizontal / Vertical LayoutGroup,
// nhóm "prefab" -> prefab con <out>/<Screen>/Parts/<tên>.prefab, các chỗ lặp là instance (chỗ khác nhau thành override).
// Thiếu ảnh -> lỗi trước khi động vào asset (prefab cũ giữ nguyên).
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
#if UNITYLAB_UGUI
using UnityEngine.UI;
#endif
#if PSAUI_TMP
using TMPro;
#endif

#if UNITYLAB_SAT_TMP
using PsAssistant.UI.Editor;
namespace PsAssistant.UI.Editor.SatTmp
#elif UNITYLAB_SAT_UGUI
using PsAssistant.UI.Editor;
namespace PsAssistant.UI.Editor.SatUgui
#else
namespace PsAssistant.UI.Editor
#endif
{
#if UNITYLAB_SAT_TMP || UNITYLAB_SAT_UGUI
    [InitializeOnLoad]
    internal static class ImporterHook
    {
        static ImporterHook()
        {
            UnityLab.UguiHooks.PsdImport = Importer.Import;
            UnityLab.UguiHooks.PsdBind = Importer.Bind;
#if UNITYLAB_SAT_TMP
            UnityLab.UguiHooks.HasTmp = true;
#endif
        }
    }
#endif

#if !UNITYLAB_SAT_TMP && !UNITYLAB_SAT_UGUI
    public class ImportResult
    {
        public bool ok;
        public string screen = "", prefab = "", error = "";
        public int sprites, reused, fromGame, sliced, texts, buttons, nodes, canvasW, canvasH, layouts, lists;
        public List<string> parts = new List<string>(); // prefab con đã tạo: "đường dẫn xN"
        public string shot = "", shotError = "";
        public long ms;
        // thời gian từng giai đoạn (ms) + số ảnh ghi mới / import lại: để biết một lần dựng mất thời gian ở đâu
        public Dictionary<string, object> timings = new Dictionary<string, object>();
        public int written, reimported;
        Stopwatch lap;
        public void Lap(string phase)
        {
            if (lap == null) { lap = Stopwatch.StartNew(); }
            timings[phase] = lap.ElapsedMilliseconds;
            lap.Restart();
        }
        public List<string> warnings = new List<string>();
        public List<string> fonts = new List<string>(); // font dùng / tạo cho từng font của PSD (FontResolver)

        public Dictionary<string, object> ToDict() => new Dictionary<string, object>
        {
            ["ok"] = ok, ["screen"] = screen, ["prefab"] = prefab, ["error"] = error, ["sprites"] = sprites, ["reused"] = reused,
            ["texts"] = texts, ["buttons"] = buttons, ["nodes"] = nodes, ["ms"] = ms, ["canvasW"] = canvasW, ["canvasH"] = canvasH, ["shot"] = shot, ["shotError"] = shotError, ["warnings"] = warnings.Distinct().ToList(), // mỗi cảnh báo một lần
            ["fonts"] = fonts, ["fromGame"] = fromGame, ["sliced"] = sliced, ["layouts"] = layouts, ["lists"] = lists, ["parts"] = parts,
            ["timings"] = timings, ["written"] = written, ["reimported"] = reimported,
            ["tmp"] =
#if PSAUI_TMP
                true,
#else
                UnityLab.UguiHooks.HasTmp,
#endif
        };
    }
#endif

#if UNITYLAB_UGUI
    public static class Importer
    {
        public const string DefaultOutRoot = "Assets/PsAssistantUI";
        static readonly HashSet<string> GroupTypes = new HashSet<string> { "Root", "Group", "Button", "Toggle", "List", "Slider", "Scrollbar" };

        class Node
        {
            public string type, name;
            public Dictionary<string, object> json;
            public List<Node> kids = new List<Node>();
            public Rect area; // toạ độ PSD (px, y xuống)
        }

        static readonly HashSet<string> AllowedImageExts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".png", ".psd", ".jpg", ".jpeg", ".tga", ".spriteatlas"
        };

        static string ValidateAssetsPath(string p, string what)
        {
            if (string.IsNullOrWhiteSpace(p)) throw new Exception("invalid " + what + ": empty path");
            string norm = p.Trim().Replace('\\', '/').TrimEnd('/');
            if (!norm.StartsWith("Assets/", StringComparison.OrdinalIgnoreCase) && !string.Equals(norm, "Assets", StringComparison.OrdinalIgnoreCase))
                throw new Exception("invalid " + what + " (must be inside Assets/): " + p);
            if (norm.IndexOf("..", StringComparison.Ordinal) >= 0)
                throw new Exception("invalid " + what + " (path traversal): " + p);
            string projRoot = Path.GetFullPath(Path.Combine(Application.dataPath, "..")).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string assetsPrefix = Path.Combine(projRoot, "Assets") + Path.DirectorySeparatorChar;
            string full = Path.GetFullPath(Path.Combine(projRoot, norm.Replace('/', Path.DirectorySeparatorChar)));
            if (!full.StartsWith(assetsPrefix, StringComparison.OrdinalIgnoreCase) && !string.Equals(full, assetsPrefix.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase))
                throw new Exception("invalid " + what + " (outside Assets/): " + p);
            string ext = Path.GetExtension(norm).ToLowerInvariant();
            if (ext == ".cs" || ext == ".dll" || ext == ".asmdef" || ext == ".asmref" || ext == ".rsp")
                throw new Exception("disallowed script/binary extension for " + what + ": " + p);
            return norm;
        }

        // folder: thư mục có <Screen>.layout.txt + <Screen>/; outRoot: thư mục Assets nhận kết quả
        // shot: đường dẫn PNG để chụp prefab vừa dựng (Shot.cs), "" = không chụp
        public static ImportResult Import(string folder, string outRoot = DefaultOutRoot, string shot = "")
        {
            var res = new ImportResult();
            var sw = Stopwatch.StartNew();
            res.Lap("start");
            try
            {
                string safeOutRoot = ValidateAssetsPath(string.IsNullOrEmpty(outRoot) ? DefaultOutRoot : outRoot, "outRoot");
                if (!string.IsNullOrEmpty(shot))
                {
                    string shotExt = Path.GetExtension(shot.Trim()).ToLowerInvariant();
                    if (shotExt == ".cs" || shotExt == ".dll" || shotExt == ".asmdef" || shotExt == ".asmref" || shotExt == ".rsp")
                        throw new Exception("disallowed extension for shot: " + shot);
                }
                Run(folder, safeOutRoot, res);
                res.ok = true;
                if (!string.IsNullOrEmpty(shot))
                {
                    try { PsAssistant.UI.Editor.Shot.Render(res.prefab, shot, res.canvasW, res.canvasH); res.shot = shot; }
                    catch (Exception e) { res.shotError = e.Message; }
                    res.Lap("shot");
                }
            }
            catch (Exception e)
            {
                res.ok = false;
                res.error = e.Message;
                UnityEngine.Debug.LogError("[UnityLab] PSD import failed: " + e);
            }
            res.ms = sw.ElapsedMilliseconds;
            return res;
        }

        static void Run(string folder, string outRoot, ImportResult res)
        {
            if (!Directory.Exists(folder)) throw new Exception("Folder not found: " + folder);
            var layoutFile = Directory.GetFiles(folder, "*.layout.txt").FirstOrDefault() ?? throw new Exception("the folder has no *.layout.txt file");
            var screen = Path.GetFileName(layoutFile).Replace(".layout.txt", "");
            res.screen = screen;
            var doc = Json.Parse(File.ReadAllText(layoutFile)) as Dictionary<string, object> ?? throw new Exception("layout.txt is not a JSON object");
            var info = Json.Obj(doc, "info") ?? throw new Exception("layout.txt has no info");
            var ver = Json.S(info, "version");
            if (!(ver.StartsWith("0.6") || ver.StartsWith("0.7"))) throw new Exception("layout schema " + ver + " is not supported (needs 0.6.x / 0.7.x)");
            var canvas = Json.Obj(info, "canvas");
            var size = Json.Obj(canvas, "size") ?? Json.Obj(canvas, "image");
            var bas = Json.Obj(canvas, "base");
            var canvasSize = new Vector2(Json.F(size, "w"), Json.F(size, "h"));
            var center = bas != null ? new Vector2(Json.F(bas, "x"), Json.F(bas, "y")) : canvasSize / 2;
            res.canvasW = Mathf.RoundToInt(canvasSize.x);
            res.canvasH = Mathf.RoundToInt(canvasSize.y);
            var images = Json.Obj(info, "images") ?? new Dictionary<string, object>();
            var rootJson = Json.Obj(doc, "root") ?? throw new Exception("layout.txt has no root");
#if PSAUI_TMP
            fontRes = new FontResolver(Json.Obj(info, "fonts"), outRoot, res);
            try
            {
#endif
            var root = Build(rootJson);
            res.nodes = Count(root);

            // 1) kiểm đủ ảnh trước khi động vào asset
            var imgDir = Path.GetFullPath(Path.Combine(folder, screen));
            string imgDirPrefix = imgDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            var need = new Dictionary<string, string>(); // khoá ảnh -> file nguồn
            var borders = new Dictionary<string, Vector4>(); // khoá ảnh -> viền 9-slice (l, b, r, t)
            var keyToAsset = new Dictionary<string, string>();
            Walk(root, n =>
            {
                if (n.type != "Image" && n.type != "Mask") return;
                var key = Json.S(n.json, "image");
                images.TryGetValue(key, out var im);
                // ảnh có sẵn trong game: dùng thẳng sprite đó
                var asset = Json.S(im, "asset");
                if (asset != "" && LoadSprite(asset) != null) { if (!keyToAsset.ContainsKey(key)) res.fromGame++; keyToAsset[key] = asset; return; }
                var sl = Json.Arr(im, "slice");
                if (sl != null && sl.Count == 4) borders[key] = new Vector4(Num(sl[0]), Num(sl[1]), Num(sl[2]), Num(sl[3]));
                var file = im != null ? Json.S(im, "file", key + ".png") : key + ".png";
                string fullSrc = Path.GetFullPath(Path.Combine(imgDir, file));
                if (!fullSrc.StartsWith(imgDirPrefix, StringComparison.OrdinalIgnoreCase))
                    throw new Exception("invalid image path outside layout folder: " + file);
                string ext = Path.GetExtension(fullSrc);
                if (!AllowedImageExts.Contains(ext))
                    throw new Exception("disallowed image extension: " + file);
                need[key] = fullSrc;
            });
            var missing = need.Where(kv => !File.Exists(kv.Value)).Select(kv => Path.GetFileName(kv.Value)).ToList();
            if (missing.Count > 0) throw new Exception("missing " + missing.Count + " images: " + string.Join(", ", missing.Take(8)));
            res.Lap("read");

            // 2) chép ảnh vào kho dùng chung SharedSprites (ảnh cùng nội dung + cùng viền 9-slice dùng chung 1 file xuyên suốt các màn)
            var outDir = outRoot + "/" + Safe(screen);
            Directory.CreateDirectory(outDir);
            var spriteDir = outRoot + "/SharedSprites";
            Directory.CreateDirectory(spriteDir);
            var poolByHash = new Dictionary<string, string>();
            var byHash = new Dictionary<string, string>();
            var pathBorder = new Dictionary<string, Vector4>();
            var toWrite = new List<(string dest, byte[] bytes, Vector4 border)>();
            // kho có sẵn: băm lại chỉ file nào đổi từ lần trước (ContentHash nhớ theo cỡ + giờ sửa, trong phiên Editor)
            foreach (var existing in Directory.GetFiles(spriteDir, "*.png"))
            {
                var p = existing.Replace('\\', '/');
                var eh = ContentHash(p) + "|" + BorderKey(ReadMetaBorder(p + ".meta"));
                if (!poolByHash.ContainsKey(eh)) poolByHash[eh] = p;
            }
            foreach (var kv in need)
            {
                var bd = borders.TryGetValue(kv.Key, out var b0) ? b0 : Vector4.zero;
                var h = ContentHash(kv.Value) + "|" + BorderKey(bd);
                if (byHash.TryGetValue(h, out var same)) { keyToAsset[kv.Key] = same; res.reused++; continue; }
                if (poolByHash.TryGetValue(h, out var pooled))
                {
                    byHash[h] = pooled;
                    keyToAsset[kv.Key] = pooled;
                    if (bd != Vector4.zero) { pathBorder[pooled] = bd; res.sliced++; }
                    res.sprites++;
                    continue;
                }
                var bytes = File.ReadAllBytes(kv.Value);
                var baseName = Safe(Path.GetFileNameWithoutExtension(kv.Value));
                var dest = spriteDir + "/" + baseName + ".png";
                // tên đã có (trên đĩa hoặc chờ ghi trong lần này) mà khác nội dung: thêm hậu tố
                if ((File.Exists(dest) && !File.ReadAllBytes(dest).SequenceEqual(bytes)) || toWrite.Exists(w => w.dest == dest && !w.bytes.SequenceEqual(bytes)))
                    dest = spriteDir + "/" + Safe(screen) + "_" + baseName + "_" + h.Substring(0, 6).ToLowerInvariant() + ".png";
                if ((!File.Exists(dest) || !File.ReadAllBytes(dest).SequenceEqual(bytes)) && !toWrite.Exists(w => w.dest == dest))
                    toWrite.Add((dest, bytes, bd));
                byHash[h] = dest;
                poolByHash[h] = dest;
                keyToAsset[kv.Key] = dest;
                if (bd != Vector4.zero) { pathBorder[dest] = bd; res.sliced++; }
                res.sprites++;
            }
            res.Lap("copy");
            WriteAndImport(toWrite, Directory.GetFiles(spriteDir, "*.png").Select(f => f.Replace('\\', '/')), res);
            res.Lap("import");
            // kiểm lại thiết lập Sprite (ảnh cũ / ảnh không có .meta mẫu); ảnh nào phải import lại thì import chung một lượt
            AssetDatabase.StartAssetEditing();
            try { foreach (var p in byHash.Values) if (SpriteSettings(p, pathBorder.TryGetValue(p, out var bd) ? bd : Vector4.zero)) res.reimported++; }
            finally { AssetDatabase.StopAssetEditing(); }
            res.Lap("spriteSettings");

            // 3) dựng cây GameObject rồi lưu prefab
            Area(root);
            var parts = new List<(string name, int depth, GameObject go)>();
            var go = Make(root, null, center, canvasSize, keyToAsset, res, parts, 0);
            try
            {
                MakeParts(parts, outDir + "/Parts", res);
                var prefabPath = outDir + "/" + Safe(screen) + ".prefab";
                PrefabUtility.SaveAsPrefabAsset(go, prefabPath, out var saved);
                if (!saved) throw new Exception("Could not save prefab " + prefabPath);
                res.prefab = prefabPath;
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
            }
            res.Lap("build");
            AssetDatabase.SaveAssets();
            res.Lap("save");
#if PSAUI_TMP
            }
            finally
            {
                fontRes = null;
            }
#endif
        }

#if PSAUI_TMP
        static FontResolver fontRes; // của lần import đang chạy (Run đặt)
#endif

        static Node Build(Dictionary<string, object> j)
        {
            var n = new Node { type = Json.S(j, "type", "Group"), name = Json.S(j, "name", "Node"), json = j };
            foreach (var e in Json.Arr(j, "elements") ?? new List<object>())
                if (e is Dictionary<string, object> d) n.kids.Add(Build(d));
            return n;
        }
        static void Walk(Node n, Action<Node> f) { f(n); foreach (var k in n.kids) Walk(k, f); }
        static int Count(Node n) => 1 + n.kids.Sum(Count);

        // vùng (toạ độ PSD) của mỗi node: ảnh / chữ theo x, y, w, h; group = bao các con
        static Rect Area(Node n)
        {
            if (!GroupTypes.Contains(n.type))
                return n.area = new Rect(Json.F(n.json, "x"), Json.F(n.json, "y"), Json.F(n.json, "w"), Json.F(n.json, "h"));
            Rect? u = null;
            foreach (var k in n.kids)
            {
                var r = Area(k);
                u = u == null ? r : Rect.MinMaxRect(Mathf.Min(u.Value.xMin, r.xMin), Mathf.Min(u.Value.yMin, r.yMin), Mathf.Max(u.Value.xMax, r.xMax), Mathf.Max(u.Value.yMax, r.yMax));
            }
            return n.area = u ?? new Rect(0, 0, 0, 0);
        }

        // Neo (trường "anchor" do bước dọn của plugin ghi, ngoài contract 0.7): đổi anchor / pivot mà giữ nguyên vùng đang hiện.
        // Điểm: "top", "bottomleft"... (giữ cỡ, bám góc / cạnh đó của cha); giãn: "stretch" (cả hai chiều), "stretch-top" / "stretch-bottom"
        // (giãn ngang, bám cạnh trên / dưới), "stretch-left" / "stretch-right" (giãn dọc), "stretch-x" / "stretch-y" (giãn một chiều, giữa).
        static readonly Dictionary<string, Vector4> Anchors = new Dictionary<string, Vector4>
        {
            // xMin, yMin, xMax, yMax của anchor (0..1 trong cha, y từ dưới lên)
            ["center"] = new Vector4(.5f, .5f, .5f, .5f), ["top"] = new Vector4(.5f, 1, .5f, 1), ["bottom"] = new Vector4(.5f, 0, .5f, 0),
            ["left"] = new Vector4(0, .5f, 0, .5f), ["right"] = new Vector4(1, .5f, 1, .5f), ["topleft"] = new Vector4(0, 1, 0, 1),
            ["topright"] = new Vector4(1, 1, 1, 1), ["bottomleft"] = new Vector4(0, 0, 0, 0), ["bottomright"] = new Vector4(1, 0, 1, 0),
            ["stretch"] = new Vector4(0, 0, 1, 1), ["stretch-top"] = new Vector4(0, 1, 1, 1), ["stretch-bottom"] = new Vector4(0, 0, 1, 0),
            ["stretch-left"] = new Vector4(0, 0, 0, 1), ["stretch-right"] = new Vector4(1, 0, 1, 1), ["stretch-x"] = new Vector4(0, .5f, 1, .5f),
            ["stretch-y"] = new Vector4(.5f, 0, .5f, 1),
        };

        static void Anchor(RectTransform rt, Vector2 parentSize, string anchor, ImportResult res, string name)
        {
            if (string.IsNullOrEmpty(anchor) || anchor == "center") return;
            if (!Anchors.TryGetValue(anchor, out var a)) { res.warnings.Add(name + ": unknown anchor " + anchor + ", kept centered"); return; }
            // vùng hiện tại trong cha (gốc ở tâm cha)
            var p = rt.anchoredPosition; var s = rt.sizeDelta;
            float l = p.x - s.x / 2, r = p.x + s.x / 2, b = p.y - s.y / 2, t = p.y + s.y / 2;
            rt.anchorMin = new Vector2(a.x, a.y);
            rt.anchorMax = new Vector2(a.z, a.w);
            // pivot: neo điểm thì trùng điểm neo; giãn thì giữa (giãn bám cạnh thì pivot ở cạnh đó)
            rt.pivot = new Vector2(a.x == a.z ? a.x : .5f, a.y == a.w ? a.y : .5f);
            rt.offsetMin = new Vector2(l - (a.x - .5f) * parentSize.x, b - (a.y - .5f) * parentSize.y);
            rt.offsetMax = new Vector2(r - (a.z - .5f) * parentSize.x, t - (a.w - .5f) * parentSize.y);
        }

        static float Num(object o) => o is double d ? (float)d : Convert.ToSingle(o, CultureInfo.InvariantCulture);

        static GameObject Make(Node n, RectTransform parent, Vector2 parentCenter, Vector2 canvasSize, Dictionary<string, string> sprites, ImportResult res,
            List<(string name, int depth, GameObject go)> parts, int depth)
        {
            var go = new GameObject(Safe(n.name), typeof(RectTransform));
            var rt = (RectTransform)go.transform;
            if (parent != null) rt.SetParent(parent, false);
            rt.anchorMin = rt.anchorMax = rt.pivot = new Vector2(0.5f, 0.5f);
            Vector2 c;
            if (n.type == "Root")
            {
                rt.sizeDelta = canvasSize;
                rt.anchoredPosition = Vector2.zero;
                c = parentCenter; // con của root đo từ tâm canvas
            }
            else
            {
                c = n.area.center;
                rt.sizeDelta = n.area.size;
                rt.anchoredPosition = new Vector2(c.x - parentCenter.x, parentCenter.y - c.y); // y đảo (PSD xuống, Unity lên), không ra -0
                if (parent != null) Anchor(rt, parent.rect.size, Json.S(n.json, "anchor"), res, n.name);
            }
            var opacity = Json.Has(n.json, "opacity") ? Json.F(n.json, "opacity", 100) / 100f : 1f;
            switch (n.type)
            {
                case "Image":
                case "Mask":
                {
                    var img = go.AddComponent<Image>();
                    var key = Json.S(n.json, "image");
                    if (sprites.TryGetValue(key, out var p)) img.sprite = LoadSprite(p);
                    if (img.sprite == null) res.warnings.Add("Could not load sprite " + key);
                    else if (img.sprite.border != Vector4.zero) img.type = Image.Type.Sliced;
                    img.color = new Color(1, 1, 1, opacity);
                    img.raycastTarget = false;
                    if (n.type == "Mask") res.warnings.Add(n.name + ": Mask is not supported yet, built as Image");
                    break;
                }
                case "Text":
                    MakeText(go, n.json, opacity, res);
                    res.texts++;
                    break;
                case "Root":
                case "Group":
                    if (opacity < 0.999f) go.AddComponent<CanvasGroup>().alpha = opacity;
                    break;
                case "Button":
                    res.buttons++;
                    break;
                case "List":
                    break;
                default:
                    res.warnings.Add(n.name + ": " + n.type + " is not supported yet, built as Group");
                    break;
            }
            // contract layout 0.7 (như ExportUIPro): phần tử đầu danh sách nằm trên cùng -> dựng từ cuối lên (con sau vẽ đè con trước)
            for (int i = n.kids.Count - 1; i >= 0; i--) Make(n.kids[i], rt, c, canvasSize, sprites, res, parts, depth + 1);
            var lay = Json.Obj(n.json, "layout");
            if (lay != null) { AddLayout(go, lay); res.layouts++; }
            if (n.type == "List") { MakeScroll(go); res.lists++; }
            var part = Json.S(n.json, "prefab");
            if (part != "" && n.type != "Root") parts.Add((part, depth, go));
            if (n.type == "Button")
            {
                var btn = go.AddComponent<Button>();
                var target = go.GetComponentsInChildren<Image>(true).FirstOrDefault();
                if (target != null) { target.raycastTarget = true; btn.targetGraphic = target; }
                else res.warnings.Add(n.name + ": Button has no image to click");
            }
            return go;
        }

        static void MakeText(GameObject go, Dictionary<string, object> j, float opacity, ImportResult res)
        {
            var text = Json.S(j, "text");
            var size = Json.F(j, "size", 24);
            var color = Hex(Json.S(j, "color", "ffffff"), opacity);
            var align = Json.S(j, "align", "left").ToLowerInvariant();
            var paragraph = Json.S(j, "textType") == "paragraph";
#if PSAUI_TMP
            var t = go.AddComponent<TextMeshProUGUI>();
            var fa = fontRes?.Get(Json.S(j, "font"));
            // không có font của PSD: font thay thế (font TMP mặc định, padding lớn) gán thẳng để vẫn làm được viền / bóng như PSD
            bool missing = fa == null;
            if (fa == null) fa = fontRes?.Fallback();
            if (fa == null) { try { fa = TMP_Settings.defaultFontAsset; } catch (Exception ex) { UnityLab.LabDebug.Swallow("Importer.TmpDefaultFont", ex); } }
            if (fa != null) t.font = fa;
            // nhiều màu: chữ rich text có <color> từng đoạn (psd-export.js); "text" chỉ để đọc
            var rich = Json.S(j, "rich");
            t.richText = true;
            t.text = rich != "" ? rich : text;
            t.fontSize = size;
            // font PSD đậm (Black / Heavy / Bold...) mà phải dùng font thay thế mảnh: đậm giả cho gần dáng chữ
            bool heavy = missing && System.Text.RegularExpressions.Regex.IsMatch(Json.S(j, "font"), "(Black|Heavy|ExtraBold|UltraBold|Bold|Semibold|Fat)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            bool isBold = j.TryGetValue("bold", out var boldVal) && AsBool(boldVal);
            bool isItalic = j.TryGetValue("italic", out var italVal) && AsBool(italVal);
            if (isBold || heavy) t.fontStyle |= FontStyles.Bold;
            if (isItalic) t.fontStyle |= FontStyles.Italic;
            t.characterSpacing = Json.F(j, "tracking") / 10f; // PSD: 1/1000 em, TMP: 1/100 em
            var leading = Json.F(j, "leading");
            if (leading > 0 && size > 0 && text.Contains('\n') && t.font != null)
                t.lineSpacing = (leading / size - t.font.faceInfo.lineHeight / Mathf.Max(1f, t.font.faceInfo.pointSize)) * 100f; // khoảng dòng cố định của PSD
            var mat = fontRes?.Material(t.font, j, size);
            if (mat != null) t.fontSharedMaterial = mat;
            t.color = color;
            t.raycastTarget = false;
            t.alignment = align == "center" ? TextAlignmentOptions.Center : align == "right" ? TextAlignmentOptions.Right : TextAlignmentOptions.Left;
            t.overflowMode = TextOverflowModes.Overflow;
#if PSAUI_TMP_WRAPMODE
            t.textWrappingMode = paragraph ? TextWrappingModes.Normal : TextWrappingModes.NoWrap;
#else
            t.enableWordWrapping = paragraph;
#endif
            if (t.font == null) res.warnings.Add("the project has no default TMP font (Window › TextMeshPro › Import TMP Essential Resources)");
            // font thay thế khác bề ngang font PSD (LiberationSans so với CookieRun): chữ một dòng chỉnh cỡ cho phần MỰC của chữ bằng bề
            // ngang chữ trong PSD (khung = vùng điểm ảnh của layer chữ, không gồm viền). So theo bề ngang ô chữ (advance) thì co quá tay:
            // "2", "66" nhỏ hẳn (man_play_fix). Giới hạn 0.75..1.15 lần
            if (missing && t.font != null && !paragraph && !text.Contains('\n'))
            {
                var box = ((RectTransform)go.transform).sizeDelta.x;
                t.ForceMeshUpdate();
                var ink = t.textBounds.size.x;
                if (box > 4 && ink > 1 && Mathf.Abs(ink - box) > box * 0.04f) t.fontSize = size * Mathf.Clamp(box / ink, 0.75f, 1.15f);
            }
#else
            var t = go.AddComponent<Text>();
            t.text = text;
            t.fontSize = Mathf.RoundToInt(size);
            t.color = color;
            t.raycastTarget = false;
            t.alignment = align == "center" ? TextAnchor.MiddleCenter : align == "right" ? TextAnchor.MiddleRight : TextAnchor.MiddleLeft;
            t.horizontalOverflow = paragraph ? HorizontalWrapMode.Wrap : HorizontalWrapMode.Overflow;
            t.verticalOverflow = VerticalWrapMode.Overflow;
            t.font = BuiltinFont();
            if (res.texts == 0) res.warnings.Add("the project has no TextMeshPro: text built with UI.Text");
#endif
#if !PSAUI_TMP
            // UI.Text (game không có TMP): viền / bóng bằng component Outline / Shadow, font mặc định
            var st = Json.Obj(j, "stroke");
            if (st != null) { var o = go.AddComponent<Outline>(); var sz = Json.F(st, "size"); o.effectDistance = new Vector2(sz, -sz); o.effectColor = Hex(Json.S(st, "color", "000000"), 1); }
            var sh = Json.Obj(j, "shadow");
            if (sh != null) { var d = go.AddComponent<Shadow>(); d.effectDistance = new Vector2(Json.F(sh, "dx"), -Json.F(sh, "dy")); d.effectColor = Hex(Json.S(sh, "color", "000000"), Json.F(sh, "opacity", .75f)); }
            if (!string.IsNullOrEmpty(Json.S(j, "font"))) res.warnings.Add("the game has no TextMeshPro: text uses the default UI.Text font, PSD fonts are not mapped");
#endif
        }

        static bool AsBool(object v) =>
            v is bool b ? b : v is long l ? l != 0 : v is int i ? i != 0 : v is double d ? d != 0 : v is string s && (s == "true" || s == "1");

#if !PSAUI_TMP
        static Font BuiltinFont()
        {
            try { var f = Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf"); if (f != null) return f; } catch (Exception ex) { UnityLab.LabDebug.Swallow("Importer.BuiltinLegacyFont", ex); }
            try { return Resources.GetBuiltinResource<Font>("Arial.ttf"); } catch (Exception ex) { UnityLab.LabDebug.Swallow("Importer.BuiltinArialFont", ex); return null; }
        }
#endif

        static Color Hex(string hex, float alpha)
        {
            hex = (hex ?? "").TrimStart('#');
            if (hex.Length != 6 || !int.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var v)) return new Color(1, 1, 1, alpha);
            return new Color(((v >> 16) & 255) / 255f, ((v >> 8) & 255) / 255f, (v & 255) / 255f, alpha);
        }

        // con xếp đều (psd-optimize.js findLayouts): { kind: grid | h | v, cols, rows, cell: [w, h], spacing: [x, y] }.
        // Vị trí con lúc dựng đã đúng chỗ PSD; LayoutGroup giữ chúng thẳng hàng khi thêm / bớt phần tử.
        static void AddLayout(GameObject go, Dictionary<string, object> lay)
        {
            var cell = Json.Arr(lay, "cell"); var sp = Json.Arr(lay, "spacing");
            var cs = cell != null && cell.Count == 2 ? new Vector2(Num(cell[0]), Num(cell[1])) : Vector2.zero;
            var gap = sp != null && sp.Count == 2 ? new Vector2(Num(sp[0]), Num(sp[1])) : Vector2.zero;
            var kind = Json.S(lay, "kind");
            if (kind == "grid")
            {
                var g = go.AddComponent<GridLayoutGroup>();
                g.cellSize = cs; g.spacing = gap; g.startCorner = GridLayoutGroup.Corner.UpperLeft; g.startAxis = GridLayoutGroup.Axis.Horizontal;
                g.childAlignment = TextAnchor.UpperLeft; g.constraint = GridLayoutGroup.Constraint.FixedColumnCount;
                g.constraintCount = Mathf.Max(1, Mathf.RoundToInt(Json.F(lay, "cols", 1)));
            }
            else if (kind == "h" || kind == "v")
            {
                HorizontalOrVerticalLayoutGroup l = kind == "h" ? (HorizontalOrVerticalLayoutGroup)go.AddComponent<HorizontalLayoutGroup>() : go.AddComponent<VerticalLayoutGroup>();
                l.spacing = kind == "h" ? gap.x : gap.y;
                l.childAlignment = TextAnchor.UpperLeft;
                l.childControlWidth = l.childControlHeight = l.childForceExpandWidth = l.childForceExpandHeight = false;
            }
        }

        // List: ScrollRect, khung nhìn = chính nhóm (RectMask2D cắt phần thừa), nội dung = con có LayoutGroup (không có thì bọc mọi con
        // vào "Content"). Cuộn ngang nếu nội dung xếp hàng ngang, còn lại cuộn dọc. Ảnh trong suốt để nhận kéo.
        static void MakeScroll(GameObject go)
        {
            var rt = (RectTransform)go.transform;
            RectTransform content = null;
            foreach (Transform c in go.transform) if (c.GetComponent<LayoutGroup>() != null) { content = (RectTransform)c; break; }
            if (content == null)
            {
                var kids = go.transform.Cast<Transform>().ToList();
                content = new GameObject("Content", typeof(RectTransform)).GetComponent<RectTransform>();
                content.SetParent(rt, false);
                content.anchorMin = Vector2.zero; content.anchorMax = Vector2.one; content.offsetMin = content.offsetMax = Vector2.zero;
                foreach (var k in kids) k.SetParent(content, true);
            }
            var lg = content.GetComponent<LayoutGroup>();
            bool horizontal = lg is HorizontalLayoutGroup;
            if (go.GetComponent<Graphic>() == null) { var hit = go.AddComponent<Image>(); hit.color = new Color(1, 1, 1, 0); }
            go.AddComponent<RectMask2D>();
            var sr = go.AddComponent<ScrollRect>();
            sr.viewport = rt; sr.content = content; sr.horizontal = horizontal; sr.vertical = !horizontal;
            sr.movementType = ScrollRect.MovementType.Elastic;
            if (lg != null)
            {
                // nội dung dài theo số phần tử, bám mép đầu khung nhìn
                SetPivot(content, horizontal ? new Vector2(0, .5f) : new Vector2(.5f, 1));
                var fit = content.gameObject.AddComponent<ContentSizeFitter>();
                if (horizontal) fit.horizontalFit = ContentSizeFitter.FitMode.PreferredSize; else fit.verticalFit = ContentSizeFitter.FitMode.PreferredSize;
            }
        }
        static void SetPivot(RectTransform rt, Vector2 p)
        {
            var d = p - rt.pivot;
            rt.pivot = p;
            rt.anchoredPosition += Vector2.Scale(d, rt.rect.size);
        }

        // nhóm lặp -> prefab con: lưu instance đầu thành prefab (nối với nó), các chỗ khác thay bằng instance của prefab rồi chép lại
        // giá trị riêng (sprite, chữ, màu, vị trí...) thành override. Nhóm sâu trước để prefab ngoài chứa prefab trong (nested).
        static void MakeParts(List<(string name, int depth, GameObject go)> parts, string dir, ImportResult res)
        {
            if (parts.Count == 0) return;
            Directory.CreateDirectory(dir);
            foreach (var grp in parts.GroupBy(p => p.name).OrderByDescending(g => g.Max(p => p.depth)))
            {
                var list = grp.Select(p => p.go).Where(g => g != null).ToList();
                if (list.Count < 2) continue;
                var path = dir + "/" + Safe(grp.Key) + ".prefab";
                var asset = PrefabUtility.SaveAsPrefabAssetAndConnect(list[0], path, InteractionMode.AutomatedAction, out var ok);
                if (!ok || asset == null) { res.warnings.Add("Could not save the child prefab " + path); continue; }
                int n = 1;
                foreach (var other in list.Skip(1))
                {
                    if (PrefabUtility.IsPartOfPrefabInstance(other) && PrefabUtility.GetNearestPrefabInstanceRoot(other) != other)
                    {
                        res.warnings.Add(other.name + ": nested inside an already-connected prefab instance, kept as-is");
                        continue;
                    }
                    var inst = (GameObject)PrefabUtility.InstantiatePrefab(asset, other.transform.parent);
                    inst.transform.SetSiblingIndex(other.transform.GetSiblingIndex());
                    if (CopyInto(other, inst)) { UnityEngine.Object.DestroyImmediate(other); n++; }
                    else { UnityEngine.Object.DestroyImmediate(inst); res.warnings.Add(other.name + ": structure differs from prefab " + grp.Key + ", kept the regular build"); }
                }
                res.parts.Add(path + " x" + n);
            }
        }
        // chép giá trị từ cây src sang cây dst cùng cấu trúc; tham chiếu trỏ vào src (vd. Button.targetGraphic) đổi sang chỗ tương ứng ở dst
        static bool CopyInto(GameObject src, GameObject dst)
        {
            var map = new Dictionary<UnityEngine.Object, UnityEngine.Object>();
            var pairs = new List<(Component s, Component d)>();
            bool Pair(Transform a, Transform b)
            {
                if (a.childCount != b.childCount) return false;
                map[a.gameObject] = b.gameObject;
                b.gameObject.name = a.gameObject.name;
                b.gameObject.SetActive(a.gameObject.activeSelf);
                var ra = (RectTransform)a; var rb = (RectTransform)b;
                rb.anchorMin = ra.anchorMin; rb.anchorMax = ra.anchorMax; rb.pivot = ra.pivot; rb.anchoredPosition = ra.anchoredPosition;
                rb.sizeDelta = ra.sizeDelta; rb.localScale = ra.localScale; rb.localRotation = ra.localRotation;
                map[ra] = rb;
                var used = new HashSet<Component>();
                foreach (var ca in a.GetComponents<Component>())
                {
                    if (ca is Transform) continue;
                    var cb = b.GetComponents(ca.GetType()).FirstOrDefault(c => !used.Contains(c)) ?? b.gameObject.AddComponent(ca.GetType());
                    used.Add(cb);
                    map[ca] = cb;
                    pairs.Add((ca, cb));
                }
                foreach (var cb in b.GetComponents<Component>()) if (!(cb is Transform) && !used.Contains(cb)) UnityEngine.Object.DestroyImmediate(cb);
                for (int i = 0; i < a.childCount; i++) if (!Pair(a.GetChild(i), b.GetChild(i))) return false;
                return true;
            }
            if (!Pair(src.transform, dst.transform)) return false;
            foreach (var (ca, cb) in pairs)
            {
                EditorUtility.CopySerialized(ca, cb);
                using (var so = new SerializedObject(cb))
                {
                    var it = so.GetIterator();
                    bool changed = false;
                    while (it.Next(true))
                        if (it.propertyType == SerializedPropertyType.ObjectReference && it.objectReferenceValue != null && map.TryGetValue(it.objectReferenceValue, out var to))
                        { it.objectReferenceValue = to; changed = true; }
                    if (changed) so.ApplyModifiedPropertiesWithoutUndo();
                }
            }
            return true;
        }

        // ảnh UI: Sprite, không mipmap, giữ nguyên cỡ (tới 8192), không nén; viền 9-slice (l, b, r, t); chỉ import lại khi cài đặt khác
        // -> true nếu phải import lại
        static bool SpriteSettings(string path, Vector4 border)
        {
            var ti = AssetImporter.GetAtPath(path) as TextureImporter;
            if (ti == null) return false;
            bool dirty = ti.textureType != TextureImporterType.Sprite || ti.spriteImportMode != SpriteImportMode.Single || ti.mipmapEnabled
                || !ti.alphaIsTransparency || ti.maxTextureSize != 8192 || ti.textureCompression != TextureImporterCompression.Uncompressed
                || ti.spriteBorder != border;
            if (!dirty) return false;
            ti.spriteBorder = border;
            ti.textureType = TextureImporterType.Sprite;
            ti.spriteImportMode = SpriteImportMode.Single;
            ti.mipmapEnabled = false;
            ti.alphaIsTransparency = true;
            ti.maxTextureSize = 8192;
            ti.textureCompression = TextureImporterCompression.Uncompressed;
            ti.SaveAndReimport();
            return true;
        }

        static string BorderKey(Vector4 b) => string.Format(CultureInfo.InvariantCulture, "{0},{1},{2},{3}", b.x, b.y, b.z, b.w);

        // Ghi ảnh mới vào kho rồi import đúng các file đó (không quét cả project như Refresh).
        // Ảnh mới được ghi kèm .meta chép từ .meta của một sprite đã có trong kho (đổi guid + viền 9-slice), nên Unity import
        // MỘT lần với thiết lập Sprite đúng ngay. Cách cũ: Refresh import với thiết lập mặc định rồi SaveAndReimport từng ảnh.
        // Đo trên SampleGame (Unity 6000.3, Card.psd 35 ảnh mới): 5,8 s -> xem số đo trong README của bridge.
        // Kho trống (chưa có .meta mẫu): ảnh đầu đi đường cũ, .meta của nó thành mẫu cho các ảnh còn lại.
        static void WriteAndImport(List<(string dest, byte[] bytes, Vector4 border)> files, IEnumerable<string> pool, ImportResult res)
        {
            if (files.Count == 0) return;
            string template = null;
            foreach (var p in pool)
            {
                if (files.Exists(f => f.dest == p) || !File.Exists(p + ".meta")) continue;
                var t = File.ReadAllText(p + ".meta");
                if (IsSpriteMeta(t)) { template = t; break; }
            }
            int start = 0;
            if (template == null)
            {
                var f = files[0];
                File.WriteAllBytes(f.dest, f.bytes);
                res.written++;
                ImportPaths(new List<string> { f.dest });
                if (SpriteSettings(f.dest, f.border)) res.reimported++;
                if (File.Exists(f.dest + ".meta") && IsSpriteMeta(File.ReadAllText(f.dest + ".meta"))) template = File.ReadAllText(f.dest + ".meta");
                start = 1;
            }
            var paths = new List<string>();
            for (int i = start; i < files.Count; i++)
            {
                var f = files[i];
                File.WriteAllBytes(f.dest, f.bytes);
                res.written++;
                if (template != null && !File.Exists(f.dest + ".meta")) File.WriteAllText(f.dest + ".meta", MetaFromTemplate(template, f.border));
                paths.Add(f.dest);
            }
            ImportPaths(paths);
        }

        static bool IsSpriteMeta(string meta) =>
            Regex.IsMatch(meta, @"(?m)^\s*textureType: 8\s*$") && Regex.IsMatch(meta, @"(?m)^\s*spriteMode: 1\s*$");

        static string MetaFromTemplate(string template, Vector4 border)
        {
            var t = Regex.Replace(template, @"(?m)^guid: [0-9a-fA-F]{32}", "guid: " + Guid.NewGuid().ToString("N"));
            t = Regex.Replace(t, @"(?m)^(\s*)spriteID:\s*[0-9a-fA-F]{32}", m => m.Groups[1].Value + "spriteID: " + Guid.NewGuid().ToString("N"));
            return Regex.Replace(t, @"spriteBorder: \{x: [^,]*, y: [^,]*, z: [^,]*, w: [^}]*\}",
                string.Format(CultureInfo.InvariantCulture, "spriteBorder: {{x: {0}, y: {1}, z: {2}, w: {3}}}", border.x, border.y, border.z, border.w));
        }

        // Chỉ import các file chỉ định. Thư mục chứa chưa có trong AssetDatabase (lần đầu) thì phải Refresh.
        static void ImportPaths(List<string> paths)
        {
            if (paths.Count == 0) return;
            if (paths.Any(p => !AssetDatabase.IsValidFolder(Path.GetDirectoryName(p).Replace('\\', '/'))))
            {
                AssetDatabase.Refresh(ImportAssetOptions.ForceSynchronousImport);
                return;
            }
            AssetDatabase.StartAssetEditing();
            try { foreach (var p in paths) AssetDatabase.ImportAsset(p, ImportAssetOptions.ForceSynchronousImport); }
            finally { AssetDatabase.StopAssetEditing(); }
        }

        // SHA1 nội dung file, nhớ theo đường dẫn + cỡ + giờ sửa (trong phiên Editor): khỏi đọc / băm lại cả kho mỗi lần dựng.
        static readonly Dictionary<string, (long len, long ticks, string hash)> HashCache = new Dictionary<string, (long, long, string)>();
        static string ContentHash(string path)
        {
            var fi = new FileInfo(path);
            if (HashCache.TryGetValue(fi.FullName, out var c) && c.len == fi.Length && c.ticks == fi.LastWriteTimeUtc.Ticks) return c.hash;
            string h;
            using (var sha = SHA1.Create()) h = BitConverter.ToString(sha.ComputeHash(File.ReadAllBytes(path))).Replace("-", "");
            HashCache[fi.FullName] = (fi.Length, fi.LastWriteTimeUtc.Ticks, h);
            return h;
        }

        // Bản cũ thiếu "\" trong regex (s*, d.) nên không bao giờ khớp: ảnh 9-slice trong kho bị coi như không viền,
        // ảnh cùng nội dung + cùng viền ở màn khác không được dùng lại.
        static Vector4 ReadMetaBorder(string metaPath)
        {
            if (!File.Exists(metaPath)) return Vector4.zero;
            try
            {
                var m = Regex.Match(File.ReadAllText(metaPath), @"spriteBorder:\s*\{x:\s*([-+\d.eE]+),\s*y:\s*([-+\d.eE]+),\s*z:\s*([-+\d.eE]+),\s*w:\s*([-+\d.eE]+)\}");
                if (!m.Success) return Vector4.zero;
                return new Vector4(Num(m.Groups[1].Value), Num(m.Groups[2].Value), Num(m.Groups[3].Value), Num(m.Groups[4].Value));
            }
            catch (Exception ex) { UnityLab.LabDebug.Swallow("Importer.ReadMetaBorder", ex); return Vector4.zero; }
        }

        public static Sprite LoadSprite(string spec)
        {
            if (string.IsNullOrEmpty(spec)) return null;
            int idx = spec.IndexOf('#');
            if (idx > 0)
            {
                var p = spec.Substring(0, idx);
                var sub = spec.Substring(idx + 1);
                var found = AssetDatabase.LoadAllAssetsAtPath(p).OfType<Sprite>().FirstOrDefault(s => s.name == sub);
                if (found != null) return found;
                return AssetDatabase.LoadAssetAtPath<Sprite>(p);
            }
            return AssetDatabase.LoadAssetAtPath<Sprite>(spec);
        }

        static void EnsureAssetFolder(string folder)
        {
            var parts = folder.Replace('\\', '/').Trim('/').Split('/');
            if (parts.Length == 0 || parts[0] != "Assets") return;
            var cur = "Assets";
            for (int i = 1; i < parts.Length; i++)
            {
                var next = cur + "/" + parts[i];
                if (!AssetDatabase.IsValidFolder(next)) AssetDatabase.CreateFolder(cur, parts[i]);
                cur = next;
            }
        }

        static Transform FindSceneObject(UnityEngine.SceneManagement.Scene scene, string objPath)
        {
            if (string.IsNullOrEmpty(objPath)) return null;
            var s = objPath.IndexOf('/');
            var rootName = s < 0 ? objPath : objPath.Substring(0, s);
            var rest = s < 0 ? "" : objPath.Substring(s + 1);
            foreach (var r in scene.GetRootGameObjects())
                if (r.name == rootName) return string.IsNullOrEmpty(rest) ? r.transform : r.transform.Find(rest);
            return null;
        }

        // Gán thông minh 4 tầng (Tầng 1: Image/Selectable, Tầng 2: AnimatorOverrideController, Tầng 3: MonoBehaviour Sprite field, Tầng 4: Cross-screen)
        public static Dictionary<string, object> Bind(Dictionary<string, object> cmd)
        {
            var res = new Dictionary<string, object> { ["ok"] = false };
            var sw = Stopwatch.StartNew();
            var changes = new List<object>(); // "đường dẫn GameObject: sprite cũ -> sprite mới" để người / AI soát
            try
            {
                var outDir = ValidateAssetsPath(Json.S(cmd, "outDir", DefaultOutRoot + "/Overrides"), "outDir");
                var mapObj = Json.Obj(cmd, "spriteMap") ?? new Dictionary<string, object>();
                var spriteMap = new Dictionary<string, Sprite>();
                foreach (var kv in mapObj) { var sp = LoadSprite(kv.Value?.ToString() ?? ""); if (sp != null) spriteMap[kv.Key] = sp; }
                var scopedObj = Json.Obj(cmd, "scopedMap") ?? new Dictionary<string, object>();
                int imagesChanged = 0, statesChanged = 0, scriptsChanged = 0, overridesCreated = 0, crossChanged = 0;
                var builtOverrides = new Dictionary<string, AnimatorOverrideController>();
                var createdAssets = new List<object>();

                bool IsSkippedDescendant(Transform t, HashSet<Transform> skipRoots)
                {
                    if (skipRoots == null || skipRoots.Count == 0) return false;
                    for (var cur = t; cur != null; cur = cur.parent)
                        if (skipRoots.Contains(cur)) return true;
                    return false;
                }

                void ApplyToRoot(GameObject root, Dictionary<string, Sprite> activeMap, string scopeTag, HashSet<Transform> skipRoots = null)
                {
                    foreach (var img in root.GetComponentsInChildren<Image>(true))
                    {
                        if (IsSkippedDescendant(img.transform, skipRoots)) continue;
                        if (img.sprite != null && AssetDatabase.TryGetGUIDAndLocalFileIdentifier(img.sprite, out var g, out long _) && activeMap.TryGetValue(g, out var to))
                        {
                            changes.Add(PathOf(img.transform) + ": " + img.sprite.name + " -> " + to.name);
                            img.sprite = to;
                            if (to.border != Vector4.zero && img.type == Image.Type.Simple) img.type = Image.Type.Sliced;
                            EditorUtility.SetDirty(img); imagesChanged++;
                        }
                    }
                    foreach (var sel in root.GetComponentsInChildren<Selectable>(true))
                    {
                        if (IsSkippedDescendant(sel.transform, skipRoots)) continue;
                        var st = sel.spriteState; bool stMod = false;
                        Sprite Swap(Sprite s) { if (s != null && AssetDatabase.TryGetGUIDAndLocalFileIdentifier(s, out var g, out long _) && activeMap.TryGetValue(g, out var to)) { stMod = true; return to; } return s; }
                        st.highlightedSprite = Swap(st.highlightedSprite); st.pressedSprite = Swap(st.pressedSprite);
                        st.selectedSprite = Swap(st.selectedSprite); st.disabledSprite = Swap(st.disabledSprite);
                        if (stMod) { sel.spriteState = st; EditorUtility.SetDirty(sel); statesChanged++; }
                    }

                    foreach (var mb in root.GetComponentsInChildren<MonoBehaviour>(true))
                    {
                        if (mb == null || mb is Image || mb is Selectable || IsSkippedDescendant(mb.transform, skipRoots)) continue;
                        using (var so = new SerializedObject(mb))
                        {
                            var it = so.GetIterator(); bool mod = false;
                            while (it.NextVisible(true))
                            {
                                if (it.propertyType == SerializedPropertyType.ObjectReference && it.objectReferenceValue is Sprite sp &&
                                    AssetDatabase.TryGetGUIDAndLocalFileIdentifier(sp, out var g, out long _) && activeMap.TryGetValue(g, out var to))
                                { it.objectReferenceValue = to; mod = true; scriptsChanged++; }
                            }
                            if (mod) so.ApplyModifiedPropertiesWithoutUndo();
                        }
                    }
                    foreach (var anim in root.GetComponentsInChildren<Animator>(true))
                    {
                        if (IsSkippedDescendant(anim.transform, skipRoots)) continue;
                        var ctrl = anim.runtimeAnimatorController; if (ctrl == null) continue;
                        var baseCtrl = ctrl is AnimatorOverrideController aoc ? aoc.runtimeAnimatorController : ctrl;
                        if (baseCtrl == null) continue;
                        var cacheKey = scopeTag + "|" + baseCtrl.GetInstanceID();
                        if (builtOverrides.TryGetValue(cacheKey, out var cachedOc)) { anim.runtimeAnimatorController = cachedOc; EditorUtility.SetDirty(anim); continue; }
                        bool anyCurve = false;
                        var overrides = new List<KeyValuePair<AnimationClip, AnimationClip>>();
                        foreach (var clip in baseCtrl.animationClips.Distinct())
                        {
                            if (clip == null) continue;
                            var bindings = AnimationUtility.GetObjectReferenceCurveBindings(clip).Where(b => b.propertyName == "m_Sprite").ToArray();
                            if (bindings.Length == 0) continue;
                            AnimationClip cloned = null;
                            foreach (var b in bindings)
                            {
                                var keys = AnimationUtility.GetObjectReferenceCurve(clip, b); bool kMod = false;
                                for (int i = 0; i < keys.Length; i++)
                                    if (keys[i].value is Sprite sp && AssetDatabase.TryGetGUIDAndLocalFileIdentifier(sp, out var g, out long _) && activeMap.TryGetValue(g, out var to))
                                    { keys[i].value = to; kMod = true; }
                                if (kMod)
                                {
                                    if (cloned == null) { EnsureAssetFolder(outDir); cloned = UnityEngine.Object.Instantiate(clip); cloned.name = Safe(scopeTag + "_" + clip.name); }
                                    AnimationUtility.SetObjectReferenceCurve(cloned, b, keys); anyCurve = true;
                                }
                            }
                            if (cloned != null)
                            {
                                var cPath = outDir + "/" + cloned.name + ".anim";
                                var existingClip = AssetDatabase.LoadAssetAtPath<AnimationClip>(cPath);
                                if (existingClip != null)
                                {
                                    string keepName = existingClip.name;
                                    EditorUtility.CopySerialized(cloned, existingClip);
                                    existingClip.name = keepName;
                                    EditorUtility.SetDirty(existingClip);
                                    UnityEngine.Object.DestroyImmediate(cloned);
                                    cloned = existingClip;
                                }
                                else
                                {
                                    AssetDatabase.CreateAsset(cloned, cPath);
                                }
                                createdAssets.Add(cPath);
                                overrides.Add(new KeyValuePair<AnimationClip, AnimationClip>(clip, cloned));
                            }
                        }

                        if (anyCurve && overrides.Count > 0)
                        {
                            EnsureAssetFolder(outDir);
                            var ocPath = outDir + "/" + Safe(scopeTag + "_" + baseCtrl.name) + ".overrideController";
                            var oc = AssetDatabase.LoadAssetAtPath<AnimatorOverrideController>(ocPath);
                            if (oc == null) { oc = new AnimatorOverrideController(baseCtrl); AssetDatabase.CreateAsset(oc, ocPath); }
                            else oc.runtimeAnimatorController = baseCtrl;
                            oc.ApplyOverrides(overrides); EditorUtility.SetDirty(oc);
                            createdAssets.Add(ocPath); builtOverrides[cacheKey] = oc;
                            anim.runtimeAnimatorController = oc; EditorUtility.SetDirty(anim); overridesCreated++;
                        }
                    }
                }

                void ApplyWithScopes(GameObject root, string baseTag)
                {
                    var scopedEntries = new List<(Transform sub, Dictionary<string, Sprite> subMap, string tag)>();
                    var scopedRoots = new HashSet<Transform>();
                    foreach (var skv in scopedObj)
                    {
                        var sub = root.transform.Find(skv.Key); if (sub == null) continue;
                        var subMap = new Dictionary<string, Sprite>(spriteMap);
                        if (skv.Value is Dictionary<string, object> sm)
                            foreach (var mkv in sm) { var sp = LoadSprite(mkv.Value?.ToString() ?? ""); if (sp != null) subMap[mkv.Key] = sp; }
                        var shortTag = skv.Key.Contains("/") ? skv.Key.Substring(skv.Key.LastIndexOf('/') + 1) : skv.Key;
                        scopedRoots.Add(sub);
                        scopedEntries.Add((sub, subMap, Safe(shortTag)));
                    }
                    if (spriteMap.Count > 0) ApplyToRoot(root, spriteMap, baseTag, scopedRoots);
                    foreach (var entry in scopedEntries)
                    {
                        var nestedSkips = new HashSet<Transform>();
                        foreach (var other in scopedRoots)
                            if (other != entry.sub && other.IsChildOf(entry.sub)) nestedSkips.Add(other);
                        ApplyToRoot(entry.sub.gameObject, entry.subMap, entry.tag, nestedSkips);
                    }
                }

                var rawPrefabPath = Json.S(cmd, "prefab");
                var rawScenePath = Json.S(cmd, "scene");
                var prefabPath = string.IsNullOrEmpty(rawPrefabPath) ? "" : ValidateAssetsPath(rawPrefabPath, "prefab");
                var scenePath = string.IsNullOrEmpty(rawScenePath) ? "" : ValidateAssetsPath(rawScenePath, "scene");
                var sceneObjPath = Json.S(cmd, "object");
                var crossList = Json.Arr(cmd, "crossScreenPaths");
                if (string.IsNullOrEmpty(prefabPath) && string.IsNullOrEmpty(scenePath) && (crossList == null || crossList.Count == 0))
                    throw new Exception("nothing to bind (needs prefab, or scene + object)");
                if (!string.IsNullOrEmpty(prefabPath) && !File.Exists(prefabPath)) throw new Exception("Prefab not found: " + prefabPath);
                if (!string.IsNullOrEmpty(scenePath) && !File.Exists(scenePath)) throw new Exception("Scene not found: " + scenePath);

                if (!string.IsNullOrEmpty(prefabPath))
                {
                    var root = PrefabUtility.LoadPrefabContents(prefabPath);
                    try { ApplyWithScopes(root, Path.GetFileNameWithoutExtension(prefabPath)); PrefabUtility.SaveAsPrefabAsset(root, prefabPath); }
                    finally { PrefabUtility.UnloadPrefabContents(root); }
                }

                // Màn nằm trong scene. Không đụng scene người dùng đang mở:
                //  - scene đích đang mở: sửa tại chỗ, nhưng có thay đổi chưa lưu thì từ chối (lưu scene sẽ lưu luôn việc dở của người dùng);
                //  - chưa mở: Editor có giao diện mở thêm (Additive), sửa, lưu riêng scene đó rồi đóng lại;
                //  - batchmode: luôn đọc lại scene từ đĩa (không dùng bản trong bộ nhớ).
                // Bản cũ mở Single không kiểm: Editor đang mở sẽ đóng scene hiện tại và mất thay đổi chưa lưu.
                if (!string.IsNullOrEmpty(scenePath))
                {
                    var loaded = UnityEngine.SceneManagement.SceneManager.GetSceneByPath(scenePath);
                    bool openedHere = false;
                    UnityEngine.SceneManagement.Scene sc;
                    if (Application.isBatchMode)
                    {
                        // luôn đọc lại từ đĩa: bỏ scene đang nằm trong bộ nhớ (có thể đã bị lệnh khác sửa mà không đánh dấu dirty)
                        if (loaded.IsValid() && loaded.isLoaded) EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                        sc = EditorSceneManager.OpenScene(scenePath, OpenSceneMode.Single);
                    }
                    else if (loaded.IsValid() && loaded.isLoaded)
                    {
                        if (loaded.isDirty) throw new Exception("Scene " + loaded.name + " is open with unsaved changes: save or discard them in Unity, then retry");
                        sc = loaded;
                    }
                    else { sc = EditorSceneManager.OpenScene(scenePath, OpenSceneMode.Additive); openedHere = true; }
                    try
                    {
                        var targetTf = FindSceneObject(sc, sceneObjPath) ?? throw new Exception("Cannot find " + sceneObjPath + " in " + scenePath);
                        ApplyWithScopes(targetTf.gameObject, Safe(targetTf.name));
                        EditorSceneManager.MarkSceneDirty(sc);
                        if (!EditorSceneManager.SaveScene(sc)) throw new Exception("Could not save scene " + scenePath);
                        res["scene"] = scenePath;
                    }
                    finally { if (openedHere) EditorSceneManager.CloseScene(sc, true); }
                }

                foreach (var cp in (Json.Arr(cmd, "crossScreenPaths") ?? new List<object>()).Select(x => x?.ToString() ?? "").Distinct().Where(x => x.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase) && x != prefabPath))
                {
                    var safeCp = ValidateAssetsPath(cp, "crossScreenPath");
                    if (!File.Exists(safeCp)) continue;
                    var cRoot = PrefabUtility.LoadPrefabContents(safeCp);
                    try { ApplyToRoot(cRoot, spriteMap, Path.GetFileNameWithoutExtension(safeCp)); PrefabUtility.SaveAsPrefabAsset(cRoot, safeCp); crossChanged++; }
                    finally { PrefabUtility.UnloadPrefabContents(cRoot); }
                }
                AssetDatabase.SaveAssets();
                res["ok"] = true; res["imagesChanged"] = imagesChanged; res["statesChanged"] = statesChanged;
                res["scriptsChanged"] = scriptsChanged; res["overridesCreated"] = overridesCreated;
                res["crossChanged"] = crossChanged; res["createdAssets"] = createdAssets;
                res["spritesMapped"] = spriteMap.Count; res["changes"] = changes;
            }
            catch (Exception e) { res["error"] = e.Message; }
            res["ms"] = sw.ElapsedMilliseconds;
            return res;
        }

        static string PathOf(Transform t)
        {
            var s = t.name;
            for (var p = t.parent; p != null; p = p.parent) s = p.name + "/" + s;
            return s;
        }


        static string Safe(string s)
        {
            foreach (var c in Path.GetInvalidFileNameChars()) s = s.Replace(c, '_');
            return string.IsNullOrWhiteSpace(s) ? "_" : s.Trim();
        }
    }
#else
    // game không có com.unity.ugui: phần còn lại của UnityLab vẫn chạy, lệnh dựng UI từ PSD báo cần gói (bản DLL che mã chuyển qua UguiHooks nếu project có uGUI)
    public static class Importer
    {
        public const string DefaultOutRoot = "Assets/PsAssistantUI";
        const string Need = "the game has no uGUI package (com.unity.ugui): add it to Packages/manifest.json to build / capture UI from PSD";
        public static ImportResult Import(string folder, string outRoot = DefaultOutRoot, string shot = "") =>
            UnityLab.UguiHooks.PsdImport != null ? UnityLab.UguiHooks.PsdImport(folder, outRoot, shot) : new ImportResult { ok = false, error = Need };
        public static Dictionary<string, object> Bind(Dictionary<string, object> cmd) =>
            UnityLab.UguiHooks.PsdBind != null ? UnityLab.UguiHooks.PsdBind(cmd) : new Dictionary<string, object> { ["ok"] = false, ["error"] = Need };
    }
#endif
}
