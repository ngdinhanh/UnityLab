// Ngôn ngữ giao diện UnityLab: tiếng Anh (mặc định) hoặc tiếng Việt. Chọn ở nút ngôn ngữ trên đầu cửa sổ hoặc trang Settings;
// lưu EditorPrefs (cả máy, mọi project). L("English", "Tiếng Việt") trả chữ theo ngôn ngữ đang chọn.
// Nhật ký hoạt động ghi bằng ngôn ngữ lúc ghi; chi tiết kỹ thuật do HotPatch / client sinh ra giữ nguyên.
using System;
using UnityEditor;

namespace UnityLab
{
    internal static class Lang
    {
        const string Key = "UnityLab.Lang";
        public static readonly (string code, string name)[] All = { ("en", "English"), ("vi", "Tiếng Việt") };

        static string code;

        public static string Code
        {
            get => code ?? (code = EditorPrefs.GetString(Key, "en"));
            set
            {
                if (value == Code) return;
                code = value;
                EditorPrefs.SetString(Key, value);
                Changed?.Invoke();
            }
        }

        public static bool Vi => Code == "vi";

        // cửa sổ, nút Scene view dựng lại khi đổi ngôn ngữ
        public static event Action Changed;

        public static string L(string en, string vi) => Vi ? vi : en;
    }
}
