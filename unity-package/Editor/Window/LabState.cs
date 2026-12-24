// Trạng thái chung của UnityLab cho cửa sổ (UnityLabWindow.cs), chấm trên tab và nút Scene view (LabOverlay.cs):
// - Mode: màn chính hiện gì. Thứ tự ưu tiên: cổng chưa mở → có lỗi biên dịch → Unity đang biên dịch / nhập asset → còn bước cài
//   → AI vừa gọi (8 s) → sẵn sàng.
// - Ba bước của lần đầu mở, tính từ việc thật:
//   1. Cài công cụ: có công cụ (repo / %LOCALAPPDATA%, đúng bản gói mang), Node và .NET không báo thiếu.
//   2. Kết nối AI: Claude Code / Codex đã cấu hình, hoặc AI đã từng gọi vào project này, hoặc người dùng bấm "đã tự cấu hình".
//   3. Bật vá nóng: HotPatch đã từng chạy cho project này (nó tự tắt khi rảnh 30 phút; không hỏi lại), hoặc không áp dụng
//      (game dùng Hot Reload của Singularity, Editor không hỗ trợ).
//   "Đã từng" lưu trong EditorPrefs theo đường dẫn project.
// Get() tính lại tối đa 4 lần / giây; kiểm tiến trình HotPatch và file cấu hình Codex thưa hơn.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using UnityEditor;
using UnityEditor.Compilation;
using UnityEngine;

namespace UnityLab
{
    internal static class LabState
    {
        public enum Mode { Off, Paused, Error, Busy, Setup, Working, Ready }

        // màu chấm theo Mode (tab, nút Scene view, logo)
        public static readonly Color[] ModeColors =
        {
            new Color(0.47f, 0.47f, 0.47f), // Off
            new Color(0.95f, 0.62f, 0.18f), // Paused: hổ phách
            new Color(0.98f, 0.45f, 0.25f), // Error: cam
            new Color(0.38f, 0.65f, 0.98f), // Busy: xanh dương
            new Color(0.94f, 0.71f, 0.24f), // Setup: vàng
            new Color(0.38f, 0.65f, 0.98f), // Working: xanh dương
            new Color(0.44f, 0.89f, 0.40f), // Ready: xanh lá
        };

        public class Snapshot
        {
            public Mode mode;
            public bool listening, paused;
            public int port, pending;
            // bước 1
            public bool step1;
            public string toolsKind, toolsRoot, toolsHave, toolsPkg;
            // bước 2
            public bool step2, claudeOk, codexOk, antigravityOk, cursorOk, agentDocs, aiSeen;
            // bước 3
            public bool step3, daemonUp, hotSupported, sgHotReload, isReleaseOpt, hotOnSave;
            public int daemonPid;
            public string hotWhy;
            public int Remaining => (step1 ? 0 : 1) + (step2 ? 0 : 1) + (step3 ? 0 : 1);
            public int CurrentStep => !step1 ? 1 : !step2 ? 2 : !step3 ? 3 : 4;
            // AI
            public DateTime? lastContact;
            public string lastCommand;
            public ActivityEntry lastCompile; // mục compile gần nhất (của AI hoặc Unity tự biên dịch)
        }

        static Snapshot cached;
        static double nextAt, nextSlow;
        static bool daemonUp, sgHotReload;
        static int daemonPid;
        static string codexState, antigravityState, cursorState;
        static bool agentDocs;

