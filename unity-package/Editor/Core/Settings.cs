// settings: đọc / sửa ProjectSettings (Tags, Layers, SortingLayers, Physics / Physics2D layer collision matrix, Build Settings scenes).
//   POST /settings { section?: "all" | "tags" | "layers" | "sortingLayers" | "physics" | "physics2d" | "buildScenes" }   -> đọc
//   POST /settings { addTag?: "Enemy", removeTag?: "Old", setLayer?: {index: 8, name: "Enemy"}, addSortingLayer?: "FX",
//                    collision?: {layerA: "Player", layerB: "Enemy", ignore: true, is2D?: false},
//                    buildScenes?: ["Assets/Scenes/Main.unity", ...] }   -> sửa
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using UnityEditor;
using UnityEditor.Build;
using UnityEngine;
using UnityEngine.Rendering;

namespace UnityLab
{
    internal static class Settings
    {
        static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        public static Dictionary<string, object> Run(Dictionary<string, object> a)
        {
            a = a ?? new Dictionary<string, object>();
            var changes = new List<object>();

            bool hasWrite = a.ContainsKey("addTag") || a.ContainsKey("removeTag") || a.ContainsKey("setLayer")
                || a.ContainsKey("addSortingLayer") || a.ContainsKey("collision") || a.ContainsKey("buildScenes")
                || a.ContainsKey("render") || a.ContainsKey("quality") || a.ContainsKey("graphics")
                || a.ContainsKey("time") || a.ContainsKey("player");

            if (hasWrite)
            {
                bool needsSaveAssets = false;
                if (a.TryGetValue("addTag", out var atv) && atv != null) { changes.Add(ModifyTag(Convert.ToString(atv, Inv).Trim(), true)); needsSaveAssets = true; }
                if (a.TryGetValue("removeTag", out var rtv) && rtv != null) { changes.Add(ModifyTag(Convert.ToString(rtv, Inv).Trim(), false)); needsSaveAssets = true; }
                if (a.TryGetValue("setLayer", out var slv) && slv is Dictionary<string, object> sld) { changes.Add(SetLayer(sld)); needsSaveAssets = true; }
                if (a.TryGetValue("addSortingLayer", out var aslv) && aslv != null) { changes.Add(AddSortingLayer(Convert.ToString(aslv, Inv).Trim())); needsSaveAssets = true; }
                if (a.TryGetValue("collision", out var cv) && cv is Dictionary<string, object> cd) { changes.Add(SetCollision(cd)); needsSaveAssets = true; }
                if (a.TryGetValue("buildScenes", out var bsv) && bsv is List<object> bsl) { changes.Add(SetBuildScenes(bsl)); needsSaveAssets = true; }
                if (a.TryGetValue("render", out var rv) && rv is Dictionary<string, object> rd)
                    changes.AddRange(SetRenderSettings(rd));
                if (a.TryGetValue("quality", out var qv) && qv is Dictionary<string, object> qd) { changes.AddRange(SetQualitySettings(qd)); needsSaveAssets = true; }
                if (a.TryGetValue("graphics", out var gv) && gv is Dictionary<string, object> gd) { changes.AddRange(SetGraphicsSettings(gd)); needsSaveAssets = true; }
                if (a.TryGetValue("time", out var tv) && tv is Dictionary<string, object> td) { changes.AddRange(SetTimeSettings(td)); needsSaveAssets = true; }
                if (a.TryGetValue("player", out var pv) && pv is Dictionary<string, object> pd) { changes.AddRange(SetPlayerSettings(pd)); needsSaveAssets = true; }
                if (needsSaveAssets && changes.Count > 0) AssetDatabase.SaveAssets();
            }

            string section = a.TryGetValue("section", out var sv) && sv != null ? Convert.ToString(sv, Inv).Trim().ToLowerInvariant() : (hasWrite ? "none" : "all");
            var res = new Dictionary<string, object> { ["ok"] = true };
            if (changes.Count > 0) res["changes"] = changes;
            if (section == "none") return res;

            bool all = section == "" || section == "all";
            if (all || section == "tags") res["tags"] = UnityEditorInternal.InternalEditorUtility.tags.Cast<object>().ToList();
            if (all || section == "layers") res["layers"] = ReadLayers();
            if (all || section == "sortinglayers") res["sortingLayers"] = SortingLayer.layers.Select(l => (object)new Dictionary<string, object> { ["id"] = l.id, ["name"] = l.name, ["value"] = l.value }).ToList();
            if (all || section == "buildscenes") res["buildScenes"] = EditorBuildSettings.scenes.Select(s => (object)new Dictionary<string, object> { ["path"] = s.path, ["enabled"] = s.enabled }).ToList();
            if (section == "physics") res["physics"] = ReadCollisionMatrix(false);
            if (section == "physics2d") res["physics2d"] = ReadCollisionMatrix(true);
            if (all || section == "render") res["render"] = ReadRenderSettings();
            if (all || section == "quality") res["quality"] = ReadQualitySettings();
            if (all || section == "graphics") res["graphics"] = ReadGraphicsSettings();
            if (all || section == "time") res["time"] = ReadTimeSettings();
            if (all || section == "player") res["player"] = ReadPlayerSettings();
            return res;
        }

