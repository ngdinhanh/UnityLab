// Roslyn Semantic Code Intelligence Server: tận dụng bộ CSharpCompilation + Source Generator đã giữ ấm sẵn trong HotPatch daemon
// để cung cấp tra cứu ngữ nghĩa ~5-15 ms cho AI: /sym, /xref, /unitymap, /impact, /audit.
using System.Collections.Immutable;
using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace HotPatch;

sealed partial class Patcher
{
    sealed class IntelAsm
    {
        const int MaxTextCache = 256;
        public AsmInfo Asm { get; }
        public CSharpCompilation Comp { get; }
        public Dictionary<string, SyntaxTree> Trees { get; }
        public IReadOnlyList<INamedTypeSymbol> AllTypes { get; }
        readonly Dictionary<SyntaxTree, LinkedListNode<(SyntaxTree tree, string text)>> textCache = new();
        readonly LinkedList<(SyntaxTree tree, string text)> textLru = new();
        readonly object textLock = new();

        public IntelAsm(AsmInfo asm, CSharpCompilation comp, Dictionary<string, SyntaxTree> trees)
        {
            Asm = asm;
            Comp = comp;
            Trees = trees;
            AllTypes = AllNamedTypes(comp.Assembly.GlobalNamespace).ToList();
        }

        public string GetTreeText(SyntaxTree tree)
        {
            lock (textLock)
            {
                if (textCache.TryGetValue(tree, out var node))
                {
                    textLru.Remove(node);
                    textLru.AddFirst(node);
                    return node.Value.text;
                }
            }
            string s = tree.GetText().ToString();
            lock (textLock)
            {
                if (textCache.TryGetValue(tree, out var existing))
                {
                    textLru.Remove(existing);
                    textLru.AddFirst(existing);
                    return existing.Value.text;
                }
                var n = new LinkedListNode<(SyntaxTree, string)>((tree, s));
                textLru.AddFirst(n);
                textCache[tree] = n;
                while (textLru.Count > MaxTextCache)
                {
                    var last = textLru.Last;
                    textLru.RemoveLast();
                    textCache.Remove(last.Value.tree);
                }
                return s;
            }
        }
    }

