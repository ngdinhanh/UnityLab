// Chụp ảnh đa năng (POST /shot): hỗ trợ cả Edit mode lẫn Play mode cho 3D, 2D, SceneView, Camera bất kỳ, Focus theo object và Prefab 3D/2D/UI.
//   POST /shot { mode?: "game"|"camera"|"sceneview"|"focus"|"prefab", path?, prefab?, scene?, camera?, angles?: ["iso"|"front"|"back"|"top"|"side"|"left"|"right"],
//                pos?: [x,y,z], lookAt?: [x,y,z], w?, h?, out?, bg?: [r,g,b,a] }
// Trả { ok, mode, shot, file, written: true, w, h, files?: [{ angle, file }] } (ghi PNG đồng bộ trước khi trả lời).
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;

namespace UnityLab
{
    internal static class UniversalShot
    {
        static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        public static Dictionary<string, object> Run(Dictionary<string, object> a)
        {
            string mode = Str(a, "mode", "").ToLowerInvariant();
            string prefabPath = Str(a, "prefab", "");
            string targetPath = Str(a, "path", "");
            string camName = Str(a, "camera", "");
            if (string.IsNullOrEmpty(mode))
            {
                if (!string.IsNullOrEmpty(prefabPath)) mode = "prefab";
                else if (!string.IsNullOrEmpty(targetPath)) mode = "focus";
                else if (!string.IsNullOrEmpty(camName)) mode = "camera";
                else if (EditorApplication.isPlaying) mode = "game";
                else mode = "sceneview";
            }

            int w = Int(a, "w", 0), h = Int(a, "h", 0);
            int maxDim = Int(a, "maxDim", 0);
            string fmt = Str(a, "format", "").ToLowerInvariant();
            int quality = Mathf.Clamp(Int(a, "quality", 85), 1, 100);
            string outPng = Str(a, "out", "");
            bool wantJpg = fmt == "jpg" || fmt == "jpeg" || (!string.IsNullOrEmpty(outPng) && (outPng.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) || outPng.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase)));
            if (string.IsNullOrEmpty(outPng))
            {
                string dir = Path.GetFullPath(Path.Combine(Mppm.IsClone ? Mppm.CloneDir : "Library/UnityLab", "shots"));
                Directory.CreateDirectory(dir);
                outPng = Path.Combine(dir, $"shot-{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}.{(wantJpg ? "jpg" : "png")}");
            }
            else
            {
                outPng = ValidateOutPath(outPng);
                wantJpg = outPng.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) || outPng.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase);
            }
            Directory.CreateDirectory(Path.GetDirectoryName(outPng));

            string debugMode = Str(a, "debug", "").ToLowerInvariant();
            switch (mode)
            {
                case "game":
                {
                    if (!EditorApplication.isPlaying) return Commands.Err("shot mode 'game' requires Play mode (use mode 'camera', 'sceneview', 'focus', or 'prefab' in Edit mode)");
                    var copy = new Dictionary<string, object>(a) { ["out"] = outPng };
                    if (maxDim > 0) copy["maxDim"] = (double)maxDim;
                    if (wantJpg) { copy["format"] = "jpg"; copy["quality"] = (double)quality; }
                    var res = PsAssistant.UI.Editor.Play.Shot(copy);
                    // Only fallback to disk overlay when Play.Shot used ScreenCapture (non-render GUI path); RenderFrame already drew colliders in memory!
                    if (IsDebugColliders(debugMode) && res.TryGetValue("ok", out var okv) && okv is bool okb && okb
                        && (!res.TryGetValue("mode", out var mv) || !string.Equals(mv as string, "render", StringComparison.Ordinal))
                        && File.Exists(outPng))
                    {
                        var cam = Camera.main ?? Camera.allCameras.FirstOrDefault(c => c != null && c.isActiveAndEnabled);
                        if (cam != null) TryOverlayDebugOnPngFile(outPng, cam, default, debugMode, quality);
                    }
                    return res;
                }
                case "camera":
                    return ShotCamera(a, camName, outPng, ApplyMaxDimW(w > 0 ? w : 1024, h > 0 ? h : 768, maxDim), ApplyMaxDimH(w > 0 ? w : 1024, h > 0 ? h : 768, maxDim), debugMode, wantJpg, quality);
                case "sceneview":
                case "scene":
                    return ShotSceneView(a, outPng, ApplyMaxDimW(w > 0 ? w : 1024, h > 0 ? h : 768, maxDim), ApplyMaxDimH(w > 0 ? w : 1024, h > 0 ? h : 768, maxDim), debugMode, wantJpg, quality);
                case "focus":
                    return ShotFocus(a, targetPath, outPng, ApplyMaxDimW(w > 0 ? w : 1024, h > 0 ? h : 768, maxDim), ApplyMaxDimH(w > 0 ? w : 1024, h > 0 ? h : 768, maxDim), debugMode, wantJpg, quality);
                case "prefab":
                    return ShotPrefab(a, prefabPath, outPng, w, h, maxDim, debugMode, wantJpg, quality);
                default:
                    return Commands.Err("unknown shot mode '" + mode + "' (game, camera, sceneview, focus, prefab)");
            }
        }

        static string ValidateOutPath(string rawOut)
        {
            string full = Path.GetFullPath(rawOut);
            string ext = Path.GetExtension(full);
            if (!string.Equals(ext, ".png", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(ext, ".jpg", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(ext, ".jpeg", StringComparison.OrdinalIgnoreCase))
                throw new Exception("shot out must end with .png, .jpg, or .jpeg");

            bool IsUnder(string path, string root)
            {
                if (string.IsNullOrEmpty(root)) return false;
                string nr = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                string np = Path.GetFullPath(path);
                if (string.Equals(np, nr, StringComparison.OrdinalIgnoreCase)) return false;
                return np.StartsWith(nr + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
            }

            string projRoot = Path.GetFullPath(".");
            string tempRoot = Path.GetTempPath();
            string appDataRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "UnityLab");

            bool inProj = IsUnder(full, projRoot);
            if (inProj)
            {
                if (IsUnder(full, Path.Combine(projRoot, ".git")) || IsUnder(full, Path.Combine(projRoot, "Assets", "UnityLab")))
                    throw new Exception("refusing to write shot inside protected project folder: " + rawOut);
                return full;
            }
            if (IsUnder(full, tempRoot) || IsUnder(full, appDataRoot))
                return full;
            throw new Exception("shot out path escapes project/temp/UnityLab output directory: " + rawOut);
        }

        internal static int ApplyMaxDimW(int w, int h, int maxDim)
        {
            if (maxDim <= 0 || Math.Max(w, h) <= maxDim) return w;
            float s = (float)maxDim / Math.Max(w, h);
            return Math.Max(16, Mathf.RoundToInt(w * s));
        }

        internal static int ApplyMaxDimH(int w, int h, int maxDim)
        {
            if (maxDim <= 0 || Math.Max(w, h) <= maxDim) return h;
            float s = (float)maxDim / Math.Max(w, h);
            return Math.Max(16, Mathf.RoundToInt(h * s));
        }

        static Dictionary<string, object> ShotCamera(Dictionary<string, object> a, string camSpec, string outPng, int w, int h, string debugMode, bool wantJpg, int quality)
        {
            using (var t = Target.Open(a, false))
            {
                Camera cam = null;
                if (!string.IsNullOrEmpty(camSpec))
                {
                    try { cam = t.Find(camSpec)?.GetComponent<Camera>(); } catch (Exception ex) { LabDebug.Swallow("UniversalShot.ShotCamera.find", ex); }
                    if (cam == null)
                        cam = t.Roots.SelectMany(r => r.GetComponentsInChildren<Camera>(true))
                            .FirstOrDefault(c => string.Equals(c.name, camSpec, StringComparison.OrdinalIgnoreCase));
                    if (cam == null) return Commands.Err("camera not found: " + camSpec);
                }
                else
                {
                    cam = Camera.main ?? t.Roots.SelectMany(r => r.GetComponentsInChildren<Camera>(false)).FirstOrDefault();
                    if (cam == null) return Commands.Err("no Camera found in scene (use mode 'sceneview' or 'focus')");
                }
                RenderCameraToPng(cam, outPng, w, h, debugMode, cam.gameObject.scene, wantJpg, quality);
                return new Dictionary<string, object>
                {
                    ["ok"] = true, ["mode"] = "camera", ["camera"] = Target.PathOf(cam.gameObject),
                    ["shot"] = outPng, ["file"] = outPng, ["written"] = true, ["w"] = w, ["h"] = h,
                    ["text"] = $"captured camera {Target.PathOf(cam.gameObject)} ({w}x{h}) -> {outPng}",
                };
            }
        }

        static Dictionary<string, object> ShotSceneView(Dictionary<string, object> a, string outPng, int w, int h, string debugMode, bool wantJpg, int quality)
        {
            Vector3? customPos = TryVec3(a, "pos");
            Vector3? customLook = TryVec3(a, "lookAt");
            string explicitScene = Str(a, "scene", "");
            var sv = SceneView.lastActiveSceneView;
            if (sv != null && sv.camera != null && string.IsNullOrEmpty(explicitScene) && !customPos.HasValue && !customLook.HasValue)
            {
                RenderCameraToPng(sv.camera, outPng, w, h, debugMode, default, wantJpg, quality);
                return new Dictionary<string, object>
                {
                    ["ok"] = true, ["mode"] = "sceneview", ["shot"] = outPng, ["file"] = outPng,
                    ["written"] = true, ["w"] = w, ["h"] = h,
                    ["text"] = $"captured SceneView ({w}x{h}) -> {outPng}",
                };
            }
            // Batchmode hoặc có scene / pos / lookAt tùy chỉnh: dựng camera tạm nhìn toàn bộ scene (hoặc tọa độ chỉ định)
            using (var t = Target.Open(a, false))
            {
                Bounds b;
                bool hasBounds = TryCombinedBounds(t.Roots, out b);
                Vector3 look = customLook ?? (hasBounds ? b.center : Vector3.zero);
                float radius = hasBounds ? Math.Max(1f, b.extents.magnitude) : 5f;
                float dist = Float(a, "dist", radius * 2.4f);
                Vector3 pos = customPos ?? (look + new Vector3(0.7f, 0.55f, -0.85f).normalized * dist);
                var camGo = new GameObject("UnityLabSceneShotCam") { hideFlags = HideFlags.HideAndDontSave };
                try
                {
                    var sc = t.Sections.Count > 0 && t.Sections[0].Scene.IsValid() ? t.Sections[0].Scene : SceneManager.GetActiveScene();
                    var cam = SetupStudioCamera(camGo, pos, look, a, sc);
                    RenderCameraToPng(cam, outPng, w, h, debugMode, sc, wantJpg, quality);
                }
                finally { UnityEngine.Object.DestroyImmediate(camGo); }
                return new Dictionary<string, object>
                {
                    ["ok"] = true, ["mode"] = "sceneview", ["shot"] = outPng, ["file"] = outPng,
                    ["written"] = true, ["w"] = w, ["h"] = h,
                    ["text"] = $"captured scene overview ({w}x{h}) -> {outPng}",
                };
            }
        }

        static Dictionary<string, object> ShotFocus(Dictionary<string, object> a, string targetPath, string outPng, int w, int h, string debugMode, bool wantJpg, int quality)
        {
            if (string.IsNullOrEmpty(targetPath)) return Commands.Err("shot mode 'focus' requires path");
            bool explicitAngle = a.ContainsKey("angles") || a.ContainsKey("angle");
            using (var t = Target.Open(a, false))
            {
                var go = t.Find(targetPath);
                if (!TryCombinedBounds(new[] { go }, out var b))
                    b = new Bounds(go.transform.position, Vector3.one);
                bool is2D = Is2DObject(go);
                var angles = (!explicitAngle && is2D) ? new List<string> { "front2d" } : ParseAngles(a);
                var visibility = CheckVisibility(go, b);
                var files = new List<object>();
                var camGo = new GameObject("UnityLabFocusCam") { hideFlags = HideFlags.HideAndDontSave };
                GameObject fillLight = null;
                try
                {
                    if (!is2D && !HasActiveLight(go.scene)) fillLight = CreateStudioLight(go.scene);
                    foreach (var ang in angles)
                    {
                        string file = AngleFile(outPng, ang, angles.Count);
                        if (ang == "front2d") PositionOrtho2DCamera(camGo, b, w, h, a, go.scene);
                        else PositionCameraForBounds(camGo, b, ang, a, go.scene);
                        var cam = camGo.GetComponent<Camera>();
                        RenderCameraToPng(cam, file, w, h, debugMode, go.scene, wantJpg, quality);
                        files.Add(new Dictionary<string, object> { ["angle"] = ang, ["file"] = file });
                    }
                }
                finally
                {
                    if (fillLight != null) UnityEngine.Object.DestroyImmediate(fillLight);
                    UnityEngine.Object.DestroyImmediate(camGo);
                }
                string primary = (string)((Dictionary<string, object>)files[0])["file"];
                string visNote = "";
                if (visibility.TryGetValue("visible", out var vv) && vv is bool vb && !vb
                    && visibility.TryGetValue("reasons", out var rv) && rv is List<object> rlist && rlist.Count > 0)
                    visNote = " · camera visibility: NOT visible (" + string.Join("; ", rlist) + ")";
                return new Dictionary<string, object>
                {
                    ["ok"] = true, ["mode"] = "focus", ["kind"] = is2D ? "2d" : "3d", ["path"] = Target.PathOf(go),
                    ["shot"] = primary, ["file"] = primary, ["files"] = files, ["written"] = true, ["w"] = w, ["h"] = h,
                    ["visibility"] = visibility,
                    ["text"] = $"captured {Target.PathOf(go)} ({string.Join(", ", angles)}, {w}x{h}) -> {primary}{visNote}",
                };
            }
        }

        static Dictionary<string, object> ShotPrefab(Dictionary<string, object> a, string prefabPath, string outPng, int wArg, int hArg, int maxDim, string debugMode, bool wantJpg, int quality)
        {
            if (string.IsNullOrEmpty(prefabPath)) return Commands.Err("shot mode 'prefab' requires prefab asset path");
            var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(prefabPath);
            if (prefab == null) return Commands.Err("Prefab not found: " + prefabPath);
            // UI prefab thuần (có RectTransform, không có 3D MeshRenderer/SkinnedMeshRenderer): dùng bộ chụp UI preview chuẩn
            bool isUiOnly = prefab.transform is RectTransform
                && prefab.GetComponentInChildren<MeshRenderer>(true) == null
                && prefab.GetComponentInChildren<SkinnedMeshRenderer>(true) == null
                && prefab.GetComponentInChildren<SpriteRenderer>(true) == null;
            if (isUiOnly && a.TryGetValue("angles", out _) == false)
            {
                int uw = wArg, uh = hArg;
                if (uw <= 0 || uh <= 0)
                {
                    var rt = prefab.transform as RectTransform;
                    var rect = rt != null ? rt.rect : default;
                    if (uw <= 0) uw = rect.width >= 16f ? Mathf.Clamp((int)Math.Round(rect.width), 128, 2048) : 1024;
                    if (uh <= 0) uh = rect.height >= 16f ? Mathf.Clamp((int)Math.Round(rect.height), 128, 2048) : 768;
                }
                int origW = uw, origH = uh;
                uw = ApplyMaxDimW(origW, origH, maxDim);
                uh = ApplyMaxDimH(origW, origH, maxDim);
                if (wantJpg)
                {
                    string tmpPng = outPng + ".tmp.png";
                    try
                    {
                        PsAssistant.UI.Editor.Shot.Render(prefabPath, tmpPng, uw, uh);
                        var tex = new Texture2D(2, 2, TextureFormat.RGBA32, false);
                        try
                        {
                            tex.LoadImage(File.ReadAllBytes(tmpPng));
                            File.WriteAllBytes(outPng, tex.EncodeToJPG(quality));
                        }
                        finally { UnityEngine.Object.DestroyImmediate(tex); }
                    }
                    finally { try { if (File.Exists(tmpPng)) File.Delete(tmpPng); } catch (Exception ex) { LabDebug.Swallow("UniversalShot.ShotPrefab.cleanup", ex); } }
                }
                else
                {
                    PsAssistant.UI.Editor.Shot.Render(prefabPath, outPng, uw, uh);
                }
                return new Dictionary<string, object>
                {
                    ["ok"] = true, ["mode"] = "prefab", ["prefab"] = prefabPath, ["kind"] = "ui",
                    ["shot"] = outPng, ["file"] = outPng, ["written"] = true, ["w"] = uw, ["h"] = uh,
                    ["text"] = $"captured UI prefab {prefabPath} ({uw}x{uh}) -> {outPng}",
                };
            }
            int rawW = wArg > 0 ? wArg : 1024, rawH = hArg > 0 ? hArg : 768;
            int w = ApplyMaxDimW(rawW, rawH, maxDim), h = ApplyMaxDimH(rawW, rawH, maxDim);
            bool is2D = Is2DObject(prefab);
            bool explicitAngle = a.ContainsKey("angles") || a.ContainsKey("angle");
            var angles = (!explicitAngle && is2D) ? new List<string> { "front2d" } : ParseAngles(a);
            var preview = EditorSceneManager.NewPreviewScene();
            var files = new List<object>();
            try
            {
                var inst = (GameObject)PrefabUtility.InstantiatePrefab(prefab, preview);
                inst.transform.position = Vector3.zero;
                if (is2D) TryCreateStudioLight2D(preview);
                else CreateStudioLight(preview);
                if (!TryCombinedBounds(new[] { inst }, out var b))
                    b = new Bounds(Vector3.zero, Vector3.one);
                var camGo = new GameObject("UnityLabPrefabCam");
                SceneManager.MoveGameObjectToScene(camGo, preview);
                foreach (var ang in angles)
                {
                    string file = AngleFile(outPng, ang, angles.Count);
                    if (ang == "front2d") PositionOrtho2DCamera(camGo, b, w, h, a, preview);
                    else PositionCameraForBounds(camGo, b, ang, a, preview);
                    var cam = camGo.GetComponent<Camera>();
                    cam.scene = preview;
                    RenderCameraToPng(cam, file, w, h, debugMode, preview, wantJpg, quality);
                    files.Add(new Dictionary<string, object> { ["angle"] = ang, ["file"] = file });
                }
            }
            finally
            {
                EditorSceneManager.ClosePreviewScene(preview);
            }
            string primary = (string)((Dictionary<string, object>)files[0])["file"];
            return new Dictionary<string, object>
            {
                ["ok"] = true, ["mode"] = "prefab", ["prefab"] = prefabPath, ["kind"] = is2D ? "2d" : "3d",
                ["shot"] = primary, ["file"] = primary, ["files"] = files, ["written"] = true, ["w"] = w, ["h"] = h,
                ["text"] = $"captured {(is2D ? "2D " : "")}prefab {prefabPath} ({string.Join(", ", angles)}, {w}x{h}) -> {primary}",
            };
        }

        static List<string> ParseAngles(Dictionary<string, object> a)
        {
            if (a.TryGetValue("angles", out var av) && av is List<object> list && list.Count > 0)
            {
                var parsed = list.Select(x => Convert.ToString(x, Inv).Trim().ToLowerInvariant()).Where(x => !string.IsNullOrEmpty(x)).ToList();
                if (parsed.Count > 0) return parsed;
            }
            string single = Str(a, "angle", "iso").Trim().ToLowerInvariant();
            return new List<string> { string.IsNullOrEmpty(single) ? "iso" : single };
        }

        static string AngleFile(string basePng, string angle, int total)
        {
            if (total <= 1) return basePng;
            string ext = Path.GetExtension(basePng);
            if (string.IsNullOrEmpty(ext)) ext = ".png";
            string stem = basePng.EndsWith(ext, StringComparison.OrdinalIgnoreCase) ? basePng.Substring(0, basePng.Length - ext.Length) : basePng;
            return $"{stem}.{angle}{ext}";
        }

        static void PositionCameraForBounds(GameObject camGo, Bounds b, string angle, Dictionary<string, object> a, Scene scene)
        {
            Vector3 dir;
            switch (angle)
            {
                case "front": dir = new Vector3(0, 0.1f, -1f); break;
                case "back": dir = new Vector3(0, 0.1f, 1f); break;
                case "left": dir = new Vector3(-1f, 0.1f, 0); break;
                case "right": case "side": dir = new Vector3(1f, 0.1f, 0); break;
                case "top": dir = new Vector3(0, 1f, -0.05f); break;
                default: dir = new Vector3(0.75f, 0.55f, -0.85f); break; // iso
            }
            float radius = Math.Max(0.25f, b.extents.magnitude);
            float fov = 35f;
            float dist = (radius / Mathf.Sin(fov * 0.5f * Mathf.Deg2Rad)) * 1.25f;
            Vector3 pos = b.center + dir.normalized * dist;
            var cam = SetupStudioCamera(camGo, pos, b.center, a, scene);
            cam.orthographic = false;
            cam.fieldOfView = fov;
            cam.nearClipPlane = Math.Max(0.01f, dist * 0.01f);
            cam.farClipPlane = Math.Max(100f, dist * 10f);
        }

        static Camera SetupStudioCamera(GameObject camGo, Vector3 pos, Vector3 lookAt, Dictionary<string, object> a, Scene scene)
        {
            if (scene.IsValid() && camGo.scene != scene)
                SceneManager.MoveGameObjectToScene(camGo, scene);
            var cam = camGo.GetComponent<Camera>();
            if (cam == null) cam = camGo.AddComponent<Camera>();
            if (scene.IsValid()) cam.scene = scene;
            cam.transform.position = pos;
            cam.transform.LookAt(lookAt, Vector3.up);
            cam.clearFlags = CameraClearFlags.SolidColor;
            cam.backgroundColor = ParseColor(a, "bg", new Color(0.16f, 0.17f, 0.2f, 1f));
            cam.cullingMask = ~0;
            return cam;
        }

        static bool HasActiveLight(Scene sc)
        {
            if (!sc.IsValid()) return false;
            foreach (var r in sc.GetRootGameObjects())
                foreach (var l in r.GetComponentsInChildren<Light>(false))
                    if (l != null && l.enabled) return true;
            return false;
        }

        static GameObject CreateStudioLight(Scene sc)
        {
            var go = new GameObject("UnityLabStudioLight") { hideFlags = HideFlags.HideAndDontSave };
            if (sc.IsValid()) SceneManager.MoveGameObjectToScene(go, sc);
            go.transform.rotation = Quaternion.Euler(45f, -35f, 0f);
            var l = go.AddComponent<Light>();
            l.type = LightType.Directional;
            l.intensity = 1.2f;
            l.color = new Color(1f, 0.98f, 0.95f);
            return go;
        }

        static bool Is2DObject(GameObject root) =>
            root != null
            && root.GetComponentInChildren<SpriteRenderer>(true) != null
            && root.GetComponentInChildren<MeshRenderer>(true) == null
            && root.GetComponentInChildren<SkinnedMeshRenderer>(true) == null;

        static void PositionOrtho2DCamera(GameObject camGo, Bounds b, int w, int h, Dictionary<string, object> a, Scene scene)
        {
            float dist = Math.Max(10f, b.extents.z * 2f + 5f);
            Vector3 pos = new Vector3(b.center.x, b.center.y, b.center.z - dist);
            var cam = SetupStudioCamera(camGo, pos, b.center, a, scene);
            cam.transform.rotation = Quaternion.identity;
            cam.orthographic = true;
            float aspect = (float)Math.Max(1, w) / Math.Max(1, h);
            float halfH = Math.Max(0.25f, b.extents.y);
            float halfW = Math.Max(0.25f, b.extents.x);
            cam.orthographicSize = Math.Max(halfH, halfW / Math.Max(0.1f, aspect)) * 1.15f;
            cam.nearClipPlane = 0.01f;
            cam.farClipPlane = Math.Max(100f, dist * 4f);
        }

        static void TryCreateStudioLight2D(Scene sc)
        {
            try
            {
                if (GraphicsSettings.currentRenderPipeline == null) return;
                var lt = Type.GetType("UnityEngine.Rendering.Universal.Light2D, Unity.RenderPipelines.Universal.Runtime");
                if (lt == null) return;
                var go = new GameObject("UnityLabStudioLight2D") { hideFlags = HideFlags.HideAndDontSave };
                if (sc.IsValid()) SceneManager.MoveGameObjectToScene(go, sc);
                var comp = go.AddComponent(lt);
                var pType = lt.GetProperty("lightType");
                if (pType != null && pType.PropertyType.IsEnum)
                {
                    try { pType.SetValue(comp, Enum.Parse(pType.PropertyType, "Global", true)); } catch (Exception ex) { LabDebug.Swallow("UniversalShot.StudioLight2D.type", ex); }
                }
                lt.GetProperty("intensity")?.SetValue(comp, 1f);
            }
            catch (Exception ex) { LabDebug.Swallow("UniversalShot.StudioLight2D", ex); }
        }

        static Dictionary<string, object> CheckVisibility(GameObject go, Bounds b)
        {
            var cam = Camera.main ?? Camera.allCameras.FirstOrDefault(c => c != null && c.isActiveAndEnabled);
            if (cam == null)
            {
                return new Dictionary<string, object>
                {
                    ["hasCamera"] = false, ["visible"] = false,
                    ["reasons"] = new List<object> { "no active Camera in scene" },
                };
            }
            var reasons = new List<object>();
            bool active = go.activeInHierarchy;
            if (!active) reasons.Add("GameObject is inactive in hierarchy");
            var renderers = go.GetComponentsInChildren<Renderer>(true);
            bool anyEnabled = renderers.Any(r => r != null && r.enabled && r.gameObject.activeInHierarchy);
            bool anyVisible = renderers.Any(r => r != null && r.isVisible);
            if (renderers.Length == 0) reasons.Add("no Renderer on object or children");
            else if (!anyEnabled) reasons.Add("all Renderers are disabled or inactive");
            bool culledByLayer = renderers.Length > 0 && anyEnabled
                ? !renderers.Any(r => r != null && r.enabled && r.gameObject.activeInHierarchy && (cam.cullingMask & (1 << r.gameObject.layer)) != 0)
                : (cam.cullingMask & (1 << go.layer)) == 0;
            if (culledByLayer) reasons.Add($"layer '{LayerMask.LayerToName(go.layer)}' ({go.layer}) is excluded by {cam.name}.cullingMask");

            float minZ = float.PositiveInfinity, maxZ = float.NegativeInfinity;
            Vector3 bc = b.center, be = b.extents;
            for (int sx = -1; sx <= 1; sx += 2)
                for (int sy = -1; sy <= 1; sy += 2)
                    for (int sz = -1; sz <= 1; sz += 2)
                    {
                        float cz = cam.WorldToViewportPoint(bc + new Vector3(be.x * sx, be.y * sy, be.z * sz)).z;
                        if (cz < minZ) minZ = cz;
                        if (cz > maxZ) maxZ = cz;
                    }
            bool behind = maxZ < cam.nearClipPlane;
            bool beyondFar = minZ > cam.farClipPlane;
            if (behind) reasons.Add($"behind camera / closer than nearClipPlane ({maxZ:0.##} < {cam.nearClipPlane:0.##})");
            if (beyondFar) reasons.Add($"beyond farClipPlane ({minZ:0.##} > {cam.farClipPlane:0.##})");
            var planes = GeometryUtility.CalculateFrustumPlanes(cam);
            bool inFrustum = GeometryUtility.TestPlanesAABB(planes, b);
            if (!inFrustum && !behind && !beyondFar) reasons.Add("outside camera frustum");
            bool visible = active && anyEnabled && !culledByLayer && inFrustum && !behind && !beyondFar;
            var res = new Dictionary<string, object>
            {
                ["hasCamera"] = true,
                ["camera"] = Target.PathOf(cam.gameObject),
                ["visible"] = visible,
                ["activeInHierarchy"] = active,
                ["inFrustum"] = inFrustum,
                ["culledByLayer"] = culledByLayer,
                ["behindCamera"] = behind,
                ["beyondFarClip"] = beyondFar,
                ["rendererCount"] = renderers.Length,
                ["anyRendererVisible"] = anyVisible,
                ["boundsCenter"] = new List<object> { Math.Round(b.center.x, 3), Math.Round(b.center.y, 3), Math.Round(b.center.z, 3) },
                ["boundsSize"] = new List<object> { Math.Round(b.size.x, 3), Math.Round(b.size.y, 3), Math.Round(b.size.z, 3) },
                ["reasons"] = reasons,
            };
            var sr = go.GetComponentInChildren<SpriteRenderer>(false);
            if (sr != null)
            {
                res["sortingLayer"] = sr.sortingLayerName;
                res["sortingOrder"] = sr.sortingOrder;
            }
            return res;
        }

        internal static bool IsDebugColliders(string debugMode) =>
            debugMode == "colliders" || debugMode == "collider" || debugMode == "bounds";

        static bool TryCombinedBounds(IEnumerable<GameObject> roots, out Bounds combined)
        {
            combined = default;
            bool any = false;
            var colType3D = Type.GetType("UnityEngine.Collider, UnityEngine.PhysicsModule");
            var colType2D = Type.GetType("UnityEngine.Collider2D, UnityEngine.Physics2DModule");
            foreach (var root in roots)
            {
                if (root == null) continue;
                foreach (var r in root.GetComponentsInChildren<Renderer>(false))
                {
                    if (!r.enabled) continue;
                    if (!any) { combined = r.bounds; any = true; } else combined.Encapsulate(r.bounds);
                }
                if (!any && colType3D != null)
                {
                    var pEn = colType3D.GetProperty("enabled");
                    var pB = colType3D.GetProperty("bounds");
                    foreach (var c in root.GetComponentsInChildren(colType3D, false))
                    {
                        if (pEn != null && !(bool)pEn.GetValue(c)) continue;
                        if (pB != null && pB.GetValue(c) is Bounds cb)
                        {
                            if (!any) { combined = cb; any = true; } else combined.Encapsulate(cb);
                        }
                    }
                }
                if (!any && colType2D != null)
                {
                    var pEn = colType2D.GetProperty("enabled");
                    var pB = colType2D.GetProperty("bounds");
                    foreach (var c in root.GetComponentsInChildren(colType2D, false))
                    {
                        if (pEn != null && !(bool)pEn.GetValue(c)) continue;
                        if (pB != null && pB.GetValue(c) is Bounds cb)
                        {
                            if (!any) { combined = cb; any = true; } else combined.Encapsulate(cb);
                        }
                    }
                }
            }
            return any;
        }

        static void RenderCameraToPng(Camera cam, string outPng, int w, int h, string debugMode = "", Scene debugScene = default, bool wantJpg = false, int quality = 85)
        {
            var rp = GraphicsSettings.currentRenderPipeline;
            bool isHdrp = rp != null && rp.GetType().Name.IndexOf("HDRenderPipeline", StringComparison.OrdinalIgnoreCase) >= 0;
            RenderTexture hdrRt = isHdrp ? RenderTexture.GetTemporary(w, h, 24, RenderTextureFormat.DefaultHDR, RenderTextureReadWrite.Linear) : null;
            var rt = RenderTexture.GetTemporary(w, h, isHdrp ? 0 : 24, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB);
            var prevTarget = cam.targetTexture;
            var prevActive = RenderTexture.active;
            Texture2D tex = null;
            try
            {
                if (isHdrp)
                {
                    cam.targetTexture = hdrRt;
                    cam.Render();
                    Graphics.Blit(hdrRt, rt);
                }
                else
                {
                    cam.targetTexture = rt;
                    cam.Render();
                }
                RenderTexture.active = rt;
                tex = new Texture2D(w, h, TextureFormat.RGBA32, false);
                tex.ReadPixels(new Rect(0, 0, w, h), 0, 0);
                RenderTexture.active = prevActive;
                if (IsDebugColliders(debugMode)) DrawDebugColliders(tex, cam, debugScene, debugMode == "bounds");
                bool writeJpg = wantJpg || outPng.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) || outPng.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase);
                File.WriteAllBytes(outPng, writeJpg ? tex.EncodeToJPG(quality) : tex.EncodeToPNG());
            }
            finally
            {
                cam.targetTexture = prevTarget;
                RenderTexture.active = prevActive;
                if (tex != null) UnityEngine.Object.DestroyImmediate(tex);
                if (hdrRt != null) RenderTexture.ReleaseTemporary(hdrRt);
                RenderTexture.ReleaseTemporary(rt);
            }
        }

        static void TryOverlayDebugOnPngFile(string pngPath, Camera cam, Scene sc, string debugMode, int quality = 85)
        {
            Texture2D tex = null;
            try
            {
                byte[] bytes = File.ReadAllBytes(pngPath);
                tex = new Texture2D(2, 2, TextureFormat.RGBA32, false);
                if (!tex.LoadImage(bytes)) return;
                DrawDebugColliders(tex, cam, sc, debugMode == "bounds");
                bool isJpg = pngPath.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) || pngPath.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase);
                File.WriteAllBytes(pngPath, isJpg ? tex.EncodeToJPG(quality) : tex.EncodeToPNG());
            }
            catch (Exception ex) { LabDebug.Swallow("UniversalShot.TryOverlayDebugOnPngFile", ex); }
            finally { if (tex != null) UnityEngine.Object.DestroyImmediate(tex); }
        }

        static readonly int[,] BoxEdges = {
            {0,1},{1,3},{3,2},{2,0},
            {4,5},{5,7},{7,6},{6,4},
            {0,4},{1,5},{2,6},{3,7},
        };

        internal static void DrawDebugColliders(Texture2D tex, Camera cam, Scene sc, bool includeRendererBounds)
        {
            if (tex == null || cam == null) return;
            var roots = new List<GameObject>();
            if (sc.IsValid()) roots.AddRange(sc.GetRootGameObjects());
            else
            {
                for (int i = 0; i < SceneManager.sceneCount; i++)
                {
                    var s = SceneManager.GetSceneAt(i);
                    if (s.IsValid() && s.isLoaded) roots.AddRange(s.GetRootGameObjects());
                }
            }
            var boxes = new List<(Bounds b, Color32 color)>();
            var solidCol = new Color32(40, 235, 90, 255);
            var trigCol = new Color32(40, 220, 255, 255);
            var rendCol = new Color32(255, 200, 40, 255);
            CollectColliderBoxes(roots, Type.GetType("UnityEngine.Collider, UnityEngine.PhysicsModule"), solidCol, trigCol, boxes);
            CollectColliderBoxes(roots, Type.GetType("UnityEngine.Collider2D, UnityEngine.Physics2DModule"), solidCol, trigCol, boxes);
            if (includeRendererBounds)
            {
                foreach (var r in roots.SelectMany(x => x.GetComponentsInChildren<Renderer>(false)))
                    if (r != null && r.enabled) boxes.Add((r.bounds, rendCol));
            }
            if (boxes.Count == 0) return;

            int w = tex.width, h = tex.height;
            var pixels = tex.GetPixels32();
            var corners = new Vector3[8];
            var proj = new Vector3[8];
            foreach (var (b, col) in boxes)
            {
                Vector3 mn = b.min, mx = b.max;
                corners[0] = new Vector3(mn.x, mn.y, mn.z);
                corners[1] = new Vector3(mx.x, mn.y, mn.z);
                corners[2] = new Vector3(mn.x, mx.y, mn.z);
                corners[3] = new Vector3(mx.x, mx.y, mn.z);
                corners[4] = new Vector3(mn.x, mn.y, mx.z);
                corners[5] = new Vector3(mx.x, mn.y, mx.z);
                corners[6] = new Vector3(mn.x, mx.y, mx.z);
                corners[7] = new Vector3(mx.x, mx.y, mx.z);
                for (int i = 0; i < 8; i++) proj[i] = cam.WorldToViewportPoint(corners[i]);
                for (int e = 0; e < 12; e++)
                {
                    var a = proj[BoxEdges[e, 0]];
                    var c = proj[BoxEdges[e, 1]];
                    if (a.z <= 0f || c.z <= 0f) continue;
                    int x0 = Mathf.RoundToInt(a.x * (w - 1)), y0 = Mathf.RoundToInt(a.y * (h - 1));
                    int x1 = Mathf.RoundToInt(c.x * (w - 1)), y1 = Mathf.RoundToInt(c.y * (h - 1));
                    DrawLine(pixels, w, h, x0, y0, x1, y1, col);
                    DrawLine(pixels, w, h, x0 + 1, y0, x1 + 1, y1, col);
                }
            }
            tex.SetPixels32(pixels);
            tex.Apply(false);
        }

        static void CollectColliderBoxes(List<GameObject> roots, Type colType, Color32 solidCol, Color32 trigCol, List<(Bounds, Color32)> outBoxes)
        {
            if (colType == null) return;
            var pEn = colType.GetProperty("enabled");
            var pTrig = colType.GetProperty("isTrigger");
            var pBounds = colType.GetProperty("bounds");
            if (pBounds == null) return;
            foreach (var root in roots)
            {
                if (root == null) continue;
                foreach (var c in root.GetComponentsInChildren(colType, false))
                {
                    if (c == null) continue;
                    if (pEn != null && !(bool)pEn.GetValue(c)) continue;
                    if (!(pBounds.GetValue(c) is Bounds b)) continue;
                    bool isTrig = pTrig != null && (bool)pTrig.GetValue(c);
                    outBoxes.Add((b, isTrig ? trigCol : solidCol));
                }
            }
        }

        static void DrawLine(Color32[] pixels, int w, int h, int x0, int y0, int x1, int y1, Color32 col)
        {
            if ((x0 < -w && x1 < -w) || (x0 > w * 2 && x1 > w * 2) || (y0 < -h && y1 < -h) || (y0 > h * 2 && y1 > h * 2)) return;
            int dx = Math.Abs(x1 - x0), sx = x0 < x1 ? 1 : -1;
            int dy = -Math.Abs(y1 - y0), sy = y0 < y1 ? 1 : -1;
            int err = dx + dy;
            int maxSteps = w + h + 16;
            for (int step = 0; step < maxSteps; step++)
            {
                if (x0 >= 0 && x0 < w && y0 >= 0 && y0 < h)
                    pixels[y0 * w + x0] = col;
                if (x0 == x1 && y0 == y1) break;
                int e2 = 2 * err;
                if (e2 >= dy) { err += dy; x0 += sx; }
                if (e2 <= dx) { err += dx; y0 += sy; }
            }
        }

        static Vector3? TryVec3(Dictionary<string, object> a, string k)
        {
            if (!a.TryGetValue(k, out var v) || !(v is List<object> l) || l.Count < 3) return null;
            return new Vector3(Convert.ToSingle(l[0], Inv), Convert.ToSingle(l[1], Inv), Convert.ToSingle(l[2], Inv));
        }

        static Color ParseColor(Dictionary<string, object> a, string k, Color def)
        {
            if (!a.TryGetValue(k, out var v) || !(v is List<object> l) || l.Count < 3) return def;
            return new Color(Convert.ToSingle(l[0], Inv), Convert.ToSingle(l[1], Inv), Convert.ToSingle(l[2], Inv), l.Count >= 4 ? Convert.ToSingle(l[3], Inv) : 1f);
        }

        static string Str(Dictionary<string, object> a, string k, string def) => a.TryGetValue(k, out var v) && v != null ? Convert.ToString(v, Inv) : def;
        static int Int(Dictionary<string, object> a, string k, int def) => a.TryGetValue(k, out var v) && v != null ? Convert.ToInt32(v, Inv) : def;
        static float Float(Dictionary<string, object> a, string k, float def) => a.TryGetValue(k, out var v) && v != null ? Convert.ToSingle(v, Inv) : def;
    }
}