        static SerializedObject OpenTagManager()
        {
            var assets = AssetDatabase.LoadAllAssetsAtPath("ProjectSettings/TagManager.asset");
            if (assets == null || assets.Length == 0 || assets[0] == null)
                throw new Exception("Could not load ProjectSettings/TagManager.asset");
            return new SerializedObject(assets[0]);
        }

        static string ModifyTag(string tag, bool add)
        {
            if (string.IsNullOrEmpty(tag)) throw new Exception("tag name required");
            using (var so = OpenTagManager())
            {
                var tags = so.FindProperty("tags");
                if (tags == null) throw new Exception("TagManager has no 'tags' property");
                int existing = -1;
                for (int i = 0; i < tags.arraySize; i++)
                    if (tags.GetArrayElementAtIndex(i).stringValue == tag) { existing = i; break; }
                if (add)
                {
                    if (existing >= 0) return "tag already exists: " + tag;
                    int idx = tags.arraySize;
                    tags.InsertArrayElementAtIndex(idx);
                    tags.GetArrayElementAtIndex(idx).stringValue = tag;
                    so.ApplyModifiedPropertiesWithoutUndo();
                    return "added tag: " + tag;
                }
                else
                {
                    if (existing < 0) return "tag not found: " + tag;
                    tags.DeleteArrayElementAtIndex(existing);
                    so.ApplyModifiedPropertiesWithoutUndo();
                    return "removed tag: " + tag;
                }
            }
        }

        static string SetLayer(Dictionary<string, object> d)
        {
            if (!d.TryGetValue("index", out var iv) || iv == null) throw new Exception("setLayer requires index (8..31) and name");
            int idx = Convert.ToInt32(iv, Inv);
            if (idx < 8 || idx > 31) throw new Exception("User layer index must be between 8 and 31 (0..7 are Unity built-in layers)");
            string name = d.TryGetValue("name", out var nv) && nv != null ? Convert.ToString(nv, Inv).Trim() : "";
            using (var so = OpenTagManager())
            {
                var layers = so.FindProperty("layers");
                if (layers == null || idx >= layers.arraySize) throw new Exception("TagManager layers slot " + idx + " unavailable");
                var slot = layers.GetArrayElementAtIndex(idx);
                string before = slot.stringValue;
                slot.stringValue = name;
                so.ApplyModifiedPropertiesWithoutUndo();
                return $"layer[{idx}]: \"{before}\" -> \"{name}\"";
            }
        }

