// Chạy không giao diện khi project không mở trong Editor:
//   Unity.exe -batchmode -quit -projectPath <project> -executeMethod PsAssistant.UI.Editor.Batch.Import
//             -psauiFolder <thư mục layout> [-psauiOut Assets/...] [-psauiShot <file.png>] -psauiResult <file.json> -logFile <log>
// -psauiShot: chụp prefab vừa dựng (Shot.cs, cần đồ hoạ: không chạy kèm -nographics)
// Ghi kết quả (ImportResult) ra -psauiResult; mã thoát 0 = dựng được, 1 = lỗi.
using System;
using System.IO;
using UnityEditor;

namespace PsAssistant.UI.Editor
{
    public static class Batch
    {

        public static void Import()
        {
            string Arg(string name)
            {
                var a = Environment.GetCommandLineArgs();
                for (int i = 0; i < a.Length - 1; i++) if (a[i] == name) return a[i + 1];
                return "";
            }
            var result = Arg("-psauiResult");
            var r = Importer.Import(Arg("-psauiFolder"), Arg("-psauiOut"), Arg("-psauiShot"));
            if (!string.IsNullOrEmpty(result))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(result)));
                File.WriteAllText(result, Json.Write(r.ToDict()));
            }
            EditorApplication.Exit(r.ok ? 0 : 1);
        }

        // Chụp UI có sẵn trong scene (bước tìm UI sẽ bị thay): Unity.exe -batchmode -quit -projectPath <project>
        //   -executeMethod PsAssistant.UI.Editor.Batch.ShotScene -psauiScene Assets/Scenes/Game.unity -psauiObject MainUiCanvas/BattleUi
        //   -psauiShot <file.png> [-psauiW 1080 -psauiH 1920] -psauiResult <file.json>   (cần đồ hoạ: không -nographics; scene không bị lưu)
        public static void ShotScene()
        {
            string Arg(string name)
            {
                var a = Environment.GetCommandLineArgs();
                for (int i = 0; i < a.Length - 1; i++) if (a[i] == name) return a[i + 1];
                return "";
            }
            var result = Arg("-psauiResult");
            var r = new System.Collections.Generic.Dictionary<string, object>();
            try
            {
                int.TryParse(Arg("-psauiW"), out var w);
                int.TryParse(Arg("-psauiH"), out var h);
                // prefab có sẵn: chụp như prefab vừa dựng (Shot.Render); màn trong scene: RenderSceneObject
                if (Arg("-psauiPrefab") != "") { Shot.Render(Arg("-psauiPrefab"), Arg("-psauiShot"), w > 0 ? w : 1080, h > 0 ? h : 1920); r["children"] = new System.Collections.Generic.List<object>(); }
                else r["children"] = Json.Parse(Shot.RenderSceneObject(Arg("-psauiScene"), Arg("-psauiObject"), Arg("-psauiShot"), w, h));
                r["ok"] = true; r["shot"] = Arg("-psauiShot");
            }
            catch (Exception e) { r["ok"] = false; r["error"] = e.Message; }
            if (!string.IsNullOrEmpty(result)) { Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(result))); File.WriteAllText(result, Json.Write(r)); }
            EditorApplication.Exit((bool)r["ok"] ? 0 : 1);
        }

        // Unity.exe -batchmode -projectPath <project> -executeMethod PsAssistant.UI.Editor.Batch.TmpEssentials -psauiResult <file.json>
        // KHÔNG kèm -quit: import gói chạy sau khi hàm này trả về, chờ sự kiện xong / lỗi rồi mới thoát
        public static void TmpEssentials()
        {
            var a = Environment.GetCommandLineArgs();
            var i = Array.IndexOf(a, "-psauiResult");
            var file = i >= 0 && i + 1 < a.Length ? a[i + 1] : "";
            void Done(System.Collections.Generic.Dictionary<string, object> r)
            {
                if (file != "") File.WriteAllText(file, Json.Write(r));
                EditorApplication.Exit((bool)r["ok"] ? 0 : 1);
            }
            if (Tmp.HasEssentials()) { Done(new System.Collections.Generic.Dictionary<string, object> { ["ok"] = true, ["already"] = true }); return; }
            AssetDatabase.importPackageCompleted += (name) => Done(new System.Collections.Generic.Dictionary<string, object> { ["ok"] = Tmp.HasEssentials(), ["imported"] = name, ["error"] = Tmp.HasEssentials() ? "" : "imported, but TMP Settings are still missing" });
            AssetDatabase.importPackageFailed += (name, err) => Done(new System.Collections.Generic.Dictionary<string, object> { ["ok"] = false, ["error"] = "importing " + name + " failed: " + err });
            var r0 = Tmp.ImportEssentials();
            if (!(bool)r0["ok"]) Done(r0);
        }
        public static void Bind()
        {
            string Arg(string name)
            {
                var a = Environment.GetCommandLineArgs();
                for (int i = 0; i < a.Length - 1; i++) if (a[i] == name) return a[i + 1];
                return "";
            }
            var cmdFile = Arg("-psauiCmd");
            var resFile = Arg("-psauiResult");
            var r = new System.Collections.Generic.Dictionary<string, object> { ["ok"] = false };
            try
            {
                var parsed = Json.Parse(File.ReadAllText(cmdFile)) as System.Collections.Generic.Dictionary<string, object>;
                if (parsed != null && parsed.TryGetValue("commands", out var arr) && arr is System.Collections.Generic.List<object> list)
                {
                    var outList = new System.Collections.Generic.List<object>();
                    bool allOk = true;
                    foreach (var item in list)
                    {
                        if (item is System.Collections.Generic.Dictionary<string, object> sub)
                        {
                            var sr = Importer.Bind(sub);
                            if (!(sr.TryGetValue("ok", out var okv) && okv is bool b && b)) allOk = false;
                            outList.Add(sr);
                        }
                    }
                    r["ok"] = allOk;
                    r["results"] = outList;
                }
                else if (parsed != null) r = Importer.Bind(parsed);
            }
            catch (Exception e) { r["error"] = e.Message; }
            if (!string.IsNullOrEmpty(resFile))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(resFile)));
                File.WriteAllText(resFile, Json.Write(r));
            }
            EditorApplication.Exit(r.TryGetValue("ok", out var v) && v is bool ok && ok ? 0 : 1);
        }
    }
}
