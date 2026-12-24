// Font + viền / bóng chữ (TMP) cho prefab dựng từ layout: info.fonts của layout (app tìm sẵn file font: trong game / trên máy / người chọn)
//  - font: dùng TMP_FontAsset có sẵn trong game cùng họ + kiểu; chưa có thì tạo (dynamic, đủ chữ Việt) từ file font
//    (file đã nằm trong game: dùng luôn, không chép; file ngoài: chép vào <outRoot>/Fonts). Không có file: font thay thế (Fallback(): font TMP mặc định tạo lại với padding 18 để giữ viền) + cảnh báo.
//  - viền (stroke "outside" của Photoshop): outline của TMP nằm giữa mép chữ -> outline dày s + mặt chữ phình s/2 = vành từ mép gốc ra s px.
//    Đơn vị SDF trên màn hình ~ atlasPadding * cỡ chữ / pointSize. Viền "inside": phình -s/2, "center": không phình.
//  - bóng đổ: underlay (lệch, mờ, màu + độ đục), phình theo viền để bóng bao cả viền.
//  - mỗi kiểu (font + cỡ + viền + bóng) một material lưu thành asset (<outRoot>/Fonts/Materials): prefab giữ được, chữ cùng kiểu dùng chung.
#if PSAUI_TMP
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using TMPro;
using UnityEditor;
using UnityEngine;
using UnityEngine.TextCore.LowLevel;

