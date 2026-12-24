// BridgeServer.Binary.cs — async ULB1 binary TCP listener, bounded concurrency (SemaphoreSlim), clean 503 reload, and op=2 reqId idempotency.
using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace UnityLab
{
    internal static partial class BridgeServer
    {
        const int MaxBinaryConnections = 16;
        static readonly SemaphoreSlim BinaryConnSem = new SemaphoreSlim(MaxBinaryConnections, MaxBinaryConnections);

        static void StartBinaryListener()
        {
            try
            {
                var tl = new TcpListener(IPAddress.Loopback, 0);
                tl.Start();
                binListener = tl;
                binPort = ((IPEndPoint)tl.LocalEndpoint).Port;
                var cts = stopCts;
                _ = Task.Run(() => AcceptBinaryLoopAsync(tl, cts));
            }
            catch (Exception ex)
            {
                LabDebug.Swallow("BridgeServer.StartBinaryListener", ex);
                binPort = 0;
            }
        }

        static async Task AcceptBinaryLoopAsync(TcpListener tl, CancellationTokenSource cts)
        {
            while (binListener == tl && cts != null && !cts.IsCancellationRequested)
            {
                bool acquired = false;
                try
                {
                    await BinaryConnSem.WaitAsync(cts.Token).ConfigureAwait(false);
                    acquired = true;
                    if (binListener != tl || cts.IsCancellationRequested)
                    {
                        BinaryConnSem.Release();
                        break;
                    }
                    TcpClient client = await tl.AcceptTcpClientAsync().ConfigureAwait(false);
                    _ = HandleBinaryClientAsync(client, cts);
                }
                catch (OperationCanceledException)
                {
                    if (acquired) BinaryConnSem.Release();
                    break;
                }
                catch (Exception ex)
                {
                    if (acquired) BinaryConnSem.Release();
                    LabDebug.Swallow("BridgeServer.AcceptBinaryLoop", ex);
                    break;
                }
            }
        }

        static async Task<bool> ReadExactAsync(Stream s, byte[] buf, int count, CancellationToken tok)
        {
            int off = 0;
            while (off < count)
            {
                int n = await s.ReadAsync(buf, off, count - off, tok).ConfigureAwait(false);
                if (n <= 0) return false;
                off += n;
            }
            return true;
        }

        static async Task<bool> ReadInt32LEAsync(Stream s, byte[] tmp4, CancellationToken tok)
        {
            if (!await ReadExactAsync(s, tmp4, 4, tok).ConfigureAwait(false)) return false;
            return true;
        }

        static int DecodeInt32LE(byte[] b) => b[0] | (b[1] << 8) | (b[2] << 16) | (b[3] << 24);

        static async Task WriteBinaryReplyAsync(Stream s, ushort statusCode, string body)
        {
            var bytes = Encoding.UTF8.GetBytes(body ?? "{}");
            var hdr = new byte[10];
            hdr[0] = (byte)'U'; hdr[1] = (byte)'L'; hdr[2] = (byte)'B'; hdr[3] = (byte)'1';
            hdr[4] = (byte)(statusCode & 0xFF); hdr[5] = (byte)((statusCode >> 8) & 0xFF);
            hdr[6] = (byte)(bytes.Length & 0xFF); hdr[7] = (byte)((bytes.Length >> 8) & 0xFF);
            hdr[8] = (byte)((bytes.Length >> 16) & 0xFF); hdr[9] = (byte)((bytes.Length >> 24) & 0xFF);
            await s.WriteAsync(hdr, 0, hdr.Length).ConfigureAwait(false);
            if (bytes.Length > 0) await s.WriteAsync(bytes, 0, bytes.Length).ConfigureAwait(false);
            await s.FlushAsync().ConfigureAwait(false);
        }

        static string Fnv1aBytesHex(byte[] data)
        {
            if (data == null || data.Length == 0) return "0";
            unchecked
            {
                ulong h = 14695981039346656037UL;
                for (int i = 0; i < data.Length; i++) { h ^= data[i]; h *= 1099511628211UL; }
                return h.ToString("x16");
            }
        }

        static Task<bool> WaitEventAsync(ManualResetEventSlim ev, TimeSpan timeout, CancellationToken tok)
        {
            if (ev.IsSet) return Task.FromResult(true);
            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            RegisteredWaitHandle reg = null;
            CancellationTokenRegistration ctr = default;
            reg = ThreadPool.RegisterWaitForSingleObject(ev.WaitHandle, (_, timedOut) =>
            {
                ctr.Dispose();
                reg?.Unregister(null);
                tcs.TrySetResult(!timedOut);
            }, null, timeout, executeOnlyOnce: true);
            if (tok.CanBeCanceled)
            {
                ctr = tok.Register(() =>
                {
                    reg?.Unregister(null);
                    tcs.TrySetCanceled(tok);
                });
            }
            return tcs.Task;
        }

        static async Task HandleBinaryClientAsync(TcpClient client, CancellationTokenSource cts)
        {
            try
            {
                var sock = client.Client;
                NetworkStream stream;
                try { stream = client.GetStream(); }
                catch (Exception ex)
                {
                    LabDebug.Swallow("BridgeServer.BinaryGetStream", ex);
                    try { client.Close(); } catch (Exception cex) { LabDebug.Swallow("BridgeServer.BinaryClose", cex); }
                    return;
                }
                int inFlight = 0; // 0 = idle between frames (safe to close on reload); 1 = reading/executing frame (send 503 first)
                using (client)
                using (stream)
                using (cts != null ? cts.Token.Register(() =>
                {
                    // Chỉ đóng ngay khi socket đang rảnh chờ frame mới; nếu đang xử lý lệnh, luồng handler sẽ gửi gói 503 rồi tự đóng.
                    if (Volatile.Read(ref inFlight) == 0)
                    {
                        try { sock?.Shutdown(SocketShutdown.Both); } catch (Exception ex) { LabDebug.Swallow("BridgeServer.IdleShutdown", ex); }
                        try { sock?.Close(); } catch (Exception ex) { LabDebug.Swallow("BridgeServer.IdleSockClose", ex); }
                        try { stream.Close(); } catch (Exception ex) { LabDebug.Swallow("BridgeServer.IdleStreamClose", ex); }
                        try { client.Close(); } catch (Exception ex) { LabDebug.Swallow("BridgeServer.IdleClientClose", ex); }
                    }
                }) : default(CancellationTokenRegistration))
                {
                    try
                    {
                        client.NoDelay = true;
                        client.ReceiveTimeout = 30000;
                        client.SendTimeout = 30000;
                        var hdr = new byte[5];
                        var tmp4 = new byte[4];
                        while (cts != null && !cts.IsCancellationRequested)
                        {
                            Volatile.Write(ref inFlight, 0);
                            using (var idleCts = CancellationTokenSource.CreateLinkedTokenSource(cts.Token))
                            {
                                idleCts.CancelAfter(60000);
                                if (!await ReadExactAsync(stream, hdr, 5, idleCts.Token).ConfigureAwait(false)) break;
                            }
                            Volatile.Write(ref inFlight, 1);
                            if (hdr[0] != (byte)'U' || hdr[1] != (byte)'L' || hdr[2] != (byte)'B' || hdr[3] != (byte)'1') break;
                            byte op = hdr[4];
                            byte[] metaBuf, b1, b2;
                            int metaLen;
                            using (var readCts = new CancellationTokenSource(30000))
                            {
                                if (!await ReadInt32LEAsync(stream, tmp4, readCts.Token).ConfigureAwait(false)) break;
                                int tokLen = DecodeInt32LE(tmp4);
                                if (tokLen < 0 || tokLen > 256) break;
                                var tokBuf = tokLen > 0 ? new byte[tokLen] : Array.Empty<byte>();
                                if (tokLen > 0 && !await ReadExactAsync(stream, tokBuf, tokLen, readCts.Token).ConfigureAwait(false)) break;

                                // Xác thực token NGAY trước khi cấp phát / đọc metaBuf, b1, b2 (tránh cấp phát tới 144 MB tiền xác thực)
                                string reqTok = Encoding.UTF8.GetString(tokBuf);
                                if (!AtomicFile.FixedTimeEquals(reqTok, token))
                                {
                                    await WriteBinaryReplyAsync(stream, 401, Msg(false, "invalid token")).ConfigureAwait(false);
                                    try { sock.Shutdown(SocketShutdown.Send); }
                                    catch (Exception ex) { LabDebug.Swallow("BridgeServer.AuthShutdown", ex); }
                                    try
                                    {
                                        client.ReceiveTimeout = 100;
                                        var drain = new byte[4096];
                                        int drained = 0;
                                        while (drained < 256 * 1024 && sock.Available > 0)
                                        {
                                            int dn = stream.Read(drain, 0, drain.Length);
                                            if (dn <= 0) break;
                                            drained += dn;
                                        }
                                    }
                                    catch (Exception ex) { LabDebug.Swallow("BridgeServer.DrainUnauthorized", ex); }
                                    break;
                                }

                                if (!await ReadInt32LEAsync(stream, tmp4, readCts.Token).ConfigureAwait(false)) break;
                                metaLen = DecodeInt32LE(tmp4);
                                if (metaLen < 0 || metaLen > 16 * 1024 * 1024) break;
                                metaBuf = metaLen > 0 ? new byte[metaLen] : Array.Empty<byte>();
                                if (metaLen > 0 && !await ReadExactAsync(stream, metaBuf, metaLen, readCts.Token).ConfigureAwait(false)) break;

                                if (!await ReadInt32LEAsync(stream, tmp4, readCts.Token).ConfigureAwait(false)) break;
                                int b1Len = DecodeInt32LE(tmp4);
                                if (b1Len < 0 || b1Len > 64 * 1024 * 1024) break;
                                b1 = b1Len > 0 ? new byte[b1Len] : null;
                                if (b1Len > 0 && !await ReadExactAsync(stream, b1, b1Len, readCts.Token).ConfigureAwait(false)) break;

                                if (!await ReadInt32LEAsync(stream, tmp4, readCts.Token).ConfigureAwait(false)) break;
                                int b2Len = DecodeInt32LE(tmp4);
                                if (b2Len < 0 || b2Len > 64 * 1024 * 1024) break;
                                b2 = b2Len > 0 ? new byte[b2Len] : null;
                                if (b2Len > 0 && !await ReadExactAsync(stream, b2, b2Len, readCts.Token).ConfigureAwait(false)) break;
                            }

                            if (listener == null || cts == null || cts.IsCancellationRequested)
                            {
                                await WriteBinaryReplyAsync(stream, 503, Msg(false, "the Editor is reloading code")).ConfigureAwait(false);
                                try { sock.Shutdown(SocketShutdown.Send); } catch (Exception ex) { LabDebug.Swallow("BridgeServer.ReloadShutdown", ex); }
                                break;
                            }
                            TouchClientActivity();

                            if (op == 3) // status_bin
                            {
                                if (metaLen > 0)
                                {
                                    if (isPaused) { await WriteBinaryReplyAsync(stream, 423, PausedReplyJson()).ConfigureAwait(false); continue; }
                                    PlayKeepLease.Touch();
                                    long nowTicks = DateTime.UtcNow.Ticks;
                                    Interlocked.Exchange(ref statusWantedUntil, nowTicks + TimeSpan.FromSeconds(10).Ticks);
                                    var snapIdle = lastSnap;
                                    if (snapIdle != null && snapIdle.Obj != null && snapIdle.LogEventSeq == ConsoleLog.EventSeq
                                        && nowTicks - snapIdle.AtTicks < TimeSpan.FromMilliseconds(120).Ticks
                                        && !snapIdle.Obj.isCompiling && !snapIdle.Obj.isUpdating)
                                    {
                                        await WriteBinaryReplyAsync(stream, 200, snapIdle.Json).ConfigureAwait(false);
                                        continue;
                                    }
                                    await WriteBinaryReplyAsync(stream, 200, "{\"fresh\":false}").ConfigureAwait(false);
                                    continue;
                                }
                                if (FreshStatus(out var snap)) { await WriteBinaryReplyAsync(stream, 200, snap).ConfigureAwait(false); continue; }
                                int stCode = 200; string stBody = null;
                                await Task.Run(() => ExecuteRpc("status", "", null, cts.Token, out stCode, out stBody)).ConfigureAwait(false);
                                await WriteBinaryReplyAsync(stream, (ushort)stCode, stBody ?? Msg(false, "status unavailable")).ConfigureAwait(false);
                                continue;
                            }

                            if (op == 5) // peek_bin
                            {
                                int pkCode = 200; string pkBody = null;
                                await Task.Run(() => ExecuteRpc("peek", "", null, cts.Token, out pkCode, out pkBody)).ConfigureAwait(false);
                                await WriteBinaryReplyAsync(stream, (ushort)pkCode, pkBody ?? Msg(false, "peek unavailable")).ConfigureAwait(false);
                                continue;
                            }

                            if (op == 4) // rpc_bin: generic JSON RPC over persistent ULB1 socket
                            {
                                Dictionary<string, object> rpcMeta;
                                try
                                {
                                    string rpcMetaJson = metaLen > 0 ? Encoding.UTF8.GetString(metaBuf) : "{}";
                                    rpcMeta = PsAssistant.UI.Editor.Json.Parse(rpcMetaJson) as Dictionary<string, object>;
                                }
                                catch (Exception ex)
                                {
                                    await WriteBinaryReplyAsync(stream, 400, Msg(false, "invalid rpc_bin metadata: " + ex.Message)).ConfigureAwait(false);
                                    continue;
                                }
                                string rpcCmd = rpcMeta != null ? (PsAssistant.UI.Editor.Json.S(rpcMeta, "cmd", "") ?? "").Trim('/') : "";
                                string rpcRid = rpcMeta != null ? PsAssistant.UI.Editor.Json.S(rpcMeta, "reqId", "") : "";
                                if (string.IsNullOrEmpty(rpcCmd) || rpcCmd == "wait")
                                {
                                    await WriteBinaryReplyAsync(stream, 400, Msg(false, "invalid rpc_bin command '" + rpcCmd + "'")).ConfigureAwait(false);
                                    continue;
                                }
                                string rpcInput = b1 != null && b1.Length > 0 ? Encoding.UTF8.GetString(b1) : "";
                                int rpcCode = 200; string rpcBody = null;
                                await Task.Run(() => ExecuteRpc(rpcCmd, rpcInput, string.IsNullOrEmpty(rpcRid) ? null : rpcRid, cts.Token, out rpcCode, out rpcBody)).ConfigureAwait(false);
                                await WriteBinaryReplyAsync(stream, (ushort)rpcCode, rpcBody ?? "{}").ConfigureAwait(false);
                                continue;
                            }

                            if (isPaused) { await WriteBinaryReplyAsync(stream, 423, PausedReplyJson()).ConfigureAwait(false); continue; }

                            string cmdName = op == 1 ? "evalrun" : (op == 2 || op == 6) ? "hotpatch" : "";
                            if (cmdName == "") { await WriteBinaryReplyAsync(stream, 400, Msg(false, "unknown binary op " + op)).ConfigureAwait(false); continue; }
                            string metaJson = metaLen > 0 ? Encoding.UTF8.GetString(metaBuf) : "{}";
                            string preHash = Fnv1aBytesHex(b1);
                            Dictionary<string, object> parsed;
                            try
                            {
                                parsed = PsAssistant.UI.Editor.Json.Parse(metaJson) as Dictionary<string, object> ?? new Dictionary<string, object>();
                            }
                            catch (Exception ex)
                            {
                                await WriteBinaryReplyAsync(stream, 400, Msg(false, "invalid binary metadata JSON: " + ex.Message)).ConfigureAwait(false);
                                continue;
                            }
                            if (op == 1 && Commands.EvalDisabled) { await WriteBinaryReplyAsync(stream, 403, Msg(false, Commands.NoEvalMessage("eval"))).ConfigureAwait(false); continue; }
                            if ((op == 2 || op == 6) && Commands.EvalDisabled)
                            {
                                bool hasBatchMsg = op == 6 && parsed.TryGetValue("messages", out var bmv) && bmv is List<object> bml && bml.Count > 0;
                                if ((b1 != null && b1.Length > 0) || Commands.LoadsCode("hotpatch", parsed) || hasBatchMsg)
                                {
                                    await WriteBinaryReplyAsync(stream, 403, Msg(false, Commands.NoEvalMessage("hotpatch"))).ConfigureAwait(false);
                                    continue;
                                }
                            }

                            PlayKeepLease.Touch();

                            if (op == 1) // evalrun_bin
                            {
                                string evalType = PsAssistant.UI.Editor.Json.S(parsed, "type", "");
                                string evalRid = PsAssistant.UI.Editor.Json.S(parsed, "reqId", "");
                                int expectDomain = 0;
                                if (parsed.TryGetValue("domain", out var edv) && edv != null)
                                {
                                    try { expectDomain = Convert.ToInt32(edv, System.Globalization.CultureInfo.InvariantCulture); }
                                    catch { await WriteBinaryReplyAsync(stream, 400, Msg(false, "invalid domain in evalrun_bin")).ConfigureAwait(false); continue; }
                                }
                                ReqEntry evalReq = null;
                                if (!string.IsNullOrEmpty(evalRid) && evalRid.Length <= 80)
                                {
                                    string eh = RequestHash("evalrun_bin", evalType + "|" + preHash + "|" + expectDomain);
                                    ReqEntry prev;
                                    lock (Requests)
                                    {
                                        if (!Requests.TryGetValue(evalRid, out prev))
                                        {
                                            Requests[evalRid] = evalReq = new ReqEntry { Id = evalRid, Hash = eh, At = DateTime.UtcNow.Ticks };
                                            PruneRequestsLocked();
                                        }
                                    }
                                    if (prev != null)
                                    {
                                        if (prev.Hash != eh) { await WriteBinaryReplyAsync(stream, 409, Msg(false, "request id " + evalRid + " was already used for a different command")).ConfigureAwait(false); continue; }
                                        bool waited;
                                        try { waited = await WaitEventAsync(prev.Ev, HeavyTimeout, cts.Token).ConfigureAwait(false); }
                                        catch (OperationCanceledException) { await WriteBinaryReplyAsync(stream, 503, Msg(false, "the Editor is reloading code")).ConfigureAwait(false); break; }
                                        await WriteBinaryReplyAsync(stream, (ushort)(waited ? prev.Code : 504), waited ? (prev.Body ?? "{}") : Msg(false, "timed out: this same request is still running in the Editor (it runs only once)")).ConfigureAwait(false);
                                        continue;
                                    }
                                }
                                bool staleDomain = false;
                                string evBody = null;
                                bool evFailed = false;
                                bool okEv = await Task.Run(() => RunOnMainThread(() =>
                                {
                                    if (expectDomain > 0 && expectDomain != CompileWatch.Domain)
                                    {
                                        staleDomain = true;
                                        return Msg(false, "stale domain");
                                    }
                                    currentCommand = "evalrun";
                                    try
                                    {
                                        Activity.Contact("evalrun");
                                        var sw = System.Diagnostics.Stopwatch.StartNew();
                                        var res = Eval.RunBytes(evalType, b1, b2, preHash);
                                        try { Activity.FromCommand("evalrun", parsed, res, sw.ElapsedMilliseconds); }
                                        catch (Exception aex) { LabDebug.Swallow("BridgeServer.EvalActivity", aex); }
                                        return PsAssistant.UI.Editor.Json.Write(res);
                                    }
                                    finally { currentCommand = null; }
                                }, Commands.NeedsIdle("evalrun") ? "evalrun" : null, HeavyTimeout, out evBody, out evFailed, evalReq, cts.Token, () => staleDomain ? 409 : 200)).ConfigureAwait(false);
                                int evCode = okEv ? (staleDomain ? 409 : evFailed ? 500 : 200) : (evFailed ? 503 : 504);
                                if (evalReq != null && evCode != 504 && evCode != 503) CompleteRequest(evalReq, evCode, evBody ?? "{}");
                                await WriteBinaryReplyAsync(stream, (ushort)evCode, evBody ?? Msg(false, evCode == 503 ? "the Editor is reloading code" : "evalrun timed out")).ConfigureAwait(false);
                                if (evCode == 503) break;
                            }
                            else if (op == 2) // hotpatch_bin
                            {
                                string hpRid = PsAssistant.UI.Editor.Json.S(parsed, "reqId", "");
                                int expectHpDomain = 0;
                                if (parsed.TryGetValue("domain", out var hdv) && hdv != null)
                                {
                                    try { expectHpDomain = Convert.ToInt32(hdv, System.Globalization.CultureInfo.InvariantCulture); }
                                    catch { await WriteBinaryReplyAsync(stream, 400, Msg(false, "invalid domain in hotpatch_bin")).ConfigureAwait(false); continue; }
                                }
                                ReqEntry hpReq = null;
                                if (!string.IsNullOrEmpty(hpRid) && hpRid.Length <= 80)
                                {
                                    string hph = RequestHash("hotpatch_bin", metaJson + "|" + preHash + "|" + Fnv1aBytesHex(b2) + "|" + expectHpDomain);
                                    ReqEntry prev;
                                    lock (Requests)
                                    {
                                        if (!Requests.TryGetValue(hpRid, out prev))
                                        {
                                            Requests[hpRid] = hpReq = new ReqEntry { Id = hpRid, Hash = hph, At = DateTime.UtcNow.Ticks };
                                            PruneRequestsLocked();
                                        }
                                    }
                                    if (prev != null)
                                    {
                                        if (prev.Hash != hph) { await WriteBinaryReplyAsync(stream, 409, Msg(false, "request id " + hpRid + " was already used for a different command")).ConfigureAwait(false); continue; }
                                        bool waited;
                                        try { waited = await WaitEventAsync(prev.Ev, HeavyTimeout, cts.Token).ConfigureAwait(false); }
                                        catch (OperationCanceledException) { await WriteBinaryReplyAsync(stream, 503, Msg(false, "the Editor is reloading code")).ConfigureAwait(false); break; }
                                        await WriteBinaryReplyAsync(stream, (ushort)(waited ? prev.Code : 504), waited ? (prev.Body ?? "{}") : Msg(false, "timed out: this same request is still running in the Editor (it runs only once)")).ConfigureAwait(false);
                                        continue;
                                    }
                                }

                                Dictionary<string, object> p0Ref = null;
                                if (parsed.TryGetValue("patches", out var pv) && pv is List<object> plist && plist.Count == 1 && plist[0] is Dictionary<string, object> p0)
                                {
                                    p0["__dllBytes"] = b1;
                                    p0["__pdbBytes"] = b2;
                                    p0["__dllHash"] = preHash;
                                    p0Ref = p0;
                                }
                                bool staleHpDomain = false;
                                string hpBody = null;
                                bool hpFailed = false;
                                bool okHp = await Task.Run(() => RunOnMainThread(() =>
                                {
                                    if (expectHpDomain > 0 && expectHpDomain != CompileWatch.Domain)
                                    {
                                        staleHpDomain = true;
                                        return Msg(false, "stale domain");
                                    }
                                    currentCommand = "hotpatch";
                                    try
                                    {
                                        Activity.Contact("hotpatch");
                                        var sw = System.Diagnostics.Stopwatch.StartNew();
                                        var res = HotPatch.Apply(parsed);
                                        if (!Mppm.IsClone && res != null && Directory.Exists(Path.Combine("Library", "UnityLab", "clones")))
                                        {
                                            bool inlined = false;
                                            if (res.TryGetValue("methods", out var mv) && mv is List<object> ms)
                                            {
                                                foreach (var item in ms)
                                                    if (item is Dictionary<string, object> md && md.TryGetValue("inlined", out var iv) && iv is bool bv && bv)
                                                    { inlined = true; break; }
                                            }
                                            if (!inlined)
                                            {
                                                // Không sửa trực tiếp p0Ref (HotPatch.QueueSave đang đọc p0Ref trên ThreadPool): tạo bản sao nhẹ để gửi MPPM clone
                                                var fwdBody = new Dictionary<string, object>(parsed);
                                                if (p0Ref != null && b1 != null && !p0Ref.ContainsKey("dll"))
                                                {
                                                    var p0Copy = new Dictionary<string, object>();
                                                    foreach (var kv in p0Ref)
                                                        if (!kv.Key.StartsWith("__", StringComparison.Ordinal)) p0Copy[kv.Key] = kv.Value;
                                                    p0Copy["dll"] = Convert.ToBase64String(b1);
                                                    if (b2 != null && b2.Length > 0) p0Copy["pdb"] = Convert.ToBase64String(b2);
                                                    fwdBody["patches"] = new List<object> { p0Copy };
                                                }
                                                var clones = Mppm.Forward("hotpatch", fwdBody, token);
                                                if (clones.Count > 0) res["clones"] = clones;
                                            }
                                        }
                                        try { Activity.FromCommand("hotpatch", parsed, res, sw.ElapsedMilliseconds); }
                                        catch (Exception aex) { LabDebug.Swallow("BridgeServer.HotpatchActivity", aex); }
                                        return PsAssistant.UI.Editor.Json.Write(res);
                                    }
                                    finally { currentCommand = null; }
                                }, "hotpatch", HeavyTimeout, out hpBody, out hpFailed, hpReq, cts.Token, () => staleHpDomain ? 409 : 200)).ConfigureAwait(false);
                                int hpCode = okHp ? (staleHpDomain ? 409 : hpFailed ? 500 : 200) : (hpFailed ? 503 : 504);
                                if (hpReq != null && hpCode != 504 && hpCode != 503) CompleteRequest(hpReq, hpCode, hpBody ?? "{}");
                                await WriteBinaryReplyAsync(stream, (ushort)hpCode, hpBody ?? Msg(false, hpCode == 503 ? "the Editor is reloading code" : "hotpatch timed out")).ConfigureAwait(false);
                                if (hpCode == 503) break;
                            }
                            else if (op == 6) // hotpatch_batch (ULB1 v2: đa assembly + NewTypes + NewMessages gộp 1 khung nhị phân)
                            {
                                string hbRid = PsAssistant.UI.Editor.Json.S(parsed, "reqId", "");
                                int expectHbDomain = 0;
                                if (parsed.TryGetValue("domain", out var hdv6) && hdv6 != null)
                                {
                                    try { expectHbDomain = Convert.ToInt32(hdv6, System.Globalization.CultureInfo.InvariantCulture); }
                                    catch { await WriteBinaryReplyAsync(stream, 400, Msg(false, "invalid domain in hotpatch_batch")).ConfigureAwait(false); continue; }
                                }
                                ReqEntry hbReq = null;
                                if (!string.IsNullOrEmpty(hbRid) && hbRid.Length <= 80)
                                {
                                    string hbh = RequestHash("hotpatch_batch", metaJson + "|" + preHash + "|" + Fnv1aBytesHex(b2) + "|" + expectHbDomain);
                                    ReqEntry prev;
                                    lock (Requests)
                                    {
                                        if (!Requests.TryGetValue(hbRid, out prev))
                                        {
                                            Requests[hbRid] = hbReq = new ReqEntry { Id = hbRid, Hash = hbh, At = DateTime.UtcNow.Ticks };
                                            PruneRequestsLocked();
                                        }
                                    }
                                    if (prev != null)
                                    {
                                        if (prev.Hash != hbh) { await WriteBinaryReplyAsync(stream, 409, Msg(false, "request id " + hbRid + " was already used for a different command")).ConfigureAwait(false); continue; }
                                        bool waited;
                                        try { waited = await WaitEventAsync(prev.Ev, HeavyTimeout, cts.Token).ConfigureAwait(false); }
                                        catch (OperationCanceledException) { await WriteBinaryReplyAsync(stream, 503, Msg(false, "the Editor is reloading code")).ConfigureAwait(false); break; }
                                        await WriteBinaryReplyAsync(stream, (ushort)(waited ? prev.Code : 504), waited ? (prev.Body ?? "{}") : Msg(false, "timed out: this same request is still running in the Editor (it runs only once)")).ConfigureAwait(false);
                                        continue;
                                    }
                                }

                                bool SliceInto(List<object> items, out string sliceErr)
                                {
                                    sliceErr = null;
                                    if (items == null) return true;
                                    int b1LenTot = b1?.Length ?? 0;
                                    int b2LenTot = b2?.Length ?? 0;
                                    foreach (var raw in items)
                                    {
                                        if (!(raw is Dictionary<string, object> item)) continue;
                                        int dOff = IntArg(item, "dllOff", 0);
                                        int dLen = IntArg(item, "dllLen", 0);
                                        int pOff = IntArg(item, "pdbOff", 0);
                                        int pLen = IntArg(item, "pdbLen", 0);
                                        if (dOff < 0 || dLen < 0 || (long)dOff + dLen > b1LenTot || pOff < 0 || pLen < 0 || (long)pOff + pLen > b2LenTot)
                                        {
                                            sliceErr = "binary batch slice out of bounds";
                                            return false;
                                        }
                                        var dllSlice = new byte[dLen];
                                        if (dLen > 0) Buffer.BlockCopy(b1, dOff, dllSlice, 0, dLen);
                                        byte[] pdbSlice = null;
                                        if (pLen > 0) { pdbSlice = new byte[pLen]; Buffer.BlockCopy(b2, pOff, pdbSlice, 0, pLen); }
                                        item["__dllBytes"] = dllSlice;
                                        item["__pdbBytes"] = pdbSlice;
                                        item["__dllHash"] = Fnv1aBytesHex(dllSlice);
                                        item.Remove("dllOff"); item.Remove("dllLen"); item.Remove("pdbOff"); item.Remove("pdbLen");
                                    }
                                    return true;
                                }

                                string sliceErr;
                                if (!SliceInto(parsed.TryGetValue("newTypes", out var ntv6) ? ntv6 as List<object> : null, out sliceErr)
                                    || !SliceInto(parsed.TryGetValue("patches", out var pv6) ? pv6 as List<object> : null, out sliceErr))
                                {
                                    if (hbReq != null) CompleteRequest(hbReq, 400, Msg(false, sliceErr));
                                    await WriteBinaryReplyAsync(stream, 400, Msg(false, sliceErr)).ConfigureAwait(false);
                                    continue;
                                }

                                bool hasMessages = BoolArg(parsed, "hasMessages", false);
                                List<object> batchMessages = parsed.TryGetValue("messages", out var bmv6) ? bmv6 as List<object> : null;
                                bool staleHbDomain = false;
                                string hbBody = null;
                                bool hbFailed = false;
                                bool okHb = await Task.Run(() => RunOnMainThread(() =>
                                {
                                    if (expectHbDomain > 0 && expectHbDomain != CompileWatch.Domain)
                                    {
                                        staleHbDomain = true;
                                        return Msg(false, "stale domain");
                                    }
                                    currentCommand = "hotpatch";
                                    try
                                    {
                                        Activity.Contact("hotpatch");
                                        var sw = System.Diagnostics.Stopwatch.StartNew();
                                        var res = HotPatch.Apply(parsed);
                                        bool isStale = res != null && res.TryGetValue("stale", out var stv) && stv is bool stb && stb;
                                        bool isOk = res != null && (!res.TryGetValue("ok", out var okv) || !(okv is bool okb) || okb);
                                        bool isInlined = false;
                                        if (res != null && res.TryGetValue("methods", out var mv) && mv is List<object> ms)
                                        {
                                            foreach (var item in ms)
                                                if (item is Dictionary<string, object> md && md.TryGetValue("inlined", out var iv) && iv is bool bv && bv)
                                                { isInlined = true; break; }
                                        }
                                        Dictionary<string, object> msgRes = null;
                                        if (hasMessages && isOk && !isStale && !isInlined)
                                        {
                                            msgRes = NewMessages.Set(new Dictionary<string, object> { ["messages"] = batchMessages ?? new List<object>() });
                                            res["messagesResult"] = msgRes;
                                        }
                                        if (!Mppm.IsClone && res != null && !isInlined && !isStale && Directory.Exists(Path.Combine("Library", "UnityLab", "clones")))
                                        {
                                            List<object> EncodeListCopy(List<object> src)
                                            {
                                                if (src == null) return null;
                                                var outList = new List<object>(src.Count);
                                                foreach (var raw in src)
                                                {
                                                    if (!(raw is Dictionary<string, object> d)) continue;
                                                    var copy = new Dictionary<string, object>();
                                                    foreach (var kv in d)
                                                        if (!kv.Key.StartsWith("__", StringComparison.Ordinal)) copy[kv.Key] = kv.Value;
                                                    if (d.TryGetValue("__dllBytes", out var dv) && dv is byte[] rd && !copy.ContainsKey("dll"))
                                                        copy["dll"] = Convert.ToBase64String(rd);
                                                    if (d.TryGetValue("__pdbBytes", out var pbv) && pbv is byte[] rp && rp.Length > 0 && !copy.ContainsKey("pdb"))
                                                        copy["pdb"] = Convert.ToBase64String(rp);
                                                    outList.Add(copy);
                                                }
                                                return outList;
                                            }
                                            var fwdBody = new Dictionary<string, object>(parsed);
                                            if (parsed.TryGetValue("patches", out var fpv) && fpv is List<object> fpl) fwdBody["patches"] = EncodeListCopy(fpl);
                                            if (parsed.TryGetValue("newTypes", out var fnt) && fnt is List<object> fntl) fwdBody["newTypes"] = EncodeListCopy(fntl);
                                            fwdBody.Remove("hasMessages"); fwdBody.Remove("messages");
                                            var clones = Mppm.Forward("hotpatch", fwdBody, token);
                                            if (hasMessages && isOk)
                                            {
                                                var mClones = Mppm.Forward("hotmessages", new Dictionary<string, object> { ["messages"] = batchMessages ?? new List<object>() }, token);
                                                foreach (var mc in mClones)
                                                    if (mc is Dictionary<string, object> mcd && mcd.TryGetValue("ok", out var mok) && mok is bool mokb && !mokb)
                                                        clones.Add(mcd);
                                            }
                                            if (clones.Count > 0) res["clones"] = clones;
                                        }
                                        try { Activity.FromCommand("hotpatch", parsed, res, sw.ElapsedMilliseconds); }
                                        catch (Exception aex) { LabDebug.Swallow("BridgeServer.HotpatchBatchActivity", aex); }
                                        return PsAssistant.UI.Editor.Json.Write(res);
                                    }
                                    finally { currentCommand = null; }
                                }, "hotpatch", HeavyTimeout, out hbBody, out hbFailed, hbReq, cts.Token, () => staleHbDomain ? 409 : 200)).ConfigureAwait(false);
                                int hbCode = okHb ? (staleHbDomain ? 409 : hbFailed ? 500 : 200) : (hbFailed ? 503 : 504);
                                if (hbReq != null && hbCode != 504 && hbCode != 503) CompleteRequest(hbReq, hbCode, hbBody ?? "{}");
                                await WriteBinaryReplyAsync(stream, (ushort)hbCode, hbBody ?? Msg(false, hbCode == 503 ? "the Editor is reloading code" : "hotpatch_batch timed out")).ConfigureAwait(false);
                                if (hbCode == 503) break;
                            }
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        if (Volatile.Read(ref inFlight) == 1 && cts != null && cts.IsCancellationRequested)
                        {
                            try { await WriteBinaryReplyAsync(stream, 503, Msg(false, "the Editor is reloading code")).ConfigureAwait(false); }
                            catch (Exception wex) { LabDebug.Swallow("BridgeServer.BinaryCancel503", wex); }
                        }
                    }
                    catch (Exception ex)
                    {
                        LabDebug.Swallow("BridgeServer.HandleBinaryClient", ex);
                    }
                }
            }
            finally
            {
                BinaryConnSem.Release();
            }
        }
    }
}
