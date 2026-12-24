// get / set / tree trên ASSET ngoài scene (ScriptableObject, material, ảnh, .asset của game...) qua tham số asset:
//   asset: "Assets/Data/Shop.asset" (asset chính) | "Assets/ui/a.png:tên" (asset phụ, ví dụ Sprite trong ảnh) | thư mục (chỉ tree)
//   get  { asset, props?, maxLines? }   thuộc tính đã serialize như Inspector. Material: shader + các thuộc tính của shader (_Color, _MainTex...)
//   set  { asset, values, save? }       như set của scene; Material nhận thẳng tên thuộc tính shader và "shader": "Tên/Shader"
//   tree { asset, find? }               ảnh / .asset: asset chính + asset phụ; thư mục: asset trong đó (find: "t:Material" tìm cả thư mục con)
// Prefab / scene vẫn dùng prefab / scene + path (như trước). Sửa asset: EditorUtility.SetDirty + AssetDatabase.SaveAssetIfDirty.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using UnityEditor;
using UnityEditor.Animations;
using UnityEngine;
using UnityEngine.Rendering;

namespace UnityLab
{
    internal static partial class Inspector
    {
        internal static bool IsAsset(Dictionary<string, object> a) => Str(a, "asset") != "";

        internal static UnityEngine.Object LoadAsset(string spec)
        {
            string path = (spec ?? "").Trim().Replace('\\', '/'), sub = null;
            if (!path.StartsWith("Assets/") && !path.StartsWith("Packages/")) throw new Exception("asset needs a path \"Assets/...\" (sub-asset: \"Assets/...:name\")");
            int colon = path.IndexOf(':');
            if (colon > 0) { sub = path.Substring(colon + 1); path = path.Substring(0, colon); }
            var main = AssetDatabase.LoadMainAssetAtPath(path) ?? throw new Exception("no asset at " + path);
            if (sub == null)
            {
                if (main is GameObject) throw new Exception(path + " is a prefab: use prefab + path (like a scene)");
                if (main is SceneAsset) throw new Exception(path + " is a scene: use scene + path");
                return main;
            }
            var all = AssetDatabase.LoadAllAssetsAtPath(path).Where(o => o != null).ToList();
            var hits = all.Where(o => o.name == sub).ToList();
            if (hits.Count == 0) throw new Exception(path + " has no sub-asset '" + sub + "' (available: " + string.Join(", ", all.Select(o => o.name + " [" + o.GetType().Name + "]").Distinct().Take(30)) + ")");
            // ảnh một sprite: Texture2D và Sprite cùng tên; có ":" thì lấy asset phụ
            return hits.FirstOrDefault(o => !AssetDatabase.IsMainAsset(o)) ?? hits[0];
        }

        static Dictionary<string, object> AssetGet(Dictionary<string, object> a)
        {
            string spec = Str(a, "asset");
            bool wantImport = a.TryGetValue("import", out var iv) && (iv is bool ib ? ib : string.Equals(Convert.ToString(iv, Inv), "true", StringComparison.OrdinalIgnoreCase));
            if (wantImport) return AssetImportGet(spec, a);
            var obj = LoadAsset(spec);
            var props = new HashSet<string>((Arr(a, "props") ?? new List<object>()).Select(x => x?.ToString() ?? "").Where(x => x != "")
                .SelectMany(x => new[] { x, Unpretty(x) }.Concat(Aliases(x))));
            int maxLines = Int(a, "maxLines", 600), lines = 0;
            int arrayOffset = Math.Max(0, Int(a, "arrayOffset", 0));
            int arrayLimit = Math.Max(1, Math.Min(200, Int(a, "arrayLimit", MaxArrayItems)));
            bool cut = false;
            var sb = new StringBuilder();
            sb.Append("# ").Append(spec).Append("  [").Append(obj.GetType().Name).Append("]\n");
            if (obj is Material mat)
            {
                string shName = mat.shader != null ? mat.shader.name : "null";
                bool shErr = mat.shader == null || shName == "Hidden/InternalErrorShader";
                sb.Append("  shader = ").Append(Quote(shName)).Append(shErr ? "  (ERROR/PINK SHADER)" : "").Append('\n');
                var sh = mat.shader;
                for (int i = 0; sh != null && i < sh.GetPropertyCount(); i++)
                {
                    string n = sh.GetPropertyName(i);
                    if (props.Count > 0 && !props.Contains(n)) continue;
                    sb.Append("  ").Append(n).Append(" = ").Append(MatValue(mat, n, sh.GetPropertyType(i))).Append("  (").Append(sh.GetPropertyType(i)).Append(")\n");
                }
                if (props.Count == 0 || props.Contains("renderQueue"))
                    sb.Append("  renderQueue = ").Append(mat.renderQueue).Append('\n');
                if (props.Count == 0 || props.Contains("enableInstancing"))
                    sb.Append("  enableInstancing = ").Append(mat.enableInstancing ? "true" : "false").Append('\n');
                if (props.Count == 0 || props.Contains("keywords"))
                    sb.Append("  keywords = ").Append(PsAssistant.UI.Editor.Json.Write(mat.shaderKeywords.Cast<object>().ToList())).Append('\n');
                return new Dictionary<string, object> { ["ok"] = true, ["asset"] = spec, ["type"] = obj.GetType().Name, ["text"] = sb.ToString() };
            }
            if (obj is AnimatorController ac)
                return AnimatorControllerGet(spec, ac, sb);
            if (obj is AnimationClip clip)
                return AnimationClipGet(spec, clip, sb);
            if (props.Count == 0)
            {
                if (obj is Texture2D tex) return Texture2DGet(spec, tex, sb);
                if (obj is Mesh mesh) return MeshGet(spec, mesh, sb);
                if (obj is AudioClip aud) return AudioClipGet(spec, aud, sb);
            }
            using (var so = new SerializedObject(obj))
            {
                var it = so.GetIterator();
                if (it.NextVisible(true))
                {
                    do
                    {
                        if (SkipProps.Contains(it.name)) continue;
                        if (props.Count > 0 && !PropMatchesFilter(it.propertyPath, props)) continue;
                        Dump(it.Copy(), sb, ref lines, maxLines, ref cut, 0, props, arrayOffset, arrayLimit);
                    } while (!cut && it.NextVisible(false));
                }
            }
            if (cut) sb.Append("… stopped at maxLines (pick props)\n");
            return new Dictionary<string, object> { ["ok"] = true, ["asset"] = spec, ["type"] = obj.GetType().Name, ["truncated"] = cut, ["text"] = sb.ToString() };
        }

