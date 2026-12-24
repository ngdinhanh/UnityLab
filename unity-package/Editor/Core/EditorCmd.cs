// editor: thao tác nhanh trên Unity Editor (undo, redo, select, ping, frame, saveAll, reloadScene).
//   POST /editor { action: "undo" | "redo" | "select" | "ping" | "frame" | "saveAll" | "reloadScene", path?, asset?, scene?, force? }
using System;
using System.Collections.Generic;
using System.Globalization;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

namespace UnityLab
{
    internal static class EditorCmd
    {
        static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        public static Dictionary<string, object> Run(Dictionary<string, object> a)
        {
            a = a ?? new Dictionary<string, object>();
            string action = a.TryGetValue("action", out var av) && av != null ? Convert.ToString(av, Inv).Trim().ToLowerInvariant() : "";
            if (action == "") throw new Exception("action required: undo | redo | select | ping | frame | saveAll | reloadScene");
            switch (action)
            {
                case "undo":
                {
                    string name = Undo.GetCurrentGroupName();
                    Undo.PerformUndo();
                    return new Dictionary<string, object> { ["ok"] = true, ["action"] = "undo", ["group"] = name };
                }
                case "redo":
                {
                    Undo.PerformRedo();
                    return new Dictionary<string, object> { ["ok"] = true, ["action"] = "redo", ["group"] = Undo.GetCurrentGroupName() };
                }
                case "select":
                {
                    var obj = ResolveTarget(a);
                    Selection.activeObject = obj;
                    return new Dictionary<string, object> { ["ok"] = true, ["action"] = "select", ["target"] = obj.name, ["type"] = obj.GetType().Name };
                }
                case "ping":
                {
                    var obj = ResolveTarget(a);
                    EditorGUIUtility.PingObject(obj);
                    return new Dictionary<string, object> { ["ok"] = true, ["action"] = "ping", ["target"] = obj.name, ["type"] = obj.GetType().Name };
                }
                case "frame":
                {
                    if ((a.ContainsKey("path") && !string.IsNullOrWhiteSpace(Convert.ToString(a["path"], Inv))) || a.ContainsKey("asset"))
                        Selection.activeObject = ResolveTarget(a);
                    var sv = SceneView.lastActiveSceneView;
                    bool framed = sv != null && sv.FrameSelected();
                    return new Dictionary<string, object> { ["ok"] = true, ["action"] = "frame", ["framed"] = framed };
                }
                case "saveall":
                {
                    if (EditorApplication.isPlaying) throw new Exception("saveAll cannot save scenes during Play mode");
                    for (int i = 0; i < UnityEngine.SceneManagement.SceneManager.sceneCount; i++)
                    {
                        var sc = UnityEngine.SceneManagement.SceneManager.GetSceneAt(i);
                        if (sc.IsValid() && sc.isLoaded && string.IsNullOrEmpty(sc.path))
                            throw new Exception("saveAll cannot save an Untitled scene (save it manually in Unity or use edit { newScene: true, scene: \"Assets/...\" } first)");
                    }
                    AssetDatabase.SaveAssets();
                    bool scenesSaved = EditorSceneManager.SaveOpenScenes();
                    return new Dictionary<string, object> { ["ok"] = true, ["action"] = "saveAll", ["scenesSaved"] = scenesSaved };
                }
                case "reloadscene":
                {
                    string sceneArg = a.TryGetValue("scene", out var scv) && scv != null ? Convert.ToString(scv, Inv).Trim() : "";
                    bool force = a.TryGetValue("force", out var fv) && (fv is bool fb ? fb : string.Equals(Convert.ToString(fv, Inv), "true", StringComparison.OrdinalIgnoreCase));
                    return AssetSync.ReloadOpenScenes(sceneArg, force);
                }
                default:
                    throw new Exception("unknown editor action '" + action + "' (undo, redo, select, ping, frame, saveAll, reloadScene)");
            }
        }

        static UnityEngine.Object ResolveTarget(Dictionary<string, object> a)
        {
            string asset = a.TryGetValue("asset", out var asv) && asv != null ? Convert.ToString(asv, Inv).Trim() : "";
            if (asset != "")
            {
                var main = AssetDatabase.LoadMainAssetAtPath(asset);
                if (main == null) throw new Exception("asset not found: " + asset);
                return main;
            }
            string path = a.TryGetValue("path", out var pv) && pv != null ? Convert.ToString(pv, Inv).Trim() : "";
            if (path == "") throw new Exception("path or asset required");
            // Nếu chỉ định scene chưa mở (cả tên ngắn hay bỏ .unity): giữ scene mở (Additive) để GameObject trả về không bị hủy khi Dispose Target
            string sceneArg = a.TryGetValue("scene", out var scv) && scv != null ? Convert.ToString(scv, Inv).Trim() : "";
            if (sceneArg != "" && !EditorApplication.isPlaying)
            {
                string resolvedScene = Target.ResolveScenePath(sceneArg);
                if (!string.IsNullOrEmpty(resolvedScene))
                {
                    bool alreadyLoaded = false;
                    for (int i = 0; i < UnityEngine.SceneManagement.SceneManager.sceneCount; i++)
                    {
                        var sc = UnityEngine.SceneManagement.SceneManager.GetSceneAt(i);
                        if (sc.isLoaded && string.Equals(sc.path, resolvedScene, StringComparison.OrdinalIgnoreCase))
                        { alreadyLoaded = true; break; }
                    }
                    if (!alreadyLoaded && System.IO.File.Exists(resolvedScene))
                    {
                        bool onlyEmptyUntitled = UnityEngine.SceneManagement.SceneManager.sceneCount == 1;
                        if (onlyEmptyUntitled)
                        {
                            var s0 = UnityEngine.SceneManagement.SceneManager.GetSceneAt(0);
                            onlyEmptyUntitled = string.IsNullOrEmpty(s0.path) && !s0.isDirty && s0.rootCount == 0;
                        }
                        EditorSceneManager.OpenScene(resolvedScene, onlyEmptyUntitled ? OpenSceneMode.Single : OpenSceneMode.Additive);
                    }
                }
            }
            using (var t = Target.Open(a, false))
                return t.Find(path);
        }
    }
}
