// Chụp UI lúc chơi (Editor có giao diện, qua Bridge): có UI game chỉ dựng lúc chạy (bài trên tay, thanh mana…), chụp scene tĩnh không thấy.
//   play     { scene? }  mở scene (mặc định: scene đầu tiên trong Build Settings, như game thật khởi động) rồi vào Play
//   playshot { out, w?, h?, render? }  chụp ra PNG + danh sách màn đang bật dưới mỗi canvas gốc. Editor có giao diện: Game view
//                        (ScreenCapture, ghi xong ở cuối khung hình). Chạy ẩn / render: true: vẽ lại vào RenderTexture ngay trong lệnh.
//   stop                 thoát Play
// Không lưu scene: scene đang có thay đổi chưa lưu thì không mở scene khác (báo lỗi), để không mất việc của người dùng.
using System;
using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

#if UNITYLAB_SAT_UGUI
using PsAssistant.UI.Editor;
namespace PsAssistant.UI.Editor.SatUgui
#else
namespace PsAssistant.UI.Editor
#endif
{
#if UNITYLAB_SAT_UGUI
    [InitializeOnLoad]
    internal static class PlayHook
    {
        static PlayHook()
        {
            UnityLab.UguiHooks.PlayOverlay = Play.Overlay;
            UnityLab.UguiHooks.PlayOverlayOff = Play.OverlayOff;
            UnityLab.UguiHooks.PlayButtons = Play.Buttons;
            UnityLab.UguiHooks.PlayClick = Play.Click;
            UnityLab.UguiHooks.PlayDefaultSize = () => Play.DefaultSize(0, 0);
            UnityLab.UguiHooks.PlayScaleFor = Play.ScaleFor;
        }
    }
#endif

    public static class Play
    {
        const string NeedUgui = "the game has no uGUI package (com.unity.ugui): add it to Packages/manifest.json to use this command";

        // lệnh chạy được cả khi đang Play (play trả ngay "already in Play mode", tránh kẹt hàng chờ Heavy 10 phút)
        public static bool WhilePlaying(string cmd) =>
            cmd == "play" || cmd == "playshot" || cmd == "stop" || cmd == "ping" || cmd == "buttons" || cmd == "click" || cmd == "gamesize" || cmd == "overlay" || cmd == "overlay-off";

        // Thay UI lúc chơi để xem / chụp (KHÔNG sửa asset nào; thoát Play là hết): đặt prefab dựng từ PSD lên canvas riêng phủ trên game,
        // làm UI cũ trong suốt (CanvasGroup alpha 0, logic game vẫn chạy).
        //   overlay { prefab, ref: [w, h]?, match?, drop: [đường dẫn trong prefab], top: [...], bottom: [...], hide: [đường dẫn trong game] }
        //   drop: tắt (nền / quân lính mẫu của PSD); top / bottom: neo vào mép trên / dưới màn hình, giữ khoảng cách tới mép như trong PSD
        //   (prefab dựng từ PSD neo giữa; màn cao / thấp hơn PSD thì HUD phải bám mép).
        //   overlay-off: gỡ lớp phủ, hiện lại UI cũ
        const string OverlayName = "PsdUiOverlay";
        static readonly List<(CanvasGroup cg, bool added, float alpha, bool blocks)> hidden = new List<(CanvasGroup, bool, float, bool)>();

        static Play()
        {
            EditorApplication.playModeStateChanged += s =>
            {
                if (s == PlayModeStateChange.ExitingPlayMode) hidden.Clear();
            };
        }

        public static Dictionary<string, object> Overlay(Dictionary<string, object> cmd)
        {
#if !UNITYLAB_UGUI
            if (UnityLab.UguiHooks.PlayOverlay != null) return UnityLab.UguiHooks.PlayOverlay(cmd);
            return Err(NeedUgui);
#else
            if (!EditorApplication.isPlaying) return Err("Unity is not in Play mode");
            var sw = System.Diagnostics.Stopwatch.StartNew();
            OverlayOff(null);
            var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(Json.S(cmd, "prefab"));
            if (prefab == null) return Err("Prefab not found: " + Json.S(cmd, "prefab"));
            var refArr = Json.Arr(cmd, "ref");
            var refSize = refArr != null && refArr.Count == 2 ? new Vector2(Convert.ToSingle(refArr[0]), Convert.ToSingle(refArr[1])) : new Vector2(1080, 1920);

            var canvasGo = new GameObject(OverlayName, typeof(RectTransform), typeof(Canvas), typeof(UnityEngine.UI.CanvasScaler), typeof(UnityEngine.UI.GraphicRaycaster));
            var canvas = canvasGo.GetComponent<Canvas>();
            canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            canvas.sortingOrder = 1000;
            var scaler = canvasGo.GetComponent<UnityEngine.UI.CanvasScaler>();
            scaler.uiScaleMode = UnityEngine.UI.CanvasScaler.ScaleMode.ScaleWithScreenSize;
            scaler.referenceResolution = refSize;
            scaler.matchWidthOrHeight = Json.F(cmd, "match", 0);

            var inst = UnityEngine.Object.Instantiate(prefab, canvasGo.transform, false);
            inst.name = prefab.name;
            int dropped = 0, anchored = 0;
            foreach (var p in Json.Arr(cmd, "drop") ?? new List<object>())
            {
                var t = inst.transform.Find(Convert.ToString(p));
                if (t != null) { t.gameObject.SetActive(false); dropped++; }
            }
            // khoảng cách tới mép trên / dưới của khung PSD, đo khi gốc prefab còn đúng cỡ PSD (tâm ở giữa)
            var rootRt = (RectTransform)inst.transform;
            var edges = new List<(RectTransform rt, bool top, float dist)>();
            void Collect(string key, bool top)
            {
                foreach (var p in Json.Arr(cmd, key) ?? new List<object>())
                {
                    var t = inst.transform.Find(Convert.ToString(p)) as RectTransform;
                    if (t == null) continue;
                    var c = new Vector3[4];
                    t.GetWorldCorners(c); // 0 dưới trái, 1 trên trái
                    float yTop = rootRt.InverseTransformPoint(c[1]).y, yBottom = rootRt.InverseTransformPoint(c[0]).y;
                    edges.Add((t, top, top ? refSize.y / 2 - yTop : yBottom + refSize.y / 2));
                }
            }
            Canvas.ForceUpdateCanvases();
            rootRt.sizeDelta = refSize; // đo trong khung PSD
            Collect("top", true);
            Collect("bottom", false);
            // gốc và các nhóm cha của phần được neo giãn kín màn hình, rồi neo từng phần vào mép
            Stretch(rootRt);
            foreach (var e in edges)
            {
                for (var par = e.rt.parent as RectTransform; par != null && par != rootRt; par = par.parent as RectTransform) Stretch(par);
                var size = e.rt.rect.size;
                var x = e.rt.anchoredPosition.x;
                e.rt.anchorMin = new Vector2(0.5f, e.top ? 1 : 0);
                e.rt.anchorMax = new Vector2(0.5f, e.top ? 1 : 0);
                e.rt.pivot = new Vector2(0.5f, e.top ? 1 : 0);
                e.rt.sizeDelta = size;
                e.rt.anchoredPosition = new Vector2(x, e.top ? -e.dist : e.dist);
                anchored++;
            }
            // UI cũ: trong suốt, không nhận bấm, logic vẫn chạy
            int hid = 0;
            foreach (var p in Json.Arr(cmd, "hide") ?? new List<object>())
            {
                GameObject go = null;
                foreach (var t in FindAll<Transform>()) if (PathOf(t) == Convert.ToString(p)) { go = t.gameObject; break; }
                if (go == null) continue;
                var cg = go.GetComponent<CanvasGroup>();
                bool added = cg == null;
                if (added) cg = go.AddComponent<CanvasGroup>();
                hidden.Add((cg, added, cg.alpha, cg.blocksRaycasts));
                cg.alpha = 0; cg.blocksRaycasts = false;
                hid++;
            }
            var r = Ok("placed " + prefab.name + " over the running game screen");
            r["dropped"] = dropped; r["anchored"] = anchored; r["hidden"] = hid; r["ms"] = sw.ElapsedMilliseconds;
            return r;
#endif
        }

        public static Dictionary<string, object> OverlayOff(Dictionary<string, object> cmd)
        {
#if !UNITYLAB_UGUI
            if (UnityLab.UguiHooks.PlayOverlayOff != null) return UnityLab.UguiHooks.PlayOverlayOff(cmd);
#endif
            foreach (var h in hidden)
            {
                if (h.cg == null) continue;
                if (h.added) UnityEngine.Object.Destroy(h.cg);
                else { h.cg.alpha = h.alpha; h.cg.blocksRaycasts = h.blocks; }
            }
            hidden.Clear();
            var go = GameObject.Find(OverlayName);
            if (go != null) UnityEngine.Object.Destroy(go);
            return Ok("overlay removed");
        }

        // giãn kín cha, giữ vị trí con theo tâm
        static void Stretch(RectTransform rt)
        {
            rt.anchorMin = Vector2.zero; rt.anchorMax = Vector2.one;
            rt.pivot = new Vector2(0.5f, 0.5f);
            rt.offsetMin = rt.offsetMax = Vector2.zero;
        }

        // Nút đang hiện và bấm được trong mọi scene đang chạy (kể cả DontDestroyOnLoad): để AI đi tới màn cần chụp.
        //   buttons { filter? } -> { buttons: [{ path, text }] }
        public static Dictionary<string, object> Buttons(Dictionary<string, object> cmd)
        {
#if !UNITYLAB_UGUI
            if (UnityLab.UguiHooks.PlayButtons != null) return UnityLab.UguiHooks.PlayButtons(cmd);
            return Err(NeedUgui);
#else
            if (!EditorApplication.isPlaying) return Err("Unity is not in Play mode");
            var filter = Json.S(cmd, "filter").ToLowerInvariant();
            var list = new List<object>();
            foreach (var b in FindAll<UnityEngine.UI.Button>())
            {
                if (!b.isActiveAndEnabled || !b.interactable) continue;
                string p = PathOf(b.transform), label = LabelOf(b.gameObject);
                if (filter != "" && !p.ToLowerInvariant().Contains(filter) && !label.ToLowerInvariant().Contains(filter)) continue;
                list.Add(new Dictionary<string, object> { ["path"] = p, ["text"] = label });
            }
            var r = Ok(list.Count + " buttons");
            r["buttons"] = list;
            return r;
#endif
        }

        // Bấm nút theo đường dẫn GameObject (như "MainUiCanvas/MainMenu/.../PlayButton"): gửi pointer click như người bấm
        //   click { path }
        public static Dictionary<string, object> Click(Dictionary<string, object> cmd)
        {
#if !UNITYLAB_UGUI
            if (UnityLab.UguiHooks.PlayClick != null) return UnityLab.UguiHooks.PlayClick(cmd);
            return Err(NeedUgui);
#else
            if (!EditorApplication.isPlaying) return Err("Unity is not in Play mode");
            string path = Json.S(cmd, "path");
            GameObject go = null;
            foreach (var t in FindAll<Transform>()) if (PathOf(t) == path) { go = t.gameObject; break; }
            if (go == null) return Err("No active object found: " + path);
            var ev = new UnityEngine.EventSystems.PointerEventData(UnityEngine.EventSystems.EventSystem.current) { button = UnityEngine.EventSystems.PointerEventData.InputButton.Left };
            bool handled = UnityEngine.EventSystems.ExecuteEvents.Execute(go, ev, UnityEngine.EventSystems.ExecuteEvents.pointerClickHandler);
            return handled ? Ok("clicked " + path) : Err(path + " does not accept clicks (no Button / IPointerClickHandler)");
#endif
        }

        // Độ phân giải Game view / Screen (cỡ màn hình máy cần chụp, cả khi chạy ẩn): gamesize { w, h }. Không giả lập tai thỏ / safe area.
        // SetCustomRenderingResolution thêm một mục vào GameViewSizes.asset (file tùy chọn DÙNG CHUNG mọi Unity của người dùng): dùng một tên
        // cố định, xóa mục cũ trước khi thêm, dọn khi Unity tắt (GameSizeCleanup). Không gọi GetRenderingResolution: nó tạo GameView ở
        // batchmode, Screen nhảy sang cỡ khác và Play tụt FPS.
        public static Dictionary<string, object> GameSize(Dictionary<string, object> cmd)
        {
#if UNITY_2023_1_OR_NEWER
            float wf = Json.F(cmd, "w"), hf = Json.F(cmd, "h");
            if (float.IsNaN(wf) || float.IsInfinity(wf) || wf <= 0 || wf > 16384 ||
                float.IsNaN(hf) || float.IsInfinity(hf) || hf <= 0 || hf > 16384)
                return Err("gamesize needs positive w, h");
            uint w = (uint)Mathf.RoundToInt(wf), h = (uint)Mathf.RoundToInt(hf);
            if (w == 0 || h == 0) return Err("gamesize needs positive w, h");
            using (GameSizeCleanup.AcquireLock())
            {
                GameSizeCleanup.Backup();
                GameSizeCleanup.RemoveOurSizes(save: false);
                PlayModeWindow.SetCustomRenderingResolution(w, h, GameSizeCleanup.EntryName);
                GameSizeCleanup.MarkUsed();
            }
            UnityLab.Hold.Need(5); // đang giữ: Screen đổi sau vài khung hình
            var r = Ok("Game view " + w + "x" + h);
            r["w"] = (int)w; r["h"] = (int)h;
            r["screen"] = Screen.width + "x" + Screen.height; // Unity đổi Screen sau vài khung hình: phía gọi chờ status.screen
            return r;
#else
            return Err("gamesize needs Unity 2023.1 or newer (PlayModeWindow)");
#endif
        }

        static T[] FindAll<T>() where T : UnityEngine.Object
        {
#if UNITY_2022_2_OR_NEWER
            return UnityEngine.Object.FindObjectsByType<T>(FindObjectsInactive.Exclude, FindObjectsSortMode.None);
#else
            return UnityEngine.Object.FindObjectsOfType<T>();
#endif
        }

        static string PathOf(Transform t)
        {
            var s = t.name;
            for (var p = t.parent; p != null; p = p.parent) s = p.name + "/" + s;
            return s;
        }

        // chữ trên nút (TMP hoặc UI.Text, không cần tham chiếu TMP)
        static string LabelOf(GameObject go)
        {
            foreach (var c in go.GetComponentsInChildren<Component>(false))
            {
                if (c == null || !(c.GetType().FullName == "UnityEngine.UI.Text" || c.GetType().Name.StartsWith("TextMeshPro"))) continue;
                var prop = c.GetType().GetProperty("text", typeof(string));
                var s = prop?.GetValue(c) as string;
                if (!string.IsNullOrWhiteSpace(s)) return s.Trim();
            }
            return "";
        }

        public static Dictionary<string, object> Start(Dictionary<string, object> cmd)
        {
            UnityLab.PlayKeepLease.Clear();
            if (EditorApplication.isPlaying) return Ok("already in Play mode");
            float holdFps = Json.F(cmd, "fixed", 0);
            if (float.IsNaN(holdFps) || float.IsInfinity(holdFps) || holdFps < 0)
                return Err("fixed must be a non-negative number");
            bool holdOn = holdFps > 0 && Json.S(cmd, "hold", "false").ToLowerInvariant() == "true";
            int? seed = null;
            if (cmd.TryGetValue("seed", out var sv) && sv != null)
            {
                try { seed = Convert.ToInt32(sv, System.Globalization.CultureInfo.InvariantCulture); }
                catch (Exception ex) { return Err("invalid seed: " + ex.Message); }
            }
            string scene = Json.S(cmd, "scene");
            // game đặt cảnh khởi động (playModeStartScene, vd. Launch): Play không scene thì chạy từ đó như người bấm Play; play { scene } thì
            // tạm bỏ để vào đúng cảnh được hỏi (StartScene trả lại khi đã vào Play)
            string startScene = UnityLab.StartScene.Current(), skipped = null;
            // chỉ bỏ cảnh khởi động SAU khi mọi bước kiểm đã qua: lệnh bị từ chối (scene bẩn, không thấy scene) thì không động vào cài đặt
            // của game (không thì lần người dùng tự bấm Play kế tiếp chạy nhầm từ scene đang mở)
            bool suspendStart = startScene != null && !string.IsNullOrEmpty(scene) && startScene != scene;
            // current: true (vào lại Play sau khi nạp lại code, client restartPlay): chạy scene đang mở như người bấm Play, không đổi sang scene đầu Build Settings
            bool current = Json.S(cmd, "current", "false").ToLowerInvariant() == "true";
            if (string.IsNullOrEmpty(scene) && !current)
                foreach (var s in EditorBuildSettings.scenes) if (s.enabled) { scene = s.path; break; }
            if (!string.IsNullOrEmpty(scene) && SceneManager.GetActiveScene().path != scene)
            {
                for (int i = 0; i < SceneManager.sceneCount; i++)
                    if (SceneManager.GetSceneAt(i).isDirty) return Err("Scene " + SceneManager.GetSceneAt(i).name + " has unsaved changes: save or discard them in Unity, then retry");
                if (!File.Exists(scene)) return Err("Scene not found: " + scene);
                EditorSceneManager.OpenScene(scene, OpenSceneMode.Single);
            }
            if (suspendStart) skipped = UnityLab.StartScene.Suspend();
            // Play nhanh (không domain reload, static của game reset như vừa nạp) trừ khi fresh: true
            var fast = UnityLab.FastPlay.Prepare(Json.S(cmd, "fresh", "false").ToLowerInvariant() == "true");
            // play { fixed, seed, hold }: fixed / seed áp TRƯỚC khung hình đầu, hold thì đứng ngay khi vào Play (Core/Hold.cs). Không có thì các
            // khung đầu chạy theo thời gian thực cho tới khi lệnh time kịp tới: mỗi lần chạy lệch một ít
            if (holdFps > 0 || seed.HasValue)
                UnityLab.Hold.Arm(holdFps, seed, holdOn);
            EditorApplication.isPlaying = true; // vào Play ở cuối khung hình này: kết quả ghi trước
            string from = skipped == null && startScene != null ? startScene : scene;
            var r = Ok("entering Play: " + from + (fast.TryGetValue("fastPlay", out var fp) && fp is bool b && b ? " (fast: no domain reload)" : "")
                       + (skipped == null && startScene != null && startScene != scene ? " (the project's Play start scene; pass scene to start elsewhere)" : ""));
            foreach (var kv in fast) r[kv.Key] = kv.Value;
            if (skipped != null) r["startSceneSkipped"] = skipped;
            if (holdFps > 0) { r["fixedArmed"] = true; r["holdArmed"] = holdOn; }
            return r;
        }

        // playshot { out, w?, h?, render? }
        //   Editor có giao diện (mặc định): ScreenCapture chụp đúng Game view, ghi file ở CUỐI khung hình (phía gọi chờ file).
        //   Chạy ẩn (batchmode) hoặc render: true: không có Game view để chụp, nên vẽ lại khung hình vào RenderTexture w x h ngay trong lệnh
        //   (RenderFrame): camera game theo depth, canvas Screen Space - Overlay tạm chuyển sang Screen Space - Camera rồi trả lại.
        public static Dictionary<string, object> Shot(Dictionary<string, object> cmd)
        {
            if (!EditorApplication.isPlaying) return Err("Unity is not in Play mode");
            string outPng = Path.GetFullPath(Json.S(cmd, "out"));
            Directory.CreateDirectory(Path.GetDirectoryName(outPng));
            if (File.Exists(outPng)) File.Delete(outPng);
            // Tự động chuyển sang render: true khi batchmode, đang pause, hoặc Game view ẩn (Screen < 16px) để không chờ kẹt 5 s ở ScreenCapture
            bool render = Application.isBatchMode || EditorApplication.isPaused || Screen.width < 16 || Screen.height < 16
                || Json.S(cmd, "render", "false").ToLowerInvariant() == "true";
            int w = (int)Json.F(cmd, "w", 0), h = (int)Json.F(cmd, "h", 0);
            int maxDim = (int)Json.F(cmd, "maxDim", 0);
            string fmt = Json.S(cmd, "format", "").ToLowerInvariant();
            bool wantJpg = fmt == "jpg" || fmt == "jpeg" || outPng.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) || outPng.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase);
            int quality = Mathf.Clamp((int)Json.F(cmd, "quality", 85), 1, 100);
            string debugMode = Json.S(cmd, "debug", "").ToLowerInvariant();
            if (wantJpg || maxDim > 0 || UnityLab.UniversalShot.IsDebugColliders(debugMode)) render = true;
            if (render)
            {
                var size = DefaultSize(w, h);
                int rw = UnityLab.UniversalShot.ApplyMaxDimW(size.x, size.y, maxDim);
                int rh = UnityLab.UniversalShot.ApplyMaxDimH(size.x, size.y, maxDim);
                RenderFrame(outPng, rw, rh, debugMode, wantJpg, quality);
                w = rw; h = rh;
            }
            else { ScreenCapture.CaptureScreenshot(outPng); UnityLab.Hold.Need(2); } // ghi file ở cuối khung hình: đang giữ thì chạy đúng 2 khung
            var screens = new List<object>();
            foreach (var c in Canvases())
            {
                if (!c.isRootCanvas || !c.enabled || !c.gameObject.activeInHierarchy) continue;
                string scene = c.gameObject.scene.path;
                if (string.IsNullOrEmpty(scene)) scene = c.gameObject.scene.name; // DontDestroyOnLoad
                var t = c.transform;
                for (int i = 0; i < t.childCount; i++)
                {
                    var ch = t.GetChild(i);
                    if (!ch.gameObject.activeInHierarchy) continue;
                    screens.Add(new Dictionary<string, object> { ["scene"] = scene, ["object"] = c.name + "/" + ch.name, ["nodes"] = ch.GetComponentsInChildren<Transform>(false).Length });
                }
            }
            var r = Ok("");
            r["file"] = outPng;
            r["shot"] = outPng;
            r["mode"] = render ? "render" : "screen"; // screen: file có ở cuối khung hình, không phải lúc trả lời
            if (render) r["written"] = true;
            r["w"] = render ? w : Screen.width;
            r["h"] = render ? h : Screen.height;
            r["active"] = SceneManager.GetActiveScene().path;
            r["screens"] = screens;
            return r;
        }

        // Cỡ chụp khi không có Game view: w, h đưa vào -> Game view (Editor có giao diện) -> referenceResolution của CanvasScaler gốc
        // (game UI) -> độ phân giải mặc định trong Player Settings.
        internal static Vector2Int DefaultSize(int w, int h)
        {
            if (w > 0 && h > 0) return new Vector2Int(w, h);
            if (!Application.isBatchMode && Screen.width > 0 && Screen.height > 0) return new Vector2Int(Screen.width, Screen.height);
#if UNITYLAB_UGUI
            foreach (var c in Canvases())
            {
                if (!c.isRootCanvas || !c.isActiveAndEnabled) continue;
                var s = c.GetComponent<UnityEngine.UI.CanvasScaler>();
                if (s != null && s.uiScaleMode == UnityEngine.UI.CanvasScaler.ScaleMode.ScaleWithScreenSize && s.referenceResolution.x > 0 && s.referenceResolution.y > 0)
                    return new Vector2Int(Mathf.RoundToInt(s.referenceResolution.x), Mathf.RoundToInt(s.referenceResolution.y));
            }
#else
            if (UnityLab.UguiHooks.PlayDefaultSize != null)
            {
                var hooked = UnityLab.UguiHooks.PlayDefaultSize();
                if (hooked.x > 0 && hooked.y > 0) return hooked;
            }
#endif
            return new Vector2Int(Math.Max(64, PlayerSettings.defaultScreenWidth), Math.Max(64, PlayerSettings.defaultScreenHeight));
        }

        // Vẽ khung hình đang chơi vào RenderTexture rồi ghi PNG, không cần Game view. Không sửa asset: mọi thay đổi (targetTexture của camera,
        // chế độ canvas, scaleFactor) là trên object đang chạy và được trả lại ngay trong hàm.
        static void RenderFrame(string outPng, int w, int h, string debugMode = "", bool wantJpg = false, int quality = 85)
        {
            var rt = RenderTexture.GetTemporary(w, h, 24, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB);
            var cams = new List<Camera>();
            foreach (var c in Camera.allCameras)
                if (c.cameraType == CameraType.Game && c.targetTexture == null && !IsUrpOverlay(c)) cams.Add(c);
            cams.Sort((a, b) => a.depth.CompareTo(b.depth));
            var overlays = new List<Canvas>();
            foreach (var c in Canvases())
                if (c.isRootCanvas && c.isActiveAndEnabled && c.renderMode == RenderMode.ScreenSpaceOverlay) overlays.Add(c);
            overlays.Sort((a, b) => a.sortingOrder.CompareTo(b.sortingOrder));
            var saved = new List<(Canvas c, RenderMode mode, Camera cam, float dist, float scale)>();
            GameObject capGo = null;
            RenderTexture ui = null;
            // URP / HDRP: camera "Depth" (không xóa nền) thành nền "Uninitialized"; pipeline vẽ qua texture trung gian rồi chép đè lên rt ->
            // mất hình các camera game, nền rác (trắng trên Rap). Nên vẽ UI riêng lên nền trong suốt rồi chồng lên hình game (Compose)
            bool srp = UnityEngine.Rendering.GraphicsSettings.currentRenderPipeline != null;
            var prevActive = RenderTexture.active;
            try
            {
                RenderTexture.active = rt;
                GL.Clear(true, true, Color.black);
                foreach (var cam in cams)
                {
                    cam.targetTexture = rt;
                    try { cam.Render(); }
                    finally { cam.targetTexture = null; }
                }
                if (overlays.Count > 0)
                {
                    // đặt xa scene (canvas đi theo camera, cách planeDistance): camera chỉ thấy canvas, không vẽ lại vật thể 3D cùng layer
                    capGo = new GameObject("BridgeShotCamera") { hideFlags = HideFlags.HideAndDontSave };
                    capGo.transform.SetPositionAndRotation(new Vector3(0, 0, -10000), Quaternion.identity);
                    // camera phải BẬT thì canvas Screen Space - Camera mới vẽ qua nó; bị hủy ngay trong hàm nên không tự vẽ ở cuối khung hình
                    var cap = capGo.AddComponent<Camera>();
                    cap.clearFlags = CameraClearFlags.Depth;
                    cap.orthographic = true;
                    cap.nearClipPlane = 0.1f;
                    cap.farClipPlane = 100f;
                    cap.cullingMask = 0;
                    cap.targetTexture = rt;
                    if (srp)
                    {
                        ui = RenderTexture.GetTemporary(w, h, 24, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB);
                        cap.clearFlags = CameraClearFlags.SolidColor;
                        cap.backgroundColor = new Color(0, 0, 0, 0);
                        cap.allowHDR = false; // texture trung gian HDR không có kênh alpha
                        cap.allowMSAA = false;
                        cap.targetTexture = ui;
                        // Tắt post-processing trên camera chụp UI tạm trong URP để tránh bloom/tonemapping làm sai kênh alpha
                        DisableUrpPostProcessing(capGo);
                    }
                    foreach (var c in overlays)
                    {
                        saved.Add((c, c.renderMode, c.worldCamera, c.planeDistance, c.scaleFactor));
                        cap.cullingMask |= 1 << c.gameObject.layer;
                        // Gom cả layer của mọi node con đang bật (con có thể ở layer khác Canvas gốc)
                        foreach (var child in c.GetComponentsInChildren<Transform>(false))
                            cap.cullingMask |= 1 << child.gameObject.layer;
                        c.renderMode = RenderMode.ScreenSpaceCamera;
                        c.worldCamera = cap;
                        c.planeDistance = 10;
                        float sf = ScaleFor(c, w, h);
                        if (sf > 0) c.scaleFactor = sf;
                    }
                    Canvas.ForceUpdateCanvases();
                    cap.Render();
                }
                Texture2D tex = null, over = null;
                try
                {
                    tex = Read(rt, w, h);
                    if (ui != null)
                    {
                        over = Read(ui, w, h);
                        Compose(tex, over);
                    }
                    UnityLab.UiToolkitHelper.CompositeRuntimePanels(tex, w, h);
                    if (UnityLab.UniversalShot.IsDebugColliders(debugMode))
                    {
                        var mainCam = Camera.main ?? (cams.Count > 0 ? cams[cams.Count - 1] : null);
                        if (mainCam != null) UnityLab.UniversalShot.DrawDebugColliders(tex, mainCam, default, debugMode == "bounds");
                    }
                    File.WriteAllBytes(outPng, wantJpg ? tex.EncodeToJPG(quality) : tex.EncodeToPNG());
                }
                finally
                {
                    // ghi file lỗi (đường dẫn sai, đĩa đầy...): không để texture tạm rò lại trong Editor
                    if (over != null) UnityEngine.Object.DestroyImmediate(over);
                    if (tex != null) UnityEngine.Object.DestroyImmediate(tex);
                }
            }
            finally
            {
                RenderTexture.active = prevActive;
                if (ui != null) RenderTexture.ReleaseTemporary(ui);
                foreach (var s in saved)
                {
                    if (s.c == null) continue;
                    s.c.renderMode = s.mode;
                    s.c.worldCamera = s.cam;
                    s.c.planeDistance = s.dist;
                    s.c.scaleFactor = s.scale;
                }
                if (saved.Count > 0) Canvas.ForceUpdateCanvases();
                if (capGo != null) UnityEngine.Object.DestroyImmediate(capGo);
                RenderTexture.ReleaseTemporary(rt);
            }
        }

        // scaleFactor CanvasScaler sẽ tính cho màn w x h (CanvasScaler chỉ tính lại ở Update, mà ảnh vẽ ngay trong lệnh). 0: để nguyên.
        internal static float ScaleFor(Canvas c, int w, int h)
        {
#if !UNITYLAB_UGUI
            return UnityLab.UguiHooks.PlayScaleFor != null ? UnityLab.UguiHooks.PlayScaleFor(c, w, h) : 0;
#else
            var s = c.GetComponent<UnityEngine.UI.CanvasScaler>();
            if (s == null || !s.enabled) return 0;
            switch (s.uiScaleMode)
            {
                case UnityEngine.UI.CanvasScaler.ScaleMode.ConstantPixelSize:
                    return s.scaleFactor;
                case UnityEngine.UI.CanvasScaler.ScaleMode.ScaleWithScreenSize:
                {
                    var r = s.referenceResolution;
                    if (r.x <= 0 || r.y <= 0) return 0;
                    switch (s.screenMatchMode)
                    {
                        case UnityEngine.UI.CanvasScaler.ScreenMatchMode.Expand: return Mathf.Min(w / r.x, h / r.y);
                        case UnityEngine.UI.CanvasScaler.ScreenMatchMode.Shrink: return Mathf.Max(w / r.x, h / r.y);
                        default:
                            float lw = Mathf.Log(w / r.x, 2), lh = Mathf.Log(h / r.y, 2);
                            return Mathf.Pow(2, Mathf.Lerp(lw, lh, s.matchWidthOrHeight));
                    }
                }
                default: return 0;
            }
#endif
        }

        // URP: camera Overlay được vẽ cùng camera Base của nó (camera stack), không vẽ riêng. Đọc qua reflection (không tham chiếu URP).
        static Texture2D Read(RenderTexture src, int w, int h)
        {
            RenderTexture.active = src;
            var tex = new Texture2D(w, h, TextureFormat.RGBA32, false);
            tex.ReadPixels(new Rect(0, 0, w, h), 0, 0);
            return tex;
        }

        // UI vẽ trên nền trong suốt -> màu đã nhân alpha (shader UI / TMP trộn One OneMinusSrcAlpha): kết quả = ui + nền * (1 - alpha ui)
        static void Compose(Texture2D under, Texture2D over)
        {
            var b = under.GetPixels32();
            var o = over.GetPixels32();
            for (int i = 0; i < b.Length; i++)
            {
                int k = 255 - o[i].a;
                b[i].r = (byte)Math.Min(255, o[i].r + b[i].r * k / 255);
                b[i].g = (byte)Math.Min(255, o[i].g + b[i].g * k / 255);
                b[i].b = (byte)Math.Min(255, o[i].b + b[i].b * k / 255);
                b[i].a = 255;
            }
            under.SetPixels32(b);
        }

        static bool IsUrpOverlay(Camera c)
        {
            var data = c.GetComponent("UniversalAdditionalCameraData");
            var prop = data?.GetType().GetProperty("renderType");
            return prop != null && Convert.ToString(prop.GetValue(data)) == "Overlay";
        }

        static void DisableUrpPostProcessing(GameObject camGo)
        {
            try
            {
                var t = Type.GetType("UnityEngine.Rendering.Universal.UniversalAdditionalCameraData, Unity.RenderPipelines.Universal.Runtime");
                if (t == null) return;
                var data = camGo.GetComponent(t) ?? camGo.AddComponent(t);
                t.GetProperty("renderPostProcessing")?.SetValue(data, false);
                t.GetProperty("stopNaN")?.SetValue(data, false);
            }
            catch (Exception ex) { UnityLab.LabDebug.Swallow("Play.DisableUrpPostProcessing", ex); }
        }

        public static Dictionary<string, object> Stop()
        {
            UnityLab.PlayKeepLease.Clear();
            if (EditorApplication.isPaused) EditorApplication.isPaused = false;
            EditorApplication.isPlaying = false;
            return Ok("exiting Play");
        }

        static Canvas[] Canvases()
        {
#if UNITY_2022_2_OR_NEWER
            return UnityEngine.Object.FindObjectsByType<Canvas>(FindObjectsInactive.Exclude, FindObjectsSortMode.None);
#else
            return UnityEngine.Object.FindObjectsOfType<Canvas>();
#endif
        }

        static Dictionary<string, object> Ok(string text) => new Dictionary<string, object> { ["ok"] = true, ["text"] = text };
        static Dictionary<string, object> Err(string e) => new Dictionary<string, object> { ["ok"] = false, ["error"] = e };
    }
}