        static string AddSortingLayer(string name)
        {
            if (string.IsNullOrEmpty(name)) throw new Exception("sorting layer name required");
            if (SortingLayer.layers.Any(l => string.Equals(l.name, name, StringComparison.Ordinal)))
                return "sortingLayer already exists: " + name;
            using (var so = OpenTagManager())
            {
                var sl = so.FindProperty("m_SortingLayers");
                if (sl == null) throw new Exception("TagManager has no m_SortingLayers");
                int idx = sl.arraySize;
                sl.InsertArrayElementAtIndex(idx);
                var elem = sl.GetArrayElementAtIndex(idx);
                elem.FindPropertyRelative("name").stringValue = name;
                var uidProp = elem.FindPropertyRelative("uniqueID");
                if (uidProp != null)
                {
                    var usedIds = new HashSet<int>(SortingLayer.layers.Select(l => l.id));
                    int uid;
                    do { uid = Guid.NewGuid().GetHashCode() & 0x7FFFFFFF; } while (uid == 0 || usedIds.Contains(uid));
                    uidProp.intValue = uid;
                }
                so.ApplyModifiedPropertiesWithoutUndo();
                return "added sortingLayer: " + name;
            }
        }

        static List<object> ReadLayers()
        {
            var list = new List<object>();
            for (int i = 0; i < 32; i++)
            {
                string n = LayerMask.LayerToName(i);
                if (!string.IsNullOrEmpty(n))
                    list.Add(new Dictionary<string, object> { ["index"] = i, ["name"] = n });
            }
            return list;
        }

        static int ResolveLayerIndex(object v, string field)
        {
            if (v == null) throw new Exception(field + " required (layer name or index 0..31)");
            if (v is long lv) { int idx = (int)lv; if (idx < 0 || idx > 31) throw new Exception(field + " out of range 0..31"); return idx; }
            if (v is int iiv) { if (iiv < 0 || iiv > 31) throw new Exception(field + " out of range 0..31"); return iiv; }
            if (v is double d) { int idx = (int)d; if (idx < 0 || idx > 31) throw new Exception(field + " out of range 0..31"); return idx; }
            string s = Convert.ToString(v, Inv).Trim();
            if (int.TryParse(s, NumberStyles.Integer, Inv, out int li) && li >= 0 && li <= 31) return li;
            int found = LayerMask.NameToLayer(s);
            if (found < 0) throw new Exception(field + ": unknown layer '" + s + "'");
            return found;
        }

        static Type PhysicsType(bool is2D) =>
            is2D ? Type.GetType("UnityEngine.Physics2D, UnityEngine.Physics2DModule")
                 : Type.GetType("UnityEngine.Physics, UnityEngine.PhysicsModule");

        static string SetCollision(Dictionary<string, object> d)
        {
            bool is2D = d.TryGetValue("is2D", out var dv) && (dv is bool b ? b : string.Equals(Convert.ToString(dv, Inv), "true", StringComparison.OrdinalIgnoreCase));
            var pt = PhysicsType(is2D) ?? throw new Exception((is2D ? "Physics2D" : "Physics") + " module is not enabled in this project");
            int a = ResolveLayerIndex(d.TryGetValue("layerA", out var av) ? av : null, "layerA");
            int bIdx = ResolveLayerIndex(d.TryGetValue("layerB", out var bv) ? bv : null, "layerB");
            bool ignore = d.TryGetValue("ignore", out var iv) && (iv is bool ib ? ib : string.Equals(Convert.ToString(iv, Inv), "true", StringComparison.OrdinalIgnoreCase));
            var setM = pt.GetMethod("IgnoreLayerCollision", BindingFlags.Public | BindingFlags.Static, null, new[] { typeof(int), typeof(int), typeof(bool) }, null)
                ?? throw new Exception("IgnoreLayerCollision method not found");
            setM.Invoke(null, new object[] { a, bIdx, ignore });
            string na = LayerMask.LayerToName(a); if (string.IsNullOrEmpty(na)) na = a.ToString(Inv);
            string nb = LayerMask.LayerToName(bIdx); if (string.IsNullOrEmpty(nb)) nb = bIdx.ToString(Inv);
            return $"{(is2D ? "Physics2D" : "Physics")}.IgnoreLayerCollision({na}, {nb}, {(ignore ? "true" : "false")})";
        }