    sealed record IntelCacheEntry(long CtxKey, long InfoHash, string AsmFilter, bool ExplicitBridge, ImmutableArray<IntelAsm> Asms);
    const int MaxIntelCacheSlots = 8;
    readonly LinkedList<IntelCacheEntry> intelCacheLru = new();
    IntelCacheEntry latestIntel;
    readonly object intelCacheLock = new();
    readonly object intelBuildLock = new();
    static readonly Regex rxGenericAngle = new(@"<[^<>]*>", RegexOptions.Compiled);
    static readonly Regex rxFileLineCol = new(@"^(.+\.cs):(\d+)(?::(\d+))?$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex rxMetadataArity = new(@"`\d+", RegexOptions.Compiled);

    static readonly HashSet<string> UnityLifecycleMessages = new(StringComparer.Ordinal)
    {
        "Awake", "Start", "OnEnable", "OnDisable", "OnDestroy",
        "Update", "FixedUpdate", "LateUpdate",
        "OnGUI", "OnDrawGizmos", "OnDrawGizmosSelected", "OnValidate", "Reset",
        "OnApplicationFocus", "OnApplicationPause", "OnApplicationQuit",
        "OnBecameVisible", "OnBecameInvisible", "OnAnimatorIK", "OnAnimatorMove",
        "OnCollisionEnter", "OnCollisionStay", "OnCollisionExit",
        "OnCollisionEnter2D", "OnCollisionStay2D", "OnCollisionExit2D",
        "OnTriggerEnter", "OnTriggerStay", "OnTriggerExit",
        "OnTriggerEnter2D", "OnTriggerStay2D", "OnTriggerExit2D",
        "OnControllerColliderHit", "OnParticleCollision", "OnTransformParentChanged", "OnTransformChildrenChanged",
        "OnRectTransformDimensionsChange", "OnCanvasGroupChanged",
        "OnPointerClick", "OnPointerDown", "OnPointerUp", "OnPointerEnter", "OnPointerExit",
        "OnBeginDrag", "OnDrag", "OnEndDrag", "OnDrop", "OnScroll",
    };

    static readonly HashSet<string> HotLoopMessages = new(StringComparer.Ordinal)
    {
        "Update", "FixedUpdate", "LateUpdate", "OnGUI", "OnAnimatorIK",
    };

    static readonly HashSet<string> StringInvokeMethods = new(StringComparer.Ordinal)
    {
        "SendMessage", "SendMessageUpwards", "BroadcastMessage", "StartCoroutine", "StopCoroutine", "Invoke", "InvokeRepeating", "CancelInvoke", "IsInvoking",
    };

    bool TryGetIntelCacheHit(long curKey, long infoHash, string asmFilter, bool explicitBridgeFile, out ImmutableArray<IntelAsm> asms)
    {
        var fast = Volatile.Read(ref latestIntel);
        if (fast != null && fast.CtxKey == curKey && fast.InfoHash == infoHash
            && fast.AsmFilter == asmFilter && fast.ExplicitBridge == explicitBridgeFile)
        {
            asms = fast.Asms;
            return true;
        }
        lock (intelCacheLock)
        {
            for (var node = intelCacheLru.First; node != null; node = node.Next)
            {
                var hit = node.Value;
                if (hit.CtxKey == curKey && hit.InfoHash == infoHash
                    && hit.AsmFilter == asmFilter && hit.ExplicitBridge == explicitBridgeFile)
                {
                    if (node != intelCacheLru.First)
                    {
                        intelCacheLru.Remove(node);
                        intelCacheLru.AddFirst(node);
                    }
                    Volatile.Write(ref latestIntel, hit);
                    asms = hit.Asms;
                    return true;
                }
            }
        }
        asms = default;
        return false;
    }

    bool PrepareIntel(Request req, out ImmutableArray<IntelAsm> asms, out SourceScan scan)
    {
        asms = default;
        scan = null;
        bool needClientProject = !string.IsNullOrEmpty(req?.ClientProject)
            && !string.Equals(Paths.Norm(Path.GetFullPath(req.ClientProject)).TrimEnd('/'), watchedClient, StringComparison.OrdinalIgnoreCase);
        if (req.Ctx != null || needClientProject)
        {
            UnderGate(() =>
            {
                ApplyClientProject(req);
                if (req.Ctx != null) { SetCtx(req.Ctx); if (req.Domain > 0) ctxKey = req.Domain; TakeSafeBaselines(); }
            });
        }
        var curCtx = ctx;
        long curCtxKey = Interlocked.Read(ref ctxKey);
        if (curCtx == null || (req.Domain > 0 && curCtxKey != req.Domain)) return false;

        scan = ScanSources();
        string asmFilter = string.IsNullOrWhiteSpace(req.Assembly) ? "" : req.Assembly.Trim().ToLowerInvariant();
        bool filterAsm = asmFilter.Length > 0;
        bool explicitBridgeFile = !string.IsNullOrWhiteSpace(req.File) && req.File.Replace('\\', '/').Contains("/UnityLab/", StringComparison.OrdinalIgnoreCase);

        if (TryGetIntelCacheHit(curCtxKey, scan.InfoHash, asmFilter, explicitBridgeFile, out asms))
            return true;

        lock (intelBuildLock)
        {
            curCtx = ctx;
            curCtxKey = Interlocked.Read(ref ctxKey);
            if (curCtx == null || (req.Domain > 0 && curCtxKey != req.Domain)) return false;
            if (TryGetIntelCacheHit(curCtxKey, scan.InfoHash, asmFilter, explicitBridgeFile, out asms))
                return true;

            var addedByAsm = NewFilesByAssembly(scan, curCtx);
            var ordered = OrderByDeps(curCtx.Assemblies.Where(Editable));

            var built = new Dictionary<string, CSharpCompilation>(StringComparer.OrdinalIgnoreCase);
            var builder = ImmutableArray.CreateBuilder<IntelAsm>();
            lock (checkLock)
            {
                foreach (var a in ordered)
                {
                    bool isBridge = a.Name.StartsWith("UnityLab", StringComparison.OrdinalIgnoreCase) || a.Name.StartsWith("LabCode.PsdUiBridge", StringComparison.OrdinalIgnoreCase);
                    bool matchesFilter = !filterAsm || string.Equals(a.Name, req.Assembly, StringComparison.OrdinalIgnoreCase) || a.Name.Contains(req.Assembly, StringComparison.OrdinalIgnoreCase);
                    if (isBridge && !filterAsm && !explicitBridgeFile) continue;

                    var files = new List<string>(a.Sources.Count);
                    foreach (var src in a.Sources)
                        if (scan.Stat(src) != null || File.Exists(src)) files.Add(src);
                    if (addedByAsm.TryGetValue(a.Name, out var extra))
                        foreach (var ef in extra) if (!files.Contains(ef, StringComparer.OrdinalIgnoreCase)) files.Add(ef);
                    var comp = Build(a, files, built, scan, allowHybrid: false);
                    if (comp == null) continue;
                    var cst = checks[a.Name];
                    var gens = Generators(a);
                    if (gens?.Count > 0)
                    {
                        if (cst.DriverKey == GenDriverKey(a, cst) && CanReuseGenerated(cst))
                            comp = comp.AddSyntaxTrees(cst.GenTrees);
                        else
                            comp = RunGenerators(a, comp, gens, out _);
                    }
                    if (!string.IsNullOrEmpty(a.Output)) built[a.Output] = comp;
                    if (matchesFilter)
                        builder.Add(new IntelAsm(a, comp, new Dictionary<string, SyntaxTree>(cst.Trees, StringComparer.OrdinalIgnoreCase)));
                }
            }
            var arr = builder.ToImmutable();
            var entry = new IntelCacheEntry(curCtxKey, scan.InfoHash, asmFilter, explicitBridgeFile, arr);
            lock (intelCacheLock)
            {
                intelCacheLru.AddFirst(entry);
                while (intelCacheLru.Count > MaxIntelCacheSlots)
                    intelCacheLru.RemoveLast();
            }
            Volatile.Write(ref latestIntel, entry);
            asms = arr;
            return true;
        }
    }

    static string RelPath(string p) => string.IsNullOrEmpty(p) ? "" : Path.IsPathRooted(p) ? Paths.Rel(p) : p.Replace('\\', '/');

    static bool MatchesFileFilter(string path, string filter)
    {
        if (string.IsNullOrEmpty(filter)) return true;
        if (string.IsNullOrEmpty(path)) return false;
        if (string.Equals(path, filter, StringComparison.OrdinalIgnoreCase)) return true;
        string rel = RelPath(path);
        string normFilter = filter.Replace('\\', '/').TrimStart('/');
        return string.Equals(rel, normFilter, StringComparison.OrdinalIgnoreCase)
            || rel.EndsWith("/" + normFilter, StringComparison.OrdinalIgnoreCase);
    }

    static string StripGenerics(string s)
    {
        if (string.IsNullOrEmpty(s) || s.IndexOf('<') < 0) return s;
        string cur = s;
        for (int i = 0; i < 8; i++)
        {
            string next = rxGenericAngle.Replace(cur, "");
            if (next.Length == cur.Length) break;
            cur = next;
        }
        return cur;
    }

    static string MetadataTypeName(INamedTypeSymbol t)
    {
        if (t == null) return "";
        if (t.ContainingType != null) return MetadataTypeName(t.ContainingType) + "+" + t.MetadataName;
        var ns = t.ContainingNamespace;
        string nsStr = ns != null && !ns.IsGlobalNamespace ? ns.ToDisplayString() : "";
        return nsStr.Length > 0 ? nsStr + "." + t.MetadataName : t.MetadataName;
    }

    static bool MatchesBurstReachable(HashSet<string> burst, IMethodSymbol ms)
    {
        if (burst == null || burst.Count == 0 || ms == null || ms.ContainingType == null) return false;
        return burst.Contains(MetadataTypeName(ms.ContainingType) + "::" + ms.MetadataName);
    }

    static string ResolveTargetFile(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        string p = raw.Replace('\\', '/').Trim();
        if (Path.IsPathRooted(p)) return Paths.Norm(p);
        if (!string.IsNullOrEmpty(Paths.Project))
        {
            string full = Path.GetFullPath(Path.Combine(Paths.Project, p));
            if (File.Exists(full)) return Paths.Norm(full);
        }
        return p;
    }

    static string FullSymName(ISymbol s) => s.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat);

    static string CleanXmlDoc(ISymbol s)
    {
        var xml = s.GetDocumentationCommentXml();
        if (string.IsNullOrWhiteSpace(xml)) return null;
        var m = Regex.Match(xml, @"<summary>([\s\S]*?)</summary>", RegexOptions.IgnoreCase);
        string raw = m.Success ? m.Groups[1].Value : xml;
        raw = Regex.Replace(raw, @"<[^>]+>", " ");
        raw = Regex.Replace(raw, @"\s+", " ").Trim();
        if (raw.Length > 280) raw = raw[..280] + "…";
        return raw.Length > 0 ? raw : null;
    }

    static object LocInfo(Location loc)
    {
        if (loc == null || !loc.IsInSource) return null;
        var ls = loc.GetMappedLineSpan();
        var path = ls.HasMappedPath ? ls.Path : loc.SourceTree?.FilePath ?? "";
        bool gen = string.IsNullOrEmpty(path) || !File.Exists(path);
        return new
        {
            file = RelPath(path),
            line = ls.StartLinePosition.Line + 1,
            col = ls.StartLinePosition.Character + 1,
            generated = gen ? true : (bool?)null,
        };
    }

    static IEnumerable<INamedTypeSymbol> AllNamedTypes(INamespaceSymbol ns)
    {
        foreach (var t in ns.GetTypeMembers())
        {
            yield return t;
            foreach (var n in NestedTypes(t)) yield return n;
        }
        foreach (var child in ns.GetNamespaceMembers())
            foreach (var t in AllNamedTypes(child)) yield return t;
    }

    static IEnumerable<INamedTypeSymbol> NestedTypes(INamedTypeSymbol t)
    {
        foreach (var n in t.GetTypeMembers())
        {
            yield return n;
            foreach (var nn in NestedTypes(n)) yield return nn;
        }
    }

    static bool InheritsFrom(ITypeSymbol t, string fullBaseName)
    {
        for (var cur = t; cur != null; cur = cur.BaseType)
            if (cur.ToDisplayString() == fullBaseName) return true;
        return false;
    }

    static bool ImplementsInterface(ITypeSymbol t, string interfaceNameOrPrefix)
    {
        if (t == null) return false;
        foreach (var iface in t.AllInterfaces)
        {
            var full = iface.ToDisplayString();
            if (full == interfaceNameOrPrefix || iface.Name == interfaceNameOrPrefix || full.StartsWith(interfaceNameOrPrefix + "<", StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    static bool HasAttr(ISymbol s, params string[] names)
    {
        foreach (var a in s.GetAttributes())
        {
            var n = a.AttributeClass?.Name;
            if (n == null) continue;
            foreach (var want in names)
                if (n == want || n == want + "Attribute") return true;
        }
        return false;
    }

    static bool SameSymbol(ISymbol a, ISymbol b)
    {
        if (a == null || b == null) return false;
        if (SymbolEqualityComparer.Default.Equals(a, b)) return true;
        a = a.OriginalDefinition;
        b = b.OriginalDefinition;
        if (SymbolEqualityComparer.Default.Equals(a, b)) return true;
        // Cross-assembly compilation refs can yield equivalent metadata/source symbols with identical DocId
        var da = a.GetDocumentationCommentId();
        var db = b.GetDocumentationCommentId();
        return !string.IsNullOrEmpty(da) && da == db;
    }

    static List<(ISymbol sym, IntelAsm owner)> ResolveSymbols(ImmutableArray<IntelAsm> asms, Request req, int limit)
    {
        var results = new List<(ISymbol sym, IntelAsm owner, int score)>();
        var seenDoc = new HashSet<string>(StringComparer.Ordinal);
        void Add(ISymbol s, IntelAsm owner, int score)
        {
            if (s == null) return;
            string key = s.GetDocumentationCommentId() ?? (owner.Asm.Name + "|" + FullSymName(s));
            if (seenDoc.Add(key)) results.Add((s, owner, score));
        }

        // 1. Positional lookup: file + line (+ optional column)
        string fileNorm = ResolveTargetFile(req.File);
        string symQuery = req.Symbol?.Trim();
        int? targetLine = req.Line;
        int? targetCol = req.Column;
        if (string.IsNullOrEmpty(fileNorm) && !string.IsNullOrEmpty(symQuery))
        {
            var fl = rxFileLineCol.Match(symQuery);
            if (fl.Success)
            {
                fileNorm = ResolveTargetFile(fl.Groups[1].Value);
                targetLine = int.Parse(fl.Groups[2].Value);
                if (fl.Groups[3].Success) targetCol = int.Parse(fl.Groups[3].Value);
                symQuery = null;
            }
        }

        if (!string.IsNullOrEmpty(fileNorm) && targetLine is int line1 && line1 > 0)
        {
            foreach (var ia in asms)
            {
                var tree = ia.Trees.FirstOrDefault(kv =>
                    string.Equals(kv.Key, fileNorm, StringComparison.OrdinalIgnoreCase)
                    || kv.Key.EndsWith("/" + fileNorm.TrimStart('/'), StringComparison.OrdinalIgnoreCase)).Value;
                if (tree == null) continue;
                var text = tree.GetText();
                if (line1 > text.Lines.Count) continue;
                var lineSpan = text.Lines[line1 - 1];
                var root = tree.GetRoot();
                var model = ia.Comp.GetSemanticModel(tree);
                int pos = targetCol is int col1 && col1 > 0
                    ? Math.Min(lineSpan.End, lineSpan.Start + col1 - 1)
                    : lineSpan.Start + lineSpan.ToString().TakeWhile(char.IsWhiteSpace).Count();
                var tok = root.FindToken(Math.Min(pos, Math.Max(0, root.FullSpan.End - 1)));
                for (var n = tok.Parent; n != null; n = n.Parent)
                {
                    if (n is BaseFieldDeclarationSyntax bf)
                    {
                        var v = bf.Declaration?.Variables.FirstOrDefault();
                        var fdecl = v != null ? model.GetDeclaredSymbol(v) : null;
                        if (fdecl != null) { Add(fdecl, ia, 100); break; }
                    }
                    if (n is MemberDeclarationSyntax or VariableDeclaratorSyntax or ParameterSyntax)
                    {
                        var decl = model.GetDeclaredSymbol(n);
                        if (decl != null) { Add(decl, ia, 100); break; }
                    }
                    if (n is SimpleNameSyntax or MemberAccessExpressionSyntax or ObjectCreationExpressionSyntax)
                    {
                        var si = model.GetSymbolInfo(n);
                        var resolved = si.Symbol ?? si.CandidateSymbols.FirstOrDefault();
                        if (resolved != null) { Add(resolved, ia, 95); break; }
                    }
                }
            }
            if (results.Count > 0) return results.OrderByDescending(x => x.score).Take(limit).Select(x => (x.sym, x.owner)).ToList();
        }

        // 2. Name lookup: "Ns.Type.Member", "Outer+Inner.Member", "Type::Member", "Type..ctor", "Type<T>.Member", "Type", "Member"
        if (string.IsNullOrWhiteSpace(symQuery)) return new();
        string q = symQuery.Replace("::", ".").Trim();
        int paren = q.IndexOf('(');
        if (paren > 0) q = q[..paren].Trim();
        string qNoGen = StripGenerics(q);
        string qDot = qNoGen.Replace('+', '.');
        string[] parts = qDot.Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return new();
        string tail = parts[^1];
        bool wantCtor = tail is ".ctor" or "ctor";
        bool wantCctor = tail is ".cctor" or "cctor";
        int lastSep = Math.Max(qNoGen.LastIndexOf('.'), qNoGen.LastIndexOf('+'));
        // Handle "Type..ctor" where lastSep points at second '.'
        if (lastSep > 0 && qNoGen[lastSep] == '.' && qNoGen[lastSep - 1] == '.') lastSep--;
        string parentRaw = lastSep > 0 ? qNoGen[..lastSep].TrimEnd('.') : null;
        string parentPart = !string.IsNullOrEmpty(parentRaw) ? parentRaw : (parts.Length >= 2 ? string.Join(".", parts[..^1]) : null);
        string parentDot = parentPart?.Replace('+', '.');

        foreach (var ia in asms)
        {
            foreach (var t in ia.AllTypes)
            {
                if (!string.IsNullOrEmpty(fileNorm) && !t.Locations.Any(l => l.IsInSource && MatchesFileFilter(l.SourceTree?.FilePath, fileNorm)))
                    continue;
                string tFull = t.ToDisplayString();
                string tFullNoGen = t.IsGenericType ? StripGenerics(tFull) : tFull;
                string tMeta = MetadataTypeName(t);
                string tMetaNoArity = tMeta.Contains('`') ? rxMetadataArity.Replace(tMeta, "") : tMeta;
                if (string.Equals(tFull, q, StringComparison.Ordinal)
                    || string.Equals(tFullNoGen, qDot, StringComparison.Ordinal)
                    || string.Equals(tMetaNoArity, qNoGen, StringComparison.Ordinal)
                    || string.Equals(t.Name, qDot, StringComparison.Ordinal))
                    Add(t, ia, string.Equals(t.Name, qDot, StringComparison.Ordinal) && tFullNoGen != qDot ? 90 : 100);
                else if (string.Equals(t.Name, qDot, StringComparison.OrdinalIgnoreCase)
                    || tFullNoGen.EndsWith("." + qDot, StringComparison.OrdinalIgnoreCase)
                    || tMetaNoArity.EndsWith("." + qNoGen, StringComparison.OrdinalIgnoreCase)
                    || tMetaNoArity.EndsWith("+" + qNoGen, StringComparison.OrdinalIgnoreCase))
                    Add(t, ia, 80);

                bool typeMatchesParent = parentPart == null
                    || string.Equals(t.Name, parentDot, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(tFullNoGen, parentDot, StringComparison.OrdinalIgnoreCase)
                    || tFullNoGen.EndsWith("." + parentDot, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(tMetaNoArity, parentPart, StringComparison.OrdinalIgnoreCase)
                    || tMetaNoArity.EndsWith("." + parentPart, StringComparison.OrdinalIgnoreCase)
                    || tMetaNoArity.EndsWith("+" + parentPart, StringComparison.OrdinalIgnoreCase);

                if (typeMatchesParent)
                {
                    if (wantCtor)
                    {
                        foreach (var c in t.InstanceConstructors)
                            if (!c.IsImplicitlyDeclared) Add(c, ia, parentPart != null ? 98 : 70);
                    }
                    else if (wantCctor)
                    {
                        foreach (var c in t.StaticConstructors)
                            if (!c.IsImplicitlyDeclared) Add(c, ia, parentPart != null ? 98 : 70);
                    }
                    else
                    {
                        foreach (var m in t.GetMembers())
                        {
                            if (m.IsImplicitlyDeclared) continue;
                            if (m is IMethodSymbol { MethodKind: MethodKind.PropertyGet or MethodKind.PropertySet or MethodKind.EventAdd or MethodKind.EventRemove }) continue;
                            if (string.Equals(m.Name, tail, StringComparison.Ordinal))
                                Add(m, ia, parentPart != null ? 98 : 70);
                            else if (string.Equals(m.Name, tail, StringComparison.OrdinalIgnoreCase))
                                Add(m, ia, parentPart != null ? 88 : 55);
                        }
                    }
                }
            }
        }

        // Substring fallback if no exact/suffix hit
        if (results.Count == 0 && (tail.Length >= 3 || qDot.Length >= 3))
        {
            foreach (var ia in asms)
                foreach (var t in ia.AllTypes)
                {
                    if (!string.IsNullOrEmpty(fileNorm) && !t.Locations.Any(l => l.IsInSource && MatchesFileFilter(l.SourceTree?.FilePath, fileNorm)))
                        continue;
                    string tFullNoGen = t.IsGenericType ? StripGenerics(t.ToDisplayString()) : t.ToDisplayString();
                    string tMeta = MetadataTypeName(t);
                    bool parentOk = parentPart == null
                        || t.Name.Contains(parentDot, StringComparison.OrdinalIgnoreCase)
                        || tFullNoGen.Contains(parentDot, StringComparison.OrdinalIgnoreCase)
                        || tMeta.Contains(parentPart, StringComparison.OrdinalIgnoreCase);
                    if (parentPart == null && qDot.Length >= 3 && (t.Name.Contains(qDot, StringComparison.OrdinalIgnoreCase) || tMeta.Contains(qNoGen, StringComparison.OrdinalIgnoreCase)))
                        Add(t, ia, 40);
                    if (parentOk && tail.Length >= 3)
                    {
                        foreach (var m in t.GetMembers())
                            if (!m.IsImplicitlyDeclared && m.Name.Contains(tail, StringComparison.OrdinalIgnoreCase))
                                Add(m, ia, 30);
                    }
                }
        }
        return results.OrderByDescending(x => x.score).ThenBy(x => FullSymName(x.sym), StringComparer.Ordinal).Take(limit).Select(x => (x.sym, x.owner)).ToList();
    }

