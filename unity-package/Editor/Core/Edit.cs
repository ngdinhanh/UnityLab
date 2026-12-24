// edit: sửa CẤU TRÚC scene / prefab bằng một danh sách thao tác (như viết một đoạn .tscn của Godot), thay cho việc AI tự viết Editor API
// qua eval. Chạy lần lượt; một bước lỗi thì hoàn tác cả lệnh (scene đang mở: Undo; prefab, scene mở tạm: bỏ không lưu), rồi mới lưu một lần.
//
// edit { scene? | prefab?, newScene?: true | "default" | "empty", buildSettings?: true | "first" | "only", ops?: [...], save?: true }
//   create      { path: "Canvas/Shop/Title", primitive?: "Cube" | "Sphere" | ..., collider?: false, components?: ["Image", "Button"],
//                 anchor?: "stretch" | { preset, size?, pos?, margins? }, values?: {...} | {"Image": {...}}, ui?: bool, index?: n }
//               cha phải có sẵn (hoặc vừa tạo ở bước trước); cha có RectTransform (trong Canvas), component UI, hoặc ui: true thì tạo kèm RectTransform;
//               Text tự gắn font mặc định (LegacyRuntime.ttf) dùng được ngay.
//   instantiate { prefab: "Assets/.../X.prefab", parent: "Canvas/List" | "", name?, index?, values? }   đặt prefab (giữ liên kết prefab)
//   delete      { path }
//   move        { path, parent?: "đường dẫn" | "" (gốc), index?: n, name?: "tên mới", keepWorld?: false }   chuyển / đổi thứ tự / đổi tên
//   duplicate   { path, name?, parent? }                     nhân bản (prefab con: giữ liên kết + override thuộc tính)
//   add         { path, component: "Button", values? }      thêm component
//   remove      { path, component: "Image" | "Image#1" }     gỡ component
//   set         { path, component?, values }                 như lệnh set
//   anchor      { path, preset: "top-stretch" | "center" | "stretch" | ..., pivot?: true, size?: [w, h], pos?: [x, y], margins?: [trái, dưới, phải, trên] }
//   listen      { path, event?: "onClick", target: "đường dẫn", component?: "ShopUI", method: "Buy", arg? }   nối sự kiện (persistent listener)
//   unlisten    { path, event?, method? }                    gỡ listener (theo tên hàm, hoặc tất cả)
//   unpack      { path, completely?: false }                 gỡ liên kết prefab con để sửa bên trong
//   createAsset { path: "Assets/Data/Shop.asset" | ".mat", type: "ShopConfig" (ScriptableObject) | "Material", shader?, values? }
//   set         { asset: "Assets/Data/Shop.asset", values }   sửa asset ngoài scene (Material: tên thuộc tính shader). Lỗi thì trả giá trị cũ,
//               xóa asset / thư mục vừa tạo; xong thì lưu asset (save: false thì không).
// Đường dẫn như tree ("Canvas/Panel/Item[1]"). Lưu như set: đang Play thì sửa object đang chạy, không lưu, không hoàn tác được.
// -> { ok, changes: ["1. create Canvas/Shop/Title [Image]", ...], created: [đường dẫn], saved } | { ok: false, error, done, rolledBack }
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using UnityEditor;
using UnityEditor.Animations;
using UnityEditor.Events;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.SceneManagement;

namespace UnityLab
{
    internal static class Edit
    {
        static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        sealed class Ctx
        {
            public Target T;
            public bool Save, Undo;
            public readonly HashSet<GameObject> Touched = new HashSet<GameObject>();
            public readonly List<object> Created = new List<object>();
            public readonly Dictionary<Scene, bool> WasDirty = new Dictionary<Scene, bool>();
            // asset: tạo mới (xóa nếu lệnh lỗi), sửa (bản sao để trả lại nếu lệnh lỗi) — hoàn tác theo thứ tự LIFO chính xác
            public readonly List<string> CreatedAssets = new List<string>();
            public readonly Stack<Action> UndoJournal = new Stack<Action>();
            public readonly List<string> CommitCleanupDirs = new List<string>();
            public bool NeedsSaveAssets;
            public bool FlushedAssetsToDisk;
            public readonly Dictionary<UnityEngine.Object, UnityEngine.Object> Backups = new Dictionary<UnityEngine.Object, UnityEngine.Object>();
            public readonly Dictionary<UnityEngine.Object, SerializedObject> SerializedBackups = new Dictionary<UnityEngine.Object, SerializedObject>();
            public readonly Dictionary<UnityEngine.Object, (bool wasDirty, string origName)> AssetPreState = new Dictionary<UnityEngine.Object, (bool, string)>();
            public readonly List<UnityEngine.Object> Assets = new List<UnityEngine.Object>();

            public void RecordCreatedAsset(string path)
            {
                if (!CreatedAssets.Contains(path)) CreatedAssets.Add(path);
                UndoJournal.Push(() => { try { AssetDatabase.DeleteAsset(path); } catch (Exception ex) { LabDebug.Swallow("Edit.RecordCreatedAsset", ex); } });
            }

            public void RecordCreatedFolder(string folder)
            {
                UndoJournal.Push(() =>
                {
                    try
                    {
                        if (AssetDatabase.IsValidFolder(folder) && AssetDatabase.FindAssets("", new[] { folder }).Length == 0)
                            AssetDatabase.DeleteAsset(folder);
                    }
                    catch (Exception ex) { LabDebug.Swallow("Edit.RecordCreatedFolder", ex); }
                });
            }

            public void RecordMovedAsset(string from, string to)
            {
                UndoJournal.Push(() => { try { AssetDatabase.MoveAsset(to, from); } catch (Exception ex) { LabDebug.Swallow("Edit.RecordMovedAsset", ex); } });
            }

            public void RecordRenamedAsset(string oldPath, string newPath, string oldName)
            {
                UndoJournal.Push(() =>
                {
                    try
                    {
                        string err = AssetDatabase.RenameAsset(newPath, oldName);
                        if (!string.IsNullOrEmpty(err)) AssetDatabase.MoveAsset(newPath, oldPath);
                    }
                    catch (Exception ex) { LabDebug.Swallow("Edit.RecordRenamedAsset", ex); }
                });
            }

            public void BackupMeta(string assetPath)
            {
                string metaFile = assetPath + ".meta";
                if (!System.IO.File.Exists(metaFile)) return;
                byte[] prevMeta = System.IO.File.ReadAllBytes(metaFile);
                UndoJournal.Push(() =>
                {
                    try
                    {
                        System.IO.File.WriteAllBytes(metaFile, prevMeta);
                        AssetDatabase.ImportAsset(assetPath, ImportAssetOptions.ForceUpdate);
                    }
                    catch (Exception ex) { LabDebug.Swallow("Edit.BackupMeta", ex); }
                });
            }

            public void BackupRawFile(string assetPath, bool includeMeta = false)
            {
                if (!System.IO.File.Exists(assetPath)) return;
                byte[] prevData = System.IO.File.ReadAllBytes(assetPath);
                byte[] prevMeta = includeMeta && System.IO.File.Exists(assetPath + ".meta") ? System.IO.File.ReadAllBytes(assetPath + ".meta") : null;
                UndoJournal.Push(() =>
                {
                    try
                    {
                        string dir = System.IO.Path.GetDirectoryName(assetPath);
                        if (!string.IsNullOrEmpty(dir)) System.IO.Directory.CreateDirectory(dir);
                        System.IO.File.WriteAllBytes(assetPath, prevData);
                        if (prevMeta != null) System.IO.File.WriteAllBytes(assetPath + ".meta", prevMeta);
                        AssetDatabase.ImportAsset(assetPath, ImportAssetOptions.ForceUpdate);
                    }
                    catch (Exception ex) { LabDebug.Swallow("Edit.BackupRawFile", ex); }
                });
            }

            public void BackupBeforeDelete(string asset, bool isFolder)
            {
                string metaFile = asset + ".meta";
                if (!isFolder && System.IO.File.Exists(asset))
                {
                    var fi = new System.IO.FileInfo(asset);
                    if (fi.Length <= 16 * 1024 * 1024)
                    {
                        byte[] data = System.IO.File.ReadAllBytes(asset);
                        byte[] meta = System.IO.File.Exists(metaFile) ? System.IO.File.ReadAllBytes(metaFile) : null;
                        UndoJournal.Push(() =>
                        {
                            try
                            {
                                string dir = System.IO.Path.GetDirectoryName(asset);
                                if (!string.IsNullOrEmpty(dir)) System.IO.Directory.CreateDirectory(dir);
                                System.IO.File.WriteAllBytes(asset, data);
                                if (meta != null) System.IO.File.WriteAllBytes(metaFile, meta);
                                AssetDatabase.ImportAsset(asset, ImportAssetOptions.ForceUpdate);
                            }
                            catch (Exception ex) { LabDebug.Swallow("Edit.BackupBeforeDelete.file", ex); }
                        });
                        return;
                    }
                }
                // Thư mục hoặc tệp > 16 MB: sao lưu tạm sang Library/UnityLab/edit-trash-<guid> để vẫn hoàn tác trọn vẹn khi batch lỗi
                string stageDir = System.IO.Path.Combine("Library", "UnityLab", "edit-trash-" + Guid.NewGuid().ToString("N"));
                System.IO.Directory.CreateDirectory(stageDir);
                CommitCleanupDirs.Add(stageDir);
                string stagedPayload = System.IO.Path.Combine(stageDir, "payload");
                string stagedMeta = System.IO.Path.Combine(stageDir, "payload.meta");
                if (isFolder && System.IO.Directory.Exists(asset)) CopyDirRecursive(asset, stagedPayload);
                else if (System.IO.File.Exists(asset)) System.IO.File.Copy(asset, stagedPayload, true);
                if (System.IO.File.Exists(metaFile)) System.IO.File.Copy(metaFile, stagedMeta, true);
                UndoJournal.Push(() =>
                {
                    try
                    {
                        string parent = System.IO.Path.GetDirectoryName(asset);
                        if (!string.IsNullOrEmpty(parent)) System.IO.Directory.CreateDirectory(parent);
                        if (isFolder && System.IO.Directory.Exists(stagedPayload))
                        {
                            if (System.IO.Directory.Exists(asset)) System.IO.Directory.Delete(asset, true);
                            CopyDirRecursive(stagedPayload, asset);
                        }
                        else if (System.IO.File.Exists(stagedPayload))
                        {
                            System.IO.File.Copy(stagedPayload, asset, true);
                        }
                        if (System.IO.File.Exists(stagedMeta)) System.IO.File.Copy(stagedMeta, metaFile, true);
                        AssetDatabase.ImportAsset(asset, ImportAssetOptions.ForceUpdate | ImportAssetOptions.ImportRecursive);
                    }
                    catch (Exception ex) { LabDebug.Swallow("Edit.BackupBeforeDelete.dir", ex); }
                });
            }

            public void CleanupCommitDirs()
            {
                foreach (var dir in CommitCleanupDirs)
                {
                    try { if (System.IO.Directory.Exists(dir)) System.IO.Directory.Delete(dir, true); } catch (Exception ex) { LabDebug.Swallow("Edit.CleanupCommitDirs", ex); }
                }
                CommitCleanupDirs.Clear();
            }

            static void CopyDirRecursive(string srcDir, string dstDir)
            {
                System.IO.Directory.CreateDirectory(dstDir);
                foreach (var f in System.IO.Directory.GetFiles(srcDir))
                    System.IO.File.Copy(f, System.IO.Path.Combine(dstDir, System.IO.Path.GetFileName(f)), true);
                foreach (var d in System.IO.Directory.GetDirectories(srcDir))
                    CopyDirRecursive(d, System.IO.Path.Combine(dstDir, System.IO.Path.GetFileName(d)));
            }
            // tự kiểm tham chiếu sau edit: chỉ các object / asset thực sự sửa, đối chiếu với trạng thái trước lệnh
            public readonly HashSet<GameObject> InspectedObjects = new HashSet<GameObject>();
            public readonly Dictionary<int, HashSet<string>> PreIssues = new Dictionary<int, HashSet<string>>();
            public readonly HashSet<int> CreatedObjectIds = new HashSet<int>(), CreatedComponentIds = new HashSet<int>();
            public bool HadDeleteOrRemove;
            public HashSet<string> PreSceneBroken;

            public void InspectBefore(GameObject go)
            {
                if (!Save || T.Live || go == null) return;
                InspectedObjects.Add(go);
                int id = go.GetInstanceID();
                if (!PreIssues.ContainsKey(id)) PreIssues[id] = RefCheck.SnapshotObjectKeys(go);
            }

            public void InspectNew(GameObject go, bool markCreatedGo)
            {
                if (!Save || T.Live || go == null) return;
                InspectedObjects.Add(go);
                int id = go.GetInstanceID();
                if (!PreIssues.ContainsKey(id)) PreIssues[id] = new HashSet<string>(StringComparer.Ordinal);
                if (markCreatedGo) CreatedObjectIds.Add(id);
            }

            public void InspectTreeNew(GameObject root)
            {
                if (!Save || T.Live || root == null) return;
                InspectNew(root, false);
                var tr = root.transform;
                for (int i = 0; i < tr.childCount; i++)
                    if (tr.GetChild(i) != null) InspectTreeNew(tr.GetChild(i).gameObject);
            }

            public void InspectAssetBefore(UnityEngine.Object asset)
            {
                if (!Save || T.Live || asset == null) return;
                int id = asset.GetInstanceID();
                if (!PreIssues.ContainsKey(id)) PreIssues[id] = RefCheck.SnapshotAssetKeys(asset);
            }

            public void InspectAssetNew(UnityEngine.Object asset)
            {
                if (!Save || T.Live || asset == null) return;
                PreIssues[asset.GetInstanceID()] = new HashSet<string>(StringComparer.Ordinal);
            }

            public void SnapshotBeforeDelete()
            {
                if (!Save || T.Live) return;
                HadDeleteOrRemove = true;
                if (PreSceneBroken == null) PreSceneBroken = RefCheck.SnapshotTargetBrokenKeys(T);
            }

            public void Backup(UnityEngine.Object obj)
            {
                if (obj == null || AssetPreState.ContainsKey(obj)) return;
                AssetPreState[obj] = (EditorUtility.IsDirty(obj), obj.name);
                if (obj is Material)
                {
                    try
                    {
                        var copy = UnityEngine.Object.Instantiate(obj);
                        copy.name = obj.name;
                        copy.hideFlags = HideFlags.HideAndDontSave;
                        Backups[obj] = copy;
                    }
                    catch (Exception ex) { LabDebug.Swallow("Edit.Backup.material", ex); /* không sao được: không trả lại được */ }
                }
                else
                {
                    try { SerializedBackups[obj] = new SerializedObject(obj); }
                    catch (Exception ex) { LabDebug.Swallow("Edit.Backup.serialized", ex); /* asset đặc biệt không đọc qua SerializedObject được */ }
                }
            }

            // gọi TRƯỚC khi sửa: luật lưu như set, nhớ scene có bẩn sẵn không (để hoàn tác cho sạch và không tự từ chối ở bước 2 của cùng batch)
            public void Touch(GameObject go)
            {
                if (!go.scene.IsValid() || !WasDirty.ContainsKey(go.scene))
                    T.CheckEditable(go, Save);
                if (go.scene.IsValid() && !WasDirty.ContainsKey(go.scene)) WasDirty[go.scene] = go.scene.isDirty;
                Touched.Add(go);
            }
        }

