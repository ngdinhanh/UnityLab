// Cầu nối với app khi Editor đang mở (không cần mạng, không mở cổng): thư mục Library/PsAssistantUI/
//   status.json        nhịp tim mỗi ~1 giây: { v, pid, project, unity, compiling, playing, updating, t (ms Unix) }
//   inbox/<id>.json    app thả lệnh: { id, cmd: "ping" | "import" (folder, outRoot, shot) | "open" (prefab) | "play" / "playshot" / "stop" (Play.cs) }
//   results/<id>.json  kết quả: { id, ok, ... } (import: như ImportResult)
// Lệnh chỉ chạy khi Editor rảnh (không biên dịch, không import asset); đang Play chỉ chạy lệnh của Play.cs. Library/ không vào git.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using UnityEditor;
using UnityEngine;

namespace PsAssistant.UI.Editor
{
    [InitializeOnLoad]
    public static class Bridge
    {
        public const string Version = "0.2.0"; // 0.2: play / playshot / stop (Play.cs)
        static readonly string Dir = Path.GetFullPath(Path.Combine(Application.dataPath, "..", "Library", "PsAssistantUI"));
        static double next;
        const double BeatSeconds = 2.0;
        static double nextBeat;
        static string lastSig;
        static readonly int SelfPid = Process.GetCurrentProcess().Id;
        static readonly string ProjectDir = Path.GetFullPath(Path.Combine(Application.dataPath, ".."));

        static Bridge()
        {
            if (Application.isBatchMode) return; // batchmode đi đường -executeMethod (Batch.cs)
            StartInboxLoop();
        }

        static bool inboxHooked;
        internal static void StartInboxLoop()
        {
            if (inboxHooked || Application.isBatchMode) return;
            inboxHooked = true;
            Directory.CreateDirectory(Path.Combine(Dir, "inbox"));
            Directory.CreateDirectory(Path.Combine(Dir, "results"));
            EditorApplication.update += Tick;
        }

