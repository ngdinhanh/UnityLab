// Optional hook delegates for uGUI / TextMeshPro features when those packages are present.
using System;
using System.Collections.Generic;
using UnityEngine;

namespace UnityLab
{
    internal static class UguiHooks
    {
        public static Func<Dictionary<string, object>, Dictionary<string, object>> InputSimRun;
        public static Func<Dictionary<string, object>, Dictionary<string, object>> UiSnapshotRun;
        public static Func<Dictionary<string, object>, Dictionary<string, object>> UiHitRun;
        public static Func<Dictionary<string, object>, Dictionary<string, object>> PlayOverlay;
        public static Func<Dictionary<string, object>, Dictionary<string, object>> PlayOverlayOff;
        public static Func<Dictionary<string, object>, Dictionary<string, object>> PlayButtons;
        public static Func<Dictionary<string, object>, Dictionary<string, object>> PlayClick;
        public static Func<Vector2Int> PlayDefaultSize;
        public static Func<Canvas, int, int, float> PlayScaleFor;
        public static Action<string, string, int, int> ShotRender;
        public static Func<string, string, string, int, int, string> ShotRenderScene;
        public static Func<string, string, string, PsAssistant.UI.Editor.ImportResult> PsdImport;
        public static Func<Dictionary<string, object>, Dictionary<string, object>> PsdBind;
        public static bool HasTmp;
    }
}