    // ---------- POST /sym ----------
    public object CodeSym(Request req)
    {
        var sw = Stopwatch.StartNew();
        if (!PrepareIntel(req, out var asms, out _)) return new { status = "needctx" };
        int max = Math.Clamp(req.Max ?? 10, 1, 50);
        var hits = ResolveSymbols(asms, req, max);
        if (hits.Count == 0)
            return new { ok = true, status = "ok", query = req.Symbol ?? req.File, count = 0, symbols = Array.Empty<object>(), ms = sw.ElapsedMilliseconds };
        var burst = BurstScan.Reachable(ctx.Assemblies.Where(Editable).Select(a => (a.Output, a.Stamp)));
        var allTypes = asms.SelectMany(ia => ia.AllTypes.Select(t => (t, ia))).ToList();

        var items = new List<object>();
        foreach (var (sym, owner) in hits)
        {
            var locs = sym.Locations.Select(LocInfo).Where(x => x != null).ToList();
            var attrs = sym.GetAttributes().Select(a => a.AttributeClass?.Name?.Replace("Attribute", "")).Where(n => !string.IsNullOrEmpty(n)).Distinct().ToList();
            List<object> derived = null;
            List<object> members = null;
            List<object> overrides = null;
            string baseType = null;
            List<string> interfaces = null;
            string overridden = null;
            bool isBurst = false;

            if (sym is INamedTypeSymbol nt)
            {
                baseType = nt.BaseType != null && nt.BaseType.SpecialType != SpecialType.System_Object ? nt.BaseType.ToDisplayString() : null;
                interfaces = nt.Interfaces.Select(i => i.ToDisplayString()).ToList();
                derived = new List<object>();
                foreach (var (cand, _) in allTypes)
                {
                    if (SameSymbol(cand, nt)) continue;
                    bool match = nt.TypeKind == TypeKind.Interface
                        ? cand.AllInterfaces.Any(i => SameSymbol(i, nt))
                        : cand.BaseType != null && (SameSymbol(cand.BaseType, nt) || InheritsFrom(cand.BaseType, nt.ToDisplayString()));
                    if (match)
                    {
                        derived.Add(new { name = cand.ToDisplayString(), location = LocInfo(cand.Locations.FirstOrDefault(l => l.IsInSource)) });
                        if (derived.Count >= 40) break;
                    }
                }
                members = nt.GetMembers()
                    .Where(m => !m.IsImplicitlyDeclared && !(m is IMethodSymbol { MethodKind: MethodKind.PropertyGet or MethodKind.PropertySet or MethodKind.EventAdd or MethodKind.EventRemove }))
                    .Take(50)
                    .Select(m => (object)new
                    {
                        kind = m.Kind.ToString().ToLowerInvariant(),
                        name = m.Name,
                        access = m.DeclaredAccessibility.ToString().ToLowerInvariant(),
                        signature = m.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat),
                        line = m.Locations.FirstOrDefault(l => l.IsInSource)?.GetMappedLineSpan().StartLinePosition.Line + 1,
                    }).ToList();
            }
            else if (sym is IMethodSymbol ms)
            {
                overridden = ms.OverriddenMethod != null ? FullSymName(ms.OverriddenMethod) : null;
                isBurst = HasAttr(ms, "BurstCompile") || (ms.ContainingType != null && HasAttr(ms.ContainingType, "BurstCompile")) || MatchesBurstReachable(burst, ms);
                if (ms.IsVirtual || ms.IsAbstract || ms.IsOverride)
                {
                    overrides = new List<object>();
                    foreach (var (cand, _) in allTypes)
                    {
                        foreach (var cm in cand.GetMembers(ms.Name).OfType<IMethodSymbol>())
                        {
                            for (var ov = cm.OverriddenMethod; ov != null; ov = ov.OverriddenMethod)
                                if (SameSymbol(ov, ms))
                                {
                                    overrides.Add(new { name = FullSymName(cm), location = LocInfo(cm.Locations.FirstOrDefault(l => l.IsInSource)) });
                                    break;
                                }
                        }
                        if (overrides.Count >= 30) break;
                    }
                }
            }
            else if (sym is IPropertySymbol ps)
            {
                overridden = ps.OverriddenProperty != null ? FullSymName(ps.OverriddenProperty) : null;
            }

