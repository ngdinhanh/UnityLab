// Hàm của Unity object mà scene / prefab / asset có thể gọi THEO TÊN: UnityEvent lưu (m_MethodName: X), AnimationEvent (functionName: X trong
// .anim / .controller / model .meta), và PlayerInput chế độ SendMessages / BroadcastMessages (m_NotificationBehavior: 0/1 + action trong .inputactions).
// E1 + E2 (REVIEW-3): Quét đúng MỘT lượt mỗi bản vá cho cả tập tên theo danh sách đuôi cho phép, lấy giờ ghi + cỡ trực tiếp lúc liệt kê thư mục,
// chỉ đọc .meta của model 3D, và lưu bộ nhớ đệm ra đĩa (_savedcalls.json) để không phải đọc lại hàng nghìn asset khi daemon khởi động lại.
using System.Buffers;
using System.Collections.Concurrent;
using System.IO.Enumeration;
using System.Text;
using System.Text.Json;

namespace HotPatch;

sealed partial class Patcher
{
    static readonly HashSet<string> AssetExt = new(StringComparer.OrdinalIgnoreCase)
        { ".unity", ".prefab", ".asset", ".anim", ".controller", ".overrideController", ".playable" };
    static readonly HashSet<string> ModelInnerExt = new(StringComparer.OrdinalIgnoreCase)
        { ".fbx", ".obj", ".dae", ".blend", ".max", ".ma", ".mb", ".3ds", ".dxf", ".c4d", ".lxo", ".skp", ".jas" };

    internal sealed class AssetScanResult
    {
        public Dictionary<string, string> SavedWhere = new(StringComparer.Ordinal);
        public bool HasPlayerInputSendBroadcast;
        public Dictionary<string, string> InputActionWhere = new(StringComparer.OrdinalIgnoreCase);
        public string UnresolvedActionAssetWhere;
        public int BinaryAssetCount;
        public string FirstBinaryAsset;
        public string ScanError;
    }

    sealed class CachedAssetEntry
    {
        public long MtimeTicks;
        public long Length;
        public int Kind; // 1 = YAML asset, 2 = model .meta, 3 = .inputactions
        public HashSet<string> Names = new(StringComparer.Ordinal);
        public bool HasPlayerInputSendBroadcast;
        public bool IsBinary;
        public HashSet<string> ActionGuids = new(StringComparer.OrdinalIgnoreCase);
    }

    readonly object savedCallsLock = new();
    bool savedCallsLoaded;
    readonly Dictionary<string, CachedAssetEntry> savedCalls = new(StringComparer.OrdinalIgnoreCase);

    static string SavedCallsCacheFile => Path.Combine(Paths.Data, "hotpatch-base", "_savedcalls.json");

    // 0 = bỏ qua; 1 = YAML asset (.unity, .prefab, .anim...); 2 = .meta của model 3D; 3 = .inputactions
    internal static int ClassifySavedCallAsset(ReadOnlySpan<char> fileName)
    {
        var ext = Path.GetExtension(fileName);
        if (ext.IsEmpty) return 0;
        if (ext.Equals(".meta", StringComparison.OrdinalIgnoreCase))
        {
            var withoutMeta = fileName[..^5];
            var innerExt = Path.GetExtension(withoutMeta);
            return !innerExt.IsEmpty && ModelInnerExt.Contains(innerExt.ToString()) ? 2 : 0;
        }
        if (ext.Equals(".inputactions", StringComparison.OrdinalIgnoreCase)) return 3;
        return AssetExt.Contains(ext.ToString()) ? 1 : 0;
    }