#if UNITYLAB_SAT_TMP
using PsAssistant.UI.Editor;
namespace PsAssistant.UI.Editor.SatTmp
#else
namespace PsAssistant.UI.Editor
#endif
{
    public class FontResolver
    {
        static readonly HashSet<string> AllowedFontExts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".ttf", ".otf", ".ttc"
        };

        // font tự tạo: padding lớn so với cỡ mẫu để viền dày trên chữ nhỏ vẫn vẽ được
        const int SamplePoint = 72, Padding = 18;
        readonly Dictionary<string, object> map;
        readonly string outRoot;
        readonly ImportResult res;
        readonly Dictionary<string, TMP_FontAsset> fonts = new Dictionary<string, TMP_FontAsset>();
        readonly Dictionary<string, Material> mats = new Dictionary<string, Material>();
        readonly HashSet<string> said = new HashSet<string>();
        List<TMP_FontAsset> cachedProjectFonts;

        public FontResolver(Dictionary<string, object> map, string outRoot, ImportResult res)
        {
            this.map = map ?? new Dictionary<string, object>();
            string norm = (outRoot ?? "").Trim().Replace('\\', '/').TrimEnd('/');
            if (!norm.StartsWith("Assets/", StringComparison.OrdinalIgnoreCase) || norm.IndexOf("..", StringComparison.Ordinal) >= 0)
                throw new Exception("invalid font outRoot (must be inside Assets/): " + outRoot);
            this.outRoot = norm;
            this.res = res;
        }

        void Note(string s) { if (said.Add(s)) res.fonts.Add(s); }
        void Warn(string s) { if (said.Add(s)) res.warnings.Add(s); }

        // tên PostScript của PSD -> font asset (null = để TMP dùng font mặc định)
        public TMP_FontAsset Get(string ps)
        {
            if (string.IsNullOrEmpty(ps)) return null;
            if (fonts.TryGetValue(ps, out var hit)) return hit;
            TMP_FontAsset fa = null;
            try { fa = Resolve(ps); }
            catch (Exception e) { Warn("Font " + ps + ": creating the font asset failed (" + e.Message + "), using the default font"); }
            fonts[ps] = fa;
            return fa;
        }

        List<TMP_FontAsset> ProjectFonts()
        {
            if (cachedProjectFonts != null) return cachedProjectFonts;
            cachedProjectFonts = new List<TMP_FontAsset>();
            foreach (var guid in AssetDatabase.FindAssets("t:TMP_FontAsset"))
            {
                var p = AssetDatabase.GUIDToAssetPath(guid);
                var a = AssetDatabase.LoadAssetAtPath<TMP_FontAsset>(p);
                if (a != null) cachedProjectFonts.Add(a);
            }
            return cachedProjectFonts;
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

        TMP_FontAsset Resolve(string ps)
        {
            var info = map.TryGetValue(ps, out var o) ? o as Dictionary<string, object> : null;
            if (info == null) { Warn("Font " + ps + ": no font file (not found in the game or on this machine), using the default TMP font"); return null; }
            string family = Json.S(info, "family"), style = Json.S(info, "style"), file = Json.S(info, "file"), asset = Json.S(info, "asset");
            // 1) font asset có sẵn trong game, cùng họ + kiểu
            if (family != "")
                foreach (var a in ProjectFonts())
                {
                    if (!Same(a.faceInfo.familyName, family) || !Same(a.faceInfo.styleName, style)) continue;
                    Note("Font " + ps + ": using the existing font asset " + AssetDatabase.GetAssetPath(a));
                    return a;
                }
            // 2) font asset plugin đã tạo lần trước
            var dir = outRoot + "/Fonts";
            var faPath = dir + "/" + Safe(ps) + " SDF.asset";
            var made = AssetDatabase.LoadAssetAtPath<TMP_FontAsset>(faPath);
            if (made != null) { Note("Font " + ps + ": using " + faPath); return made; }
            // 3) tạo từ file font (trong game: dùng luôn; ngoài: chép vào)
            if (asset == "")
            {
                if (file == "" || !File.Exists(file)) { Warn("Font " + ps + ": cannot read the file " + file + ", using the default TMP font"); return null; }
                string ext = Path.GetExtension(file);
                if (!AllowedFontExts.Contains(ext)) { Warn("Font " + ps + ": disallowed font extension " + ext + ", using the default TMP font"); return null; }
                string safeFileName = Safe(Path.GetFileName(file));
                if (string.IsNullOrEmpty(safeFileName) || safeFileName == "." || safeFileName == "..") { Warn("Font " + ps + ": invalid font file name, using the default TMP font"); return null; }
                EnsureAssetFolder(dir);
                asset = dir + "/" + safeFileName;
                string projRoot = Path.GetFullPath(Path.Combine(Application.dataPath, "..")).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                string dirPrefix = Path.GetFullPath(Path.Combine(projRoot, dir.Replace('/', Path.DirectorySeparatorChar))) + Path.DirectorySeparatorChar;
                string destFull = Path.GetFullPath(Path.Combine(projRoot, asset.Replace('/', Path.DirectorySeparatorChar)));
                if (!destFull.StartsWith(dirPrefix, StringComparison.OrdinalIgnoreCase)) { Warn("Font " + ps + ": unsafe destination path, using the default TMP font"); return null; }
                if (!File.Exists(asset)) File.Copy(Path.GetFullPath(file), asset);
                AssetDatabase.ImportAsset(asset, ImportAssetOptions.ForceSynchronousImport);
                Note("Font " + ps + ": copied " + file + " to " + asset);
            }
            else
            {
                string normAsset = asset.Trim().Replace('\\', '/');
                if (!normAsset.StartsWith("Assets/", StringComparison.OrdinalIgnoreCase) || normAsset.IndexOf("..", StringComparison.Ordinal) >= 0)
                {
                    Warn("Font " + ps + ": invalid asset path " + asset + ", using the default TMP font");
                    return null;
                }
                asset = normAsset;
            }
            var font = AssetDatabase.LoadAssetAtPath<Font>(asset);
            if (font == null) { Warn("Font " + ps + ": Unity could not load " + asset + ", using the default TMP font"); return null; }
            var fa = Create(font, Safe(ps) + " SDF", faPath);
            if (fa == null) { Warn("Font " + ps + ": TMP could not create a font asset from " + asset); return null; }
            Note("Font " + ps + ": created " + faPath + " from " + asset);
            return fa;
        }

        // font thay cho font PSD còn thiếu: bản SDF của font TMP mặc định (LiberationSans) nhưng padding 18 như font tự tạo.
        // Font mặc định chỉ có padding 9: viền 4px trên chữ ~30px vượt khoảng SDF, TMP tự thu viền còn ~60% (đo trên man_play_fix)
        TMP_FontAsset fallback;
        public TMP_FontAsset Fallback()
        {
            if (fallback != null) return fallback;
            TMP_FontAsset def = null;
            try { def = TMP_Settings.defaultFontAsset; } catch (Exception ex) { UnityLab.LabDebug.Swallow("Fonts.DefaultFontAsset", ex); }
            var path = outRoot + "/Fonts/Fallback SDF.asset";
            fallback = AssetDatabase.LoadAssetAtPath<TMP_FontAsset>(path);
            if (fallback == null && def != null)
            {
                // font asset mặc định của TMP Essentials không giữ sourceFontFile: tìm file font cùng họ trong project (TextMesh Pro/Fonts/LiberationSans.ttf)
                var src = def.sourceFontFile;
                if (src == null)
                    foreach (var guid in AssetDatabase.FindAssets("t:Font " + def.faceInfo.familyName))
                    {
                        var f = AssetDatabase.LoadAssetAtPath<Font>(AssetDatabase.GUIDToAssetPath(guid));
                        if (f != null && Same(f.name, def.faceInfo.familyName)) { src = f; break; }
                    }
                if (src != null)
                    try { fallback = Create(src, "Fallback SDF", path); } catch (Exception e) { Warn("Fallback font: creating it failed (" + e.Message + "), using the default TMP font"); }
                else Warn("Fallback font: no font file for " + def.name + ", thick text outlines may come out thinner");
            }
            if (fallback == null) fallback = def;
            if (fallback != null) Note("Missing fonts: using " + fallback.name + (fallback != def ? " (" + (def != null ? def.name : "default font") + ", padding " + Padding + " to keep outlines)" : ""));
            return fallback;
        }

        TMP_FontAsset Create(Font font, string name, string faPath)
        {
            EnsureAssetFolder(Path.GetDirectoryName(faPath).Replace('\\', '/'));
            var fa = TMP_FontAsset.CreateFontAsset(font, SamplePoint, Padding, GlyphRenderMode.SDFAA, 1024, 1024, AtlasPopulationMode.Dynamic, true);
            if (fa == null) return null;
            fa.name = name;
            AssetDatabase.CreateAsset(fa, faPath);
            // atlas + material nằm trong asset font, không thì mất khi lưu
            if (fa.atlasTextures != null)
                foreach (var t in fa.atlasTextures) if (t != null) { t.name = fa.name + " Atlas"; AssetDatabase.AddObjectToAsset(t, fa); }
            if (fa.material != null) { fa.material.name = fa.name + " Material"; AssetDatabase.AddObjectToAsset(fa.material, fa); }
            AssetDatabase.SaveAssets();
            return fa;
        }

        // material viền / bóng cho chữ cỡ size (px) dùng font asset fa; null = không có viền / bóng (dùng material của font)
        public Material Material(TMP_FontAsset fa, Dictionary<string, object> j, float size)
        {
            var stroke = Json.Obj(j, "stroke");
            var shadow = Json.Obj(j, "shadow");
            if (fa == null || (stroke == null && shadow == null) || size <= 0) return null;
            // px trên màn hình của 1 đơn vị (0..1) _OutlineWidth / _FaceDilate / _Underlay*: gấp đôi atlasPadding x tỉ lệ cỡ chữ
            // (đo trên Card.psd: dùng 1x thì viền 4px ra 8px, docs/psd-unity-ui.md)
            float unit = Mathf.Max(0.01f, 2f * fa.atlasPadding * size / Mathf.Max(1f, fa.faceInfo.pointSize));
            float s = stroke != null ? Json.F(stroke, "size") : 0, w = 0, dil = 0;
            if (s > 0)
            {
                var pos = Json.S(stroke, "position", "outside");
                w = s / unit;
                dil = pos == "inside" ? -w : pos == "center" ? 0 : w;
                if (w > 1f) { Warn("Text size " + size.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture) + "px: outline " + s.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture) + "px is thicker than font asset " + fa.name + " can draw; the outline will be thinner than in the PSD"); w = 1f; dil = Mathf.Clamp(dil, -1f, 1f); }
            }
            string faKey = AssetDatabase.AssetPathToGUID(AssetDatabase.GetAssetPath(fa));
            if (string.IsNullOrEmpty(faKey)) faKey = fa.name;
            var key = faKey + "|" + size.ToString("0.#", CultureInfo.InvariantCulture) + "|" + Json.Write(stroke) + "|" + Json.Write(shadow);
            if (mats.TryGetValue(key, out var m)) return m;
            var dir = outRoot + "/Fonts/Materials";
            EnsureAssetFolder(dir);
            var path = dir + "/" + Safe(fa.name) + " " + Hash(key) + ".mat";
            m = AssetDatabase.LoadAssetAtPath<Material>(path);
            if (m == null)
            {
                m = new Material(fa.material) { name = Path.GetFileNameWithoutExtension(path) };
                if (s > 0)
                {
                    m.SetColor("_OutlineColor", Col(Json.S(stroke, "color", "000000"), Json.F(stroke, "opacity", 1)));
                    m.SetFloat("_OutlineWidth", w);
                    m.SetFloat("_FaceDilate", dil);
                    m.EnableKeyword("OUTLINE_ON");
                }
                if (shadow != null)
                {
                    m.EnableKeyword("UNDERLAY_ON");
                    m.SetColor("_UnderlayColor", Col(Json.S(shadow, "color", "000000"), Json.F(shadow, "opacity", .75f)));
                    m.SetFloat("_UnderlayOffsetX", Mathf.Clamp(Json.F(shadow, "dx") / unit, -1, 1));
                    m.SetFloat("_UnderlayOffsetY", Mathf.Clamp(-Json.F(shadow, "dy") / unit, -1, 1)); // PSD y xuống, TMP y lên
                    m.SetFloat("_UnderlaySoftness", Mathf.Clamp01(Json.F(shadow, "size") / unit));
                    m.SetFloat("_UnderlayDilate", Mathf.Clamp(dil + (s > 0 ? w : 0) * .5f, -1, 1)); // bóng bao cả viền
                }
                ShaderUtilities.UpdateShaderRatios(m); // đổi bằng code thì TMP không tự tính lại tỉ lệ shader (_ScaleRatioA...)
                AssetDatabase.CreateAsset(m, path);
            }
            mats[key] = m;
            return m;
        }

        static bool Same(string a, string b) => Norm(a) == Norm(b);
        static string Norm(string s) => (s ?? "").ToLowerInvariant().Replace(" ", "").Replace("-", "").Replace("_", "");
        static string Safe(string s) { foreach (var c in Path.GetInvalidFileNameChars()) s = s.Replace(c, '_'); return s; }
        static string Hash(string s) { using (var h = SHA1.Create()) return BitConverter.ToString(h.ComputeHash(Encoding.UTF8.GetBytes(s))).Replace("-", "").Substring(0, 8); }
        static Color Col(string hex, float a)
        {
            hex = (hex ?? "").TrimStart('#');
            return hex.Length == 6 && int.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var v)
                ? new Color(((v >> 16) & 255) / 255f, ((v >> 8) & 255) / 255f, (v & 255) / 255f, a) : new Color(0, 0, 0, a);
        }
    }
}
#endif