        public static Dictionary<string, object> Run(Dictionary<string, object> a)
        {
            var newSceneMode = ParseNewScene(a);
            string buildMode = ParseBuildSettings(a);
            var ops = a.TryGetValue("ops", out var ov) ? ov as List<object> : null;
            if (newSceneMode == null && buildMode == null && (ops == null || ops.Count == 0))
                throw new Exception("ops required: [ { \"op\": \"create\", \"path\": ... }, ... ]");
            ops = ops ?? new List<object>();
            bool save = !a.TryGetValue("save", out var sv) || !(sv is bool sb) || sb;
            bool strict = B(a, "strict");
            if (buildMode != null)
            {
                if (S(a, "prefab") != "" || EditorApplication.isPlaying)
                    throw new Exception("buildSettings requires a scene outside Play mode");
            }
            string newScenePath = null;
            var prevScenePaths = new List<string>();
            string prevActivePath = null;
            Scene createdScene = default;
            if (newSceneMode != null)
            {
                if (S(a, "prefab") != "") throw new Exception("newScene cannot be combined with prefab");
                if (EditorApplication.isPlaying) throw new Exception("Cannot create a new scene during Play mode");
                newScenePath = NormScenePath(S(a, "scene"));
                for (int i = 0; i < SceneManager.sceneCount; i++)
                {
                    var sc = SceneManager.GetSceneAt(i);
                    if (!sc.isLoaded) continue;
                    if (!Application.isBatchMode && sc.isDirty)
                        throw new Exception("Scene " + sc.name + " is open with unsaved changes: save or discard them in Unity before creating a new scene");
                    if (!string.IsNullOrEmpty(sc.path)) prevScenePaths.Add(sc.path);
                }
                prevActivePath = SceneManager.GetActiveScene().path;
                createdScene = EditorSceneManager.NewScene(newSceneMode.Value, NewSceneMode.Single);
            }

            using (var t = newSceneMode != null ? Target.FromScene(createdScene) : Target.Open(a, true))
            {
                var c = new Ctx { T = t, Save = save, Undo = newSceneMode == null && !t.Live && t.PrefabPath == null && !t.HasTemporaryScenes };
                int group = -1;
                if (c.Undo)
                {
                    Undo.IncrementCurrentGroup();
                    group = Undo.GetCurrentGroup();
                    Undo.SetCurrentGroupName("Bridge edit");
                }
                var done = new List<object>();
                try
                {
                    for (int i = 0; i < ops.Count; i++)
                    {
                        var op = ops[i] as Dictionary<string, object>;
                        string name = op != null ? S(op, "op") : "?";
                        try
                        {
                            if (op == null) throw new Exception("each step must be an object { \"op\": ..., ... }");
                            done.Add((i + 1) + ". " + Apply(c, name, op));
                        }
                        catch (Exception e)
                        {
                            bool rolled = !t.Live;
                            if (c.Undo)
                            {
                                Undo.RevertAllDownToGroup(group);
                                // Scene vốn sạch trước lệnh: chỉ xóa cờ isDirty trên bộ nhớ, không gọi SaveScene ghi đè .unity trên đĩa
                                foreach (var kv in c.WasDirty)
                                    RefCheck.ClearSceneDirtyIfWasClean(kv.Key, kv.Value);
                            }
                            RollbackAssets(c);
                            if (newSceneMode != null) RestorePreviousScenes(prevScenePaths, prevActivePath);
                            var err = Commands.Err("step " + (i + 1) + ": " + name + ": " + e.Message);
                            err["done"] = done;
                            err["rolledBack"] = rolled;
                            if (!rolled) err["note"] = "in Play mode: earlier steps remain on the running objects (lost when Play stops)";
                            return err;
                        }
                    }
                    var prevBuildScenes = buildMode != null ? EditorBuildSettings.scenes : null;
                    try
                    {
                        RefCheck.PostCheckDiff checkDiff = null;
                        if (save && !t.Live)
                        {
                            checkDiff = RefCheck.DiffAfterEdit(
                                c.InspectedObjects.Where(g => g != null),
                                c.Assets.Where(x => x != null),
                                c.PreIssues,
                                c.CreatedObjectIds,
                                c.CreatedComponentIds,
                                c.HadDeleteOrRemove ? t : null,
                                c.PreSceneBroken);
                            if (strict && checkDiff.NewBroken.Count > 0)
                            {
                                if (c.Undo)
                                {
                                    Undo.RevertAllDownToGroup(group);
                                    foreach (var kv in c.WasDirty)
                                        RefCheck.ClearSceneDirtyIfWasClean(kv.Key, kv.Value);
                                }
                                RollbackAssets(c);
                                if (newSceneMode != null) RestorePreviousScenes(prevScenePaths, prevActivePath);
                                var err = Commands.Err("strict check failed: " + checkDiff.NewBroken.Count + " broken reference" + (checkDiff.NewBroken.Count == 1 ? "" : "s") + " introduced by this edit");
                                err["done"] = done;
                                err["rolledBack"] = true;
                                err["broken"] = checkDiff.NewBroken.Select(x => (object)x.ToDict(false)).ToList();
                                err["warnings"] = checkDiff.ToWarningsDict("edit");
                                return err;
                            }
                        }
                        if (c.Undo) { Undo.CollapseUndoOperations(group); Undo.FlushUndoRecordObjects(); }
                        var assetPaths = c.Assets.Where(x => x != null).Select(AssetDatabase.GetAssetPath).Concat(c.CreatedAssets).Distinct().ToList();
                        if (save)
                        {
                            if (c.NeedsSaveAssets) { AssetDatabase.SaveAssets(); c.FlushedAssetsToDisk = true; }
                            else
                            {
                                foreach (var x in c.Assets.Where(x => x != null))
                                {
                                    AssetDatabase.SaveAssetIfDirty(x);
                                    c.FlushedAssetsToDisk = true;
                                }
                            }
                        }
                        // prefab / đang Play: như set. Scene: lưu mọi scene đã đụng tới (object đã xóa thì không còn để lấy scene)
                        var alive = c.Touched.Where(g => g != null).ToList();
                        string saved;
                        if (newSceneMode != null)
                        {
                            EditorSceneManager.MarkSceneDirty(createdScene);
                            if (save)
                            {
                                if (NewTypes.CheckSavable(createdScene.GetRootGameObjects()) is string badNew)
                                    throw new Exception(badNew);
                                var dir = System.IO.Path.GetDirectoryName(newScenePath);
                                if (!string.IsNullOrEmpty(dir)) System.IO.Directory.CreateDirectory(dir);
                                if (!EditorSceneManager.SaveScene(createdScene, newScenePath)) throw new Exception("Could not save scene " + newScenePath);
                                saved = "created and saved " + newScenePath;
                            }
                            else saved = "not written to disk (save: false): new scene (" + newScenePath + ")";
                        }
                        else saved = t.PrefabPath != null || t.Live ? t.Save(alive, save) : SaveScenes(c, alive);

                        if (buildMode != null)
                        {
                            if (t.PrefabPath != null || t.Live) throw new Exception("buildSettings requires a scene outside Play mode");
                            string bsPath = newScenePath ?? t.Sections.FirstOrDefault(s => s.Scene.IsValid())?.Scene.path ?? (S(a, "scene") != "" ? NormScenePath(S(a, "scene")) : SceneManager.GetActiveScene().path);
                            if (string.IsNullOrEmpty(bsPath)) throw new Exception("buildSettings requires a saved scene path (Assets/.../Name.unity)");
                            ApplyBuildSettings(bsPath.Replace('\\', '/'), buildMode);
                            saved = (saved != "" ? saved + " (in Build Settings)" : "added " + bsPath + " to Build Settings");
                        }
                        if (assetPaths.Count > 0) saved = (saved != "" ? saved + "; " : "") + (save ? "saved assets " : "assets not written to disk (save: false): ") + string.Join(", ", assetPaths);
                        c.CleanupCommitDirs();
                        var res = new Dictionary<string, object> { ["ok"] = true, ["changes"] = done, ["created"] = c.Created, ["assets"] = assetPaths, ["live"] = t.Live, ["saved"] = saved, ["undoRecorded"] = c.Undo };
                        if (checkDiff != null && checkDiff.HasAnyWarning) res["warnings"] = checkDiff.ToWarningsDict("edit");
                        return res;
                    }
                    catch (Exception e)
                    {
                        bool rolled = !t.Live;
                        if (prevBuildScenes != null) try { EditorBuildSettings.scenes = prevBuildScenes; } catch (Exception ex) { LabDebug.Swallow("Edit.Run.restoreBuildScenes", ex); }
                        if (c.Undo)
                        {
                            Undo.RevertAllDownToGroup(group);
                            foreach (var kv in c.WasDirty)
                                RefCheck.ClearSceneDirtyIfWasClean(kv.Key, kv.Value);
                        }
                        RollbackAssets(c);
                        if (newSceneMode != null) RestorePreviousScenes(prevScenePaths, prevActivePath);
                        var err = Commands.Err("save failed: " + e.Message);
                        err["done"] = done;
                        err["rolledBack"] = rolled;
                        return err;
                    }
                }
                finally
                {
                    c.CleanupCommitDirs();
                    foreach (var s in c.SerializedBackups.Values) s?.Dispose();
                    c.SerializedBackups.Clear();
                    foreach (var b in c.Backups.Values) if (b != null) UnityEngine.Object.DestroyImmediate(b);
                    c.Backups.Clear();
                }
            }
        }

        static NewSceneSetup? ParseNewScene(Dictionary<string, object> a)
        {
            if (!a.TryGetValue("newScene", out var v) || v == null) return null;
            if (v is bool b) return b ? NewSceneSetup.DefaultGameObjects : (NewSceneSetup?)null;
            string s = Convert.ToString(v, Inv).Trim();
            if (s == "" || string.Equals(s, "false", StringComparison.OrdinalIgnoreCase) || s == "0") return null;
            if (string.Equals(s, "true", StringComparison.OrdinalIgnoreCase) || s == "1" || string.Equals(s, "default", StringComparison.OrdinalIgnoreCase)) return NewSceneSetup.DefaultGameObjects;
            if (string.Equals(s, "empty", StringComparison.OrdinalIgnoreCase)) return NewSceneSetup.EmptyScene;
            throw new Exception("newScene must be true / \"default\" or \"empty\"");
        }

        static string ParseBuildSettings(Dictionary<string, object> a)
        {
            if (!a.TryGetValue("buildSettings", out var v) || v == null) return null;
            if (v is bool b) return b ? "add" : null;
            string s = Convert.ToString(v, Inv).Trim();
            if (s == "" || string.Equals(s, "false", StringComparison.OrdinalIgnoreCase) || s == "0") return null;
            if (string.Equals(s, "true", StringComparison.OrdinalIgnoreCase) || s == "1" || string.Equals(s, "add", StringComparison.OrdinalIgnoreCase)) return "add";
            if (string.Equals(s, "first", StringComparison.OrdinalIgnoreCase)) return "first";
            if (string.Equals(s, "only", StringComparison.OrdinalIgnoreCase) || string.Equals(s, "replace", StringComparison.OrdinalIgnoreCase)) return "only";
            throw new Exception("buildSettings must be true / \"add\", \"first\", or \"only\"");
        }

        static string NormScenePath(string raw)
        {
            string p = (raw ?? "").Trim().Replace('\\', '/');
            if (p == "") throw new Exception("scene path required, e.g. \"Assets/Scenes/Main.unity\"");
            if (!p.EndsWith(".unity", StringComparison.OrdinalIgnoreCase)) p += ".unity";
            return NormAssetPath(p, "scene");
        }

        static void ApplyBuildSettings(string scenePath, string mode)
        {
            if (mode == "only")
            {
                EditorBuildSettings.scenes = new[] { new EditorBuildSettingsScene(scenePath, true) };
                return;
            }
            var list = EditorBuildSettings.scenes.ToList();
            int idx = list.FindIndex(x => string.Equals((x.path ?? "").Replace('\\', '/'), scenePath, StringComparison.OrdinalIgnoreCase));
            if (mode == "first")
            {
                if (idx >= 0) list.RemoveAt(idx);
                list.Insert(0, new EditorBuildSettingsScene(scenePath, true));
            }
            else if (idx >= 0) list[idx] = new EditorBuildSettingsScene(scenePath, true);
            else list.Add(new EditorBuildSettingsScene(scenePath, true));
            EditorBuildSettings.scenes = list.ToArray();
        }

        static void RestorePreviousScenes(List<string> prevPaths, string prevActive)
        {
            bool any = false;
            foreach (var p in prevPaths)
            {
                if (!System.IO.File.Exists(p)) continue;
                try
                {
                    var sc = EditorSceneManager.OpenScene(p, any ? OpenSceneMode.Additive : OpenSceneMode.Single);
                    any = true;
                    if (p == prevActive && sc.IsValid()) SceneManager.SetActiveScene(sc);
                }
                catch (Exception ex) { LabDebug.Swallow("Edit.RestorePreviousScenes", ex); /* bỏ qua nếu không mở lại được */ }
            }
            if (!any) EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
        }

        static string SaveScenes(Ctx c, List<GameObject> alive)
        {
            if (c.WasDirty.Count == 0 && alive.Count == 0) return "";
            var scenes = c.WasDirty.Keys.Concat(alive.Select(g => g.scene)).Where(s => s.IsValid()).Distinct().ToList();
            foreach (var sc in scenes) EditorSceneManager.MarkSceneDirty(sc);
            if (!c.Save) return "not written to disk (save: false): " + string.Join(", ", scenes.Select(s => s.name));
            return Target.SaveScenes(scenes); // scene "Untitled" (chưa có đường dẫn): không lưu, không mở hộp thoại Save As
        }

        static string Apply(Ctx c, string name, Dictionary<string, object> op)
        {
            switch (name)
            {
                case "create": return Create(c, op);
                case "instantiate": return Instantiate(c, op);
                case "delete": return Delete(c, op);
                case "move": return Move(c, op);
                case "duplicate": return Duplicate(c, op);
                case "add": return Add(c, op);
                case "remove": return Remove(c, op);
                case "set": return SetValues(c, op);
                case "anchor": return Anchor(c, op);
                case "listen": return Listen(c, op);
                case "unlisten": return Unlisten(c, op);
                case "unpack": return Unpack(c, op);
                case "createAsset": return CreateAsset(c, op);
                case "savePrefab": return SavePrefab(c, op);
                case "applyOverrides": return ApplyOverrides(c, op);
                case "revertOverrides": return RevertOverrides(c, op);
                case "reorderComponent": return ReorderComponent(c, op);
                case "copyComponent": return CopyComponent(c, op);
                case "bulkSet": return BulkSet(c, op);
                case "setImport": return SetImport(c, op);
                case "moveAsset": return MoveAsset(c, op);
                case "renameAsset": return RenameAsset(c, op);
                case "copyAsset": return CopyAsset(c, op);
                case "deleteAsset": return DeleteAsset(c, op);
                case "editAnimator": return EditAnimator(c, op);
                case "editClip": return EditClip(c, op);
                case "sliceSprite": return SliceSprite(c, op);
                case "editSpriteAtlas": return EditSpriteAtlas(c, op);
                case "createPrefabVariant": return CreatePrefabVariant(c, op);
                case "editTilemap": return EditTilemap(c, op);
                default: throw new Exception("unknown op '" + name + "' (create, instantiate, delete, move, duplicate, add, remove, set, anchor, listen, unlisten, unpack, createAsset, savePrefab, applyOverrides, revertOverrides, reorderComponent, copyComponent, bulkSet, setImport, moveAsset, renameAsset, copyAsset, deleteAsset, editAnimator, editClip, sliceSprite, editSpriteAtlas, createPrefabVariant, editTilemap)");
            }
        }

        // ---------- tạo / xóa / chuyển ----------

        static bool IsUiComponent(Type x) =>
            typeof(RectTransform).IsAssignableFrom(x) || typeof(Canvas).IsAssignableFrom(x)
            || (x.Namespace != null && (x.Namespace == "UnityEngine.UI" || x.Namespace.StartsWith("UnityEngine.UI.", StringComparison.Ordinal) || x.Namespace == "TMPro"));

        static void InitDefaultComponent(Component comp)
        {
#if UNITYLAB_UGUI
            if (comp is UnityEngine.UI.Text txt && txt.font == null)
                txt.font = Inspector.BuiltinFont();
#endif
        }

        static string Create(Ctx c, Dictionary<string, object> op)
        {
            string path = S(op, "path").Trim('/');
            if (path == "") throw new Exception("path of the new object required, e.g. \"Canvas/Shop/Title\"");
            int slash = path.LastIndexOf('/');
            string parentPath = slash < 0 ? "" : path.Substring(0, slash), name = slash < 0 ? path : path.Substring(slash + 1);
            var parent = ParentOf(c, parentPath, out var scene);
            var types = (op.TryGetValue("components", out var cv) ? cv as List<object> : null)?.Select(x => ComponentType(Convert.ToString(x, Inv))).ToList() ?? new List<Type>();
            string prim = S(op, "primitive");
            bool ui = prim == "" && (B(op, "ui") || (parent != null && parent.GetComponent<RectTransform>() != null) || types.Any(IsUiComponent));
            if (parent != null) c.Touch(parent);
            else if (scene.IsValid() && !c.WasDirty.ContainsKey(scene)) c.WasDirty[scene] = scene.isDirty;
            GameObject go;
            if (prim != "")
            {
                if (!Enum.TryParse<PrimitiveType>(prim, true, out var pt))
                    throw new Exception("unknown primitive '" + prim + "' (available: " + string.Join(", ", Enum.GetNames(typeof(PrimitiveType))) + ")");
                go = GameObject.CreatePrimitive(pt);
                go.name = name;
                bool removeCol = B(op, "noCollider")
                    || (op.TryGetValue("collider", out var colVal) && (colVal is bool cb ? !cb : colVal is string cs && (string.Equals(cs, "false", StringComparison.OrdinalIgnoreCase) || cs == "0")));
                if (removeCol)
                    foreach (var col in go.GetComponents<Collider>()) UnityEngine.Object.DestroyImmediate(col);
            }
            else go = ui ? new GameObject(name, typeof(RectTransform)) : new GameObject(name);
            if (c.Undo) Undo.RegisterCreatedObjectUndo(go, "create " + name);
            if (parent != null)
            {
                go.transform.SetParent(parent.transform, false);
                go.layer = parent.layer;
            }
            else SceneManager.MoveGameObjectToScene(go, scene);
            if (op.ContainsKey("index")) go.transform.SetSiblingIndex(I(op, "index"));
            foreach (var type in types)
            {
                if (type == typeof(Transform) || type == typeof(RectTransform)) continue;
                var comp = go.AddComponent(type);
                if (comp == null) throw new Exception("could not add " + type.Name + " ([DisallowMultipleComponent] conflict / missing requirement?)");
                InitDefaultComponent(comp);
            }
            c.Touched.Add(go);
            c.InspectNew(go, true);
            if (op.TryGetValue("anchor", out var anc) && anc != null)
            {
                var ancOp = anc is string ps && ps != "" ? new Dictionary<string, object> { ["preset"] = ps }
                    : anc as Dictionary<string, object> ?? throw new Exception("anchor must be a preset string or { \"preset\": ..., \"size\"?, \"pos\"?, \"margins\"? }");
                ApplyAnchor(c, go, ancOp);
            }
            var changes = Values(c, go, op);
            string p = Target.PathOf(go);
            c.Created.Add(p);
            var comps = go.GetComponents<Component>().Where(x => x != null && !(x is Transform)).Select(x => x.GetType().Name);
            return "create " + p + " [" + string.Join(", ", comps) + "]" + More(changes);
        }

        static string Instantiate(Ctx c, Dictionary<string, object> op)
        {
            string assetPath = S(op, "prefab");
            var asset = AssetDatabase.LoadAssetAtPath<GameObject>(assetPath) ?? throw new Exception("prefab not found: " + assetPath);
            var parent = ParentOf(c, S(op, "parent").Trim('/'), out var scene);
            if (parent != null) c.Touch(parent);
            else if (scene.IsValid() && !c.WasDirty.ContainsKey(scene)) c.WasDirty[scene] = scene.isDirty;
            var go = (GameObject)(parent != null ? PrefabUtility.InstantiatePrefab(asset, parent.transform) : PrefabUtility.InstantiatePrefab(asset, scene));
            if (go == null) throw new Exception("could not instantiate prefab " + assetPath);
            if (c.Undo) Undo.RegisterCreatedObjectUndo(go, "instantiate " + asset.name);
            if (op.ContainsKey("name")) go.name = S(op, "name");
            if (op.ContainsKey("index")) go.transform.SetSiblingIndex(I(op, "index"));
            c.Touched.Add(go);
            c.InspectTreeNew(go);
            var changes = Values(c, go, op);
            string p = Target.PathOf(go);
            c.Created.Add(p);
            return "instantiate " + assetPath + " -> " + p + More(changes);
        }