        static Dictionary<string, object> AssetImportGet(string spec, Dictionary<string, object> a)
        {
            string path = (spec ?? "").Trim().Replace('\\', '/');
            int colon = path.IndexOf(':');
            if (colon > 0) path = path.Substring(0, colon);
            var imp = AssetImporter.GetAtPath(path) ?? throw new Exception("no AssetImporter at " + path);
            var sb = new StringBuilder();
            sb.Append("# ").Append(path).Append("  [").Append(imp.GetType().Name).Append("]\n");
            var settings = new Dictionary<string, object>();
            void Put(string k, object v)
            {
                settings[k] = v;
                sb.Append("  ").Append(k).Append(" = ").Append(v is string s ? Quote(s) : v is bool b ? (b ? "true" : "false") : PsAssistant.UI.Editor.Json.Write(v)).Append('\n');
            }
            if (imp is TextureImporter ti)
            {
                Put("textureType", ti.textureType.ToString());
                Put("spriteImportMode", ti.spriteImportMode.ToString());
                Put("mipmapEnabled", ti.mipmapEnabled);
                Put("maxTextureSize", ti.maxTextureSize);
                Put("filterMode", ti.filterMode.ToString());
                Put("wrapMode", ti.wrapMode.ToString());
                Put("textureCompression", ti.textureCompression.ToString());
                Put("spritePixelsPerUnit", (double)ti.spritePixelsPerUnit);
                Put("spriteBorder", new List<object> { (double)ti.spriteBorder.x, (double)ti.spriteBorder.y, (double)ti.spriteBorder.z, (double)ti.spriteBorder.w });
                Put("alphaIsTransparency", ti.alphaIsTransparency);
                Put("isReadable", ti.isReadable);
                Put("sRGBTexture", ti.sRGBTexture);
                Put("npotScale", ti.npotScale.ToString());
                Put("anisoLevel", ti.anisoLevel);
                var sprites = AssetDatabase.LoadAllAssetsAtPath(path).OfType<Sprite>().ToList();
                if (sprites.Count > 0) Put("spriteCount", sprites.Count);
            }
            else if (imp is ModelImporter mi)
            {
                Put("globalScale", (double)mi.globalScale);
                Put("importBlendShapes", mi.importBlendShapes);
                Put("importCameras", mi.importCameras);
                Put("importLights", mi.importLights);
                Put("isReadable", mi.isReadable);
                Put("meshCompression", mi.meshCompression.ToString());
                Put("animationType", mi.animationType.ToString());
                Put("generateSecondaryUV", mi.generateSecondaryUV);
                Put("materialImportMode", mi.materialImportMode.ToString());
            }
            else if (imp is AudioImporter ai)
            {
                var ss = ai.defaultSampleSettings;
                Put("forceToMono", ai.forceToMono);
                Put("loadInBackground", ai.loadInBackground);
                Put("ambisonic", ai.ambisonic);
                Put("loadType", ss.loadType.ToString());
                Put("compressionFormat", ss.compressionFormat.ToString());
                Put("quality", Math.Round((double)ss.quality, 4));
                Put("sampleRateSetting", ss.sampleRateSetting.ToString());
            }
            else
            {
                int lines = 0; bool cut = false;
                using (var so = new SerializedObject(imp))
                {
                    var it = so.GetIterator();
                    if (it.NextVisible(true))
                        do { if (!SkipProps.Contains(it.name)) Dump(it.Copy(), sb, ref lines, 300, ref cut, 0, new HashSet<string>()); } while (!cut && it.NextVisible(false));
                }
            }
            return new Dictionary<string, object> { ["ok"] = true, ["asset"] = path, ["importer"] = imp.GetType().Name, ["settings"] = settings, ["text"] = sb.ToString() };
        }