        static void Tick()
        {
            if (EditorApplication.timeSinceStartup < next) return;
            next = EditorApplication.timeSinceStartup + 1.0;
            bool paused = UnityLab.BridgeServer.IsPaused;
            // đang Play vẫn nhận lệnh của Play.cs (chụp lúc chơi, dừng); đang chuyển Play / biên dịch thì chờ
            bool playing = EditorApplication.isPlaying && !UnityLab.CompileWatch.Compiling;
            bool busy = UnityLab.CompileWatch.Compiling || EditorApplication.isUpdating || (EditorApplication.isPlayingOrWillChangePlaymode && !EditorApplication.isPlaying);
            // Nhịp tim cho app external-tool (coi gói là sống khi t mới hơn 5 s): ghi ngay khi trạng thái đổi (vào / ra Play, biên dịch...), không đổi
            // thì chỉ ghi lại mỗi BeatSeconds (đủ dưới 5 s), thay vì ghi đĩa mỗi giây suốt phiên.
            bool compilingNow = EditorApplication.isCompiling, playingNow = EditorApplication.isPlaying, updatingNow = EditorApplication.isUpdating;
            string sig = (compilingNow ? "c" : "") + (playingNow ? "p" : "") + (updatingNow ? "u" : "") + (paused ? "z" : "");
            if (sig != lastSig || EditorApplication.timeSinceStartup >= nextBeat)
            {
                try
                {
                    Write("status.json", new Dictionary<string, object>
                    {
                        ["v"] = Version, ["pid"] = SelfPid, ["project"] = ProjectDir,
                        ["unity"] = Application.unityVersion, ["compiling"] = compilingNow, ["playing"] = playingNow,
                        ["updating"] = updatingNow, ["paused"] = paused, ["t"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    });
                    lastSig = sig;
                    nextBeat = EditorApplication.timeSinceStartup + BeatSeconds;
                }
                catch (Exception ex) { UnityLab.LabDebug.Swallow("Bridge.WriteStatus", ex); }
            }
            if (busy) return;
            string[] files;
            try { files = Directory.GetFiles(Path.Combine(Dir, "inbox"), "*.json"); }
            catch (Exception ex) { UnityLab.LabDebug.Swallow("Bridge.ListInbox", ex); return; }
            Array.Sort(files, StringComparer.Ordinal);
            foreach (var f in files)
            {
                string id = Path.GetFileNameWithoutExtension(f);
                if (string.IsNullOrEmpty(id) || id.IndexOf("..", StringComparison.Ordinal) >= 0 || id.IndexOf('/') >= 0 || id.IndexOf('\\') >= 0 || id.IndexOf(':') >= 0)
                {
                    try { File.Delete(f); } catch (Exception dex) { UnityLab.LabDebug.Swallow("Bridge.DeleteBadId", dex); }
                    continue;
                }
                if (paused)
                {
                    try { File.Delete(f); } catch (Exception dex) { UnityLab.LabDebug.Swallow("Bridge.DeletePaused", dex); }
                    Write(Path.Combine("results", id + ".json"), new Dictionary<string, object>
                    {
                        ["id"] = id,
                        ["ok"] = false,
                        ["code"] = "paused",
                        ["paused"] = true,
                        ["error"] = UnityLab.BridgeServer.PausedMessage,
                    });
                    continue;
                }
                Dictionary<string, object> res;
                try
                {
                    var cmd = Json.Parse(File.ReadAllText(f)) as Dictionary<string, object>;
                    if (playing && !Play.WhilePlaying(Json.S(cmd, "cmd"))) continue; // lệnh dựng / mở chờ hết Play
                    File.Delete(f); // nhận rồi: lỗi giữa chừng cũng không chạy lại vòng sau
                    res = Handle(cmd);
                }
                catch (Exception e)
                {
                    try { File.Delete(f); } catch (Exception dex) { UnityLab.LabDebug.Swallow("Bridge.DeleteFailed", dex); }
                    res = new Dictionary<string, object> { ["ok"] = false, ["error"] = e.Message };
                }
                res["id"] = id;
                Write(Path.Combine("results", id + ".json"), res);
                return; // mỗi nhịp một lệnh: import có thể làm Unity biên dịch / import lại, để nhịp sau
            }
        }

        static bool IsSafeAssetsPath(string p, string requiredExt = null)
        {
            if (string.IsNullOrWhiteSpace(p)) return false;
            string norm = p.Trim().Replace('\\', '/');
            if (!norm.StartsWith("Assets/", StringComparison.OrdinalIgnoreCase) || norm.IndexOf("..", StringComparison.Ordinal) >= 0)
                return false;
            if (requiredExt != null && !norm.EndsWith(requiredExt, StringComparison.OrdinalIgnoreCase))
                return false;
            string ext = Path.GetExtension(norm).ToLowerInvariant();
            if (ext == ".cs" || ext == ".dll" || ext == ".asmdef" || ext == ".asmref" || ext == ".rsp")
                return false;
            string assetsPrefix = Path.GetFullPath(Path.Combine(ProjectDir, "Assets")) + Path.DirectorySeparatorChar;
            string full = Path.GetFullPath(Path.Combine(ProjectDir, norm.Replace('/', Path.DirectorySeparatorChar)));
            return full.StartsWith(assetsPrefix, StringComparison.OrdinalIgnoreCase);
        }

        static bool IsSafeOutputFile(string p)
        {
            if (string.IsNullOrWhiteSpace(p)) return true;
            string ext = Path.GetExtension(p.Trim()).ToLowerInvariant();
            return ext != ".cs" && ext != ".dll" && ext != ".asmdef" && ext != ".asmref" && ext != ".rsp" && ext != ".exe";
        }

        // Cũng được cổng HTTP của UnityLab gọi (UnityLab.BridgeServer, POST /cmd): cùng lệnh, không chờ nhịp 1 giây.
        internal static Dictionary<string, object> Handle(Dictionary<string, object> cmd)
        {
            if (cmd == null)
                return new Dictionary<string, object> { ["ok"] = false, ["error"] = "invalid command payload" };
            if (UnityLab.BridgeServer.IsPaused)
            {
                return new Dictionary<string, object>
                {
                    ["ok"] = false,
                    ["code"] = "paused",
                    ["paused"] = true,
                    ["error"] = UnityLab.BridgeServer.PausedMessage,
                };
            }
            switch (Json.S(cmd, "cmd"))
            {
                case "ping":
                    return new Dictionary<string, object> { ["ok"] = true, ["v"] = Version, ["unity"] = Application.unityVersion };
                case "import":
                {
                    string outRoot = Json.S(cmd, "outRoot", Importer.DefaultOutRoot);
                    string shotOut = Json.S(cmd, "shot");
                    if (!IsSafeAssetsPath(outRoot) || !IsSafeOutputFile(shotOut))
                        return new Dictionary<string, object> { ["ok"] = false, ["error"] = "invalid import path" };
                    var r = Importer.Import(Json.S(cmd, "folder"), outRoot, shotOut).ToDict();
                    // mở prefab vừa dựng cho người dùng xem
                    if ((bool)r["ok"] && Json.S(cmd, "select", "1") != "0")
                    {
                        var asset = AssetDatabase.LoadAssetAtPath<GameObject>((string)r["prefab"]);
                        if (asset != null) { Selection.activeObject = asset; EditorGUIUtility.PingObject(asset); }
                    }
                    return r;
                }
                case "bind": return Importer.Bind(cmd);
                case "shotscene":
                {
                    // chụp một màn trong scene khi Editor đang mở (Shot.RenderSceneObject mở thêm rồi đóng không lưu)
                    int.TryParse(Json.S(cmd, "w", "0"), out var w);
                    int.TryParse(Json.S(cmd, "h", "0"), out var h);
                    var shot = Json.S(cmd, "out");
                    var scene = Json.S(cmd, "scene");
                    if (!IsSafeAssetsPath(scene, ".unity") || !IsSafeOutputFile(shot))
                        return new Dictionary<string, object> { ["ok"] = false, ["error"] = "invalid shotscene path" };
                    var children = Json.Parse(Shot.RenderSceneObject(scene, Json.S(cmd, "object"), shot, w, h));
                    return new Dictionary<string, object> { ["ok"] = true, ["shot"] = shot, ["written"] = true, ["children"] = children };
                }
                case "tmp":
                    return Tmp.ImportEssentials();
                case "play": return Play.Start(cmd);
                case "playshot": return Play.Shot(cmd);
                case "buttons": return Play.Buttons(cmd);
                case "click": return Play.Click(cmd);
                case "gamesize": return Play.GameSize(cmd);
                case "overlay": return Play.Overlay(cmd);
                case "overlay-off": return Play.OverlayOff(cmd);
                case "stop": return Play.Stop();
                case "refresh": AssetDatabase.Refresh(); return new Dictionary<string, object> { ["ok"] = true };
                case "menu":
                {
                    // menu chạy code tùy ý của game / gói (menu item): cùng công tắc no-eval với eval / vá nóng (Core/Commands.cs)
                    if (UnityLab.Commands.EvalDisabled)
                        return new Dictionary<string, object> { ["ok"] = false, ["error"] = UnityLab.Commands.NoEvalMessage("menu") };
                    bool ok = EditorApplication.ExecuteMenuItem(Json.S(cmd, "item"));
                    return new Dictionary<string, object> { ["ok"] = ok };
                }
                case "open":
                {
                    // mở prefab (chế độ sửa prefab) + đưa cửa sổ Unity lên: nút "Mở trong Unity" của cửa sổ kết quả
                    string prefab = Json.S(cmd, "prefab");
                    if (!IsSafeAssetsPath(prefab, ".prefab"))
                        return new Dictionary<string, object> { ["ok"] = false, ["error"] = "invalid prefab path: " + prefab };
                    var asset = AssetDatabase.LoadAssetAtPath<GameObject>(prefab);
                    if (asset == null) return new Dictionary<string, object> { ["ok"] = false, ["error"] = "Prefab not found: " + prefab };
                    AssetDatabase.OpenAsset(asset);
                    EditorGUIUtility.PingObject(asset);
                    EditorApplication.ExecuteMenuItem("Window/General/Scene");
                    return new Dictionary<string, object> { ["ok"] = true };
                }
                default:
                    return new Dictionary<string, object> { ["ok"] = false, ["error"] = "unknown command: " + Json.S(cmd, "cmd") };
            }
        }

        // ghi qua file tạm rồi đổi tên: app không bao giờ đọc phải file ghi dở
        static void Write(string rel, Dictionary<string, object> data)
        {
            UnityLab.AtomicFile.WriteAllText(Path.Combine(Dir, rel), Json.Write(data)); // thay tại chỗ: không có lúc nào thiếu file
        }
    }
}