    void EnsureSavedCallsLoadedLocked()
    {
        if (savedCallsLoaded || string.IsNullOrEmpty(Paths.Data)) return;
        savedCallsLoaded = true;
        try
        {
            var f = SavedCallsCacheFile;
            if (!File.Exists(f)) return;
            using var doc = JsonDocument.Parse(Shared.ReadAllText(f));
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return;
            if (!doc.RootElement.TryGetProperty("v", out var vv) || vv.ValueKind != JsonValueKind.Number || !vv.TryGetInt32(out int ver) || ver != 2) return;
            if (!doc.RootElement.TryGetProperty("files", out var filesObj) || filesObj.ValueKind != JsonValueKind.Object) return;
            foreach (var prop in filesObj.EnumerateObject())
            {
                if (prop.Value.ValueKind != JsonValueKind.Object) continue;
                var el = prop.Value;
                var entry = new CachedAssetEntry
                {
                    MtimeTicks = el.TryGetProperty("m", out var mv) && mv.ValueKind == JsonValueKind.Number && mv.TryGetInt64(out var mt) ? mt : 0,
                    Length = el.TryGetProperty("l", out var lv) && lv.ValueKind == JsonValueKind.Number && lv.TryGetInt64(out var ln) ? ln : -1,
                    Kind = el.TryGetProperty("k", out var kv) && kv.ValueKind == JsonValueKind.Number && kv.TryGetInt32(out var kd) ? kd : 1,
                    HasPlayerInputSendBroadcast = el.TryGetProperty("pi", out var pv) && pv.ValueKind == JsonValueKind.True,
                    IsBinary = el.TryGetProperty("bin", out var bv) && bv.ValueKind == JsonValueKind.True,
                };
                if (el.TryGetProperty("n", out var nv) && nv.ValueKind == JsonValueKind.Array)
                    foreach (var item in nv.EnumerateArray())
                        if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } s)
                            entry.Names.Add(s);
                if (el.TryGetProperty("ag", out var agv) && agv.ValueKind == JsonValueKind.Array)
                    foreach (var item in agv.EnumerateArray())
                        if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } g)
                            entry.ActionGuids.Add(g);
                savedCalls[prop.Name] = entry;
            }
        }
        catch (Exception ex) { Log.Swallow("SavedCalls.LoadCache", ex); /* bộ nhớ đệm hỏng: quét lại từ đĩa */ }
    }

    void SaveSavedCallsCacheLocked()
    {
        if (string.IsNullOrEmpty(Paths.Data)) return;
        try
        {
            var f = SavedCallsCacheFile;
            Directory.CreateDirectory(Path.GetDirectoryName(f));
            using var ms = new MemoryStream();
            using (var w = new Utf8JsonWriter(ms))
            {
                w.WriteStartObject();
                w.WriteNumber("v", 2);
                w.WritePropertyName("files");
                w.WriteStartObject();
                foreach (var (path, e) in savedCalls)
                {
                    w.WritePropertyName(path);
                    w.WriteStartObject();
                    w.WriteNumber("m", e.MtimeTicks);
                    w.WriteNumber("l", e.Length);
                    w.WriteNumber("k", e.Kind);
                    if (e.HasPlayerInputSendBroadcast) w.WriteBoolean("pi", true);
                    if (e.IsBinary) w.WriteBoolean("bin", true);
                    if (e.Names.Count > 0)
                    {
                        w.WritePropertyName("n");
                        w.WriteStartArray();
                        foreach (var n in e.Names) w.WriteStringValue(n);
                        w.WriteEndArray();
                    }
                    if (e.ActionGuids.Count > 0)
                    {
                        w.WritePropertyName("ag");
                        w.WriteStartArray();
                        foreach (var g in e.ActionGuids) w.WriteStringValue(g);
                        w.WriteEndArray();
                    }
                    w.WriteEndObject();
                }
                w.WriteEndObject();
                w.WriteEndObject();
            }
            File.WriteAllBytes(f + ".tmp", ms.ToArray());
            File.Move(f + ".tmp", f, true);
        }
        catch (Exception ex) { Log.Swallow("SavedCalls.SaveCache", ex); }
    }

    static string SanitizeInputActionName(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var sb = new StringBuilder(raw.Length);
        foreach (char ch in raw)
            if (char.IsLetterOrDigit(ch) || ch == '_') sb.Append(ch);
        return sb.Length > 0 ? sb.ToString() : null;
    }

    static void ExtractInputActions(string jsonText, HashSet<string> into)
    {
        using var doc = JsonDocument.Parse(jsonText);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object) return;
        static void ReadActionsArray(JsonElement arr, HashSet<string> set)
        {
            if (arr.ValueKind != JsonValueKind.Array) return;
            foreach (var act in arr.EnumerateArray())
            {
                if (act.ValueKind != JsonValueKind.Object) continue;
                if (!act.TryGetProperty("name", out var nv) || nv.ValueKind != JsonValueKind.String) continue;
                var raw = nv.GetString();
                if (string.IsNullOrWhiteSpace(raw)) continue;
                set.Add(raw.Trim());
                if (SanitizeInputActionName(raw) is string clean) set.Add(clean);
            }
        }
        if (root.TryGetProperty("maps", out var maps) && maps.ValueKind == JsonValueKind.Array)
            foreach (var map in maps.EnumerateArray())
                if (map.ValueKind == JsonValueKind.Object && map.TryGetProperty("actions", out var acts))
                    ReadActionsArray(acts, into);
        if (root.TryGetProperty("actions", out var rootActs))
            ReadActionsArray(rootActs, into);
    }

    static bool IsAsciiIdentStart(byte b) => (uint)(b - 'A') <= 25u || (uint)(b - 'a') <= 25u || b == (byte)'_';
    static bool IsAsciiIdentPart(byte b) => IsAsciiIdentStart(b) || (uint)(b - '0') <= 9u;

    static void ScanUtf8Key(ReadOnlySpan<byte> buf, ReadOnlySpan<byte> key, HashSet<string> into)
    {
        int offset = 0;
        while (offset < buf.Length)
        {
            int idx = buf[offset..].IndexOf(key);
            if (idx < 0) break;
            int pos = offset + idx;
            bool wordBoundary = pos == 0 || !IsAsciiIdentPart(buf[pos - 1]);
            int p = pos + key.Length;
            if (wordBoundary)
            {
                while (p < buf.Length && (buf[p] == (byte)' ' || buf[p] == (byte)'\t')) p++;
                if (p < buf.Length && IsAsciiIdentStart(buf[p]))
                {
                    int start = p;
                    p++;
                    while (p < buf.Length && IsAsciiIdentPart(buf[p])) p++;
                    into.Add(Encoding.ASCII.GetString(buf.Slice(start, p - start)));
                }
            }
            offset = pos + key.Length;
        }
    }

    static bool HasSendOrBroadcastBehavior(ReadOnlySpan<byte> buf)
    {
        ReadOnlySpan<byte> key = "m_NotificationBehavior:"u8;
        int offset = 0;
        while (offset < buf.Length)
        {
            int idx = buf[offset..].IndexOf(key);
            if (idx < 0) return false;
            int pos = offset + idx;
            if (pos == 0 || !IsAsciiIdentPart(buf[pos - 1]))
            {
                int p = pos + key.Length;
                while (p < buf.Length && (buf[p] == (byte)' ' || buf[p] == (byte)'\t')) p++;
                if (p < buf.Length && (buf[p] == (byte)'0' || buf[p] == (byte)'1')
                    && (p + 1 >= buf.Length || !IsAsciiIdentPart(buf[p + 1])))
                    return true;
            }
            offset = pos + key.Length;
        }
        return false;
    }

    static bool IsHexByte(byte b) => (uint)(b - '0') <= 9u || (uint)(b - 'a') <= 5u || (uint)(b - 'A') <= 5u;

    static void ScanActionGuids(ReadOnlySpan<byte> buf, HashSet<string> into)
    {
        ReadOnlySpan<byte> key = "m_Actions:"u8;
        ReadOnlySpan<byte> guidKey = "guid:"u8;
        int offset = 0;
        while (offset < buf.Length)
        {
            int idx = buf[offset..].IndexOf(key);
            if (idx < 0) break;
            int pos = offset + idx;
            if (pos == 0 || !IsAsciiIdentPart(buf[pos - 1]))
            {
                int lineEnd = pos + key.Length;
                while (lineEnd < buf.Length && buf[lineEnd] != (byte)'\n' && buf[lineEnd] != (byte)'\r') lineEnd++;
                var line = buf.Slice(pos + key.Length, lineEnd - (pos + key.Length));
                int gIdx = line.IndexOf(guidKey);
                if (gIdx >= 0)
                {
                    int gp = gIdx + guidKey.Length;
                    while (gp < line.Length && (line[gp] == (byte)' ' || line[gp] == (byte)'\t')) gp++;
                    int gs = gp;
                    while (gp < line.Length && IsHexByte(line[gp])) gp++;
                    if (gp - gs == 32) into.Add(Encoding.ASCII.GetString(line.Slice(gs, 32)));
                }
            }
            offset = pos + key.Length;
        }
    }

    static string ReadMetaGuid(string assetPath)
    {
        var meta = assetPath + ".meta";
        try
        {
            if (!File.Exists(meta)) return null;
            foreach (var line in Shared.ReadAllLines(meta))
            {
                var t = line.AsSpan().TrimStart();
                if (!t.StartsWith("guid:", StringComparison.Ordinal)) continue;
                var rest = t[5..].Trim();
                if (rest.Length >= 32)
                {
                    var cand = rest[..32];
                    bool ok = true;
                    foreach (char c in cand) if (!Uri.IsHexDigit(c)) { ok = false; break; }
                    if (ok) return cand.ToString();
                }
            }
        }
        catch (Exception ex) { Log.Swallow("SavedCalls.ExtractGuid", ex); }
        return null;
    }

    static (CachedAssetEntry entry, string error) ParseUncachedAsset(string f, long mt, long len, int kind, bool explicitRoot)
    {
        var next = new CachedAssetEntry { MtimeTicks = mt, Length = len, Kind = kind };
        string Rel() => explicitRoot ? f : Paths.Rel(f);
        if (kind == 3)
        {
            try
            {
                using var fs3 = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var sr3 = new StreamReader(fs3, Encoding.UTF8);
                var json = sr3.ReadToEnd();
                if (!string.IsNullOrWhiteSpace(json)) ExtractInputActions(json, next.Names);
                return (next, null);
            }
            catch (Exception ex)
            {
                return (null, $"{Rel()} could not be read ({ex.Message})");
            }
        }
        bool checkPlayerInput = kind == 1 && (f.EndsWith(".unity", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase));
        const int WindowSize = 262144;
        const int Overlap = 160;
        byte[] rented = null;
        try
        {
            using var fs = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 16384, FileOptions.SequentialScan);
            if (len <= 0) return (next, null);
            int bufCap = (int)Math.Min(Math.Max(len, 64L), WindowSize);
            rented = ArrayPool<byte>.Shared.Rent(bufCap);
            int totalInBuf = 0;
            bool firstChunk = true;
            bool sawBehavior01 = false;
            bool sawPlayerInputHint = false;
            var foundGuids = checkPlayerInput ? new HashSet<string>(StringComparer.OrdinalIgnoreCase) : null;
            while (true)
            {
                bool eof = false;
                while (totalInBuf < bufCap)
                {
                    int read = fs.Read(rented, totalInBuf, bufCap - totalInBuf);
                    if (read <= 0) { eof = true; break; }
                    totalInBuf += read;
                }
                if (totalInBuf == 0) break;
                int validLen = totalInBuf;
                var fullSpan = rented.AsSpan(0, validLen);
                if (firstChunk)
                {
                    firstChunk = false;
                    if (kind == 1 && (validLen < 5 || fullSpan[0] != (byte)'%' || fullSpan[1] != (byte)'Y' || fullSpan[2] != (byte)'A' || fullSpan[3] != (byte)'M' || fullSpan[4] != (byte)'L'))
                    {
                        if (fullSpan.Slice(0, Math.Min(validLen, 64)).IndexOf((byte)0) >= 0) next.IsBinary = true;
                        return (next, null);
                    }
                }
                // Khi chưa hết file, cắt ở dấu xuống dòng cuối cùng để không cắt đôi tên hàm hoặc quét trùng phần rìa
                int scanLen = validLen;
                if (!eof)
                {
                    int lastNl = fullSpan.LastIndexOf((byte)'\n');
                    if (lastNl >= 0) scanLen = lastNl + 1;
                    else if (validLen > Overlap) scanLen = validLen - Overlap;
                }
                var span = fullSpan.Slice(0, scanLen);
                ScanUtf8Key(span, "m_MethodName:"u8, next.Names);
                ScanUtf8Key(span, "functionName:"u8, next.Names);
                if (checkPlayerInput)
                {
                    if (!sawBehavior01 && HasSendOrBroadcastBehavior(span)) sawBehavior01 = true;
                    if (!sawPlayerInputHint && (span.IndexOf("m_Actions"u8) >= 0 || span.IndexOf("m_DefaultActionMap"u8) >= 0
                                               || span.IndexOf("PlayerInput"u8) >= 0 || span.IndexOf("m_JoinBehavior"u8) >= 0 || span.IndexOf("m_PlayerPrefab"u8) >= 0))
                        sawPlayerInputHint = true;
                    ScanActionGuids(span, foundGuids);
                }
                if (eof) break;
                int carry = validLen - scanLen;
                if (carry > 0) fullSpan.Slice(scanLen, carry).CopyTo(rented);
                totalInBuf = carry;
            }
            if (sawBehavior01 && sawPlayerInputHint)
            {
                next.HasPlayerInputSendBroadcast = true;
                if (foundGuids != null)
                    foreach (var g in foundGuids) next.ActionGuids.Add(g);
            }
            return (next, null);
        }
        catch (Exception ex)
        {
            return (null, $"{Rel()} could not be read ({ex.Message})");
        }
        finally
        {
            if (rented != null) ArrayPool<byte>.Shared.Return(rented);
        }
    }

    // Quét một lượt duy nhất trên các thư mục nguồn (hoặc danh sách roots truyền vào khi đo hiệu năng) cho toàn bộ tập tên cần kiểm và PlayerInput
    internal AssetScanResult ScanAssetBindings(HashSet<string> wantSavedNames, bool needPlayerInput, IReadOnlyList<string> explicitRoots = null)
    {
        var res = new AssetScanResult();
        if ((wantSavedNames == null || wantSavedNames.Count == 0) && !needPlayerInput)
            return res;

        var roots = explicitRoots ?? (ctx != null ? SourceRoots() : new List<string> { Path.Combine(Paths.Project, "Assets") });
        if (roots.Count == 0 || !roots.Any(Directory.Exists))
        {
            res.ScanError = "(project assets could not be read)";
            return res;
        }

        lock (savedCallsLock)
        {
            EnsureSavedCallsLoadedLocked();
            bool cacheDirty = false;
            var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var diskItems = new List<(string path, long mt, long len, int kind)>();
            var toParse = new List<(string path, long mt, long len, int kind)>();
            var opts = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = 0 };
            bool isExplicit = explicitRoots != null;

            try
            {
                foreach (var root in roots)
                {
                    if (!Directory.Exists(root)) continue;
                    var entries = new FileSystemEnumerable<(string path, DateTime mtime, long len, int kind)>(root,
                        (ref FileSystemEntry e) => (e.ToFullPath(), e.LastWriteTimeUtc.UtcDateTime, e.Length, ClassifySavedCallAsset(e.FileName)),
                        opts)
                    {
                        ShouldIncludePredicate = (ref FileSystemEntry e) => !e.IsDirectory && !e.FileName.StartsWith(".") && ClassifySavedCallAsset(e.FileName) != 0,
                        ShouldRecursePredicate = (ref FileSystemEntry e) => !e.FileName.StartsWith(".") && !e.FileName.EndsWith("~"),
                    };

                    foreach (var (f, mtime, len, kind) in entries)
                    {
                        if (kind == 3 && !needPlayerInput) continue;
                        if (!seenPaths.Add(f)) continue;
                        long mt = mtime.Ticks;
                        diskItems.Add((f, mt, len, kind));
                        if (!savedCalls.TryGetValue(f, out var ce) || ce.MtimeTicks != mt || ce.Length != len || ce.Kind != kind)
                            toParse.Add((f, mt, len, kind));
                    }
                }

                string firstReadError = null;
                if (toParse.Count > 0)
                {
                    if (toParse.Count == 1)
                    {
                        var it = toParse[0];
                        var (parsed1, err1) = ParseUncachedAsset(it.path, it.mt, it.len, it.kind, isExplicit);
                        if (err1 != null) firstReadError = err1;
                        else if (parsed1 != null)
                        {
                            savedCalls[it.path] = parsed1;
                            cacheDirty = true;
                        }
                    }
                    else
                    {
                        var parsedBag = new ConcurrentBag<(string path, CachedAssetEntry entry, string err)>();
                        Parallel.ForEach(toParse, it =>
                        {
                            var (parsed, err) = ParseUncachedAsset(it.path, it.mt, it.len, it.kind, isExplicit);
                            parsedBag.Add((it.path, parsed, err));
                        });
                        foreach (var (p, entry, err) in parsedBag)
                        {
                            if (err != null) firstReadError ??= err;
                            else if (entry != null)
                            {
                                savedCalls[p] = entry;
                                cacheDirty = true;
                            }
                        }
                    }
                }
                if (firstReadError != null)
                {
                    if (cacheDirty) SaveSavedCallsCacheLocked();
                    res.ScanError = "asset " + firstReadError;
                    return res;
                }

                var knownActionGuids = needPlayerInput ? new HashSet<string>(StringComparer.OrdinalIgnoreCase) : null;
                var pendingReferencedGuids = needPlayerInput ? new List<(string rel, string guid)>() : null;

                foreach (var (f, _, _, kind) in diskItems)
                {
                    if (!savedCalls.TryGetValue(f, out var ce)) continue;
                    string rel = isExplicit ? f : Paths.Rel(f);
                    if (kind == 3)
                    {
                        if (needPlayerInput)
                        {
                            if (ReadMetaGuid(f) is string mg) knownActionGuids.Add(mg);
                            foreach (var act in ce.Names)
                                res.InputActionWhere.TryAdd(act, rel);
                        }
                    }
                    else
                    {
                        if (ce.IsBinary)
                        {
                            res.BinaryAssetCount++;
                            res.FirstBinaryAsset ??= rel;
                        }
                        if (ce.HasPlayerInputSendBroadcast)
                        {
                            res.HasPlayerInputSendBroadcast = true;
                            if (needPlayerInput && ce.ActionGuids.Count > 0)
                                foreach (var g in ce.ActionGuids)
                                    pendingReferencedGuids.Add((rel, g));
                        }
                        if (wantSavedNames != null && wantSavedNames.Count > 0 && ce.Names.Count > 0)
                        {
                            foreach (var wn in wantSavedNames)
                                if (!res.SavedWhere.ContainsKey(wn) && ce.Names.Contains(wn))
                                    res.SavedWhere[wn] = rel;
                        }
                    }
                }

                if (needPlayerInput && pendingReferencedGuids.Count > 0)
                {
                    foreach (var (rel, g) in pendingReferencedGuids)
                        if (!knownActionGuids.Contains(g))
                        {
                            res.UnresolvedActionAssetWhere = $"{rel} (guid {g})";
                            break;
                        }
                }
            }
            catch (Exception ex)
            {
                res.ScanError = "(assets could not be scanned: " + ex.Message + ")";
                return res;
            }

            foreach (var dead in savedCalls.Keys.Where(k => !seenPaths.Contains(k) && (needPlayerInput || !k.EndsWith(".inputactions", StringComparison.OrdinalIgnoreCase))).ToList())
            {
                savedCalls.Remove(dead);
                cacheDirty = true;
            }
            if (cacheDirty) SaveSavedCallsCacheLocked();
        }
        return res;
    }
}
