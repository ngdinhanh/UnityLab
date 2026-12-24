// Multiplayer Play Mode (gói com.unity.multiplayer.playmode): mỗi người chơi ảo là một tiến trình Unity Editor riêng (clone), mở project
// ở <game>/Library/VP/<id> với cờ --virtual-project-clone -vpId <id>; Assets / Packages / ProjectSettings là liên kết tới project chính.
// Clone nạp cùng bridge này (Assets/UnityLab), nên:
// - Clone KHÔNG ghi gì vào chỗ của Editor chính: bridge.json / phiên vá nóng / nhật ký của clone nằm ở
//   <game>/Library/UnityLab/clones/<id>/ (Library của clone có thể là Library dùng chung của project chính). Token là token của project chính.
// - Clone không tự mở daemon vá nóng, không tự vá khi lưu: mọi bản vá do Editor chính tính.
// - Editor chính áp bản vá (lệnh hotpatch / hotmessages, từ client, daemon hay vá khi lưu) xong thì gửi y nguyên lệnh đó tới mọi clone đang
//   chạy (Forward); kết quả của từng clone đi kèm kết quả lệnh ("clones").
// - Clone nạp lại domain (vào Play theo Editor chính, biên dịch xong) hoặc mở sau khi đã vá: áp lại bản vá đã lưu của Editor chính
//   (<game>/Library/UnityLab/hotpatch), cùng điều kiện stamp của DLL như Editor chính.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading.Tasks;
using UnityEngine;

namespace UnityLab
{
    internal static class Mppm
    {
        static readonly string[] Args = Environment.GetCommandLineArgs();

        // tiến trình này là người chơi ảo của Multiplayer Play Mode
        internal static readonly bool IsClone = Array.IndexOf(Args, "--virtual-project-clone") >= 0 || CloneRoot(ProjectDir()) != null && VpIdArg() != null;

        internal static readonly string VpId = IsClone ? (VpIdArg() ?? Path.GetFileName(ProjectDir())) : null;

        // thư mục project chính (chứa Library/VP/<id>); không phải clone: null
        internal static readonly string MainProject = IsClone ? CloneRoot(ProjectDir()) ?? Path.GetFullPath(Path.Combine(ProjectDir(), "..", "..", "..")) : null;

        static string VpIdArg()
        {
            int i = Array.IndexOf(Args, "-vpId");
            return i >= 0 && i + 1 < Args.Length ? Args[i + 1] : null;
        }

        static string ProjectDir() => Path.GetFullPath(Path.Combine(Application.dataPath, "..")).Replace('\\', '/').TrimEnd('/');

        // ".../<game>/Library/VP/<id>" -> ".../<game>"
        static string CloneRoot(string dir)
        {
            int i = dir.LastIndexOf("/Library/VP/", StringComparison.OrdinalIgnoreCase);
            return i > 0 ? dir.Substring(0, i) : null;
        }

        // thư mục UnityLab của project chính (Editor chính: "Library/UnityLab" tương đối)
        internal static string MainLabDir => IsClone ? Path.Combine(MainProject, "Library", "UnityLab") : "Library/UnityLab";

        // chỗ riêng của clone này (bridge.json, phiên vá nóng, nhật ký)
        internal static string CloneDir => IsClone ? Path.Combine(MainLabDir, "clones", VpId) : null;

        // ---------- Editor chính: gửi lệnh vá tới các clone ----------

        internal class Clone { public string id; public int port; public int pid; }

        // clone đang chạy: <game>/Library/UnityLab/clones/<id>/bridge.json có tiến trình còn sống
        internal static List<Clone> Running()
        {
            var list = new List<Clone>();
            if (IsClone) return list;
            string dir = Path.Combine("Library", "UnityLab", "clones");
            if (!Directory.Exists(dir)) return list;
            foreach (var d in Directory.GetDirectories(dir))
            {
                try
                {
                    string f = Path.Combine(d, "bridge.json");
                    if (!File.Exists(f)) continue;
                    var info = PsAssistant.UI.Editor.Json.Parse(File.ReadAllText(f)) as Dictionary<string, object>;
                    if (info == null) continue;
                    int pid = Convert.ToInt32(info["processId"]), port = Convert.ToInt32(info["port"]);
                    bool alive;
                    try { using (var p = System.Diagnostics.Process.GetProcessById(pid)) alive = !p.HasExited; } catch { alive = false; }
                    if (alive && port > 0) list.Add(new Clone { id = Path.GetFileName(d), port = port, pid = pid });
                }
                catch (Exception ex) { LabDebug.Swallow("Mppm.ReadCloneBridge", ex); /* clone đang ghi file */ }
            }
            return list;
        }

        // cmd: "hotpatch" | "hotmessages"; a: tham số y như Editor chính nhận. -> kết quả từng clone (rỗng: không có clone)
        // Lệnh này chạy trên luồng chính của Editor chính (giữa lệnh hotpatch): chỉ chờ clone tối đa waitMs rồi trả, để một clone đang bận
        // (biên dịch, hộp thoại) không làm Editor chính đứng nhiều giây mỗi lần vá. Yêu cầu vẫn chạy tiếp ở luồng nền (tối đa timeoutMs): clone
        // áp khi rảnh; không kịp thì lần nạp domain sau nó tự áp lại bản vá đã lưu của Editor chính.
        static readonly object reqLock = new object();
        static readonly List<HttpWebRequest> activeReqs = new List<HttpWebRequest>();
        static volatile bool reloadAbort;
        static bool abortHooked;