        static Dictionary<string, object> AnimatorControllerGet(string spec, AnimatorController ac, StringBuilder sb)
        {
            var paramList = new List<object>();
            sb.Append("  parameters (").Append(ac.parameters.Length).Append("):\n");
            foreach (var p in ac.parameters)
            {
                object def = p.type == AnimatorControllerParameterType.Bool ? (object)p.defaultBool
                    : p.type == AnimatorControllerParameterType.Int ? p.defaultInt
                    : p.type == AnimatorControllerParameterType.Float ? (double)p.defaultFloat
                    : null;
                paramList.Add(new Dictionary<string, object> { ["name"] = p.name, ["type"] = p.type.ToString(), ["default"] = def });
                sb.Append("    ").Append(p.name).Append(" : ").Append(p.type).Append(def != null ? " = " + def : "").Append('\n');
            }
            var layerList = new List<object>();
            for (int li = 0; li < ac.layers.Length; li++)
            {
                var layer = ac.layers[li];
                var sm = layer.stateMachine;
                var defName = sm?.defaultState != null ? sm.defaultState.name : "";
                sb.Append("  layer[").Append(li).Append("] ").Append(Quote(layer.name))
                  .Append(" (weight=").Append(Fl(layer.defaultWeight)).Append(", default=").Append(Quote(defName)).Append("):\n");
                var statesOut = new List<object>();
                if (sm != null)
                {
                    foreach (var cs in sm.states)
                    {
                        var st = cs.state;
                        string motion = st.motion == null ? "null"
                            : !string.IsNullOrEmpty(AssetDatabase.GetAssetPath(st.motion)) ? AssetDatabase.GetAssetPath(st.motion)
                            : st.motion.name;
                        var transOut = new List<object>();
                        foreach (var tr in st.transitions)
                        {
                            string dest = tr.isExit ? "<Exit>" : (tr.destinationState != null ? tr.destinationState.name : (tr.destinationStateMachine != null ? tr.destinationStateMachine.name : "?"));
                            var conds = tr.conditions.Select(cd => (object)new Dictionary<string, object>
                            {
                                ["param"] = cd.parameter, ["mode"] = cd.mode.ToString(), ["threshold"] = Math.Round((double)cd.threshold, 4),
                            }).ToList();
                            transOut.Add(new Dictionary<string, object>
                            {
                                ["to"] = dest, ["hasExitTime"] = tr.hasExitTime, ["exitTime"] = Math.Round((double)tr.exitTime, 3),
                                ["duration"] = Math.Round((double)tr.duration, 3), ["conditions"] = conds,
                            });
                        }
                        var sDict = new Dictionary<string, object>
                        {
                            ["name"] = st.name, ["motion"] = motion, ["speed"] = Math.Round((double)st.speed, 3),
                            ["tag"] = st.tag ?? "", ["isDefault"] = st == sm.defaultState, ["transitions"] = transOut,
                        };
                        if (st.motion is BlendTree bt)
                        {
                            sDict["blendTree"] = new Dictionary<string, object>
                            {
                                ["blendType"] = bt.blendType.ToString(),
                                ["blendParameter"] = bt.blendParameter,
                                ["blendParameterY"] = bt.blendParameterY,
                                ["children"] = bt.children.Select(ch => (object)new Dictionary<string, object>
                                {
                                    ["motion"] = ch.motion != null ? ch.motion.name : "null",
                                    ["threshold"] = Math.Round((double)ch.threshold, 3),
                                }).ToList(),
                            };
                        }
                        statesOut.Add(sDict);
                        sb.Append("    state ").Append(st.name).Append(st == sm.defaultState ? " [default]" : "")
                          .Append(" -> ").Append(motion).Append(Math.Abs(st.speed - 1f) > 0.001f ? $" (speed {Fl(st.speed)})" : "").Append('\n');
                        foreach (Dictionary<string, object> trd in transOut)
                        {
                            var cl = (List<object>)trd["conditions"];
                            string csTxt = cl.Count == 0 ? "(unconditional)" : string.Join(" && ", cl.Cast<Dictionary<string, object>>().Select(cd => $"{cd["param"]} {cd["mode"]} {cd["threshold"]}"));
                            sb.Append("      => ").Append(trd["to"]).Append(" [exitTime=").Append((bool)trd["hasExitTime"] ? trd["exitTime"] : "false")
                              .Append(", dur=").Append(trd["duration"]).Append("] if ").Append(csTxt).Append('\n');
                        }
                    }
                    if (sm.anyStateTransitions.Length > 0)
                    {
                        sb.Append("    AnyState transitions:\n");
                        foreach (var tr in sm.anyStateTransitions)
                        {
                            string dest = tr.destinationState != null ? tr.destinationState.name : "?";
                            string csTxt = tr.conditions.Length == 0 ? "(unconditional)" : string.Join(" && ", tr.conditions.Select(cd => $"{cd.parameter} {cd.mode} {Fl(cd.threshold)}"));
                            sb.Append("      AnyState => ").Append(dest).Append(" if ").Append(csTxt).Append('\n');
                        }
                    }
                }
                layerList.Add(new Dictionary<string, object>
                {
                    ["index"] = li, ["name"] = layer.name, ["weight"] = Math.Round((double)layer.defaultWeight, 3),
                    ["defaultState"] = defName, ["states"] = statesOut,
                });
            }
            return new Dictionary<string, object>
            {
                ["ok"] = true, ["asset"] = spec, ["type"] = "AnimatorController",
                ["parameters"] = paramList, ["layers"] = layerList, ["text"] = sb.ToString(),
            };
        }

