// Kiểm tra dây nối (tham chiếu) hỏng hoặc bỏ trống trên scene / prefab / asset:
//   POST /check { scene? | prefab? | asset?, all?: bool, root?: string, max?: int }
//   - broken (chắc chắn hỏng): script mất (<missing script>), prefab con mất prefab gốc, ObjectReference gãy (GUID / instanceID
//     còn nhưng đích đã xóa), UnityEvent persistent listener có target null / gãy, tên hàm rỗng, hàm không tồn tại hoặc lệch chữ ký.
//   - unassigned (đáng xem lại): field ObjectReference serialize trên script của game (MonoBehaviour / ScriptableObject, cả phần tử
//     mảng / List và struct lồng nhau) đang null; thêm riêng cho object / component vừa tạo trong lượt edit: Animator chưa có controller,
//     AudioSource chưa có clip, Image / SpriteRenderer chưa có sprite.
// Chỉ đọc, không sửa và không lưu scene / prefab / asset. Cũng được gọi tự động từ Edit.Run và Inspector.Set sau khi lưu (so với trạng thái
// trước lệnh trên đúng các object vừa đụng tới; strict: true thì hoàn tác nếu lệnh gây ra lỗi broken mới).
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.SceneManagement;

namespace UnityLab
{
    internal static class RefCheck
    {
        internal sealed class Issue
        {
            public string Severity;   // "broken" | "unassigned"
            public string File;       // đường dẫn scene / prefab / asset (khi quét nhiều file)
            public string Path;       // đường dẫn GameObject hoặc asset
            public string Component;  // tên kiểu component hoặc "<missing script>" / "PrefabInstance"
            public string Field;      // tên thuộc tính (rỗng với missing script / missing prefab)
            public string Problem;    // mô tả tiếng Anh ngắn gọn
            public string Key;        // khóa định danh trên từng object để đối chiếu trước / sau edit
            public string ScriptGuid;     // <missing script>: GUID script mà file scene / prefab đã lưu trỏ tới (B17)
            public string UnloadedScript; // <missing script>: .cs có đúng GUID đó nhưng Unity chưa nạp được lớp của nó (nhập lại là khỏi)

            public string FormatLine(bool includeFile)
            {
                string prefix = includeFile && !string.IsNullOrEmpty(File) ? File + ": " : "";
                string head = string.IsNullOrEmpty(Field)
                    ? prefix + Path + " [" + Component + "]"
                    : prefix + Path + " [" + Component + "]." + Field;
                return head + ": " + Problem;
            }

            public Dictionary<string, object> ToDict(bool includeFile)
            {
                var d = new Dictionary<string, object>
                {
                    ["severity"] = Severity,
                    ["path"] = Path,
                    ["component"] = Component,
                    ["field"] = Field ?? "",
                    ["problem"] = Problem,
                    ["line"] = FormatLine(includeFile),
                };
                if (!string.IsNullOrEmpty(File)) d["file"] = File;
                if (!string.IsNullOrEmpty(ScriptGuid)) d["scriptGuid"] = ScriptGuid;
                if (!string.IsNullOrEmpty(UnloadedScript)) d["unloadedScript"] = UnloadedScript;
                return d;
            }
        }

        static readonly Dictionary<Type, bool> ProjectScriptCache = new Dictionary<Type, bool>();
        static readonly Dictionary<string, FieldRuleInfo> FieldRuleCache = new Dictionary<string, FieldRuleInfo>(StringComparer.Ordinal);

        sealed class FieldRuleInfo
        {
            public bool HasReadOnlyOrOptionalAttr;
            public Type RequiredSiblingType;
        }

        static string Str(Dictionary<string, object> a, string k) =>
            a != null && a.TryGetValue(k, out var v) && v != null ? Convert.ToString(v, CultureInfo.InvariantCulture).Trim() : "";

        static bool Bool(Dictionary<string, object> a, string k, bool def = false) =>
            a != null && a.TryGetValue(k, out var v) && v != null
                ? (v is bool b ? b : string.Equals(Convert.ToString(v, CultureInfo.InvariantCulture).Trim(), "true", StringComparison.OrdinalIgnoreCase))
                : def;

        static int Int(Dictionary<string, object> a, string k, int def) =>
            a != null && a.TryGetValue(k, out var v) && v != null && int.TryParse(Convert.ToString(v, CultureInfo.InvariantCulture), out var n) ? n : def;

        // ---------- POST /check ----------

        public static Dictionary<string, object> Run(Dictionary<string, object> a)
        {
            var sw = Stopwatch.StartNew();
            bool all = Bool(a, "all", false);
            bool brokenOnlyArg = Bool(a, "brokenOnly", false);
            int maxLines = Math.Max(20, Int(a, "max", 300));
            var issues = new List<Issue>();
            int scannedScenes = 0, scannedPrefabs = 0, scannedAssets = 0;
            bool includeFile = false;

            try
            {
            if (all)
            {
                if (EditorApplication.isPlaying)
                    throw new Exception("check all cannot open unloaded scenes during Play mode; stop Play first or check the active scene");
                includeFile = true;
                ScanAll(issues, out scannedScenes, out scannedPrefabs, brokenOnlyArg);
            }
            else if (Str(a, "asset") != "")
            {
                string spec = Str(a, "asset").Replace('\\', '/');
                if (AssetDatabase.IsValidFolder(spec))
                {
                    includeFile = true;
                    foreach (var guid in AssetDatabase.FindAssets("", new[] { spec }))
                    {
                        string p = AssetDatabase.GUIDToAssetPath(guid);
                        if (string.IsNullOrEmpty(p) || AssetDatabase.IsValidFolder(p)) continue;
                        if (p.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase))
                        {
                            var go = AssetDatabase.LoadAssetAtPath<GameObject>(p);
                            if (go != null) { ScanHierarchy(go, p, false, null, null, issues, brokenOnlyArg); scannedPrefabs++; }
                        }
                        else if (p.EndsWith(".asset", StringComparison.OrdinalIgnoreCase) || p.EndsWith(".mat", StringComparison.OrdinalIgnoreCase))
                        {
                            var obj = AssetDatabase.LoadMainAssetAtPath(p);
                            if (obj != null) { ScanAssetObject(obj, p, issues, brokenOnlyArg); scannedAssets++; }
                        }
                    }
                }
                else if (spec.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase))
                {
                    var go = AssetDatabase.LoadAssetAtPath<GameObject>(spec) ?? throw new Exception("Prefab not found: " + spec);
                    ScanHierarchy(go, spec, false, null, null, issues, brokenOnlyArg);
                    scannedPrefabs = 1;
                }
                else
                {
                    var obj = Inspector.LoadAsset(spec);
                    string p = AssetDatabase.GetAssetPath(obj);
                    ScanAssetObject(obj, p, issues, brokenOnlyArg);
                    scannedAssets = 1;
                }
            }
            else
            {
                using (var t = Target.Open(a, false))
                {
                    string rootSpec = Str(a, "root");
                    includeFile = t.Sections.Count > 1;
                    if (rootSpec != "")
                    {
                        var rootGo = t.Find(rootSpec);
                        string file = t.PrefabPath ?? (rootGo.scene.IsValid() ? rootGo.scene.path : "");
                        ScanHierarchy(rootGo, file, t.Live, null, null, issues, brokenOnlyArg);
                        if (t.PrefabPath != null) scannedPrefabs = 1; else scannedScenes = 1;
                    }
                    else
                    {
                        foreach (var sec in t.Sections)
                        {
                            string file = t.PrefabPath ?? (sec.Scene.IsValid() ? sec.Scene.path : sec.Header);
                            foreach (var r in sec.Roots)
                                if (r != null) ScanHierarchy(r, file, t.Live, null, null, issues, brokenOnlyArg);
                            if (t.PrefabPath != null) scannedPrefabs++; else scannedScenes++;
                        }
                    }
                }
            }