            items.Add(new
            {
                name = sym.Name,
                fullName = FullSymName(sym),
                kind = sym.Kind.ToString().ToLowerInvariant(),
                assembly = owner.Asm.Name,
                access = sym.DeclaredAccessibility.ToString().ToLowerInvariant(),
                isStatic = sym.IsStatic ? true : (bool?)null,
                isVirtual = sym.IsVirtual ? true : (bool?)null,
                isOverride = sym.IsOverride ? true : (bool?)null,
                isAbstract = sym.IsAbstract ? true : (bool?)null,
                isBurst = isBurst ? true : (bool?)null,
                signature = sym.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat),
                doc = CleanXmlDoc(sym),
                attributes = attrs.Count > 0 ? attrs : null,
                locations = locs,
                baseType,
                interfaces = interfaces is { Count: > 0 } ? interfaces : null,
                derived = derived is { Count: > 0 } ? derived : null,
                overridden,
                overrides = overrides is { Count: > 0 } ? overrides : null,
                members,
            });
        }
        return new { ok = true, status = "ok", query = req.Symbol ?? req.File, count = items.Count, symbols = items, ms = sw.ElapsedMilliseconds };
    }

    // ---------- POST /xref ----------
    static bool IsWriteSite(SyntaxNode node)
    {
        var cur = node;
        while (cur.Parent is MemberAccessExpressionSyntax ma && ma.Name == cur) cur = ma;
        if (cur.Parent is AssignmentExpressionSyntax assign && assign.Left == cur) return true;
        if (cur.Parent is PrefixUnaryExpressionSyntax pre && pre.Kind() is SyntaxKind.PreIncrementExpression or SyntaxKind.PreDecrementExpression) return true;
        if (cur.Parent is PostfixUnaryExpressionSyntax post && post.Kind() is SyntaxKind.PostIncrementExpression or SyntaxKind.PostDecrementExpression) return true;
        if (cur.Parent is ArgumentSyntax arg && arg.RefKindKeyword.Kind() is SyntaxKind.OutKeyword or SyntaxKind.RefKeyword) return true;
        return false;
    }

    static string EnclosingMemberName(SyntaxNode node)
    {
        string member = null, type = null;
        for (var p = node.Parent; p != null; p = p.Parent)
        {
            if (member == null)
            {
                member = p switch
                {
                    MethodDeclarationSyntax m => m.Identifier.ValueText,
                    ConstructorDeclarationSyntax c => ".ctor",
                    PropertyDeclarationSyntax pr => pr.Identifier.ValueText,
                    FieldDeclarationSyntax f => f.Declaration.Variables.FirstOrDefault()?.Identifier.ValueText,
                    _ => null,
                };
            }
            if (type == null && p is BaseTypeDeclarationSyntax td)
                type = td.Identifier.ValueText;
            if (member != null && type != null) break;
        }
        return type != null ? (member != null ? type + "." + member : type) : (member ?? "<top>");
    }

    public object CodeXref(Request req)
    {
        var sw = Stopwatch.StartNew();
        if (!PrepareIntel(req, out var asms, out _)) return new { status = "needctx" };
        var targets = ResolveSymbols(asms, req, 1);
        if (targets.Count == 0)
            return new { ok = false, status = "not_found", error = "symbol not found: " + (req.Symbol ?? req.File), ms = sw.ElapsedMilliseconds };
        return CodeXrefCore(asms, targets[0].sym, targets[0].owner, Math.Clamp(req.Max ?? 100, 1, 500), sw);
    }

    object CodeXrefCore(ImmutableArray<IntelAsm> asms, ISymbol target, IntelAsm owner, int max, Stopwatch sw)
    {
        bool isCtor = target is IMethodSymbol { MethodKind: MethodKind.Constructor };
        string needle = isCtor ? target.ContainingType.Name : target.Name;
        var refs = new List<object>();
        var stringRefs = new List<object>();
        int total = 0;

        foreach (var ia in asms)
        {
            foreach (var tree in ia.Comp.SyntaxTrees)
            {
                string raw = ia.GetTreeText(tree);
                if (!isCtor && !raw.Contains(needle, StringComparison.Ordinal)) continue;
                if (isCtor && !raw.Contains(needle, StringComparison.Ordinal) && !raw.Contains("new(", StringComparison.Ordinal) && !raw.Contains("new (", StringComparison.Ordinal) && !raw.Contains("base(", StringComparison.Ordinal) && !raw.Contains("this(", StringComparison.Ordinal)) continue;
                var txt = tree.GetText();
                var root = tree.GetRoot();
                var model = ia.Comp.GetSemanticModel(tree);
                var lines = txt.Lines;
                string rel = RelPath(tree.FilePath);

                if (isCtor)
                {
                    foreach (var node in root.DescendantNodes())
                    {
                        if (node is not (ObjectCreationExpressionSyntax or ImplicitObjectCreationExpressionSyntax or ConstructorInitializerSyntax)) continue;
                        var si = model.GetSymbolInfo(node);
                        var resolved = si.Symbol ?? (si.CandidateSymbols.Length == 1 ? si.CandidateSymbols[0] : null);
                        if (resolved == null || !SameSymbol(resolved, target)) continue;
                        if (target.Locations.Any(l => l.SourceTree == tree && l.SourceSpan.IntersectsWith(node.Span))) continue;
                        total++;
                        if (refs.Count < max)
                        {
                            var ls = node.GetLocation().GetMappedLineSpan();
                            int ln = ls.StartLinePosition.Line;
                            string snippet = ln >= 0 && ln < lines.Count ? lines[ln].ToString().Trim() : "";
                            if (snippet.Length > 140) snippet = snippet[..140] + "...";
                            refs.Add(new
                            {
                                file = rel,
                                line = ln + 1,
                                col = ls.StartLinePosition.Character + 1,
                                kind = "ctor",
                                enclosing = EnclosingMemberName(node),
                                snippet,
                            });
                        }
                    }
                    continue;
                }

                foreach (var nameNode in root.DescendantNodes().OfType<SimpleNameSyntax>())
                {
                    if (!string.Equals(nameNode.Identifier.ValueText, needle, StringComparison.Ordinal)) continue;
                    var si = model.GetSymbolInfo(nameNode);
                    var resolved = si.Symbol ?? (si.CandidateSymbols.Length == 1 ? si.CandidateSymbols[0] : null);
                    if (resolved == null) continue;
                    bool matched = SameSymbol(resolved, target);
                    if (!matched && target is IMethodSymbol tms && resolved is IMethodSymbol rms)
                    {
                        for (var ov = rms.OverriddenMethod; ov != null; ov = ov.OverriddenMethod)
                            if (SameSymbol(ov, tms)) { matched = true; break; }
                    }
                    if (!matched) continue;
                    // Skip the declaration identifier itself
                    if (target.Locations.Any(l => l.SourceTree == tree && l.SourceSpan.IntersectsWith(nameNode.Span))) continue;

                    total++;
                    if (refs.Count < max)
                    {
                        var ls = nameNode.GetLocation().GetMappedLineSpan();
                        int ln = ls.StartLinePosition.Line;
                        string refKind =
                            nameNode.Parent is InvocationExpressionSyntax || (nameNode.Parent is MemberAccessExpressionSyntax m2 && m2.Name == nameNode && m2.Parent is InvocationExpressionSyntax) ? "call" :
                            nameNode.Parent is ObjectCreationExpressionSyntax ? "new" :
                            nameNode.Ancestors().OfType<InvocationExpressionSyntax>().Any(inv => inv.Expression is IdentifierNameSyntax id && id.Identifier.ValueText == "nameof") ? "nameof" :
                            target is ITypeSymbol ? "type" :
                            IsWriteSite(nameNode) ? "write" : "read";
                        refs.Add(new
                        {
                            file = rel,
                            line = ln + 1,
                            col = ls.StartLinePosition.Character + 1,
                            kind = refKind,
                            enclosing = EnclosingMemberName(nameNode),
                            snippet = ln >= 0 && ln < lines.Count ? lines[ln].ToString().Trim() : "",
                        });
                    }
                }

                // String-based Unity calls: SendMessage("Foo"), StartCoroutine("Foo"), Invoke("Foo")
                if (target is IMethodSymbol && raw.Contains("\"" + needle + "\"", StringComparison.Ordinal))
                {
                    foreach (var inv in root.DescendantNodes().OfType<InvocationExpressionSyntax>())
                    {
                        string invName = inv.Expression switch
                        {
                            IdentifierNameSyntax id => id.Identifier.ValueText,
                            MemberAccessExpressionSyntax ma => ma.Name.Identifier.ValueText,
                            _ => null,
                        };
                        if (invName == null || !StringInvokeMethods.Contains(invName)) continue;
                        var arg0 = inv.ArgumentList?.Arguments.FirstOrDefault()?.Expression;
                        if (arg0 is LiteralExpressionSyntax lit && lit.IsKind(SyntaxKind.StringLiteralExpression) && lit.Token.ValueText == needle)
                        {
                            var ls = inv.GetLocation().GetMappedLineSpan();
                            int ln = ls.StartLinePosition.Line;
                            stringRefs.Add(new
                            {
                                file = rel,
                                line = ln + 1,
                                call = invName,
                                enclosing = EnclosingMemberName(inv),
                                snippet = ln >= 0 && ln < lines.Count ? lines[ln].ToString().Trim() : "",
                            });
                        }
                    }
                }
            }
        }

        return new
        {
            ok = true,
            status = "ok",
            symbol = new
            {
                name = target.Name,
                fullName = FullSymName(target),
                kind = target.Kind.ToString().ToLowerInvariant(),
                assembly = owner.Asm.Name,
                signature = target.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat),
                location = LocInfo(target.Locations.FirstOrDefault(l => l.IsInSource)),
            },
            total,
            truncated = total > refs.Count ? true : (bool?)null,
            references = refs,
            stringCalls = stringRefs.Count > 0 ? stringRefs : null,
            ms = sw.ElapsedMilliseconds,
        };
    }

    // ---------- POST /unitymap ----------
    static bool IsUnitySerializedField(IFieldSymbol f)
    {
        if (f.IsStatic || f.IsConst || f.IsReadOnly || f.IsImplicitlyDeclared) return false;
        if (HasAttr(f, "NonSerialized")) return false;
        if (HasAttr(f, "SerializeField", "SerializeReference")) return true;
        return f.DeclaredAccessibility == Accessibility.Public;
    }

    public object CodeUnityMap(Request req)
    {
        var sw = Stopwatch.StartNew();
        if (!PrepareIntel(req, out var asms, out _)) return new { status = "needctx" };
        string kindFilter = (req.Kind ?? "all").Trim().ToLowerInvariant();
        string fileFilter = ResolveTargetFile(req.File);
        int max = Math.Clamp(req.Max ?? 200, 1, 1000);

        var monoBehaviours = new List<object>();
        var scriptableObjects = new List<object>();
        var editors = new List<object>();
        var initHooks = new List<object>();
        var burstTypes = new List<object>();

        foreach (var ia in asms)
        {
            foreach (var t in ia.AllTypes)
            {
                var loc = t.Locations.FirstOrDefault(l => l.IsInSource);
                if (loc == null) continue;
                string treePath = loc.SourceTree?.FilePath ?? "";
                if (!MatchesFileFilter(treePath, fileFilter))
                    continue;

                bool isMono = InheritsFrom(t, "UnityEngine.MonoBehaviour");
                bool isEd = !isMono && (InheritsFrom(t, "UnityEditor.Editor") || InheritsFrom(t, "UnityEditor.EditorWindow") || InheritsFrom(t, "UnityEditor.PropertyDrawer"));
                bool isSo = !isMono && !isEd && InheritsFrom(t, "UnityEngine.ScriptableObject");
                bool isBurst = HasAttr(t, "BurstCompile") || ImplementsInterface(t, "Unity.Jobs.IJob") || ImplementsInterface(t, "Unity.Jobs.IJobParallelFor") || ImplementsInterface(t, "Unity.Jobs.IJobFor");

                // InitializeOnLoad hooks
                if (HasAttr(t, "InitializeOnLoad"))
                    initHooks.Add(new { type = t.ToDisplayString(), method = ".cctor", attr = "InitializeOnLoad", file = RelPath(treePath), line = loc.GetMappedLineSpan().StartLinePosition.Line + 1 });
                foreach (var m in t.GetMembers().OfType<IMethodSymbol>())
                {
                    if (HasAttr(m, "InitializeOnLoadMethod", "RuntimeInitializeOnLoadMethod"))
                    {
                        var attr = m.GetAttributes().FirstOrDefault(a => a.AttributeClass?.Name is "InitializeOnLoadMethodAttribute" or "RuntimeInitializeOnLoadMethodAttribute");
                        string arg = attr?.ConstructorArguments.FirstOrDefault().Value?.ToString();
                        var ml = m.Locations.FirstOrDefault(l => l.IsInSource);
                        initHooks.Add(new { type = t.ToDisplayString(), method = m.Name, attr = attr?.AttributeClass?.Name?.Replace("Attribute", ""), stage = arg, file = RelPath(ml?.SourceTree?.FilePath ?? treePath), line = (ml ?? loc).GetMappedLineSpan().StartLinePosition.Line + 1 });
                    }
                }

                if (isBurst && (kindFilter is "all" or "burst"))
                {
                    var bMethods = t.GetMembers().OfType<IMethodSymbol>().Where(m => HasAttr(m, "BurstCompile") || m.Name == "Execute").Select(m => m.Name).Distinct().ToList();
                    burstTypes.Add(new { name = t.ToDisplayString(), kind = t.TypeKind.ToString().ToLowerInvariant(), assembly = ia.Asm.Name, file = RelPath(treePath), line = loc.GetMappedLineSpan().StartLinePosition.Line + 1, methods = bMethods });
                }

                if (!(isMono || isSo || isEd)) continue;
                if (isMono && kindFilter is not ("all" or "mono" or "monobehaviour")) continue;
                if (isSo && kindFilter is not ("all" or "so" or "scriptableobject")) continue;
                if (isEd && kindFilter is not ("all" or "editor")) continue;

                var messages = new List<string>();
                foreach (var m in t.GetMembers().OfType<IMethodSymbol>())
                    if (!m.IsImplicitlyDeclared && UnityLifecycleMessages.Contains(m.Name))
                        messages.Add(m.ReturnType.Name == "IEnumerator" ? m.Name + " (coroutine)" : m.Name);

                var serFields = t.GetMembers().OfType<IFieldSymbol>()
                    .Where(IsUnitySerializedField)
                    .Take(40)
                    .Select(f => f.Name + ": " + f.Type.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat) + (HasAttr(f, "SerializeReference") ? " [SerializeReference]" : ""))
                    .ToList();

                int? execOrder = null;
                var eoAttr = t.GetAttributes().FirstOrDefault(a => a.AttributeClass?.Name == "DefaultExecutionOrderAttribute");
                if (eoAttr?.ConstructorArguments.Length > 0 && eoAttr.ConstructorArguments[0].Value is int eo) execOrder = eo;

                var reqComps = t.GetAttributes()
                    .Where(a => a.AttributeClass?.Name == "RequireComponentAttribute")
                    .SelectMany(a => a.ConstructorArguments)
                    .Select(ca => (ca.Value as ITypeSymbol)?.Name)
                    .Where(n => !string.IsNullOrEmpty(n))
                    .Distinct().ToList();

                var entry = new
                {
                    name = t.Name,
                    fullName = t.ToDisplayString(),
                    assembly = ia.Asm.Name,
                    file = RelPath(treePath),
                    line = loc.GetMappedLineSpan().StartLinePosition.Line + 1,
                    executionOrder = execOrder,
                    requireComponents = reqComps.Count > 0 ? reqComps : null,
                    messages = messages.Count > 0 ? messages : null,
                    serializedFields = serFields.Count > 0 ? serFields : null,
                };
                if (isMono && monoBehaviours.Count < max) monoBehaviours.Add(entry);
                else if (isSo && scriptableObjects.Count < max) scriptableObjects.Add(entry);
                else if (isEd && editors.Count < max) editors.Add(entry);
            }
        }

        return new
        {
            ok = true,
            status = "ok",
            assemblies = asms.Select(x => x.Asm.Name).ToList(),
            monoBehaviours,
            scriptableObjects,
            editors = editors.Count > 0 ? editors : null,
            initHooks = initHooks.Count > 0 ? initHooks : null,
            burstTypes = burstTypes.Count > 0 ? burstTypes : null,
            ms = sw.ElapsedMilliseconds,
        };
    }

    // ---------- POST /impact ----------
    public object CodeImpact(Request req)
    {
        var sw = Stopwatch.StartNew();
        if (!string.IsNullOrWhiteSpace(req.Symbol) && req.Line == null && Volatile.Read(ref latestIntel) == null)
        {
            if (req.Ctx != null)
            {
                UnderGate(() =>
                {
                    ApplyClientProject(req);
                    SetCtx(req.Ctx); if (req.Domain > 0) ctxKey = req.Domain; TakeSafeBaselines();
                });
            }
            var curCtx = ctx;
            long curKey = Interlocked.Read(ref ctxKey);
            if (curCtx != null && (req.Domain <= 0 || curKey == req.Domain))
            {
                string symQ = StripGenerics(req.Symbol.Replace("::", ".").Replace('+', '.').Trim());
                int pIdx = symQ.IndexOf('(');
                if (pIdx > 0) symQ = symQ[..pIdx];
                var segs = symQ.Split('.', StringSplitOptions.RemoveEmptyEntries);
                string token = segs.Length > 0 ? segs[^1] : "";
                if (token.Length >= 2 && token is not ".ctor" and not "ctor" and not ".cctor" and not "cctor")
                {
                    string fileFilter = ResolveTargetFile(req.File);
                    bool anyHit = false;
                    var preScan = ScanSources();
                    foreach (var a in curCtx.Assemblies)
                    {
                        if (!Editable(a)) continue;
                        foreach (var src in a.Sources)
                        {
                            if (!string.IsNullOrEmpty(fileFilter) && !MatchesFileFilter(src, fileFilter)) continue;
                            if (preScan.Stat(src) == null && !File.Exists(src)) continue;
                            string text = TextOf(src);
                            if (text != null && text.Contains(token, StringComparison.OrdinalIgnoreCase)) { anyHit = true; break; }
                        }
                        if (anyHit) break;
                    }
                    if (!anyHit)
                    {
                        foreach (var kv in NewFilesByAssembly(preScan, curCtx))
                        {
                            foreach (var src in kv.Value)
                            {
                                if (!string.IsNullOrEmpty(fileFilter) && !MatchesFileFilter(src, fileFilter)) continue;
                                string text = TextOf(src);
                                if (text != null && text.Contains(token, StringComparison.OrdinalIgnoreCase)) { anyHit = true; break; }
                            }
                            if (anyHit) break;
                        }
                    }
                    if (!anyHit)
                        return new { ok = false, status = "not_found", error = "symbol not found: " + req.Symbol, ms = sw.ElapsedMilliseconds };
                }
            }
        }
        if (!PrepareIntel(req, out var asms, out var scan)) return new { status = "needctx" };
        var burst = BurstScan.Reachable(ctx.Assemblies.Where(Editable).Select(a => (a.Output, a.Stamp)));

        // If symbol or file:line specified -> pre-edit oracle on that symbol
        if (!string.IsNullOrWhiteSpace(req.Symbol) || (req.Line is int && !string.IsNullOrWhiteSpace(req.File)))
        {
            var targets = ResolveSymbols(asms, req, 1);
            if (targets.Count == 0)
                return new { ok = false, status = "not_found", error = "symbol not found: " + (req.Symbol ?? req.File), ms = sw.ElapsedMilliseconds };
            var (sym, owner) = targets[0];
            var risks = new List<string>();
            string hotPrediction = "hot_body_edit";
            string hotReason = "Method body edits can hot-patch in ~30-60 ms without domain reload.";

            if (sym is IFieldSymbol fs)
            {
                if (IsUnitySerializedField(fs))
                {
                    risks.Add("Unity serialized field: renaming breaks scene/prefab YAML unless [FormerlySerializedAs(\"" + fs.Name + "\")] is added.");
                    hotPrediction = "hot_with_notes";
                    hotReason = "Adding a serialized field hot-patches via HotFields side-table, but scene/prefab persistence requires a full compile.";
                }
                if (fs.ContainingType?.TypeKind == TypeKind.Struct)
                {
                    hotPrediction = "full_compile_required";
                    hotReason = "Changing fields of a struct alters value-type memory layout (requires full compile).";
                }
            }
            else if (sym is IMethodSymbol ms)
            {
                bool isBurst = HasAttr(ms, "BurstCompile") || (ms.ContainingType != null && HasAttr(ms.ContainingType, "BurstCompile"))
                    || MatchesBurstReachable(burst, ms);
                if (isBurst)
                {
                    hotPrediction = "full_compile_required";
                    hotReason = "Reachable from [BurstCompile] native code (requires full compile unless burstFallback is explicitly enabled).";
                    risks.Add("Burst-compiled call graph: native Burst binary ignores standard Mono detours.");
                }
                else if (UnityLifecycleMessages.Contains(ms.Name) && ms.Name is "Awake" or "Start" or "OnEnable" or "OnDisable")
                {
                    hotPrediction = "hot_with_notes";
                    hotReason = "Lifecycle message hot-patches; OnEnable/OnDisable auto re-enables live objects, Awake/Start affects newly spawned objects.";
                }
                else if (ms.IsAsync || ms.ReturnType.Name == "IEnumerator")
                {
                    hotPrediction = "hot_with_notes";
                    hotReason = "Coroutine/async body hot-patches; matching state machines detour live, structural yield/await edits apply on next start.";
                }
                if (ms.IsVirtual || ms.IsAbstract || ms.IsOverride)
                    risks.Add("Polymorphic member: signature edits impact overriding subclasses.");
            }
            else if (sym is INamedTypeSymbol nt)
            {
                if (nt.TypeKind == TypeKind.Interface)
                {
                    hotPrediction = "full_compile_required";
                    hotReason = "Interface contract changes require full compile across all implementers.";
                }
                else if (nt.TypeKind == TypeKind.Enum)
                {
                    hotPrediction = "full_compile_required";
                    hotReason = "Enum value changes are baked as IL constants in callers (requires full compile).";
                }
                else if (InheritsFrom(nt, "UnityEngine.MonoBehaviour") || InheritsFrom(nt, "UnityEngine.ScriptableObject"))
                {
                    risks.Add("Unity script asset: renaming file or class requires keeping GUID / matching filename.");
                }
            }

            // Count direct semantic xrefs (reusing already-prepared IntelSnapshot)
            var xrefRes = CodeXrefCore(asms, sym, owner, 30, sw);
            return new
            {
                ok = true,
                status = "ok",
                symbol = FullSymName(sym),
                kind = sym.Kind.ToString().ToLowerInvariant(),
                assembly = owner.Asm.Name,
                hotPatchPrediction = hotPrediction,
                hotPatchReason = hotReason,
                risks,
                xref = xrefRes,
                ms = sw.ElapsedMilliseconds,
            };
        }

        // Otherwise inspect currently modified files on disk against baselines
        var changedFiles = new List<object>();
        foreach (var a in ctx.Assemblies.Where(Editable))
        {
            var b = baselines.Peek(a);
            if (b == null) continue;
            var changed = new List<string>();
            foreach (var s in a.Sources)
            {
                var st = scan.Stat(s);
                if (st == null) continue;
                if (b.Files.TryGetValue(s, out var bs) && st.Value.mtime != bs.Mtime)
                {
                    var oldTxt = Baselines.TextOf(bs, s, out var curTxt);
                    if (oldTxt != null && (curTxt ?? TextOf(s)) != oldTxt) changed.Add(s);
                }
            }
            foreach (var f in changed)
            {
                bool bodyOnly = BodyOnly(a, b, f);
                changedFiles.Add(new
                {
                    file = RelPath(f),
                    assembly = a.Name,
                    bodyOnly,
                    hotPatchPrediction = bodyOnly ? "hot_body_edit" : "hot_or_partial",
                });
            }
        }
        return new
        {
            ok = true,
            status = "ok",
            changedFiles,
            prediction = changedFiles.Count == 0 ? "no_changes" : "analyzed",
            ms = sw.ElapsedMilliseconds,
        };
    }

    // ---------- POST /audit ----------
    static bool IsBlittableFieldType(ITypeSymbol t, HashSet<ITypeSymbol> visited = null, int depth = 0)
    {
        if (t == null || depth > 16) return false;
        if (t.SpecialType is SpecialType.System_Byte or SpecialType.System_SByte or SpecialType.System_Int16 or SpecialType.System_UInt16
            or SpecialType.System_Int32 or SpecialType.System_UInt32 or SpecialType.System_Int64 or SpecialType.System_UInt64
            or SpecialType.System_Single or SpecialType.System_Double or SpecialType.System_IntPtr or SpecialType.System_UIntPtr)
            return true;
        if (t.TypeKind == TypeKind.Enum || t.TypeKind == TypeKind.Pointer) return true;
        if (t.SpecialType == SpecialType.System_Boolean || t.IsReferenceType) return false;
        if (t is INamedTypeSymbol nt && nt.TypeKind == TypeKind.Struct)
        {
            // NativeArray<T>, NativeList<T>, Unity.Mathematics.*, UnityEngine.Vector* are Burst-safe unmanaged structs
            string ns = nt.ContainingNamespace?.ToDisplayString() ?? "";
            if (ns.StartsWith("Unity.Collections", StringComparison.Ordinal) || ns.StartsWith("Unity.Mathematics", StringComparison.Ordinal) || ns == "UnityEngine")
                return true;
            visited ??= new HashSet<ITypeSymbol>(SymbolEqualityComparer.Default);
            if (!visited.Add(nt)) return false; // cyclic struct (CS0523)
            try
            {
                foreach (var f in nt.GetMembers().OfType<IFieldSymbol>())
                    if (!f.IsStatic && !IsBlittableFieldType(f.Type, visited, depth + 1)) return false;
                return true;
            }
            finally { visited.Remove(nt); }
        }
        return false;
    }

    public object CodeAudit(Request req)
    {
        var sw = Stopwatch.StartNew();
        if (!PrepareIntel(req, out var asms, out _)) return new { status = "needctx" };
        string normMode = NormalizeAnalyze(req.Kind ?? req.Analyze ?? "perf");
        if (normMode == "none") normMode = "perf";
        int max = Math.Clamp(req.Max ?? 100, 1, 500);
        string fileFilter = ResolveTargetFile(req.File);

        var findings = new List<object>();
        var bundle = GetBundle(normMode);
        using var cts = new CancellationTokenSource(4000);
        bool timedOut = false;

        foreach (var ia in asms)
        {
            if (findings.Count >= max) break;
            var targetTrees = ia.Trees.Values.Where(t => MatchesFileFilter(t.FilePath, fileFilter)).ToList();

            // 1. Microsoft.Unity.Analyzers (all 36 bug + perf rules via cached CompilationWithAnalyzers)
            if (bundle != null && !bundle.Analyzers.IsEmpty && targetTrees.Count > 0 && !timedOut)
            {
                try
                {
                    var cwa = GetOrCreateCwa(ia.Comp, normMode, bundle);
                    foreach (var tree in targetTrees)
                    {
                        if (findings.Count >= max) break;
                        cts.Token.ThrowIfCancellationRequested();
                        var diags = RunOnTree(cwa, ia.Comp, tree, null, bundle.GroupByRule, cts.Token);
                        foreach (var d in diags)
                        {
                            if (findings.Count >= max) break;
                            var span = d.Location.GetMappedLineSpan();
                            findings.Add(new
                            {
                                id = d.Id,
                                group = bundle.GroupByRule.GetValueOrDefault(d.Id, "bug"),
                                file = RelPath(span.HasMappedPath ? span.Path : tree.FilePath),
                                line = span.StartLinePosition.Line + 1,
                                col = span.StartLinePosition.Character + 1,
                                message = d.GetMessage(),
                            });
                        }
                    }
                }
                catch (OperationCanceledException) { timedOut = true; }
            }

            // 2. Custom semantic Unity hazards (Burst blittability, FastPlay mutable statics, hot-loop allocations)
            if (!timedOut && findings.Count < max)
            {
                try
                {
                    foreach (var tree in targetTrees)
                    {
                        if (findings.Count >= max) break;
                        cts.Token.ThrowIfCancellationRequested();
                        var root = tree.GetRoot(cts.Token);
                        var model = ia.Comp.GetSemanticModel(tree);
                        string rel = RelPath(tree.FilePath);

                        foreach (var td in root.DescendantNodes().OfType<TypeDeclarationSyntax>())
                        {
                            if (findings.Count >= max) break;
                            cts.Token.ThrowIfCancellationRequested();
                            var sym = model.GetDeclaredSymbol(td, cts.Token);
                            if (sym == null) continue;

                            // UL001: Burst/Job non-blittable fields
                            bool isBurstStruct = sym.TypeKind == TypeKind.Struct && (HasAttr(sym, "BurstCompile") || ImplementsInterface(sym, "Unity.Jobs.IJob") || ImplementsInterface(sym, "Unity.Jobs.IJobParallelFor") || ImplementsInterface(sym, "Unity.Jobs.IJobFor"));
                            if (isBurstStruct)
                            {
                                foreach (var f in sym.GetMembers().OfType<IFieldSymbol>())
                                {
                                    if (findings.Count >= max) break;
                                    if (f.IsStatic || f.IsConst || IsBlittableFieldType(f.Type)) continue;
                                    var fl = f.Locations.FirstOrDefault(l => l.SourceTree == tree);
                                    if (fl == null) continue;
                                    findings.Add(new
                                    {
                                        id = "UL001", group = "burst", file = rel,
                                        line = fl.GetMappedLineSpan().StartLinePosition.Line + 1, col = fl.GetMappedLineSpan().StartLinePosition.Character + 1,
                                        message = $"Non-blittable field '{f.Name}' ({f.Type.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)}) inside Burst/Job struct '{sym.Name}'.",
                                    });
                                }
                            }

                            // UL002: Mutable static fields on MonoBehaviour/ScriptableObject without [RuntimeInitializeOnLoadMethod]
                            if (findings.Count < max && (InheritsFrom(sym, "UnityEngine.MonoBehaviour") || InheritsFrom(sym, "UnityEngine.ScriptableObject")))
                            {
                                bool hasRuntimeReset = sym.GetMembers().OfType<IMethodSymbol>().Any(m => HasAttr(m, "RuntimeInitializeOnLoadMethod"));
                                if (!hasRuntimeReset)
                                {
                                    foreach (var f in sym.GetMembers().OfType<IFieldSymbol>())
                                    {
                                        if (findings.Count >= max) break;
                                        if (!f.IsStatic || f.IsConst || f.IsReadOnly || f.IsImplicitlyDeclared) continue;
                                        var fl = f.Locations.FirstOrDefault(l => l.SourceTree == tree);
                                        if (fl == null) continue;
                                        findings.Add(new
                                        {
                                            id = "UL002", group = "fastplay", file = rel,
                                            line = fl.GetMappedLineSpan().StartLinePosition.Line + 1, col = fl.GetMappedLineSpan().StartLinePosition.Character + 1,
                                            message = $"Mutable static field '{sym.Name}.{f.Name}' persists across Fast Play (Enter Play Mode without Domain Reload); reset in [RuntimeInitializeOnLoadMethod].",
                                        });
                                    }
                                }
                            }
                        }

                        // UL003: Expensive calls inside Update/FixedUpdate/LateUpdate/OnGUI
                        foreach (var md in root.DescendantNodes().OfType<MethodDeclarationSyntax>())
                        {
                            if (findings.Count >= max) break;
                            cts.Token.ThrowIfCancellationRequested();
                            if (!HotLoopMessages.Contains(md.Identifier.ValueText)) continue;
                            var ms = model.GetDeclaredSymbol(md, cts.Token);
                            if (ms?.ContainingType == null || !InheritsFrom(ms.ContainingType, "UnityEngine.MonoBehaviour")) continue;
                            foreach (var inv in md.DescendantNodes().OfType<InvocationExpressionSyntax>())
                            {
                                if (findings.Count >= max) break;
                                cts.Token.ThrowIfCancellationRequested();
                                var targetSym = model.GetSymbolInfo(inv, cts.Token).Symbol as IMethodSymbol;
                                if (targetSym == null) continue;
                                string mn = targetSym.Name;
                                if (mn is "Find" or "FindGameObjectWithTag" or "FindGameObjectsWithTag" or "FindObjectOfType" or "FindObjectsOfType" or "FindFirstObjectByType" or "FindObjectsByType" or "GetComponent" or "GetComponents" or "GetComponentInChildren" or "GetComponentsInChildren")
                                {
                                    string ownerType = targetSym.ContainingType?.Name ?? "";
                                    if (ownerType is "GameObject" or "Object" or "Component" or "MonoBehaviour" or "Transform")
                                    {
                                        var ls = inv.GetLocation().GetMappedLineSpan();
                                        findings.Add(new
                                        {
                                            id = "UL003", group = "perf", file = rel,
                                            line = ls.StartLinePosition.Line + 1, col = ls.StartLinePosition.Character + 1,
                                            message = $"Per-frame call '{ownerType}.{mn}' inside {ms.ContainingType.Name}.{md.Identifier.ValueText}(); cache the reference in Awake/Start.",
                                        });
                                    }
                                }
                            }
                        }
                    }
                }
                catch (OperationCanceledException) { timedOut = true; }
            }
        }

        return new
        {
            ok = true,
            status = "ok",
            mode = normMode,
            count = findings.Count,
            timedOut = timedOut ? true : (bool?)null,
            findings,
            ms = sw.ElapsedMilliseconds,
        };
    }
}
