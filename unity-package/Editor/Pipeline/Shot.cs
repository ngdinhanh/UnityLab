// Chụp prefab UI vừa dựng thành PNG (bước 5: so với ảnh gộp của PSD). Dựng trong một preview scene riêng (không đụng scene người
// dùng đang mở): camera + Canvas Screen Space - Camera đúng cỡ canvas của PSD, nền trong suốt, ảnh sRGB như trên màn hình.
// Cần đồ hoạ: batchmode thì không chạy với -nographics (Batch.cs tự bỏ cờ đó khi có -psauiShot).
using System;
using System.IO;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
#if UNITYLAB_UGUI
using UnityEngine.UI;
#endif

#if UNITYLAB_SAT_UGUI
namespace PsAssistant.UI.Editor.SatUgui
#else
namespace PsAssistant.UI.Editor
#endif
{
#if UNITYLAB_SAT_UGUI
    [InitializeOnLoad]
    internal static class ShotHook
    {
        static ShotHook()
        {
            UnityLab.UguiHooks.ShotRender = Shot.Render;
            UnityLab.UguiHooks.ShotRenderScene = Shot.RenderSceneObject;
        }
    }
#endif
#if UNITYLAB_UGUI
    public static class Shot
    {
        // prefabPath: "Assets/..."; outPng: đường dẫn file PNG; w, h: cỡ canvas của PSD
        public static void Render(string prefabPath, string outPng, int w, int h)
        {
            var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(prefabPath) ?? throw new Exception("Prefab not found: " + prefabPath);
            if (w <= 0 || h <= 0) throw new Exception("invalid capture size " + w + "x" + h);
            var scene = EditorSceneManager.NewPreviewScene();
            var rt = RenderTexture.GetTemporary(w, h, 24, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB);
            try
            {
                var camGo = new GameObject("PsauiShotCamera");
                SceneManager.MoveGameObjectToScene(camGo, scene);
                var cam = camGo.AddComponent<Camera>();
                cam.scene = scene;
                cam.clearFlags = CameraClearFlags.SolidColor;
                cam.backgroundColor = new Color(0, 0, 0, 0);
                cam.orthographic = true;
                cam.targetTexture = rt;

                var canvasGo = new GameObject("PsauiShotCanvas", typeof(RectTransform), typeof(Canvas), typeof(CanvasScaler));
                SceneManager.MoveGameObjectToScene(canvasGo, scene);
                var canvas = canvasGo.GetComponent<Canvas>();
                canvas.renderMode = RenderMode.ScreenSpaceCamera;
                canvas.worldCamera = cam;
                canvas.planeDistance = 10;

                var inst = (GameObject)PrefabUtility.InstantiatePrefab(prefab, scene);
                inst.transform.SetParent(canvasGo.transform, false);
                Canvas.ForceUpdateCanvases();
                cam.Render();

                WritePng(rt, w, h, outPng);
            }
            finally
            {
                RenderTexture.ReleaseTemporary(rt);
                EditorSceneManager.ClosePreviewScene(scene);
            }
        }

        // Chụp UI CÓ SẴN của game (bước tìm UI sẽ bị thay, ui-find.js): mở scene, bật nhánh objectPath ("MainUiCanvas/BattleUi") cùng các
        // cha của nó, tắt các nhánh anh em ở mỗi cấp (chỉ thấy màn đó), canvas gốc chuyển sang Screen Space - Camera để chụp vào RenderTexture.
        // Không lưu scene (đóng không lưu). w, h <= 0: lấy referenceResolution của CanvasScaler, không có thì 1080x1920.
        // -> danh sách con trực tiếp của nhánh (tên, bật / tắt, component) để làm bằng chứng
        // Chụp phải bật / tắt object và đổi chế độ canvas trong scene, nên LUÔN mở thêm scene (Additive) rồi đóng KHÔNG lưu,
        // kể cả batchmode. Bản trước ở batchmode mở Single và để scene đã bị sửa nằm lại trong bộ nhớ: lệnh bind chạy sau đó lưu
        // luôn các thay đổi đó vào scene (large project Game.unity 11/11/2026: bật object, bỏ camera canvas, scale 0; đã khôi phục).
        // Scene đích đang mở sẵn: Editor có giao diện thì từ chối (không đụng scene người dùng đang mở); batchmode thì bỏ nó đi trước
        // (không có việc của người dùng) rồi mở lại từ đĩa.
        public static string RenderSceneObject(string scenePath, string objectPath, string outPng, int w, int h)
        {
            var loaded = SceneManager.GetSceneByPath(scenePath);
            if (loaded.IsValid() && loaded.isLoaded)
            {
                if (!Application.isBatchMode) throw new Exception("Scene " + loaded.name + " is open in the Editor: close that scene or capture in Play mode");
                EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            }
            var sc = EditorSceneManager.OpenScene(scenePath, OpenSceneMode.Additive);
            try { return RenderIn(sc, scenePath, objectPath, outPng, w, h); }
            finally { EditorSceneManager.CloseScene(sc, true); }
        }

        // đọc rt ra PNG: texture tạm và RenderTexture.active luôn được trả lại, kể cả khi ghi file lỗi
        static void WritePng(RenderTexture rt, int w, int h, string outPng)
        {
            var prev = RenderTexture.active;
            Texture2D tex = null;
            try
            {
                RenderTexture.active = rt;
                tex = new Texture2D(w, h, TextureFormat.RGBA32, false);
                tex.ReadPixels(new Rect(0, 0, w, h), 0, 0);
                RenderTexture.active = prev;
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outPng)));
                File.WriteAllBytes(outPng, tex.EncodeToPNG());
            }
            finally
            {
                RenderTexture.active = prev;
                if (tex != null) UnityEngine.Object.DestroyImmediate(tex);
            }
        }

        static string RenderIn(Scene sc, string scenePath, string objectPath, string outPng, int w, int h)
        {
            var parts = objectPath.Split('/');
            GameObject root = null;
            foreach (var r in sc.GetRootGameObjects()) if (r.name == parts[0]) { root = r; break; }
            if (root == null) throw new Exception("Scene " + scenePath + " has no root object " + parts[0]);
            var t = parts.Length > 1 ? root.transform.Find(string.Join("/", parts, 1, parts.Length - 1)) : root.transform;
            if (t == null) throw new Exception("Cannot find " + objectPath + " in " + scenePath);
            // bật chuỗi cha -> nhánh; tắt anh em ở mỗi cấp dưới canvas gốc
            for (var x = t; x != null; x = x.parent)
            {
                x.gameObject.SetActive(true);
                if (x.parent != null && x.parent.GetComponentInParent<Canvas>(true) != null)
                    foreach (Transform sib in x.parent) if (sib != x) sib.gameObject.SetActive(false);
            }
            var canvas = t.GetComponentInParent<Canvas>(true);
            if (canvas == null) throw new Exception(objectPath + " is not inside a Canvas");
            canvas = canvas.rootCanvas;
            var scaler = canvas.GetComponent<CanvasScaler>();
            if (w <= 0 || h <= 0)
            {
                var rr = scaler != null && scaler.uiScaleMode == CanvasScaler.ScaleMode.ScaleWithScreenSize ? scaler.referenceResolution : new Vector2(1080, 1920);
                w = Mathf.RoundToInt(rr.x); h = Mathf.RoundToInt(rr.y);
                if (w < h * 0.4f || w <= 0 || h <= 0) { w = 1080; h = 1920; }
            }
            var rt = RenderTexture.GetTemporary(w, h, 24, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB);
            var camGo = new GameObject("PsauiShotCamera");
            SceneManager.MoveGameObjectToScene(camGo, sc);
            try
            {
                var cam = camGo.AddComponent<Camera>();
                cam.scene = sc; // chỉ vẽ scene này (Additive: scene khác đang mở không lọt vào ảnh)
                cam.clearFlags = CameraClearFlags.SolidColor;
                cam.backgroundColor = new Color(0.2f, 0.2f, 0.22f, 1);
                cam.orthographic = true;
                cam.cullingMask = 1 << canvas.gameObject.layer;
                cam.targetTexture = rt;
                canvas.renderMode = RenderMode.ScreenSpaceCamera;
                canvas.worldCamera = cam;
                canvas.planeDistance = 10;
                Canvas.ForceUpdateCanvases();
                cam.Render();
                WritePng(rt, w, h, outPng);
            }
            finally
            {
                RenderTexture.ReleaseTemporary(rt);
                UnityEngine.Object.DestroyImmediate(camGo);
            }
            // bằng chứng: con trực tiếp + component
            var sb = new System.Text.StringBuilder();
            sb.Append("[");
            bool first = true;
            foreach (Transform k in t)
            {
                var comps = new System.Collections.Generic.List<string>();
                foreach (var c in k.GetComponents<Component>()) if (c != null && !(c is Transform)) comps.Add(c.GetType().Name);
                if (!first) sb.Append(",");
                first = false;
                sb.Append(Json.Write(new System.Collections.Generic.Dictionary<string, object> { ["name"] = k.name, ["active"] = k.gameObject.activeSelf, ["components"] = comps.ConvertAll(x => (object)x) }));
            }
            sb.Append("]");
            return sb.ToString();
        }
    }
#else
    // game không có com.unity.ugui: chụp UI từ PSD báo cần gói (bản DLL che mã chuyển qua UguiHooks nếu project có uGUI)
    public static class Shot
    {
        const string Need = "the game has no uGUI package (com.unity.ugui): add it to Packages/manifest.json to build / capture UI from PSD";
        public static void Render(string prefabPath, string outPng, int w, int h)
        {
            if (UnityLab.UguiHooks.ShotRender != null) { UnityLab.UguiHooks.ShotRender(prefabPath, outPng, w, h); return; }
            throw new Exception(Need);
        }
        public static string RenderSceneObject(string scenePath, string objectPath, string outPng, int w, int h)
        {
            if (UnityLab.UguiHooks.ShotRenderScene != null) return UnityLab.UguiHooks.ShotRenderScene(scenePath, objectPath, outPng, w, h);
            throw new Exception(Need);
        }
    }
#endif
}
