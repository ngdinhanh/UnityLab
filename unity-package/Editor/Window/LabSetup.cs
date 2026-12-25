// Phần "cài đặt" của cửa sổ UnityLab: công cụ ngoài Unity (client, MCP server cho AI, HotPatch để vá nóng) nằm ở đâu, máy có Node /
// .NET / Claude Code chưa, và các nút cài / khởi động / đăng ký.
//
// Công cụ ở một trong hai chỗ:
// - repo: game cài bằng `node tools/unitylab.mjs install` (máy phát triển). CLI ghi Library/UnityLab/tools.json { root } trỏ về repo.
// - user: game nhận gói UnityLab-<bản>.unitypackage. Gói mang theo Tools/UnityLab-tools.tar.gz; nút Cài giải nén ra
//   %LOCALAPPDATA%\UnityLab (một bản cho cả máy, mọi game dùng chung; MCP đăng ký trỏ vào đó nên cập nhật không phải đăng ký lại).
// Kiểm tra máy (node, dotnet, claude) chạy tiến trình ngoài nên làm ở luồng nền; kết quả về luồng chính qua hàng đợi Main.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading;
using UnityEditor;
using UnityEditor.Compilation;
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace UnityLab
{
    [InitializeOnLoad]
    internal static class LabSetup
    {
        public const string McpName = "unity";

        static readonly ConcurrentQueue<Action> Main = new ConcurrentQueue<Action>();

        // tăng khi có kết quả mới: cửa sổ cập nhật
        public static int Version { get; private set; }

        static LabSetup()
        {
            _ = Lang.Code; // nạp ngôn ngữ trên luồng chính (EditorPrefs)
            EditorApplication.update += () =>
            {
                while (Main.TryDequeue(out var a))
                {
                    try { a(); } catch (Exception e) { Debug.LogWarning("[UnityLab] " + e.Message); }
                    Version++;
                }
            };
            // gói vừa nhập (hoặc bản mới): tự cài công cụ ra máy, ghi phần cho AI agent của game này, mở cửa sổ khi không ở chế độ không tương tác
            if ((!Application.isBatchMode || EnvTruthy("UNITYLAB_AUTO_INSTALL")) && BridgeServer.ShouldRun())
                EditorApplication.delayCall += AutoSetup;
        }

        static bool EnvTruthy(string name)
        {
            string v = Environment.GetEnvironmentVariable(name);
            if (string.IsNullOrWhiteSpace(v)) return false;
            v = v.Trim();
            return v == "1" || string.Equals(v, "true", StringComparison.OrdinalIgnoreCase) || string.Equals(v, "yes", StringComparison.OrdinalIgnoreCase);
        }

        // Chế độ không tương tác cho CI/batch/tự động hóa: không bật hộp thoại chặn Editor, không tự mở cửa sổ, không gọi mạng kiểm tra cập nhật.
        public static bool IsNonInteractive
        {
            get
            {
                if (Application.isBatchMode) return true;
                if (EnvTruthy("UNITYLAB_NONINTERACTIVE") || EnvTruthy("UNITYLAB_NO_PROMPT")) return true;
                if (EnvTruthy("CI") || EnvTruthy("GITHUB_ACTIONS") || EnvTruthy("GITLAB_CI") || EnvTruthy("BUILDKITE") || EnvTruthy("TF_BUILD")
                    || !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("JENKINS_URL")))
                    return true;
                try
                {
                    var cmdArgs = Environment.GetCommandLineArgs();
                    for (int i = 0; i < cmdArgs.Length; i++)
                    {
                        if (string.Equals(cmdArgs[i], "-unitylab-noninteractive", StringComparison.OrdinalIgnoreCase)
                            || string.Equals(cmdArgs[i], "-unitylab-no-prompt", StringComparison.OrdinalIgnoreCase))
                            return true;
                    }
                }
                catch (Exception ex) { LabDebug.Swallow("LabSetup.IsNonInteractiveArgs", ex); }
                return EditorPrefs.GetBool("UnityLab.NonInteractive", false);
            }
        }

        // ---------- tự cài khi nhập gói ----------
        // Máy trống: nhập gói là xong. Công cụ (kèm node.exe, hoặc tách riêng UnityLab-node.tar.gz) giải nén ra %LOCALAPPDATA%\UnityLab ở luồng nền;
        // xong thì ghi lệnh chạy + mục AGENTS.md / CLAUDE.md cho game (`agents`), đăng ký project (`register`), mở cửa sổ một lần mỗi bản (không dùng
        // hộp thoại modal chặn main thread).
        // Tắt tự cài: EditorPrefs UnityLab.NoAutoInstall = true (nút Cài trong cửa sổ vẫn dùng được).

        public static bool AutoBusy { get; private set; }
        static int setupPipelineRunning;

        static void AutoSetup()
        {
            string want = PackageToolsVersion;
            string kind = Tools(out var root, out var have);
            if (kind == "repo") return; // máy phát triển: công cụ ở repo
            // chưa cài xong bản này (gói mang bản mới hơn máy, hoặc chưa cài / thiếu dấu .install-ok): giải nén. Không bao giờ tự hạ bản máy xuống bản cũ hơn của gói.
            if (want != null && (have == null || !InstallComplete(have) || CompareSemver(want, have) > 0) && !EditorPrefs.GetBool("UnityLab.NoAutoInstall", false))
            {
                string archive = PackageArchive, nodeArchive = PackageNodeArchive, dest = Path.GetFullPath(UserRoot), bridgeSrc = Path.GetFullPath(PackageRoot);
                AutoBusy = true;
                LastAction = Lang.L($"Installing UnityLab tools {want}…", $"Đang cài công cụ UnityLab {want}…");
                ThreadPool.QueueUserWorkItem(_ =>
                {
                    string err = null; int n = 0;
                    try { n = Extract(archive, dest, nodeArchive, bridgeSrc); } catch (Exception e) { err = e.Message; }
                    Main.Enqueue(() =>
                    {
                        AutoBusy = false;
                        if (err != null) { LastAction = Lang.L("Install failed: ", "Cài lỗi: ") + err; Debug.LogWarning("[UnityLab] " + LastAction); return; }
                        LastAction = n > 0
                            ? Lang.L($"Installed UnityLab tools {want} to {dest} ({n} files updated)", $"Đã cài công cụ UnityLab {want} vào {dest} ({n} file mới)")
                            : Lang.L($"UnityLab tools {want} ready in {dest}", $"Công cụ UnityLab {want} đã sẵn sàng tại {dest}");
                        Debug.Log("[UnityLab] " + LastAction);
                        RunChecks();
                        AfterTools(want);
                    });
                });
                return;
            }
            if (kind == "user")
            {
                if (Node.ok == null) RunChecks();
                AfterTools(have);
            }
        }

        // công cụ đã có trên máy: phần cho agent + đăng ký project (chạy tuần tự nền), kiểm tra cập nhật & mở cửa sổ (khi có tương tác)
        static void AfterTools(string version)
        {
            string kind = Tools(out var root, out _);
            if (kind == null) return;
            RunPostToolsPipeline(root, version, kind == "user");
            bool nonInteractive = IsNonInteractive;
            if (kind == "user" && !nonInteractive && AutoUpdateCheckOn && !SessionState.GetBool("UnityLab.UpdateCheckedOnce", false))
            {
                SessionState.SetBool("UnityLab.UpdateCheckedOnce", true);
                CheckForUpdate(force: false);
            }
            string key = "UnityLab.Onboarded." + version;
            if (!nonInteractive && !EditorPrefs.GetBool(key, false))
            {
                EditorPrefs.SetBool(key, true);
                UnityLabWindow.Open(UnityLabWindow.Page.Main);
            }
        }

        // Chạy WriteAgentDocs + RegisterProjectOnce tuần tự trên một worker để tránh nghẽn ThreadPool / Defender khi mở nhiều node.exe cùng lúc
        static void RunPostToolsPipeline(string root, string version, bool registerProject)
        {
            string docsKey = ProjectKey("AgentDocs");
            bool docsOn = AgentDocsOn;
            string docsDone = EditorPrefs.GetString(docsKey, "");
            string docsMark = (docsOn ? "on:" : "off:") + version;
            bool hasLauncher = File.Exists(Path.Combine(ProjectPathOnDisk, "unitylab.cmd"));
            bool hasDocsState = File.Exists(Path.Combine(ProjectPathOnDisk, "Library", "UnityLab", "agent-docs.json"));
            bool needDocs = docsDone != docsMark || (docsOn && (!hasLauncher || !hasDocsState));

            string regKey = ProjectKey("Registered");
            bool needReg = registerProject && (EditorPrefs.GetString(regKey, "") != version || !IsProjectRegisteredOnDisk(root, ProjectPathOnDisk));

            if (!needDocs && !needReg) return;
            if (Interlocked.CompareExchange(ref setupPipelineRunning, 1, 0) != 0) return;

            string cli = CliScript(root), proj = ProjectPath;
            string[] docsArgs = !docsOn
                ? new[] { cli, "agents", "--game", proj, "--remove" }
                : (docsDone.StartsWith("on:") && hasDocsState)
                    ? new[] { cli, "agents", "--game", proj, "--refresh-only" }
                    : new[] { cli, "agents", "--game", proj };
            string[] regArgs = new[] { cli, "register", "--game", proj };

            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    if (needDocs)
                    {
                        var r = RunNode(root, docsArgs, 60000);
                        Main.Enqueue(() =>
                        {
                            if (r.code == 0) EditorPrefs.SetString(docsKey, docsMark);
                            else Debug.LogWarning("[UnityLab] AI agent instructions / launcher (unitylab.cmd, AGENTS.md) not written: " + (r.output ?? "").Trim());
                        });
                    }
                    if (needReg)
                    {
                        var r = RunNode(root, regArgs, 45000);
                        Main.Enqueue(() =>
                        {
                            if (r.code == 0) EditorPrefs.SetString(regKey, version);
                            else Debug.LogWarning("[UnityLab] Project registration failed: " + (r.output ?? "").Trim());
                        });
                    }
                }
                finally
                {
                    Interlocked.Exchange(ref setupPipelineRunning, 0);
                }
            });
        }

        static bool IsProjectRegisteredOnDisk(string root, string projectDiskPath)
        {
            try
            {
                if (string.IsNullOrEmpty(root) || string.IsNullOrEmpty(projectDiskPath)) return false;
                string f = Path.Combine(root, "state", "installs.json");
                if (!File.Exists(f)) return false;
                var obj = PsAssistant.UI.Editor.Json.Parse(File.ReadAllText(f)) as Dictionary<string, object>;
                if (obj == null) return false;
                string want = Path.GetFullPath(projectDiskPath).TrimEnd('\\', '/');
                foreach (var k in obj.Keys)
                {
                    if (string.IsNullOrEmpty(k)) continue;
                    try
                    {
                        if (string.Equals(Path.GetFullPath(k).TrimEnd('\\', '/'), want, StringComparison.OrdinalIgnoreCase))
                            return true;
                    }
                    catch { }
                }
            }
            catch (Exception ex) { LabDebug.Swallow("LabSetup.IsProjectRegistered", ex); }
            return false;
        }

        // ---------- tự kiểm tra & áp bản cập nhật ký số (chỉ chế độ user, không chạy ở repo dev) ----------

        public sealed class UpdateStatus
        {
            public bool checking, applying, hasUpdate, manualRequired;
            public string current, latest, pageUrl, error, message, sizeText;
            public string[] notes = Array.Empty<string>();
        }

        public static readonly UpdateStatus Update = new UpdateStatus();

        public static bool AutoUpdateCheckOn
        {
            get => Environment.GetEnvironmentVariable("UNITYLAB_NO_UPDATE_CHECK") != "1" && EditorPrefs.GetBool("UnityLab.AutoUpdateCheck", true);
            set => EditorPrefs.SetBool("UnityLab.AutoUpdateCheck", value);
        }

        internal static int CompareSemver(string a, string b)
        {
            if (!TryParseSemver(a, out int am, out int an, out int ap, out string apre) ||
                !TryParseSemver(b, out int bm, out int bn, out int bp, out string bpre))
                return string.CompareOrdinal(a ?? "", b ?? "");
            if (am != bm) return am < bm ? -1 : 1;
            if (an != bn) return an < bn ? -1 : 1;
            if (ap != bp) return ap < bp ? -1 : 1;
            if (apre == bpre) return 0;
            if (string.IsNullOrEmpty(apre)) return 1;
            if (string.IsNullOrEmpty(bpre)) return -1;
            return string.CompareOrdinal(apre, bpre);
        }

        static bool TryParseSemver(string s, out int maj, out int min, out int pat, out string pre)
        {
            maj = min = pat = 0;
            pre = "";
            if (string.IsNullOrWhiteSpace(s)) return false;
            s = s.Trim();
            if (s.StartsWith("v", StringComparison.OrdinalIgnoreCase)) s = s.Substring(1);
            if (s.EndsWith("-protected", StringComparison.OrdinalIgnoreCase)) s = s.Substring(0, s.Length - 10);
            int dash = s.IndexOf('-');
            string core = dash >= 0 ? s.Substring(0, dash) : s;
            pre = dash >= 0 ? s.Substring(dash + 1) : "";
            var parts = core.Split('.');
            if (parts.Length < 2) return false;
            if (!int.TryParse(parts[0], out maj) || !int.TryParse(parts[1], out min)) return false;
            if (parts.Length >= 3 && !int.TryParse(parts[2], out pat)) return false;
            return true;
        }

        public static void CheckForUpdate(bool force = false)
        {
            if (Application.isBatchMode || Update.checking || Update.applying) return;
            if (!force && IsNonInteractive) return;
            string kind = Tools(out var root, out _);
            if (kind == null) return;
            if (!force && (kind != "user" || !AutoUpdateCheckOn)) return;
            Update.checking = true;
            Update.error = null;
            Update.message = Lang.L("Checking for updates…", "Đang kiểm tra bản mới…");
            Version++;
            string cli = CliScript(root);
            string[] cliArgs = force
                ? new[] { cli, "update", "--check", "--raw", "--force" }
                : new[] { cli, "update", "--check", "--raw" };
            ThreadPool.QueueUserWorkItem(_ =>
            {
                var r = RunNode(root, cliArgs, 25000);
                Main.Enqueue(() =>
                {
                    Update.checking = false;
                    try
                    {
                        string lastLine = (r.output ?? "").Trim().Split('\n').LastOrDefault()?.Trim();
                        var obj = !string.IsNullOrEmpty(lastLine) ? PsAssistant.UI.Editor.Json.Parse(lastLine) as Dictionary<string, object> : null;
                        if (obj == null)
                        {
                            Update.error = force ? Lang.L("Update check failed", "Kiểm tra cập nhật lỗi") : null;
                            Update.message = force ? Update.error : null;
                            return;
                        }
                        bool ok = obj.TryGetValue("ok", out var ov) && ov is bool ob && ob;
                        if (!ok)
                        {
                            string err = obj.TryGetValue("error", out var ev) ? Convert.ToString(ev) : "unknown error";
                            Update.error = force ? err : null;
                            Update.message = force ? err : null;
                            return;
                        }
                        Update.current = obj.TryGetValue("current", out var cv) ? Convert.ToString(cv) : UnityLabVersion.Version;
                        Update.latest = obj.TryGetValue("latest", out var lv) ? Convert.ToString(lv) : Update.current;
                        Update.hasUpdate = obj.TryGetValue("hasUpdate", out var hv) && hv is bool hb && hb;
                        Update.manualRequired = (obj.TryGetValue("manualRequired", out var mv) && mv is bool mb && mb) || kind != "user";
                        Update.pageUrl = obj.TryGetValue("pageUrl", out var pv) ? Convert.ToString(pv) : "https://github.com/ngdinhanh/UnityLab/releases";
                        Update.sizeText = "";
                        if (obj.TryGetValue("asset", out var av) && av is Dictionary<string, object> asset && asset.TryGetValue("size", out var sv))
                        {
                            double mbSize = Convert.ToDouble(sv) / 1048576.0;
                            if (mbSize > 0.05) Update.sizeText = mbSize.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + " MB";
                        }
                        var notesList = new List<string>();
                        if (obj.TryGetValue("notes", out var nv) && nv is List<object> nl)
                            foreach (var item in nl) if (item != null) notesList.Add(Convert.ToString(item));
                        Update.notes = notesList.ToArray();
                        Update.error = null;
                        Update.message = Update.hasUpdate
                            ? Lang.L($"UnityLab v{Update.latest} is available", $"Có bản mới UnityLab v{Update.latest}")
                            : Lang.L($"Up to date (v{Update.current})", $"Đang ở bản mới nhất (v{Update.current})");
                    }
                    catch (Exception e)
                    {
                        Update.error = force ? e.Message : null;
                        Update.message = force ? e.Message : null;
                    }
                });
            });
        }

        public static void ApplyUpdateNow()
        {
            if (Update.applying || Tools(out var root, out _) != "user") return;
            if (EditorApplication.isPlaying)
            {
                Update.error = Lang.L("Stop Play Mode before updating UnityLab.", "Hãy dừng Play Mode trước khi cập nhật UnityLab.");
                Update.message = Update.error;
                Version++;
                return;
            }
            Update.applying = true;
            Update.error = null;
            Update.message = Lang.L($"Downloading and applying UnityLab v{Update.latest}…", $"Đang tải và cài UnityLab v{Update.latest}…");
            Version++;
            string cli = CliScript(root), proj = ProjectPath;
            string[] cliArgs = new[] { cli, "update", "--game", proj, "--no-refresh", "--raw" };
            ThreadPool.QueueUserWorkItem(_ =>
            {
                var r = RunNode(root, cliArgs, 240000);
                Main.Enqueue(() =>
                {
                    Update.applying = false;
                    string lastLine = (r.output ?? "").Trim().Split('\n').LastOrDefault()?.Trim();
                    Dictionary<string, object> obj = null;
                    try { if (!string.IsNullOrEmpty(lastLine)) obj = PsAssistant.UI.Editor.Json.Parse(lastLine) as Dictionary<string, object>; } catch (Exception ex) { LabDebug.Swallow("LabSetup.UpdateParse", ex); }
                    bool ok = r.code == 0 && obj != null && obj.TryGetValue("ok", out var ov) && ov is bool ob && ob;
                    if (!ok)
                    {
                        string err = (obj != null && obj.TryGetValue("error", out var ev) ? Convert.ToString(ev) : null) ?? lastLine ?? "update failed";
                        Update.error = err;
                        Update.message = Lang.L("Update failed: ", "Cập nhật lỗi: ") + err;
                        Debug.LogWarning("[UnityLab] " + Update.message);
                        return;
                    }
                    string newVer = obj.TryGetValue("version", out var vv) ? Convert.ToString(vv) : Update.latest;
                    Update.hasUpdate = false;
                    Update.current = newVer;
                    Update.error = null;
                    Update.message = Lang.L($"Updated to v{newVer}. Reloading Editor…", $"Đã cập nhật lên v{newVer}. Đang nạp lại Editor…");
                    Debug.Log("[UnityLab] " + Update.message);
                    EditorApplication.delayCall += () => AssetDatabase.Refresh(ImportAssetOptions.ForceUpdate);
                });
            });
        }

        public static void SyncProjectFromLocalTools()
        {
            if (Busy || Tools(out var root, out _) != "user") return;
            if (EditorApplication.isPlaying)
            {
                LastAction = Lang.L("Stop Play Mode before syncing UnityLab.", "Hãy dừng Play Mode trước khi đồng bộ UnityLab.");
                Version++;
                return;
            }
            string cli = CliScript(root), proj = ProjectPath;
            Busy = true;
            LastAction = Lang.L("Syncing project to local UnityLab version…", "Đang đồng bộ project lên bản UnityLab trên máy…");
            Version++;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                var r = RunNode(root, new[] { cli, "install", "--game", proj }, 180000);
                Main.Enqueue(() =>
                {
                    Busy = false;
                    if (r.code == 0)
                    {
                        LastAction = Lang.L("Project synced. Reloading…", "Đã đồng bộ project. Đang nạp lại…");
                        EditorApplication.delayCall += () => AssetDatabase.Refresh(ImportAssetOptions.ForceUpdate);
                    }
                    else
                    {
                        LastAction = Lang.L("Sync failed: ", "Đồng bộ lỗi: ") + ((r.output ?? "").Trim().Split('\n').LastOrDefault()?.Trim() ?? "error");
                    }
                });
            });
        }

        // khóa EditorPrefs theo project (EditorPrefs là của cả máy)
        static string ProjectKey(string what) => "UnityLab." + what + "." + Hash(ProjectPath.ToLowerInvariant());
        static string Hash(string s)
        {
            using (var sha = System.Security.Cryptography.SHA1.Create())
                return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(s)), 0, 6).Replace("-", "");
        }

        // ghi AGENTS.md / CLAUDE.md cho AI agent: bật mặc định, tắt trong Cài đặt (gỡ mục ra)
        public static bool AgentDocsOn
        {
            get => !EditorPrefs.GetBool(ProjectKey("AgentDocsOff"), false);
            set
            {
                EditorPrefs.SetBool(ProjectKey("AgentDocsOff"), !value);
                EditorPrefs.DeleteKey(ProjectKey("AgentDocs"));
                if (Tools(out var root, out var v) != null) WriteAgentDocs(root, v ?? "repo");
            }
        }

        // `agents` mỗi khi bản công cụ đổi hoặc thiếu unitylab.cmd / agent-docs.json trên đĩa
        static void WriteAgentDocs(string root, string version)
        {
            string key = ProjectKey("AgentDocs");
            bool on = AgentDocsOn;
            string done = EditorPrefs.GetString(key, "");
            string mark = (on ? "on:" : "off:") + version;
            bool hasLauncher = File.Exists(Path.Combine(ProjectPathOnDisk, "unitylab.cmd"));
            bool hasState = File.Exists(Path.Combine(ProjectPathOnDisk, "Library", "UnityLab", "agent-docs.json"));
            if (done == mark && (!on || (hasLauncher && hasState))) return;
            string[] args = !on
                ? new[] { CliScript(root), "agents", "--game", ProjectPath, "--remove" }
                : (done.StartsWith("on:") && hasState)
                    ? new[] { CliScript(root), "agents", "--game", ProjectPath, "--refresh-only" }
                    : new[] { CliScript(root), "agents", "--game", ProjectPath };
            ThreadPool.QueueUserWorkItem(_ =>
            {
                var r = RunNode(root, args, 60000);
                Main.Enqueue(() =>
                {
                    if (r.code == 0) EditorPrefs.SetString(key, mark);
                    else Debug.LogWarning("[UnityLab] AI agent instructions (AGENTS.md / CLAUDE.md) not written: " + (r.output ?? "").Trim());
                });
            });
        }

        // ---------- project khác trên máy (danh sách của Unity Hub) ----------

        public class HubProject { public string path, title, version; public bool hasBridge, supported; }

        // %APPDATA%\UnityHub\projects-v1.json: { data: { "<đường dẫn>": { title, path, version } } }; bỏ project này và thư mục không còn
        public static List<HubProject> HubProjects()
        {
            var list = new List<HubProject>();
            try
            {
                string f = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "UnityHub", "projects-v1.json");
                if (!File.Exists(f)) return list;
                var root = PsAssistant.UI.Editor.Json.Parse(File.ReadAllText(f)) as Dictionary<string, object>;
                if (root == null || !(root.TryGetValue("data", out var d) && d is Dictionary<string, object> data)) return list;
                string me = Path.GetFullPath(ProjectPath).TrimEnd('\\', '/');
                foreach (var kv in data)
                {
                    var e = kv.Value as Dictionary<string, object>;
                    string p = e != null && e.TryGetValue("path", out var pv) && pv is string ps ? ps : kv.Key;
                    if (string.IsNullOrEmpty(p) || !Directory.Exists(Path.Combine(p, "Assets"))) continue;
                    if (string.Equals(Path.GetFullPath(p).TrimEnd('\\', '/'), me, StringComparison.OrdinalIgnoreCase)) continue;
                    string ver = e != null && e.TryGetValue("version", out var vv) ? Convert.ToString(vv) : "";
                    int.TryParse((ver ?? "").Split('.')[0], out int major);
                    bool supported = major >= 2021;
                    list.Add(new HubProject
                    {
                        path = p, version = ver, supported = supported,
                        title = e != null && e.TryGetValue("title", out var tv) && tv is string ts && ts.Length > 0 ? ts : Path.GetFileName(p),
                        hasBridge = Directory.Exists(Path.Combine(p, "Assets", "UnityLab")) || Directory.Exists(Path.Combine(p, "Assets", "LabCode.PsdUiBridge")),
                    });
                }
            }
            catch (Exception ex) { LabDebug.Swallow("LabSetup.HubProjects", ex); /* file của Hub đổi dạng: không liệt kê */ }
            return list.OrderBy(x => x.title, StringComparer.OrdinalIgnoreCase).ToList();
        }

        // chép UnityLab vào project khác bằng công cụ trên máy (CLI install: bridge + lệnh chạy + mục AGENTS.md / CLAUDE.md), chạy nền
        public static void AddToProject(HubProject p)
        {
            if (Tools(out var root, out _) == null) { LastAction = Lang.L("No tools yet: install them first", "Chưa có công cụ: cài trước"); return; }
            RunAction(Lang.L($"Add UnityLab to {p.title}", $"Thêm UnityLab vào {p.title}"), NodeExe(root), JoinWinArgs(CliScript(root), "install", "--game", p.path), 600000);
        }

        // ---------- node / dotnet ----------

        // node chạy công cụ: bản đi kèm gói (<gốc>/node/node.exe) nếu có, không thì node trên PATH
        public static string NodeExe(string root)
        {
            if (root == null) return "node";
            if (Application.platform == RuntimePlatform.WindowsEditor)
            {
                string bundled = Path.Combine(root, "node", "node.exe");
                if (File.Exists(bundled)) return bundled.Replace('/', Path.DirectorySeparatorChar);
            }
            return "node";
        }
        // theo đường dẫn CLI (<gốc>/tools/unitylab.mjs)
        public static string NodeForCli(string cli) => NodeExe(Path.GetDirectoryName(Path.GetDirectoryName(cli)));

        // dotnet đi kèm Editor này (Unity 6: Editor/Data/NetCoreRuntime, .NET 6): HotPatch chạy bằng nó khi máy không cài .NET
        public static string UnityDotnet
        {
            get
            {
                string envDotnet = Environment.GetEnvironmentVariable("UNITYLAB_DOTNET");
                if (!string.IsNullOrWhiteSpace(envDotnet) && File.Exists(envDotnet.Trim())) return envDotnet.Trim();
                string bin = Application.platform == RuntimePlatform.WindowsEditor ? "dotnet.exe" : "dotnet";
                string f = Path.Combine(EditorApplication.applicationContentsPath, "NetCoreRuntime", bin);
                return File.Exists(f) ? f : null;
            }
        }

        // ---------- công cụ ở đâu ----------

        public static string ProjectPath => Path.GetFullPath(Path.Combine(Application.dataPath, "..")).Replace('\\', '/');
        public static string UserRoot
        {
            get
            {
                string custom = Environment.GetEnvironmentVariable("UNITYLAB_HOME");
                if (!string.IsNullOrWhiteSpace(custom)) return Path.GetFullPath(custom.Trim());
                if (Application.platform == RuntimePlatform.OSXEditor)
                {
                    string home = Environment.GetFolderPath(Environment.SpecialFolder.Personal);
                    return Path.Combine(home, "Library", "Application Support", "UnityLab");
                }
                if (Application.platform == RuntimePlatform.LinuxEditor)
                {
                    string xdg = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
                    string baseDir = !string.IsNullOrWhiteSpace(xdg)
                        ? xdg.Trim()
                        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Personal), ".local", "share");
                    return Path.Combine(baseDir, "UnityLab");
                }
                return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "UnityLab");
            }
        }

        [Serializable] class ToolsJson { public string root = null; }

        // -> "repo" / "user" / null; root: thư mục chứa tools/unitylab.exe (Windows) hoặc tools/mcp.mjs; version: bản công cụ (user) hoặc null
        static bool HasTools(string dir) =>
            !string.IsNullOrEmpty(dir)
            && ((Application.platform == RuntimePlatform.WindowsEditor && File.Exists(Path.Combine(dir, "tools", "unitylab.exe")))
                || File.Exists(Path.Combine(dir, "tools", "mcp.mjs")));

        public static string NativeExe(string root)
        {
            if (string.IsNullOrEmpty(root) || Application.platform != RuntimePlatform.WindowsEditor) return null;
            string exe = Path.Combine(root, "tools", "unitylab.exe").Replace('/', Path.DirectorySeparatorChar);
            return File.Exists(exe) ? exe : null;
        }

        public static string Tools(out string root, out string version)
        {
            root = null;
            version = null;
            try
            {
                string f = "Library/UnityLab/tools.json";
                if (File.Exists(f))
                {
                    var t = JsonUtility.FromJson<ToolsJson>(File.ReadAllText(f));
                    // tools.json trỏ về bản cài của máy (game được thêm UnityLab từ một game khác, lệnh install của bản cài): là "user", không phải repo
                    bool isUserRoot = t != null && !string.IsNullOrEmpty(t.root) && string.Equals(Path.GetFullPath(t.root).TrimEnd('\\', '/'), Path.GetFullPath(UserRoot).TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase);
                    if (t != null && !isUserRoot && HasTools(t.root))
                    {
                        root = t.root.Replace('\\', '/');
                        return "repo";
                    }
                }
            }
            catch (Exception ex) { LabDebug.Swallow("LabSetup.ToolsJson", ex); }
            if (HasTools(UserRoot))
            {
                root = UserRoot.Replace('\\', '/');
                try { version = File.ReadAllText(Path.Combine(UserRoot, "version.txt")).Trim(); } catch (Exception ex) { LabDebug.Swallow("LabSetup.VersionTxt", ex); }
                return "user";
            }
            return null;
        }

        public static string McpScript(string root) => Path.Combine(root, "tools", "mcp.mjs").Replace('/', Path.DirectorySeparatorChar);
        public static string CliScript(string root) => Path.Combine(root, "tools", "unitylab.mjs").Replace('/', Path.DirectorySeparatorChar);

        // thư mục gốc của gói trong project (Assets/UnityLab) theo vị trí asmdef hoặc DLL biên dịch sẵn
        public static string PackageRoot
        {
            get
            {
                string asmdef = CompilationPipeline.GetAssemblyDefinitionFilePathFromAssemblyName("UnityLab.Editor");
                if (!string.IsNullOrEmpty(asmdef))
                    return Path.GetDirectoryName(Path.GetDirectoryName(asmdef)).Replace('\\', '/');
                try
                {
                    string loc = typeof(LabSetup).Assembly.Location;
                    if (!string.IsNullOrEmpty(loc))
                    {
                        string fullLoc = Path.GetFullPath(loc).Replace('\\', '/');
                        string projPrefix = ProjectPath.TrimEnd('/') + "/";
                        if (fullLoc.StartsWith(projPrefix, StringComparison.OrdinalIgnoreCase))
                        {
                            string rel = fullLoc.Substring(projPrefix.Length);
                            if (rel.StartsWith("Assets/", StringComparison.OrdinalIgnoreCase))
                            {
                                string parent = Path.GetDirectoryName(Path.GetDirectoryName(rel))?.Replace('\\', '/');
                                if (!string.IsNullOrEmpty(parent)) return parent;
                            }
                        }
                    }
                }
                catch (Exception ex) { LabDebug.Swallow("LabSetup.PackageRoot", ex); }
                return "Assets/UnityLab";
            }
        }

        public static string PackageArchive
        {
            get
            {
                string f = PackageRoot + "/Tools/UnityLab-tools.tar.gz";
                if (File.Exists(f)) return f;
                string ext = Environment.GetEnvironmentVariable("UNITYLAB_TOOLS_ARCHIVE");
                if (!string.IsNullOrWhiteSpace(ext) && File.Exists(ext.Trim())) return ext.Trim();
                return null;
            }
        }

        // Bản Node.js đi kèm khi gói tách thành 2 archive dưới 50 MB (UnityLab-tools.tar.gz + UnityLab-node.tar.gz)
        public static string PackageNodeArchive
        {
            get
            {
                string f = PackageRoot + "/Tools/UnityLab-node.tar.gz";
                if (File.Exists(f)) return f;
                string ext = Environment.GetEnvironmentVariable("UNITYLAB_TOOLS_ARCHIVE");
                if (!string.IsNullOrWhiteSpace(ext))
                {
                    string dir = Path.GetDirectoryName(ext.Trim());
                    if (!string.IsNullOrEmpty(dir))
                    {
                        string sib = Path.Combine(dir, "UnityLab-node.tar.gz");
                        if (File.Exists(sib)) return sib;
                    }
                }
                return null;
            }
        }

        static string archiveVersion, archiveVersionOf;
        static DateTime archiveStamp;

        // bản công cụ đi kèm gói (version.txt trong archive), null nếu gói không mang công cụ (cài từ repo)
        public static string PackageToolsVersion
        {
            get
            {
                string f = PackageArchive;
                if (f == null) return null;
                var stamp = File.GetLastWriteTimeUtc(f);
                if (archiveVersionOf == f && archiveStamp == stamp) return archiveVersion;
                archiveVersionOf = f;
                archiveStamp = stamp;
                archiveVersion = null;
                // static mất sau mỗi lần nạp domain: nhớ trong SessionState theo đường dẫn + giờ ghi (gói cũ để version.txt sau node.exe, đọc
                // lại mỗi lần nạp domain là giải nén ~90 MB trên luồng chính)
                string key = "UnityLab.PkgToolsVersion", tag = f + "|" + stamp.Ticks;
                // (mọi chỗ gọi ở luồng chính: AutoSetup qua delayCall, LabState, nút Cài; SessionState lỗi thì đọc tar như cũ)
                try
                {
                    if (SessionState.GetString(key + ".Of", "") == tag)
                    {
                        string saved = SessionState.GetString(key, "");
                        return archiveVersion = saved == "" ? null : saved;
                    }
                }
                catch (Exception ex) { LabDebug.Swallow("LabSetup.PkgToolsSessionRead", ex); }
                try
                {
                    foreach (var (name, data) in TarGz.Read(f))
                        if (name == "version.txt") { archiveVersion = Encoding.UTF8.GetString(data).Trim(); break; }
                }
                catch
                {
                    // đọc lỗi tạm thời (file đang bị khóa lúc import gói): không nhớ, lần sau đọc lại
                    archiveVersionOf = null;
                    return null;
                }
                try { SessionState.SetString(key, archiveVersion ?? ""); SessionState.SetString(key + ".Of", tag); } catch (Exception ex) { LabDebug.Swallow("LabSetup.PkgToolsSessionWrite", ex); }
                return archiveVersion;
            }
        }

        // giải nén công cụ của gói ra %LOCALAPPDATA%\UnityLab (ghi đè; thư mục tools/hotpatch/run của HotPatch đang chạy không đụng)
        public static string Install()
        {
            string f = PackageArchive ?? throw new Exception(Lang.L("this package carries no tools (a game installed from the repo uses the repo's tools)", "gói không mang công cụ (game cài từ repo thì dùng công cụ trong repo)"));
            string dest = Path.GetFullPath(UserRoot);
            string bridgeSrc = Path.GetFullPath(PackageRoot);
            int n = Extract(f, dest, PackageNodeArchive, bridgeSrc);
            string v = PackageToolsVersion;
            if (v != null) AfterTools(v);
            return Lang.L($"Installed to {dest} ({n} files updated)", $"Đã cài vào {dest} ({n} file mới)");
        }

        public static void InstallAsync(Action onDone = null) => InstallFromArchiveAsync(PackageArchive, PackageNodeArchive, PackageToolsVersion, onDone);

        public static void InstallFromArchiveAsync(string archivePath, string nodeArchivePath = null, string knownVersion = null, Action onDone = null)
        {
            if (AutoBusy || Busy) return;
            if (string.IsNullOrEmpty(archivePath) || !File.Exists(archivePath))
            {
                LastAction = Lang.L("this package carries no tools (choose a UnityLab-*-tools.tar.gz archive or set UNITYLAB_TOOLS_ARCHIVE)", "gói không mang công cụ (chọn file UnityLab-*-tools.tar.gz hoặc đặt UNITYLAB_TOOLS_ARCHIVE)");
                onDone?.Invoke();
                return;
            }
            if (string.IsNullOrEmpty(nodeArchivePath))
            {
                string sib = Path.Combine(Path.GetDirectoryName(archivePath) ?? "", "UnityLab-node.tar.gz");
                if (File.Exists(sib)) nodeArchivePath = sib;
            }
            string dest = Path.GetFullPath(UserRoot);
            string bridgeSrc = Path.GetFullPath(PackageRoot);
            AutoBusy = true;
            LastAction = Lang.L("Installing UnityLab tools…", "Đang cài công cụ UnityLab…");
            Version++;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                string err = null;
                int n = 0;
                try { n = Extract(archivePath, dest, nodeArchivePath, bridgeSrc); }
                catch (Exception e) { err = e.Message; }
                Main.Enqueue(() =>
                {
                    AutoBusy = false;
                    if (err != null)
                    {
                        LastAction = Lang.L("Install failed: ", "Cài lỗi: ") + err;
                    }
                    else
                    {
                        LastAction = Lang.L($"Installed to {dest} ({n} files updated)", $"Đã cài vào {dest} ({n} file mới)");
                        RunChecks();
                        string ver = knownVersion;
                        if (string.IsNullOrEmpty(ver)) Tools(out string unusedRoot, out ver);
                        if (!string.IsNullOrEmpty(ver)) AfterTools(ver);
                    }
                    onDone?.Invoke();
                });
            });
        }

        // giải nén (chạy được ở luồng nền: không gọi API Unity). File không đổi thì bỏ qua; file đang bị khóa (node.exe của MCP / CLI server
        // đang chạy) thì đổi tên bản cũ (Windows cho đổi tên exe đang chạy) rồi ghi bản mới; bản cũ xóa ở lần cài sau. -> số file đã ghi
        // Cài dở (lỗi giữa chừng, domain nạp lại / Unity tắt lúc đang giải nén, bản tới 0.9.7 ghi version.txt trước node.exe) phải tự sửa ở lần
        // sau: version.txt và dấu cài xong (.install-ok) chỉ được ghi SAU khi mọi file khác đã ghi xong, mỗi file ghi ra file tạm rồi thay
        // (không bao giờ để file cụt). Đầu lượt xóa dấu cài xong: lượt bị cắt ngang thì AutoSetup thấy chưa cài xong và giải nén lại.
        // Hai domain / hai Editor cùng giải nén: chờ tối đa 30 s khóa .installing.lock; nếu lượt kia vừa cài xong đúng bản thì bỏ qua không lỗi.
        const string InstallOkFile = ".install-ok", InstallLockFile = ".installing.lock", VersionEntry = "version.txt";

        // công cụ của máy đã giải nén XONG đúng bản này (dấu ghi sau cùng)
        public static bool InstallComplete(string version)
        {
            try
            {
                string f = Path.Combine(UserRoot, InstallOkFile);
                return version != null && File.Exists(f) && File.ReadAllText(f).Trim() == version;
            }
            catch { return false; }
        }

        public static int Extract(string archive, string dest) => Extract(archive, dest, null, null);

        public static int Extract(string archive, string dest, string nodeArchive) => Extract(archive, dest, nodeArchive, null);

        public static int Extract(string archive, string dest, string nodeArchive, string bridgeSrcDir)
        {
            dest = Path.GetFullPath(dest).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            Directory.CreateDirectory(dest);
            string lockPath = Path.Combine(dest, InstallLockFile);
            FileStream lockStream = null;
            bool waitedForOther = false;
            for (int attempt = 0; attempt < 120; attempt++)
            {
                lockStream = TryLock(lockPath);
                if (lockStream != null) break;
                waitedForOther = true;
                Thread.Sleep(250);
            }
            if (lockStream == null)
                throw new IOException("another UnityLab install is extracting to " + dest + " right now; it is retried on the next domain reload");
            using (lockStream)
            {
                // Nếu vừa chờ domain/Editor khác giải nén xong cùng phiên bản -> không cần ghi đè lại
                if (waitedForOther)
                {
                    string expectedVer = ReadArchiveVersion(archive);
                    if (!string.IsNullOrEmpty(expectedVer) && File.Exists(Path.Combine(dest, InstallOkFile))
                        && File.ReadAllText(Path.Combine(dest, InstallOkFile)).Trim() == expectedVer)
                        return 0;
                }
                // chỉ dọn trong chính thư mục cài (top-level + tools/bridge/node): KHÔNG quét AllDirectories trên dest vì dest chứa workers/spares có junction tới project thật
                foreach (var pattern in new[] { "*.old-unitylab", "*.unitylab-tmp" })
                {
                    try
                    {
                        foreach (var old in Directory.GetFiles(dest, pattern, SearchOption.TopDirectoryOnly))
                            try { File.Delete(old); } catch (Exception ex) { LabDebug.Swallow("LabSetup.CleanTopOld", ex); /* còn chạy */ }
                    }
                    catch (Exception ex) { LabDebug.Swallow("LabSetup.ListTopOld", ex); }
                    foreach (var sub in new[] { "tools", "bridge", "node" })
                    {
                        string subDir = Path.Combine(dest, sub);
                        if (!Directory.Exists(subDir)) continue;
                        try
                        {
                            foreach (var old in Directory.GetFiles(subDir, pattern, SearchOption.AllDirectories))
                                try { File.Delete(old); } catch (Exception ex) { LabDebug.Swallow("LabSetup.CleanSubOld", ex); /* còn chạy */ }
                        }
                        catch (Exception ex) { LabDebug.Swallow("LabSetup.ListSubOld", ex); }
                    }
                }
                try { File.Delete(Path.Combine(dest, InstallOkFile)); } catch (Exception ex) { LabDebug.Swallow("LabSetup.DeleteOkMarker", ex); }
                int n = 0;
                byte[] version = null;
                bool archiveHadBridge = false;
                bool archiveHadRoslyn = false;
                foreach (var (name, data) in TarGz.Read(archive))
                {
                    if (name == VersionEntry) { version = data; continue; } // ghi sau cùng
                    string rel = (name ?? "").Replace('/', Path.DirectorySeparatorChar).TrimStart(Path.DirectorySeparatorChar);
                    if (string.IsNullOrEmpty(rel) || rel.IndexOf('\0') >= 0 || rel.IndexOf("..", StringComparison.Ordinal) >= 0) continue;
                    if (rel.StartsWith("bridge" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) archiveHadBridge = true;
                    if (rel.IndexOf("Microsoft.CodeAnalysis", StringComparison.OrdinalIgnoreCase) >= 0) archiveHadRoslyn = true;
                    string path = Path.GetFullPath(Path.Combine(dest, rel));
                    if (!path.StartsWith(dest + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) continue; // không ghi ra ngoài
                    if (WriteFile(path, data)) n++;
                }
                if (!string.IsNullOrEmpty(nodeArchive) && File.Exists(nodeArchive))
                {
                    foreach (var (name, data) in TarGz.Read(nodeArchive))
                    {
                        if (name == VersionEntry) continue;
                        string rel = (name ?? "").Replace('/', Path.DirectorySeparatorChar).TrimStart(Path.DirectorySeparatorChar);
                        if (string.IsNullOrEmpty(rel) || rel.IndexOf('\0') >= 0 || rel.IndexOf("..", StringComparison.Ordinal) >= 0) continue;
                        string path = Path.GetFullPath(Path.Combine(dest, rel));
                        if (!path.StartsWith(dest + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) continue;
                        if (WriteFile(path, data)) n++;
                    }
                }
                // Dọn Roslyn dư từ bản cài cũ (HotPatch nay nạp động từ <Unity>/Editor/Data/DotNetSdkRoslyn)
                if (!archiveHadRoslyn)
                {
                    foreach (var staleDll in new[] { "Microsoft.CodeAnalysis.dll", "Microsoft.CodeAnalysis.CSharp.dll" })
                    {
                        string p = Path.Combine(dest, "tools", "hotpatch", "bin", staleDll);
                        if (File.Exists(p))
                            try { File.Delete(p); } catch (Exception ex) { LabDebug.Swallow("LabSetup.CleanStaleRoslyn", ex); }
                    }
                }
                // Gói mới không nhúng trùng bridge/ trong UnityLab-tools.tar.gz: chép trực tiếp từ Assets/UnityLab sang <dest>/bridge/ (phục vụ `new` / thêm project khác)
                if (!archiveHadBridge && !string.IsNullOrEmpty(bridgeSrcDir) && Directory.Exists(bridgeSrcDir))
                    n += MirrorProjectBridgeToTools(bridgeSrcDir, Path.Combine(dest, "bridge"));
                if (version != null && WriteFile(Path.Combine(dest, VersionEntry), version)) n++;
                string v = version != null ? Encoding.UTF8.GetString(version).Trim() : "";
                AtomicFile.WriteAllText(Path.Combine(dest, InstallOkFile), v + "\n");
                return n;
            }
        }

        static int MirrorProjectBridgeToTools(string srcDir, string dstDir)
        {
            int n = 0;
            srcDir = Path.GetFullPath(srcDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            dstDir = Path.GetFullPath(dstDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var kept = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            void Walk(string curSrc, string relPrefix)
            {
                foreach (var entry in Directory.GetFileSystemEntries(curSrc))
                {
                    string name = Path.GetFileName(entry);
                    if (string.IsNullOrEmpty(name) || name.StartsWith(".")) continue;
                    if (string.IsNullOrEmpty(relPrefix) &&
                        (name.Equals("Tools", StringComparison.OrdinalIgnoreCase) || name.Equals("Tools.meta", StringComparison.OrdinalIgnoreCase)))
                        continue;
                    string rel = string.IsNullOrEmpty(relPrefix) ? name : Path.Combine(relPrefix, name);
                    if (Directory.Exists(entry))
                    {
                        Walk(entry, rel);
                    }
                    else
                    {
                        string dstFile = Path.Combine(dstDir, rel);
                        kept.Add(dstFile);
                        try
                        {
                            byte[] data = File.ReadAllBytes(entry);
                            if (WriteFile(dstFile, data)) n++;
                        }
                        catch (Exception ex) { LabDebug.Swallow("LabSetup.MirrorBridgeFile", ex); }
                    }
                }
            }
            try
            {
                Directory.CreateDirectory(dstDir);
                Walk(srcDir, "");
                foreach (var existing in Directory.GetFiles(dstDir, "*", SearchOption.AllDirectories))
                {
                    if (!kept.Contains(existing))
                        try { File.Delete(existing); } catch (Exception ex) { LabDebug.Swallow("LabSetup.PruneBridgeFile", ex); }
                }
            }
            catch (Exception ex) { LabDebug.Swallow("LabSetup.MirrorBridge", ex); }
            return n;
        }

        static string ReadArchiveVersion(string archive)
        {
            try
            {
                foreach (var (name, data) in TarGz.Read(archive))
                    if (name == VersionEntry) return Encoding.UTF8.GetString(data).Trim();
            }
            catch { }
            return null;
        }

        static FileStream TryLock(string file)
        {
            try { return new FileStream(file, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose); }
            catch (IOException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
        }

        // -> true nếu đã ghi (file khác bản trong gói)
        static bool WriteFile(string path, byte[] data)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            if (File.Exists(path) && new FileInfo(path).Length == data.Length && File.ReadAllBytes(path).AsSpan().SequenceEqual(data)) return false;
            string tmp = path + ".unitylab-tmp";
            File.WriteAllBytes(tmp, data);
            try
            {
                try { AtomicFile.Replace(tmp, path); }
                catch (Exception) when (File.Exists(tmp) && File.Exists(path))
                {
                    // file đang bị khóa (node.exe của MCP / CLI đang chạy): Windows cho đổi tên exe đang chạy -> dời bản cũ đi (xóa ở lần cài sau)
                    File.Move(path, path + "." + DateTime.UtcNow.Ticks + ".old-unitylab");
                    File.Move(tmp, path);
                }
            }
            catch (Exception ex) { try { if (File.Exists(tmp)) File.Delete(tmp); } catch (Exception delEx) { LabDebug.Swallow("LabSetup.DeleteTmp", delEx); } LabDebug.Swallow("LabSetup.WriteFile", ex); throw; }
            return true;
        }

        // ---------- kiểm tra máy (luồng nền) ----------

        public class Check
        {
            public bool? ok;        // null: đang kiểm / chưa kiểm
            public string text;     // một dòng cho người dùng
            public string detail;   // thêm (đường dẫn, lệnh...)
        }

        public static readonly Check Node = new Check(), Dotnet = new Check(), Claude = new Check();
        public static bool Checking { get; private set; }
        static bool recheckWanted;
        public static DateTime LastCheck { get; private set; }
        public static string LastAction;    // kết quả nút vừa bấm
        public static bool Busy;            // đang chạy một nút (cài, khởi động, đăng ký)

        static string FindSystemNodeExecutable()
        {
            bool isWin = Path.DirectorySeparatorChar == '\\';
            if (isWin)
            {
                var w = Run("where.exe", "node", 5000);
                if (w.code == 0 && !string.IsNullOrWhiteSpace(w.output))
                {
                    foreach (var line in w.output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                    {
                        string cand = line.Trim();
                        if (cand.Length > 0 && File.Exists(cand) && string.Equals(Path.GetExtension(cand), ".exe", StringComparison.OrdinalIgnoreCase))
                            return cand;
                    }
                }
                foreach (var fallback in new[]
                {
                    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "nodejs", "node.exe"),
                    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "nodejs", "node.exe"),
                })
                {
                    if (!string.IsNullOrEmpty(fallback) && File.Exists(fallback)) return fallback;
                }
            }
            return "node";
        }

        static (int code, string output) RunNode(string root, string[] cliArgs, int timeoutMs)
        {
            // Ưu tiên chạy thẳng tools/unitylab.exe native Rust (không cần node.exe, nhanh hơn ~5x, không bị Defender quét 70 MB node.exe)
            string nativeExe = NativeExe(root);
            if (!string.IsNullOrEmpty(nativeExe) && cliArgs != null && cliArgs.Length >= 1
                && (cliArgs[0].EndsWith("unitylab.mjs", StringComparison.OrdinalIgnoreCase) || string.Equals(cliArgs[0], CliScript(root), StringComparison.OrdinalIgnoreCase)))
            {
                var sub = new string[cliArgs.Length - 1];
                Array.Copy(cliArgs, 1, sub, 0, sub.Length);
                string nativeJoined = JoinWinArgs(sub);
                var rn = Run(nativeExe, nativeJoined, timeoutMs);
                if (rn.code == -2)
                {
                    Thread.Sleep(250);
                    rn = Run(nativeExe, nativeJoined, timeoutMs);
                }
                if (rn.code == 0 || !File.Exists(CliScript(root))) return rn;
                return rn;
            }
            string joined = JoinWinArgs(cliArgs);
            string primary = NodeExe(root);
            var r = Run(primary, joined, timeoutMs);
            if (r.code == 0) return r;
            // AV / Defender vừa khóa file node.exe mới giải nén: thử lại nhanh 1 lần rồi fallback sang node hệ thống
            if (primary != "node" && r.code == -2)
            {
                Thread.Sleep(300);
                r = Run(primary, joined, timeoutMs);
                if (r.code == 0) return r;
            }
            string sys = FindSystemNodeExecutable();
            if (!string.Equals(sys, primary, StringComparison.OrdinalIgnoreCase))
            {
                var r2 = Run(sys, joined, timeoutMs);
                if (r2.code == 0) return r2;
            }
            return r;
        }

        static bool TryParseNodeVersion(string raw, out string verText, out int major)
        {
            verText = "";
            major = 0;
            if (string.IsNullOrWhiteSpace(raw)) return false;
            string clean = raw.TrimStart('\uFEFF').Trim();
            var m = System.Text.RegularExpressions.Regex.Match(clean, @"v?(\d+)\.(\d+)\.(\d+)");
            if (!m.Success) return false;
            verText = "v" + m.Groups[1].Value + "." + m.Groups[2].Value + "." + m.Groups[3].Value;
            return int.TryParse(m.Groups[1].Value, out major);
        }

        public static void RunChecks()
        {
            if (Checking) { recheckWanted = true; return; }
            Checking = true;
            recheckWanted = false;
            string root = null;
            Tools(out root, out _);
            string nativeExe = NativeExe(root);
            string primaryNode = NodeExe(root), unityDotnet = UnityDotnet;
            bool primaryIsBundled = primaryNode != "node";
            ThreadPool.QueueUserWorkItem(_ =>
            {
                (int code, string output) node = (0, "");
                bool usedBundled = primaryIsBundled;
                string usedExe = primaryNode;
                if (string.IsNullOrEmpty(nativeExe))
                {
                    // Chỉ kiểm tra Node.js khi cài đặt cũ không có tools/unitylab.exe
                    node = Run(primaryNode, "--version", 10000);
                    bool nodeParsedOk = node.code == 0 && TryParseNodeVersion(node.output, out string unusedNv0, out int m0) && m0 >= 20;
                    if (!nodeParsedOk && primaryIsBundled)
                    {
                        Thread.Sleep(250);
                        node = Run(primaryNode, "--version", 10000);
                        nodeParsedOk = node.code == 0 && TryParseNodeVersion(node.output, out string unusedNv1, out int m1) && m1 >= 20;
                    }
                    if (!nodeParsedOk)
                    {
                        string sysNode = FindSystemNodeExecutable();
                        if (!string.Equals(sysNode, primaryNode, StringComparison.OrdinalIgnoreCase))
                        {
                            var sysR = Run(sysNode, "--version", 10000);
                            if (sysR.code == 0 && TryParseNodeVersion(sysR.output, out string unusedNv2, out int m2) && m2 >= 20)
                            {
                                node = sysR;
                                usedBundled = false;
                                usedExe = sysNode;
                            }
                        }
                    }
                }
                var dotnet = Run("dotnet", "--list-runtimes", 15000);
                // máy không có dotnet (hay chỉ có bản < 6): HotPatch chạy bằng dotnet.exe đi kèm Editor (tools/client.mjs dotnetFor)
                var udotnet = unityDotnet != null ? Run(unityDotnet, "--list-runtimes", 15000) : (-2, "");
                var claude = RunClaude(root, 45000, "mcp", "get", McpName);
                Main.Enqueue(() =>
                {
                    try
                    {
                        if (!string.IsNullOrEmpty(nativeExe))
                        {
                            Node.ok = true;
                            Node.text = Lang.L("Native Rust CLI (unitylab.exe) · no Node.js required", "CLI Rust native (unitylab.exe) · không cần Node.js");
                            Node.detail = nativeExe;
                        }
                        else if (node.code == 0 && TryParseNodeVersion(node.output, out string nv, out int major))
                        {
                            Node.ok = major >= 20;
                            Node.text = major >= 20
                                ? "Node " + nv + (usedBundled ? Lang.L(" (bundled with UnityLab)", " (đi kèm UnityLab)") : "")
                                : Lang.L($"Node {nv}: version 20 or newer is required", $"Node {nv}: cần bản 20 trở lên");
                            Node.detail = usedExe;
                        }
                        else
                        {
                            Node.ok = false;
                            Node.text = Lang.L("Node.js not found (version 20+ on PATH; the UnityLab package brings its own once installed)", "Chưa thấy Node.js (cần bản 20+ trên PATH; gói UnityLab mang sẵn khi cài)");
                            string errOut = (node.output ?? "").Trim();
                            Node.detail = $"{usedExe} (exit {node.code})" + (string.IsNullOrEmpty(errOut) ? "" : ": " + errOut);
                        }
                        Func<string, string> best6 = o => o.Split('\n').Where(l => l.StartsWith("Microsoft.NETCore.App ")).Select(l => l.Split(' ')[1].Trim())
                            .LastOrDefault(v => int.TryParse(v.Split('.')[0], out int m) && m >= 6);
                        string sys = dotnet.code == 0 ? best6(dotnet.output) : null;
                        string own = sys == null && udotnet.Item1 == 0 ? best6(udotnet.Item2) : null;
                        Dotnet.ok = sys != null || own != null;
                        Dotnet.text = sys != null ? ".NET " + sys : own != null ? ".NET " + own + Lang.L(" (inside this Unity Editor)", " (đi kèm Unity Editor này)")
                            : Lang.L("No .NET runtime 6+ found, and this Unity Editor has none (Unity 6 Editors include one)", "Không thấy .NET runtime 6+, Unity Editor này cũng không có (Unity 6 có sẵn)");
                        Dotnet.detail = own != null ? unityDotnet : null;
                        FillClaude(claude, root);
                    }
                    finally
                    {
                        Checking = false;
                        LastCheck = DateTime.Now;
                        if (recheckWanted)
                        {
                            recheckWanted = false;
                            RunChecks();
                        }
                    }
                });
            });
        }

        // `claude mcp get unity`: không có lệnh claude / chưa đăng ký / đã đăng ký (trỏ về đâu)
        static void FillClaude((int code, string output) r, string root)
        {
            string o = r.output ?? "";
            if (r.code != 0 && (o.Contains("is not recognized") || o.Contains("không được nhận") || r.code == -2))
            {
                Claude.ok = null;
                Claude.text = Lang.L("Claude Code CLI (claude) not found", "Chưa thấy lệnh claude của Claude Code");
                Claude.detail = null;
                return;
            }
            string cmd = o.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.StartsWith("Command:"))?.Substring(8).Trim();
            string args = o.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.StartsWith("Args:"))?.Substring(5).Trim();
            if (r.code != 0 || args == null)
            {
                Claude.ok = false;
                Claude.text = Lang.L($"MCP \"{McpName}\" is not registered in Claude Code", $"Chưa đăng ký MCP \"{McpName}\" cho Claude Code");
                Claude.detail = null;
                return;
            }
            string mcpScript = root != null ? McpScript(root) : null;
            string nativeExe = mcpScript != null ? NativeExeForScript(mcpScript) : null;
            bool same = root != null && (
                Norm(args).Contains(Norm(mcpScript))
                || (!string.IsNullOrEmpty(nativeExe) && cmd != null && Norm(cmd).Contains(Norm(nativeExe)) && args.Trim().StartsWith("mcp", StringComparison.OrdinalIgnoreCase))
            );
            Claude.ok = same;
            Claude.text = same ? Lang.L($"MCP \"{McpName}\" registered", $"Đã đăng ký MCP \"{McpName}\"") + (o.Contains("Connected") ? Lang.L(" · connected", " · kết nối được") : "")
                : Lang.L($"MCP \"{McpName}\" points somewhere else", $"MCP \"{McpName}\" đang trỏ tới chỗ khác");
            Claude.detail = (string.IsNullOrEmpty(cmd) ? "node " : cmd + " ") + args;
        }

        static string Norm(string p) => p.Replace('\\', '/').Trim('"').ToLowerInvariant();

        static string NativeExeForScript(string script)
        {
            if (string.IsNullOrEmpty(script) || Application.platform != RuntimePlatform.WindowsEditor) return null;
            string dir = Path.GetDirectoryName(script);
            if (string.IsNullOrEmpty(dir)) return null;
            string exe = Path.Combine(dir, "unitylab.exe");
            return File.Exists(exe) ? exe : null;
        }

        static void McpLaunchSpec(string script, out string command, out string[] args)
        {
            string exe = NativeExeForScript(script);
            if (!string.IsNullOrEmpty(exe))
            {
                command = exe;
                args = new[] { "mcp" };
                return;
            }
            command = NodeForCli(script);
            args = new[] { script };
        }

        // ---------- Antigravity (~/.gemini/antigravity/mcp_config.json) ----------
        // { "mcpServers": { "<tên>": { "command", "args" } | { "serverUrl" } } }. Kết nối = thêm / sửa đúng mục "unity", giữ mọi server khác;
        // trước khi ghi lưu bản sao mcp_config.json.bak-unitylab bên cạnh.

        internal static string AntigravityPathOverride; // chỉ để thử (không ghi vào cấu hình thật)

        public static string AntigravityConfigPath => AntigravityPathOverride
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".gemini", "antigravity", "mcp_config.json");

        // "ok": "unity" trỏ đúng script; "other": có "unity" trỏ chỗ khác (current); "none": chưa có; "missing": chưa cài Antigravity
        // (không có thư mục ~/.gemini/antigravity); "bad": file không đọc được (JSON lỗi / có chú thích)
        public static string AntigravityState(string script, out string current) => JsonMcpState(AntigravityConfigPath, script, out current);

        public static string ConfigureAntigravity(string script)
        {
            if (!Directory.Exists(Path.GetDirectoryName(AntigravityConfigPath)))
                return Lang.L("Antigravity not found (no ~/.gemini/antigravity folder)", "Chưa thấy Antigravity (không có thư mục ~/.gemini/antigravity)");
            string f = ConfigureJsonMcp(AntigravityConfigPath, script);
            return Lang.L($"Added \"{McpName}\" to {f} (refresh MCP servers in Antigravity)", $"Đã thêm \"{McpName}\" vào {f} (làm mới MCP servers trong Antigravity)");
        }

        // ---------- Cursor (~/.cursor/mcp.json, cùng dạng mcpServers) ----------

        public static string CursorConfigPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".cursor", "mcp.json");
        public static string CursorState(string script, out string current) => JsonMcpState(CursorConfigPath, script, out current);
        public static string ConfigureCursor(string script)
        {
            string f = ConfigureJsonMcp(CursorConfigPath, script);
            return Lang.L($"Added \"{McpName}\" to {f} (Cursor picks it up in Settings › MCP)", $"Đã thêm \"{McpName}\" vào {f} (Cursor nhận trong Settings › MCP)");
        }

        // file cấu hình dạng { "mcpServers": {...} } (Antigravity, Cursor...). "missing": thư mục của app không có (chưa cài app)
        static string JsonMcpState(string f, string script, out string current)
        {
            current = null;
            if (!Directory.Exists(Path.GetDirectoryName(f))) return "missing";
            if (!File.Exists(f)) return "none";
            Dictionary<string, object> root;
            try { root = PsAssistant.UI.Editor.Json.Parse(File.ReadAllText(f)) as Dictionary<string, object>; }
            catch { return "bad"; }
            if (root == null) return "bad";
            if (!(root.TryGetValue("mcpServers", out var ms) && ms is Dictionary<string, object> servers) || !servers.TryGetValue(McpName, out var u)) return "none";
            var entry = u as Dictionary<string, object>;
            string cmd = entry != null && entry.TryGetValue("command", out var c) ? Convert.ToString(c) : null;
            string args = entry != null && entry.TryGetValue("args", out var a) && a is List<object> list ? string.Join(" ", list) : null;
            current = entry != null && entry.TryGetValue("serverUrl", out var url) ? Convert.ToString(url)
                : (cmd != null ? cmd + " " : "") + args;
            string nativeExe = NativeExeForScript(script);
            bool matchesJs = args != null && Norm(args).Contains(Norm(script));
            bool matchesExe = !string.IsNullOrEmpty(nativeExe) && cmd != null && Norm(cmd).Contains(Norm(nativeExe)) && args != null && args.Trim().StartsWith("mcp", StringComparison.OrdinalIgnoreCase);
            return (matchesJs || matchesExe) ? "ok" : "other";
        }

        // thêm / sửa đúng mục "unity", giữ mọi server khác; lưu bản sao <file>.bak-unitylab trước khi ghi. -> đường dẫn file
        static string ConfigureJsonMcp(string f, string script)
        {
            var root = File.Exists(f) ? PsAssistant.UI.Editor.Json.Parse(File.ReadAllText(f)) as Dictionary<string, object> : new Dictionary<string, object>();
            if (root == null) throw new Exception(Lang.L(Path.GetFileName(f) + " is not a JSON object", Path.GetFileName(f) + " không phải JSON object"));
            Directory.CreateDirectory(Path.GetDirectoryName(f));
            if (File.Exists(f)) File.Copy(f, f + ".bak-unitylab", true);
            if (!(root.TryGetValue("mcpServers", out var ms) && ms is Dictionary<string, object> servers))
            {
                servers = new Dictionary<string, object>();
                root["mcpServers"] = servers;
            }
            McpLaunchSpec(script, out string mcpCmd, out string[] mcpArgs);
            servers[McpName] = new Dictionary<string, object> { ["command"] = mcpCmd, ["args"] = mcpArgs.Cast<object>().ToList() };
            File.WriteAllText(f, PrettyJson(root, 0) + "\n");
            return f;
        }

        // JSON thụt lề 2 dấu cách (đối tượng từ PsAssistant.UI.Editor.Json.Parse: Dictionary, List, string, double, bool, null)
        static string PrettyJson(object v, int ind)
        {
            string pad = new string(' ', ind * 2), pad1 = new string(' ', (ind + 1) * 2);
            switch (v)
            {
                case null: return "null";
                case bool b: return b ? "true" : "false";
                case string s: return JsonQuote(s);
                case double d: return d.ToString("R", System.Globalization.CultureInfo.InvariantCulture);
                case long l: return l.ToString(System.Globalization.CultureInfo.InvariantCulture);
                case int i: return i.ToString(System.Globalization.CultureInfo.InvariantCulture);
                case Dictionary<string, object> o:
                    return o.Count == 0 ? "{}" : "{\n" + string.Join(",\n", o.Select(kv => pad1 + JsonQuote(kv.Key) + ": " + PrettyJson(kv.Value, ind + 1))) + "\n" + pad + "}";
                case List<object> list:
                    return list.Count == 0 ? "[]" : "[\n" + string.Join(",\n", list.Select(x => pad1 + PrettyJson(x, ind + 1))) + "\n" + pad + "]";
                default: return JsonQuote(Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture));
            }
        }

        static string JsonQuote(string s)
        {
            var sb = new StringBuilder("\"");
            foreach (char c in s)
            {
                switch (c)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (c < 0x20) sb.Append("\\u").Append(((int)c).ToString("x4"));
                        else sb.Append(c);
                        break;
                }
            }
            return sb.Append('"').ToString();
        }

        // ---------- Codex (~/.codex/config.toml) ----------

        public static string CodexConfigPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex", "config.toml");

        // "ok": đã có [mcp_servers.unity] trỏ đúng script; "other": có mà trỏ chỗ khác (current = args đang có); "none": chưa có
        public static string CodexState(string script, out string current)
        {
            current = null;
            string f = CodexConfigPath;
            if (!File.Exists(f)) return "none";
            var lines = File.ReadAllLines(f);
            int at = Array.FindIndex(lines, l => l.Trim() == $"[mcp_servers.{McpName}]");
            if (at < 0) return "none";
            string cmdLine = null, argsLine = null;
            for (int i = at + 1; i < lines.Length && !lines[i].TrimStart().StartsWith("["); i++)
            {
                string l = lines[i].Trim();
                if (l.StartsWith("command")) cmdLine = l;
                else if (l.StartsWith("args")) argsLine = l;
            }
            current = argsLine ?? cmdLine;
            string nativeExe = NativeExeForScript(script);
            if (argsLine != null && Norm(argsLine.Replace("\\\\", "\\")).Contains(Norm(script))) return "ok";
            if (!string.IsNullOrEmpty(nativeExe) && cmdLine != null && Norm(cmdLine.Replace("\\\\", "\\")).Contains(Norm(nativeExe)) && argsLine != null && argsLine.Contains("\"mcp\"")) return "ok";
            return "other";
        }

        // thêm khối [mcp_servers.unity] vào CUỐI file (không sửa phần đã có); đã có khối thì thôi
        public static string ConfigureCodex(string script)
        {
            if (CodexState(script, out _) != "none") return Lang.L("Codex already has [mcp_servers." + McpName + "]: not overwritten, edit it by hand if needed", "Codex đã có [mcp_servers." + McpName + "]: không ghi đè, sửa tay nếu cần");
            string f = CodexConfigPath;
            Directory.CreateDirectory(Path.GetDirectoryName(f));
            string old = File.Exists(f) ? File.ReadAllText(f) : "";
            McpLaunchSpec(script, out string mcpCmd, out string[] mcpArgs);
            string argsToml = string.Join(", ", mcpArgs.Select(a => "\"" + a.Replace("\\", "\\\\") + "\""));
            string block = $"[mcp_servers.{McpName}]\ncommand = \"{mcpCmd.Replace("\\", "\\\\")}\"\nargs = [{argsToml}]\n";
            File.AppendAllText(f, (old.Length > 0 && !old.EndsWith("\n") ? "\n" : "") + (old.Length > 0 ? "\n" : "") + block);
            return Lang.L("Added to " + f + " (start a new Codex session to use it)", "Đã thêm vào " + f + " (mở phiên Codex mới để dùng)");
        }

        // Tự phát hiện các app AI trên máy đã nối / có thể nối tự động 1 chạm
        public static void DetectAiClients(string script, out List<string> connected, out List<string> connectable)
        {
            connected = new List<string>();
            connectable = new List<string>();
            if (string.IsNullOrEmpty(script)) return;

            if (Claude.ok == true) connected.Add("Claude Code");
            else if (Claude.ok == false) connectable.Add("Claude Code");

            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            string codexSt = CodexState(script, out _);
            if (codexSt == "ok") connected.Add("Codex");
            else if (codexSt == "none" && Directory.Exists(Path.Combine(home, ".codex"))) connectable.Add("Codex");

            string agySt = AntigravityState(script, out _);
            if (agySt == "ok") connected.Add("Antigravity");
            else if (agySt == "none" || agySt == "other") connectable.Add("Antigravity");

            string curSt = CursorState(script, out _);
            if (curSt == "ok") connected.Add("Cursor");
            else if (curSt == "none" || curSt == "other") connectable.Add("Cursor");
        }

        // Nối tự động tất cả app AI phát hiện được trên máy (không ghi đè server khác, có backup .bak-unitylab)
        public static void ConnectDetectedAi(string script)
        {
            if (string.IsNullOrEmpty(script)) return;
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var done = new List<string>();
            var errs = new List<string>();
            bool doClaude = Claude.ok == false;

            try
            {
                if (Directory.Exists(Path.Combine(home, ".codex")) && CodexState(script, out _) == "none")
                {
                    ConfigureCodex(script);
                    done.Add("Codex");
                }
            }
            catch (Exception e) { errs.Add("Codex: " + e.Message); }

            try
            {
                string st = AntigravityState(script, out _);
                if (st == "none" || st == "other")
                {
                    ConfigureAntigravity(script);
                    done.Add("Antigravity");
                }
            }
            catch (Exception e) { errs.Add("Antigravity: " + e.Message); }

            try
            {
                string st = CursorState(script, out _);
                if (st == "none" || st == "other")
                {
                    ConfigureCursor(script);
                    done.Add("Cursor");
                }
            }
            catch (Exception e) { errs.Add("Cursor: " + e.Message); }

            if (doClaude)
            {
                RegisterClaude();
                done.Add("Claude Code");
            }

            if (done.Count > 0)
            {
                LastAction = Lang.L("Connected: ", "Đã nối: ") + string.Join(", ", done)
                    + Lang.L(" (start a new AI session)", " (mở phiên AI mới)");
            }
            else if (errs.Count > 0)
            {
                LastAction = string.Join(" · ", errs);
            }
            else
            {
                LastAction = Lang.L("All detected AI apps are already connected", "Tất cả app AI phát hiện được đã nối");
            }
            Version++;
        }

        // Prompt ngắn gọn để người dùng bấm 1 nút Copy rồi dán cho bất kỳ AI agent nào tự nối MCP / CLI
        public static string BuildAiConnectPrompt(string root)
        {
            if (string.IsNullOrEmpty(root)) return "";
            string mcp = McpScript(root);
            string cli = CliScript(root);
            string node = NodeExe(root);
            string nativeExe = NativeExe(root);
            McpLaunchSpec(mcp, out string mcpCmd, out string[] mcpArgs);
            string argsJson = "[" + string.Join(", ", mcpArgs.Select(a => "\"" + a + "\"")) + "]";
            string proj = ProjectPath.Replace('/', Path.DirectorySeparatorChar);
            string cliFallback = !string.IsNullOrEmpty(nativeExe)
                ? $"\"{nativeExe}\" status --game \"{proj}\""
                : $"\"{node}\" \"{cli}\" status --game \"{proj}\"";
            return
                "Connect this AI client to UnityLab for my Unity project:\n" +
                $"- Project: {proj}\n" +
                $"- MCP server name: {McpName}\n" +
                $"- Command: {mcpCmd}\n" +
                $"- Args: {argsJson}\n" +
                $"- CLI fallback: {cliFallback}\n\n" +
                "Please add the \"unity\" stdio MCP server to your MCP config (keeping existing servers) or verify UnityLab via the CLI fallback, then confirm when connected.";
        }

        // ---------- nút ----------

        // mở HotPatch cho project này (CLI: warm) — chạy nền, kết quả vào LastAction
        public static void StartHotPatch()
        {
            if (Tools(out var root, out _) == null) { LastAction = Lang.L("No tools yet: install them first", "Chưa có công cụ: cài trước"); return; }
            string nativeExe = NativeExe(root);
            if (!string.IsNullOrEmpty(nativeExe))
                RunAction(Lang.L("Start HotPatch", "Khởi động HotPatch"), nativeExe, JoinWinArgs("warm", "--game", ProjectPath), 120000);
            else
                RunAction(Lang.L("Start HotPatch", "Khởi động HotPatch"), NodeExe(root), JoinWinArgs(CliScript(root), "warm", "--game", ProjectPath), 120000);
        }

        public static void RegisterClaude()
        {
            if (Tools(out var root, out _) == null) { LastAction = Lang.L("No tools yet: install them first", "Chưa có công cụ: cài trước"); return; }
            string script = McpScript(root);
            Busy = true;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                RunClaude(root, 30000, "mcp", "remove", McpName, "--scope", "user"); // đăng ký cũ trỏ chỗ khác: bỏ trước
                McpLaunchSpec(script, out string mcpCmd, out string[] mcpArgs);
                var claudeArgs = new List<string> { "mcp", "add", "--scope", "user", McpName, "--", mcpCmd };
                claudeArgs.AddRange(mcpArgs);
                var r = RunClaude(root, 30000, claudeArgs.ToArray());
                Main.Enqueue(() =>
                {
                    Busy = false;
                    LastAction = r.code == 0 ? Lang.L("Registered MCP in Claude Code (start a new Claude Code session to use it)", "Đã đăng ký MCP cho Claude Code (mở phiên Claude Code mới để dùng)")
                        : Lang.L("Registration failed: ", "Đăng ký lỗi: ") + r.output.Trim();
                    RunChecks();
                });
            });
        }

        internal static string QuoteWinArg(string arg)
        {
            if (string.IsNullOrEmpty(arg)) return "\"\"";
            bool needQuotes = false;
            for (int i = 0; i < arg.Length; i++)
            {
                char c = arg[i];
                if (char.IsWhiteSpace(c) || c == '"' || c == '&' || c == '|' || c == '^' || c == '<' || c == '>' || c == '%' || c == '!')
                {
                    needQuotes = true;
                    break;
                }
            }
            if (!needQuotes) return arg;
            var sb = new StringBuilder(arg.Length + 8);
            sb.Append('"');
            int bs = 0;
            for (int i = 0; i < arg.Length; i++)
            {
                char c = arg[i];
                if (c == '\\') { bs++; }
                else if (c == '"')
                {
                    sb.Append('\\', bs * 2 + 1).Append('"');
                    bs = 0;
                }
                else
                {
                    if (bs > 0) { sb.Append('\\', bs); bs = 0; }
                    sb.Append(c);
                }
            }
            if (bs > 0) sb.Append('\\', bs * 2);
            sb.Append('"');
            return sb.ToString();
        }

        static string JoinWinArgs(params string[] args)
        {
            if (args == null || args.Length == 0) return "";
            var sb = new StringBuilder();
            for (int i = 0; i < args.Length; i++)
            {
                if (i > 0) sb.Append(' ');
                sb.Append(QuoteWinArg(args[i]));
            }
            return sb.ToString();
        }

        static bool HasUnsafeShellChars(string s)
        {
            if (string.IsNullOrEmpty(s)) return false;
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (c == '&' || c == '|' || c == '^' || c == '<' || c == '>' || c == '%' || c == '!' || c == '"' || c == '\r' || c == '\n')
                    return true;
            }
            return false;
        }

        static string FindClaudeExecutable(string root, out string unwrappedNode, out string unwrappedJs)
        {
            unwrappedNode = null;
            unwrappedJs = null;
            bool isWin = Path.DirectorySeparatorChar == '\\';
            var r = Run(isWin ? "where.exe" : "which", "claude", 10000);
            if (r.code != 0 || string.IsNullOrWhiteSpace(r.output)) return null;
            var lines = r.output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            string cmdFallback = null;
            for (int i = 0; i < lines.Length; i++)
            {
                string cand = lines[i].Trim();
                if (cand.Length == 0 || !File.Exists(cand)) continue;
                string ext = Path.GetExtension(cand);
                if (!isWin || (!string.Equals(ext, ".cmd", StringComparison.OrdinalIgnoreCase) && !string.Equals(ext, ".bat", StringComparison.OrdinalIgnoreCase)))
                    return cand;
                if (cmdFallback == null) cmdFallback = cand;
            }
            if (cmdFallback != null)
            {
                TryUnwrapNpmCmd(cmdFallback, root, out unwrappedNode, out unwrappedJs);
                return cmdFallback;
            }
            return null;
        }

        static bool TryUnwrapNpmCmd(string cmdPath, string root, out string nodeExe, out string jsPath)
        {
            nodeExe = null;
            jsPath = null;
            try
            {
                string dir = Path.GetDirectoryName(cmdPath) ?? "";
                string text = File.ReadAllText(cmdPath);
                var m = System.Text.RegularExpressions.Regex.Match(text, "\"([^\"]+\\.(?:js|mjs|cjs))\"", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                if (!m.Success) return false;
                string raw = m.Groups[1].Value;
                raw = raw.Replace("%dp0%\\", dir + Path.DirectorySeparatorChar)
                         .Replace("%dp0%/", dir + Path.DirectorySeparatorChar)
                         .Replace("%dp0%", dir)
                         .Replace("%~dp0", dir + Path.DirectorySeparatorChar);
                string resolved = Path.GetFullPath(raw);
                if (!File.Exists(resolved)) return false;
                string siblingNode = Path.Combine(dir, "node.exe");
                nodeExe = File.Exists(siblingNode) ? siblingNode : NodeExe(root);
                jsPath = resolved;
                return true;
            }
            catch (Exception ex) { LabDebug.Swallow("LabSetup.TryUnwrapNpmCmd", ex); return false; }
        }

        static (int code, string output) RunClaude(string root, int timeoutMs, params string[] claudeArgs)
        {
            string exe = FindClaudeExecutable(root, out string nodeExe, out string jsPath);
            if (exe == null) return (-2, "claude not found");
            if (nodeExe != null && jsPath != null)
            {
                var all = new string[claudeArgs.Length + 1];
                all[0] = jsPath;
                Array.Copy(claudeArgs, 0, all, 1, claudeArgs.Length);
                return Run(nodeExe, JoinWinArgs(all), timeoutMs);
            }
            string ext = Path.GetExtension(exe);
            if (string.Equals(ext, ".cmd", StringComparison.OrdinalIgnoreCase) || string.Equals(ext, ".bat", StringComparison.OrdinalIgnoreCase))
            {
                for (int i = 0; i < claudeArgs.Length; i++)
                    if (HasUnsafeShellChars(claudeArgs[i]))
                        return (-2, "refused to invoke .cmd wrapper with unsafe shell characters in argument");
            }
            return Run(exe, JoinWinArgs(claudeArgs), timeoutMs);
        }

        static void RunAction(string what, string file, string args, int timeoutMs)
        {
            Busy = true;
            LastAction = what + "…";
            ThreadPool.QueueUserWorkItem(_ =>
            {
                var r = Run(file, args, timeoutMs);
                Main.Enqueue(() =>
                {
                    Busy = false;
                    string tail = (r.output ?? "").Trim().Split('\n').LastOrDefault()?.Trim();
                    LastAction = (r.code == 0 ? what + Lang.L(": done", ": xong") : what + Lang.L(" failed", " lỗi")) + (string.IsNullOrEmpty(tail) ? "" : " · " + tail);
                });
            });
        }

        // chạy tiến trình ngoài, gom stdout + stderr. code -1: hết giờ, -2: không chạy được (không có lệnh)
        public static (int code, string output) Run(string file, string args, int timeoutMs)
        {
            try
            {
                var psi = new ProcessStartInfo(file, args)
                {
                    UseShellExecute = false, CreateNoWindow = true,
                    RedirectStandardOutput = true, RedirectStandardError = true,
                    StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
                    WorkingDirectory = ProjectPathOnDisk,
                };
                using (var p = Process.Start(psi))
                {
                    var so = p.StandardOutput.ReadToEndAsync();
                    var se = p.StandardError.ReadToEndAsync();
                    // luồng nền: không gọi Lang (EditorPrefs chỉ dùng ở luồng chính)
                    if (!p.WaitForExit(timeoutMs)) { try { p.Kill(); } catch (Exception ex) { LabDebug.Swallow("LabSetup.KillTimedOut", ex); } return (-1, "timed out"); }
                    System.Threading.Tasks.Task.WaitAll(new System.Threading.Tasks.Task[] { so, se }, 5000);
                    return (p.ExitCode, (so.IsCompleted ? so.Result : "") + (se.IsCompleted ? se.Result : ""));
                }
            }
            catch (Exception e) { return (-2, e.Message); }
        }

        // đường dẫn project đọc một lần trên luồng chính (Application.dataPath không gọi được từ luồng nền)
        static readonly string ProjectPathOnDisk = Path.GetFullPath(Path.Combine(Application.dataPath, ".."));
    }

    // Đọc .tar.gz (ustar, file thường) — công cụ đi kèm gói. Không dùng ZipFile: không chắc có trong mọi mức API của Unity.
    internal static class TarGz
    {
        public static IEnumerable<(string name, byte[] data)> Read(string file)
        {
            using (var fs = File.OpenRead(file))
            using (var gz = new GZipStream(fs, CompressionMode.Decompress))
            {
                var header = new byte[512];
                while (true)
                {
                    if (!Fill(gz, header)) yield break;
                    if (header.All(b => b == 0)) yield break; // khối rỗng: hết
                    string name = Str(header, 0, 100);
                    string prefix = Str(header, 345, 155);
                    if (prefix.Length > 0) name = prefix + "/" + name;
                    long size = Convert.ToInt64(Str(header, 124, 12).Trim() is string s && s.Length > 0 ? s : "0", 8);
                    if (size < 0 || size > 256L * 1024 * 1024) throw new InvalidDataException("invalid tar entry size: " + size);
                    char type = (char)header[156];
                    var data = new byte[size];
                    if (size > 0 && !Fill(gz, data)) yield break;
                    int pad = (int)((512 - size % 512) % 512);
                    if (pad > 0) Fill(gz, new byte[pad]);
                    if (type == '0' || type == '\0') yield return (name, data);
                }
            }
        }

        static bool Fill(Stream s, byte[] buf)
        {
            int got = 0;
            while (got < buf.Length)
            {
                int n = s.Read(buf, got, buf.Length - got);
                if (n <= 0) return false;
                got += n;
            }
            return true;
        }

        static string Str(byte[] b, int at, int len)
        {
            int end = at;
            while (end < at + len && b[end] != 0) end++;
            return Encoding.UTF8.GetString(b, at, end - at);
        }
    }
}
