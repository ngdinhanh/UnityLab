// TextMeshPro: project chưa import "TMP Essential Resources" thì chữ TMP không có font (prefab dựng ra thiếu chữ).
// Import gói đó từ chính package TMP của project (Unity 6: com.unity.ugui 2.x; Unity 2021 / 2022: com.unity.textmeshpro).
// Thêm thư mục Assets/TextMesh Pro vào game: app chỉ gọi khi người dùng bấm (cửa sổ kết quả) hoặc trong bài thử trên project nháp.
using System.Collections.Generic;
using System.IO;
using UnityEditor;

namespace PsAssistant.UI.Editor
{
    public static class Tmp
    {
        public static bool HasEssentials() => AssetDatabase.FindAssets("t:TMP_Settings").Length > 0 || File.Exists("Assets/TextMesh Pro/Resources/TMP Settings.asset");

        public static Dictionary<string, object> ImportEssentials()
        {
            if (HasEssentials()) return new Dictionary<string, object> { ["ok"] = true, ["already"] = true };
            foreach (var pkg in new[] { "Packages/com.unity.ugui/Package Resources/TMP Essential Resources.unitypackage",
                "Packages/com.unity.textmeshpro/Package Resources/TMP Essential Resources.unitypackage" })
            {
                var full = Path.GetFullPath(pkg);
                if (!File.Exists(full)) continue;
                AssetDatabase.ImportPackage(full, false);
                AssetDatabase.Refresh();
                return new Dictionary<string, object> { ["ok"] = true, ["imported"] = pkg };
            }
            return new Dictionary<string, object> { ["ok"] = false, ["error"] = "the project has no TextMeshPro package (com.unity.ugui 2.x or com.unity.textmeshpro)" };
        }
    }
}
