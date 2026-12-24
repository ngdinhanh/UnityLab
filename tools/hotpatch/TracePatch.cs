// TracePatch.cs — gắn / gỡ logpoint tạm thời vào một hàm C# bằng chính đường vá nóng (không sửa file trên đĩa, không làm lệch dấu nguồn hay hotstats).
// POST /trace   { domain, ctx?, method, traceId, captureArgs, expr } -> dựng bản vá đầy đủ từ đĩa + bọc thân hàm đích bằng UnityLab.Trace.Begin/End
// POST /untrace { domain, ctx? }                                     -> áp lại trạng thái thuần theo đĩa (khôi phục mã gốc hoặc giữ các bản vá thật trên đĩa)
using System.Net.Http;
using System.Text;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace HotPatch;

sealed partial class Patcher
{
    const long TraceHardCapMs = 120_000;

    sealed class TraceTarget
    {
        public long Domain;
        public string AsmName;
        public string Stamp;
        public string File;
        public string MethodName;
        public string Display;
        public string TypeName;
        public string MemberKey;
        public DateTime ExpiresUtc;
        public Holder.TraceWrap Wrap;
    }

    volatile TraceTarget activeTrace;
    bool savedAutoOn;

    static long ComputeTraceLeaseMs(Request req)
    {
        if (req.TtlMs is long explicitTtl && explicitTtl > 0)
            return Math.Clamp(explicitTtl, 200L, TraceHardCapMs);

        long baseMs;
        if (req.Seconds is double sec && sec > 0)
            baseMs = (long)Math.Ceiling(sec * 1000.0);
        else if (req.Frames is int fr && fr > 0)
            baseMs = Math.Max(1_000L, fr * 100L);
        else if (req.Calls is int cl && cl > 0)
            baseMs = 15_000L;
        else
            baseMs = 10_000L;

        long marginMs = Math.Clamp(baseMs, 2_000L, 15_000L);
        return Math.Clamp(baseMs + marginMs, 1_000L, TraceHardCapMs);
    }

    void ClearTraceOnDomainChange()
    {
        if (activeTrace == null && !savedAutoOn) return;
        activeTrace = null;
        savedAutoOn = false;
    }

    bool ExpireTraceIfNeeded()
    {
        if (activeTrace == null) return false;
        if (DateTime.UtcNow < activeTrace.ExpiresUtc) return false;
        var prev = activeTrace;
        activeTrace = null;
        autoOn = savedAutoOn;
        savedAutoOn = false;
        if (!patched.ContainsKey(prev.AsmName))
            patched[prev.AsmName] = prev.Stamp;
        spec = null;
        servedSeq = -1;
        servedFp = 0;
        daemonApplied = null;
        Interlocked.Increment(ref specGen);
        Log.Write($"trace expired: {prev.Display} (id={prev.Wrap.Id}), restored autoOn={autoOn}");
        StopUnityTraceQuietly(prev.Wrap.Id);
        return true;
    }

    static void StopUnityTraceQuietly(int id)
    {
        if (string.IsNullOrEmpty(Paths.Data)) return;
        string dataDir = Paths.Data;
        _ = Task.Run(() =>
        {
            try
            {
                string bridgeFile = Path.Combine(dataDir, "bridge.json");
                string tokenFile = Path.Combine(dataDir, "token.txt");
                if (!File.Exists(bridgeFile) || !File.Exists(tokenFile)) return;
                string port;
                using (var info = JsonDocument.Parse(Shared.ReadAllText(bridgeFile)))
                    port = info.RootElement.GetProperty("port").ToString();
                string token = Shared.ReadAllText(tokenFile).Trim();
                string body = JsonSerializer.Serialize(new { action = "stop", id, expired = true }, J.O);
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                using var msg = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{port}/trace")
                {
                    Content = new StringContent(body, Encoding.UTF8, "application/json"),
                };
                msg.Headers.Add("X-Bridge-Token", token);
                using var _ = http.Send(msg, cts.Token);
            }
            catch (Exception ex) { Log.Swallow("TracePatch.StopUnityTrace", ex); }
        });
    }

