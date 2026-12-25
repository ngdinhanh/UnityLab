// Cửa sổ UnityLab: Tools › UnityLab › Open UnityLab, Window › UnityLab, hoặc nút UnityLab trên Scene view (LabOverlay.cs).
// Kết hợp Option #21 (Aura + Floating Glass Pill Dock) & #22 (AirPods Sheet) trên EditorWindow chuẩn của Unity (ghim/dock tự do).
// Màn chính tối giản: vòng Aura trạng thái, tiêu đề ngắn, 1 dòng phụ và nút viên thuốc hành động chính; thanh viên thuốc ghim đáy
// chuyển nhanh 1 chạm giữa Trạng thái / Gần đây / Cài đặt.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEditor.Compilation;
using UnityEditorInternal;
using UnityEngine;
using UnityEngine.UIElements;

namespace UnityLab
{
    internal class UnityLabWindow : EditorWindow, IHasCustomMenu
    {
        public enum Page { Main, Settings, Help, Activity }

        [MenuItem("Tools/UnityLab/Open UnityLab", priority = 0)]
        [MenuItem("Window/UnityLab")]
        static void OpenMenu() => Open(Page.Main);

        public static void Open(Page page)
        {
            // dọn nếu còn cửa sổ ShowPopup (HostView) cũ để mở lại đúng EditorWindow ghim/dock được
            var fParent = typeof(EditorWindow).GetField("m_Parent", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            foreach (var old in Resources.FindObjectsOfTypeAll<UnityLabWindow>())
            {
                var p = fParent?.GetValue(old);
                if (p != null && p.GetType().Name == "HostView") old.Close();
            }
            bool hadWindow = Resources.FindObjectsOfTypeAll<UnityLabWindow>().Length > 0;
            var w = GetWindow<UnityLabWindow>();
            w.minSize = new Vector2(260, 260);
            if (!hadWindow && !w.docked)
                w.position = new Rect(w.position.x, w.position.y, 320f, 315f);
            w.Show();
            w.Select(page);
        }

        static string L(string en, string vi) => Lang.L(en, vi);

        // ---------- chữ trạng thái (LabOverlay cũng dùng) ----------

        internal static string ModeText(LabState.Snapshot s)
        {
            switch (s.mode)
            {
                case LabState.Mode.Off: return L("Port not open", "Cổng chưa mở");
                case LabState.Mode.Paused: return L("Paused", "Đã tạm dừng");
                case LabState.Mode.Error: return L("Code has errors", "Code đang có lỗi");
                case LabState.Mode.Busy: return EditorApplication.isCompiling ? L("Unity is compiling…", "Unity đang biên dịch…") : L("Importing assets…", "Đang nhập asset…");
                case LabState.Mode.Setup: return L($"{s.Remaining} {(s.Remaining == 1 ? "step left" : "steps left")}", $"Còn {s.Remaining} bước cài đặt");
                case LabState.Mode.Working: return L("AI is working", "AI đang làm việc");
                default: return L("Ready", "Sẵn sàng");
            }
        }

        static string DotKind(LabState.Mode m) =>
            m == LabState.Mode.Ready ? "ok" : m == LabState.Mode.Error ? "error" : m == LabState.Mode.Setup ? "warn" : (m == LabState.Mode.Paused || m == LabState.Mode.Off) ? "off" : "live";

        // ---------- window state ----------

        enum Agent { Claude, Codex, Antigravity, Cursor, Other }

        static string[] AgentNames => new[] { "Claude Code", "Codex", "Antigravity", "Cursor", L("Other", "Khác") };

        [SerializeField] Page page = Page.Main;
        [SerializeField] Agent agent = Agent.Claude;
        [SerializeField] bool errorsOnly, showAll, detailsOpen;
        [SerializeField] List<long> expanded = new List<long>();


        VisualElement root, topBar, centerBox, updateBox, settingsBody, activityBody;
        VisualElement auraRing, auraOrb;
        Image auraIconImg;
        Label playPill, sheetTitle, sheetSub;
        Button dockStatus, dockRecent, dockSettings;
        ScrollView scroll;
        Segmented filterSeg;
        readonly Dictionary<Page, VisualElement> views = new Dictionary<Page, VisualElement>();

        string mainSig, settingsSig;
        int seenItems = -1, seenFilter = -1, toastedSeq;
        LabState.Mode shownMode = (LabState.Mode)(-1);
        double nextChecks;
        bool pulseActive;
        string currentKind = "ok";

        Texture2D[] dots;
        Texture2D icBolt, icAlert, icPause;
        IVisualElementScheduledItem tickItem, pulseItem;

        // ---------- vòng đời ----------

        void OnEnable()
        {
            dots = LabState.ModeColors.Select(c => Dot(c)).ToArray();
            BuildIcons();
            var items = Activity.Items;
            toastedSeq = items.Count > 0 ? items[items.Count - 1].seq : 0;
            shownMode = (LabState.Mode)(-1);
            Lang.Changed += Rebuild;
        }

        void OnDisable()
        {
            Lang.Changed -= Rebuild;
            tickItem?.Pause();
            pulseItem?.Pause();
            if (dots != null) foreach (var t in dots) if (t != null) DestroyImmediate(t);
            dots = null;
            DestroyIcon(ref icBolt);
            DestroyIcon(ref icAlert);
            DestroyIcon(ref icPause);
        }

        static void DestroyIcon(ref Texture2D tex)
        {
            if (tex != null) DestroyImmediate(tex);
            tex = null;
        }

        void Rebuild()
        {
            if (root == null) return;
            shownMode = (LabState.Mode)(-1);
            CreateGUI();
        }

        void CreateGUI()
        {
            root = rootVisualElement;
            root.Clear();
            tickItem?.Pause();
            pulseItem?.Pause();

            var sheet = AssetDatabase.LoadAssetAtPath<StyleSheet>(LabSetup.PackageRoot + "/Editor/Window/UnityLabWindow.uss");
            if (sheet != null && !root.styleSheets.Contains(sheet)) root.styleSheets.Add(sheet);
            root.AddToClassList("lab-root");
            root.AddToClassList(EditorGUIUtility.isProSkin ? "lab-dark" : "lab-light");

            scroll = new ScrollView(ScrollViewMode.Vertical);
            scroll.style.flexGrow = 1;
            root.Add(scroll);

            views[Page.Main] = BuildMain();
            views[Page.Settings] = BuildSettings();
            views[Page.Activity] = BuildActivity();
            views[Page.Help] = BuildHelp();
            foreach (var v in views.Values) scroll.Add(v);
            root.Add(BuildBottomDock());

            mainSig = settingsSig = null;
            seenItems = seenFilter = -1;
            Select(page);
            Tick();
            tickItem = root.schedule.Execute(Tick).Every(250);
            pulseItem = root.schedule.Execute(UpdatePulse).Every(42);
            SyncPulseTimer();
            LabSetup.RunChecks();
        }

        void SyncPulseTimer()
        {
            if (pulseItem == null) return;
            if (pulseActive && page == Page.Main) pulseItem.Resume();
            else pulseItem.Pause();
        }

        VisualElement BuildBottomDock()
        {
            var wrap = El("lab-dock-wrap");
            var dock = El("lab-dock");
            dockStatus = DockBtn(L("Status", "Trạng thái"), () => Select(Page.Main));
            dockRecent = DockBtn(L("Recent", "Gần đây"), () => Select(Page.Activity));
            dockSettings = DockBtn(L("Settings", "Cài đặt"), () => Select(Page.Settings));
            dock.Add(dockStatus);
            dock.Add(dockRecent);
            dock.Add(dockSettings);
            wrap.Add(dock);
            return wrap;
        }

        public void Select(Page p)
        {
            page = p;
            if (views.Count == 0) return;
            foreach (var kv in views) kv.Value.style.display = kv.Key == p ? DisplayStyle.Flex : DisplayStyle.None;
            if (root != null) root.EnableInClassList("lab-subpage", p != Page.Main);
            dockStatus?.EnableInClassList("lab-dock__item--on", p == Page.Main);
            dockRecent?.EnableInClassList("lab-dock__item--on", p == Page.Activity);
            dockSettings?.EnableInClassList("lab-dock__item--on", p == Page.Settings || p == Page.Help);
            if (scroll != null)
            {
                scroll.contentContainer.style.flexGrow = p == Page.Main ? 1 : 0;
                scroll.scrollOffset = Vector2.zero;
            }
            if (p == Page.Settings) { settingsSig = null; if (!LabSetup.Checking) LabSetup.RunChecks(); }
            if (p == Page.Activity) seenItems = -1;
            SyncPulseTimer();
        }

        // ---------- màn chính: Option #22 Aura + nút viên thuốc full-width ----------

        VisualElement BuildMain()
        {
            var v = El("lab-view");
            topBar = El("lab-sheet__top");
            v.Add(topBar);

            centerBox = El("lab-center");
            v.Add(centerBox);

            var bottom = El("lab-bottom");
            updateBox = new VisualElement();
            updateBox.style.width = Length.Percent(100);
            bottom.Add(updateBox);
            v.Add(bottom);
            return v;
        }

        void RebuildMainSheet(LabState.Snapshot s)
        {
            topBar.Clear();
            centerBox.Clear();
            updateBox.Clear();
            auraRing = auraOrb = null;
            auraIconImg = null;
            sheetTitle = sheetSub = playPill = null;

            // 1. Top bar: UnityLab + version badge gọn + badge Playing (khi chạy) + nút EN/VI gọn
            var left = El("lab-row");
            left.Add(Text("UnityLab", "lab-sheet__brand"));
            var verBadge = new Button(() => Select(Page.Settings))
            {
                text = "v" + UnityLabVersion.Version,
                tooltip = L($"UnityLab v{UnityLabVersion.Version} ({(s.toolsKind == "repo" ? "Repo" : "Installed")}) — click to open Settings & Updates",
                    $"UnityLab v{UnityLabVersion.Version} ({(s.toolsKind == "repo" ? "Repo" : "Đã cài")}) — bấm để mở Cài đặt & Cập nhật")
            };
            verBadge.AddToClassList("lab-ver-badge");
            left.Add(verBadge);
            playPill = Text(L("Playing", "Đang Play"), "lab-pill", "lab-pill--live");
            playPill.style.marginLeft = 8;
            playPill.style.display = EditorApplication.isPlaying ? DisplayStyle.Flex : DisplayStyle.None;
            left.Add(playPill);
            topBar.Add(left);

            var langBtn = new Button(() => Lang.Code = Lang.Vi ? "en" : "vi")
            {
                text = Lang.Code.ToUpperInvariant(),
                tooltip = L("Switch to Vietnamese", "Chuyển sang English")
            };
            langBtn.AddToClassList("lab-lang-pill");
            topBar.Add(langBtn);


            // 2. Vòng Aura trung tâm
            currentKind = DotKind(s.mode);
            pulseActive = s.mode == LabState.Mode.Working || s.mode == LabState.Mode.Busy;

            var auraWrap = El("lab-aura");
            auraRing = El("lab-aura__ring", "lab-ring--" + currentKind);
            auraRing.style.display = pulseActive ? DisplayStyle.Flex : DisplayStyle.None;
            auraWrap.Add(auraRing);

            auraOrb = El("lab-aura__orb", "lab-orb--" + currentKind);
            var iconTex = s.mode == LabState.Mode.Error ? icAlert
                : (s.mode == LabState.Mode.Paused || s.mode == LabState.Mode.Off) ? icPause
                : icBolt;
            auraIconImg = new Image { image = iconTex, tintColor = ModeAccent(currentKind) };
            auraIconImg.AddToClassList("lab-aura__icon");
            auraOrb.Add(auraIconImg);
            auraWrap.Add(auraOrb);
            centerBox.Add(auraWrap);
            UpdatePulse();
            SyncPulseTimer();

            // 3. Tiêu đề + 1 dòng phụ ngắn + nút hành động chính
            sheetTitle = Text(ModeText(s), "lab-sheet__title");
            sheetSub = Text("", "lab-sheet__sub", "lab-muted");
            centerBox.Add(sheetTitle);
            centerBox.Add(sheetSub);

            switch (s.mode)
            {
                case LabState.Mode.Paused:
                    sheetSub.text = L("AI commands are blocked", "Lệnh từ AI đang tạm ngưng");
                    centerBox.Add(PillBtn(L("Resume AI", "Bật lại AI"), "blue", () =>
                    {
                        BridgeServer.SetPaused(false);
                        LabState.Invalidate();
                        mainSig = settingsSig = null;
                    }));
                    break;

                case LabState.Mode.Off:
                    sheetSub.text = L("Restart the command port", "Khởi động lại cổng kết nối");
                    centerBox.Add(PillBtn(L("Restart", "Khởi động lại"), "blue", BridgeServer.Restart));
                    break;

                case LabState.Mode.Error:
                    BuildErrorSheet(s);
                    break;

                case LabState.Mode.Setup:
                    BuildSetupSheet(s);
                    break;

                default: // Ready, Working, Busy
                    UpdateLiveLabels(s);
                    if (!Application.isBatchMode)
                    {
                        centerBox.Add(PillBtn(L("Pause", "Tạm dừng"), "fill", () =>
                        {
                            BridgeServer.SetPaused(true);
                            LabState.Invalidate();
                            mainSig = settingsSig = null;
                        }));
                        if (!s.sgHotReload && s.hotSupported)
                        {
                            var hotRow = El("lab-row");
                            hotRow.style.marginTop = 14;
                            var hotLbl = Text(
                                HotOnSave.Enabled
                                    ? (HotOnSave.Watching ? L("Hot reload on save · On", "Vá nóng khi lưu · Bật") : L("Hot reload on save · Starting…", "Vá nóng khi lưu · Đang mở…"))
                                    : L("Hot reload on save", "Vá nóng khi lưu"),
                                "lab-small",
                                HotOnSave.Enabled && HotOnSave.Watching ? "lab-good" : "lab-muted");
                            hotLbl.style.marginRight = 8;
                            hotLbl.tooltip = L(
                                "Patch C# edits in ~0.2 s when saving in your IDE — works while Playing without stopping Play Mode.",
                                "Tự động vá nóng code C# trong ~0,2 s khi nhấn lưu trong IDE — sửa script ngay lúc đang Play mà không dừng Play Mode.");
                            hotRow.Add(hotLbl);
                            hotRow.Add(AppleSwitch(HotOnSave.Enabled, v => { HotOnSave.Set(v); LabState.Invalidate(); mainSig = settingsSig = null; }));
                            centerBox.Add(hotRow);
                            if (HotOnSave.Enabled && !string.IsNullOrEmpty(HotOnSave.LastError))
                            {
                                var errLbl = Text(HotOnSave.LastError, "lab-small", "lab-badt");
                                errLbl.style.marginTop = 4;
                                centerBox.Add(errLbl);
                            }
                        }
                    }
                    break;
            }

            if (!Application.isBatchMode && s.isReleaseOpt && s.hotSupported && !s.sgHotReload)
            {
                var optBanner = El("lab-banner");
                var optLabel = Text(L("Switch to Debug for best hot reload", "Nên bật Debug để vá nóng ổn định nhất"), "lab-small", "lab-warnt");
                optLabel.tooltip = L(
                    "Unity's C# Code Optimization is set to Release. Same-assembly inlined callers are auto-repatched, but Debug mode ensures the most reliable ~0.2 s hot reload without cross-assembly inline fallbacks.",
                    "Unity đang bật C# Code Optimization = Release. UnityLab có thể tự vá lại caller trong cùng assembly, nhưng chế độ Debug đảm bảo vá nóng ~0,2 s ổn định nhất không bị rơi về compile đủ.");
                optBanner.Add(optLabel);
                var dbgBtn = Btn(L("Switch to Debug", "Bật Debug"), () =>
                {
                    CompilationPipeline.codeOptimization = CodeOptimization.Debug;
                    LabState.Invalidate();
                    mainSig = settingsSig = null;
                }, primary: true, small: true);
                dbgBtn.style.marginRight = 0;
                optBanner.Add(dbgBtn);
                updateBox.Add(optBanner);
            }

            var updBanner = BuildUpdateBanner(s);
            if (updBanner != null) updateBox.Add(updBanner);
        }

        void BuildErrorSheet(LabState.Snapshot s)
        {
            var errors = LabState.Errors(s);
            if (errors.Count == 0)
            {
                sheetTitle.text = L("Code has errors", "Code đang có lỗi");
                sheetSub.text = L("See details in the Console window", "Xem chi tiết trong cửa sổ Console");
                centerBox.Add(PillBtn(L("Open Console", "Mở Console"), "red", () => EditorApplication.ExecuteMenuItem("Window/General/Console")));
                return;
            }

            var first = errors[0];
            sheetTitle.text = L($"{errors.Count} {(errors.Count == 1 ? "compile error" : "compile errors")}", $"{errors.Count} lỗi biên dịch");
            sheetSub.text = $"{first.friendly} · {first.fileName}:{first.line}";
            centerBox.Add(PillBtn(L($"Open {first.fileName}:{first.line}", $"Mở {first.fileName}:{first.line}"), "red", () => OpenFile(first.file, first.line)));

            var subActions = El("lab-row");
            subActions.style.marginTop = 10;
            subActions.Add(QuietLink(L("Copy error", "Chép lỗi"), () =>
            {
                EditorGUIUtility.systemCopyBuffer = first.raw;
                ShowNotification(new GUIContent(L("Error copied", "Đã chép lỗi")));
            }));
            if (errors.Count > 1)
            {
                var sepDot = Text("·", "lab-small", "lab-muted");
                sepDot.style.marginLeft = 4;
                sepDot.style.marginRight = 4;
                subActions.Add(sepDot);
                subActions.Add(QuietLink(L($"All ({errors.Count}) ›", $"Xem tất cả ({errors.Count}) ›"), () =>
                {
                    errorsOnly = true;
                    Select(Page.Activity);
                }));
            }
            centerBox.Add(subActions);
        }

        void BuildSetupSheet(LabState.Snapshot s)
        {
            int cur = s.CurrentStep;

            if (cur == 1)
            {
                if (LabSetup.AutoBusy)
                {
                    sheetSub.text = L("Installing UnityLab tools…", "Đang cài công cụ UnityLab…");
                    var b = PillBtn(L("Installing…", "Đang cài…"), "blue", InstallTools);
                    b.SetEnabled(false);
                    centerBox.Add(b);
                }
                else if (s.toolsKind == null && s.toolsPkg != null)
                {
                    sheetSub.text = L("Install UnityLab tools", "Cài công cụ UnityLab");
                    centerBox.Add(PillBtn(L("Install tools", "Cài công cụ"), "blue", InstallTools));
                }
                else if (s.toolsKind == null && s.toolsPkg == null)
                {
                    sheetSub.text = L("Install UnityLab tools archive", "Cài gói công cụ UnityLab");
                    centerBox.Add(PillBtn(L("Install from file…", "Chọn file công cụ…"), "blue", PickToolsArchive));
                    centerBox.Add(QuietLink(L("Check again", "Kiểm tra lại"), Recheck));
                }
                else if (s.toolsKind == "user" && s.toolsPkg != null && (string.IsNullOrEmpty(s.toolsHave) || LabSetup.CompareSemver(s.toolsHave, s.toolsPkg) < 0))
                {
                    sheetSub.text = L($"Update tools ({s.toolsHave} → {s.toolsPkg})", $"Cập nhật công cụ ({s.toolsHave} → {s.toolsPkg})");
                    centerBox.Add(PillBtn(L("Update tools", "Cập nhật công cụ"), "blue", InstallTools));
                }
                else if (LabSetup.Node.ok == false)
                {
                    sheetSub.text = !string.IsNullOrEmpty(LabSetup.Node.text) ? LabSetup.Node.text : L("Node.js 20+ is required", "Cần cài Node.js 20 trở lên");
                    if (!string.IsNullOrEmpty(LabSetup.Node.detail))
                    {
                        var det = Text(LabSetup.Node.detail, "lab-small", "lab-muted");
                        det.style.marginBottom = 8;
                        centerBox.Add(det);
                    }
                    centerBox.Add(PillBtn(L("Check again", "Kiểm tra lại"), "blue", Recheck));
                    centerBox.Add(QuietLink(L("Get Node.js", "Tải Node.js"), () => Application.OpenURL("https://nodejs.org/")));
                }
                else if (LabSetup.Dotnet.ok == false)
                {
                    sheetSub.text = L(".NET 6+ is needed for hot reload", "Cần .NET 6+ cho vá nóng");
                    centerBox.Add(PillBtn(L("Get .NET", "Tải .NET"), "blue", () => Application.OpenURL("https://dotnet.microsoft.com/download")));
                    centerBox.Add(QuietLink(L("Check again", "Kiểm tra lại"), Recheck));
                }
                else
                {
                    sheetSub.text = L("Checking requirements…", "Đang kiểm tra môi trường…");
                    centerBox.Add(PillBtn(L("Check again", "Kiểm tra lại"), "blue", Recheck));
                }
                return;
            }

            if (cur == 2)
            {
                BuildAgentConnectInSheet(s);
                return;
            }

            sheetSub.text = L("Start HotPatch for ~0.2 s code reload", "Bật vá nóng để chạy code mới sau ~0,2 s");
            var hotBtn = PillBtn(LabSetup.Busy ? L("Starting HotPatch…", "Đang mở HotPatch…") : L("Turn on hot reload", "Bật vá nóng"), "blue", () =>
            {
                LabSetup.StartHotPatch();
                mainSig = null;
            });
            hotBtn.SetEnabled(!LabSetup.Busy);
            centerBox.Add(hotBtn);
            if (!LabSetup.Busy && LabSetup.LastAction != null && LabSetup.LastAction.Contains("HotPatch"))
                centerBox.Add(Text(LabSetup.LastAction, "lab-small", "lab-muted"));
        }

        void BuildAgentConnectInSheet(LabState.Snapshot s)
        {
            string script = s.toolsRoot != null ? LabSetup.McpScript(s.toolsRoot) : null;
            if (script == null) return;
            LabSetup.DetectAiClients(script, out var connected, out var connectable);

            if (connectable.Count > 0)
            {
                sheetSub.text = L($"Found: {string.Join(", ", connectable)}", $"Phát hiện: {string.Join(", ", connectable)}");
                var btn = PillBtn(
                    LabSetup.Busy ? L("Connecting…", "Đang kết nối…") : L("Auto-connect AI", "Tự động nối AI"),
                    "blue",
                    () => { LabSetup.ConnectDetectedAi(script); LabState.Invalidate(); mainSig = settingsSig = null; });
                btn.SetEnabled(!LabSetup.Busy);
                centerBox.Add(btn);
            }
            else if (LabSetup.Checking)
            {
                sheetSub.text = L("Detecting installed AI apps…", "Đang tìm app AI trên máy…");
            }
            else
            {
                sheetSub.text = connected.Count > 0
                    ? L($"Connected: {string.Join(", ", connected)}", $"Đã nối: {string.Join(", ", connected)}")
                    : L("Copy a short prompt and paste it into your AI chat", "Chép prompt ngắn rồi dán vào khung chat của AI");
                centerBox.Add(PillBtn(L("Copy connect prompt", "Chép prompt kết nối"), "blue", () => CopyAiConnectPrompt(s.toolsRoot)));
            }

            var subRow = El("lab-row");
            subRow.style.marginTop = 10;
            if (connectable.Count > 0)
            {
                subRow.Add(QuietLink(L("Copy connect prompt", "Chép prompt kết nối"), () => CopyAiConnectPrompt(s.toolsRoot)));
                var sepDot = Text("·", "lab-small", "lab-muted");
                sepDot.style.marginLeft = 4;
                sepDot.style.marginRight = 4;
                subRow.Add(sepDot);
            }
            subRow.Add(QuietLink(L("Skip / Done", "Bỏ qua / Xong"), () => { LabState.SetPref("AiManual"); mainSig = settingsSig = null; }));
            centerBox.Add(subRow);
        }

        void CopyAiConnectPrompt(string toolsRoot)
        {
            string prompt = LabSetup.BuildAiConnectPrompt(toolsRoot);
            if (string.IsNullOrEmpty(prompt)) return;
            EditorGUIUtility.systemCopyBuffer = prompt;
            ShowNotification(new GUIContent(L("Prompt copied — paste into your AI chat", "Đã chép prompt — dán vào khung chat AI")));
        }


        // ---------- trang phụ: Cài đặt (iOS Inset Grouped) ----------

        VisualElement BuildSettings()
        {
            var v = El("lab-view--sub");
            var head = El("lab-sub-head");
            head.Add(Text(L("Settings", "Cài đặt"), "lab-h2"));
            v.Add(head);
            settingsBody = new VisualElement();
            v.Add(settingsBody);
            return v;
        }

        void RebuildSettings(LabState.Snapshot s)
        {
            settingsBody.Clear();

            // 1. Chung
            settingsBody.Add(Text(L("GENERAL", "CHUNG"), "lab-sec-label"));
            var g1 = El("lab-group");

            if (!Application.isBatchMode)
            {
                g1.Add(Cell(L("Allow AI", "Nhận lệnh AI"), null,
                    AppleSwitch(!BridgeServer.IsPaused, v => { BridgeServer.SetPaused(!v); LabState.Invalidate(); mainSig = settingsSig = null; }),
                    tip: L("When off, UnityLab blocks all AI edit and run commands (HTTP 423 Paused) so you can edit Unity safely without interference.",
                        "Khi tắt, UnityLab chặn mọi lệnh sửa và chạy từ AI (trả 423 Paused) để bạn tự thao tác trên Unity an toàn.")));
                AddSep(g1);
            }

            var langSeg = new Segmented(Lang.All.Select(x => x.name).ToArray(), i => Lang.Code = Lang.All[i].code, small: true);
            langSeg.Set(Array.FindIndex(Lang.All, x => x.code == Lang.Code));
            g1.Add(Cell(L("Language", "Ngôn ngữ"), null, langSeg.Root));

            AddSep(g1);
            g1.Add(Cell(L("AI instructions (AGENTS.md)", "Ghi hướng dẫn cho AI (AGENTS.md)"), null,
                AppleSwitch(LabSetup.AgentDocsOn, v => { LabSetup.AgentDocsOn = v; LabState.Invalidate(); settingsSig = mainSig = null; }),
                tip: L("Automatically maintains a concise UnityLab guide section in this project's AGENTS.md / CLAUDE.md so AI agents use the right commands.",
                    "Tự động duy trì mục hướng dẫn ngắn trong AGENTS.md / CLAUDE.md của project để AI biết dùng đúng lệnh UnityLab.")));

            if (!s.sgHotReload && s.hotSupported)
            {
                AddSep(g1);
                string hotSub = HotOnSave.Enabled
                    ? (HotOnSave.LastError ?? (BridgeServer.IsPaused ? L("Paused while AI paused", "Tạm nhường khi dừng AI") : HotOnSave.Watching ? L("Watching saved .cs files", "Đang theo dõi file .cs") : L("Starting…", "Đang mở…")))
                    : null;
                g1.Add(Cell(L("Hot reload on save", "Vá nóng khi lưu file"), hotSub,
                    AppleSwitch(HotOnSave.Enabled, v => { HotOnSave.Set(v); LabState.Invalidate(); mainSig = settingsSig = null; }),
                    tip: L("Automatically hot-patches C# method edits (~0.2 s) whenever you save in your IDE, without waiting for a Unity domain reload.",
                        "Tự động vá nóng code C# (~0,2 giây) ngay khi bạn nhấn lưu trong IDE, không cần đợi Unity domain reload.")));
                AddSep(g1);
                string cgSub = CompileGuard.Enabled
                    ? (!string.IsNullOrEmpty(CompileGuard.Error) ? CompileGuard.Error
                        : BridgeServer.IsPaused ? L("Paused while AI paused", "Tạm nhường khi dừng AI")
                        : CompileGuard.BlockedCount > 0
                            ? L($"Blocked {CompileGuard.BlockedCount} auto-compile call(s)", $"Đã chặn {CompileGuard.BlockedCount} lần tự biên dịch")
                            : L("Blocking plugin Refresh / RequestScriptCompilation", "Đang chặn plugin tự gọi Refresh / biên dịch"))
                    : null;
                g1.Add(Cell(L("Block plugin auto-compile", "Chặn plugin tự kích biên dịch"), cgSub,
                    AppleSwitch(CompileGuard.Enabled, v => { CompileGuard.Set(v); LabState.Invalidate(); mainSig = settingsSig = null; }),
                    tip: L("Prevents third-party Editor scripts from calling AssetDatabase.Refresh() or CompilationPipeline.RequestScriptCompilation() unexpectedly while hot reloading. Ctrl+R and UnityLab compile still work.",
                        "Chặn script Editor / plugin bên thứ ba tự gọi AssetDatabase.Refresh() hoặc CompilationPipeline.RequestScriptCompilation() gây Domain Reload ngoài ý muốn. Ctrl+R và lệnh compile UnityLab vẫn chạy bình thường.")));
                AddSep(g1);
                var optSeg = new Segmented(new[] { "Debug", "Release" }, i =>
                {
                    CompilationPipeline.codeOptimization = i == 1 ? CodeOptimization.Release : CodeOptimization.Debug;
                    LabState.Invalidate();
                    mainSig = settingsSig = null;
                }, small: true);
                optSeg.Set(s.isReleaseOpt ? 1 : 0);
                string optSub = s.isReleaseOpt
                    ? L("Release — partial hot reload (some methods inlined)", "Release — vá nóng hạn chế (một số hàm bị inline)")
                    : L("Debug — hot reload ready", "Debug — sẵn sàng vá nóng");
                g1.Add(Cell(L("Code optimization", "Tối ưu biên dịch C#"), optSub, optSeg.Root,
                    tip: L("Unity must be in Debug code optimization for hot reload to patch methods reliably while playing.",
                        "Unity cần ở chế độ Debug để vá nóng có thể cập nhật hàm ổn định ngay khi đang Play.")));
            }
            settingsBody.Add(g1);

            // 2. Kết nối AI (tự phát hiện + 1 chạm Auto-connect + nút Copy prompt gọn, không hiện hộp JSON dài)
            settingsBody.Add(Text(L("AI CONNECTION", "KẾT NỐI AI"), "lab-sec-label"));
            var g2 = El("lab-group");
            BuildAiConnectSettingsCell(g2, s);
            settingsBody.Add(g2);

            // 3. Phiên bản & Cập nhật (luôn hiện cả bản gói lẫn repo; chi tiết kỹ thuật Node/.NET/Tools dời vào Technical details trừ khi thiếu)
            settingsBody.Add(Text(L("UPDATES", "CẬP NHẬT"), "lab-sec-label"));
            var g3 = El("lab-group");
            bool toolsOk = s.toolsKind == "repo" || (s.toolsKind == "user" && (s.toolsPkg == null || (!string.IsNullOrEmpty(s.toolsHave) && LabSetup.CompareSemver(s.toolsHave, s.toolsPkg) >= 0)));
            bool envWarning = !toolsOk || LabSetup.Node.ok == false || LabSetup.Dotnet.ok == false;

            var u = LabSetup.Update;
            string repoTag = s.toolsKind == "repo" ? " · Repo" : "";
            string updSub = u.applying ? (u.message ?? L("Updating…", "Đang cập nhật…"))
                : u.checking ? L("Checking for updates…", "Đang kiểm tra bản mới…")
                : !string.IsNullOrEmpty(u.error) ? u.error
                : u.hasUpdate ? L($"v{UnityLabVersion.Version} → v{u.latest} available", $"v{UnityLabVersion.Version} → có bản mới v{u.latest}") + repoTag
                : !string.IsNullOrEmpty(u.latest) ? L($"v{UnityLabVersion.Version} (latest)", $"v{UnityLabVersion.Version} (mới nhất)") + repoTag
                : $"v{UnityLabVersion.Version}" + repoTag;
            Button updBtn;
            if (u.hasUpdate)
            {
                updBtn = (u.manualRequired || s.toolsKind != "user")
                    ? Btn(L("Download", "Tải về"), () => OpenSafeReleaseUrl(u.pageUrl), primary: true, small: true)
                    : Btn(u.applying ? L("Updating…", "Đang tải…") : L("Update", "Cập nhật"), () => { LabSetup.ApplyUpdateNow(); settingsSig = mainSig = null; }, primary: true, small: true);
                updBtn.SetEnabled(!u.applying);
            }
            else
            {
                updBtn = Btn(u.checking ? L("Checking…", "Đang kiểm…") : L("Check", "Kiểm tra"), () => { LabSetup.CheckForUpdate(force: true); settingsSig = mainSig = null; }, small: true);
                updBtn.SetEnabled(!u.checking && !u.applying && s.toolsKind != null);
            }
            updBtn.style.marginRight = 0;
            g3.Add(Cell(L("Version", "Phiên bản"), updSub, updBtn,
                tip: L("Checks signed UnityLab releases on GitHub. Package installs can update in one click; repo installs open the release page.",
                    "Kiểm tra bản phát hành UnityLab đã ký số trên GitHub. Bản cài gói có thể cập nhật 1 chạm; bản repo sẽ mở trang tải.")));

            if (s.toolsKind == "user")
            {
                AddSep(g3);
                g3.Add(Cell(L("Auto-check updates", "Tự kiểm tra cập nhật"), null,
                    AppleSwitch(LabSetup.AutoUpdateCheckOn, v => { LabSetup.AutoUpdateCheckOn = v; settingsSig = null; }),
                    tip: L("Automatically checks for new UnityLab releases every 6 hours. Never installs without your confirmation.",
                        "Tự kiểm tra bản phát hành mới mỗi 6 giờ. Không bao giờ tự cài nếu bạn chưa bấm Cập nhật.")));
            }

            if (envWarning)
            {
                AddSep(g3);
                if (!toolsOk)
                {
                    string tSub = s.toolsKind == null ? L("UnityLab tools not installed", "Chưa cài công cụ UnityLab")
                        : L($"Local tools v{s.toolsHave} older than package v{s.toolsPkg}", $"Công cụ trên máy v{s.toolsHave} cũ hơn gói v{s.toolsPkg}");
                    var tb = s.toolsPkg != null
                        ? Btn(s.toolsKind == null ? L("Install", "Cài") : L("Update", "Cập nhật"), InstallTools, primary: true, small: true)
                        : Btn(L("From file…", "Chọn file…"), PickToolsArchive, primary: true, small: true);
                    tb.style.marginRight = 0;
                    g3.Add(Cell(L("Tools required", "Cần cài công cụ"), tSub, tb));
                }
                else
                {
                    string rtSub = $"{(LabSetup.Node.ok == true ? "Node OK" : L("Node missing", "Thiếu Node"))} · {(LabSetup.Dotnet.ok == true ? ".NET OK" : L(".NET missing", "Thiếu .NET"))}";
                    var rb = Btn(L("Recheck", "Kiểm lại"), Recheck, small: true);
                    rb.style.marginRight = 0;
                    g3.Add(Cell(L("Runtime warning", "Cảnh báo môi trường"), rtSub, rb));
                }
            }
            settingsBody.Add(g3);

            // 4. Khác
            settingsBody.Add(Text(L("MORE", "KHÁC"), "lab-sec-label"));
            var g4 = El("lab-group");
            g4.Add(NavRow(L("Guide & examples", "Hướng dẫn & câu mẫu"), null, () => Select(Page.Help)));
            AddSep(g4);
            g4.Add(NavRow(L("Technical details", "Chi tiết kỹ thuật"), detailsOpen ? "▾" : "›", () => { detailsOpen = !detailsOpen; settingsSig = null; }));

            if (detailsOpen)
            {
                AddSep(g4);
                var tech = El("lab-cell--stack");
                string modeTag = s.toolsKind == "repo" ? "Repo" : s.toolsKind == "user" ? L("Installed", "Bản gói") : L("Not installed", "Chưa cài");
                AddKV(tech, L("Version", "Phiên bản"), $"v{UnityLabVersion.Version} · {modeTag}");
                if (!string.IsNullOrEmpty(s.toolsRoot)) AddKV(tech, L("Tools", "Công cụ"), s.toolsRoot);
                AddKV(tech, L("Runtime", "Môi trường"), $"{(LabSetup.Node.ok == true ? "Node OK" : "Node ?")} · {(LabSetup.Dotnet.ok == true ? ".NET OK" : ".NET ?")}");
                AddKV(tech, L("Port", "Cổng"), s.listening ? $"127.0.0.1:{s.port}" : L("Closed", "Chưa mở"));
                AddKV(tech, "Unity", $"{Application.unityVersion} · {CompilationPipeline.codeOptimization}");
                AddKV(tech, L("Hot reload", "Vá nóng"), s.daemonUp ? $"HotPatch PID {s.daemonPid}" : L("Idle", "Chưa chạy"));
                var methods = HotPatch.ActiveMethods();
                if (methods.Count > 0) AddKV(tech, L("Patched", "Đang vá"), string.Join(", ", methods.Take(5)));
                var act = El("lab-actions");
                act.Add(Btn(L("Restart port", "Khởi động lại cổng"), BridgeServer.Restart, small: true));
                if (!string.IsNullOrEmpty(s.toolsRoot))
                    act.Add(Btn(L("Tools folder", "Thư mục công cụ"), () => EditorUtility.RevealInFinder(s.toolsRoot), small: true));
                act.Add(Btn(L("Library folder", "Thư mục Library"), () => EditorUtility.RevealInFinder(Path.GetFullPath("Library/UnityLab/bridge.json")), small: true));
                act.Add(Btn(L("Recheck", "Kiểm lại"), Recheck, small: true));
                act.Add(Btn(L("Setup steps", "Bước cài đặt"), () =>
                {
                    LabState.SetPref("AiSeen", false);
                    LabState.SetPref("HotSeen", false);
                    LabState.SetPref("AiManual", false);
                    Select(Page.Main);
                    mainSig = null;
                }, small: true));
                act.Add(Btn(L("Print status", "In trạng thái"), BridgeServer.ShowStatus, small: true));
                tech.Add(act);
                g4.Add(tech);
            }
            settingsBody.Add(g4);


            if (s.toolsKind != null)
            {
                var others = LabSetup.HubProjects();
                if (others.Count > 0)
                {
                    settingsBody.Add(Text(L("OTHER UNITY PROJECTS", "PROJECT KHÁC TRÊN MÁY"), "lab-sec-label"));
                    var go = El("lab-group");
                    for (int i = 0; i < others.Count; i++)
                    {
                        if (i > 0) AddSep(go);
                        var pr = others[i];
                        go.Add(Cell(pr.title, pr.version + (pr.hasBridge ? L(" · Installed", " · Đã cài") : ""),
                            pr.hasBridge || !pr.supported ? null : Btn(L("Add", "Thêm"), () => { LabSetup.AddToProject(pr); settingsSig = null; }, small: true)));
                    }
                    settingsBody.Add(go);
                }
            }
        }

        void BuildAiConnectSettingsCell(VisualElement group, LabState.Snapshot s)
        {
            string script = s.toolsRoot != null ? LabSetup.McpScript(s.toolsRoot) : null;
            string tip = L(
                "Auto-detects installed AI apps (Claude Code, Codex, Antigravity, Cursor) for 1-click MCP setup. For any other AI, click Copy prompt and paste it into your AI chat.",
                "Tự phát hiện app AI trên máy (Claude Code, Codex, Antigravity, Cursor) để nối MCP 1 chạm. Với AI khác, bấm Chép prompt rồi dán vào khung chat của AI.");

            if (script == null)
            {
                group.Add(Cell(L("AI apps", "App AI"), L("Install UnityLab tools first.", "Cài công cụ UnityLab trước."), null, tip: tip));
                return;
            }

            LabSetup.DetectAiClients(script, out var connected, out var connectable);
            string sub;
            if (LabSetup.Checking && connected.Count == 0 && connectable.Count == 0)
                sub = L("Detecting installed AI apps…", "Đang tìm app AI trên máy…");
            else if (connected.Count > 0 && connectable.Count > 0)
                sub = L($"Connected: {string.Join(", ", connected)} · Found: {string.Join(", ", connectable)}",
                    $"Đã nối: {string.Join(", ", connected)} · Phát hiện: {string.Join(", ", connectable)}");
            else if (connected.Count > 0)
                sub = L($"Connected: {string.Join(", ", connected)}", $"Đã nối: {string.Join(", ", connected)}");
            else if (connectable.Count > 0)
                sub = L($"Detected: {string.Join(", ", connectable)}", $"Phát hiện: {string.Join(", ", connectable)}");
            else
                sub = L("No local AI app detected — copy prompt for any AI", "Chưa thấy app AI trên máy — chép prompt cho bất kỳ AI nào");

            var btns = El("lab-row");
            if (connectable.Count > 0)
            {
                var autoBtn = Btn(LabSetup.Busy ? L("Connecting…", "Đang nối…") : L("Auto-connect", "Tự nối"),
                    () => { LabSetup.ConnectDetectedAi(script); LabState.Invalidate(); mainSig = settingsSig = null; },
                    primary: true, small: true);
                autoBtn.SetEnabled(!LabSetup.Busy);
                btns.Add(autoBtn);
            }
            var copyBtn = Btn(L("Copy prompt", "Chép prompt"), () => CopyAiConnectPrompt(s.toolsRoot), small: true);
            copyBtn.style.marginRight = 0;
            btns.Add(copyBtn);

            group.Add(Cell(L("AI apps", "App AI"), sub, btns, tip: tip));
        }

        // ---------- trang phụ: Hoạt động ----------

        VisualElement BuildActivity()
        {
            var v = El("lab-view--sub");
            var head = El("lab-sub-head");
            head.Add(Text(L("Recent", "Gần đây"), "lab-h2"));
            head.Add(TextButton(L("Clear", "Xóa"), () => { Activity.Clear(); expanded.Clear(); seenItems = -1; }));
            v.Add(head);

            filterSeg = new Segmented(new[] { L("All", "Tất cả"), L("Errors", "Lỗi") }, i => { errorsOnly = i == 1; showAll = false; seenItems = -1; }, small: true);
            filterSeg.Set(errorsOnly ? 1 : 0);
            filterSeg.Root.style.marginBottom = 10;
            v.Add(filterSeg.Root);

            activityBody = El("lab-group");
            v.Add(activityBody);
            return v;
        }

        void RebuildActivity()
        {
            activityBody.Clear();
            var items = Activity.Items;
            int errors = items.Count(x => x.level == ActivityLevel.Error || x.level == ActivityLevel.Warn);
            filterSeg.SetLabel(0, L($"All {items.Count}", $"Tất cả {items.Count}"));
            filterSeg.SetLabel(1, L($"Errors {errors}", $"Lỗi {errors}"));

            var list = items.Reverse().Where(x => !errorsOnly || x.level == ActivityLevel.Error || x.level == ActivityLevel.Warn).ToList();
            int show = showAll ? list.Count : Math.Min(list.Count, 12);
            bool undoOffered = false;
            for (int i = 0; i < show; i++)
            {
                if (i > 0) AddSep(activityBody);
                var item = list[i];
                bool canUndo = !undoOffered && !EditorApplication.isPlaying && item.source != "Unity"
                    && item.level == ActivityLevel.Ok && item.canUndo && (item.kind == "edit" || item.kind == "set")
                    && Activity.IsTopUndoOurs();
                if (canUndo) undoOffered = true;
                activityBody.Add(ActivityRow(item, canUndo));
            }
            if (list.Count == 0)
            {
                var empty = Text(L("No activity yet.", "Chưa có hoạt động nào."), "lab-text", "lab-muted");
                empty.style.paddingTop = empty.style.paddingBottom = 14;
                empty.style.paddingLeft = 14;
                activityBody.Add(empty);
            }
            if (list.Count > show)
            {
                AddSep(activityBody);
                activityBody.Add(NavRow(L($"Show {list.Count - show} more", $"Xem thêm {list.Count - show} mục"), null, () => { showAll = true; seenItems = -1; }));
            }
        }

        VisualElement ActivityRow(ActivityEntry e, bool allowUndo)
        {
            var box = El("lab-entry");
            box.Add(El("lab-dot", "lab-dot--" + LevelKind(e.level)));
            var col = El("lab-grow");
            var titleRow = El("lab-row--top");
            var title = Text(e.title, "lab-entry__title");
            title.style.flexShrink = 1;
            titleRow.Add(title);
            if (allowUndo)
            {
                var undoBtn = TextButton(L("Undo", "Hoàn tác"), () =>
                {
                    if (!Activity.IsTopUndoOurs())
                    {
                        ShowNotification(new GUIContent(L("Cannot undo: newer manual edits exist", "Không thể hoàn tác: đã có chỉnh sửa thủ công mới hơn")));
                        seenItems = -1;
                        return;
                    }
                    Undo.PerformUndo();
                    Activity.ClearLastUndo();
                    Activity.Add(ActivityLevel.Info, "Unity", L("Undid last AI edit", "Đã hoàn tác thao tác AI gần nhất"), null, -1, kind: "cmd");
                    seenItems = -1;
                });
                undoBtn.style.marginLeft = 8;
                undoBtn.style.fontSize = 11;
                titleRow.Add(undoBtn);
            }
            col.Add(titleRow);
            if (!string.IsNullOrEmpty(e.detail))
            {
                var lines = e.detail.Split('\n').Where(l => l.Trim().Length > 0).ToList();
                bool open = expanded.Contains(e.ticks);
                foreach (var l in (open ? lines : lines.Take(2))) col.Add(DetailLine(l));
                if (lines.Count > 2)
                {
                    var more = TextButton(open ? L("less", "thu gọn") : L($"+{lines.Count - 2} lines", $"+{lines.Count - 2} dòng"), () =>
                    {
                        if (open) expanded.Remove(e.ticks); else expanded.Add(e.ticks);
                        seenItems = -1;
                    });
                    more.style.fontSize = 11;
                    more.style.alignSelf = Align.FlexStart;
                    col.Add(more);
                }
            }
            box.Add(col);
            var meta = Text((e.ms >= 0 ? Dur(e.ms) + "\n" : "") + new DateTime(e.ticks, DateTimeKind.Utc).ToLocalTime().ToString("HH:mm", CultureInfo.InvariantCulture), "lab-entry__meta", "lab-muted");
            box.Add(meta);
            return box;
        }

        VisualElement DetailLine(string text)
        {
            var m = LabState.FileRef.Match(text);
            if (!m.Success) return Text(text.Trim(), "lab-entry__detail", "lab-muted");
            string file = m.Groups["file"].Value.Trim();
            int line = int.Parse(m.Groups["line"].Value, CultureInfo.InvariantCulture);
            var l = Text(text.Trim(), "lab-entry__detail", "lab-link");
            l.RegisterCallback<ClickEvent>(ev => { ev.StopPropagation(); OpenFile(file, line); });
            return l;
        }

        // ---------- trang phụ: Hướng dẫn ----------

        VisualElement BuildHelp()
        {
            var v = El("lab-view--sub");
            v.Add(BuildNav(L("Guide", "Hướng dẫn"), Page.Settings));

            v.Add(Text(L("HOW TO USE", "CÁCH DÙNG"), "lab-sec-label"));
            var g1 = El("lab-group");
            var steps = new[]
            {
                L("Finish setup on the main screen (once per machine).", "Hoàn tất cài đặt ở màn chính (một lần mỗi máy)."),
                L("Open Claude Code / Codex / Cursor in your game folder and describe what to do.", "Mở app AI trong thư mục game rồi nói việc cần làm."),
                L("UnityLab hot-reloads edits in ~0.2 s and surfaces compile errors right on top.", "UnityLab vá nóng code trong ~0,2 s và báo lỗi ngay nếu biên dịch hỏng."),
            };
            for (int i = 0; i < steps.Length; i++)
            {
                if (i > 0) AddSep(g1);
                var row = El("lab-cell--stack");
                row.Add(Text($"{i + 1}. {steps[i]}", "lab-text"));
                g1.Add(row);
            }
            v.Add(g1);

            v.Add(Text(L("EXAMPLE PROMPTS", "CÂU MẪU"), "lab-sec-label"));
            var g2 = El("lab-group");
            var prompts = new[]
            {
                L("Read the Unity Console, fix the first error, compile and check again.", "Đọc Console của Unity, sửa lỗi đầu tiên, compile rồi kiểm lại."),
                L("Run EditMode tests and fix failing ones until all pass.", "Chạy test EditMode và sửa hết các test đang lỗi."),
                L("Enter Play, wait a few seconds, and capture the Game view.", "Vào Play, chờ vài giây rồi chụp Game view cho tôi xem."),
            };
            for (int i = 0; i < prompts.Length; i++)
            {
                if (i > 0) AddSep(g2);
                string p = prompts[i];
                g2.Add(Cell(p, null, Btn(L("Copy", "Chép"), () => { EditorGUIUtility.systemCopyBuffer = p; ShowNotification(new GUIContent(L("Copied", "Đã chép"))); }, small: true)));
            }
            v.Add(g2);

            v.Add(Text(L("AI TOOLS", "CÔNG CỤ AI"), "lab-sec-label"));
            var g3 = El("lab-group");
            var tools = new[]
            {
                ("unity_compile", L("Hot reload (~0.2 s) or full compile with file(line,col) errors.", "Vá nóng (~0,2 s) hoặc biên dịch đủ kèm dòng lỗi.")),
                ("unity_eval", L("Run C# snippets directly inside the Editor.", "Chạy đoạn C# ngay trong Editor.")),
                ("unity_test · logs", L("Run EditMode/PlayMode tests and read Console logs.", "Chạy test và đọc Console log.")),
                ("unity_tree · edit", L("Inspect and edit scenes/prefabs safely with Undo.", "Xem và sửa scene/prefab an toàn (có Undo).")),
                ("unity_cmd · scenario", L("Play, tap UI, and capture screenshots in one call.", "Play, chạm UI và chụp màn hình trong một lượt.")),
            };
            for (int i = 0; i < tools.Length; i++)
            {
                if (i > 0) AddSep(g3);
                var row = El("lab-tool");
                row.Add(Text(tools[i].Item1, "lab-tool__name"));
                row.Add(Text(tools[i].Item2, "lab-small", "lab-muted"));
                g3.Add(row);
            }
            v.Add(g3);
            return v;
        }

        // ---------- cập nhật định kỳ & hoạt ảnh Aura ----------

        void Tick()
        {
            if (scroll == null) return;
            var s = LabState.Get();
            double now = EditorApplication.timeSinceStartup;
            if (now >= nextChecks) { nextChecks = now + 60; if ((DateTime.Now - LabSetup.LastCheck).TotalSeconds > 60) LabSetup.RunChecks(); }

            if (s.mode != shownMode)
            {
                shownMode = s.mode;
                if (dots != null) titleContent = new GUIContent("UnityLab", dots[(int)s.mode], "UnityLab: " + ModeText(s));
            }
            if (playPill != null) playPill.style.display = EditorApplication.isPlaying ? DisplayStyle.Flex : DisplayStyle.None;

            var errSig = s.mode == LabState.Mode.Error ? CompileWatch.Errors.Count + ":" + (s.lastCompile?.ticks ?? 0) : "";
            string licSig =
                "";
            var upd = LabSetup.Update;
            string updSig = $"{upd.checking}:{upd.applying}:{upd.hasUpdate}:{upd.latest}:{upd.error}:{upd.message}";
            string sig = string.Join("|", s.mode, s.paused, licSig, updSig, s.step1, s.step2, s.step3, s.CurrentStep, agent, errSig, LabSetup.Version, LabSetup.Busy, LabSetup.AutoBusy, LabSetup.Checking,
                s.mode == LabState.Mode.Working || s.mode == LabState.Mode.Busy ? (s.lastCompile?.ticks ?? 0) + ":" + Activity.ItemsVersion : "",
                s.claudeOk, s.codexOk, s.antigravityOk, s.cursorOk, s.toolsKind, s.toolsHave,
                s.isReleaseOpt, HotOnSave.Enabled, HotOnSave.Watching, HotOnSave.LastError ?? "");
            if (sig != mainSig) { mainSig = sig; RebuildMainSheet(s); }

            if (s.mode == LabState.Mode.Ready || s.mode == LabState.Mode.Working || s.mode == LabState.Mode.Busy)
                UpdateLiveLabels(s);

            var items = Activity.Items;
            if (page == Page.Activity)
            {
                int filterSig = (errorsOnly ? 1 : 0) + (showAll ? 2 : 0);
                if (Activity.ItemsVersion != seenItems || filterSig != seenFilter)
                {
                    seenItems = Activity.ItemsVersion;
                    seenFilter = filterSig;
                    RebuildActivity();
                }
            }

            if (page == Page.Settings)
            {
                string ss = string.Join("|", LabSetup.Version, LabSetup.Busy, LabSetup.AutoBusy, LabSetup.Checking, LabSetup.LastAction ?? "", updSig, LabSetup.AutoUpdateCheckOn, s.daemonUp, s.paused, licSig, agent, s.toolsKind, s.toolsHave,
                    s.claudeOk, s.codexOk, s.antigravityOk, s.cursorOk, s.isReleaseOpt, HotOnSave.Enabled, HotOnSave.Watching, HotOnSave.LastError ?? "", CompileGuard.Enabled, CompileGuard.Active, CompileGuard.BlockedCount, detailsOpen);
                if (ss != settingsSig) { settingsSig = ss; RebuildSettings(s); }
            }

            if (items.Count > 0 && items[items.Count - 1].seq > toastedSeq)
            {
                var last = items.LastOrDefault(e => e.seq > toastedSeq && e.toast);
                toastedSeq = items[items.Count - 1].seq;
                if (last != null) ShowNotification(new GUIContent(last.title));
            }
        }

        void UpdateLiveLabels(LabState.Snapshot s)
        {
            if (sheetSub == null) return;
            if (s.mode == LabState.Mode.Busy)
            {
                sheetSub.text = L("Resumes automatically when done", "Tự tiếp tục ngay khi xong");
            }
            else if (s.mode == LabState.Mode.Working)
            {
                sheetSub.text = L($"{AgentName(s, cap: true)} {Doing(s.lastCommand)}", $"{AgentName(s, cap: true)} vừa {Doing(s.lastCommand)}");
            }
            else
            {
                string ago = s.lastContact == null ? L("Ready", "Sẵn sàng") : Ago(s.lastContact.Value);
                sheetSub.text = $"{AgentName(s, cap: true)} · {ago}";
            }
        }

        void UpdatePulse()
        {
            if (!pulseActive || auraRing == null || page != Page.Main) return;
            float t = (float)((EditorApplication.timeSinceStartup * 0.55) % 1.0);
            float ease = 1f - (1f - t) * (1f - t);
            float size = Mathf.Lerp(54f, 78f, ease);
            float off = (78f - size) * 0.5f;
            float r = size * 0.5f;
            auraRing.style.width = size;
            auraRing.style.height = size;
            auraRing.style.left = off;
            auraRing.style.top = off;
            auraRing.style.borderTopLeftRadius = r;
            auraRing.style.borderTopRightRadius = r;
            auraRing.style.borderBottomLeftRadius = r;
            auraRing.style.borderBottomRightRadius = r;
            auraRing.style.opacity = Mathf.Lerp(0.62f, 0f, ease);
        }

        VisualElement BuildUpdateBanner(LabState.Snapshot s)
        {
            if (s.toolsKind == null) return null;
            var u = LabSetup.Update;
            if (u.hasUpdate || u.applying)
            {
                var card = El("lab-banner");
                card.Add(Text(u.applying ? L($"Updating v{u.latest}…", $"Đang cập nhật v{u.latest}…") : L($"Update v{u.latest} available", $"Có bản mới v{u.latest}"), "lab-small"));
                var btn = (u.manualRequired || s.toolsKind != "user")
                    ? Btn(L("Download", "Tải về"), () => OpenSafeReleaseUrl(u.pageUrl), primary: true, small: true)
                    : Btn(u.applying ? L("Updating…", "Đang tải…") : L("Update", "Cập nhật"), () => { LabSetup.ApplyUpdateNow(); mainSig = settingsSig = null; }, primary: true, small: true);
                btn.SetEnabled(!u.applying);
                btn.style.marginRight = 0;
                card.Add(btn);
                return card;
            }
            if (s.toolsKind == "user" && !string.IsNullOrEmpty(s.toolsHave) && LabSetup.CompareSemver(s.toolsHave, UnityLabVersion.Version) > 0)
            {
                var card = El("lab-banner");
                card.Add(Text(L($"Sync project to v{s.toolsHave}", $"Đồng bộ lên v{s.toolsHave}"), "lab-small"));
                var btn = Btn(LabSetup.Busy ? L("Syncing…", "Đang đồng bộ…") : L("Sync", "Đồng bộ"), () => { LabSetup.SyncProjectFromLocalTools(); mainSig = settingsSig = null; }, primary: true, small: true);
                btn.SetEnabled(!LabSetup.Busy);
                btn.style.marginRight = 0;
                card.Add(btn);
                return card;
            }
            return null;
        }

        static void OpenSafeReleaseUrl(string url)
        {
            if (!string.IsNullOrEmpty(url) &&
                url.StartsWith("https://github.com/", StringComparison.OrdinalIgnoreCase))
            {
                Application.OpenURL(url);
                return;
            }
            Application.OpenURL("https://github.com/ngdinhanh/UnityLab/releases");
        }

        void InstallTools()
        {
            LabSetup.InstallAsync(() =>
            {
                LabState.Invalidate();
                mainSig = settingsSig = null;
            });
            LabState.Invalidate();
            mainSig = settingsSig = null;
        }

        void PickToolsArchive()
        {
            string picked = EditorUtility.OpenFilePanel(L("Select UnityLab tools archive (.tar.gz)", "Chọn gói công cụ UnityLab (.tar.gz)"), "", "gz");
            if (string.IsNullOrEmpty(picked)) return;
            LabSetup.InstallFromArchiveAsync(picked, null, null, () =>
            {
                LabState.Invalidate();
                mainSig = settingsSig = null;
            });
            LabState.Invalidate();
            mainSig = settingsSig = null;
        }

        void Recheck()
        {
            LabSetup.RunChecks();
            LabState.Invalidate();
            mainSig = settingsSig = null;
        }


        // ---------- IHasCustomMenu: menu ⋮ của tab ----------

        public void AddItemsToMenu(GenericMenu menu)
        {
            if (!Application.isBatchMode)
                menu.AddItem(new GUIContent(L("Pause AI", "Tạm dừng AI")), BridgeServer.IsPaused, () => { BridgeServer.SetPaused(!BridgeServer.IsPaused); LabState.Invalidate(); mainSig = settingsSig = null; });
            menu.AddItem(new GUIContent(L("Activity", "Nhật ký hoạt động")), false, () => Select(Page.Activity));
            menu.AddItem(new GUIContent(L("Settings", "Cài đặt")), false, () => Select(Page.Settings));
            menu.AddItem(new GUIContent(L("Check for updates", "Kiểm tra cập nhật")), false, () => { Select(Page.Settings); LabSetup.CheckForUpdate(force: true); settingsSig = mainSig = null; });
            menu.AddItem(new GUIContent(L("Guide", "Hướng dẫn")), false, () => Select(Page.Help));
            menu.AddItem(new GUIContent(L("Open Library/UnityLab", "Mở Library/UnityLab")), false, () => EditorUtility.RevealInFinder(Path.GetFullPath("Library/UnityLab/bridge.json")));
            menu.AddItem(new GUIContent(L("Print status", "In trạng thái")), false, BridgeServer.ShowStatus);
            menu.AddItem(new GUIContent(L("Clear activity", "Xóa nhật ký")), false, () => { Activity.Clear(); expanded.Clear(); seenItems = -1; });
        }

        // ---------- phần tử Apple HIG ----------

        class Segmented
        {
            public readonly VisualElement Root;
            readonly List<Label> items = new List<Label>();

            public Segmented(string[] names, Action<int> onSelect, bool small = false)
            {
                Root = El("lab-seg");
                if (small) Root.AddToClassList("lab-seg--small");
                for (int i = 0; i < names.Length; i++)
                {
                    int k = i;
                    var l = Text(names[i], "lab-seg__item");
                    l.RegisterCallback<ClickEvent>(_ => { Set(k); onSelect(k); });
                    items.Add(l);
                    Root.Add(l);
                }
            }

            public void Set(int k)
            {
                for (int i = 0; i < items.Count; i++) items[i].EnableInClassList("lab-seg__item--on", i == k);
            }

            public void SetLabel(int k, string text) => items[k].text = text;
        }

        VisualElement BuildNav(string title, Page backTo, VisualElement right = null)
        {
            var nav = El("lab-nav");
            string backLabel = backTo == Page.Settings ? L("‹ Settings", "‹ Cài đặt") : L("‹ Back", "‹ Quay lại");
            var back = new Button(() => Select(backTo)) { text = backLabel };
            back.AddToClassList("lab-nav__back");
            nav.Add(back);
            nav.Add(Text(title, "lab-h2"));
            nav.Add(right ?? new VisualElement { style = { width = 56 } });
            return nav;
        }

        static VisualElement AppleSwitch(bool on, Action<bool> onChanged)
        {
            var sw = El("lab-switch", on ? "lab-switch--on" : "lab-switch--off");
            sw.Add(El("lab-switch__knob"));
            bool cur = on;
            sw.RegisterCallback<ClickEvent>(_ =>
            {
                cur = !cur;
                sw.EnableInClassList("lab-switch--on", cur);
                sw.EnableInClassList("lab-switch--off", !cur);
                onChanged(cur);
            });
            return sw;
        }

        static Label HelpDot(string tip)
        {
            var q = new Label("?") { tooltip = tip };
            q.AddToClassList("lab-help-dot");
            return q;
        }

        static VisualElement Cell(string title, string sub, VisualElement right, string tip = null)
        {
            var row = El("lab-cell");
            var col = El("lab-grow");
            if (!string.IsNullOrEmpty(tip))
            {
                var titleRow = El("lab-row");
                titleRow.tooltip = tip;
                var lbl = Text(title, "lab-text");
                lbl.style.flexShrink = 1;
                titleRow.Add(lbl);
                titleRow.Add(HelpDot(tip));
                col.Add(titleRow);
            }
            else
            {
                col.Add(Text(title, "lab-text"));
            }
            if (!string.IsNullOrEmpty(sub)) col.Add(Text(sub, "lab-small", "lab-muted"));
            row.Add(col);
            if (right != null) { right.style.marginLeft = 10; row.Add(right); }
            return row;
        }

        static Button NavRow(string title, string val, Action onClick)
        {
            var b = new Button(onClick);
            b.AddToClassList("lab-cell");
            b.AddToClassList("lab-cell--btn");
            var col = El("lab-grow");
            col.Add(Text(title, "lab-text"));
            b.Add(col);
            b.Add(Text(string.IsNullOrEmpty(val) ? "›" : val, "lab-small", "lab-muted"));
            return b;
        }

        static void AddSep(VisualElement group) => group.Add(El("lab-sep"));

        static void AddKV(VisualElement into, string k, string v)
        {
            var r = El("lab-kv");
            r.Add(Text(k, "lab-kv__key", "lab-muted"));
            r.Add(Text(v, "lab-kv__val"));
            into.Add(r);
        }

        static VisualElement El(params string[] classes)
        {
            var e = new VisualElement();
            foreach (var c in classes) e.AddToClassList(c);
            return e;
        }

        static Label Text(string text, params string[] classes)
        {
            var l = new Label(text);
            foreach (var c in classes) l.AddToClassList(c);
            return l;
        }

        static Label Note(string text, bool good)
        {
            var l = Text(text, "lab-small", good ? "lab-good" : "lab-muted");
            l.style.marginTop = 6;
            return l;
        }

        static Button PillBtn(string text, string tone, Action act)
        {
            var b = new Button(act) { text = text };
            b.AddToClassList("lab-pillbtn");
            b.AddToClassList("lab-pillbtn--" + tone);
            return b;
        }

        static Button Btn(string text, Action act, bool primary = false, bool small = false)
        {
            var b = new Button(act) { text = text };
            b.AddToClassList("lab-btn");
            if (primary) b.AddToClassList("lab-btn--primary");
            if (small) b.AddToClassList("lab-btn--small");
            return b;
        }

        static Button TextButton(string text, Action act)
        {
            var b = new Button(act) { text = text };
            b.AddToClassList("lab-textbtn");
            return b;
        }

        static Button QuietLink(string text, Action act)
        {
            var b = new Button(act) { text = text };
            b.AddToClassList("lab-quiet-link");
            return b;
        }

        static Button DockBtn(string text, Action act)
        {
            var b = new Button(act) { text = text };
            b.AddToClassList("lab-dock__item");
            return b;
        }

        VisualElement CopyBox(string text)
        {
            var r = El("lab-copy");
            r.style.width = Length.Percent(100);
            var f = new TextField { value = text, isReadOnly = true, multiline = true };
            r.Add(f);
            var b = Btn(L("Copy", "Chép"), () => { EditorGUIUtility.systemCopyBuffer = text; ShowNotification(new GUIContent(L("Copied", "Đã chép"))); }, small: true);
            b.style.marginRight = 0;
            r.Add(b);
            return r;
        }

        static Color ModeAccent(string kind)
        {
            bool dark = EditorGUIUtility.isProSkin;
            switch (kind)
            {
                case "ok": return dark ? new Color(0.19f, 0.82f, 0.35f) : new Color(0.16f, 0.80f, 0.25f);
                case "live": return dark ? new Color(0.04f, 0.52f, 1.00f) : new Color(0.00f, 0.48f, 1.00f);
                case "warn": return dark ? new Color(1.00f, 0.62f, 0.04f) : new Color(1.00f, 0.58f, 0.00f);
                case "error": return dark ? new Color(1.00f, 0.27f, 0.23f) : new Color(1.00f, 0.23f, 0.19f);
                default: return new Color(0.56f, 0.56f, 0.58f);
            }
        }

        static string LevelKind(ActivityLevel l) => l == ActivityLevel.Ok ? "ok" : l == ActivityLevel.Warn ? "warn" : l == ActivityLevel.Error ? "error" : "off";

        static void OpenFile(string file, int line)
        {
            file = file.Trim().Replace('\\', '/');
            string root = Path.GetFullPath(".").Replace('\\', '/').TrimEnd('/') + "/";
            string full = (Path.IsPathRooted(file) ? file : Path.GetFullPath(file)).Replace('\\', '/');
            string rel = full.StartsWith(root, StringComparison.OrdinalIgnoreCase) ? full.Substring(root.Length) : null;
            var script = rel != null ? AssetDatabase.LoadAssetAtPath<MonoScript>(rel) : null;
            if (script != null) AssetDatabase.OpenAsset(script, line);
            else InternalEditorUtility.OpenFileAtLineExternal(full, line);
        }

        // ---------- tiện ích chữ ----------

        static string AgentName(LabState.Snapshot s, bool cap = false) =>
            s.claudeOk ? "Claude Code" : s.codexOk ? "Codex" : s.antigravityOk ? "Antigravity" : s.cursorOk ? "Cursor" : cap ? "AI" : "AI";

        static string Doing(string cmd)
        {
            switch (cmd)
            {
                case "compile": case "hotctx": case "hotpatch": case "hotmessages": case "note": return L("is editing code", "đang sửa code");
                case "evalrun": return L("ran C#", "đang chạy C#");
                case "test": return L("is running tests", "đang chạy test");
                case "set": case "edit": return L("edited scene", "sửa scene");
                case "tree": case "get": return L("inspected scene", "xem scene");
                case "logs": return L("read Console", "đọc Console");
                case "play": return L("entered Play", "vào Play");
                case "stop": return L("exited Play", "thoát Play");
                case "playshot": case "shotscene": return L("took screenshot", "chụp màn hình");
                case "click": return L("clicked UI", "bấm nút");
                default: return L("called Unity", "gọi Unity");
            }
        }

        static string Ago(DateTime utc)
        {
            double s = (DateTime.UtcNow - utc).TotalSeconds;
            if (s < 5) return L("just now", "vừa xong");
            if (s < 60) return L($"{(int)s} s ago", $"{(int)s} giây trước");
            if (s < 3600) return L($"{(int)(s / 60)} min ago", $"{(int)(s / 60)} phút trước");
            return L($"{(int)(s / 3600)} h ago", $"{(int)(s / 3600)} giờ trước");
        }

        static string Dur(long ms)
        {
            if (ms < 0) return "";
            if (ms < 1000) return ms + " ms";
            if (ms < 60000) return (ms / 1000.0).ToString("0.0", CultureInfo.InvariantCulture).Replace(".", L(".", ",")) + " s";
            return $"{ms / 60000} min {ms / 1000 % 60} s";
        }

        // ---------- icon SDF chống răng cưa ----------

        void BuildIcons()
        {
            icBolt = SdfIcon(64, (x, y) =>
            {
                float d1 = SdTri(x, y, 0.56f, 0.14f, 0.23f, 0.55f, 0.52f, 0.55f);
                float d2 = SdTri(x, y, 0.44f, 0.86f, 0.77f, 0.45f, 0.48f, 0.45f);
                return Mathf.Min(d1, d2);
            });
            icAlert = SdfIcon(64, (x, y) =>
            {
                float bar = SdSeg(x, y, 0.50f, 0.24f, 0.50f, 0.56f) - 0.070f;
                float dot = Vector2.Distance(new Vector2(x, y), new Vector2(0.50f, 0.74f)) - 0.072f;
                return Mathf.Min(bar, dot);
            });
            icPause = SdfIcon(64, (x, y) =>
            {
                float b1 = SdSeg(x, y, 0.36f, 0.27f, 0.36f, 0.73f) - 0.068f;
                float b2 = SdSeg(x, y, 0.64f, 0.27f, 0.64f, 0.73f) - 0.068f;
                return Mathf.Min(b1, b2);
            });
        }

        static Texture2D SdfIcon(int n, Func<float, float, float> sdf)
        {
            var t = new Texture2D(n, n, TextureFormat.RGBA32, false) { hideFlags = HideFlags.HideAndDontSave, filterMode = FilterMode.Bilinear };
            var px = new Color[n * n];
            float aa = 1.6f / n;
            for (int y = 0; y < n; y++)
            {
                float v = 1f - (y + 0.5f) / n;
                for (int x = 0; x < n; x++)
                {
                    float u = (x + 0.5f) / n;
                    float a = Mathf.Clamp01(0.5f - sdf(u, v) / aa);
                    px[y * n + x] = new Color(1f, 1f, 1f, a);
                }
            }
            t.SetPixels(px);
            t.Apply();
            return t;
        }

        static float SdSeg(float px, float py, float ax, float ay, float bx, float by)
        {
            float pax = px - ax, pay = py - ay, bax = bx - ax, bay = by - ay;
            float h = Mathf.Clamp01((pax * bax + pay * bay) / Mathf.Max(1e-6f, bax * bax + bay * bay));
            float dx = pax - bax * h, dy = pay - bay * h;
            return Mathf.Sqrt(dx * dx + dy * dy);
        }

        static float SdTri(float px, float py, float ax, float ay, float bx, float by, float cx, float cy)
        {
            float d = Mathf.Min(Mathf.Min(SdSeg(px, py, ax, ay, bx, by), SdSeg(px, py, bx, by, cx, cy)), SdSeg(px, py, cx, cy, ax, ay));
            float s1 = (px - bx) * (ay - by) - (ax - bx) * (py - by);
            float s2 = (px - cx) * (by - cy) - (bx - cx) * (py - cy);
            float s3 = (px - ax) * (cy - ay) - (cx - ax) * (py - ay);
            bool inside = (s1 >= 0 && s2 >= 0 && s3 >= 0) || (s1 <= 0 && s2 <= 0 && s3 <= 0);
            return inside ? -d : d;
        }

        // chấm tròn cho biểu tượng tab / nút Scene view (LabOverlay dùng)
        internal static Texture2D Dot(Color c)
        {
            const int n = 32;
            var t = new Texture2D(n, n, TextureFormat.RGBA32, false) { hideFlags = HideFlags.HideAndDontSave, filterMode = FilterMode.Bilinear };
            var px = new Color[n * n];
            float rad = n / 2f - 1.5f, mid = (n - 1) / 2f;
            for (int y = 0; y < n; y++)
                for (int x = 0; x < n; x++)
                {
                    float d = Mathf.Sqrt((x - mid) * (x - mid) + (y - mid) * (y - mid));
                    px[y * n + x] = new Color(c.r, c.g, c.b, Mathf.Clamp01(rad - d + 0.5f));
                }
            t.SetPixels(px);
            t.Apply();
            return t;
        }
    }
}