        static string Delete(Ctx c, Dictionary<string, object> op)
        {
            var go = c.T.Find(S(op, "path"));
            c.SnapshotBeforeDelete();
            c.Touch(go);
            string p = Target.PathOf(go);
            if (PrefabUtility.IsPartOfPrefabInstance(go) && !PrefabUtility.IsOutermostPrefabInstanceRoot(go))
                throw new Exception(p + " is inside a nested prefab instance: unpack it first, or edit the source prefab (prefab: ...)");
            if (c.T.PrefabPath != null && go.transform.parent == null) throw new Exception("cannot delete the prefab root");
            if (c.Undo) Undo.DestroyObjectImmediate(go); else UnityEngine.Object.DestroyImmediate(go);
            return "delete " + p;
        }

        static string Move(Ctx c, Dictionary<string, object> op)
        {
            var go = c.T.Find(S(op, "path"));
            c.Touch(go);
            string before = Target.PathOf(go);
            var tr = go.transform;
            if (op.ContainsKey("parent"))
            {
                var parent = ParentOf(c, S(op, "parent").Trim('/'), out var scene);
                if (parent != null)
                {
                    c.Touch(parent);
                    for (var x = parent.transform; x != null; x = x.parent)
                        if (x == tr) throw new Exception("cannot move an object into itself / its own child");
                }
                bool keepWorld = B(op, "keepWorld");
                var rt = tr as RectTransform;
                var (lp, lr, ls) = (tr.localPosition, tr.localRotation, tr.localScale);
                var rs = rt != null ? (rt.anchorMin, rt.anchorMax, rt.pivot, rt.anchoredPosition, rt.sizeDelta) : default;
                var newParent = parent != null ? parent.transform : null;
                if (c.Undo) Undo.SetTransformParent(tr, newParent, "move " + go.name); else tr.SetParent(newParent, true);
                if (parent == null && go.scene != scene && !c.T.Live) SceneManager.MoveGameObjectToScene(go, scene);
                if (!keepWorld)
                {
                    // như kéo trong Hierarchy nhưng giữ giá trị local (UI giữ neo / kích thước), không giữ vị trí thế giới
                    if (c.Undo) Undo.RecordObject(tr, "move " + go.name);
                    tr.localPosition = lp; tr.localRotation = lr; tr.localScale = ls;
                    if (rt != null) { rt.anchorMin = rs.Item1; rt.anchorMax = rs.Item2; rt.pivot = rs.Item3; rt.anchoredPosition = rs.Item4; rt.sizeDelta = rs.Item5; }
                }
            }
            if (op.ContainsKey("index"))
            {
                if (c.Undo && tr.parent != null) Undo.RegisterChildrenOrderUndo(tr.parent, "order " + go.name);
                tr.SetSiblingIndex(I(op, "index"));
            }
            if (op.ContainsKey("name"))
            {
                if (c.Undo) Undo.RecordObject(go, "rename " + go.name);
                go.name = S(op, "name");
            }
            return "move " + before + " -> " + Target.PathOf(go);
        }

        static string Duplicate(Ctx c, Dictionary<string, object> op)
        {
            var src = c.T.Find(S(op, "path"));
            if (c.T.PrefabPath != null && src.transform.parent == null)
                throw new Exception("cannot duplicate the prefab root");
            c.Touch(src);
            Transform parent = src.transform.parent;
            Scene targetScene = src.scene;
            if (op.ContainsKey("parent"))
            {
                var pg = ParentOf(c, S(op, "parent").Trim('/'), out var sc);
                parent = pg != null ? pg.transform : null;
                if (pg != null) { c.Touch(pg); targetScene = pg.scene; }
                else if (sc.IsValid()) targetScene = sc;
            }
            GameObject go = ClonePreservingPrefabs(c, src, parent, targetScene);
            if (c.Undo) Undo.RegisterCreatedObjectUndo(go, "duplicate " + src.name);
            go.name = op.ContainsKey("name") ? S(op, "name") : src.name;
            if (parent == src.transform.parent) go.transform.SetSiblingIndex(src.transform.GetSiblingIndex() + 1);
            c.Touched.Add(go);
            c.InspectTreeNew(go);
            string p = Target.PathOf(go);
            c.Created.Add(p);
            return "duplicate " + Target.PathOf(src) + " -> " + p;
        }

        static bool HasAnyPrefabDescendant(GameObject root)
        {
            foreach (Transform ch in root.transform)
            {
                if (PrefabUtility.IsAnyPrefabInstanceRoot(ch.gameObject) || HasAnyPrefabDescendant(ch.gameObject))
                    return true;
            }
            return false;
        }

        static GameObject ClonePreservingPrefabs(Ctx c, GameObject src, Transform parent, Scene targetScene)
        {
            if (PrefabUtility.IsAnyPrefabInstanceRoot(src))
            {
                string assetPath = PrefabUtility.GetPrefabAssetPathOfNearestInstanceRoot(src);
                var prefabAsset = !string.IsNullOrEmpty(assetPath) ? AssetDatabase.LoadAssetAtPath<GameObject>(assetPath) : null;
                if (prefabAsset == null) prefabAsset = PrefabUtility.GetCorrespondingObjectFromSource(src);
                if (prefabAsset != null)
                {
                    var inst = (GameObject)(parent != null
                        ? PrefabUtility.InstantiatePrefab(prefabAsset, parent)
                        : PrefabUtility.InstantiatePrefab(prefabAsset, targetScene));
                    var mods = PrefabUtility.GetPropertyModifications(src);
                    if (mods != null && mods.Length > 0)
                    {
                        if (PrefabUtility.IsOutermostPrefabInstanceRoot(src))
                        {
                            PrefabUtility.SetPropertyModifications(inst, mods);
                        }
                        else if (!string.IsNullOrEmpty(assetPath))
                        {
                            var filtered = mods.Where(m => m != null && m.target != null &&
                                string.Equals(AssetDatabase.GetAssetPath(m.target), assetPath, StringComparison.OrdinalIgnoreCase)).ToArray();
                            if (filtered.Length > 0) PrefabUtility.SetPropertyModifications(inst, filtered);
                        }
                    }
                    inst.transform.localPosition = src.transform.localPosition;
                    inst.transform.localRotation = src.transform.localRotation;
                    inst.transform.localScale = src.transform.localScale;
                    if (inst.activeSelf != src.activeSelf) inst.SetActive(src.activeSelf);
                    PrefabUtility.RecordPrefabInstancePropertyModifications(inst);
                    return inst;
                }
            }

            if (!HasAnyPrefabDescendant(src))
            {
                var plain = UnityEngine.Object.Instantiate(src, parent, false);
                if (parent == null && targetScene.IsValid() && plain.scene != targetScene && !c.T.Live)
                    SceneManager.MoveGameObjectToScene(plain, targetScene);
                return plain;
            }

            var clone = src.transform is RectTransform
                ? new GameObject(src.name, typeof(RectTransform))
                : new GameObject(src.name);
            if (parent != null) clone.transform.SetParent(parent, false);
            else if (targetScene.IsValid() && clone.scene != targetScene && !c.T.Live)
                SceneManager.MoveGameObjectToScene(clone, targetScene);
            clone.layer = src.layer;
            clone.tag = src.tag;
            clone.SetActive(src.activeSelf);
            if (UnityEditorInternal.ComponentUtility.CopyComponent(src.transform))
                UnityEditorInternal.ComponentUtility.PasteComponentValues(clone.transform);
            foreach (var comp in src.GetComponents<Component>())
            {
                if (comp == null || comp is Transform) continue;
                if (UnityEditorInternal.ComponentUtility.CopyComponent(comp))
                    UnityEditorInternal.ComponentUtility.PasteComponentAsNew(clone);
            }
            foreach (Transform ch in src.transform)
            {
                var childClone = ClonePreservingPrefabs(c, ch.gameObject, clone.transform, targetScene);
                childClone.name = ch.gameObject.name;
            }
            return clone;
        }

        static string Unpack(Ctx c, Dictionary<string, object> op)
        {
            var go = c.T.Find(S(op, "path"));
            c.InspectBefore(go);
            c.Touch(go);
            if (!PrefabUtility.IsOutermostPrefabInstanceRoot(go)) throw new Exception(Target.PathOf(go) + " is not the root of a prefab instance");
            PrefabUtility.UnpackPrefabInstance(go, B(op, "completely") ? PrefabUnpackMode.Completely : PrefabUnpackMode.OutermostRoot,
                c.Undo ? InteractionMode.UserAction : InteractionMode.AutomatedAction);
            return "unpack " + Target.PathOf(go);
        }

        // ---------- asset ----------

        static string CreateAsset(Ctx c, Dictionary<string, object> op)
        {
            if (!c.Save) throw new Exception("createAsset writes a new file to disk and cannot run with save: false");
            string path = NormAssetPath(S(op, "path"), "path");
            if (AssetDatabase.LoadMainAssetAtPath(path) != null) throw new Exception("already exists: " + path + " (edit it with set { asset, values })");
            string type = S(op, "type");
            UnityEngine.Object obj;
            bool alreadySavedOnDisk = false;
            EnsureFolder(c, path.Substring(0, path.LastIndexOf('/')));
            if (string.Equals(type, "Material", StringComparison.OrdinalIgnoreCase))
            {
                if (!path.EndsWith(".mat", StringComparison.OrdinalIgnoreCase)) throw new Exception("material needs the .mat extension");
                string sn = S(op, "shader");
                var rp = UnityEngine.Rendering.GraphicsSettings.currentRenderPipeline;
                var sh = sn != "" ? Shader.Find(sn) ?? AssetDatabase.LoadAssetAtPath<Shader>(sn) : rp != null ? rp.defaultShader : Shader.Find("Standard");
                if (sh == null) throw new Exception("shader not found: " + (sn != "" ? sn : "default"));
                obj = new Material(sh);
            }
            else if (string.Equals(type, "AnimatorController", StringComparison.OrdinalIgnoreCase))
            {
                if (!path.EndsWith(".controller", StringComparison.OrdinalIgnoreCase)) throw new Exception("AnimatorController needs the .controller extension");
                obj = UnityEditor.Animations.AnimatorController.CreateAnimatorControllerAtPath(path);
                alreadySavedOnDisk = true;
            }
            else if (string.Equals(type, "AnimationClip", StringComparison.OrdinalIgnoreCase))
            {
                if (!path.EndsWith(".anim", StringComparison.OrdinalIgnoreCase)) throw new Exception("AnimationClip needs the .anim extension");
                obj = new AnimationClip();
            }
            else if (string.Equals(type, "RenderTexture", StringComparison.OrdinalIgnoreCase))
            {
                if (!path.EndsWith(".renderTexture", StringComparison.OrdinalIgnoreCase)) throw new Exception("RenderTexture needs the .renderTexture extension");
                int w = op.ContainsKey("width") ? I(op, "width") : 512;
                int h = op.ContainsKey("height") ? I(op, "height") : 512;
                int depth = op.ContainsKey("depth") ? I(op, "depth") : 24;
                obj = new RenderTexture(w, h, depth);
            }
            else if (string.Equals(type, "PhysicsMaterial2D", StringComparison.OrdinalIgnoreCase))
            {
                if (!path.EndsWith(".physicsMaterial2D", StringComparison.OrdinalIgnoreCase)) throw new Exception("PhysicsMaterial2D needs the .physicsMaterial2D extension");
                var pt = Type.GetType("UnityEngine.PhysicsMaterial2D, UnityEngine.Physics2DModule") ?? throw new Exception("Physics2D module is not enabled");
                obj = (UnityEngine.Object)Activator.CreateInstance(pt);
            }
            else if (string.Equals(type, "PhysicMaterial", StringComparison.OrdinalIgnoreCase) || string.Equals(type, "PhysicsMaterial", StringComparison.OrdinalIgnoreCase))
            {
                if (!path.EndsWith(".physicMaterial", StringComparison.OrdinalIgnoreCase) && !path.EndsWith(".physicsMaterial", StringComparison.OrdinalIgnoreCase))
                    throw new Exception("PhysicsMaterial needs the .physicMaterial or .physicsMaterial extension");
                var pt = Type.GetType("UnityEngine.PhysicsMaterial, UnityEngine.PhysicsModule")
                    ?? Type.GetType("UnityEngine.PhysicMaterial, UnityEngine.PhysicsModule")
                    ?? throw new Exception("Physics module is not enabled");
                obj = (UnityEngine.Object)Activator.CreateInstance(pt);
            }
            else if (string.Equals(type, "SpriteAtlas", StringComparison.OrdinalIgnoreCase))
            {
                var saType = Type.GetType("UnityEngine.U2D.SpriteAtlas, UnityEngine.CoreModule")
                    ?? Type.GetType("UnityEngine.U2D.SpriteAtlas, Unity.2D.Sprite.Runtime");
                if (saType == null) throw new Exception("SpriteAtlas type is not available in this project");
                if (!path.EndsWith(".spriteatlas", StringComparison.OrdinalIgnoreCase) && !path.EndsWith(".spriteatlasv2", StringComparison.OrdinalIgnoreCase))
                    throw new Exception("SpriteAtlas needs the .spriteatlas or .spriteatlasv2 extension");
                obj = (UnityEngine.Object)Activator.CreateInstance(saType);
            }
            else
            {
                if (!path.EndsWith(".asset", StringComparison.OrdinalIgnoreCase)) throw new Exception("ScriptableObject needs the .asset extension");
                obj = ScriptableObject.CreateInstance(ScriptableType(type));
            }
            if (!alreadySavedOnDisk) AssetDatabase.CreateAsset(obj, path);
            c.RecordCreatedAsset(path);
            c.InspectAssetNew(obj);
            if (!c.Assets.Contains(obj)) c.Assets.Add(obj);
            var changes = op.TryGetValue("values", out var vv) && vv is Dictionary<string, object> values && values.Count > 0
                ? Inspector.ApplyAssetValues(obj, values, false) : new List<object>();
            EditorUtility.SetDirty(obj);
            return "createAsset " + path + " [" + obj.GetType().Name + "]" + More(changes);
        }

        static string SavePrefab(Ctx c, Dictionary<string, object> op)
        {
            if (!c.Save) throw new Exception("savePrefab writes a file to disk and cannot run with save: false");
            var go = c.T.Find(S(op, "path"));
            string prefabPath = NormAssetPath(S(op, "prefab"), "prefab");
            if (!prefabPath.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase))
                throw new Exception("prefab path must be \"Assets/.../Name.prefab\"");
            bool existed = AssetDatabase.LoadMainAssetAtPath(prefabPath) != null || System.IO.File.Exists(prefabPath);
            if (existed) c.BackupRawFile(prefabPath, includeMeta: true);
            EnsureFolder(c, prefabPath.Substring(0, prefabPath.LastIndexOf('/')));
            c.Touch(go);
            bool connect = !op.TryGetValue("connect", out var cv) || !(cv is bool cb) || cb;
            bool ok;
            GameObject saved = connect
                ? PrefabUtility.SaveAsPrefabAssetAndConnect(go, prefabPath, c.Undo ? InteractionMode.UserAction : InteractionMode.AutomatedAction, out ok)
                : PrefabUtility.SaveAsPrefabAsset(go, prefabPath, out ok);
            if (!ok || saved == null) throw new Exception("could not save prefab to " + prefabPath);
            if (!existed) c.RecordCreatedAsset(prefabPath);
            return "savePrefab " + Target.PathOf(go) + " -> " + prefabPath + (connect ? " (connected)" : "");
        }

        static string ApplyOverrides(Ctx c, Dictionary<string, object> op)
        {
            if (!c.Save) throw new Exception("applyOverrides modifies the prefab asset on disk and cannot run with save: false");
            var go = c.T.Find(S(op, "path"));
            var root = PrefabUtility.GetOutermostPrefabInstanceRoot(go)
                ?? throw new Exception(Target.PathOf(go) + " is not part of a prefab instance");
            string prefabAssetPath = PrefabUtility.GetPrefabAssetPathOfNearestInstanceRoot(root);
            if (!string.IsNullOrEmpty(prefabAssetPath))
                c.BackupRawFile(prefabAssetPath, includeMeta: true);
            c.Touch(root);
            PrefabUtility.ApplyPrefabInstance(root, c.Undo ? InteractionMode.UserAction : InteractionMode.AutomatedAction);
            return "applyOverrides " + Target.PathOf(root) + " -> " + prefabAssetPath;
        }

        static string RevertOverrides(Ctx c, Dictionary<string, object> op)
        {
            var go = c.T.Find(S(op, "path"));
            var root = PrefabUtility.GetOutermostPrefabInstanceRoot(go)
                ?? throw new Exception(Target.PathOf(go) + " is not part of a prefab instance");
            c.Touch(root);
            PrefabUtility.RevertPrefabInstance(root, c.Undo ? InteractionMode.UserAction : InteractionMode.AutomatedAction);
            return "revertOverrides " + Target.PathOf(root);
        }

        static string ReorderComponent(Ctx c, Dictionary<string, object> op)
        {
            var go = c.T.Find(S(op, "path"));
            c.Touch(go);
            string spec = S(op, "component");
            var hits = Inspector.Pick(go, spec);
            if (hits.Count > 1) throw new Exception(Target.PathOf(go) + " has " + hits.Count + " " + spec + ": send \"" + spec + "#n\"");
            if (!(hits[0].obj is Component comp) || comp is Transform) throw new Exception("cannot reorder " + spec);
            int delta = I(op, "delta");
            if (delta == 0) return "reorderComponent " + hits[0].label + " (no change)";
            int steps = Math.Abs(delta), moved = 0;
            for (int i = 0; i < steps; i++)
            {
                bool ok = delta < 0 ? UnityEditorInternal.ComponentUtility.MoveComponentUp(comp) : UnityEditorInternal.ComponentUtility.MoveComponentDown(comp);
                if (!ok) break;
                moved++;
            }
            return "reorderComponent " + hits[0].label + " on " + Target.PathOf(go) + " by " + (delta < 0 ? -moved : moved);
        }