        static Dictionary<string, object> AnimationClipGet(string spec, AnimationClip clip, StringBuilder sb)
        {
            var settings = AnimationUtility.GetAnimationClipSettings(clip);
            sb.Append("  length = ").Append(Fl(clip.length)).Append("s\n");
            sb.Append("  frameRate = ").Append(Fl(clip.frameRate)).Append('\n');
            sb.Append("  isLooping = ").Append(settings.loopTime ? "true" : "false").Append('\n');
            sb.Append("  wrapMode = ").Append(clip.wrapMode).Append('\n');
            var floatBindings = AnimationUtility.GetCurveBindings(clip);
            var curvesOut = new List<object>();
            sb.Append("  curves (").Append(floatBindings.Length).Append("):\n");
            foreach (var b in floatBindings.Take(60))
            {
                var curve = AnimationUtility.GetEditorCurve(clip, b);
                int keys = curve != null ? curve.length : 0;
                string range = keys > 0 ? $" [{Fl(curve[0].time)}s:{Fl(curve[0].value)} -> {Fl(curve[keys - 1].time)}s:{Fl(curve[keys - 1].value)}]" : "";
                sb.Append("    ").Append(string.IsNullOrEmpty(b.path) ? "<root>" : b.path).Append(" [").Append(b.type?.Name ?? "?").Append("].").Append(b.propertyName)
                  .Append(" (").Append(keys).Append(" keys)").Append(range).Append('\n');
                curvesOut.Add(new Dictionary<string, object> { ["path"] = b.path, ["type"] = b.type?.Name ?? "", ["property"] = b.propertyName, ["keys"] = keys });
            }
            var objBindings = AnimationUtility.GetObjectReferenceCurveBindings(clip);
            if (objBindings.Length > 0)
            {
                sb.Append("  objectCurves (").Append(objBindings.Length).Append("):\n");
                foreach (var b in objBindings.Take(30))
                {
                    var kfs = AnimationUtility.GetObjectReferenceCurve(clip, b);
                    sb.Append("    ").Append(string.IsNullOrEmpty(b.path) ? "<root>" : b.path).Append(" [").Append(b.type?.Name ?? "?").Append("].").Append(b.propertyName)
                      .Append(" (").Append(kfs?.Length ?? 0).Append(" frames)\n");
                }
            }
            var evs = AnimationUtility.GetAnimationEvents(clip);
            var evsOut = new List<object>();
            sb.Append("  events (").Append(evs.Length).Append("):\n");
            foreach (var ev in evs)
            {
                evsOut.Add(new Dictionary<string, object>
                {
                    ["time"] = Math.Round((double)ev.time, 4), ["function"] = ev.functionName,
                    ["string"] = ev.stringParameter, ["int"] = ev.intParameter, ["float"] = Math.Round((double)ev.floatParameter, 4),
                });
                sb.Append("    @").Append(Fl(ev.time)).Append("s ").Append(ev.functionName)
                  .Append(!string.IsNullOrEmpty(ev.stringParameter) ? $"(\"{ev.stringParameter}\")" : ev.intParameter != 0 ? $"({ev.intParameter})" : Math.Abs(ev.floatParameter) > 1e-5f ? $"({Fl(ev.floatParameter)})" : "()").Append('\n');
            }
            return new Dictionary<string, object>
            {
                ["ok"] = true, ["asset"] = spec, ["type"] = "AnimationClip",
                ["length"] = Math.Round((double)clip.length, 4), ["frameRate"] = Math.Round((double)clip.frameRate, 2),
                ["isLooping"] = settings.loopTime, ["curves"] = curvesOut, ["events"] = evsOut, ["text"] = sb.ToString(),
            };
        }