        public static Snapshot Get(bool force = false)
        {
            double now = EditorApplication.timeSinceStartup;
            if (!force && cached != null && now < nextAt) return cached;
            nextAt = now + 0.25;
            if (force || now >= nextSlow)
            {
                SlowChecks();
                nextSlow = now + (cached != null && cached.mode == Mode.Ready ? 5.0 : 2.0);
            }

            var s = new Snapshot
            {
                listening = BridgeServer.Listening,
                paused = BridgeServer.IsPaused,
                port = BridgeServer.Port,
                pending = BridgeServer.Pending,
                daemonUp = daemonUp,
                daemonPid = daemonPid,
                lastContact = Activity.LastContact,
                lastCommand = Activity.LastCommand,
                sgHotReload = sgHotReload,
            };
            s.hotSupported = HotPatch.IsSupported(out s.hotWhy);
            s.isReleaseOpt = CompilationPipeline.codeOptimization == CodeOptimization.Release;
            s.hotOnSave = HotOnSave.Enabled;

            s.toolsKind = LabSetup.Tools(out s.toolsRoot, out s.toolsHave);
            s.toolsPkg = LabSetup.PackageToolsVersion;
            bool toolsPresent = s.toolsKind == "repo" || s.toolsKind == "user" && (s.toolsPkg == null || (!string.IsNullOrEmpty(s.toolsHave) && LabSetup.CompareSemver(s.toolsHave, s.toolsPkg) >= 0));
            s.step1 = toolsPresent && LabSetup.Node.ok != false && LabSetup.Dotnet.ok != false;

            if (!string.IsNullOrEmpty(s.lastCommand) && !Pref("AiSeen")) SetPref("AiSeen");
            s.aiSeen = Pref("AiSeen");
            s.claudeOk = LabSetup.Claude.ok == true;
            s.codexOk = codexState == "ok";
            s.antigravityOk = antigravityState == "ok";
            s.cursorOk = cursorState == "ok";
            // AGENTS.md / CLAUDE.md được tự sinh sau khi cài gói — không dùng để bỏ qua bước 2 (Auto-connect AI MCP),
            // để người dùng lần đầu vẫn thấy nút nối MCP 1 chạm (hoặc bấm Bỏ qua / Xong nếu dùng AI khác).
            s.agentDocs = agentDocs;
            s.step2 = s.claudeOk || s.codexOk || s.antigravityOk || s.cursorOk || s.aiSeen || Pref("AiManual");

            if (daemonUp && !Pref("HotSeen")) SetPref("HotSeen");
            s.step3 = daemonUp || Pref("HotSeen") || s.sgHotReload || !s.hotSupported;

            s.lastCompile = LastCompile();
            bool compileFailed = EditorUtility.scriptCompilationFailed || s.lastCompile != null && s.lastCompile.level == ActivityLevel.Error;
            double age = s.lastContact.HasValue ? (DateTime.UtcNow - s.lastContact.Value).TotalSeconds : double.MaxValue;
            s.mode = !s.listening ? Mode.Off
                : s.paused ? Mode.Paused
                : compileFailed ? Mode.Error
                : CompileWatch.Compiling || EditorApplication.isUpdating ? Mode.Busy
                : s.Remaining > 0 ? Mode.Setup
                : s.pending > 0 || age < 8 ? Mode.Working
                : Mode.Ready;
            cached = s;
            return s;
        }

        public static void Invalidate() => nextAt = nextSlow = 0;

        // mục compile gần nhất trong nhật ký: kết quả compile của AI (client gửi qua /note) hoặc Unity tự biên dịch
        static ActivityEntry LastCompile()
        {
            var items = Activity.Items;
            for (int i = items.Count - 1; i >= 0; i--)
                if (IsCompile(items[i])) return items[i];
            return null;
        }

        public static bool IsCompile(ActivityEntry e)
        {
            if (!string.IsNullOrEmpty(e.kind)) return e.kind == "compile" || e.kind == "hotpatch" || e.kind == "unity-compile";
            string t = e.title ?? "";
            return t.StartsWith("Lỗi biên dịch") || t.StartsWith("Vá nóng") || t.StartsWith("Biên dịch đủ") || t.StartsWith("Compile")
                   || t.StartsWith("Trả ") || t.StartsWith("Unity biên dịch");
        }

        // tiến trình HotPatch (Library/UnityLab/hotpatch.json) và cấu hình Codex: đọc đĩa / hỏi hệ điều hành, làm thưa
        [Serializable] class DaemonInfo { public int port = 0; public int pid = 0; }

        static void SlowChecks()
        {
            daemonUp = false;
            daemonPid = 0;
            sgHotReload = HotPatch.SgHotReload;
            try
            {
                string f = "Library/UnityLab/hotpatch.json";
                if (File.Exists(f))
                {
                    var info = JsonUtility.FromJson<DaemonInfo>(File.ReadAllText(f));
                    if (info != null && info.pid > 0)
                        using (var p = System.Diagnostics.Process.GetProcessById(info.pid))
                        {
                            daemonUp = !p.HasExited;
                            daemonPid = info.pid;
                        }
                }
            }
            catch { daemonUp = false; } // tiến trình đã tắt: GetProcessById ném lỗi
            string root = null;
            try { LabSetup.Tools(out root, out _); } catch (Exception ex) { LabDebug.Swallow("LabState.Tools", ex); }
            string mcp = root != null ? LabSetup.McpScript(root) : null;
            try { codexState = mcp != null ? LabSetup.CodexState(mcp, out _) : null; } catch { codexState = null; }
            try { antigravityState = mcp != null ? LabSetup.AntigravityState(mcp, out _) : null; } catch { antigravityState = null; }
            try { cursorState = mcp != null ? LabSetup.CursorState(mcp, out _) : null; } catch { cursorState = null; }
            agentDocs = File.Exists(Path.Combine(LabSetup.ProjectPath, "Library", "UnityLab", "agent-docs.json")) && LabSetup.AgentDocsOn;
        }

        // ---------- "đã từng" theo project (EditorPrefs) ----------

        static string Key(string name) => "UnityLab." + name + ":" + LabSetup.ProjectPath;
        public static bool Pref(string name) => EditorPrefs.GetBool(Key(name), false);
        public static void SetPref(string name, bool on = true)
        {
            if (on) EditorPrefs.SetBool(Key(name), true);
            else EditorPrefs.DeleteKey(Key(name));
            Invalidate();
        }