    void RestoreExpiredTraceForEval(Request req)
    {
        try
        {
            var scan = ScanSources();
            long fp = Fingerprint(scan);
            var patchReq = new Request
            {
                Domain = req.Domain,
                Messages = haveLast && lastMessages,
                MessageProxies = haveLast && lastProxies,
                NoPartial = haveLast && lastNoPartial,
            };
            var r = PatchCore(patchReq, scan, speculative: true);
            if (r.Status == "patch" && r.Patches != null)
            {
                long gen = Interlocked.Read(ref specGen);
                PushRestoreInBackground(fp, req.Domain, Opts(patchReq), r, gen);
            }
        }
        catch (Exception e)
        {
            Log.Write("trace eval-expire restore: " + e.Message);
        }
    }

    bool TryFindActiveTraceSpan(AsmInfo asm, out string foundFile, out TextSpan span)
    {
        foundFile = null;
        span = default;
        if (activeTrace == null) return false;
        var parse = ParseOptions(asm);

        bool TryInFile(string f, out TextSpan s)
        {
            s = default;
            if (string.IsNullOrEmpty(f) || !File.Exists(f)) return false;
            string text;
            try { text = TextOf(f); } catch (Exception ex) { Log.Swallow("TracePatch.TryInFile", ex); return false; }
            if (!string.IsNullOrEmpty(activeTrace.MethodName) && !text.Contains(activeTrace.MethodName, StringComparison.Ordinal))
                return false;
            var tree = CSharpSyntaxTree.ParseText(SourceText.From(text, Encoding.UTF8), parse, f);
            var decl = SyntaxDiff.FindMethodByIdentity(tree.GetRoot(), activeTrace.TypeName, activeTrace.MemberKey);
            if (decl == null || (decl.Body == null && decl.ExpressionBody == null)) return false;
            s = decl.Span;
            return true;
        }

        if (TryInFile(activeTrace.File, out span))
        {
            foundFile = activeTrace.File;
            return true;
        }
        foreach (var f in asm.Sources)
        {
            if (string.Equals(f, activeTrace.File, StringComparison.OrdinalIgnoreCase)) continue;
            if (TryInFile(f, out span))
            {
                activeTrace.File = f;
                foundFile = f;
                return true;
            }
        }
        return false;
    }

    public object Trace(Request req)
    {
        WaitPush();
        BeginRefStatEpoch();
        ApplyClientProject(req);
        if (activeTrace != null && req.Domain > 0 && activeTrace.Domain != req.Domain) ClearTraceOnDomainChange();
        if (req.Ctx != null) { SetCtx(req.Ctx); ctxKey = req.Domain; TakeSafeBaselines(); }
        if (ctx == null || ctxKey != req.Domain) return new { status = "needctx" };
        ExpireTraceIfNeeded();

        if (activeTrace != null)
        {
            double remainSec = Math.Max(0.1, (activeTrace.ExpiresUtc - DateTime.UtcNow).TotalSeconds);
            return new
            {
                status = "busy",
                reason = $"another trace is already active on {activeTrace.Display} (expires in {remainSec:0.0}s); wait for it to finish or untrace first",
            };
        }

        if (!ctx.Supported) return new { status = "unsupported", reason = "hot reload does not work in this Editor: " + ctx.UnsupportedReason };
        if (ctx.SgHotReload) return new { status = "unsupported", reason = "the game uses the Hot Reload package (Singularity Group); method trace via UnityLab hotpatch is unavailable" };
        if (ctx.BridgeAssembly == null || string.IsNullOrEmpty(ctx.BridgeAssembly.Output) || !File.Exists(ctx.BridgeAssembly.Output))
            return new { status = "unsupported", reason = "could not find UnityLab.Editor assembly in compilation context" };

        var target = ResolveTraceMethod(req.Method, req.TraceId <= 0 ? 1 : req.TraceId, req.CaptureArgs, req.Expr, out var findErr);
        if (target == null) return new { status = "unsupported", reason = findErr };

        long leaseMs = ComputeTraceLeaseMs(req);
        target.Domain = req.Domain;
        target.ExpiresUtc = DateTime.UtcNow.AddMilliseconds(leaseMs);