        static string CopyComponent(Ctx c, Dictionary<string, object> op)
        {
            var dst = c.T.Find(S(op, "path"));
            var src = c.T.Find(S(op, "from"));
            string spec = S(op, "component");
            var hits = Inspector.Pick(src, spec);
            if (hits.Count > 1) throw new Exception(Target.PathOf(src) + " has " + hits.Count + " " + spec + ": send \"" + spec + "#n\"");
            if (!(hits[0].obj is Component srcComp) || srcComp is Transform) throw new Exception("cannot copy " + spec);
            c.InspectBefore(dst);
            c.Touch(dst);
            if (!UnityEditorInternal.ComponentUtility.CopyComponent(srcComp))
                throw new Exception("failed to copy component " + hits[0].label);
            bool replace = B(op, "replace");
            var existing = replace ? dst.GetComponent(srcComp.GetType()) : null;
            if (existing != null)
            {
                if (c.Undo) Undo.RecordObject(existing, "copy " + hits[0].label);
                if (!UnityEditorInternal.ComponentUtility.PasteComponentValues(existing))
                    throw new Exception("failed to paste values onto " + Target.PathOf(dst) + "." + hits[0].label);
                return "copyComponent " + Target.PathOf(src) + "." + hits[0].label + " -> " + Target.PathOf(dst) + " (replaced)";
            }
            if (!UnityEditorInternal.ComponentUtility.PasteComponentAsNew(dst))
                throw new Exception("failed to paste component " + hits[0].label + " onto " + Target.PathOf(dst));
            return "copyComponent " + Target.PathOf(src) + "." + hits[0].label + " -> " + Target.PathOf(dst);
        }

        static string BulkSet(Ctx c, Dictionary<string, object> op)
        {
            string find = S(op, "find");
            if (find == "") throw new Exception("bulkSet requires find (name substring, \"t:Type\", \"tag:Tag\", \"layer:Layer\", \"missing\", or \"inactive\")");
            var values = op.TryGetValue("values", out var vv) ? vv as Dictionary<string, object> : null;
            if (values == null || values.Count == 0) throw new Exception("bulkSet requires values");
            string root = S(op, "root");
            string compSpec = S(op, "component");
            IEnumerable<GameObject> starts = root != "" ? new[] { c.T.Find(root) } : c.T.Roots;
            var matched = starts.SelectMany(r => r.GetComponentsInChildren<Transform>(true))
                .Select(x => x.gameObject)
                .Where(go => Inspector.MatchesFind(go, find))
                .Distinct()
                .ToList();
            if (matched.Count == 0) throw new Exception("bulkSet matched 0 objects for '" + find + "'");
            int totalChanges = 0;
            foreach (var go in matched)
            {
                c.InspectBefore(go);
                c.Touch(go);
                var ch = Inspector.ApplyValues(go, compSpec, values, c.T, c.Undo);
                totalChanges += ch.Count;
            }
            return "bulkSet '" + find + "' (" + matched.Count + " objects, " + totalChanges + " changes)";
        }

        static string SetImport(Ctx c, Dictionary<string, object> op)
        {
            if (!c.Save) throw new Exception("setImport writes .meta settings and reimports; cannot run with save: false");
            string assetPath = NormAssetPath(S(op, "asset"), "asset");
            var values = op.TryGetValue("values", out var vv) ? vv as Dictionary<string, object> : null;
            if (values == null || values.Count == 0) throw new Exception("setImport requires values");
            var imp = AssetImporter.GetAtPath(assetPath) ?? throw new Exception("no AssetImporter at " + assetPath);
            c.BackupMeta(assetPath);

            var changes = new List<object>();
            if (imp is TextureImporter ti)
            {
                foreach (var kv in values)
                {
                    switch (kv.Key)
                    {
                        case "textureType": ti.textureType = ParseEnum<TextureImporterType>(kv.Value, kv.Key); break;
                        case "spriteImportMode": ti.spriteImportMode = ParseEnum<SpriteImportMode>(kv.Value, kv.Key); break;
                        case "mipmapEnabled": ti.mipmapEnabled = AsBool(kv.Value); break;
                        case "maxTextureSize": ti.maxTextureSize = Convert.ToInt32(kv.Value, Inv); break;
                        case "filterMode": ti.filterMode = ParseEnum<FilterMode>(kv.Value, kv.Key); break;
                        case "wrapMode": ti.wrapMode = ParseEnum<TextureWrapMode>(kv.Value, kv.Key); break;
                        case "compression":
                        case "textureCompression": ti.textureCompression = ParseEnum<TextureImporterCompression>(kv.Value, kv.Key); break;
                        case "spritePixelsPerUnit": ti.spritePixelsPerUnit = Convert.ToSingle(kv.Value, Inv); break;
                        case "spriteBorder":
                        {
                            var b = kv.Value as List<object> ?? throw new Exception("spriteBorder needs [left, bottom, right, top]");
                            if (b.Count != 4) throw new Exception("spriteBorder needs [left, bottom, right, top]");
                            ti.spriteBorder = new Vector4(Convert.ToSingle(b[0], Inv), Convert.ToSingle(b[1], Inv), Convert.ToSingle(b[2], Inv), Convert.ToSingle(b[3], Inv));
                            break;
                        }
                        case "alphaIsTransparency": ti.alphaIsTransparency = AsBool(kv.Value); break;
                        case "readWrite":
                        case "isReadable": ti.isReadable = AsBool(kv.Value); break;
                        case "sRGB":
                        case "sRGBTexture": ti.sRGBTexture = AsBool(kv.Value); break;
                        case "npotScale": ti.npotScale = ParseEnum<TextureImporterNPOTScale>(kv.Value, kv.Key); break;
                        case "anisoLevel": ti.anisoLevel = Convert.ToInt32(kv.Value, Inv); break;
                        default: throw new Exception("TextureImporter: unsupported setting '" + kv.Key + "'");
                    }
                    changes.Add(kv.Key + "=" + Show(kv.Value));
                }
            }
            else if (imp is ModelImporter mi)
            {
                foreach (var kv in values)
                {
                    switch (kv.Key)
                    {
                        case "globalScale": mi.globalScale = Convert.ToSingle(kv.Value, Inv); break;
                        case "importBlendShapes": mi.importBlendShapes = AsBool(kv.Value); break;
                        case "importCameras": mi.importCameras = AsBool(kv.Value); break;
                        case "importLights": mi.importLights = AsBool(kv.Value); break;
                        case "readWrite":
                        case "isReadable": mi.isReadable = AsBool(kv.Value); break;
                        case "meshCompression": mi.meshCompression = ParseEnum<ModelImporterMeshCompression>(kv.Value, kv.Key); break;
                        case "animationType": mi.animationType = ParseEnum<ModelImporterAnimationType>(kv.Value, kv.Key); break;
                        case "generateSecondaryUV": mi.generateSecondaryUV = AsBool(kv.Value); break;
                        default: throw new Exception("ModelImporter: unsupported setting '" + kv.Key + "'");
                    }
                    changes.Add(kv.Key + "=" + Show(kv.Value));
                }
            }
            else if (imp is AudioImporter ai)
            {
                var ss = ai.defaultSampleSettings;
                bool ssDirty = false;
                foreach (var kv in values)
                {
                    switch (kv.Key)
                    {
                        case "forceToMono": ai.forceToMono = AsBool(kv.Value); break;
                        case "loadInBackground": ai.loadInBackground = AsBool(kv.Value); break;
                        case "ambisonic": ai.ambisonic = AsBool(kv.Value); break;
                        case "loadType": ss.loadType = ParseEnum<AudioClipLoadType>(kv.Value, kv.Key); ssDirty = true; break;
                        case "compressionFormat": ss.compressionFormat = ParseEnum<AudioCompressionFormat>(kv.Value, kv.Key); ssDirty = true; break;
                        case "quality": ss.quality = Convert.ToSingle(kv.Value, Inv); ssDirty = true; break;
                        default: throw new Exception("AudioImporter: unsupported setting '" + kv.Key + "'");
                    }
                    changes.Add(kv.Key + "=" + Show(kv.Value));
                }
                if (ssDirty) ai.defaultSampleSettings = ss;
            }
            else
            {
                throw new Exception("setImport does not support importer type " + imp.GetType().Name + " (supported: TextureImporter, ModelImporter, AudioImporter)");
            }
            imp.SaveAndReimport();
            return "setImport " + assetPath + " [" + imp.GetType().Name + "]" + More(changes);
        }

        static string NormAssetPath(string raw, string fieldName)
        {
            string p = (raw ?? "").Trim().Replace('\\', '/').TrimEnd('/');
            if (p == "") throw new Exception(fieldName + " is required (e.g. \"Assets/...\")");
            if (!p.StartsWith("Assets/", StringComparison.Ordinal) || p.Length <= "Assets/".Length)
                throw new Exception(fieldName + " must be inside Assets/: " + p);
            if (p.Split('/').Any(seg => seg == ".."))
                throw new Exception(fieldName + " must not contain '..': " + p);
            if (string.Equals(p, "Assets/UnityLab", StringComparison.OrdinalIgnoreCase) || p.StartsWith("Assets/UnityLab/", StringComparison.OrdinalIgnoreCase))
                throw new Exception("refused to modify UnityLab installation path: " + p);
            return p;
        }

        static string ResolveDestPath(string fromPath, string rawTo)
        {
            bool trailingSlash = (rawTo ?? "").Trim().EndsWith("/") || (rawTo ?? "").Trim().EndsWith("\\");
            string to = NormAssetPath(rawTo, "to");
            if (trailingSlash || AssetDatabase.IsValidFolder(to))
            {
                string fileName = System.IO.Path.GetFileName(fromPath);
                to = to + "/" + fileName;
            }
            return to;
        }

        static string MoveAsset(Ctx c, Dictionary<string, object> op)
        {
            if (!c.Save) throw new Exception("moveAsset modifies files on disk and cannot run with save: false");
            string fromRaw = S(op, "asset");
            if (fromRaw == "") fromRaw = S(op, "from");
            string from = NormAssetPath(fromRaw, "asset");
            if (AssetDatabase.LoadMainAssetAtPath(from) == null && !AssetDatabase.IsValidFolder(from))
                throw new Exception("asset not found: " + from);
            string to = ResolveDestPath(from, S(op, "to"));
            if (string.Equals(from, to, StringComparison.Ordinal))
                return "moveAsset " + from + " (no change)";
            int slash = to.LastIndexOf('/');
            if (slash > "Assets".Length) EnsureFolder(c, to.Substring(0, slash));
            string vErr = AssetDatabase.ValidateMoveAsset(from, to);
            if (!string.IsNullOrEmpty(vErr)) throw new Exception(vErr);
            string err = AssetDatabase.MoveAsset(from, to);
            if (!string.IsNullOrEmpty(err)) throw new Exception(err);
            c.RecordMovedAsset(from, to);
            return "moveAsset " + from + " -> " + to;
        }

        static string RenameAsset(Ctx c, Dictionary<string, object> op)
        {
            if (!c.Save) throw new Exception("renameAsset modifies files on disk and cannot run with save: false");
            string fromRaw = S(op, "asset");
            if (fromRaw == "") fromRaw = S(op, "from");
            string asset = NormAssetPath(fromRaw, "asset");
            bool isFolder = AssetDatabase.IsValidFolder(asset);
            if (!isFolder && AssetDatabase.LoadMainAssetAtPath(asset) == null)
                throw new Exception("asset not found: " + asset);
            string newName = S(op, "name").Trim();
            if (newName == "" || newName.Contains("/") || newName.Contains("\\"))
                throw new Exception("renameAsset requires a file/folder name without path separators");
            string ext = isFolder ? "" : System.IO.Path.GetExtension(asset);
            if (!isFolder && ext != "" && newName.EndsWith(ext, StringComparison.OrdinalIgnoreCase))
                newName = newName.Substring(0, newName.Length - ext.Length);
            if (newName == "") throw new Exception("renameAsset name cannot be empty");
            int slash = asset.LastIndexOf('/');
            string dir = asset.Substring(0, slash);
            string newPath = NormAssetPath(dir + "/" + newName + ext, "name");
            if (string.Equals(asset, newPath, StringComparison.Ordinal))
                return "renameAsset " + asset + " (no change)";
            string oldName = isFolder ? System.IO.Path.GetFileName(asset) : System.IO.Path.GetFileNameWithoutExtension(asset);
            string err = AssetDatabase.RenameAsset(asset, newName);
            if (!string.IsNullOrEmpty(err)) throw new Exception(err);
            c.RecordRenamedAsset(asset, newPath, oldName);
            return "renameAsset " + asset + " -> " + newPath;
        }

        static string CopyAsset(Ctx c, Dictionary<string, object> op)
        {
            if (!c.Save) throw new Exception("copyAsset writes a new file on disk and cannot run with save: false");
            string fromRaw = S(op, "asset");
            if (fromRaw == "") fromRaw = S(op, "from");
            string from = NormAssetPath(fromRaw, "asset");
            if (AssetDatabase.LoadMainAssetAtPath(from) == null && !AssetDatabase.IsValidFolder(from))
                throw new Exception("asset not found: " + from);
            string to = ResolveDestPath(from, S(op, "to"));
            if (AssetDatabase.LoadMainAssetAtPath(to) != null || AssetDatabase.IsValidFolder(to) || System.IO.File.Exists(to))
                throw new Exception("destination already exists: " + to);
            int slash = to.LastIndexOf('/');
            if (slash > "Assets".Length) EnsureFolder(c, to.Substring(0, slash));
            if (!AssetDatabase.CopyAsset(from, to))
                throw new Exception("could not copy " + from + " to " + to);
            c.RecordCreatedAsset(to);
            return "copyAsset " + from + " -> " + to;
        }

        static string DeleteAsset(Ctx c, Dictionary<string, object> op)
        {
            if (!c.Save) throw new Exception("deleteAsset removes files from disk and cannot run with save: false");
            string raw = S(op, "asset");
            if (raw == "") raw = S(op, "path");
            string asset = NormAssetPath(raw, "asset");
            bool isFolder = AssetDatabase.IsValidFolder(asset);
            if (!isFolder && AssetDatabase.LoadMainAssetAtPath(asset) == null && !System.IO.File.Exists(asset))
                throw new Exception("asset not found: " + asset);
            c.SnapshotBeforeDelete();
            c.BackupBeforeDelete(asset, isFolder);
            if (!AssetDatabase.DeleteAsset(asset))
                throw new Exception("could not delete asset: " + asset);
            return "deleteAsset " + asset;
        }

        static void BackupRawAsset(Ctx c, string assetPath)
        {
            c.BackupRawFile(assetPath, includeMeta: false);
        }

        static T LoadAssetOrSub<T>(string spec, string label) where T : UnityEngine.Object
        {
            string s = (spec ?? "").Trim().Replace('\\', '/');
            if (s == "") return null;
            string path = s, sub = null;
            int startIdx = s.StartsWith("Assets/", StringComparison.OrdinalIgnoreCase) || s.StartsWith("Packages/", StringComparison.OrdinalIgnoreCase) ? 0 : (s.Length > 2 ? 2 : 0);
            int colon = s.IndexOf(':', startIdx);
            if (colon > 0) { path = s.Substring(0, colon); sub = s.Substring(colon + 1); }
            if (sub != null)
            {
                var all = AssetDatabase.LoadAllAssetsAtPath(path);
                if (all != null)
                {
                    var hit = all.OfType<T>().FirstOrDefault(o => o != null && string.Equals(o.name, sub, StringComparison.Ordinal))
                        ?? all.OfType<T>().FirstOrDefault(o => o != null && string.Equals(o.name, sub, StringComparison.OrdinalIgnoreCase));
                    if (hit != null) return hit;
                }
                throw new Exception(label + " sub-asset '" + sub + "' not found at " + path);
            }
            var main = AssetDatabase.LoadAssetAtPath<T>(path);
            if (main != null) return main;
            var any = AssetDatabase.LoadAllAssetsAtPath(path)?.OfType<T>().FirstOrDefault(o => o != null);
            return any ?? throw new Exception(label + " not found at " + s);
        }

        static AnimatorConditionMode ParseConditionMode(string raw)
        {
            string s = (raw ?? "").Trim();
            switch (s.ToLowerInvariant())
            {
                case "if": case "true": return AnimatorConditionMode.If;
                case "ifnot": case "false": case "!": return AnimatorConditionMode.IfNot;
                case "greater": case ">": return AnimatorConditionMode.Greater;
                case "less": case "<": return AnimatorConditionMode.Less;
                case "equals": case "equal": case "==": return AnimatorConditionMode.Equals;
                case "notequal": case "notequals": case "!=": return AnimatorConditionMode.NotEqual;
                default: return ParseEnum<AnimatorConditionMode>(s, "mode");
            }
        }

        static AnimatorState FindState(AnimatorStateMachine sm, string name)
        {
            if (sm == null || string.IsNullOrEmpty(name)) return null;
            foreach (var cs in sm.states)
                if (cs.state != null && string.Equals(cs.state.name, name, StringComparison.OrdinalIgnoreCase))
                    return cs.state;
            return null;
        }