        // ---------- lỗi biên dịch để hiện ----------

        // file(dòng) hoặc file(dòng,cột): "Assembly-CSharp: Assets/A.cs(12,5): error ...", "C:/x/A.cs(3)". Ổ đĩa chỉ nhận khi đứng riêng
        // và có / hoặc \ theo sau ("CSharp: Assets" không phải ổ p:)
        public static readonly Regex FileRef = new Regex(@"(?<file>(?:(?<![A-Za-z])[A-Za-z]:[\\/])?[^:()\n]*?\.cs)\((?<line>\d+)(?:,\d+)?\)", RegexOptions.Compiled);
        static readonly Regex Code = new Regex(@"error (?<code>CS\d+):\s*(?<msg>.*)$", RegexOptions.Compiled);
        static readonly Regex Quoted = new Regex(@"'(?<q>[^']+)'", RegexOptions.Compiled);

        public class CompileError
        {
            public string raw, file, fileName, friendly, code, source;
            public int line;
        }

        // lỗi của Unity (đang có lỗi biên dịch) hoặc lỗi kiểm nhanh trong mục compile gần nhất của AI
        public static List<CompileError> Errors(Snapshot s)
        {
            IEnumerable<string> lines = EditorUtility.scriptCompilationFailed && CompileWatch.Errors.Count > 0 ? CompileWatch.Errors
                : s.lastCompile != null && s.lastCompile.level == ActivityLevel.Error && !string.IsNullOrEmpty(s.lastCompile.detail) ? s.lastCompile.detail.Split('\n')
                : Enumerable.Empty<string>();
            var list = new List<CompileError>();
            var seen = new HashSet<string>();
            foreach (var l in lines)
            {
                var m = FileRef.Match(l);
                if (!m.Success) continue;
                var e = new CompileError { raw = l.Trim(), file = m.Groups["file"].Value.Trim(), line = int.Parse(m.Groups["line"].Value) };
                if (!seen.Add(e.file + ":" + e.line + ":" + l.Substring(m.Index + m.Length))) continue;
                e.fileName = Path.GetFileName(e.file.Replace('\\', '/'));
                var c = Code.Match(l);
                e.code = c.Success ? c.Groups["code"].Value : null;
                string msg = c.Success ? c.Groups["msg"].Value.Trim() : l.Substring(m.Index + m.Length).Trim(' ', ':');
                e.friendly = Friendly(e.code, msg);
                e.source = SourceLine(e.file, e.line);
                list.Add(e);
            }
            return list;
        }

        // lời dễ hiểu cho các lỗi hay gặp; còn lại giữ nguyên thông báo của trình biên dịch
        static string Friendly(string code, string msg)
        {
            var q = Quoted.Matches(msg).Cast<Match>().Select(x => x.Groups["q"].Value).ToList();
            string Q(int i) => i < q.Count ? q[i] : "?";
            string L(string en, string vi) => Lang.L(en, vi);
            switch (code)
            {
                case "CS1002": return L("Missing ; at the end of a statement", "Thiếu dấu ; cuối câu lệnh");
                case "CS1513": return L("Missing }", "Thiếu dấu }");
                case "CS1026": return L("Missing )", "Thiếu dấu )");
                case "CS1003": return L("Syntax error: missing ", "Sai cú pháp: thiếu ") + Q(0);
                case "CS0103": return L("Name not found: ", "Không có tên ") + Q(0);
                case "CS0246": return L("Type not found: ", "Không tìm thấy kiểu ") + Q(0);
                case "CS1061": case "CS0117": return L(Q(0) + " has no " + Q(1), Q(0) + " không có " + Q(1));
                case "CS0029": case "CS0266": return L("Wrong type: cannot convert " + Q(0) + " to " + Q(1), "Sai kiểu: không đổi " + Q(0) + " sang " + Q(1) + " được");
                case "CS1501": return L("Wrong number of arguments to " + Q(0), "Gọi " + Q(0) + " sai số tham số");
                case "CS0165": return L("Variable " + Q(0) + " used before it is assigned", "Dùng biến " + Q(0) + " trước khi gán");
                case "CS0161": return L("Not every code path returns a value", "Không phải nhánh nào cũng trả về giá trị");
                default: return string.IsNullOrEmpty(msg) ? L("Compile error", "Lỗi biên dịch") : msg;
            }
        }

        // dòng code ở chỗ lỗi (đọc file, bỏ qua nếu không đọc được)
        static string SourceLine(string file, int line)
        {
            try
            {
                string full = Path.IsPathRooted(file) ? file : Path.GetFullPath(file);
                if (!File.Exists(full) || new FileInfo(full).Length > 2_000_000 || line < 1) return null;
                return File.ReadLines(full).Skip(line - 1).FirstOrDefault()?.Trim();
            }
            catch { return null; }
        }
    }
}