        static Dictionary<string, object> ReadCollisionMatrix(bool is2D)
        {
            var pt = PhysicsType(is2D);
            if (pt == null) return new Dictionary<string, object> { ["available"] = false };
            var getM = pt.GetMethod("GetIgnoreLayerCollision", BindingFlags.Public | BindingFlags.Static, null, new[] { typeof(int), typeof(int) }, null);
            if (getM == null) return new Dictionary<string, object> { ["available"] = false };
            var active = new List<(int idx, string name)>();
            for (int i = 0; i < 32; i++)
            {
                string n = LayerMask.LayerToName(i);
                if (!string.IsNullOrEmpty(n)) active.Add((i, n));
            }
            var ignoredPairs = new List<object>();
            for (int i = 0; i < active.Count; i++)
                for (int j = i; j < active.Count; j++)
                    if ((bool)getM.Invoke(null, new object[] { active[i].idx, active[j].idx }))
                        ignoredPairs.Add(active[i].name + " <-> " + active[j].name);
            return new Dictionary<string, object> { ["available"] = true, ["ignoredPairs"] = ignoredPairs };
        }

        static string SetBuildScenes(List<object> list)
        {
            var scenes = new List<EditorBuildSettingsScene>();
            foreach (var item in list)
            {
                if (item is string sp && !string.IsNullOrWhiteSpace(sp))
                    scenes.Add(new EditorBuildSettingsScene(sp.Trim().Replace('\\', '/'), true));
                else if (item is Dictionary<string, object> sd && sd.TryGetValue("path", out var pv) && pv != null)
                {
                    bool en = !sd.TryGetValue("enabled", out var ev) || !(ev is bool eb) || eb;
                    scenes.Add(new EditorBuildSettingsScene(Convert.ToString(pv, Inv).Trim().Replace('\\', '/'), en));
                }
            }
            EditorBuildSettings.scenes = scenes.ToArray();
            return "buildScenes updated (" + scenes.Count + " scenes)";
        }

        static Dictionary<string, object> ReadRenderSettings() => new Dictionary<string, object>
        {
            ["ambientMode"] = RenderSettings.ambientMode.ToString(),
            ["ambientLight"] = ColorToList(RenderSettings.ambientLight),
            ["skybox"] = RenderSettings.skybox != null ? AssetDatabase.GetAssetPath(RenderSettings.skybox) : null,
            ["fog"] = RenderSettings.fog,
            ["fogMode"] = RenderSettings.fogMode.ToString(),
            ["fogColor"] = ColorToList(RenderSettings.fogColor),
            ["fogDensity"] = Math.Round((double)RenderSettings.fogDensity, 5),
            ["sun"] = RenderSettings.sun != null ? Target.PathOf(RenderSettings.sun.gameObject) : null,
        };