        static Dictionary<string, object> Texture2DGet(string spec, Texture2D tex, StringBuilder sb)
        {
            long memKb = UnityEngine.Profiling.Profiler.GetRuntimeMemorySizeLong(tex) / 1024;
            string assetPath = AssetDatabase.GetAssetPath(tex);
            var sprites = !string.IsNullOrEmpty(assetPath) ? AssetDatabase.LoadAllAssetsAtPath(assetPath).OfType<Sprite>().ToList() : new List<Sprite>();
            sb.Append("  dimensions = ").Append(tex.width).Append('x').Append(tex.height).Append('\n');
            sb.Append("  format = ").Append(tex.format).Append('\n');
            sb.Append("  mipmapCount = ").Append(tex.mipmapCount).Append('\n');
            sb.Append("  isReadable = ").Append(tex.isReadable ? "true" : "false").Append('\n');
            sb.Append("  filterMode = ").Append(tex.filterMode).Append('\n');
            sb.Append("  wrapMode = ").Append(tex.wrapMode).Append('\n');
            sb.Append("  anisoLevel = ").Append(tex.anisoLevel).Append('\n');
            sb.Append("  memoryKB = ").Append(memKb).Append('\n');
            if (sprites.Count > 0)
                sb.Append("  sprites (").Append(sprites.Count).Append(") = ").Append(string.Join(", ", sprites.Take(16).Select(s => $"{s.name} ({Math.Round(s.rect.width)}x{Math.Round(s.rect.height)})"))).Append('\n');
            return new Dictionary<string, object>
            {
                ["ok"] = true, ["asset"] = spec, ["type"] = "Texture2D",
                ["w"] = tex.width, ["h"] = tex.height, ["format"] = tex.format.ToString(),
                ["mipmapCount"] = tex.mipmapCount, ["memoryKB"] = memKb, ["spriteCount"] = sprites.Count, ["text"] = sb.ToString(),
            };
        }

        static Dictionary<string, object> MeshGet(string spec, Mesh mesh, StringBuilder sb)
        {
            int tris = 0;
            var subTris = new List<object>();
            for (int i = 0; i < mesh.subMeshCount; i++)
            {
                int t = (int)(mesh.GetIndexCount(i) / 3);
                tris += t;
                subTris.Add(t);
            }
            sb.Append("  vertexCount = ").Append(mesh.vertexCount).Append('\n');
            sb.Append("  triangles = ").Append(tris).Append(" (subMeshes: ").Append(mesh.subMeshCount).Append(")\n");
            sb.Append("  isReadable = ").Append(mesh.isReadable ? "true" : "false").Append('\n');
            sb.Append("  bounds = center[").Append(Fl(mesh.bounds.center.x)).Append(',').Append(Fl(mesh.bounds.center.y)).Append(',').Append(Fl(mesh.bounds.center.z))
              .Append("] size[").Append(Fl(mesh.bounds.size.x)).Append(',').Append(Fl(mesh.bounds.size.y)).Append(',').Append(Fl(mesh.bounds.size.z)).Append("]\n");
            var chans = new List<string>();
            if (mesh.HasVertexAttribute(VertexAttribute.Normal)) chans.Add("Normals");
            if (mesh.HasVertexAttribute(VertexAttribute.Tangent)) chans.Add("Tangents");
            if (mesh.HasVertexAttribute(VertexAttribute.Color)) chans.Add("Colors");
            for (int u = 0; u < 4; u++) if (mesh.HasVertexAttribute(VertexAttribute.TexCoord0 + u)) chans.Add("UV" + u);
            sb.Append("  attributes = [").Append(string.Join(", ", chans)).Append("]\n");
            if (mesh.blendShapeCount > 0)
            {
                var bs = Enumerable.Range(0, Math.Min(mesh.blendShapeCount, 20)).Select(i => mesh.GetBlendShapeName(i));
                sb.Append("  blendShapes (").Append(mesh.blendShapeCount).Append(") = ").Append(string.Join(", ", bs)).Append('\n');
            }
            return new Dictionary<string, object>
            {
                ["ok"] = true, ["asset"] = spec, ["type"] = "Mesh",
                ["vertexCount"] = mesh.vertexCount, ["triangles"] = tris, ["subMeshCount"] = mesh.subMeshCount,
                ["subMeshTriangles"] = subTris, ["blendShapeCount"] = mesh.blendShapeCount, ["text"] = sb.ToString(),
            };
        }

        static Dictionary<string, object> AudioClipGet(string spec, AudioClip aud, StringBuilder sb)
        {
            sb.Append("  length = ").Append(Fl(aud.length)).Append("s\n");
            sb.Append("  channels = ").Append(aud.channels).Append('\n');
            sb.Append("  frequency = ").Append(aud.frequency).Append(" Hz\n");
            sb.Append("  samples = ").Append(aud.samples).Append('\n');
            sb.Append("  loadType = ").Append(aud.loadType).Append('\n');
            sb.Append("  ambisonic = ").Append(aud.ambisonic ? "true" : "false").Append('\n');
            return new Dictionary<string, object>
            {
                ["ok"] = true, ["asset"] = spec, ["type"] = "AudioClip",
                ["length"] = Math.Round((double)aud.length, 4), ["channels"] = aud.channels,
                ["frequency"] = aud.frequency, ["loadType"] = aud.loadType.ToString(), ["text"] = sb.ToString(),
            };
        }