            // B17: nhập lại (ForceUpdate) các .cs có đúng GUID mà Unity chưa nạp lớp; Unity tự biên dịch lại, client chờ xong
            var reimported = new List<string>();
            if (Bool(a, "reimportUnloaded", false) && !EditorApplication.isPlaying)
                foreach (var p in issues.Select(x => x.UnloadedScript).Where(x => !string.IsNullOrEmpty(x)).Distinct())
                {
                    SessionState.SetBool("UnityLab.RefCheck.Reimported." + p, true);
                    AssetDatabase.ImportAsset(p, ImportAssetOptions.ForceUpdate | ImportAssetOptions.ForceSynchronousImport);
                    reimported.Add(p);
                }

            sw.Stop();
            var res = BuildCheckResult(issues, includeFile, maxLines, scannedScenes, scannedPrefabs, scannedAssets, sw.ElapsedMilliseconds);
            if (reimported.Count > 0) res["reimported"] = reimported;
            return res;
            }
            finally
            {
                cachedYamlPath = null;
                cachedYamlText = null;
                cachedCsMeta = null;
            }
        }

        // B17: GUID script của component <missing script>, đọc từ file scene / prefab đã lưu (đối tượng trong bộ nhớ không còn giữ được
        // tham chiếu tới script mà Unity không nạp được). Trả null khi không đọc được (scene chưa lưu, object mới tạo...).
        static string MissingScriptGuid(GameObject go, int compIndex, string file)
        {
            try
            {
                string src = !string.IsNullOrEmpty(file) && File.Exists(file) ? file : go.scene.IsValid() ? go.scene.path : "";
                if (string.IsNullOrEmpty(src) || !File.Exists(src)) return null;
                // fileID của chính GameObject trong file: asset prefab qua AssetDatabase, object trong scene qua GlobalObjectId
                // (bỏ qua object thuộc prefab con trong scene: khối YAML của nó bị "stripped")
                long goLocal = 0;
                if (!AssetDatabase.TryGetGUIDAndLocalFileIdentifier(go, out string _, out goLocal) || goLocal == 0)
                {
                    var gid = GlobalObjectId.GetGlobalObjectIdSlow(go);
                    if (gid.targetPrefabId != 0) return null;
                    goLocal = (long)gid.targetObjectId;
                }
                if (goLocal == 0) return null;
                string text;
                if (string.Equals(cachedYamlPath, src, StringComparison.OrdinalIgnoreCase) && cachedYamlText != null)
                {
                    text = cachedYamlText;
                }
                else
                {
                    text = File.ReadAllText(src);
                    cachedYamlPath = src;
                    cachedYamlText = text;
                }
                string goBlock = YamlBlock(text, "1", goLocal);
                if (goBlock == null) return null;
                var ids = CompIdRx.Matches(goBlock);
                if (compIndex >= ids.Count) return null;
                string compBlock = YamlBlock(text, "114", long.Parse(ids[compIndex].Groups[1].Value, CultureInfo.InvariantCulture));
                if (compBlock == null) return null;
                var m = ScriptGuidRx.Match(compBlock);
                return m.Success ? m.Groups[1].Value : null;
            }
            catch (Exception ex) { LabDebug.Swallow("RefCheck.MissingScriptGuid", ex); return null; }
        }

        // khối YAML "--- !u!<classId> &<fileId>" của file scene / prefab, tới trước khối kế tiếp
        static readonly System.Text.RegularExpressions.Regex CompIdRx = new System.Text.RegularExpressions.Regex(@"- component: \{fileID: (-?\d+)\}", System.Text.RegularExpressions.RegexOptions.Compiled);
        static readonly System.Text.RegularExpressions.Regex ScriptGuidRx = new System.Text.RegularExpressions.Regex(@"m_Script: \{fileID: -?\d+, guid: ([0-9a-f]{32})", System.Text.RegularExpressions.RegexOptions.Compiled);
        static string cachedYamlPath, cachedYamlText;
        static List<(string scriptPath, DateTime writeUtc)> cachedCsMeta;

        static string YamlBlock(string text, string classId, long fileId)
        {
            string marker = "--- !u!" + classId + " &" + fileId.ToString(CultureInfo.InvariantCulture);
            int idx = 0;
            while (idx < text.Length)
            {
                int pos = text.IndexOf(marker, idx, StringComparison.Ordinal);
                if (pos < 0) return null;
                bool atLineStart = pos == 0 || text[pos - 1] == '\n';
                int after = pos + marker.Length;
                bool atWordEnd = after == text.Length || text[after] == '\r' || text[after] == '\n' || text[after] == ' ' || text[after] == '\t';
                if (atLineStart && atWordEnd)
                {
                    int end = text.IndexOf("\n--- !u!", after, StringComparison.Ordinal);
                    return end < 0 ? text.Substring(pos) : text.Substring(pos, end - pos);
                }
                idx = after;
            }
            return null;
        }

        // B17: nói vì sao script bị thiếu, để agent khỏi tự dò AssetDatabase / MonoScript nhiều lượt
        static string DiagnoseMissingScript(string guid, string file, out string unloadedScript)
        {
            unloadedScript = null;
            if (string.IsNullOrEmpty(guid)) return "";
            string p = AssetDatabase.GUIDToAssetPath(guid);
            if (!string.IsNullOrEmpty(p) && File.Exists(p) && p.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
            {
                var ms = AssetDatabase.LoadAssetAtPath<MonoScript>(p);
                if (ms != null && ms.GetClass() == null && !EditorUtility.scriptCompilationFailed)
                {
                    string cls = System.IO.Path.GetFileNameWithoutExtension(p);
                    bool declares = false;
                    try { declares = new System.Text.RegularExpressions.Regex(@"\bclass\s+" + System.Text.RegularExpressions.Regex.Escape(cls) + @"\b(?!\s*<)").IsMatch(File.ReadAllText(p)); }
                    catch (Exception ex) { LabDebug.Swallow("RefCheck.DiagnoseMissingScript.readCs", ex); }
                    if (!declares)
                        return "; script GUID " + guid + " is " + p + ", which has no non-generic class named " + cls + " (Unity needs the MonoBehaviour class name to match the file name)";
                    // nhập lại tối đa một lần mỗi file trong một phiên Editor: nhập lại mà vẫn không nạp được thì chỉ báo, không lặp biên dịch đủ
                    if (!SessionState.GetBool("UnityLab.RefCheck.Reimported." + p, false)) unloadedScript = p;
                    return "; script GUID " + guid + " is " + p + " but Unity has not loaded its class" + (unloadedScript != null ? " (compile re-imports it automatically)" : " (already re-imported once in this Editor session: restart Unity)");
                }
                return "; script GUID " + guid + " is " + p + (EditorUtility.scriptCompilationFailed ? " (scripts have compile errors)" : "");
            }
            // không file nào mang GUID này: .meta bị thay / xóa. Gợi ý các .cs.meta đổi sau lần lưu scene cuối
            var hints = new List<string>();
            try
            {
                string src = !string.IsNullOrEmpty(file) && File.Exists(file) ? file : null;
                var since = src != null ? File.GetLastWriteTimeUtc(src) : DateTime.MinValue;
                if (src != null)
                {
                    if (cachedCsMeta == null)
                    {
                        cachedCsMeta = new List<(string scriptPath, DateTime writeUtc)>();
                        foreach (var mf in Directory.EnumerateFiles("Assets", "*.cs.meta", SearchOption.AllDirectories))
                            cachedCsMeta.Add((mf.Replace('\\', '/').Substring(0, mf.Length - 5), File.GetLastWriteTimeUtc(mf)));
                    }
                    foreach (var entry in cachedCsMeta)
                    {
                        if (entry.writeUtc <= since) continue;
                        hints.Add(entry.scriptPath);
                        if (hints.Count >= 3) break;
                    }
                }
            }
            catch (Exception ex) { LabDebug.Swallow("RefCheck.DiagnoseMissingScript.meta", ex); }
            return "; no script in the project has GUID " + guid + " (its .cs.meta was replaced or deleted?)"
                + (hints.Count > 0 ? "; scripts whose .meta changed after this file was saved: " + string.Join(", ", hints) + " (put the old guid back in that .meta, or re-add the component)" : "");
        }

        static void ScanAll(List<Issue> issues, out int scannedScenes, out int scannedPrefabs, bool brokenOnly = false)
        {
            scannedScenes = 0;
            scannedPrefabs = 0;

            var scenePaths = new List<string>();
            var seenScenes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var bs in EditorBuildSettings.scenes)
            {
                string p = (bs.path ?? "").Replace('\\', '/');
                if (p != "" && File.Exists(p) && seenScenes.Add(p)) scenePaths.Add(p);
            }
            // Quét thêm các scene đang mở có đường dẫn trên đĩa (bỏ qua Untitled chưa lưu)
            for (int i = 0; i < SceneManager.sceneCount; i++)
            {
                var sc = SceneManager.GetSceneAt(i);
                if (!sc.isLoaded) continue;
                string p = (sc.path ?? "").Replace('\\', '/');
                if (p == "") continue;
                if (File.Exists(p) && seenScenes.Add(p)) scenePaths.Add(p);
            }

            var prevActive = SceneManager.GetActiveScene();
            var alreadyLoaded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < SceneManager.sceneCount; i++)
            {
                var sc = SceneManager.GetSceneAt(i);
                if (sc.isLoaded && !string.IsNullOrEmpty(sc.path))
                    alreadyLoaded.Add(sc.path.Replace('\\', '/'));
            }

            foreach (var sp in scenePaths)
            {
                if (alreadyLoaded.Contains(sp))
                {
                    var sc = SceneManager.GetSceneByPath(sp);
                    if (sc.IsValid() && sc.isLoaded)
                    {
                        foreach (var r in sc.GetRootGameObjects())
                            if (r != null) ScanHierarchy(r, sp, false, null, null, issues, brokenOnly);
                        scannedScenes++;
                    }
                    continue;
                }
                Scene opened = default;
                try
                {
                    opened = EditorSceneManager.OpenScene(sp, OpenSceneMode.Additive);
                    if (opened.IsValid() && opened.isLoaded)
                    {
                        foreach (var r in opened.GetRootGameObjects())
                            if (r != null) ScanHierarchy(r, sp, false, null, null, issues, brokenOnly);
                        scannedScenes++;
                    }
                }
                catch (Exception e)
                {
                    issues.Add(new Issue
                    {
                        Severity = "broken",
                        File = sp,
                        Path = sp,
                        Component = "Scene",
                        Field = "",
                        Problem = "could not open scene (" + e.Message + ")",
                        Key = "Scene||broken|open",
                    });
                }
                finally
                {
                    if (opened.IsValid() && opened.isLoaded && SceneManager.sceneCount > 1)
                        EditorSceneManager.CloseScene(opened, true);
                    cachedYamlPath = null;
                    cachedYamlText = null;
                }
            }
            if (prevActive.IsValid() && prevActive.isLoaded && SceneManager.GetActiveScene() != prevActive)
                SceneManager.SetActiveScene(prevActive);

            foreach (var guid in AssetDatabase.FindAssets("t:Prefab", new[] { "Assets" }))
            {
                string p = AssetDatabase.GUIDToAssetPath(guid);
                if (string.IsNullOrEmpty(p) || !p.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase)) continue;
                if (p.StartsWith("Assets/UnityLab/", StringComparison.OrdinalIgnoreCase)
                    || p.StartsWith("Assets/LabCode.PsdUiBridge/", StringComparison.OrdinalIgnoreCase)) continue;
                var go = AssetDatabase.LoadAssetAtPath<GameObject>(p);
                if (go == null) continue;
                ScanHierarchy(go, p, false, null, null, issues, brokenOnly);
                scannedPrefabs++;
            }
        }

        static Dictionary<string, object> BuildCheckResult(
            List<Issue> issues, bool includeFile, int maxLines,
            int scannedScenes, int scannedPrefabs, int scannedAssets, long ms)
        {
            var broken = issues.Where(x => x.Severity == "broken").ToList();
            var unassigned = issues.Where(x => x.Severity == "unassigned").ToList();

            var lines = new List<string>();
            var scopeParts = new List<string>();
            if (scannedScenes > 0) scopeParts.Add(scannedScenes + (scannedScenes == 1 ? " scene" : " scenes"));
            if (scannedPrefabs > 0) scopeParts.Add(scannedPrefabs + (scannedPrefabs == 1 ? " prefab" : " prefabs"));
            if (scannedAssets > 0) scopeParts.Add(scannedAssets + (scannedAssets == 1 ? " asset" : " assets"));
            string scope = scopeParts.Count > 0 ? string.Join(", ", scopeParts) : "target";

            if (broken.Count == 0 && unassigned.Count == 0)
            {
                lines.Add("0 wiring issues (" + scope + " · " + ms + " ms)");
            }
            else
            {
                var counts = new List<string>();
                if (broken.Count > 0) counts.Add(broken.Count + " broken");
                if (unassigned.Count > 0) counts.Add(unassigned.Count + " unassigned");
                lines.Add(string.Join(", ", counts) + " (" + scope + " · " + ms + " ms)");
                int shown = 0;
                if (broken.Count > 0)
                {
                    lines.Add("broken (" + broken.Count + "):");
                    foreach (var it in broken)
                    {
                        if (shown >= maxLines) break;
                        lines.Add("  " + it.FormatLine(includeFile));
                        shown++;
                    }
                }
                if (unassigned.Count > 0 && shown < maxLines)
                {
                    lines.Add("unassigned (" + unassigned.Count + "):");
                    foreach (var it in unassigned)
                    {
                        if (shown >= maxLines) break;
                        lines.Add("  " + it.FormatLine(includeFile));
                        shown++;
                    }
                }
                int hidden = broken.Count + unassigned.Count - shown;
                if (hidden > 0) lines.Add("  … +" + hidden + " more (pass max to see more)");
            }

            return new Dictionary<string, object>
            {
                ["ok"] = true,
                ["brokenCount"] = broken.Count,
                ["unassignedCount"] = unassigned.Count,
                ["broken"] = broken.Take(maxLines).Select(x => (object)x.ToDict(includeFile)).ToList(),
                ["unassigned"] = unassigned.Take(maxLines).Select(x => (object)x.ToDict(includeFile)).ToList(),
                ["scanned"] = new Dictionary<string, object>
                {
                    ["scenes"] = scannedScenes,
                    ["prefabs"] = scannedPrefabs,
                    ["assets"] = scannedAssets,
                },
                ["ms"] = ms,
                ["text"] = string.Join("\n", lines),
            };
        }

        // ---------- Tự kiểm sau edit / set ----------

        static readonly MethodInfo ClearSceneDirtinessMethod =
            typeof(EditorSceneManager).GetMethod("ClearSceneDirtiness", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);

        // Xóa cờ isDirty trên bộ nhớ nếu trước lệnh scene vốn sạch, tuyệt đối không gọi SaveScene ghi đè file .unity trên đĩa
        internal static void ClearSceneDirtyIfWasClean(Scene sc, bool wasDirty)
        {
            if (wasDirty || !sc.IsValid() || !sc.isDirty) return;
            try { ClearSceneDirtinessMethod?.Invoke(null, new object[] { sc }); }
            catch (Exception ex) { LabDebug.Swallow("RefCheck.ClearSceneDirtyIfWasClean", ex); }
        }

        // Khôi phục nguyên trạng mọi thuộc tính serialize (cả tham chiếu scene lẫn asset) từ bản chụp SerializedObject trước khi sửa
        internal static void RestoreSerializedSnapshot(SerializedObject snap, UnityEngine.Object target, bool wasObjDirty)
        {
            if (snap == null || target == null) return;
            bool isGo = target is GameObject;
            using (var dst = new SerializedObject(target))
            {
                var it = snap.GetIterator();
                if (it.Next(true))
                {
                    do
                    {
                        if (it.name == "m_Script" || it.name == "m_ObjectHideFlags"
                            || it.name == "m_CorrespondingSourceObject" || it.name == "m_PrefabInstance" || it.name == "m_PrefabAsset"
                            || it.name == "m_Father" || it.name == "m_Children"
                            || (isGo && it.name == "m_Component"))
                            continue;
                        dst.CopyFromSerializedProperty(it);
                    } while (it.Next(false));
                }
                dst.ApplyModifiedPropertiesWithoutUndo();
            }
            if (!wasObjDirty) EditorUtility.ClearDirty(target);
        }

        internal sealed class PostCheckDiff
        {
            public readonly List<Issue> NewBroken = new List<Issue>();
            public readonly List<Issue> NewUnassigned = new List<Issue>();
            public int PreExistingBrokenCount;
            public int PreExistingUnassignedCount;
            public int PreExistingCount => PreExistingBrokenCount + PreExistingUnassignedCount;
            public long Ms;

            // Chỉ cảnh báo khi có lỗi mới, hoặc còn lỗi broken có sẵn trên object vừa đụng tới (không làm ồn vì unassigned cũ)
            public bool HasAnyWarning => NewBroken.Count > 0 || NewUnassigned.Count > 0 || PreExistingBrokenCount > 0;

            public Dictionary<string, object> ToWarningsDict(string verb)
            {
                if (!HasAnyWarning) return null;
                var lines = new List<string>();
                int newTotal = NewBroken.Count + NewUnassigned.Count;
                if (newTotal > 0)
                {
                    var parts = new List<string>();
                    if (NewBroken.Count > 0) parts.Add(NewBroken.Count + " broken");
                    if (NewUnassigned.Count > 0) parts.Add(NewUnassigned.Count + " unassigned");
                    lines.Add("⚠ " + string.Join(", ", parts) + " (new since this " + verb + "):");
                    foreach (var b in NewBroken) lines.Add("  [broken] " + b.FormatLine(false));
                    foreach (var u in NewUnassigned) lines.Add("  [unassigned] " + u.FormatLine(false));
                    if (PreExistingCount > 0)
                        lines.Add("  (+" + PreExistingCount + " pre-existing issue" + (PreExistingCount == 1 ? "" : "s") + " on touched objects)");
                }
                else if (PreExistingBrokenCount > 0)
                {
                    lines.Add("⚠ " + PreExistingBrokenCount + " pre-existing broken issue" + (PreExistingBrokenCount == 1 ? " remains" : "s remain") + " on touched objects");
                }
                return new Dictionary<string, object>
                {
                    ["brokenCount"] = NewBroken.Count,
                    ["unassignedCount"] = NewUnassigned.Count,
                    ["preExistingCount"] = PreExistingCount,
                    ["preExistingBrokenCount"] = PreExistingBrokenCount,
                    ["broken"] = NewBroken.Select(x => (object)x.ToDict(false)).ToList(),
                    ["unassigned"] = NewUnassigned.Select(x => (object)x.ToDict(false)).ToList(),
                    ["lines"] = lines.Cast<object>().ToList(),
                    ["text"] = string.Join("\n", lines),
                    ["ms"] = Ms,
                };
            }
        }

        internal static HashSet<string> SnapshotObjectKeys(GameObject go)
        {
            var keys = new HashSet<string>(StringComparer.Ordinal);
            if (go == null) return keys;
            try
            {
                var list = new List<Issue>();
                ScanSingleGameObject(go, "", false, null, null, list);
                foreach (var it in list) keys.Add(it.Key);
                return keys;
            }
            finally { cachedYamlPath = null; cachedYamlText = null; }
        }

        internal static HashSet<string> SnapshotAssetKeys(UnityEngine.Object asset)
        {
            var keys = new HashSet<string>(StringComparer.Ordinal);
            if (asset == null) return keys;
            try
            {
                var list = new List<Issue>();
                ScanAssetObject(asset, AssetDatabase.GetAssetPath(asset), list);
                foreach (var it in list) keys.Add(it.Key);
                return keys;
            }
            finally { cachedYamlPath = null; cachedYamlText = null; }
        }

        // Quét nhanh toàn bộ lỗi broken hiện có trong target (dùng trước khi delete / remove để biết xóa có làm đứt dây nối của object khác không)
        internal static HashSet<string> SnapshotTargetBrokenKeys(Target t)
        {
            var keys = new HashSet<string>(StringComparer.Ordinal);
            if (t == null) return keys;
            try
            {
                var list = new List<Issue>();
                foreach (var sec in t.Sections)
                    foreach (var r in sec.Roots)
                        if (r != null) ScanHierarchy(r, "", t.Live, null, null, list, brokenOnly: true);
                foreach (var it in list)
                    if (it.Severity == "broken") keys.Add(it.Path + "|" + it.Key);
                return keys;
            }
            finally { cachedYamlPath = null; cachedYamlText = null; }
        }

        internal static PostCheckDiff DiffAfterEdit(
            IEnumerable<GameObject> inspectedObjects,
            IEnumerable<UnityEngine.Object> inspectedAssets,
            Dictionary<int, HashSet<string>> preIssues,
            HashSet<int> createdObjects,
            HashSet<int> createdComponents,
            Target targetForBrokenSweep,
            HashSet<string> preSceneBroken)
        {
            var sw = Stopwatch.StartNew();
            var diff = new PostCheckDiff();
            var seenBrokenLines = new HashSet<string>(StringComparer.Ordinal);
            try
            {
            if (inspectedObjects != null)
            {
                foreach (var go in inspectedObjects)
                {
                    if (go == null) continue;
                    var post = new List<Issue>();
                    ScanSingleGameObject(go, "", false, createdObjects, createdComponents, post);
                    preIssues.TryGetValue(go.GetInstanceID(), out var pre);
                    foreach (var it in post)
                    {
                        if (pre != null && pre.Contains(it.Key))
                        {
                            if (it.Severity == "broken") diff.PreExistingBrokenCount++;
                            else diff.PreExistingUnassignedCount++;
                        }
                        else if (it.Severity == "broken")
                        {
                            diff.NewBroken.Add(it);
                            seenBrokenLines.Add(it.Path + "|" + it.Key);
                        }
                        else
                        {
                            diff.NewUnassigned.Add(it);
                        }
                    }
                }
            }

            if (inspectedAssets != null)
            {
                foreach (var asset in inspectedAssets)
                {
                    if (asset == null) continue;
                    var post = new List<Issue>();
                    ScanAssetObject(asset, AssetDatabase.GetAssetPath(asset), post);
                    preIssues.TryGetValue(asset.GetInstanceID(), out var pre);
                    foreach (var it in post)
                    {
                        if (pre != null && pre.Contains(it.Key))
                        {
                            if (it.Severity == "broken") diff.PreExistingBrokenCount++;
                            else diff.PreExistingUnassignedCount++;
                        }
                        else if (it.Severity == "broken") diff.NewBroken.Add(it);
                        else diff.NewUnassigned.Add(it);
                    }
                }
            }

            // Nếu lệnh có xóa GameObject / gỡ Component, quét nhanh lỗi broken trên các object còn lại để bắt tham chiếu vừa bị làm đứt
            if (targetForBrokenSweep != null && preSceneBroken != null)
            {
                var allBroken = new List<Issue>();
                foreach (var sec in targetForBrokenSweep.Sections)
                    foreach (var r in sec.Roots)
                        if (r != null) ScanHierarchy(r, "", targetForBrokenSweep.Live, null, null, allBroken, brokenOnly: true);
                foreach (var it in allBroken)
                {
                    string sceneKey = it.Path + "|" + it.Key;
                    if (it.Severity == "broken" && !preSceneBroken.Contains(sceneKey) && seenBrokenLines.Add(sceneKey))
                        diff.NewBroken.Add(it);
                }
            }

            sw.Stop();
            diff.Ms = sw.ElapsedMilliseconds;
            return diff;
            }
            finally { cachedYamlPath = null; cachedYamlText = null; }
        }

        // ---------- Lõi quét GameObject / Asset / SerializedObject ----------

        static void ScanHierarchy(
            GameObject root, string file, bool live,
            HashSet<int> createdObjects, HashSet<int> createdComponents,
            List<Issue> issues, bool brokenOnly = false)
        {
            if (root == null) return;
            ScanSingleGameObject(root, file, live, createdObjects, createdComponents, issues, brokenOnly);
            var tr = root.transform;
            int childCount = tr.childCount;
            for (int i = 0; i < childCount; i++)
            {
                var child = tr.GetChild(i);
                if (child != null)
                    ScanHierarchy(child.gameObject, file, live, createdObjects, createdComponents, issues, brokenOnly);
            }
        }

        static void ScanSingleGameObject(
            GameObject go, string file, bool live,
            HashSet<int> createdObjects, HashSet<int> createdComponents,
            List<Issue> issues, bool brokenOnly = false)
        {
            if (go == null) return;
            string goPath = SafePathOf(go);

            // 1. Prefab con bị mất prefab gốc trên đĩa (chỉ báo ở gốc của prefab con bị mất để không lặp lại cho từng con)
            if (!live && PrefabUtility.IsPrefabAssetMissing(go)
                && (go.transform.parent == null || !PrefabUtility.IsPrefabAssetMissing(go.transform.parent.gameObject)))
            {
                issues.Add(new Issue
                {
                    Severity = "broken",
                    File = file,
                    Path = goPath,
                    Component = "PrefabInstance",
                    Field = "",
                    Problem = "missing source prefab asset",
                    Key = "PrefabInstance||broken|missingPrefab",
                });
            }

            // 2. Các component trên GameObject (cả <missing script>)
            var comps = go.GetComponents<Component>();
            var typeCounts = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var c in comps)
            {
                if (c == null) continue;
                string tn = c.GetType().Name;
                typeCounts[tn] = typeCounts.TryGetValue(tn, out var n) ? n + 1 : 1;
            }
            var typeSeen = new Dictionary<string, int>(StringComparer.Ordinal);
            bool isCreatedGo = !brokenOnly && createdObjects != null && createdObjects.Contains(go.GetInstanceID());

            for (int i = 0; i < comps.Length; i++)
            {
                var comp = comps[i];
                if ((object)comp == null || comp == null)
                {
                    string sguid = MissingScriptGuid(go, i, file);
                    string why = DiagnoseMissingScript(sguid, file, out string unloaded);
                    issues.Add(new Issue
                    {
                        Severity = "broken",
                        File = file,
                        Path = goPath,
                        Component = "<missing script>",
                        Field = "",
                        Problem = "missing script component (script deleted, GUID changed, or failed to compile)" + why,
                        Key = "<missing script>|#" + i + "|broken|missingScript",
                        ScriptGuid = sguid,
                        UnloadedScript = unloaded,
                    });
                    continue;
                }

                // Bỏ qua Transform / RectTransform / CanvasRenderer: không có tham chiếu hay sự kiện người dùng gán, tiết kiệm >50% SerializedObject
                if (comp is Transform || comp is CanvasRenderer) continue;

                string tn = comp.GetType().Name;
                int idx = typeSeen.TryGetValue(tn, out var s) ? s : 0;
                typeSeen[tn] = idx + 1;
                string compLabel = typeCounts[tn] > 1 ? tn + "#" + idx : tn;

                bool checkUnassigned = !brokenOnly && IsProjectScript(comp);
                var recordedFields = new HashSet<string>(StringComparer.Ordinal);
                ScanSerializedObject(comp, file, goPath, compLabel, checkUnassigned, brokenOnly, issues, recordedFields);

                // Kiểm tra lỗi shader hồng / thiếu material trên Renderer
                if (comp is Renderer rend)
                    CheckRendererMaterials(rend, file, goPath, compLabel, brokenOnly, issues, recordedFields);

                // 3. Object hoặc component vừa tạo trong lượt edit hiện tại: cảnh báo component rỗng thường bị quên gán
                if (!brokenOnly && (isCreatedGo || (createdComponents != null && createdComponents.Contains(comp.GetInstanceID()))))
                {
                    CheckNewlyCreatedComponent(comp, file, goPath, compLabel, issues, recordedFields);
                }
            }
        }

        static void ScanAssetObject(UnityEngine.Object asset, string file, List<Issue> issues, bool brokenOnly = false)
        {
            if (asset == null || asset is Texture || asset is Mesh || asset is AudioClip || asset is AnimationClip || asset is Font)
                return;
            string assetPath = !string.IsNullOrEmpty(file) ? file : AssetDatabase.GetAssetPath(asset);
            if (string.IsNullOrEmpty(assetPath)) assetPath = asset.name;
            string compLabel = asset.GetType().Name;
            bool checkUnassigned = !brokenOnly && IsProjectScript(asset);
            ScanSerializedObject(asset, file, assetPath, compLabel, checkUnassigned, brokenOnly, issues, null);
            if (asset is Material matAsset)
                CheckMaterialShader(matAsset, file, assetPath, compLabel, "shader", issues);
        }

        static void CheckRendererMaterials(Renderer rend, string file, string goPath, string compLabel, bool brokenOnly, List<Issue> issues, HashSet<string> recordedFields)
        {
            var mats = rend.sharedMaterials;
            if (mats == null) return;
            for (int mi = 0; mi < mats.Length; mi++)
            {
                var mat = mats[mi];
                string field = "m_Materials[" + mi + "]";
                if (mat == null)
                {
                    if (!brokenOnly && (recordedFields == null || !recordedFields.Contains("m_Materials.Array.data[" + mi + "]")))
                    {
                        issues.Add(new Issue
                        {
                            Severity = "unassigned",
                            File = file,
                            Path = goPath,
                            Component = compLabel,
                            Field = field,
                            Problem = "null material slot on Renderer (will render pink/missing)",
                            Key = compLabel + "|" + field + "|unassigned|nullMat",
                        });
                    }
                    continue;
                }
                CheckMaterialShader(mat, file, goPath, compLabel, field, issues);
            }
        }

        static void CheckMaterialShader(Material mat, string file, string ownerPath, string compLabel, string field, List<Issue> issues)
        {
            if (mat == null) return;
            var sh = mat.shader;
            if (sh == null || string.Equals(sh.name, "Hidden/InternalErrorShader", StringComparison.Ordinal))
            {
                issues.Add(new Issue
                {
                    Severity = "broken",
                    File = file,
                    Path = ownerPath,
                    Component = compLabel,
                    Field = field,
                    Problem = $"material '{mat.name}' uses missing/error shader ({sh?.name ?? "null"}) — renders pink",
                    Key = compLabel + "|" + field + "|broken|pinkShader",
                });
                return;
            }
            try
            {
                string shPath = AssetDatabase.GetAssetPath(sh);
                bool isProjectShader = !string.IsNullOrEmpty(shPath)
                    && (shPath.StartsWith("Assets/", StringComparison.OrdinalIgnoreCase) || shPath.StartsWith("Packages/", StringComparison.OrdinalIgnoreCase));
                if (isProjectShader && ShaderUtil.ShaderHasError(sh))
                {
                    string errMsg = "shader compile error";
                    var msgs = ShaderUtil.GetShaderMessages(sh);
                    if (msgs != null)
                    {
                        foreach (var msg in msgs)
                        {
                            if (msg.severity == UnityEditor.Rendering.ShaderCompilerMessageSeverity.Error && !string.IsNullOrEmpty(msg.message))
                            {
                                errMsg = msg.message;
                                break;
                            }
                        }
                    }
                    issues.Add(new Issue
                    {
                        Severity = "broken",
                        File = file,
                        Path = ownerPath,
                        Component = compLabel,
                        Field = field,
                        Problem = $"shader '{sh.name}' on material '{mat.name}' has compile error: {errMsg}",
                        Key = compLabel + "|" + field + "|broken|shaderError",
                    });
                    return;
                }
            }
            catch (Exception ex) { LabDebug.Swallow("RefCheck.CheckMaterialShader", ex); }
            // Phát hiện Built-in Standard / Legacy shader dùng trong dự án URP / HDRP (luôn bị hồng)
            var srp = UnityEngine.Rendering.GraphicsSettings.currentRenderPipeline;
            if (srp != null && (sh.name == "Standard" || sh.name == "Standard (Specular setup)"
                || sh.name.StartsWith("Legacy Shaders/", StringComparison.Ordinal)
                || sh.name.StartsWith("Mobile/", StringComparison.Ordinal)))
            {
                issues.Add(new Issue
                {
                    Severity = "broken",
                    File = file,
                    Path = ownerPath,
                    Component = compLabel,
                    Field = field,
                    Problem = $"material '{mat.name}' uses Built-in shader '{sh.name}' under active SRP ({srp.GetType().Name}) — renders pink",
                    Key = compLabel + "|" + field + "|broken|srpMismatch",
                });
            }
        }

        static void CheckNewlyCreatedComponent(
            Component comp, string file, string goPath, string compLabel,
            List<Issue> issues, HashSet<string> recordedFields)
        {
            if (comp is Animator anim && anim.runtimeAnimatorController == null && (recordedFields == null || !recordedFields.Contains("m_Controller")))
            {
                issues.Add(new Issue
                {
                    Severity = "unassigned",
                    File = file,
                    Path = goPath,
                    Component = compLabel,
                    Field = "runtimeAnimatorController",
                    Problem = "Animator has no AnimatorController assigned",
                    Key = compLabel + "|runtimeAnimatorController|unassigned|newComp",
                });
            }
            else if (comp is AudioSource aud && aud.clip == null && (recordedFields == null || !recordedFields.Contains("m_audioClip")))
            {
                issues.Add(new Issue
                {
                    Severity = "unassigned",
                    File = file,
                    Path = goPath,
                    Component = compLabel,
                    Field = "clip",
                    Problem = "AudioSource has no AudioClip assigned",
                    Key = compLabel + "|clip|unassigned|newComp",
                });
            }
            else if (comp is SpriteRenderer sr && sr.sprite == null && (recordedFields == null || !recordedFields.Contains("m_Sprite")))
            {
                issues.Add(new Issue
                {
                    Severity = "unassigned",
                    File = file,
                    Path = goPath,
                    Component = compLabel,
                    Field = "sprite",
                    Problem = "SpriteRenderer has no Sprite assigned",
                    Key = compLabel + "|sprite|unassigned|newComp",
                });
            }
#if UNITYLAB_UGUI
            else if (comp is UnityEngine.UI.Image img && img.sprite == null && (recordedFields == null || !recordedFields.Contains("m_Sprite")))
            {
                issues.Add(new Issue
                {
                    Severity = "unassigned",
                    File = file,
                    Path = goPath,
                    Component = compLabel,
                    Field = "sprite",
                    Problem = "Image has no Sprite assigned (solid quad only)",
                    Key = compLabel + "|sprite|unassigned|newComp",
                });
            }
#endif
        }

        static void ScanSerializedObject(
            UnityEngine.Object target, string file, string objPath, string compLabel,
            bool checkUnassigned, bool brokenOnly, List<Issue> issues, HashSet<string> recordedFields)
        {
            SerializedObject so;
            try { so = new SerializedObject(target); }
            catch (Exception ex) { LabDebug.Swallow("RefCheck.ScanSerializedObject", ex); return; }

            try
            {
            var it = so.GetIterator();
            bool enterChildren = true;
            while (it.NextVisible(enterChildren))
            {
                enterChildren = false;
                if (it.name == "m_Script") continue;

                var pt = it.propertyType;
                if (pt == SerializedPropertyType.ArraySize || pt == SerializedPropertyType.String)
                    continue;

                if (pt == SerializedPropertyType.ObjectReference)
                {
                    if (it.objectReferenceValue == null)
                    {
                        bool isBroken = it.objectReferenceInstanceIDValue != 0 || !ReferenceEquals(it.objectReferenceValue, null);
                        if (isBroken)
                        {
                            string cleanField = CleanPropPath(it.propertyPath);
                            string expected = CleanPtrType(it.type);
                            recordedFields?.Add(it.propertyPath);
                            issues.Add(new Issue
                            {
                                Severity = "broken",
                                File = file,
                                Path = objPath,
                                Component = compLabel,
                                Field = cleanField,
                                Problem = "missing reference (target object or asset was deleted, expected " + expected + ")",
                                Key = compLabel + "|" + cleanField + "|broken|missingRef",
                            });
                        }
                        else if (checkUnassigned && !brokenOnly && !ShouldSuppressUnassignedField(target, it.propertyPath))
                        {
                            string cleanField = CleanPropPath(it.propertyPath);
                            string expected = CleanPtrType(it.type);
                            recordedFields?.Add(it.propertyPath);
                            issues.Add(new Issue
                            {
                                Severity = "unassigned",
                                File = file,
                                Path = objPath,
                                Component = compLabel,
                                Field = cleanField,
                                Problem = "unassigned reference (" + expected + ")",
                                Key = compLabel + "|" + cleanField + "|unassigned|nullRef",
                            });
                        }
                    }
                    continue;
                }

                if (pt == SerializedPropertyType.Generic || pt == SerializedPropertyType.ManagedReference)
                {
                    if (!it.isArray)
                    {
                        var calls = it.FindPropertyRelative("m_PersistentCalls.m_Calls");
                        if (calls != null && calls.isArray)
                        {
                            CheckUnityEvent(target, file, objPath, compLabel, it.propertyPath, calls, issues);
                            continue; // không đi sâu vào m_Arguments.m_ObjectArgument bên trong UnityEvent
                        }
                        enterChildren = it.depth < 6;
                    }
                    else
                    {
                        // Giới hạn mảng lớn (mesh / bảng dữ liệu lớn) để quét luôn nhanh
                        enterChildren = it.arraySize <= 256 && it.depth < 6;
                    }
                }
            }
            }
            finally
            {
                so.Dispose();
            }
        }

        // ---------- Kiểm tra UnityEvent persistent listeners ----------

        static void CheckUnityEvent(
            UnityEngine.Object owner, string file, string objPath, string compLabel,
            string rawEventPropPath, SerializedProperty calls, List<Issue> issues)
        {
            string eventField = CleanPropPath(rawEventPropPath);
            int n = calls.arraySize;
            Type[] dynamicArgTypes = null;
            bool dynamicResolved = false;

            for (int i = 0; i < n; i++)
            {
                var elem = calls.GetArrayElementAtIndex(i);
                var stateProp = elem.FindPropertyRelative("m_CallState");
                if (stateProp != null && stateProp.intValue == 0) continue; // Off

                string slot = eventField + "[" + i + "]";
                var targetProp = elem.FindPropertyRelative("m_Target");
                var methodProp = elem.FindPropertyRelative("m_MethodName");
                var modeProp = elem.FindPropertyRelative("m_Mode");
                int mode = modeProp != null ? modeProp.intValue : 1;
                string methodName = methodProp != null ? methodProp.stringValue : "";

                if (targetProp == null || targetProp.objectReferenceValue == null)
                {
                    bool missingObj = targetProp != null && (targetProp.objectReferenceInstanceIDValue != 0 || !ReferenceEquals(targetProp.objectReferenceValue, null));
                    issues.Add(new Issue
                    {
                        Severity = "broken",
                        File = file,
                        Path = objPath,
                        Component = compLabel,
                        Field = slot,
                        Problem = missingObj
                            ? "persistent listener target is missing (deleted object or component)"
                            : "persistent listener target is null",
                        Key = compLabel + "|" + slot + "|broken|listenerTarget",
                    });
                    continue;
                }

                var targetObj = targetProp.objectReferenceValue;
                var targetType = targetObj.GetType();

                if (string.IsNullOrEmpty(methodName))
                {
                    issues.Add(new Issue
                    {
                        Severity = "broken",
                        File = file,
                        Path = objPath,
                        Component = compLabel,
                        Field = slot,
                        Problem = "persistent listener has no method selected (target " + targetType.Name + ")",
                        Key = compLabel + "|" + slot + "|broken|emptyMethod",
                    });
                    continue;
                }

                // Nếu mode == Object (2), kiểm tra luôn tham số Object có bị gãy tham chiếu không
                if (mode == (int)PersistentListenerMode.Object)
                {
                    var objArg = elem.FindPropertyRelative("m_Arguments.m_ObjectArgument");
                    if (objArg != null && objArg.objectReferenceValue == null
                        && (objArg.objectReferenceInstanceIDValue != 0 || !ReferenceEquals(objArg.objectReferenceValue, null)))
                    {
                        issues.Add(new Issue
                        {
                            Severity = "broken",
                            File = file,
                            Path = objPath,
                            Component = compLabel,
                            Field = slot,
                            Problem = "persistent listener Object argument is missing (deleted asset or object)",
                            Key = compLabel + "|" + slot + "|broken|listenerObjArg",
                        });
                    }
                }

                if (mode == (int)PersistentListenerMode.EventDefined && !dynamicResolved)
                {
                    dynamicResolved = true;
                    dynamicArgTypes = ResolveUnityEventDynamicArgs(owner.GetType(), rawEventPropPath);
                }

                string sigProblem = ValidateListenerMethod(targetType, methodName, (PersistentListenerMode)mode, dynamicArgTypes);
                if (sigProblem != null)
                {
                    issues.Add(new Issue
                    {
                        Severity = "broken",
                        File = file,
                        Path = objPath,
                        Component = compLabel,
                        Field = slot,
                        Problem = sigProblem,
                        Key = compLabel + "|" + slot + "|broken|method:" + methodName,
                    });
                }
            }
        }

        // Khớp đúng runtime UnityEventBase của Unity 6000.3: đi ngược chuỗi kế thừa với DeclaredOnly để thấy cả private / protected /
        // internal / public, cả instance lẫn static trên lớp con và lớp cha; bắt buộc kiểu trả về là void.
        static string ValidateListenerMethod(Type targetType, string methodName, PersistentListenerMode mode, Type[] dynamicArgs)
        {
            var candidates = new List<MethodInfo>();
            bool sawStatic = false;
            for (var t = targetType; t != null && t != typeof(object); t = t.BaseType)
            {
                foreach (var m in t.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                {
                    if (m.Name == methodName && !m.IsGenericMethodDefinition)
                        candidates.Add(m);
                }
                if (candidates.Count == 0 && !sawStatic)
                {
                    foreach (var m in t.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                        if (m.Name == methodName && !m.IsGenericMethodDefinition) { sawStatic = true; break; }
                }
            }

            if (candidates.Count == 0)
                return sawStatic
                    ? "method " + targetType.Name + "." + methodName + " is static (UnityEvent listeners must be instance methods)"
                    : "method " + targetType.Name + "." + methodName + " does not exist";

            bool sawNonVoid = false;
            foreach (var m in candidates)
            {
                var ps = m.GetParameters();
                bool sigOk = false;
                switch (mode)
                {
                    case PersistentListenerMode.Void:
                        sigOk = ps.Length == 0;
                        break;
                    case PersistentListenerMode.Int:
                        sigOk = ps.Length == 1 && !ps[0].ParameterType.IsByRef && (ps[0].ParameterType == typeof(int) || ps[0].ParameterType.IsEnum);
                        break;
                    case PersistentListenerMode.Float:
                        sigOk = ps.Length == 1 && !ps[0].ParameterType.IsByRef && ps[0].ParameterType == typeof(float);
                        break;
                    case PersistentListenerMode.String:
                        sigOk = ps.Length == 1 && !ps[0].ParameterType.IsByRef && ps[0].ParameterType == typeof(string);
                        break;
                    case PersistentListenerMode.Bool:
                        sigOk = ps.Length == 1 && !ps[0].ParameterType.IsByRef && ps[0].ParameterType == typeof(bool);
                        break;
                    case PersistentListenerMode.Object:
                        sigOk = ps.Length == 1 && !ps[0].ParameterType.IsByRef && typeof(UnityEngine.Object).IsAssignableFrom(ps[0].ParameterType);
                        break;
                    case PersistentListenerMode.EventDefined:
                        if (dynamicArgs == null)
                        {
                            // Không suy ra được kiểu generic của sự kiện -> chỉ kiểm kiểu trả về void
                            if (m.ReturnType == typeof(void)) return null;
                            sawNonVoid = true;
                            continue;
                        }
                        if (ps.Length == dynamicArgs.Length)
                        {
                            bool ok = true;
                            for (int i = 0; i < ps.Length; i++)
                                if (ps[i].ParameterType.IsByRef || !ps[i].ParameterType.IsAssignableFrom(dynamicArgs[i])) { ok = false; break; }
                            sigOk = ok;
                        }
                        break;
                    default:
                        return null;
                }
                if (sigOk)
                {
                    if (m.ReturnType == typeof(void)) return null;
                    sawNonVoid = true;
                }
            }
            if (sawNonVoid)
                return "method " + targetType.Name + "." + methodName + " signature does not match listener mode " + mode + " (must return void)";
            return "method " + targetType.Name + "." + methodName + " signature does not match listener mode " + mode;
        }

        static Type[] ResolveUnityEventDynamicArgs(Type ownerType, string rawPropPath)
        {
            try
            {
                // Dò đường dẫn thuộc tính (bỏ .Array.data[i]) trên cây kiểu CLR để tìm UnityEvent<T0, ...>
                Type cur = ownerType;
                foreach (var part in rawPropPath.Split('.'))
                {
                    if (cur == null || part == "Array") continue;
                    if (part.StartsWith("data[", StringComparison.Ordinal))
                    {
                        if (cur.IsArray) cur = cur.GetElementType();
                        else if (cur.IsGenericType) cur = cur.GetGenericArguments()[0];
                        continue;
                    }
                    FieldInfo fi = null;
                    for (var t = cur; t != null && t != typeof(object); t = t.BaseType)
                    {
                        fi = t.GetField(part, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                        if (fi != null) break;
                    }
                    if (fi == null) return null;
                    cur = fi.FieldType;
                }
                for (var t = cur; t != null && t != typeof(object); t = t.BaseType)
                {
                    if (t.IsGenericType)
                    {
                        var def = t.GetGenericTypeDefinition();
                        if (def.Namespace == "UnityEngine.Events" && def.Name.StartsWith("UnityEvent`", StringComparison.Ordinal))
                            return t.GetGenericArguments();
                    }
                }
                if (cur != null && typeof(UnityEvent).IsAssignableFrom(cur))
                    return Type.EmptyTypes;
            }
            catch (Exception ex) { LabDebug.Swallow("RefCheck.ResolveDynamicUnityEventArgs", ex); /* không suy ra được -> bỏ qua kiểm chữ ký dynamic */ }
            return null;
        }

        // ---------- Phân loại script của game so với component dựng sẵn / gói ngoài ----------

        static bool IsProjectScript(UnityEngine.Object obj)
        {
            if (obj == null) return false;
            var t = obj.GetType();
            if (ProjectScriptCache.TryGetValue(t, out var cached)) return cached;

            bool result = ComputeIsProjectScript(obj, t);
            ProjectScriptCache[t] = result;
            return result;
        }

        static bool ComputeIsProjectScript(UnityEngine.Object obj, Type t)
        {
            if (!(obj is MonoBehaviour) && !(obj is ScriptableObject)) return false;
            if (typeof(Editor).IsAssignableFrom(t) || typeof(EditorWindow).IsAssignableFrom(t)) return false;

            string ns = t.Namespace ?? "";
            if (ns.StartsWith("UnityEngine", StringComparison.Ordinal)
                || ns.StartsWith("UnityEditor", StringComparison.Ordinal)
                || ns.StartsWith("TMPro", StringComparison.Ordinal)
                || ns.StartsWith("Unity.", StringComparison.Ordinal)
                || ns.StartsWith("UnityLab", StringComparison.Ordinal)
                || ns.StartsWith("PsAssistant", StringComparison.Ordinal)
                || ns.StartsWith("MoreMountains", StringComparison.Ordinal)
                || ns.StartsWith("Voodoo", StringComparison.Ordinal)
                || ns.StartsWith("UnityGameFramework", StringComparison.Ordinal)
                || ns.StartsWith("DG.Tweening", StringComparison.Ordinal)
                || ns.StartsWith("Sirenix", StringComparison.Ordinal)
                || ns.StartsWith("NaughtyAttributes", StringComparison.Ordinal)
                || ns.StartsWith("Spine", StringComparison.Ordinal)
                || ns.StartsWith("I2.Loc", StringComparison.Ordinal)
                || ns.StartsWith("Cinemachine", StringComparison.Ordinal)
                || ns.StartsWith("PrimeTween", StringComparison.Ordinal)
                || ns.StartsWith("Cysharp", StringComparison.Ordinal))
                return false;

            string asm = t.Assembly.GetName().Name ?? "";
            if (asm.StartsWith("UnityEngine", StringComparison.Ordinal)
                || asm.StartsWith("UnityEditor", StringComparison.Ordinal)
                || asm.StartsWith("Unity.", StringComparison.Ordinal)
                || asm.StartsWith("UnityLab", StringComparison.Ordinal)
                || asm.StartsWith("MoreMountains", StringComparison.Ordinal)
                || asm.StartsWith("UnityGameFramework", StringComparison.Ordinal)
                || asm.StartsWith("Sirenix", StringComparison.Ordinal))
                return false;

            MonoScript ms = null;
            if (obj is MonoBehaviour mb) ms = MonoScript.FromMonoBehaviour(mb);
            else if (obj is ScriptableObject so) ms = MonoScript.FromScriptableObject(so);
            if (ms == null) return false;

            string path = (AssetDatabase.GetAssetPath(ms) ?? "").Replace('\\', '/');
            if (!path.StartsWith("Assets/", StringComparison.Ordinal)) return false;
            if (path.StartsWith("Assets/UnityLab/", StringComparison.OrdinalIgnoreCase)
                || path.StartsWith("Assets/LabCode.PsdUiBridge/", StringComparison.OrdinalIgnoreCase)
                || path.StartsWith("Assets/Plugins/", StringComparison.OrdinalIgnoreCase)
                || path.StartsWith("Assets/ThirdParty/", StringComparison.OrdinalIgnoreCase)
                || path.StartsWith("Assets/ExternalPlugins/", StringComparison.OrdinalIgnoreCase)
                || path.StartsWith("Assets/Feel/", StringComparison.OrdinalIgnoreCase)
                || path.StartsWith("Assets/Voodoo/", StringComparison.OrdinalIgnoreCase)
                || path.StartsWith("Assets/Demigiant/", StringComparison.OrdinalIgnoreCase)
                || path.StartsWith("Assets/Sirenix/", StringComparison.OrdinalIgnoreCase)
                || path.StartsWith("Assets/Spine/", StringComparison.OrdinalIgnoreCase)
                || path.StartsWith("Assets/TextMesh Pro/", StringComparison.OrdinalIgnoreCase))
                return false;

            return true;
        }

        // Bỏ qua báo oan unassigned cho field đánh dấu [ReadOnly]/[Optional] hoặc field tự lấy qua [RequireComponent] trên cùng GameObject
        static bool ShouldSuppressUnassignedField(UnityEngine.Object target, string rawPropPath)
        {
            if (target == null || string.IsNullOrEmpty(rawPropPath)) return false;
            int dot = rawPropPath.IndexOf('.');
            string topField = dot >= 0 ? rawPropPath.Substring(0, dot) : rawPropPath;
            var ownerType = target.GetType();
            string cacheKey = ownerType.FullName + "|" + topField;

            if (!FieldRuleCache.TryGetValue(cacheKey, out var rule))
            {
                rule = new FieldRuleInfo();
                FieldInfo fi = null;
                for (var cur = ownerType; cur != null && cur != typeof(object); cur = cur.BaseType)
                {
                    fi = cur.GetField(topField, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                    if (fi != null) break;
                }
                if (fi != null)
                {
                    foreach (var attr in fi.GetCustomAttributes(true))
                    {
                        string an = attr.GetType().Name;
                        if (an == "ReadOnlyAttribute" || an == "OptionalAttribute" || an == "CanBeNullAttribute")
                        {
                            rule.HasReadOnlyOrOptionalAttr = true;
                            break;
                        }
                    }
                    if (!rule.HasReadOnlyOrOptionalAttr && dot < 0 && typeof(Component).IsAssignableFrom(fi.FieldType))
                    {
                        foreach (RequireComponent rc in ownerType.GetCustomAttributes(typeof(RequireComponent), true))
                        {
                            if ((rc.m_Type0 != null && fi.FieldType.IsAssignableFrom(rc.m_Type0))
                                || (rc.m_Type1 != null && fi.FieldType.IsAssignableFrom(rc.m_Type1))
                                || (rc.m_Type2 != null && fi.FieldType.IsAssignableFrom(rc.m_Type2)))
                            {
                                rule.RequiredSiblingType = fi.FieldType;
                                break;
                            }
                        }
                    }
                }
                FieldRuleCache[cacheKey] = rule;
            }

            if (rule.HasReadOnlyOrOptionalAttr) return true;
            if (rule.RequiredSiblingType != null && target is Component comp && comp.GetComponent(rule.RequiredSiblingType) != null)
                return true;
            return false;
        }

        static string SafePathOf(GameObject go)
        {
            try
            {
                string p = Target.PathOf(go);
                return string.IsNullOrEmpty(p) ? go.name : p;
            }
            catch (Exception ex) { LabDebug.Swallow("RefCheck.SafePathOf", ex); return go != null ? go.name : "?"; }
        }

        static string CleanPropPath(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return "";
            return raw.Replace(".Array.data[", "[");
        }

        static string CleanPtrType(string rawType)
        {
            if (string.IsNullOrEmpty(rawType)) return "Object";
            string s = rawType;
            if (s.StartsWith("PPtr<$", StringComparison.Ordinal) && s.EndsWith(">", StringComparison.Ordinal))
                s = s.Substring(6, s.Length - 7);
            else if (s.StartsWith("PPtr<", StringComparison.Ordinal) && s.EndsWith(">", StringComparison.Ordinal))
                s = s.Substring(5, s.Length - 6);
            return s;
        }
    }
}