        static List<object> SetRenderSettings(Dictionary<string, object> d)
        {
            var outList = new List<object>();
            if (d.TryGetValue("fog", out var fv))
            {
                bool b = AsBool(fv);
                if (RenderSettings.fog != b) { RenderSettings.fog = b; outList.Add("RenderSettings.fog = " + RenderSettings.fog); }
            }
            if (d.TryGetValue("fogDensity", out var fdv))
            {
                float fd = Convert.ToSingle(fdv, Inv);
                if (!Mathf.Approximately(RenderSettings.fogDensity, fd)) { RenderSettings.fogDensity = fd; outList.Add("RenderSettings.fogDensity = " + RenderSettings.fogDensity); }
            }
            if (d.TryGetValue("fogMode", out var fmv) && Enum.TryParse<FogMode>(Convert.ToString(fmv, Inv), true, out var fm))
            {
                if (RenderSettings.fogMode != fm) { RenderSettings.fogMode = fm; outList.Add("RenderSettings.fogMode = " + fm); }
            }
            if (d.TryGetValue("fogColor", out var fcv))
            {
                var col = ParseColor(fcv);
                if (RenderSettings.fogColor != col) { RenderSettings.fogColor = col; outList.Add("RenderSettings.fogColor updated"); }
            }
            if (d.TryGetValue("ambientMode", out var amv) && Enum.TryParse<AmbientMode>(Convert.ToString(amv, Inv), true, out var am))
            {
                if (RenderSettings.ambientMode != am) { RenderSettings.ambientMode = am; outList.Add("RenderSettings.ambientMode = " + am); }
            }
            if (d.TryGetValue("ambientLight", out var alv))
            {
                var col = ParseColor(alv);
                if (RenderSettings.ambientLight != col) { RenderSettings.ambientLight = col; outList.Add("RenderSettings.ambientLight updated"); }
            }
            if (d.TryGetValue("skybox", out var skv))
            {
                string sp = skv == null ? "" : Convert.ToString(skv, Inv).Trim();
                Material mat = string.IsNullOrEmpty(sp) ? null : AssetDatabase.LoadAssetAtPath<Material>(sp) ?? throw new Exception("skybox Material not found: " + sp);
                if (RenderSettings.skybox != mat)
                {
                    RenderSettings.skybox = mat;
                    outList.Add("RenderSettings.skybox = " + (string.IsNullOrEmpty(sp) ? "null" : sp));
                }
            }
            if (outList.Count > 0 && !EditorApplication.isPlaying)
                UnityEditor.SceneManagement.EditorSceneManager.MarkSceneDirty(UnityEngine.SceneManagement.SceneManager.GetActiveScene());
            return outList;
        }

        static Dictionary<string, object> ReadQualitySettings()
        {
            int cur = QualitySettings.GetQualityLevel();
            var rp = QualitySettings.renderPipeline;
            return new Dictionary<string, object>
            {
                ["currentLevel"] = cur,
                ["currentName"] = cur >= 0 && cur < QualitySettings.names.Length ? QualitySettings.names[cur] : "",
                ["names"] = QualitySettings.names.Cast<object>().ToList(),
                ["vSyncCount"] = QualitySettings.vSyncCount,
                ["antiAliasing"] = QualitySettings.antiAliasing,
                ["shadowDistance"] = Math.Round((double)QualitySettings.shadowDistance, 2),
                ["renderPipeline"] = rp != null ? AssetDatabase.GetAssetPath(rp) : null,
            };
        }

        static List<object> SetQualitySettings(Dictionary<string, object> d)
        {
            var outList = new List<object>();
            if (d.TryGetValue("level", out var lv) && lv != null)
            {
                int idx;
                if (lv is string ls)
                {
                    idx = Array.FindIndex(QualitySettings.names, n => string.Equals(n, ls, StringComparison.OrdinalIgnoreCase));
                    if (idx < 0 && int.TryParse(ls.Trim(), NumberStyles.Integer, Inv, out int parsed)) idx = parsed;
                }
                else idx = Convert.ToInt32(lv, Inv);
                if (idx < 0 || idx >= QualitySettings.names.Length) throw new Exception("invalid quality level: " + lv);
                QualitySettings.SetQualityLevel(idx, true);
                outList.Add("QualitySettings.level = " + idx + " (" + QualitySettings.names[idx] + ")");
            }
            if (d.TryGetValue("vSyncCount", out var vsv)) { QualitySettings.vSyncCount = Convert.ToInt32(vsv, Inv); outList.Add("QualitySettings.vSyncCount = " + QualitySettings.vSyncCount); }
            if (d.TryGetValue("antiAliasing", out var aav)) { QualitySettings.antiAliasing = Convert.ToInt32(aav, Inv); outList.Add("QualitySettings.antiAliasing = " + QualitySettings.antiAliasing); }
            if (d.TryGetValue("shadowDistance", out var sdv)) { QualitySettings.shadowDistance = Convert.ToSingle(sdv, Inv); outList.Add("QualitySettings.shadowDistance = " + QualitySettings.shadowDistance); }
            return outList;
        }