        static Dictionary<string, object> AssetSet(Dictionary<string, object> a, Dictionary<string, object> values, bool save, bool strict = false)
        {
            string spec = Str(a, "asset");
            var obj = LoadAsset(spec);
            bool wasDirty = EditorUtility.IsDirty(obj);
            string origName = obj.name;
            var preKeys = save ? RefCheck.SnapshotAssetKeys(obj) : null;
            SerializedObject snap = null;
            Material matBackup = null;
            try
            {
                if (strict && save)
                {
                    if (obj is Material)
                    {
                        try { matBackup = (Material)UnityEngine.Object.Instantiate(obj); matBackup.name = origName; matBackup.hideFlags = HideFlags.HideAndDontSave; }
                        catch (Exception ex) { LabDebug.Swallow("Assets.BackupMaterial", ex); }
                    }
                    else
                    {
                        snap = new SerializedObject(obj);
                    }
                }
                var changes = ApplyAssetValues(obj, values, false);
                RefCheck.PostCheckDiff diff = null;
                if (save)
                {
                    var preMap = new Dictionary<int, HashSet<string>> { [obj.GetInstanceID()] = preKeys };
                    diff = RefCheck.DiffAfterEdit(null, new[] { obj }, preMap, null, null, null, null);
                    if (strict && diff.NewBroken.Count > 0)
                    {
                        if (snap != null)
                        {
                            RefCheck.RestoreSerializedSnapshot(snap, obj, wasDirty);
                        }
                        else if (matBackup != null)
                        {
                            EditorUtility.CopySerialized(matBackup, obj);
                            obj.name = origName;
                            if (!wasDirty) EditorUtility.ClearDirty(obj);
                        }
                        var err = Commands.Err("strict check failed: " + diff.NewBroken.Count + " broken reference" + (diff.NewBroken.Count == 1 ? "" : "s") + " introduced by this set");
                        err["rolledBack"] = true;
                        err["broken"] = diff.NewBroken.Select(x => (object)x.ToDict(false)).ToList();
                        err["warnings"] = diff.ToWarningsDict("set");
                        return err;
                    }
                }
                EditorUtility.SetDirty(obj);
                if (save) AssetDatabase.SaveAssetIfDirty(obj);
                var res = new Dictionary<string, object> { ["ok"] = true, ["asset"] = spec, ["changes"] = changes, ["saved"] = save ? "saved " + AssetDatabase.GetAssetPath(obj) : "not written to disk (save: false)" };
                if (diff != null && diff.HasAnyWarning) res["warnings"] = diff.ToWarningsDict("set");
                return res;
            }
            finally
            {
                snap?.Dispose();
                if (matBackup != null) UnityEngine.Object.DestroyImmediate(matBackup);
            }
        }

        // Gán values vào asset (dùng chung cho set và edit). Kiểm / chuyển đổi hết rồi mới áp: một giá trị lỗi thì không sửa gì.
        internal static List<object> ApplyAssetValues(UnityEngine.Object obj, Dictionary<string, object> values, bool undo)
        {
            using (var so = new SerializedObject(obj))
            {
                var plan = new List<(string path, string before)>();
                var mat = obj as Material;
                var matSets = new List<(string name, Func<string> apply)>();
                Shader targetShader = mat != null ? mat.shader : null;
                // Áp shader trước tiên để các property của shader mới trong cùng 1 lệnh được kiểm tra đúng shader mới
                if (mat != null && values.TryGetValue("shader", out var shaderVal))
                {
                    string s = Convert.ToString(shaderVal, CultureInfo.InvariantCulture);
                    targetShader = Shader.Find(s) ?? AssetDatabase.LoadAssetAtPath<Shader>(s) ?? throw new Exception("shader not found: " + s);
                    var nextSh = targetShader;
                    matSets.Add(("shader", () => { string b = mat.shader != null ? mat.shader.name : "null"; mat.shader = nextSh; return Quote(b) + " -> " + Quote(nextSh.name); }));
                }
                foreach (var kv in values)
                {
                    if (mat != null && kv.Key == "shader") continue;
                    if (mat != null && TryMatSetter(mat, targetShader, kv.Key, kv.Value, out var setter))
                    {
                        matSets.Add((kv.Key, setter));
                        continue;
                    }
                    var prop = FindProp(so, kv.Key, true) ?? FindProp(so, kv.Key, false)
                        ?? throw new Exception("No property " + kv.Key + " in " + obj.GetType().Name + (mat != null ? " (shader " + (targetShader != null ? targetShader.name : "null") + " has no " + kv.Key + ")" : "") + " (see names with get)");
                    string before = FormatDeep(prop);
                    Assign(prop, kv.Value, null, kv.Key);
                    plan.Add((prop.propertyPath, before));
                }
                var changes = new List<object>();
                if (plan.Count > 0)
                {
                    if (undo) so.ApplyModifiedProperties(); else so.ApplyModifiedPropertiesWithoutUndo();
                    so.Update();
                    foreach (var (path, before) in plan) changes.Add(obj.GetType().Name + "." + Pretty(path) + ": " + before + " -> " + FormatDeep(so.FindProperty(path)));
                }
                if (matSets.Count > 0)
                {
                    if (undo) Undo.RecordObject(mat, "material");
                    foreach (var (name, apply) in matSets) changes.Add("Material." + name + ": " + apply());
                }
                return changes;
            }
        }