        static string EditAnimator(Ctx c, Dictionary<string, object> op)
        {
            if (!c.Save) throw new Exception("editAnimator modifies AnimatorController sub-assets on disk and cannot run with save: false");
            string assetPath = NormAssetPath(S(op, "asset"), "asset");
            var ctrl = AssetDatabase.LoadAssetAtPath<AnimatorController>(assetPath)
                ?? throw new Exception("AnimatorController not found at " + assetPath);
            BackupRawAsset(c, assetPath);

            var layers = ctrl.layers;
            int layerIdx = 0;
            if (op.TryGetValue("layer", out var lv) && lv != null)
            {
                if (lv is long ll) layerIdx = (int)ll;
                else if (lv is int lint) layerIdx = lint;
                else if (lv is double ld) layerIdx = (int)ld;
                else if (int.TryParse(Convert.ToString(lv, Inv), out int li)) layerIdx = li;
                else
                {
                    string ln = Convert.ToString(lv, Inv);
                    layerIdx = Array.FindIndex(layers, l => string.Equals(l.name, ln, StringComparison.OrdinalIgnoreCase));
                    if (layerIdx < 0) throw new Exception("Animator layer not found: " + ln);
                }
            }
            if (layerIdx < 0 || layerIdx >= layers.Length)
                throw new Exception("Animator layer index out of range: " + layerIdx + " (layers: " + layers.Length + ")");
            var sm = layers[layerIdx].stateMachine ?? throw new Exception("layer " + layerIdx + " has no stateMachine");

            var changes = new List<object>();

            if (op.TryGetValue("removeParams", out var rpv) && rpv is List<object> rpl)
            {
                foreach (var item in rpl)
                {
                    string pn = Convert.ToString(item, Inv);
                    var ps = ctrl.parameters;
                    for (int i = ps.Length - 1; i >= 0; i--)
                    {
                        if (string.Equals(ps[i].name, pn, StringComparison.OrdinalIgnoreCase))
                        {
                            ctrl.RemoveParameter(i);
                            changes.Add("-param " + pn);
                        }
                    }
                }
            }

            if (op.TryGetValue("addParams", out var apv) && apv is List<object> apl)
            {
                foreach (var item in apl)
                {
                    var pd = item as Dictionary<string, object> ?? throw new Exception("addParams entries must be objects { name, type, default? }");
                    string pn = S(pd, "name");
                    if (pn == "") throw new Exception("addParams entry requires name");
                    var pt = ParseEnum<AnimatorControllerParameterType>(pd.TryGetValue("type", out var tv) ? tv : "Bool", "type");
                    var ps = ctrl.parameters;
                    int existingIdx = Array.FindIndex(ps, p => string.Equals(p.name, pn, StringComparison.OrdinalIgnoreCase));
                    var param = new AnimatorControllerParameter { name = pn, type = pt };
                    if (pd.TryGetValue("defaultFloat", out var df)) param.defaultFloat = Convert.ToSingle(df, Inv);
                    if (pd.TryGetValue("defaultInt", out var di)) param.defaultInt = Convert.ToInt32(di, Inv);
                    if (pd.TryGetValue("defaultBool", out var db)) param.defaultBool = AsBool(db);
                    if (pd.TryGetValue("default", out var defv) && defv != null)
                    {
                        if (pt == AnimatorControllerParameterType.Float) param.defaultFloat = Convert.ToSingle(defv, Inv);
                        else if (pt == AnimatorControllerParameterType.Int) param.defaultInt = Convert.ToInt32(defv, Inv);
                        else if (pt == AnimatorControllerParameterType.Bool) param.defaultBool = AsBool(defv);
                    }
                    if (existingIdx >= 0) ctrl.RemoveParameter(existingIdx);
                    ctrl.AddParameter(param);
                    changes.Add("+param " + pn + ":" + pt);
                }
            }

            if (op.TryGetValue("removeStates", out var rsv) && rsv is List<object> rsl)
            {
                foreach (var item in rsl)
                {
                    string sn = Convert.ToString(item, Inv);
                    var st = FindState(sm, sn);
                    if (st != null) { sm.RemoveState(st); changes.Add("-state " + sn); }
                }
            }

            void ApplyStateProps(AnimatorState st, Dictionary<string, object> sd)
            {
                if (sd.TryGetValue("motion", out var mv))
                {
                    string mp = mv == null ? "" : Convert.ToString(mv, Inv).Trim();
                    if (mp == "") st.motion = null;
                    else st.motion = LoadAssetOrSub<Motion>(mp, "Motion");
                }
                if (sd.TryGetValue("speed", out var spv) && spv != null) st.speed = Convert.ToSingle(spv, Inv);
                if (sd.TryGetValue("writeDefaultValues", out var wdv) && wdv != null) st.writeDefaultValues = AsBool(wdv);
                if (sd.TryGetValue("tag", out var tgv) && tgv != null) st.tag = Convert.ToString(tgv, Inv);
                if (sd.TryGetValue("default", out var dfv) && AsBool(dfv)) sm.defaultState = st;
            }

            if (op.TryGetValue("addStates", out var asv) && asv is List<object> asl)
            {
                foreach (var item in asl)
                {
                    Dictionary<string, object> sd;
                    if (item is string strName) sd = new Dictionary<string, object> { ["name"] = strName };
                    else sd = item as Dictionary<string, object> ?? throw new Exception("addStates entries must be state names or { name, motion?, speed?, default? }");
                    string sn = S(sd, "name");
                    if (sn == "") throw new Exception("addStates entry requires name");
                    var st = FindState(sm, sn);
                    if (st == null)
                    {
                        if (sd.TryGetValue("pos", out var pv) && pv is List<object> pl && pl.Count >= 2)
                            st = sm.AddState(sn, new Vector3(Convert.ToSingle(pl[0], Inv), Convert.ToSingle(pl[1], Inv), 0f));
                        else
                            st = sm.AddState(sn);
                    }
                    ApplyStateProps(st, sd);
                    changes.Add("+state " + sn);
                }
            }

            if (op.TryGetValue("setStates", out var ssv) && ssv is List<object> ssl)
            {
                foreach (var item in ssl)
                {
                    var sd = item as Dictionary<string, object> ?? throw new Exception("setStates entries must be objects { name, motion?, speed?, default? }");
                    string sn = S(sd, "name");
                    var st = FindState(sm, sn) ?? throw new Exception("Animator state not found: " + sn);
                    ApplyStateProps(st, sd);
                    changes.Add("~state " + sn);
                }
            }

            if (op.TryGetValue("removeTransitions", out var rtv) && rtv is List<object> rtl)
            {
                foreach (var item in rtl)
                {
                    var td = item as Dictionary<string, object> ?? throw new Exception("removeTransitions entries must be { from, to }");
                    string from = S(td, "from"), to = S(td, "to");
                    bool isAny = string.Equals(from, "AnyState", StringComparison.OrdinalIgnoreCase) || string.Equals(from, "Any", StringComparison.OrdinalIgnoreCase);
                    bool isExit = string.Equals(to, "Exit", StringComparison.OrdinalIgnoreCase);
                    if (isAny)
                    {
                        foreach (var tr in sm.anyStateTransitions.ToArray())
                            if (tr != null && ((isExit && tr.isExit) || (tr.destinationState != null && string.Equals(tr.destinationState.name, to, StringComparison.OrdinalIgnoreCase))))
                            { sm.RemoveAnyStateTransition(tr); changes.Add("-tr AnyState->" + to); }
                    }
                    else
                    {
                        var src = FindState(sm, from) ?? throw new Exception("source state not found: " + from);
                        foreach (var tr in src.transitions.ToArray())
                            if (tr != null && ((isExit && tr.isExit) || (tr.destinationState != null && string.Equals(tr.destinationState.name, to, StringComparison.OrdinalIgnoreCase))))
                            { src.RemoveTransition(tr); changes.Add("-tr " + from + "->" + to); }
                    }
                }
            }

            if (op.TryGetValue("addTransitions", out var atv) && atv is List<object> atl)
            {
                foreach (var item in atl)
                {
                    var td = item as Dictionary<string, object> ?? throw new Exception("addTransitions entries must be { from, to, hasExitTime?, duration?, conditions? }");
                    string from = S(td, "from"), to = S(td, "to");
                    if (from == "" || to == "") throw new Exception("addTransitions entry requires from and to");
                    bool isAny = string.Equals(from, "AnyState", StringComparison.OrdinalIgnoreCase) || string.Equals(from, "Any", StringComparison.OrdinalIgnoreCase);
                    bool isExit = string.Equals(to, "Exit", StringComparison.OrdinalIgnoreCase);
                    AnimatorStateTransition tr;
                    if (isAny)
                    {
                        var dst = FindState(sm, to) ?? throw new Exception("destination state not found: " + to);
                        tr = sm.AddAnyStateTransition(dst);
                    }
                    else
                    {
                        var src = FindState(sm, from) ?? throw new Exception("source state not found: " + from);
                        if (isExit) tr = src.AddExitTransition();
                        else
                        {
                            var dst = FindState(sm, to) ?? throw new Exception("destination state not found: " + to);
                            tr = src.AddTransition(dst);
                        }
                    }
                    if (td.TryGetValue("hasExitTime", out var het)) tr.hasExitTime = AsBool(het);
                    if (td.TryGetValue("exitTime", out var et) && et != null) tr.exitTime = Convert.ToSingle(et, Inv);
                    if (td.TryGetValue("duration", out var dur) && dur != null) tr.duration = Convert.ToSingle(dur, Inv);
                    if (td.TryGetValue("hasFixedDuration", out var hfd)) tr.hasFixedDuration = AsBool(hfd);
                    if (td.TryGetValue("offset", out var off) && off != null) tr.offset = Convert.ToSingle(off, Inv);
                    if (td.TryGetValue("canTransitionToSelf", out var cts)) tr.canTransitionToSelf = AsBool(cts);
                    if (td.TryGetValue("conditions", out var cv) && cv is List<object> conds)
                    {
                        foreach (var ci in conds)
                        {
                            var cd = ci as Dictionary<string, object> ?? throw new Exception("transition condition must be { param, mode, threshold? }");
                            string pn = S(cd, "param");
                            if (pn == "") pn = S(cd, "parameter");
                            if (pn == "") throw new Exception("condition requires param");
                            var mode = ParseConditionMode(S(cd, "mode"));
                            float thr = cd.TryGetValue("threshold", out var thv) && thv != null ? Convert.ToSingle(thv, Inv) : 0f;
                            tr.AddCondition(mode, thr, pn);
                        }
                    }
                    changes.Add("+tr " + from + "->" + to);
                }
            }

            if (changes.Count == 0) throw new Exception("editAnimator requires at least one of addParams, removeParams, addStates, setStates, removeStates, addTransitions, removeTransitions");
            EditorUtility.SetDirty(ctrl);
            if (!c.Assets.Contains(ctrl)) c.Assets.Add(ctrl);
            c.NeedsSaveAssets = true;
            return "editAnimator " + assetPath + More(changes);
        }

        static string EditClip(Ctx c, Dictionary<string, object> op)
        {
            if (!c.Save) throw new Exception("editClip modifies AnimationClip on disk and cannot run with save: false");
            string assetPath = NormAssetPath(S(op, "asset"), "asset");
            var clip = AssetDatabase.LoadAssetAtPath<AnimationClip>(assetPath)
                ?? throw new Exception("AnimationClip not found at " + assetPath);
            BackupRawAsset(c, assetPath);

            var changes = new List<object>();

            if (op.TryGetValue("frameRate", out var frv) && frv != null)
            {
                clip.frameRate = Convert.ToSingle(frv, Inv);
                changes.Add("frameRate=" + clip.frameRate.ToString("0.##", Inv));
            }

            if (op.TryGetValue("loop", out var lpv) || op.TryGetValue("loopTime", out lpv))
            {
                var settings = AnimationUtility.GetAnimationClipSettings(clip);
                settings.loopTime = AsBool(lpv);
                AnimationUtility.SetAnimationClipSettings(clip, settings);
                changes.Add("loop=" + settings.loopTime);
            }

            if (op.TryGetValue("clearEvents", out var cev) && AsBool(cev))
            {
                AnimationUtility.SetAnimationEvents(clip, Array.Empty<AnimationEvent>());
                changes.Add("clearEvents");
            }

            if (op.TryGetValue("addEvents", out var aev) && aev is List<object> evList)
            {
                var events = AnimationUtility.GetAnimationEvents(clip).ToList();
                foreach (var item in evList)
                {
                    var ed = item as Dictionary<string, object> ?? throw new Exception("addEvents entries must be { time, function, float?, int?, string? }");
                    string fn = S(ed, "function");
                    if (fn == "") fn = S(ed, "functionName");
                    if (fn == "") throw new Exception("AnimationEvent requires function");
                    var ae = new AnimationEvent
                    {
                        time = ed.TryGetValue("time", out var tv) && tv != null ? Convert.ToSingle(tv, Inv) : 0f,
                        functionName = fn,
                    };
                    if (ed.TryGetValue("float", out var fv) && fv != null) ae.floatParameter = Convert.ToSingle(fv, Inv);
                    if (ed.TryGetValue("int", out var iv) && iv != null) ae.intParameter = Convert.ToInt32(iv, Inv);
                    if (ed.TryGetValue("string", out var sv) && sv != null) ae.stringParameter = Convert.ToString(sv, Inv);
                    events.Add(ae);
                    changes.Add("+event " + fn + "@" + ae.time.ToString("0.###", Inv) + "s");
                }
                AnimationUtility.SetAnimationEvents(clip, events.ToArray());
            }

            void ApplyFloatCurve(Dictionary<string, object> cd)
            {
                string cPath = S(cd, "path");
                string typeSpec = S(cd, "type");
                string prop = S(cd, "property");
                if (typeSpec == "" || prop == "") throw new Exception("setCurve requires type and property");
                var compType = (string.Equals(typeSpec, "GameObject", StringComparison.OrdinalIgnoreCase) || string.Equals(typeSpec, "UnityEngine.GameObject", StringComparison.OrdinalIgnoreCase))
                    ? typeof(GameObject) : ComponentType(typeSpec);
                var binding = EditorCurveBinding.FloatCurve(cPath, compType, prop);
                if (!cd.TryGetValue("keys", out var kv) || kv == null)
                {
                    AnimationUtility.SetEditorCurve(clip, binding, null);
                    changes.Add("-curve " + typeSpec + "." + prop);
                    return;
                }
                var kl = kv as List<object> ?? throw new Exception("setCurve keys must be a list of [time, value] or { time, value }");
                if (kl.Count == 0)
                {
                    AnimationUtility.SetEditorCurve(clip, binding, null);
                    changes.Add("-curve " + typeSpec + "." + prop);
                    return;
                }
                var kfs = new Keyframe[kl.Count];
                for (int i = 0; i < kl.Count; i++)
                {
                    if (kl[i] is List<object> pair && pair.Count >= 2)
                    {
                        kfs[i] = new Keyframe(Convert.ToSingle(pair[0], Inv), Convert.ToSingle(pair[1], Inv));
                    }
                    else if (kl[i] is Dictionary<string, object> kd)
                    {
                        float t = kd.TryGetValue("time", out var tv) && tv != null ? Convert.ToSingle(tv, Inv) : 0f;
                        float v = kd.TryGetValue("value", out var vv) && vv != null ? Convert.ToSingle(vv, Inv) : 0f;
                        bool hasIn = kd.TryGetValue("inTangent", out var it);
                        bool hasOut = kd.TryGetValue("outTangent", out var ot);
                        if (hasIn || hasOut)
                            kfs[i] = new Keyframe(t, v, hasIn && it != null ? Convert.ToSingle(it, Inv) : 0f, hasOut && ot != null ? Convert.ToSingle(ot, Inv) : 0f);
                        else
                            kfs[i] = new Keyframe(t, v);
                    }
                    else throw new Exception("curve key must be [time, value] or { time, value }");
                }
                AnimationUtility.SetEditorCurve(clip, binding, new AnimationCurve(kfs));
                changes.Add("curve " + typeSpec + "." + prop + "(" + kfs.Length + "k)");
            }

            if (op.TryGetValue("setCurve", out var scv) && scv is Dictionary<string, object> scd)
                ApplyFloatCurve(scd);
            if (op.TryGetValue("setCurves", out var scsv) && scsv is List<object> scsl)
                foreach (var item in scsl)
                    ApplyFloatCurve(item as Dictionary<string, object> ?? throw new Exception("setCurves entries must be objects"));

            if (op.TryGetValue("setSpriteCurve", out var spcv) && spcv is Dictionary<string, object> spcd)
            {
                string cPath = S(spcd, "path");
                var binding = EditorCurveBinding.PPtrCurve(cPath, typeof(SpriteRenderer), "m_Sprite");
                var kfs = new List<ObjectReferenceKeyframe>();
                if (spcd.TryGetValue("frames", out var fmv) && fmv is List<object> fml)
                {
                    foreach (var item in fml)
                    {
                        var fd = item as Dictionary<string, object> ?? throw new Exception("setSpriteCurve frames entries must be { time, sprite }");
                        float t = fd.TryGetValue("time", out var tv) && tv != null ? Convert.ToSingle(tv, Inv) : 0f;
                        string sp = S(fd, "sprite");
                        var sprite = sp == "" ? null : LoadAssetOrSub<Sprite>(sp, "Sprite");
                        kfs.Add(new ObjectReferenceKeyframe { time = t, value = sprite });
                    }
                }
                else if (spcd.TryGetValue("sprites", out var splv) && splv is List<object> spl)
                {
                    float fps = spcd.TryGetValue("fps", out var fpsv) && fpsv != null ? Math.Max(0.01f, Convert.ToSingle(fpsv, Inv)) : (clip.frameRate > 0 ? clip.frameRate : 12f);
                    for (int i = 0; i < spl.Count; i++)
                    {
                        string sp = Convert.ToString(spl[i], Inv);
                        var sprite = string.IsNullOrEmpty(sp) ? null : LoadAssetOrSub<Sprite>(sp, "Sprite");
                        kfs.Add(new ObjectReferenceKeyframe { time = i / fps, value = sprite });
                    }
                }
                else throw new Exception("setSpriteCurve requires frames: [{ time, sprite }] or sprites: [\"Assets/...\"]");
                AnimationUtility.SetObjectReferenceCurve(clip, binding, kfs.Count > 0 ? kfs.ToArray() : null);
                changes.Add("spriteCurve(" + kfs.Count + "f)");
            }

            if (changes.Count == 0) throw new Exception("editClip requires at least one of frameRate, loop, setCurve, setCurves, setSpriteCurve, addEvents, clearEvents");
            EditorUtility.SetDirty(clip);
            if (!c.Assets.Contains(clip)) c.Assets.Add(clip);
            c.NeedsSaveAssets = true;
            return "editClip " + assetPath + More(changes);
        }

