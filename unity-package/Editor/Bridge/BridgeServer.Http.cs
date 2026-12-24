// BridgeServer.Http.cs — HTTP request dispatch, bounded body read, idempotency registry, and batch execution.
using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using UnityEditor;
using UnityEngine;

namespace UnityLab
{
    internal static partial class BridgeServer
    {
        const int MaxHttpBodyBytes = 32 * 1024 * 1024;

        sealed class HttpBodyTooLargeException : Exception
        {
            public HttpBodyTooLargeException() : base("request body exceeds 32 MiB limit") { }
        }

        static void OnContext(IAsyncResult ar)
        {
            var l = (HttpListener)ar.AsyncState;
            HttpListenerContext ctx;
            try { ctx = l.EndGetContext(ar); }
            catch (Exception ex) { LabDebug.Swallow("BridgeServer.EndGetContext", ex); return; } // listener đã đóng (domain reload / thoát Editor)

            try { l.BeginGetContext(OnContext, l); }
            catch (Exception ex) { LabDebug.Swallow("BridgeServer.BeginGetContext", ex); }
            Handle(ctx);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        static void HandleTestPause(HttpListenerContext ctx, string input, ref int code, out string body)
        {
            var d = string.IsNullOrWhiteSpace(input) ? null : PsAssistant.UI.Editor.Json.Parse(input) as Dictionary<string, object>;
            bool want = BoolArg(d, "paused", false);
            bool ok = RunOnMainThread(() =>
            {
                SetPaused(want);
                return "{\"ok\":true,\"paused\":" + (isPaused ? "true" : "false") + "}";
            }, null, CommandTimeout, out body, out bool failed);
            if (!ok) { code = 504; body = Msg(false, "timed out toggling test pause"); }
            else if (failed) code = 500;
            Reply(ctx, code, body);
        }

        static void Handle(HttpListenerContext ctx)
        {
            int code = 200;
            string body;
            var cts = stopCts;
            try
            {
                if (!AtomicFile.FixedTimeEquals(ctx.Request.Headers["X-Bridge-Token"], token))
                {
                    Reply(ctx, 401, Msg(false, "invalid token"));
                    return;
                }
                if (ctx.Request.Headers["Origin"] != null)
                {
                    // có token mà vẫn từ trình duyệt (trang web lạ đọc được token?): không cho chạy lệnh, nhất là eval
                    Reply(ctx, 403, Msg(false, "rejected request from a browser"));
                    return;
                }
                if (listener == null || cts == null)
                {
                    Reply(ctx, 503, Msg(false, "the Editor is reloading code"));
                    return;
                }
                TouchClientActivity();
                string cmd = ctx.Request.Url.AbsolutePath.Trim('/');
                string input = ReadBody(ctx.Request);
                if (cmd == "__test_pause" && isBatchMode)
                {
                    HandleTestPause(ctx, input, ref code, out body);
                    return;
                }
                if (cmd == "wait")
                {
                    if (isPaused) { Reply(ctx, 423, PausedReplyJson()); return; }
                    PlayKeepLease.Touch();
                    EnqueueWaiter(ctx, input);
                    return;
                }
                ExecuteRpc(cmd, input, ctx.Request.Headers["X-UnityLab-Request"], cts.Token, out code, out body);
                Reply(ctx, code, body);
            }
            catch (HttpBodyTooLargeException e)
            {
                Reply(ctx, 413, Msg(false, e.Message));
            }
            catch (Exception e)
            {
                Reply(ctx, 500, Msg(false, e.Message));
            }
        }

        // Chia sẻ giữa HTTP và ULB1 op=4/3/5: giữ nguyên 100% kiểm tra Pause, License, idempotency X-UnityLab-Request, Activity và RunOnMainThread.
        static void ExecuteRpc(string cmd, string input, string rid, CancellationToken cancelToken, out int code, out string body)
        {
            code = 200;
            body = null;
            ReqEntry req = null;
            try
            {
                bool allowAlways = cmd == "status" || cmd == "quit";
                if (isPaused && !allowAlways)
                {
                    code = 423;
                    body = PausedReplyJson();
                    return;
                }
                if (cmd != "peek" && cmd != "alive" && cmd != "playlease") PlayKeepLease.Touch();
                if (!string.IsNullOrEmpty(rid) && rid.Length <= 80 && cmd != "peek" && cmd != "alive" && cmd != "wait" && cmd != "status")
                {
                    string h = RequestHash(cmd, input);
                    ReqEntry prev;
                    lock (Requests)
                    {
                        if (!Requests.TryGetValue(rid, out prev))
                        {
                            Requests[rid] = req = new ReqEntry { Id = rid, Hash = h, At = DateTime.UtcNow.Ticks };
                            PruneRequestsLocked();
                        }
                    }
                    if (prev != null)
                    {
                        if (prev.Hash != h) { code = 409; body = Msg(false, "request id " + rid + " was already used for a different command"); return; }
                        bool waited;
                        try { waited = prev.Ev.Wait(Commands.NeedsIdle(cmd) || cmd == "cmd" ? HeavyTimeout : CommandTimeout, cancelToken); }
                        catch (OperationCanceledException) { code = 503; body = Msg(false, "the Editor is reloading code"); return; }
                        if (!waited)
                        {
                            code = 504;
                            body = Msg(false, "timed out: this same request is still running in the Editor (it runs only once)");
                            return;
                        }
                        code = prev.Code;
                        body = prev.Body;
                        return;
                    }
                }
                bool done;
                bool failed = false;
                if (cmd == "cmd")
                {
                    // lệnh của pipeline PSD, cùng dạng với inbox của Bridge.cs: { "cmd": "import", "folder": ..., "shot": ... }
                    var parsed = PsAssistant.UI.Editor.Json.Parse(input) as Dictionary<string, object>
                        ?? throw new Exception("body must be a JSON object with a cmd field");
                    string name = PsAssistant.UI.Editor.Json.S(parsed, "cmd");
                    if (string.IsNullOrEmpty(name)) throw new Exception("body must include a cmd field");
                    done = RunOnMainThread(() =>
                    {
                        currentCommand = "cmd:" + name;
                        try
                        {
                            Activity.Contact(name);
                            if (name == "play") PlayBackground.Mark(PsAssistant.UI.Editor.Json.S(parsed, "background", "true") != "False");
                            var sw = System.Diagnostics.Stopwatch.StartNew();
                            object res;
                            try { res = PsAssistant.UI.Editor.Bridge.Handle(parsed); }
                            catch (Exception e)
                            {
                                Activity.FromPipeline(name, parsed, new Dictionary<string, object> { ["ok"] = false, ["error"] = e.Message }, sw.ElapsedMilliseconds);
                                throw;
                            }
                            Activity.FromPipeline(name, parsed, res, sw.ElapsedMilliseconds);
                            return PsAssistant.UI.Editor.Json.Write(res);
                        }
                        finally { currentCommand = null; }
                    }, name, HeavyTimeout, out body, out failed, req, cancelToken);
                }
                else if (Commands.Has(cmd))
                {
                    // lệnh chung cho AI: body là JSON object (có thể bỏ trống)
                    var parsed = (string.IsNullOrWhiteSpace(input) ? new Dictionary<string, object>() : PsAssistant.UI.Editor.Json.Parse(input) as Dictionary<string, object>)
                        ?? throw new Exception("body must be a JSON object");
                    bool idle = Commands.NeedsIdle(cmd);
                    done = RunOnMainThread(() =>
                    {
                        currentCommand = cmd;
                        try
                        {
                            Activity.Contact(cmd);
                            var sw = System.Diagnostics.Stopwatch.StartNew();
                            var res = Commands.Run(cmd, parsed);
                            try { Activity.FromCommand(cmd, parsed, res, sw.ElapsedMilliseconds); }
                            catch (Exception aex) { LabDebug.Swallow("BridgeServer.ActivityFromCommand", aex); } // nhật ký không được làm hỏng lệnh
                            return PsAssistant.UI.Editor.Json.Write(res);
                        }
                        finally { currentCommand = null; }
                    }, idle ? cmd : null, idle ? HeavyTimeout : CommandTimeout, out body, out failed, req, cancelToken);
                }
                else if (cmd == "batch")
                {
                    var parsed = PsAssistant.UI.Editor.Json.Parse(input) as Dictionary<string, object>
                        ?? throw new Exception("batch body must be a JSON object with an ops array");
                    var ops = PsAssistant.UI.Editor.Json.Arr(parsed, "ops");
                    if (ops == null) throw new Exception("batch body must include an ops array");
                    bool cont = BoolArg(parsed, "continueOnError", false);
                    string heavyName = null;
                    var parsedOps = new List<(string opCmd, Dictionary<string, object> opBody, string rawBody)>(ops.Count);
                    foreach (var item in ops)
                    {
                        var od = item as Dictionary<string, object> ?? throw new Exception("each batch op must be a JSON object");
                        string opCmd = (PsAssistant.UI.Editor.Json.S(od, "cmd") ?? "").Trim('/');
                        if (string.IsNullOrEmpty(opCmd) || opCmd == "batch" || opCmd == "wait")
                            throw new Exception("unsupported batch op: " + opCmd);
                        var ob = od.TryGetValue("body", out var bv) && bv is Dictionary<string, object> bd ? bd : new Dictionary<string, object>();
                        string candidateHeavy = null;
                        if (opCmd == "cmd") candidateHeavy = PsAssistant.UI.Editor.Json.S(ob, "cmd", "cmd");
                        else if (Commands.Has(opCmd) && Commands.NeedsIdle(opCmd)) candidateHeavy = opCmd;
                        if (candidateHeavy != null)
                        {
                            // Chọn tên nặng khắt khe nhất trong toàn bộ batch: ưu tiên lệnh không chạy được lúc Play, rồi lệnh mutating, sau đó mới lệnh đọc
                            int Rank(string name)
                            {
                                if (name == null) return 0;
                                bool playOk = PsAssistant.UI.Editor.Play.WhilePlaying(name) || Commands.WhilePlaying(name) || name == "menu";
                                if (!playOk) return 3;
                                if (IsMutatingHeavy(name)) return 2;
                                return 1;
                            }
                            if (Rank(candidateHeavy) > Rank(heavyName)) heavyName = candidateHeavy;
                        }
                        parsedOps.Add((opCmd, ob, bv is string bs ? bs : null));
                    }
                    done = RunOnMainThread(() =>
                    {
                        currentCommand = "batch";
                        var bsw = System.Diagnostics.Stopwatch.StartNew();
                        var rawResults = new List<string>(parsedOps.Count);
                        bool allOk = true;
                        try
                        {
                            Activity.Contact("batch");
                            foreach (var op in parsedOps)
                            {
                                currentCommand = "batch:" + op.opCmd;
                                Dictionary<string, object> opRes = null;
                                string rawJson = null;
                                var osw = System.Diagnostics.Stopwatch.StartNew();
                                try
                                {
                                    if (op.opCmd == "cmd")
                                    {
                                        string pname = PsAssistant.UI.Editor.Json.S(op.opBody, "cmd");
                                        if (pname == "play") PlayBackground.Mark(PsAssistant.UI.Editor.Json.S(op.opBody, "background", "true") != "False");
                                        var raw = PsAssistant.UI.Editor.Bridge.Handle(op.opBody);
                                        Activity.FromPipeline(pname, op.opBody, raw, osw.ElapsedMilliseconds);
                                        opRes = raw as Dictionary<string, object> ?? new Dictionary<string, object> { ["ok"] = true, ["value"] = raw };
                                    }
                                    else if (Commands.Has(op.opCmd))
                                    {
                                        opRes = Commands.Run(op.opCmd, op.opBody);
                                        try { Activity.FromCommand(op.opCmd, op.opBody, opRes, osw.ElapsedMilliseconds); }
                                        catch (Exception aex) { LabDebug.Swallow("BridgeServer.BatchActivity", aex); }
                                    }
                                    else
                                    {
                                        // Avoid double-serialization (ToJson -> Json.Parse -> Json.Write): embed raw JSON directly
                                        rawJson = Dispatch(op.opCmd, op.rawBody ?? PsAssistant.UI.Editor.Json.Write(op.opBody));
                                    }
                                }
                                catch (Exception ex)
                                {
                                    opRes = new Dictionary<string, object> { ["ok"] = false, ["error"] = ex.Message };
                                }
                                if (rawJson != null)
                                {
                                    rawResults.Add(rawJson);
                                    bool rawFailed = false;
                                    try
                                    {
                                        var parsedRaw = PsAssistant.UI.Editor.Json.Parse(rawJson) as Dictionary<string, object>;
                                        if (parsedRaw != null && parsedRaw.TryGetValue("ok", out var okVal) && okVal is bool okBool && !okBool)
                                            rawFailed = true;
                                    }
                                    catch (Exception pex)
                                    {
                                        LabDebug.Swallow("BridgeServer.BatchRawJsonParse", pex);
                                        rawFailed = true;
                                    }
                                    if (rawFailed)
                                    {
                                        allOk = false;
                                        if (!cont) break;
                                    }
                                }
                                else
                                {
                                    rawResults.Add(PsAssistant.UI.Editor.Json.Write(opRes));
                                    bool opOk = !opRes.TryGetValue("ok", out var okv) || !(okv is bool ob && !ob);
                                    if (!opOk)
                                    {
                                        allOk = false;
                                        if (!cont) break;
                                    }
                                    if (!cont && opRes.TryGetValue("stale", out var stv) && stv is bool stb && stb) break;
                                }
                            }
                            InvalidateStatusCache();
                            var sb = new StringBuilder(256 + rawResults.Count * 128);
                            sb.Append("{\"ok\":").Append(allOk ? "true" : "false").Append(",\"results\":[");
                            for (int ri = 0; ri < rawResults.Count; ri++)
                            {
                                if (ri > 0) sb.Append(',');
                                sb.Append(rawResults[ri]);
                            }
                            sb.Append("],\"ms\":").Append(bsw.ElapsedMilliseconds).Append('}');
                            return sb.ToString();
                        }
                        finally { currentCommand = null; }
                    }, heavyName, heavyName != null ? HeavyTimeout : CommandTimeout, out body, out failed, req, cancelToken);
                }
                else if (cmd == "peek" || cmd == "alive")
                {
                    done = true;
                    body = BuildPeekJson();
                }
                else if (cmd == "status" && FreshStatus(out var snap)) { done = true; body = snap; }
                else done = RunOnMainThread(() =>
                {
                    currentCommand = cmd;
                    try { Activity.Contact(cmd); return Dispatch(cmd, input); }
                    finally { currentCommand = null; }
                }, null, CommandTimeout, out body, out failed, req, cancelToken);
                if (!done)
                {
                    code = failed ? 503 : 504;
                    body = failed ? Msg(false, "the Editor is reloading code") : Msg(false, "timed out: the Editor is busy (import, compile, Play mode or a dialog)");
                }
                else if (failed)
                {
                    code = 500;
                }
            }
            catch (Exception e)
            {
                code = 500;
                body = Msg(false, e.Message);
            }
            if (req != null && code != 504 && code != 503) CompleteRequest(req, code, body);
        }

        // ---------- B4: mỗi lệnh chạy đúng một lần ----------
        // Client gửi X-UnityLab-Request (mã ngẫu nhiên mỗi lệnh) cho mọi lệnh không phải dò trạng thái. Gửi lại cùng mã (kết nối giữ sẵn bị đóng,
        // client thử lại) thì KHÔNG chạy lại: chờ lần đầu xong và trả đúng kết quả đó; cùng mã mà khác nội dung thì 409. Sổ nằm trong bộ nhớ, ghi ra
        // Library/UnityLab/requests.json lúc gỡ domain và đọc lại lúc nạp, nên một lệnh đã xong ngay trước khi nạp lại domain (trả lời bị mất theo
        // cổng cũ) vẫn không chạy lần hai. Lệnh chưa kịp chạy khi gỡ domain thì không có trong sổ: gửi lại sẽ chạy (đúng một lần).
        sealed class ReqEntry
        {
            public string Id, Hash; public int Code; public string Body; public bool LargeBody; public volatile bool Done; public long At;
            public readonly ManualResetEventSlim Ev = new ManualResetEventSlim(false);
        }
        static readonly Dictionary<string, ReqEntry> Requests = new Dictionary<string, ReqEntry>();
        const int MaxRequests = 300;
        const int MaxStoredBody = 256 * 1024;
        static string RequestsFile => Path.Combine(InfoDir, "requests.json");

        static string RequestHash(string cmd, string input)
        {
            using (var sha = SHA1.Create())
                return Convert.ToBase64String(sha.ComputeHash(Encoding.UTF8.GetBytes(cmd + "\n" + (input ?? ""))));
        }

        static void CompleteRequest(ReqEntry e, int code, string body)
        {
            if (e == null) return;
            bool large = body != null && body.Length > MaxStoredBody;
            lock (e)
            {
                if (e.Done) return;
                e.Code = code;
                e.Body = body;
                e.LargeBody = large;
                e.Done = true;
                e.Ev.Set();
            }
            if (large)
            {
                lock (Requests) PruneLargeRequestsLocked();
            }
        }

        static void PruneLargeRequestsLocked()
        {
            long cutoff = DateTime.UtcNow.AddSeconds(-15).Ticks;
            var largeDone = new List<KeyValuePair<string, ReqEntry>>();
            foreach (var kv in Requests)
                if (kv.Value.Done && kv.Value.LargeBody) largeDone.Add(kv);
            if (largeDone.Count <= 2)
            {
                for (int i = 0; i < largeDone.Count; i++)
                    if (largeDone[i].Value.At < cutoff) Requests.Remove(largeDone[i].Key);
                return;
            }
            largeDone.Sort((a, b) => a.Value.At.CompareTo(b.Value.At));
            int keep = 0;
            for (int i = largeDone.Count - 1; i >= 0; i--)
            {
                if (keep < 2 && largeDone[i].Value.At >= cutoff) { keep++; continue; }
                Requests.Remove(largeDone[i].Key);
            }
        }

        // lệnh đã bỏ chờ trước khi chạy: bỏ mã khỏi sổ (lần gửi lại cùng mã được chạy, đúng một lần) và trả ngay cho bản gửi trùng đang chờ
        static void DropRequest(ReqEntry e, int dropCode = 504, string message = null)
        {
            if (e == null || e.Id == null) return;
            lock (Requests)
                if (Requests.TryGetValue(e.Id, out var cur) && ReferenceEquals(cur, e)) Requests.Remove(e.Id);
            CompleteRequest(e, dropCode, Msg(false, message ?? "timed out before the command started: it did not run, send it again"));
        }

        // Mục chưa xong quá lâu (lệnh nhẹ còn kẹt sau hộp thoại, mục mồ côi): bỏ để sổ không phình. Lệnh nặng tối đa HeavyTimeout + chạy.
        static readonly TimeSpan PendingMaxAge = TimeSpan.FromMinutes(30);

        static void PruneRequestsLocked()
        {
            PruneLargeRequestsLocked();
            long now = DateTime.UtcNow.Ticks;
            List<string> stale = null;
            foreach (var kv in Requests)
                if (!kv.Value.Done && now - kv.Value.At > PendingMaxAge.Ticks) (stale ?? (stale = new List<string>())).Add(kv.Key);
            if (stale != null) foreach (var k in stale) Requests.Remove(k);
            if (Requests.Count <= MaxRequests) return;
            long cutoff = DateTime.UtcNow.AddHours(-24).Ticks;
            var drop = new List<string>();
            foreach (var kv in Requests) if (kv.Value.Done && kv.Value.At < cutoff) drop.Add(kv.Key);
            foreach (var k in drop) Requests.Remove(k);
            if (Requests.Count <= MaxRequests) return;
            var done = new List<KeyValuePair<string, ReqEntry>>();
            foreach (var kv in Requests) if (kv.Value.Done) done.Add(kv);
            done.Sort((a, b) => a.Value.At.CompareTo(b.Value.At));
            for (int i = 0; i < done.Count && Requests.Count > MaxRequests; i++) Requests.Remove(done[i].Key);
        }

        static void SaveRequests()
        {
            try
            {
                var list = new List<object>();
                lock (Requests)
                    foreach (var kv in Requests)
                    {
                        if (!kv.Value.Done || kv.Value.Body == null || kv.Value.Body.Length > MaxStoredBody) continue;
                        list.Add(new Dictionary<string, object> { ["id"] = kv.Key, ["hash"] = kv.Value.Hash, ["code"] = kv.Value.Code, ["body"] = kv.Value.Body, ["at"] = kv.Value.At.ToString() });
                    }
                if (list.Count == 0) { if (File.Exists(RequestsFile)) File.Delete(RequestsFile); }
                else AtomicFile.WriteAllText(RequestsFile, PsAssistant.UI.Editor.Json.Write(list));
            }
            catch (Exception ex) { LabDebug.Swallow("BridgeServer.SaveRequests", ex); }
        }

        static void LoadRequests()
        {
            try
            {
                if (!File.Exists(RequestsFile)) return;
                var list = PsAssistant.UI.Editor.Json.Parse(File.ReadAllText(RequestsFile)) as List<object>;
                long cutoff = DateTime.UtcNow.AddHours(-24).Ticks;
                if (list != null)
                    lock (Requests)
                        foreach (var o in list)
                        {
                            if (!(o is Dictionary<string, object> d)) continue;
                            string id = PsAssistant.UI.Editor.Json.S(d, "id");
                            long.TryParse(PsAssistant.UI.Editor.Json.S(d, "at"), out long at);
                            if (string.IsNullOrEmpty(id) || at < cutoff) continue;
                            var e = new ReqEntry { Id = id, Hash = PsAssistant.UI.Editor.Json.S(d, "hash"), At = at };
                            int.TryParse(PsAssistant.UI.Editor.Json.S(d, "code"), out int code);
                            CompleteRequest(e, code == 0 ? 200 : code, PsAssistant.UI.Editor.Json.S(d, "body"));
                            Requests[id] = e;
                        }
                File.Delete(RequestsFile);
            }
            catch (Exception ex) { LabDebug.Swallow("BridgeServer.LoadRequests", ex); }
        }

        static string Dispatch(string cmd, string input)
        {
            switch (cmd)
            {
                case "status":
                {
                    // lúc domain đang gỡ có thể ra "{}": báo lỗi để phía gọi coi như chưa trả lời, đừng hiểu nhầm là đã nạp lại xong
                    var json = JsonUtility.ToJson(BuildStatus());
                    if (json.IndexOf("codeVersion", StringComparison.Ordinal) < 0) throw new Exception("status not ready (the Editor is reloading code)");
                    return json;
                }

                case "refresh":
                    // Nhận file đổi trên đĩa mà không cần focus cửa sổ Editor (manifest.json đổi: resolve gói trước).
                    bool resolved = CompileWatch.ResolveIfManifestChanged();
                    AssetDatabase.Refresh();
                    return Msg(true, resolved ? "refreshed; Packages/manifest.json changed: resolving packages (Unity imports them and recompiles)" : "refreshed");

                case "adopt":
                {
                    // Gán đường dẫn project logic (junction trỏ vào spare mở sẵn) và tên sản phẩm ngay trong phiên Editor đang chạy
                    var parsed = string.IsNullOrWhiteSpace(input) ? null : PsAssistant.UI.Editor.Json.Parse(input) as Dictionary<string, object>;
                    string pp = parsed != null ? PsAssistant.UI.Editor.Json.S(parsed, "projectPath", "") : "";
                    string pn = parsed != null ? PsAssistant.UI.Editor.Json.S(parsed, "productName", "") : "";
                    if (!string.IsNullOrEmpty(pp))
                    {
                        AtomicFile.WriteAllText(Path.Combine(InfoDir, "project-path.txt"), pp.Replace('\\', '/').TrimEnd('/'));
                        RefreshProjectPathOverride();
                    }
                    if (!string.IsNullOrEmpty(pn) && PlayerSettings.productName != pn)
                    {
                        PlayerSettings.productName = pn;
                        AssetDatabase.SaveAssets();
                    }
                    InvalidateStatusCache();
                    return JsonUtility.ToJson(BuildStatus());
                }

                case "quit":
                    if (!Application.isBatchMode)
                        return Msg(false, "quit only works for an Editor running in batchmode");
                    PlayKeepLease.Clear();
                    ScheduleBatchExit();
                    return Msg(true, "quitting");

                case "playlease":
                {
                    var parsed = string.IsNullOrWhiteSpace(input) ? null : PsAssistant.UI.Editor.Json.Parse(input) as Dictionary<string, object>;
                    int ttlMs = IntArg(parsed, "ttlMs", 0);
                    var res = PlayKeepLease.Arm(ttlMs);
                    InvalidateStatusCache();
                    return PsAssistant.UI.Editor.Json.Write(res);
                }

                default:
                    return Msg(false, $"unknown command '{cmd}'");
            }
        }

        [Serializable]
        class Message { public bool ok; public string message; }

        static string Msg(bool ok, string message) => JsonUtility.ToJson(new Message { ok = ok, message = message });

        static string ReadBody(HttpListenerRequest req)
        {
            if (!req.HasEntityBody) return "";
            if (req.ContentLength64 > MaxHttpBodyBytes)
                throw new HttpBodyTooLargeException();
            // RFC 8259: JSON luôn là UTF-8; Mono trả Encoding.Default (ANSI) khi Content-Type bỏ qua "; charset=utf-8", làm hỏng tiếng Việt / Unicode
            int initCap = req.ContentLength64 > 0 && req.ContentLength64 <= 256 * 1024 ? (int)req.ContentLength64 : 4096;
            using (var ms = new MemoryStream(initCap))
            {
                var buf = new byte[8192];
                long total = 0;
                int n;
                while ((n = req.InputStream.Read(buf, 0, buf.Length)) > 0)
                {
                    total += n;
                    if (total > MaxHttpBodyBytes)
                        throw new HttpBodyTooLargeException();
                    ms.Write(buf, 0, n);
                }
                return Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
            }
        }

        static void Reply(HttpListenerContext ctx, int code, string body)
        {
            try
            {
                var bytes = Encoding.UTF8.GetBytes(body ?? "");
                ctx.Response.StatusCode = code;
                ctx.Response.ContentType = "application/json; charset=utf-8";
                ctx.Response.ContentLength64 = bytes.Length;
                ctx.Response.OutputStream.Write(bytes, 0, bytes.Length);
                ctx.Response.OutputStream.Close();
            }
            catch (Exception ex) { LabDebug.Swallow("BridgeServer.Reply", ex); }
        }
    }
}