        // đọc / chuyển giá trị NGAY (lỗi thì ném trước khi sửa gì), trả hàm áp sau -> "cũ -> mới"
        static bool TryMatSetter(Material m, Shader sh, string name, object v, out Func<string> setter)
        {
            setter = null;
            if (name == "renderQueue")
            {
                int q = (int)Num(v, name);
                setter = () => { int b = m.renderQueue; m.renderQueue = q; return b.ToString(Inv) + " -> " + m.renderQueue.ToString(Inv); };
                return true;
            }
            if (name == "enableInstancing")
            {
                bool en = v is bool b ? b : v is long l ? l != 0 : v is int i ? i != 0 : v is double d ? d != 0 : v is string s && (string.Equals(s, "true", StringComparison.OrdinalIgnoreCase) || s == "1");
                setter = () => { bool old = m.enableInstancing; m.enableInstancing = en; return (old ? "true" : "false") + " -> " + (m.enableInstancing ? "true" : "false"); };
                return true;
            }
            if (name == "keywords")
            {
                var list = v as List<object> ?? throw new Exception("keywords needs a string array [\"_EMISSION\", ...]");
                var want = new HashSet<string>(list.Select(x => Convert.ToString(x, Inv)?.Trim() ?? "").Where(x => x != ""), StringComparer.Ordinal);
                setter = () =>
                {
                    string before = PsAssistant.UI.Editor.Json.Write(m.shaderKeywords.Cast<object>().ToList());
                    foreach (var cur in m.shaderKeywords) if (!want.Contains(cur)) m.DisableKeyword(cur);
                    foreach (var kw in want) m.EnableKeyword(kw);
                    return before + " -> " + PsAssistant.UI.Editor.Json.Write(m.shaderKeywords.Cast<object>().ToList());
                };
                return true;
            }
            if (sh != null && name.EndsWith("_ST", StringComparison.Ordinal))
            {
                string texProp = name.Substring(0, name.Length - 3);
                int tidx = sh.FindPropertyIndex(texProp);
                if (tidx >= 0 && sh.GetPropertyType(tidx) == ShaderPropertyType.Texture)
                {
                    var f = Floats(v, 4, name);
                    setter = () =>
                    {
                        var os = m.GetTextureScale(texProp);
                        var oo = m.GetTextureOffset(texProp);
                        string before = "[" + string.Join(", ", new[] { os.x, os.y, oo.x, oo.y }.Select(Fl)) + "]";
                        m.SetTextureScale(texProp, new Vector2(f[0], f[1]));
                        m.SetTextureOffset(texProp, new Vector2(f[2], f[3]));
                        var ns = m.GetTextureScale(texProp);
                        var no = m.GetTextureOffset(texProp);
                        return before + " -> [" + string.Join(", ", new[] { ns.x, ns.y, no.x, no.y }.Select(Fl)) + "]";
                    };
                    return true;
                }
            }
            int idx = sh != null ? sh.FindPropertyIndex(name) : -1;
            if (idx < 0) return false;
            var type = sh.GetPropertyType(idx);
            switch (type)
            {
                case ShaderPropertyType.Color:
                { var c = ColorOf(v, name); setter = () => { string b = MatValue(m, name, type); m.SetColor(name, c); return b + " -> " + MatValue(m, name, type); }; return true; }
                case ShaderPropertyType.Vector:
                { var f = FloatList(v, name).Select(x => (float)x).Concat(new float[4]).Take(4).ToArray(); setter = () => { string b = MatValue(m, name, type); m.SetVector(name, new Vector4(f[0], f[1], f[2], f[3])); return b + " -> " + MatValue(m, name, type); }; return true; }
                case ShaderPropertyType.Texture:
                {
                    Texture tex = null;
                    if (v == null) tex = null;
                    else if (v is string s)
                    {
                        if (s != "" && s != "null") tex = AssetDatabase.LoadAssetAtPath<Texture>(s) ?? throw new Exception(name + ": no texture at " + s);
                    }
                    else throw new Exception(name + ": texture expects an asset path string or null");
                    setter = () => { string b = MatValue(m, name, type); m.SetTexture(name, tex); return b + " -> " + MatValue(m, name, type); };
                    return true;
                }
                case ShaderPropertyType.Int:
                { int n = (int)Num(v, name); setter = () => { string b = MatValue(m, name, type); m.SetInteger(name, n); return b + " -> " + MatValue(m, name, type); }; return true; }
                default:
                { float x = (float)Num(v, name); setter = () => { string b = MatValue(m, name, type); m.SetFloat(name, x); return b + " -> " + MatValue(m, name, type); }; return true; }
            }
        }

