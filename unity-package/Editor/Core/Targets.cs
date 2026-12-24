// Nơi chứa GameObject cho tree / get / set, và cách lưu sau khi sửa.
//   prefab: "Assets/.../X.prefab"  đọc thẳng asset; sửa qua LoadPrefabContents rồi SaveAsPrefabAsset.
//   scene:  "Assets/.../X.unity" hoặc tên scene đang mở. Đang mở: dùng luôn. Chưa mở: mở thêm (Additive), xong đóng lại.
//   không có cả hai: mọi scene đang mở (đang Play: cả DontDestroyOnLoad).
// Đường dẫn GameObject như dòng của tree: "Canvas/Panel/Item[1]" ([n]: con thứ n trong các con trùng tên, đếm từ 0).
// Luật lưu (giống bind): đang Play thì sửa object đang chạy, không lưu gì. Ngoài Play, scene đang mở mà có thay đổi chưa lưu thì từ chối
// (lưu sẽ lưu luôn việc dở của người dùng), trừ khi save = false (sửa trong bộ nhớ, để người dùng tự lưu).
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace UnityLab
{
    internal sealed class Target : IDisposable
    {
        public sealed class Section
        {
            public string Header;           // "scene Assets/Scenes/Main.unity" ...
            public Scene Scene;             // không hợp lệ với prefab
            public List<GameObject> Roots = new List<GameObject>();
            public IEnumerable<GameObject> CurrentRoots => Scene.IsValid() ? (IEnumerable<GameObject>)Scene.GetRootGameObjects() : Roots;
        }

        public readonly List<Section> Sections = new List<Section>();
        public string PrefabPath;           // khác null: đang làm trên prefab
        public bool Live;                   // đang Play: sửa object đang chạy, không lưu
        GameObject prefabContents;          // LoadPrefabContents (chỉ khi sửa)
        readonly List<Scene> openedHere = new List<Scene>();
        public bool HasTemporaryScenes => openedHere.Count > 0;

        public IEnumerable<GameObject> Roots => Sections.SelectMany(s => s.CurrentRoots);

        public static Target FromScene(Scene sc)
        {
            var t = new Target { Live = EditorApplication.isPlaying };
            t.AddScene(sc);
            return t;
        }

        public static Target Open(Dictionary<string, object> a, bool forEdit)
        {
            string prefab = Str(a, "prefab"), scene = Str(a, "scene");
            var t = new Target { Live = EditorApplication.isPlaying };
            try
            {
                if (prefab != "") t.OpenPrefab(prefab, forEdit);
                else if (scene != "") t.OpenScene(scene);
                else t.OpenLoaded();
                return t;
            }
            catch { t.Dispose(); throw; }
        }

        void OpenPrefab(string path, bool forEdit)
        {
            path = path.Replace('\\', '/');
            if (!path.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase) || AssetDatabase.LoadAssetAtPath<GameObject>(path) == null)
                throw new Exception("Prefab not found: " + path);
            PrefabPath = path;
            Live = false; // prefab là asset: sửa là lưu, kể cả lúc Play
            GameObject root;
            if (forEdit)
            {
                var stage = PrefabStageUtility.GetCurrentPrefabStage();
                if (stage != null && string.Equals((stage.assetPath ?? "").Replace('\\', '/'), path, StringComparison.OrdinalIgnoreCase) && stage.scene.isDirty)
                    throw new Exception("Prefab " + path + " is open in Prefab Mode with unsaved changes: save or discard them in Unity, then retry");
                root = prefabContents = PrefabUtility.LoadPrefabContents(path);
            }
            else root = AssetDatabase.LoadAssetAtPath<GameObject>(path);
            var s = new Section { Header = "prefab " + path };
            s.Roots.Add(root);
            Sections.Add(s);
        }

        internal static string ResolveScenePath(string nameOrPath)
        {
            if (string.IsNullOrWhiteSpace(nameOrPath)) return null;
            var loaded = FindLoadedScene(nameOrPath);
            if (loaded.IsValid()) return loaded.path;
            string path = nameOrPath.Replace('\\', '/');
            if (!path.EndsWith(".unity", StringComparison.OrdinalIgnoreCase)) path += ".unity";
            if (File.Exists(path)) return path;
            var guid = AssetDatabase.FindAssets("t:Scene " + Path.GetFileNameWithoutExtension(path))
                .FirstOrDefault(g => Path.GetFileNameWithoutExtension(AssetDatabase.GUIDToAssetPath(g)) == Path.GetFileNameWithoutExtension(path));
            return guid != null ? AssetDatabase.GUIDToAssetPath(guid) : null;
        }

        void OpenScene(string nameOrPath)
        {
            var sc = FindLoadedScene(nameOrPath);
            if (!sc.IsValid())
            {
                string path = nameOrPath.Replace('\\', '/');
                if (!path.EndsWith(".unity", StringComparison.OrdinalIgnoreCase)) path += ".unity";
                if (!File.Exists(path))
                {
                    // tên scene: tìm trong project
                    var guid = AssetDatabase.FindAssets("t:Scene " + Path.GetFileNameWithoutExtension(path))
                        .FirstOrDefault(g => Path.GetFileNameWithoutExtension(AssetDatabase.GUIDToAssetPath(g)) == Path.GetFileNameWithoutExtension(path));
                    if (guid == null) throw new Exception("Scene not found: " + nameOrPath);
                    path = AssetDatabase.GUIDToAssetPath(guid);
                    sc = FindLoadedScene(path);
                }
                if (!sc.IsValid())
                {
                    if (EditorApplication.isPlaying) throw new Exception("In Play mode: only running scenes can be read / edited (" + path + " is not open)");
                    if (OnlyEmptyUntitled())
                    {
                        // Unity không mở thêm (Additive) khi đang có scene "Untitled" chưa lưu (batchmode luôn bắt đầu như vậy):
                        // scene đó trống thì thay hẳn, không mất gì. Mở kiểu này thì để nguyên sau lệnh (không có scene nào khác để giữ).
                        sc = EditorSceneManager.OpenScene(path, OpenSceneMode.Single);
                    }
                    else
                    {
                        try { sc = EditorSceneManager.OpenScene(path, OpenSceneMode.Additive); }
                        catch (InvalidOperationException e)
                        {
                            throw new Exception("Could not open " + path + " additively: " + e.Message + " (save or close the Untitled scene in Unity, then retry)");
                        }
                        openedHere.Add(sc);
                    }
                }
            }
            AddScene(sc);
        }

        static Scene cachedDdol;
        static Target()
        {
            EditorApplication.playModeStateChanged += s =>
            {
                if (s == PlayModeStateChange.ExitingPlayMode || s == PlayModeStateChange.EnteredEditMode)
                    cachedDdol = default;
            };
        }

        void OpenLoaded()
        {
            for (int i = 0; i < SceneManager.sceneCount; i++)
            {
                var sc = SceneManager.GetSceneAt(i);
                if (sc.isLoaded) AddScene(sc);
            }
            if (EditorApplication.isPlaying)
            {
                // scene DontDestroyOnLoad: lấy 1 lần mỗi phiên Play thay vì tạo/xóa GameObject mỗi lệnh
                if (!cachedDdol.IsValid() || !cachedDdol.isLoaded)
                {
                    var probe = new GameObject("UnityLabProbe");
                    UnityEngine.Object.DontDestroyOnLoad(probe);
                    cachedDdol = probe.scene;
                    UnityEngine.Object.DestroyImmediate(probe);
                }
                if (cachedDdol.IsValid() && cachedDdol.GetRootGameObjects().Length > 0) AddScene(cachedDdol);
            }
        }

        void AddScene(Scene sc)
        {
            string label = string.IsNullOrEmpty(sc.path) ? sc.name : sc.path;
            string flags = (Live ? " (running)" : "") + (!Live && sc.isDirty ? " (unsaved)" : "") + (openedHere.Contains(sc) ? " (opened temporarily)" : "");
            var s = new Section { Header = "scene " + label + flags, Scene = sc };
            s.Roots.AddRange(sc.GetRootGameObjects());
            Sections.Add(s);
        }

        // chỉ có một scene chưa từng lưu và không có object nào (hoặc batchmode, không ai đang làm dở)
        static bool OnlyEmptyUntitled()
        {
            if (SceneManager.sceneCount != 1) return false;
            var sc = SceneManager.GetSceneAt(0);
            return string.IsNullOrEmpty(sc.path) && (Application.isBatchMode || (!sc.isDirty && sc.rootCount == 0));
        }

        static Scene FindLoadedScene(string nameOrPath)
        {
            string p = nameOrPath.Replace('\\', '/');
            for (int i = 0; i < SceneManager.sceneCount; i++)
            {
                var sc = SceneManager.GetSceneAt(i);
                if (!sc.isLoaded) continue;
                if (string.Equals(sc.path, p, StringComparison.OrdinalIgnoreCase) || string.Equals(sc.path, p + ".unity", StringComparison.OrdinalIgnoreCase) || sc.name == p)
                    return sc;
            }
            return default;
        }

        // ---------- tìm theo đường dẫn ----------

        static readonly Regex Indexed = new Regex(@"^(.*)\[(\d+)\]$");

        public GameObject Find(string path)
        {
            path = (path ?? "").Trim().Trim('/');
            if (path == "")
            {
                if (PrefabPath != null) return Sections[0].Roots[0];
                throw new Exception("path required (GameObject path as printed by tree)");
            }
            var parts = path.Split('/');
            var roots = Roots.ToList();
            // prefab: cho phép bỏ tên gốc ("Panel/Btn" thay cho "ShopPanel/Panel/Btn")
            if (PrefabPath != null && Pick(roots, parts[0]) == null)
                parts = new[] { roots[0].name }.Concat(parts).ToArray();
            var cur = Pick(roots, parts[0]);
            GameObject last = null;
            int found = 0;
            for (int i = 1; cur != null && i < parts.Length; i++) { last = cur; found = i; cur = Pick(Children(cur), parts[i]); }
            if (cur == null)
            {
                // AI hay đoán sai một đoạn của đường dẫn: chỉ đoạn sai và vài đường dẫn gần đúng nhất để gọi lại ngay, khỏi gọi tree
                string where = string.Join(", ", Sections.Select(s => s.Header));
                string at = found > 0 ? $" (\"{parts[found]}\" is not a child of {PathOf(last)})" : $" (no root object \"{parts[0]}\")";
                var close = Similar(parts[parts.Length - 1], parts.Length);
                throw new Exception("Cannot find " + path + " in " + where + at + (close.Count > 0 ? ". Closest: " + string.Join(" | ", close) : ""));
            }
            return cur;
        }

        // đường dẫn có tên gần nhất với name (khoảng cách chỉnh sửa, không phân biệt hoa thường), ưu tiên cùng độ sâu
        List<string> Similar(string name, int depth)
        {
            string want = Indexed.Match(name) is var m && m.Success ? m.Groups[1].Value : name;
            var scored = new List<(int score, string path)>();
            foreach (var r in Roots)
                foreach (var tr in r.GetComponentsInChildren<Transform>(true))
                {
                    if (scored.Count > 20000) break;
                    int d = Distance(want.ToLowerInvariant(), tr.name.ToLowerInvariant());
                    if (d > Math.Max(2, want.Length / 2) && tr.name.IndexOf(want, StringComparison.OrdinalIgnoreCase) < 0) continue;
                    string p = PathOf(tr.gameObject);
                    scored.Add((d * 10 + Math.Abs(p.Count(c => c == '/') + 1 - depth), p));
                }
            return scored.OrderBy(s => s.score).ThenBy(s => s.path.Length).Take(5).Select(s => s.path).ToList();
        }

        static int Distance(string a, string b)
        {
            var prev = new int[b.Length + 1];
            var cur = new int[b.Length + 1];
            for (int j = 0; j <= b.Length; j++) prev[j] = j;
            for (int i = 1; i <= a.Length; i++)
            {
                cur[0] = i;
                for (int j = 1; j <= b.Length; j++)
                    cur[j] = Math.Min(Math.Min(cur[j - 1] + 1, prev[j] + 1), prev[j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
                var t = prev; prev = cur; cur = t;
            }
            return prev[b.Length];
        }

        static IEnumerable<GameObject> Children(GameObject go)
        {
            foreach (Transform c in go.transform) yield return c.gameObject;
        }

        static GameObject Pick(IEnumerable<GameObject> list, string seg)
        {
            var arr = list.ToList();
            var exact = arr.FirstOrDefault(g => g.name == seg);
            if (exact != null) return exact;
            var m = Indexed.Match(seg);
            if (!m.Success) return null;
            int n = int.Parse(m.Groups[2].Value);
            var same = arr.Where(g => g.name == m.Groups[1].Value).ToList();
            return n < same.Count ? same[n] : null;
        }

        // Đường dẫn như tree in ra: thêm [n] khi có anh em trùng tên
        public static string PathOf(GameObject go)
        {
            var parts = new List<string>();
            for (var t = go.transform; t != null; t = t.parent) parts.Add(Segment(t.gameObject));
            parts.Reverse();
            return string.Join("/", parts);
        }

        public static string Segment(GameObject go)
        {
            var parent = go.transform.parent;
            int idx = 0, count = 0;
            if (parent != null)
            {
                int cc = parent.childCount;
                for (int i = 0; i < cc; i++)
                {
                    var s = parent.GetChild(i).gameObject;
                    if (s.name != go.name) continue;
                    if (s == go) idx = count;
                    count++;
                }
            }
            else if (go.scene.IsValid())
            {
                bool foundInLoaded = false;
                for (int si = 0; si < SceneManager.sceneCount; si++)
                {
                    var sc = SceneManager.GetSceneAt(si);
                    if (!sc.IsValid() || !sc.isLoaded) continue;
                    var roots = sc.GetRootGameObjects();
                    for (int i = 0; i < roots.Length; i++)
                    {
                        var s = roots[i];
                        if (s.name != go.name) continue;
                        if (s == go) { idx = count; foundInLoaded = true; }
                        count++;
                    }
                }
                if (!foundInLoaded)
                {
                    idx = 0; count = 0;
                    var roots = go.scene.GetRootGameObjects();
                    for (int i = 0; i < roots.Length; i++)
                    {
                        var s = roots[i];
                        if (s.name != go.name) continue;
                        if (s == go) idx = count;
                        count++;
                    }
                }
            }
            else count = 1;
            return count > 1 ? go.name + "[" + idx + "]" : go.name;
        }

        // ---------- lưu ----------

        // Gọi TRƯỚC khi sửa object: kiểm luật lưu của scene chứa nó.
        public void CheckEditable(GameObject go, bool save)
        {
            if (PrefabPath != null || Live || !save || Application.isBatchMode) return;
            var sc = go.scene;
            if (sc.isDirty && !openedHere.Contains(sc))
                throw new Exception("Scene " + (string.IsNullOrEmpty(sc.name) ? "Untitled (never saved)" : sc.name) + " is open with unsaved changes: save or discard them in Unity, or send save: false (edit in memory without saving)");
        }

        // -> mô tả đã lưu gì (hoặc vì sao không lưu)
        public string Save(IEnumerable<GameObject> touched, bool save)
        {
            if (PrefabPath != null)
            {
                if (!save) return "not written to disk (save: false): " + PrefabPath;
                if (NewTypes.CheckSavable(new UnityEngine.Object[] { prefabContents }) is string badPrefab) throw new Exception(badPrefab);
                PrefabUtility.SaveAsPrefabAsset(prefabContents, PrefabPath, out bool ok);
                if (!ok) throw new Exception("Could not save prefab " + PrefabPath);
                return "saved " + PrefabPath;
            }
            if (Live) return "in Play mode: only the running objects were changed (lost when Play stops)";
            var scenes = touched.Select(g => g.scene).Distinct().ToList();
            foreach (var sc in scenes) EditorSceneManager.MarkSceneDirty(sc);
            if (!save) return "not written to disk (save: false): " + string.Join(", ", scenes.Select(s => s.name));
            return SaveScenes(scenes);
        }

        // Lưu các scene có đường dẫn. Scene chưa từng lưu ("Untitled", không có đường dẫn): KHÔNG gọi SaveScene (Editor có giao diện sẽ mở hộp
        // thoại Save As và chặn luồng chính tới hết giờ chờ của lệnh) -> để trong bộ nhớ (đã đánh dấu bẩn) và nói rõ trong kết quả.
        internal static string SaveScenes(List<Scene> scenes)
        {
            var named = scenes.Where(s => !string.IsNullOrEmpty(s.path)).ToList();
            var untitled = scenes.Where(s => string.IsNullOrEmpty(s.path)).ToList();
            if (NewTypes.CheckSavable(named.SelectMany(sc => sc.GetRootGameObjects())) is string badScene) throw new Exception(badScene);

            var backups = named.Count > 1 ? new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase) : null;
            var written = new List<string>();
            if (backups != null)
            {
                foreach (var sc in named)
                    if (File.Exists(sc.path)) backups[sc.path] = File.ReadAllBytes(sc.path);
            }
            try
            {
                foreach (var sc in named)
                {
                    if (!EditorSceneManager.SaveScene(sc)) throw new Exception("Could not save scene " + sc.path);
                    written.Add(sc.path);
                }
            }
            catch (Exception ex)
            {
                if (backups != null && written.Count > 0)
                {
                    foreach (var p in written)
                    {
                        if (backups.TryGetValue(p, out var prevBytes))
                        {
                            try { File.WriteAllBytes(p, prevBytes); AssetDatabase.ImportAsset(p); }
                            catch (Exception rex) { LabDebug.Swallow("Target.SaveScenes.rollback", rex); }
                        }
                    }
                }
                throw new Exception("Atomic multi-scene save aborted (" + ex.Message + ")", ex);
            }

            var parts = new List<string>();
            if (named.Count > 0) parts.Add("saved " + string.Join(", ", named.Select(s => s.path)));
            if (untitled.Count > 0)
                parts.Add("not written to disk: " + string.Join(", ", untitled.Select(s => string.IsNullOrEmpty(s.name) ? "Untitled" : s.name)) +
                          " has never been saved (no file path); the change is in memory only. Save the scene in Unity, or create a saved scene with edit { newScene: true, scene: \"Assets/.../Name.unity\" }");
            return string.Join("; ", parts);
        }

        public void Dispose()
        {
            if (prefabContents != null) { PrefabUtility.UnloadPrefabContents(prefabContents); prefabContents = null; }
            foreach (var sc in openedHere)
                if (sc.IsValid() && sc.isLoaded) EditorSceneManager.CloseScene(sc, true); // không lưu: Save đã lưu nếu cần
            openedHere.Clear();
        }

        static string Str(Dictionary<string, object> a, string k) => a.TryGetValue(k, out var v) && v != null ? v.ToString().Trim() : "";
    }
}
