// Nút UnityLab trên thanh Overlay của Scene view: chấm màu theo trạng thái (như tab của cửa sổ), bấm để mở cửa sổ UnityLab.
// Ẩn / hiện ở menu Overlays của Scene view (phím `). Overlays API có từ Unity 2021.2.
#if UNITY_2021_2_OR_NEWER
using UnityEditor;
using UnityEditor.Overlays;
using UnityEditor.Toolbars;
using UnityEngine;
using UnityEngine.UIElements;

namespace UnityLab
{
    [Overlay(typeof(SceneView), "unitylab-toolbar", "UnityLab", true)]
    internal class LabToolbarOverlay : ToolbarOverlay
    {
        LabToolbarOverlay() : base(LabToolbarButton.Id) { }
    }

    [EditorToolbarElement(Id, typeof(SceneView))]
    internal class LabToolbarButton : EditorToolbarButton
    {
        public const string Id = "unitylab/open-window";
        static Texture2D[] dots;
        static bool reloadHooked;
        LabState.Mode shown = (LabState.Mode)(-1);
        string shownText;

        public LabToolbarButton()
        {
            text = "UnityLab";
            clicked += Open;
            Refresh();
            schedule.Execute(Refresh).Every(500);
        }

        static void Open() => UnityLabWindow.Open(UnityLabWindow.Page.Main);

        static void DestroyDots()
        {
            if (dots != null) foreach (var t in dots) if (t != null) Object.DestroyImmediate(t);
            dots = null;
        }

        void Refresh()
        {
            if (dots == null || dots[0] == null)
            {
                DestroyDots();
                dots = new Texture2D[LabState.ModeColors.Length];
                for (int i = 0; i < dots.Length; i++) dots[i] = UnityLabWindow.Dot(LabState.ModeColors[i]);
                // texture HideAndDontSave sống qua nạp lại domain còn mảng static thì không: hủy trước khi gỡ domain, khỏi rò mỗi lần nạp
                if (!reloadHooked)
                {
                    reloadHooked = true;
                    AssemblyReloadEvents.beforeAssemblyReload += DestroyDots;
                }
            }
            var s = LabState.Get();
            string t = UnityLabWindow.ModeText(s);
            if (s.mode == shown && t == shownText) return;
            shown = s.mode;
            shownText = t;
            icon = dots[(int)s.mode];
            tooltip = "UnityLab: " + t + "\n" + Lang.L("Click to open the UnityLab window", "Bấm để mở cửa sổ UnityLab");
        }
    }
}
#endif