        static string MatValue(Material m, string name, ShaderPropertyType type)
        {
            switch (type)
            {
                case ShaderPropertyType.Color: { var c = m.GetColor(name); return "[" + string.Join(", ", new[] { c.r, c.g, c.b, c.a }.Select(Fl)) + "]"; }
                case ShaderPropertyType.Vector: { var v = m.GetVector(name); return "[" + string.Join(", ", new[] { v.x, v.y, v.z, v.w }.Select(Fl)) + "]"; }
                case ShaderPropertyType.Texture: { var t = m.GetTexture(name); return t == null ? "null" : Quote(AssetDatabase.GetAssetPath(t) is string p && p != "" ? p : t.name); }
                case ShaderPropertyType.Int: return m.GetInteger(name).ToString(Inv);
                default: return Fl(m.GetFloat(name));
            }
        }

        static string Fl(float x) => x.ToString("0.###", Inv);

        static Dictionary<string, object> AssetTree(Dictionary<string, object> a)
        {
            string spec = Str(a, "asset").Replace('\\', '/').TrimEnd('/');
            string find = Str(a, "find");
            int max = Int(a, "maxNodes", 400);
            var sb = new StringBuilder();
            if (AssetDatabase.IsValidFolder(spec))
            {
                IEnumerable<string> paths;
                if (find != "")
                {
                    // find: cú pháp tìm của Project window ("t:Material", "Shop", "l:nhãn"), cả thư mục con
                    paths = AssetDatabase.FindAssets(find, new[] { spec }).Select(AssetDatabase.GUIDToAssetPath).Distinct();
                    sb.Append("# ").Append(spec).Append("  find: ").Append(find).Append('\n');
                }
                else
                {
                    var subs = AssetDatabase.GetSubFolders(spec);
                    IEnumerable<string> files;
                    if (Directory.Exists(spec))
                    {
                        files = Directory.EnumerateFiles(spec)
                            .Select(f => f.Replace('\\', '/'))
                            .Where(f => !f.EndsWith(".meta", StringComparison.OrdinalIgnoreCase) && !Path.GetFileName(f).StartsWith(".", StringComparison.Ordinal))
                            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase);
                    }
                    else
                    {
                        files = AssetDatabase.FindAssets("", new[] { spec }).Select(AssetDatabase.GUIDToAssetPath)
                            .Where(p =>
                            {
                                int sl = p.LastIndexOf('/');
                                return sl > 0 && string.Equals(p.Substring(0, sl), spec, StringComparison.OrdinalIgnoreCase) && !AssetDatabase.IsValidFolder(p);
                            }).Distinct();
                    }
                    paths = subs.Select(s => s + "/").Concat(files);
                    sb.Append("# ").Append(spec).Append('\n');
                }
                int n = 0;
                foreach (var p in paths)
                {
                    if (n++ >= max) { sb.Append("… more (maxNodes)\n"); break; }
                    if (p.EndsWith("/")) { sb.Append("  ").Append(p.Substring(spec.Length + 1)).Append('\n'); continue; }
                    var type = AssetDatabase.GetMainAssetTypeAtPath(p);
                    sb.Append("  ").Append(find != "" ? p : p.Substring(spec.Length + 1)).Append("  [").Append(type != null ? type.Name : "?").Append("]\n");
                }
                return new Dictionary<string, object> { ["ok"] = true, ["asset"] = spec, ["text"] = sb.ToString() };
            }
            var main = AssetDatabase.LoadMainAssetAtPath(spec) ?? throw new Exception("no asset or folder at " + spec);
            sb.Append("# ").Append(spec).Append("  [").Append(main.GetType().Name).Append("]\n");
            int k = 0;
            foreach (var o in AssetDatabase.LoadAllAssetsAtPath(spec).Where(o => o != null && o != main && (o.hideFlags & HideFlags.HideInHierarchy) == 0))
            {
                if (k++ >= max) { sb.Append("… more (maxNodes)\n"); break; }
                sb.Append("  ").Append(spec).Append(':').Append(o.name).Append("  [").Append(o.GetType().Name).Append("]\n");
            }
            return new Dictionary<string, object> { ["ok"] = true, ["asset"] = spec, ["text"] = sb.ToString() };
        }
    }
}