        static TEnum ParseEnum<TEnum>(object v, string name) where TEnum : struct
        {
            if (v is long lv) return (TEnum)Enum.ToObject(typeof(TEnum), (int)lv);
            if (v is int iv) return (TEnum)Enum.ToObject(typeof(TEnum), iv);
            if (v is double d) return (TEnum)Enum.ToObject(typeof(TEnum), (int)d);
            string s = Convert.ToString(v, Inv)?.Trim() ?? "";
            if (Enum.TryParse<TEnum>(s, true, out var parsed)) return parsed;
            throw new Exception(name + ": invalid " + typeof(TEnum).Name + " '" + s + "' (available: " + string.Join(", ", Enum.GetNames(typeof(TEnum))) + ")");
        }

        static bool AsBool(object v) =>
            v is bool b ? b : v is long lv ? lv != 0 : v is int iv ? iv != 0 : v is double d ? d != 0 : v is string s && (string.Equals(s, "true", StringComparison.OrdinalIgnoreCase) || s == "1");

        static void EnsureFolder(Ctx c, string folder)
        {
            if (string.IsNullOrEmpty(folder) || AssetDatabase.IsValidFolder(folder)) return;
            int s = folder.LastIndexOf('/');
            if (s <= 0) return;
            EnsureFolder(c, folder.Substring(0, s));
            AssetDatabase.CreateFolder(folder.Substring(0, s), folder.Substring(s + 1));
            c.RecordCreatedFolder(folder);
        }

        // lệnh lỗi: trả giá trị cũ cho asset đã sửa, sau đó hoàn tác nhật ký thao tác đĩa theo đúng thứ tự ngược LIFO
        static void RollbackAssets(Ctx c)
        {
            var reflush = c.FlushedAssetsToDisk ? new List<(UnityEngine.Object obj, bool wasDirty)>() : null;
            foreach (var kv in c.SerializedBackups)
            {
                if (kv.Key != null && kv.Value != null)
                {
                    bool wasDirty = c.AssetPreState.TryGetValue(kv.Key, out var st) && st.wasDirty;
                    RefCheck.RestoreSerializedSnapshot(kv.Value, kv.Key, c.FlushedAssetsToDisk || wasDirty);
                    if (reflush != null) reflush.Add((kv.Key, wasDirty));
                }
                kv.Value?.Dispose();
            }
            c.SerializedBackups.Clear();
            foreach (var kv in c.Backups)
            {
                if (kv.Key != null && kv.Value != null)
                {
                    EditorUtility.CopySerialized(kv.Value, kv.Key);
                    bool wasDirty = false;
                    if (c.AssetPreState.TryGetValue(kv.Key, out var st))
                    {
                        kv.Key.name = st.origName;
                        wasDirty = st.wasDirty;
                    }
                    if (reflush != null) { EditorUtility.SetDirty(kv.Key); reflush.Add((kv.Key, wasDirty)); }
                    else if (!wasDirty) EditorUtility.ClearDirty(kv.Key);
                }
                if (kv.Value != null) UnityEngine.Object.DestroyImmediate(kv.Value);
            }
            c.Backups.Clear();
            if (reflush != null && reflush.Count > 0)
            {
                foreach (var (obj, wasDirty) in reflush)
                {
                    try
                    {
                        if (obj != null)
                        {
                            EditorUtility.SetDirty(obj);
                            AssetDatabase.SaveAssetIfDirty(obj);
                            if (!wasDirty) EditorUtility.ClearDirty(obj);
                        }
                    }
                    catch (Exception ex) { LabDebug.Swallow("Edit.RollbackAssets.flush", ex); }
                }
            }
            while (c.UndoJournal.Count > 0)
            {
                try { c.UndoJournal.Pop()(); } catch (Exception ex) { LabDebug.Swallow("Edit.RollbackAssets.undoJournal", ex); }
            }
            c.CleanupCommitDirs();
        }

