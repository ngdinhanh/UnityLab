// Cảnh khởi động của game (EditorSceneManager.playModeStartScene): nhiều game gán nó trong [InitializeOnLoad] để bấm Play luôn chạy từ
// cảnh Launch / Boot. Khi đó Unity bỏ qua cảnh đang mở: test PlayMode (Test Runner nạp cảnh test riêng) bị thay cảnh, bộ chạy test mất
// và treo tới hết giờ; play { scene } cũng không vào đúng cảnh. Bridge tạm bỏ cảnh khởi động ngay trước khi vào Play, trả lại khi đã vào
// Play (cảnh đã nạp) hoặc khi domain nạp lại mà không đang vào Play. Đường dẫn giữ trong SessionState nên qua được domain reload.
// Play có domain reload (fresh): [InitializeOnLoad] của game chạy lại và gán lại cảnh; static constructor dưới đây bỏ lần nữa, và
// delayCall bỏ thêm lần nữa sau mọi [InitializeOnLoad] (thứ tự giữa các assembly không cố định).
using UnityEditor;
using UnityEditor.SceneManagement;

namespace UnityLab
{
    [InitializeOnLoad]
    public static class StartScene
    {
        const string Key = "UnityLab.StartScene.Saved";

        static StartScene()
        {
            if (!BridgeServer.ShouldRun()) return;
            EditorApplication.playModeStateChanged += s =>
            {
                if (s == PlayModeStateChange.EnteredPlayMode || s == PlayModeStateChange.EnteredEditMode) Resume();
            };
            if (SessionState.GetString(Key, "") == "") return;
            if (EditorApplication.isPlayingOrWillChangePlaymode && !EditorApplication.isPlaying)
            {
                // đang vào Play có domain reload: game vừa gán lại (hoặc sắp gán): bỏ lần nữa
                EditorSceneManager.playModeStartScene = null;
                EditorApplication.delayCall += () => { if (SessionState.GetString(Key, "") != "" && !EditorApplication.isPlaying) EditorSceneManager.playModeStartScene = null; };
            }
            else Resume();
        }

        // bỏ cảnh khởi động của game cho lần vào Play sắp tới -> đường dẫn cảnh đã bỏ (null: game không đặt)
        public static string Suspend()
        {
            var s = EditorSceneManager.playModeStartScene;
            if (s == null) return null;
            string path = AssetDatabase.GetAssetPath(s);
            SessionState.SetString(Key, path);
            EditorSceneManager.playModeStartScene = null;
            return path;
        }

        public static string Current()
        {
            var s = EditorSceneManager.playModeStartScene;
            return s == null ? null : AssetDatabase.GetAssetPath(s);
        }

        public static void Resume()
        {
            string path = SessionState.GetString(Key, "");
            if (path == "") return;
            SessionState.EraseString(Key);
            var s = AssetDatabase.LoadAssetAtPath<SceneAsset>(path);
            if (s != null) EditorSceneManager.playModeStartScene = s;
        }
    }
}