        static Dictionary<string, object> ReadGraphicsSettings()
        {
            var defRp = GraphicsSettings.defaultRenderPipeline;
            var curRp = GraphicsSettings.currentRenderPipeline;
            return new Dictionary<string, object>
            {
                ["defaultRenderPipeline"] = defRp != null ? AssetDatabase.GetAssetPath(defRp) : null,
                ["defaultRenderPipelineType"] = defRp != null ? defRp.GetType().Name : "BuiltIn",
                ["currentRenderPipeline"] = curRp != null ? AssetDatabase.GetAssetPath(curRp) : null,
                ["currentRenderPipelineType"] = curRp != null ? curRp.GetType().Name : "BuiltIn",
                ["colorSpace"] = PlayerSettings.colorSpace.ToString(),
            };
        }

        static List<object> SetGraphicsSettings(Dictionary<string, object> d)
        {
            var outList = new List<object>();
            if (d.TryGetValue("defaultRenderPipeline", out var rpv))
            {
                string sp = rpv == null ? "" : Convert.ToString(rpv, Inv).Trim();
                GraphicsSettings.defaultRenderPipeline = string.IsNullOrEmpty(sp)
                    ? null
                    : AssetDatabase.LoadAssetAtPath<RenderPipelineAsset>(sp) ?? throw new Exception("RenderPipelineAsset not found: " + sp);
                outList.Add("GraphicsSettings.defaultRenderPipeline = " + (string.IsNullOrEmpty(sp) ? "null" : sp));
            }
            return outList;
        }

        static Dictionary<string, object> ReadTimeSettings() => new Dictionary<string, object>
        {
            ["fixedDeltaTime"] = Math.Round((double)Time.fixedDeltaTime, 6),
            ["maximumDeltaTime"] = Math.Round((double)Time.maximumDeltaTime, 6),
            ["timeScale"] = Math.Round((double)Time.timeScale, 4),
        };

        static List<object> SetTimeSettings(Dictionary<string, object> d)
        {
            var outList = new List<object>();
            if (d.TryGetValue("fixedDeltaTime", out var fdt)) { Time.fixedDeltaTime = Math.Max(0.0001f, Convert.ToSingle(fdt, Inv)); outList.Add("Time.fixedDeltaTime = " + Time.fixedDeltaTime); }
            if (d.TryGetValue("maximumDeltaTime", out var mdt)) { Time.maximumDeltaTime = Math.Max(0.001f, Convert.ToSingle(mdt, Inv)); outList.Add("Time.maximumDeltaTime = " + Time.maximumDeltaTime); }
            if (d.TryGetValue("timeScale", out var ts)) { Time.timeScale = Math.Max(0f, Convert.ToSingle(ts, Inv)); outList.Add("Time.timeScale = " + Time.timeScale); }
            return outList;
        }

        static NamedBuildTarget ActiveNamedTarget()
        {
            var grp = EditorUserBuildSettings.selectedBuildTargetGroup;
            if (grp == BuildTargetGroup.Unknown) grp = BuildPipeline.GetBuildTargetGroup(EditorUserBuildSettings.activeBuildTarget);
            return NamedBuildTarget.FromBuildTargetGroup(grp);
        }