        static Type ScriptableType(string name)
        {
            if (name == "") throw new Exception("type required (ScriptableObject class name, or \"Material\")");
            var hits = TypeCache.GetTypesDerivedFrom<ScriptableObject>()
                .Where(x => !x.IsAbstract && !x.IsGenericTypeDefinition && (string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase) || string.Equals(x.FullName, name, StringComparison.OrdinalIgnoreCase)))
                .Distinct().ToList();
            if (hits.Count > 1) hits = hits.Where(x => !(x.Namespace ?? "").StartsWith("UnityEditor")).ToList();
            if (hits.Count == 1) return hits[0];
            if (hits.Count == 0) throw new Exception("no ScriptableObject " + name + " (the class must be compiled and live in a file of the same name)");
            throw new Exception("name " + name + " is ambiguous: " + string.Join(", ", hits.Select(x => x.FullName)) + " (send the full name)");
        }

        // ---------- component / thuộc tính ----------

        static string Add(Ctx c, Dictionary<string, object> op)
        {
            var go = c.T.Find(S(op, "path"));
            c.InspectBefore(go);
            c.Touch(go);
            var type = ComponentType(S(op, "component"));
            var comp = c.Undo ? Undo.AddComponent(go, type) : go.AddComponent(type);
            if (comp == null) throw new Exception("could not add " + type.Name + " to " + Target.PathOf(go) + " (already present and [DisallowMultipleComponent]?)");
            if (c.Save && !c.T.Live) c.CreatedComponentIds.Add(comp.GetInstanceID());
            InitDefaultComponent(comp);
            var changes = op.TryGetValue("values", out var vv) && vv is Dictionary<string, object> values && values.Count > 0
                ? Inspector.ApplyValues(go, (type.FullName ?? type.Name) + "#" + (go.GetComponents(type).Length - 1), values, c.T, c.Undo) : new List<object>();
            return "add " + type.Name + " -> " + Target.PathOf(go) + More(changes);
        }

        static string Remove(Ctx c, Dictionary<string, object> op)
        {
            var go = c.T.Find(S(op, "path"));
            c.SnapshotBeforeDelete();
            c.InspectBefore(go);
            c.Touch(go);
            string spec = S(op, "component");
            var hits = Inspector.Pick(go, spec);
            if (hits.Count > 1) throw new Exception(Target.PathOf(go) + " has " + hits.Count + " " + spec + ": send \"" + spec + "#n\"");
            if (!(hits[0].obj is Component comp) || comp is Transform) throw new Exception("cannot remove " + spec);
            string label = hits[0].label;
            if (c.Undo) Undo.DestroyObjectImmediate(comp); else UnityEngine.Object.DestroyImmediate(comp);
            if (comp != null) throw new Exception("Unity did not remove " + label + " (another component requires it: [RequireComponent])");
            return "remove " + label + " from " + Target.PathOf(go);
        }

        static string SetValues(Ctx c, Dictionary<string, object> op)
        {
            if (S(op, "asset") != "")
            {
                var obj = Inspector.LoadAsset(S(op, "asset"));
                var av = op.TryGetValue("values", out var avv) ? avv as Dictionary<string, object> : null;
                if (av == null || av.Count == 0) throw new Exception("values required");
                c.InspectAssetBefore(obj);
                c.Backup(obj);
                var ach = Inspector.ApplyAssetValues(obj, av, false);
                EditorUtility.SetDirty(obj);
                if (!c.Assets.Contains(obj)) c.Assets.Add(obj);
                return "set " + S(op, "asset") + More(ach);
            }
            var go = c.T.Find(S(op, "path"));
            c.InspectBefore(go);
            c.Touch(go);
            var values = op.TryGetValue("values", out var vv) ? vv as Dictionary<string, object> : null;
            if (values == null || values.Count == 0) throw new Exception("values required");
            var changes = Inspector.ApplyValues(go, S(op, "component"), values, c.T, c.Undo);
            return "set " + Target.PathOf(go) + More(changes);
        }

        // values của create / instantiate: phẳng ({"color": ...}) hoặc theo component ({"Image": {"color": ...}, "Button": {...}})
        static List<object> Values(Ctx c, GameObject go, Dictionary<string, object> op)
        {
            if (!op.TryGetValue("values", out var vv) || !(vv is Dictionary<string, object> values) || values.Count == 0) return new List<object>();
            bool byComponent = values.All(kv => kv.Value is Dictionary<string, object> && HasComponent(go, kv.Key));
            if (!byComponent) return Inspector.ApplyValues(go, "", values, c.T, c.Undo);
            var all = new List<object>();
            foreach (var kv in values) all.AddRange(Inspector.ApplyValues(go, kv.Key, (Dictionary<string, object>)kv.Value, c.T, c.Undo));
            return all;
        }

        static bool HasComponent(GameObject go, string spec)
        {
            try { return Inspector.Pick(go, spec).Count > 0; } catch (Exception ex) { LabDebug.Swallow("Edit.HasComponent", ex); return false; }
        }

        // ---------- neo UI ----------

        static readonly Dictionary<string, Vector4> Presets = new Dictionary<string, Vector4>(StringComparer.OrdinalIgnoreCase)
        {
            // (minX, maxX, minY, maxY)
            ["top-left"] = new Vector4(0, 0, 1, 1), ["top-center"] = new Vector4(.5f, .5f, 1, 1), ["top"] = new Vector4(.5f, .5f, 1, 1), ["top-right"] = new Vector4(1, 1, 1, 1),
            ["middle-left"] = new Vector4(0, 0, .5f, .5f), ["left"] = new Vector4(0, 0, .5f, .5f), ["center"] = new Vector4(.5f, .5f, .5f, .5f), ["middle"] = new Vector4(.5f, .5f, .5f, .5f),
            ["middle-right"] = new Vector4(1, 1, .5f, .5f), ["right"] = new Vector4(1, 1, .5f, .5f),
            ["bottom-left"] = new Vector4(0, 0, 0, 0), ["bottom-center"] = new Vector4(.5f, .5f, 0, 0), ["bottom"] = new Vector4(.5f, .5f, 0, 0), ["bottom-right"] = new Vector4(1, 1, 0, 0),
            ["top-stretch"] = new Vector4(0, 1, 1, 1), ["middle-stretch"] = new Vector4(0, 1, .5f, .5f), ["bottom-stretch"] = new Vector4(0, 1, 0, 0),
            ["stretch-left"] = new Vector4(0, 0, 0, 1), ["left-stretch"] = new Vector4(0, 0, 0, 1), ["stretch-center"] = new Vector4(.5f, .5f, 0, 1), ["center-stretch"] = new Vector4(.5f, .5f, 0, 1),
            ["stretch-right"] = new Vector4(1, 1, 0, 1), ["right-stretch"] = new Vector4(1, 1, 0, 1),
            ["stretch"] = new Vector4(0, 1, 0, 1), ["fill"] = new Vector4(0, 1, 0, 1),
        };

        static string Anchor(Ctx c, Dictionary<string, object> op)
        {
            var go = c.T.Find(S(op, "path"));
            c.Touch(go);
            return ApplyAnchor(c, go, op);
        }

        static string ApplyAnchor(Ctx c, GameObject go, Dictionary<string, object> op)
        {
            var rt = go.GetComponent<RectTransform>() ?? throw new Exception(Target.PathOf(go) + " has no RectTransform (not under a Canvas?)");
            string preset = S(op, "preset");
            if (!Presets.TryGetValue(preset, out var p))
                throw new Exception("unknown preset '" + preset + "' (available: " + string.Join(", ", Presets.Keys) + ")");
            if (c.Undo) Undo.RecordObject(rt, "anchor " + go.name);
            var size = rt.rect.size;
            var want = op.ContainsKey("size") ? F2(op["size"], "size") : size;
            var pos = op.ContainsKey("pos") ? F2(op["pos"], "pos") : Vector2.zero;
            var m = Margins(op); // trái, dưới, phải, trên
            bool stretchX = p.x != p.y, stretchY = p.z != p.w;
            rt.anchorMin = new Vector2(p.x, p.z);
            rt.anchorMax = new Vector2(p.y, p.w);
            if (!op.TryGetValue("pivot", out var pv) || !(pv is bool pb) || pb)
                rt.pivot = new Vector2(stretchX ? .5f : p.x, stretchY ? .5f : p.z);
            // trục giãn: mép cách cha theo margins; trục không giãn: kích thước size (mặc định giữ nguyên), vị trí pos tính từ điểm neo
            var piv = rt.pivot;
            float sx = stretchX ? -(m[0] + m[2]) : want.x, sy = stretchY ? -(m[1] + m[3]) : want.y;
            float px = stretchX ? m[0] + sx * piv.x : pos.x, py = stretchY ? m[1] + sy * piv.y : pos.y;
            rt.sizeDelta = new Vector2(sx, sy);
            rt.anchoredPosition = new Vector2(px, py);
            return "anchor " + Target.PathOf(go) + " " + preset + " (sizeDelta " + Fmt(rt.sizeDelta) + ", anchoredPosition " + Fmt(rt.anchoredPosition) + ")";
        }

        static float[] Margins(Dictionary<string, object> op)
        {
            if (op.TryGetValue("margin", out var one) && one != null) { float v = Convert.ToSingle(one, Inv); return new[] { v, v, v, v }; }
            if (!op.TryGetValue("margins", out var mv) || !(mv is List<object> l)) return new float[4];
            if (l.Count != 4) throw new Exception("margins needs [left, bottom, right, top]");
            return l.Select(x => Convert.ToSingle(x, Inv)).ToArray();
        }

        // ---------- sự kiện (UnityEvent) ----------

        static string Listen(Ctx c, Dictionary<string, object> op)
        {
            var go = c.T.Find(S(op, "path"));
            c.InspectBefore(go);
            c.Touch(go);
            var (owner, ev, evName) = FindEvent(go, S(op, "event"));
            var targetGo = c.T.Find(S(op, "target"));
            string method = S(op, "method");
            if (method == "") throw new Exception("method required (name of a public method returning void)");
            bool hasArg = op.TryGetValue("arg", out var arg);
            var evArg = EventArg(ev.GetType());
            var objs = S(op, "component") != "" ? Inspector.Pick(targetGo, S(op, "component")).Select(x => x.obj).ToList()
                : new List<UnityEngine.Object> { targetGo }.Concat(targetGo.GetComponents<Component>().Where(x => x != null)).ToList();
            var tried = new List<string>();
            foreach (var obj in objs)
                foreach (var m in obj.GetType().GetMethods(BindingFlags.Instance | BindingFlags.Public).Where(x => x.Name == method && x.ReturnType == typeof(void) && !x.IsGenericMethod))
                {
                    var ps = m.GetParameters();
                    tried.Add(obj.GetType().Name + "." + m.Name + "(" + string.Join(", ", ps.Select(x => x.ParameterType.Name)) + ")");
                    if (c.Undo) Undo.RecordObject(owner, "listen " + evName);
                    if (hasArg)
                    {
                        if (ps.Length != 1) continue;
                        if (!AddStatic(ev, obj, m, ps[0].ParameterType, arg, c.T)) continue;
                        return Done(owner, ev, evName, obj, m, "(" + Show(arg) + ")");
                    }
                    if (ps.Length == 0)
                    {
                        UnityEventTools.AddVoidPersistentListener(ev, (UnityAction)Delegate.CreateDelegate(typeof(UnityAction), obj, m));
                        return Done(owner, ev, evName, obj, m, "()");
                    }
                    if (ps.Length == 1 && evArg != null && (evArg.IsValueType ? ps[0].ParameterType == evArg : ps[0].ParameterType.IsAssignableFrom(evArg)))
                    {
                        // nhận giá trị của sự kiện (Toggle.onValueChanged -> SetX(bool))
                        var del = Delegate.CreateDelegate(typeof(UnityAction<>).MakeGenericType(evArg), obj, m);
                        var add = typeof(UnityEventTools).GetMethods(BindingFlags.Public | BindingFlags.Static)
                            .First(x => x.Name == "AddPersistentListener" && x.IsGenericMethodDefinition && x.GetGenericArguments().Length == 1);
                        add.MakeGenericMethod(evArg).Invoke(null, new object[] { ev, del });
                        return Done(owner, ev, evName, obj, m, "(event value)");
                    }
                }
            throw new Exception("no public void " + method + " matching " + evName + (hasArg ? " + arg" : "") + " on " + Target.PathOf(targetGo) +
                (tried.Count > 0 ? " (found: " + string.Join(", ", tried.Distinct()) + ")" : "") +
                " · without arg: a parameterless method" + (evArg != null ? " or one taking " + evArg.Name : "") + "; with arg: a method with one int / float / string / bool / Object parameter");
        }

        static string Done(Component owner, UnityEventBase ev, string evName, UnityEngine.Object target, MethodInfo m, string how)
        {
            EditorUtility.SetDirty(owner);
            return "listen " + Target.PathOf(owner.gameObject) + "." + evName + " -> " + target.GetType().Name + "." + m.Name + how + " (" + ev.GetPersistentEventCount() + " listener)";
        }

        static bool AddStatic(UnityEventBase ev, UnityEngine.Object target, MethodInfo m, Type pt, object arg, Target t)
        {
            try
            {
                if (pt == typeof(int))
                {
                    if (arg is bool) return false;
                    int iv = Convert.ToInt32(arg, Inv);
                    UnityEventTools.AddIntPersistentListener(ev, (UnityAction<int>)Delegate.CreateDelegate(typeof(UnityAction<int>), target, m), iv);
                    return true;
                }
                if (pt == typeof(float))
                {
                    if (arg is bool) return false;
                    float fv = Convert.ToSingle(arg, Inv);
                    UnityEventTools.AddFloatPersistentListener(ev, (UnityAction<float>)Delegate.CreateDelegate(typeof(UnityAction<float>), target, m), fv);
                    return true;
                }
                if (pt == typeof(string))
                {
                    UnityEventTools.AddStringPersistentListener(ev, (UnityAction<string>)Delegate.CreateDelegate(typeof(UnityAction<string>), target, m), Convert.ToString(arg, Inv));
                    return true;
                }
                if (pt == typeof(bool))
                {
                    bool bv;
                    if (arg is bool b) bv = b;
                    else
                    {
                        string bs = Convert.ToString(arg, Inv)?.Trim() ?? "";
                        if (bs.Equals("true", StringComparison.OrdinalIgnoreCase) || bs == "1") bv = true;
                        else if (bs.Equals("false", StringComparison.OrdinalIgnoreCase) || bs == "0") bv = false;
                        else return false;
                    }
                    UnityEventTools.AddBoolPersistentListener(ev, (UnityAction<bool>)Delegate.CreateDelegate(typeof(UnityAction<bool>), target, m), bv);
                    return true;
                }
                if (typeof(UnityEngine.Object).IsAssignableFrom(pt))
                {
                    var value = ObjectArg(arg, pt, t);
                    var del = Delegate.CreateDelegate(typeof(UnityAction<>).MakeGenericType(pt), target, m);
                    var add = typeof(UnityEventTools).GetMethod("AddObjectPersistentListener", BindingFlags.Public | BindingFlags.Static);
                    add.MakeGenericMethod(pt).Invoke(null, new object[] { ev, del, value });
                    return true;
                }
                return false;
            }
            catch (FormatException) { return false; }
            catch (InvalidCastException) { return false; }
            catch (OverflowException) { return false; }
        }

        // arg cho hàm nhận Object: "go:Canvas/Panel" (GameObject hoặc component đúng kiểu trên nó), "Assets/...", null
        static UnityEngine.Object ObjectArg(object arg, Type pt, Target t)
        {
            string s = arg as string;
            if (string.IsNullOrEmpty(s) || s == "null") return null;
            if (s.StartsWith("go:"))
            {
                var go = t.Find(s.Substring(3));
                if (pt.IsAssignableFrom(typeof(GameObject))) return go;
                return go.GetComponent(pt) ?? throw new Exception(s + " has no " + pt.Name);
            }
            return AssetDatabase.LoadAssetAtPath(s, pt) ?? throw new Exception("no " + pt.Name + " asset at " + s);
        }

        static string Unlisten(Ctx c, Dictionary<string, object> op)
        {
            var go = c.T.Find(S(op, "path"));
            c.InspectBefore(go);
            c.Touch(go);
            var (owner, ev, evName) = FindEvent(go, S(op, "event"));
            string method = S(op, "method");
            if (c.Undo) Undo.RecordObject(owner, "unlisten " + evName);
            int n = 0;
            for (int i = ev.GetPersistentEventCount() - 1; i >= 0; i--)
            {
                if (method != "" && ev.GetPersistentMethodName(i) != method) continue;
                UnityEventTools.RemovePersistentListener(ev, i);
                n++;
            }
            if (n == 0 && method != "") throw new Exception(evName + " has no listener " + method);
            EditorUtility.SetDirty(owner);
            return "unlisten " + Target.PathOf(go) + "." + evName + ": removed " + n;
        }

        // UnityEvent trên các component của go: theo tên (onClick, m_OnClick, onValueChanged...), bỏ trống thì cái đầu tiên (Button.onClick trước)
        static (Component owner, UnityEventBase ev, string name) FindEvent(GameObject go, string name)
        {
            var found = new List<(Component, UnityEventBase, string)>();
            foreach (var comp in go.GetComponents<Component>())
            {
                if (comp == null) continue;
                for (var type = comp.GetType(); type != null && type != typeof(Component); type = type.BaseType)
                {
                    foreach (var f in type.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                        if (typeof(UnityEventBase).IsAssignableFrom(f.FieldType) && f.GetValue(comp) is UnityEventBase e) found.Add((comp, e, comp.GetType().Name + "." + Clean(f.Name)));
                    foreach (var p in type.GetProperties(BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly))
                        if (typeof(UnityEventBase).IsAssignableFrom(p.PropertyType) && p.GetIndexParameters().Length == 0 && p.CanRead && p.GetValue(comp) is UnityEventBase e) found.Add((comp, e, comp.GetType().Name + "." + Clean(p.Name)));
                }
            }
            var distinct = found.GroupBy(x => x.Item2).Select(g => g.First()).ToList();
            if (distinct.Count == 0) throw new Exception(Target.PathOf(go) + " has no UnityEvent (Button.onClick, Toggle.onValueChanged...)");
            if (name == "") return distinct.OrderBy(x => x.Item3.EndsWith(".onClick") ? 0 : 1).First();
            string want = Clean(name);
            var hit = distinct.Where(x => string.Equals(x.Item3.Substring(x.Item3.IndexOf('.') + 1), want, StringComparison.OrdinalIgnoreCase)
                                       || string.Equals(x.Item3, name, StringComparison.OrdinalIgnoreCase)).ToList();
            if (hit.Count == 0) throw new Exception(Target.PathOf(go) + " has no event " + name + " (available: " + string.Join(", ", distinct.Select(x => x.Item3)) + ")");
            if (hit.Count > 1) throw new Exception("event " + name + " exists on several components: " + string.Join(", ", hit.Select(x => x.Item3)) + " (send \"Type.name\")");
            return hit[0];
        }

        // m_OnClick -> onClick
        static string Clean(string n)
        {
            if (n.StartsWith("m_") && n.Length > 2) n = n.Substring(2);
            return n.Length > 0 ? char.ToLowerInvariant(n[0]) + n.Substring(1) : n;
        }

        // UnityEvent<T> -> T (null với UnityEvent không tham số / nhiều tham số)
        static Type EventArg(Type t)
        {
            for (var x = t; x != null; x = x.BaseType)
                if (x.IsGenericType && x.GetGenericTypeDefinition() == typeof(UnityEvent<>)) return x.GetGenericArguments()[0];
            return null;
        }

        // ---------- tiện ích ----------

        // cha theo đường dẫn ("" = gốc). Prefab: "" là gốc của prefab (prefab chỉ có một gốc). Scene: object gốc vào scene đang chọn
        // (scene đưa vào, hoặc scene active nếu nằm trong các scene đang làm, không thì scene đầu tiên).
        static GameObject ParentOf(Ctx c, string parentPath, out Scene scene)
        {
            scene = default;
            if (parentPath != "") return c.T.Find(parentPath);
            if (c.T.PrefabPath != null) return c.T.Sections[0].Roots[0];
            var scenes = c.T.Sections.Where(s => s.Scene.IsValid()).Select(s => s.Scene).ToList();
            if (scenes.Count == 0) throw new Exception("no scene to place a root object in");
            var active = SceneManager.GetActiveScene();
            scene = scenes.Contains(active) ? active : scenes[0];
            // luật lưu như CheckEditable: scene có thay đổi chưa lưu của người dùng thì không lưu đè (Editor có giao diện)
            if (c.Save && !c.T.Live && !Application.isBatchMode && scene.isDirty && !c.WasDirty.ContainsKey(scene))
                throw new Exception("Scene " + scene.name + " is open with unsaved changes: save or discard them in Unity, or send save: false");
            if (!c.WasDirty.ContainsKey(scene)) c.WasDirty[scene] = scene.isDirty;
            return null;
        }

        // ---------- 4 op mới: sliceSprite, editSpriteAtlas, createPrefabVariant, editTilemap ----------

        static string SliceSprite(Ctx c, Dictionary<string, object> op)
        {
            if (!c.Save) throw new Exception("sliceSprite modifies importer settings on disk and cannot run with save: false");
            string assetPath = NormAssetPath(S(op, "asset"), "asset");
            var imp = AssetImporter.GetAtPath(assetPath) as TextureImporter
                ?? throw new Exception("sliceSprite: no TextureImporter at " + assetPath);
            c.BackupMeta(assetPath);
            // Ưu tiên kích thước nguồn thật (GetWidthAndHeight) trước tex.width/height để không bị sai tọa độ cắt khi maxTextureSize thu nhỏ ảnh
            int texW = 0, texH = 0;
            try
            {
                var args = new object[] { 0, 0 };
                typeof(TextureImporter).GetMethod("GetWidthAndHeight", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)?.Invoke(imp, args);
                texW = (int)args[0];
                texH = (int)args[1];
            }
            catch (Exception ex) { LabDebug.Swallow("Edit.SliceSprite.getSize", ex); }
            if (texW <= 0 || texH <= 0)
            {
                var tex = AssetDatabase.LoadAssetAtPath<Texture2D>(assetPath);
                texW = tex != null ? tex.width : 0;
                texH = tex != null ? tex.height : 0;
            }
            imp.textureType = TextureImporterType.Sprite;
            imp.spriteImportMode = SpriteImportMode.Multiple;
            if (op.TryGetValue("ppu", out var ppuv) && ppuv != null) imp.spritePixelsPerUnit = Convert.ToSingle(ppuv, Inv);

            string baseName = System.IO.Path.GetFileNameWithoutExtension(assetPath);
            Vector2 defPivot = op.TryGetValue("pivot", out var dpv) && dpv is List<object> ? F2(dpv, "pivot") : new Vector2(0.5f, 0.5f);
            var specs = new List<(string name, Rect rect, Vector2 pivot, Vector4 border)>();

            if (op.TryGetValue("rects", out var rvs) && rvs is List<object> rectList && rectList.Count > 0)
            {
                int idx = 0;
                foreach (var item in rectList)
                {
                    if (!(item is Dictionary<string, object> rd)) continue;
                    string sn = S(rd, "name");
                    if (sn == "") sn = $"{baseName}_{idx}";
                    float x = Convert.ToSingle(rd["x"], Inv), y = Convert.ToSingle(rd["y"], Inv);
                    float w = Convert.ToSingle(rd["w"], Inv), h = Convert.ToSingle(rd["h"], Inv);
                    Vector2 piv = rd.TryGetValue("pivot", out var pv) && pv is List<object> ? F2(pv, "pivot") : defPivot;
                    Vector4 border = Vector4.zero;
                    if (rd.TryGetValue("border", out var bv) && bv is List<object> bl && bl.Count == 4)
                        border = new Vector4(Convert.ToSingle(bl[0], Inv), Convert.ToSingle(bl[1], Inv), Convert.ToSingle(bl[2], Inv), Convert.ToSingle(bl[3], Inv));
                    specs.Add((sn, new Rect(x, y, w, h), piv, border));
                    idx++;
                }
            }
            else
            {
                int pad = op.ContainsKey("pad") ? Math.Max(0, I(op, "pad")) : 0;
                int cols = op.ContainsKey("cols") ? Math.Max(1, I(op, "cols")) : 0;
                int rows = op.ContainsKey("rows") ? Math.Max(1, I(op, "rows")) : 0;
                int cellW = op.ContainsKey("cellW") ? Math.Max(1, I(op, "cellW")) : (cols > 0 && texW > 0 ? Math.Max(1, (texW - (cols - 1) * pad) / cols) : 0);
                int cellH = op.ContainsKey("cellH") ? Math.Max(1, I(op, "cellH")) : (rows > 0 && texH > 0 ? Math.Max(1, (texH - (rows - 1) * pad) / rows) : 0);
                if (cols == 0 && cellW > 0 && texW > 0) cols = Math.Max(1, (texW + pad) / (cellW + pad));
                if (rows == 0 && cellH > 0 && texH > 0) rows = Math.Max(1, (texH + pad) / (cellH + pad));
                if (cols <= 0 || rows <= 0 || cellW <= 0 || cellH <= 0)
                    throw new Exception("sliceSprite needs rects:[...] or cols/rows (or cellW/cellH) on a valid texture");
                int idx = 0;
                for (int r = 0; r < rows; r++)
                {
                    for (int cl = 0; cl < cols; cl++)
                    {
                        float x = cl * (cellW + pad);
                        float y = texH - (r + 1) * cellH - r * pad;
                        if (y < 0f) y = 0f;
                        specs.Add(($"{baseName}_{idx++}", new Rect(x, y, cellW, cellH), defPivot, Vector4.zero));
                    }
                }
            }

            // Ưu tiên Unity 6 ISpriteEditorDataProvider (com.unity.2d.sprite) qua reflection trên INTERFACE (TextureImporterDataProvider cài đặt tường minh); dự phòng TextureImporter.spritesheet
            bool appliedViaProvider = false;
            try
            {
                var asms = AppDomain.CurrentDomain.GetAssemblies();
                var facType = asms.Select(a => a.GetType("UnityEditor.U2D.Sprites.SpriteDataProviderFactories", false)).FirstOrDefault(t => t != null);
                var ifaceType = asms.Select(a => a.GetType("UnityEditor.U2D.Sprites.ISpriteEditorDataProvider", false)).FirstOrDefault(t => t != null);
                var rectType = asms.Select(a => a.GetType("UnityEditor.SpriteRect", false)).FirstOrDefault(t => t != null);
                var mInit = ifaceType?.GetMethod("InitSpriteEditorDataProvider");
                var mGet = ifaceType?.GetMethod("GetSpriteRects");
                var mSet = ifaceType?.GetMethod("SetSpriteRects");
                var mApply = ifaceType?.GetMethod("Apply");
                if (facType != null && ifaceType != null && rectType != null && mInit != null && mSet != null && mApply != null)
                {
                    var fac = Activator.CreateInstance(facType);
                    facType.GetMethod("Init")?.Invoke(fac, null);
                    var prov = facType.GetMethod("GetSpriteEditorDataProviderFromObject")?.Invoke(fac, new object[] { imp });
                    if (prov != null && ifaceType.IsInstanceOfType(prov))
                    {
                        mInit.Invoke(prov, null);
                        // Giữ lại spriteID cũ theo tên khi re-slice để không làm đứt reference của scene/prefab
                        var existingIds = new Dictionary<string, GUID>(StringComparer.Ordinal);
                        var pName = rectType.GetProperty("name");
                        var pRect = rectType.GetProperty("rect");
                        var pPivot = rectType.GetProperty("pivot");
                        var pBorder = rectType.GetProperty("border");
                        var pAlign = rectType.GetProperty("alignment");
                        var pId = rectType.GetProperty("spriteID");
                        if (mGet != null && pName != null && pId != null && mGet.Invoke(prov, null) is Array oldArr)
                        {
                            foreach (var oldSr in oldArr)
                            {
                                if (oldSr == null) continue;
                                var oldName = pName.GetValue(oldSr) as string;
                                if (!string.IsNullOrEmpty(oldName) && pId.GetValue(oldSr) is GUID og && !og.Empty())
                                    existingIds[oldName] = og;
                            }
                        }
                        var arr = Array.CreateInstance(rectType, specs.Count);
                        var assignedIds = new GUID[specs.Count];
                        for (int i = 0; i < specs.Count; i++)
                        {
                            var sr = Activator.CreateInstance(rectType);
                            GUID gid;
                            if (existingIds.TryGetValue(specs[i].name, out var prevGid))
                            {
                                gid = prevGid;
                                existingIds.Remove(specs[i].name);
                            }
                            else gid = GUID.Generate();
                            assignedIds[i] = gid;
                            pName?.SetValue(sr, specs[i].name);
                            pRect?.SetValue(sr, specs[i].rect);
                            pPivot?.SetValue(sr, specs[i].pivot);
                            pBorder?.SetValue(sr, specs[i].border);
                            pAlign?.SetValue(sr, SpriteAlignment.Custom);
                            pId?.SetValue(sr, gid);
                            arr.SetValue(sr, i);
                        }
                        mSet.Invoke(prov, new object[] { arr });
                        // Cập nhật bảng ánh xạ name -> fileId của ISpriteNameFileIdDataProvider (Apply() ghi đè m_NameFileIdTable từ bảng này)
                        try
                        {
                            var nameIdIface = asms.Select(a => a.GetType("UnityEditor.U2D.Sprites.ISpriteNameFileIdDataProvider", false)).FirstOrDefault(t => t != null);
                            var mSetPairs = nameIdIface?.GetMethod("SetNameFileIdPairs");
                            var pairType = mSetPairs?.GetParameters().FirstOrDefault()?.ParameterType.GetGenericArguments().FirstOrDefault()
                                ?? asms.Select(a => a.GetType("UnityEditor.SpriteNameFileIdPair", false) ?? a.GetType("UnityEngine.SpriteNameFileIdPair", false)).FirstOrDefault(t => t != null);
                            var mGetProvider = ifaceType.GetMethod("GetDataProvider");
                            if (nameIdIface != null && pairType != null && mSetPairs != null)
                            {
                                object nameIdProv = nameIdIface.IsInstanceOfType(prov)
                                    ? prov
                                    : (mGetProvider != null && mGetProvider.IsGenericMethodDefinition
                                        ? mGetProvider.MakeGenericMethod(nameIdIface).Invoke(prov, null)
                                        : null);
                                var pairCtor = pairType.GetConstructor(new[] { typeof(string), typeof(GUID) });
                                if (nameIdProv != null && pairCtor != null)
                                {
                                    var pairs = Array.CreateInstance(pairType, specs.Count);
                                    for (int i = 0; i < specs.Count; i++)
                                        pairs.SetValue(pairCtor.Invoke(new object[] { specs[i].name, assignedIds[i] }), i);
                                    mSetPairs.Invoke(nameIdProv, new object[] { pairs });
                                }
                            }
                        }
                        catch (Exception ex) { LabDebug.Swallow("Edit.SliceSprite.nameIdPairs", ex); }
                        mApply.Invoke(prov, null);
                        appliedViaProvider = true;
                    }
                }
            }
            catch (Exception ex) { LabDebug.Swallow("Edit.SliceSprite.provider", ex); appliedViaProvider = false; }

            if (!appliedViaProvider)
            {
                var prop = typeof(TextureImporter).GetProperty("spritesheet", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
                var metaType = prop?.PropertyType.GetElementType();
                if (prop == null || metaType == null) throw new Exception("sliceSprite: neither ISpriteEditorDataProvider nor TextureImporter.spritesheet is available");
                var arr = Array.CreateInstance(metaType, specs.Count);
                for (int i = 0; i < specs.Count; i++)
                {
                    object m = Activator.CreateInstance(metaType);
                    metaType.GetField("name")?.SetValue(m, specs[i].name);
                    metaType.GetField("rect")?.SetValue(m, specs[i].rect);
                    metaType.GetField("pivot")?.SetValue(m, specs[i].pivot);
                    metaType.GetField("border")?.SetValue(m, specs[i].border);
                    metaType.GetField("alignment")?.SetValue(m, (int)SpriteAlignment.Custom);
                    arr.SetValue(m, i);
                }
                prop.SetValue(imp, arr);
            }

            if (c.Save) imp.SaveAndReimport();
            return $"sliced {assetPath} into {specs.Count} sprite(s)";
        }

        static string EditSpriteAtlas(Ctx c, Dictionary<string, object> op)
        {
            if (!c.Save) throw new Exception("editSpriteAtlas writes a SpriteAtlas asset to disk and cannot run with save: false");
            string assetPath = NormAssetPath(S(op, "asset"), "asset");
            var tAtlas = Type.GetType("UnityEngine.U2D.SpriteAtlas, UnityEngine.CoreModule")
                ?? AppDomain.CurrentDomain.GetAssemblies().Select(a => a.GetType("UnityEngine.U2D.SpriteAtlas", false)).FirstOrDefault(t => t != null);
            var tExt = AppDomain.CurrentDomain.GetAssemblies().Select(a => a.GetType("UnityEditor.U2D.SpriteAtlasExtensions", false)).FirstOrDefault(t => t != null);
            if (tAtlas == null || tExt == null) throw new Exception("editSpriteAtlas: SpriteAtlas / SpriteAtlasExtensions API not available");

            UnityEngine.Object atlas = AssetDatabase.LoadAssetAtPath(assetPath, tAtlas);
            bool created = false;
            if (atlas == null)
            {
                bool fileExists = System.IO.File.Exists(assetPath);
                if (!B(op, "create"))
                    throw new Exception(fileExists
                        ? "editSpriteAtlas: asset at " + assetPath + " is not a legacy SpriteAtlas (for .spriteatlasv2 or overwriting, pass create: true)"
                        : "editSpriteAtlas: SpriteAtlas not found at " + assetPath + " (pass create: true to create it)");
                EnsureFolder(c, System.IO.Path.GetDirectoryName(assetPath).Replace('\\', '/'));
                if (fileExists) c.BackupRawFile(assetPath, includeMeta: true);
                atlas = Activator.CreateInstance(tAtlas) as UnityEngine.Object;
                AssetDatabase.CreateAsset(atlas, assetPath);
                if (!fileExists) c.RecordCreatedAsset(assetPath);
                created = true;
            }
            else c.Backup(atlas);

            int added = 0, removed = 0;
            if (op.TryGetValue("add", out var av) && av is List<object> addList && addList.Count > 0)
            {
                var objs = new List<UnityEngine.Object>();
                foreach (var item in addList)
                {
                    string p = NormAssetPath(Convert.ToString(item, Inv), "add");
                    var o = AssetDatabase.LoadMainAssetAtPath(p) ?? throw new Exception("editSpriteAtlas: asset not found " + p);
                    objs.Add(o);
                }
                tExt.GetMethod("Add", new[] { tAtlas, typeof(UnityEngine.Object[]) })?.Invoke(null, new object[] { atlas, objs.ToArray() });
                added = objs.Count;
            }
            if (op.TryGetValue("remove", out var rv) && rv is List<object> remList && remList.Count > 0)
            {
                var objs = new List<UnityEngine.Object>();
                foreach (var item in remList)
                {
                    string p = NormAssetPath(Convert.ToString(item, Inv), "remove");
                    var o = AssetDatabase.LoadMainAssetAtPath(p);
                    if (o != null) objs.Add(o);
                }
                if (objs.Count > 0)
                {
                    tExt.GetMethod("Remove", new[] { tAtlas, typeof(UnityEngine.Object[]) })?.Invoke(null, new object[] { atlas, objs.ToArray() });
                    removed = objs.Count;
                }
            }
            if (op.TryGetValue("packing", out var pv) && pv is Dictionary<string, object> pack)
            {
                var mGet = tExt.GetMethod("GetPackingSettings", new[] { tAtlas });
                var mSet = tExt.GetMethod("SetPackingSettings");
                if (mGet != null && mSet != null)
                {
                    object ps = mGet.Invoke(null, new object[] { atlas });
                    var pst = ps.GetType();
                    if (pack.ContainsKey("padding")) pst.GetProperty("padding")?.SetValue(ps, I(pack, "padding"));
                    if (pack.ContainsKey("blockOffset")) pst.GetProperty("blockOffset")?.SetValue(ps, I(pack, "blockOffset"));
                    if (pack.ContainsKey("enableRotation")) pst.GetProperty("enableRotation")?.SetValue(ps, B(pack, "enableRotation"));
                    if (pack.ContainsKey("enableTightPacking")) pst.GetProperty("enableTightPacking")?.SetValue(ps, B(pack, "enableTightPacking"));
                    mSet.Invoke(null, new object[] { atlas, ps });
                }
            }
            if (op.TryGetValue("texture", out var tv) && tv is Dictionary<string, object> texCfg)
            {
                var mGet = tExt.GetMethod("GetTextureSettings", new[] { tAtlas });
                var mSet = tExt.GetMethod("SetTextureSettings");
                if (mGet != null && mSet != null)
                {
                    object ts = mGet.Invoke(null, new object[] { atlas });
                    var tst = ts.GetType();
                    if (texCfg.ContainsKey("readable")) tst.GetProperty("readable")?.SetValue(ts, B(texCfg, "readable"));
                    if (texCfg.ContainsKey("generateMipMaps")) tst.GetProperty("generateMipMaps")?.SetValue(ts, B(texCfg, "generateMipMaps"));
                    if (texCfg.TryGetValue("filterMode", out var fmv) && fmv != null && Enum.TryParse<FilterMode>(Convert.ToString(fmv, Inv), true, out var fm))
                        tst.GetProperty("filterMode")?.SetValue(ts, fm);
                    mSet.Invoke(null, new object[] { atlas, ts });
                }
            }
            EditorUtility.SetDirty(atlas);
            c.Assets.Add(atlas);
            c.NeedsSaveAssets = true;
            return $"{(created ? "created" : "updated")} SpriteAtlas {assetPath} (+{added}, -{removed})";
        }

        static string CreatePrefabVariant(Ctx c, Dictionary<string, object> op)
        {
            if (!c.Save) throw new Exception("createPrefabVariant writes a prefab asset to disk and cannot run with save: false");
            if (EditorApplication.isPlaying) throw new Exception("createPrefabVariant cannot run during Play mode");
            string basePath = NormAssetPath(S(op, "basePrefab") != "" ? S(op, "basePrefab") : S(op, "base"), "basePrefab");
            string varPath = NormAssetPath(S(op, "variant") != "" ? S(op, "variant") : S(op, "to"), "variant");
            if (!varPath.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase)) varPath += ".prefab";
            var baseAsset = AssetDatabase.LoadAssetAtPath<GameObject>(basePath)
                ?? throw new Exception("createPrefabVariant: base prefab not found at " + basePath);
            EnsureFolder(c, System.IO.Path.GetDirectoryName(varPath).Replace('\\', '/'));
            bool existed = System.IO.File.Exists(varPath);
            if (existed) c.BackupRawFile(varPath, includeMeta: true);
            // Khởi tạo trong PreviewScene cô lập để không làm bẩn scene đang mở và phân giải tham chiếu "go:..." đúng trong variant
            var preview = EditorSceneManager.NewPreviewScene();
            GameObject inst = null;
            try
            {
                inst = PrefabUtility.InstantiatePrefab(baseAsset, preview) as GameObject
                    ?? throw new Exception("createPrefabVariant: failed to instantiate " + basePath);
                int ovCount = 0;
                if (op.TryGetValue("overrides", out var ovv) && ovv is List<object> ovList)
                {
                    using (var previewTarget = Target.FromScene(preview))
                    {
                        foreach (var item in ovList)
                        {
                            if (!(item is Dictionary<string, object> ov)) continue;
                            string rel = S(ov, "path");
                            Transform tr = string.IsNullOrEmpty(rel) ? inst.transform : inst.transform.Find(rel);
                            if (tr == null) throw new Exception("createPrefabVariant: override path not found in prefab: " + rel);
                            var vals = ov.TryGetValue("values", out var vv) ? vv as Dictionary<string, object> : null;
                            if (vals != null && vals.Count > 0)
                            {
                                var changes = Inspector.ApplyValues(tr.gameObject, S(ov, "component"), vals, previewTarget, false);
                                ovCount += changes.Count;
                            }
                        }
                    }
                }
                PrefabUtility.SaveAsPrefabAsset(inst, varPath, out bool ok);
                if (!ok) throw new Exception("createPrefabVariant: SaveAsPrefabAsset failed for " + varPath);
                if (!existed) c.RecordCreatedAsset(varPath);
                c.NeedsSaveAssets = true;
                return $"created Prefab Variant {varPath} from {basePath}" + (ovCount > 0 ? $" ({ovCount} override(s))" : "");
            }
            finally
            {
                if (inst != null) UnityEngine.Object.DestroyImmediate(inst);
                EditorSceneManager.ClosePreviewScene(preview);
            }
        }

        static string EditTilemap(Ctx c, Dictionary<string, object> op)
        {
            var go = c.T.Find(S(op, "path"));
            var tTilemap = Type.GetType("UnityEngine.Tilemaps.Tilemap, UnityEngine.TilemapModule")
                ?? AppDomain.CurrentDomain.GetAssemblies().Select(a => a.GetType("UnityEngine.Tilemaps.Tilemap", false)).FirstOrDefault(t => t != null);
            var tTileBase = Type.GetType("UnityEngine.Tilemaps.TileBase, UnityEngine.TilemapModule")
                ?? AppDomain.CurrentDomain.GetAssemblies().Select(a => a.GetType("UnityEngine.Tilemaps.TileBase", false)).FirstOrDefault(t => t != null);
            if (tTilemap == null || tTileBase == null)
                throw new Exception("editTilemap: UnityEngine.TilemapModule is not installed in this project");
            var tm = go.GetComponent(tTilemap) ?? throw new Exception("editTilemap: no Tilemap component on " + Target.PathOf(go));
            c.Touch(go);
            c.InspectBefore(go);
            if (c.Undo) Undo.RecordObject(tm, "Edit Tilemap");

            var mSet = tTilemap.GetMethod("SetTile", new[] { typeof(Vector3Int), tTileBase });
            if (mSet == null) throw new Exception("editTilemap: Tilemap.SetTile method not found");
            if (B(op, "clear")) tTilemap.GetMethod("ClearAllTiles", Type.EmptyTypes)?.Invoke(tm, null);

            var tileCache = new Dictionary<string, UnityEngine.Object>(StringComparer.OrdinalIgnoreCase);
            UnityEngine.Object LoadTile(string p)
            {
                if (string.IsNullOrEmpty(p)) return null;
                string np = NormAssetPath(p, "tile");
                if (!tileCache.TryGetValue(np, out var o))
                {
                    o = AssetDatabase.LoadAssetAtPath(np, tTileBase) ?? throw new Exception("editTilemap: TileBase asset not found at " + np);
                    tileCache[np] = o;
                }
                return o;
            }

            int painted = 0;
            if (op.TryGetValue("boxFill", out var bfv) && bfv is Dictionary<string, object> bf)
            {
                var from = bf.TryGetValue("from", out var fv) ? fv as List<object> : null;
                var to = bf.TryGetValue("to", out var tv) ? tv as List<object> : null;
                if (from == null || to == null || from.Count < 2 || to.Count < 2)
                    throw new Exception("editTilemap boxFill needs from:[x,y] and to:[x,y]");
                int x0 = Math.Min(Convert.ToInt32(from[0], Inv), Convert.ToInt32(to[0], Inv));
                int x1 = Math.Max(Convert.ToInt32(from[0], Inv), Convert.ToInt32(to[0], Inv));
                int y0 = Math.Min(Convert.ToInt32(from[1], Inv), Convert.ToInt32(to[1], Inv));
                int y1 = Math.Max(Convert.ToInt32(from[1], Inv), Convert.ToInt32(to[1], Inv));
                long cellCount = (long)(x1 - x0 + 1) * (y1 - y0 + 1);
                if (cellCount > 100000)
                    throw new Exception($"editTilemap boxFill spans {cellCount} cells (max 100000)");
                int z = from.Count >= 3 ? Convert.ToInt32(from[2], Inv) : 0;
                var tileObj = LoadTile(S(bf, "tile"));
                for (int y = y0; y <= y1; y++)
                    for (int x = x0; x <= x1; x++)
                    {
                        mSet.Invoke(tm, new object[] { new Vector3Int(x, y, z), tileObj });
                        painted++;
                    }
            }
            if (op.TryGetValue("tiles", out var tsv) && tsv is List<object> tiles)
            {
                foreach (var item in tiles)
                {
                    if (!(item is Dictionary<string, object> td)) continue;
                    int x = I(td, "x"), y = I(td, "y");
                    int z = td.ContainsKey("z") ? I(td, "z") : 0;
                    var tileObj = LoadTile(S(td, "tile"));
                    mSet.Invoke(tm, new object[] { new Vector3Int(x, y, z), tileObj });
                    painted++;
                }
            }
            tTilemap.GetMethod("CompressBounds", Type.EmptyTypes)?.Invoke(tm, null);
            EditorUtility.SetDirty(tm);
            return $"edited Tilemap {Target.PathOf(go)} ({painted} tile(s){(B(op, "clear") ? ", cleared first" : "")})";
        }

        static readonly Dictionary<string, Type> Resolved = new Dictionary<string, Type>(StringComparer.OrdinalIgnoreCase);
        static Dictionary<string, List<Type>> byName; // tên ngắn và đầy đủ -> kiểu Component (mỗi domain dựng một lần)

        // "Image", "UnityEngine.UI.Image", "TextMeshProUGUI", "ShopUI" -> kiểu Component. Trùng tên ngắn: ưu tiên UnityEngine.*, TMPro, rồi
        // kiểu không thuộc Editor; vẫn trùng thì báo để gửi tên đầy đủ. Danh sách kiểu lấy từ TypeCache của Unity (tính sẵn, không quét assembly).
        internal static Type ComponentType(string name)
        {
            name = (name ?? "").Trim();
            if (name == "") throw new Exception("component name required");
            if (Resolved.TryGetValue(name, out var cached)) return cached;
            if (byName == null)
            {
                byName = new Dictionary<string, List<Type>>(StringComparer.OrdinalIgnoreCase);
                foreach (var x in UnityEditor.TypeCache.GetTypesDerivedFrom<Component>().Append(typeof(Transform)))
                {
                    if (x.IsAbstract || x.IsGenericTypeDefinition) continue;
                    foreach (var key in new[] { x.Name, x.FullName }.Where(k => k != null).Distinct())
                    {
                        if (!byName.TryGetValue(key, out var list)) byName[key] = list = new List<Type>();
                        list.Add(x);
                    }
                }
            }
            var hits = byName.TryGetValue(name, out var found) ? found.Distinct().ToList() : new List<Type>();
            Type pick = hits.FirstOrDefault(x => string.Equals(x.FullName, name, StringComparison.OrdinalIgnoreCase));
            if (pick == null && hits.Count > 1)
            {
                var pref = hits.Where(x => (x.Namespace ?? "").StartsWith("UnityEngine") || x.Namespace == "TMPro").ToList();
                if (pref.Count == 0) pref = hits.Where(x => !x.Assembly.GetName().Name.Contains("Editor")).ToList();
                if (pref.Count == 1) pick = pref[0];
                else throw new Exception("name " + name + " matches several types: " + string.Join(", ", hits.Select(x => x.FullName)) + " (send the full name)");
            }
            // kiểu mới đang chạy từ bản vá (NewTypes.cs): Unity chưa có MonoScript cho nó, không gắn vào scene / prefab được
            if (pick == null && NewTypes.Find(name) is Type hot)
                throw new Exception(hot.FullName + " is a new script running from a hot patch, not compiled by Unity yet: compile for real first (unity_compile {hot: false, wait: true}), then add it");
            pick = pick ?? hits.FirstOrDefault() ?? throw new Exception("no component " + name + " (the script must be compiled; use the class name, not the file name)");
            Resolved[name] = pick;
            return pick;
        }

        static Vector2 F2(object v, string name)
        {
            var l = v as List<object> ?? throw new Exception(name + " needs [x, y]");
            if (l.Count != 2) throw new Exception(name + " needs [x, y]");
            return new Vector2(Convert.ToSingle(l[0], Inv), Convert.ToSingle(l[1], Inv));
        }

        static string More(List<object> changes) => changes.Count == 0 ? "" : " · " + string.Join("; ", changes);
        static string Fmt(Vector2 v) => "[" + v.x.ToString("0.##", Inv) + ", " + v.y.ToString("0.##", Inv) + "]";
        static string Show(object v) => v == null ? "null" : v is string s ? "\"" + s + "\"" : Convert.ToString(v, Inv);
        static string S(Dictionary<string, object> a, string k) => a.TryGetValue(k, out var v) && v != null ? Convert.ToString(v, Inv).Trim() : "";
        static int I(Dictionary<string, object> a, string k) => Convert.ToInt32(a[k], Inv);
        static bool B(Dictionary<string, object> a, string k) => a.TryGetValue(k, out var v) && (v is bool b ? b : v is string s && (s == "true" || s == "1"));
    }
}