        var scan = ScanSources();
        long fp = Fingerprint(scan);
        savedAutoOn = autoOn;
        autoOn = false;
        spec = null;
        servedSeq = -1;
        servedFp = 0;
        daemonApplied = null;
        Interlocked.Increment(ref specGen);
        activeTrace = target;

        PatchResult r;
        UnsupportedException failed;
        try
        {
            r = PatchOnce(req, scan, speculative: true, probe: false, out failed);
        }
        catch
        {
            activeTrace = null;
            autoOn = savedAutoOn;
            savedAutoOn = false;
            throw;
        }
        if (r.Status == "errors")
        {
            activeTrace = null;
            autoOn = savedAutoOn;
            savedAutoOn = false;
            return new { status = "errors", errors = r.Errors };
        }
        if (r.Status != "patch" || r.Patches == null)
        {
            activeTrace = null;
            autoOn = savedAutoOn;
            savedAutoOn = false;
            return new { status = "unsupported", reason = failed?.Message ?? r.Reason ?? ("could not hot-patch " + target.Display) };
        }
        EnsurePatchBase64(r);
        CommitPatched(r); // giao cho client ngay bây giờ
        return new
        {
            status = "patch",
            resolvedMethod = target.Display,
            file = Paths.Rel(target.File),
            leaseMs,
            seq = r.Seq,
            daemon = r.Daemon,
            patches = r.Patches,
            newTypes = r.NewTypes,
            messages = r.Messages,
            diskFp = fp.ToString("x16"),
            timings = r.Timings,
        };
    }

    public PatchResult Untrace(Request req)
    {
        WaitPush();
        BeginRefStatEpoch();
        ApplyClientProject(req);
        if (activeTrace != null && req.Domain > 0 && activeTrace.Domain != req.Domain) ClearTraceOnDomainChange();
        if (req.Ctx != null) { SetCtx(req.Ctx); ctxKey = req.Domain; }
        if (ctx == null || ctxKey != req.Domain) return new PatchResult { Status = "needctx" };

        if (activeTrace != null && req.TraceId > 0 && activeTrace.Wrap.Id != req.TraceId)
            return new PatchResult { Status = "stale", Reason = "another trace session is now active" };

        var prev = activeTrace;
        activeTrace = null;
        if (prev != null)
        {
            autoOn = savedAutoOn;
            savedAutoOn = false;
            if (!patched.ContainsKey(prev.AsmName))
                patched[prev.AsmName] = prev.Stamp;
        }
        spec = null;
        daemonApplied = null;
        Interlocked.Increment(ref specGen);

        var scan = ScanSources();
        long fp = Fingerprint(scan);
        var r = PatchCore(req, scan, speculative: true);
        FinishPendingAnalyze(r);
        EnsurePatchBase64(r);
        CommitChainResult(r);
        PruneChainState();
        CommitPatched(r);
        r.DiskFp = fp.ToString("x16");
        servedFp = fp;
        servedSeq = r.Status == "patch" && r.Patches is { Count: > 0 } ? r.Seq : -1;
        servedDomain = req.Domain;
        servedOpts = Opts(req);
        return r;
    }

    TraceTarget ResolveTraceMethod(string rawMethod, int traceId, bool captureArgs, string expr, out string error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(rawMethod))
        {
            error = "method is required (e.g. \"Namespace.Type.Method\" or \"Type.Method\")";
            return null;
        }
        string spec = rawMethod.Trim();
        List<string> paramFilter = null;
        int openParen = spec.IndexOf('(');
        if (openParen >= 0)
        {
            if (!spec.EndsWith(")"))
            {
                error = $"invalid method signature \"{rawMethod}\": missing closing ')'";
                return null;
            }
            string inside = spec.Substring(openParen + 1, spec.Length - openParen - 2).Trim();
            paramFilter = inside.Length == 0
                ? new List<string>()
                : inside.Split(',').Select(s => NormalizeParamType(s)).ToList();
            spec = spec.Substring(0, openParen).Trim();
        }