        static void EnsureAbortHook()
        {
            if (abortHooked) return;
            abortHooked = true;
            UnityEditor.AssemblyReloadEvents.beforeAssemblyReload += AbortActive;
            UnityEditor.EditorApplication.quitting += AbortActive;
        }

        static void AbortActive()
        {
            reloadAbort = true;
            HttpWebRequest[] list;
            lock (reqLock) { list = activeReqs.ToArray(); activeReqs.Clear(); }
            foreach (var r in list) { try { r.Abort(); } catch (Exception ex) { LabDebug.Swallow("Mppm.AbortRequest", ex); } }
        }

        internal static List<object> Forward(string cmd, Dictionary<string, object> a, string token, int timeoutMs = 8000, int waitMs = 1500)
        {
            EnsureAbortHook();
            var clones = Running();
            var results = new List<object>();
            if (clones.Count == 0) return results;
            string body = PsAssistant.UI.Editor.Json.Write(a);
            var tasks = clones.Select(c => Task.Run(() => Post(c, cmd, body, token, timeoutMs))).ToArray();
            try { Task.WaitAll(tasks, waitMs); } catch (Exception ex) { LabDebug.Swallow("Mppm.ForwardWait", ex); }
            for (int i = 0; i < clones.Count; i++)
            {
                var t = tasks[i];
                results.Add(t.IsCompleted && !t.IsFaulted ? t.Result : new Dictionary<string, object>
                {
                    ["clone"] = clones[i].id, ["ok"] = false, ["pending"] = !t.IsCompleted,
                    ["error"] = t.IsFaulted ? "sending to the clone failed: " + t.Exception?.GetBaseException().Message
                        : "no answer within " + (waitMs / 1000.0).ToString("0.#", System.Globalization.CultureInfo.InvariantCulture) +
                          " s; still sent in the background (the clone applies it when idle, or re-applies the saved patches on its next domain reload)",
                });
            }
            return results;
        }

        static Dictionary<string, object> Post(Clone c, string cmd, string body, string token, int timeoutMs)
        {
            var res = new Dictionary<string, object> { ["clone"] = c.id };
            HttpWebRequest req = null;
            try
            {
                req = (HttpWebRequest)WebRequest.Create($"http://127.0.0.1:{c.port}/{cmd}");
                req.Method = "POST";
                req.ContentType = "application/json; charset=utf-8";
                req.Headers["X-Bridge-Token"] = token;
                req.Timeout = timeoutMs;
                req.ReadWriteTimeout = timeoutMs;
                req.Proxy = null;
                req.ServicePoint.Expect100Continue = false; // tránh Mono chờ 350 ms cho 100-Continue khi chuyển tiếp cục bộ
                lock (reqLock)
                {
                    if (reloadAbort) { res["ok"] = false; res["error"] = "Editor reloading"; return res; }
                    activeReqs.Add(req);
                }
                var bytes = Encoding.UTF8.GetBytes(body);
                req.ContentLength = bytes.Length;
                using (var s = req.GetRequestStream()) s.Write(bytes, 0, bytes.Length);
                string text;
                using (var resp = (HttpWebResponse)req.GetResponse())
                using (var r = new StreamReader(resp.GetResponseStream(), Encoding.UTF8)) text = r.ReadToEnd();
                var d = PsAssistant.UI.Editor.Json.Parse(text) as Dictionary<string, object>;
                if (d == null) { res["ok"] = false; res["error"] = "bad answer: " + text.Substring(0, Math.Min(200, text.Length)); return res; }
                res["ok"] = d.TryGetValue("ok", out var ok) && ok is bool b && b;
                foreach (var k in new[] { "error", "stale", "applied", "restored", "ms", "message" })
                    if (d.TryGetValue(k, out var v)) res[k] = v;
                // hàm không áp được trong clone: nêu tên + lỗi
                if (d.TryGetValue("methods", out var mv) && mv is List<object> ms)
                {
                    var bad = ms.OfType<Dictionary<string, object>>().Where(m => !(m.TryGetValue("ok", out var o) && o is bool ob && ob))
                        .Select(m => (m.TryGetValue("name", out var n) ? n : "?") + ": " + (m.TryGetValue("error", out var e) ? e : "failed")).ToList();
                    res["methods"] = ms.Count;
                    if (bad.Count > 0) res["failed"] = bad.Cast<object>().ToList();
                }
            }
            catch (WebException e) when (e.Response is HttpWebResponse hr)
            {
                res["ok"] = false;
                try { using (var r = new StreamReader(hr.GetResponseStream(), Encoding.UTF8)) res["error"] = $"HTTP {(int)hr.StatusCode}: " + r.ReadToEnd(); } catch { res["error"] = e.Message; }
            }
            catch (Exception e) { res["ok"] = false; res["error"] = e.Message; }
            finally { if (req != null) lock (reqLock) activeReqs.Remove(req); }
            return res;
        }
    }
}