        static Dictionary<string, object> ReadPlayerSettings()
        {
            var nbt = ActiveNamedTarget();
            string defines = "";
            try { defines = PlayerSettings.GetScriptingDefineSymbols(nbt); } catch (Exception ex) { LabDebug.Swallow("Settings.ReadPlayerSettings.defines", ex); }
            int inputHandler = -1;
            try
            {
                var ps = AssetDatabase.LoadAllAssetsAtPath("ProjectSettings/ProjectSettings.asset").FirstOrDefault();
                if (ps != null) using (var so = new SerializedObject(ps)) inputHandler = so.FindProperty("activeInputHandler")?.intValue ?? -1;
            }
            catch (Exception ex) { LabDebug.Swallow("Settings.ReadPlayerSettings.inputHandler", ex); }
            return new Dictionary<string, object>
            {
                ["productName"] = PlayerSettings.productName,
                ["companyName"] = PlayerSettings.companyName,
                ["bundleVersion"] = PlayerSettings.bundleVersion,
                ["colorSpace"] = PlayerSettings.colorSpace.ToString(),
                ["defaultScreenWidth"] = PlayerSettings.defaultScreenWidth,
                ["defaultScreenHeight"] = PlayerSettings.defaultScreenHeight,
                ["buildTarget"] = EditorUserBuildSettings.activeBuildTarget.ToString(),
                ["scriptingDefineSymbols"] = defines,
                ["activeInputHandler"] = inputHandler == 0 ? "Legacy" : inputHandler == 1 ? "InputSystem" : inputHandler == 2 ? "Both" : inputHandler.ToString(Inv),
            };
        }

        static List<object> SetPlayerSettings(Dictionary<string, object> d)
        {
            var outList = new List<object>();
            var nbt = ActiveNamedTarget();
            if (d.TryGetValue("productName", out var pn) && pn != null) { PlayerSettings.productName = Convert.ToString(pn, Inv); outList.Add("PlayerSettings.productName = " + PlayerSettings.productName); }
            if (d.TryGetValue("companyName", out var cn) && cn != null) { PlayerSettings.companyName = Convert.ToString(cn, Inv); outList.Add("PlayerSettings.companyName = " + PlayerSettings.companyName); }
            if (d.TryGetValue("bundleVersion", out var bv) && bv != null) { PlayerSettings.bundleVersion = Convert.ToString(bv, Inv); outList.Add("PlayerSettings.bundleVersion = " + PlayerSettings.bundleVersion); }
            if (d.TryGetValue("scriptingDefineSymbols", out var sds) && sds != null)
            {
                string val = Convert.ToString(sds, Inv);
                PlayerSettings.SetScriptingDefineSymbols(nbt, val);
                outList.Add("PlayerSettings.scriptingDefineSymbols = " + val);
            }
            if (d.TryGetValue("addDefine", out var ad) && ad != null)
            {
                string sym = Convert.ToString(ad, Inv).Trim();
                var cur = PlayerSettings.GetScriptingDefineSymbols(nbt).Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries).Select(x => x.Trim()).ToList();
                if (!cur.Contains(sym)) { cur.Add(sym); PlayerSettings.SetScriptingDefineSymbols(nbt, string.Join(";", cur)); }
                outList.Add("added scripting define: " + sym);
            }
            if (d.TryGetValue("removeDefine", out var rd) && rd != null)
            {
                string sym = Convert.ToString(rd, Inv).Trim();
                var cur = PlayerSettings.GetScriptingDefineSymbols(nbt).Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries).Select(x => x.Trim()).Where(x => x != sym).ToList();
                PlayerSettings.SetScriptingDefineSymbols(nbt, string.Join(";", cur));
                outList.Add("removed scripting define: " + sym);
            }
            return outList;
        }

        static List<object> ColorToList(Color c) => new List<object> { Math.Round((double)c.r, 3), Math.Round((double)c.g, 3), Math.Round((double)c.b, 3), Math.Round((double)c.a, 3) };
        static bool AsBool(object v) => v is bool b ? b : v is long lv ? lv != 0 : v is int iv ? iv != 0 : v is double d ? d != 0 : string.Equals(Convert.ToString(v, Inv), "true", StringComparison.OrdinalIgnoreCase);
        static Color ParseColor(object v)
        {
            if (v is string s && ColorUtility.TryParseHtmlString(s, out var hc)) return hc;
            if (v is List<object> l && l.Count >= 3) return new Color(Convert.ToSingle(l[0], Inv), Convert.ToSingle(l[1], Inv), Convert.ToSingle(l[2], Inv), l.Count >= 4 ? Convert.ToSingle(l[3], Inv) : 1f);
            throw new Exception("color needs [r,g,b(,a)] or \"#RRGGBB(AA)\"");
        }
    }
}