        string typeQuery, methodName;
        int dbl = spec.IndexOf("::", StringComparison.Ordinal);
        if (dbl > 0)
        {
            typeQuery = spec.Substring(0, dbl).Trim().Replace('+', '.');
            methodName = spec.Substring(dbl + 2).Trim();
        }
        else
        {
            int dot = spec.LastIndexOf('.');
            if (dot <= 0 || dot == spec.Length - 1)
            {
                error = $"invalid method \"{rawMethod}\": expected \"Namespace.Type.Method\" or \"Type.Method\"";
                return null;
            }
            typeQuery = spec.Substring(0, dot).Trim().Replace('+', '.');
            methodName = spec.Substring(dot + 1).Trim();
        }

        var exactMatches = new List<(AsmInfo asm, string file, MethodDeclarationSyntax decl, string fullType, string sig)>();
        var shortMatches = new List<(AsmInfo asm, string file, MethodDeclarationSyntax decl, string fullType, string sig)>();
        string shortTypeQuery = typeQuery.Contains('.') ? typeQuery[(typeQuery.LastIndexOf('.') + 1)..] : typeQuery;

        foreach (var asm in ctx.Assemblies.Where(Editable))
        {
            var parse = ParseOptions(asm);
            foreach (var file in asm.Sources)
            {
                if (!File.Exists(file)) continue;
                string text;
                try { text = TextOf(file); } catch (Exception ex) { Log.Swallow("TracePatch.ResolveMethodText", ex); continue; }
                if (!text.Contains(methodName, StringComparison.Ordinal) || !text.Contains(shortTypeQuery, StringComparison.Ordinal)) continue;
                var tree = CSharpSyntaxTree.ParseText(SourceText.From(text, Encoding.UTF8), parse, file);
                foreach (var m in tree.GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>())
                {
                    if (m.Identifier.Text != methodName) continue;
                    var typeChain = m.Ancestors().OfType<BaseTypeDeclarationSyntax>().Reverse().ToList();
                    if (typeChain.Count == 0) continue;
                    var nsChain = typeChain[0].Ancestors().OfType<BaseNamespaceDeclarationSyntax>().Reverse().Select(n => n.Name.ToString());
                    string shortType = string.Join(".", typeChain.Select(t => t.Identifier.Text));
                    string nsPrefix = string.Join(".", nsChain);
                    string fullType = string.IsNullOrEmpty(nsPrefix) ? shortType : nsPrefix + "." + shortType;

                    bool exact = string.Equals(fullType, typeQuery, StringComparison.Ordinal);
                    bool suffix = !exact && (string.Equals(shortType, typeQuery, StringComparison.Ordinal) ||
                                             fullType.EndsWith("." + typeQuery, StringComparison.Ordinal));
                    if (!exact && !suffix) continue;
                    if (paramFilter != null && !ParamsMatch(m, paramFilter)) continue;

                    string sig = $"{fullType}.{methodName}({string.Join(", ", m.ParameterList.Parameters.Select(p => p.Type?.ToString() ?? "?"))})";
                    if (exact) exactMatches.Add((asm, file, m, fullType, sig));
                    else shortMatches.Add((asm, file, m, fullType, sig));
                }
            }
        }

        var chosen = exactMatches.Count > 0 ? exactMatches : shortMatches;
        if (chosen.Count == 0)
        {
            error = $"method \"{rawMethod}\" was not found in editable project scripts (pass Namespace.Type.Method or Type.Method; non-project / precompiled Unity methods cannot be traced)";
            return null;
        }
        if (chosen.Count > 1)
        {
            var distinctTypes = chosen.Select(x => x.fullType).Distinct(StringComparer.Ordinal).ToList();
            if (distinctTypes.Count > 1)
                error = $"ambiguous method \"{rawMethod}\": matches {string.Join(", ", chosen.Select(x => x.sig))} — specify full Namespace.Type.Method";
            else
                error = $"method \"{chosen[0].fullType}.{methodName}\" has {chosen.Count} overloads: {string.Join("; ", chosen.Select(x => x.sig))} — specify parameter types, e.g. \"{chosen[0].fullType}.{methodName}({ string.Join(", ", chosen[0].decl.ParameterList.Parameters.Select(p => p.Type?.ToString() ?? "")) })\"";
            return null;
        }

        var hit = chosen[0];
        var decl = hit.decl;
        string display = $"{hit.fullType}.{methodName}";
        if (decl.Ancestors().Any(a => a is InterfaceDeclarationSyntax))
        {
            error = $"cannot trace {display}: interface methods cannot be hot-patched directly (trace the implementing class method)";
            return null;
        }
        if (decl.Body == null && decl.ExpressionBody == null)
        {
            error = $"cannot trace {display}: method has no body (abstract, extern, or partial definition)";
            return null;
        }
        if (decl.TypeParameterList != null && decl.TypeParameterList.Parameters.Count > 0)
        {
            error = $"cannot trace {display}: generic methods are not supported by trace";
            return null;
        }
        if (decl.Ancestors().OfType<TypeDeclarationSyntax>().Any(t => t.TypeParameterList != null && t.TypeParameterList.Parameters.Count > 0))
        {
            error = $"cannot trace {display}: methods inside generic types are not supported by trace";
            return null;
        }
        if (decl.Modifiers.Any(SyntaxKind.AsyncKeyword))
        {
            error = $"cannot trace {display}: async methods are not supported by trace";
            return null;
        }
        if (Holder.ContainsYield(decl))
        {
            error = $"cannot trace {display}: iterator (yield) methods are not supported by trace";
            return null;
        }
        if (decl.ReturnType is RefTypeSyntax)
        {
            error = $"cannot trace {display}: ref-returning methods are not supported by trace";
            return null;
        }
        if (decl.Ancestors().OfType<StructDeclarationSyntax>().Any(s => s.Modifiers.Any(SyntaxKind.RefKeyword)))
        {
            error = $"cannot trace {display}: methods on ref structs are not supported by trace";
            return null;
        }
        var id = SyntaxDiff.MethodIdentity(decl.SyntaxTree.GetRoot(), decl);
        if (id == null)
        {
            error = $"cannot trace {display}: could not resolve method identity";
            return null;
        }

        return new TraceTarget
        {
            AsmName = hit.asm.Name,
            Stamp = hit.asm.Stamp,
            File = hit.file,
            MethodName = methodName,
            Display = display,
            TypeName = id.Value.typeName,
            MemberKey = id.Value.memberKey,
            Wrap = new Holder.TraceWrap
            {
                TypeName = id.Value.typeName,
                MemberKey = id.Value.memberKey,
                Id = traceId,
                CaptureArgs = captureArgs,
                Expr = expr,
                Namespace = Bridge.Namespace,
            },
        };
    }

    static string NormalizeParamType(string raw)
    {
        var s = raw.Trim();
        foreach (var mod in new[] { "ref ", "out ", "in ", "params ", "this " })
            if (s.StartsWith(mod, StringComparison.Ordinal)) s = s.Substring(mod.Length).Trim();
        int space = s.LastIndexOf(' ');
        if (space > 0 && !s.EndsWith(">")) s = s.Substring(0, space).Trim(); // bỏ tên tham số nếu người gọi viết "int x"
        return s switch
        {
            "Int32" or "System.Int32" => "int",
            "Single" or "System.Single" => "float",
            "Double" or "System.Double" => "double",
            "Boolean" or "System.Boolean" => "bool",
            "String" or "System.String" => "string",
            "Int64" or "System.Int64" => "long",
            "Object" or "System.Object" => "object",
            _ => s,
        };
    }

    static bool ParamsMatch(MethodDeclarationSyntax m, List<string> want)
    {
        var ps = m.ParameterList.Parameters;
        if (ps.Count != want.Count) return false;
        for (int i = 0; i < ps.Count; i++)
        {
            if (string.IsNullOrEmpty(want[i])) continue;
            string actual = NormalizeParamType(ps[i].Type?.ToString() ?? "");
            if (!string.Equals(actual, want[i], StringComparison.Ordinal) &&
                !actual.EndsWith("." + want[i], StringComparison.Ordinal) &&
                !want[i].EndsWith("." + actual, StringComparison.Ordinal))
                return false;
        }
        return true;
    }
}
