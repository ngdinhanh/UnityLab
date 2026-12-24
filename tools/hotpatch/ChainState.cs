// Quản lý chuỗi thế hệ bền vững qua các lần khởi động lại daemon (C1), kiểm tra / phát adapter khi khóa slot biến mất (C3),
// và đối chiếu ngữ nghĩa khi phần đầu tệp (using / extern / #define / #undef) thay đổi hoặc thành viên chuyển tệp partial (C4, M1, L1).
using System.Text;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Emit;
using Microsoft.CodeAnalysis.Operations;
using Microsoft.CodeAnalysis.Text;

namespace HotPatch;

internal sealed class StoredSlot
{
    public string Key { get; set; }
    public string Display { get; set; }
    public string TypeName { get; set; }
    public string MethodName { get; set; }
    public bool IsStatic { get; set; }
    public string ReturnType { get; set; }
    public List<string> ParamTypes { get; set; } = new();
    public bool Escaped { get; set; }
    public SyntaxNode DeclNode { get; set; }
    public string DocId { get; set; }
}

sealed partial class Patcher
{
    const long SeqReserveBatch = 600_000_000L; // 10 phút theo ms * 1000: không ghi đĩa trên đường nhanh sửa thân / eval (E3)
    const int OrderReserveBatch = 1024;

    readonly object chainLock = new();
    bool chainLoaded;
    string chainReadError;
    bool chainSaveDirty;
    string lastChainSaveError;
    long nextChainSaveRetryTick;
    long reservedSeqUntil;
    int patchOrder;
    int reservedOrderUntil;
    int lastChainOrder;
    Dictionary<string, List<StoredSlot>> activeChainSlots = new(StringComparer.OrdinalIgnoreCase);
    Dictionary<string, List<StoredSlot>> revertChainAdapters = new(StringComparer.OrdinalIgnoreCase);

    static string ChainStateFile => Path.Combine(Paths.Data, "hotpatch-base", "_chain.json");
    static string SavedHotPatchDir => Path.Combine(Paths.Base != null ? Path.Combine(Paths.Base, "Library", "UnityLab") : Paths.Data, "hotpatch");
    static string SavedScriptAsmDir => Path.Combine(Paths.Base ?? Paths.Project, "Library", "ScriptAssemblies");
    static string AsmStampKey(AsmInfo a) => a.Name + "|" + a.Stamp;

    static void ParseSavedPatchId(string id, out int chainOrd, out int ord)
    {
        chainOrd = 0;
        ord = 0;
        if (string.IsNullOrEmpty(id)) return;
        int dash = id.LastIndexOf('-');
        if (dash < 0 || !int.TryParse(id[(dash + 1)..], out ord)) { ord = 0; return; }
        string prefix = id[..dash];
        int cIdx = prefix.LastIndexOf("-c", StringComparison.Ordinal);
        if (cIdx >= 0 && int.TryParse(prefix[(cIdx + 2)..], out var parsedChain))
            chainOrd = parsedChain;
    }

    static string FormatPatchIdWithChain(string id, int chainOrd)
    {
        if (string.IsNullOrEmpty(id)) return id;
        int dash = id.LastIndexOf('-');
        if (dash < 0 || !int.TryParse(id[(dash + 1)..], out _)) return id;
        string orderPart = id[(dash + 1)..];
        string prefix = id[..dash];
        int cIdx = prefix.LastIndexOf("-c", StringComparison.Ordinal);
        if (cIdx >= 0 && prefix[(cIdx + 2)..].All(char.IsDigit) && prefix.Length > cIdx + 2)
            prefix = prefix[..cIdx];
        return chainOrd > 0 ? $"{prefix}-c{chainOrd}-{orderPart}" : $"{prefix}-{orderPart}";
    }

    (int maxChainOrd, int maxOrd, int count) InspectSavedPatchesOnDisk()
    {
        int maxChainOrd = 0, maxOrd = 0, count = 0;
        try
        {
            var dir = SavedHotPatchDir;
            if (!Directory.Exists(dir)) return (0, 0, 0);
            var asmDir = SavedScriptAsmDir;
            foreach (var f in Directory.GetFiles(dir, "*.json"))
            {
                try
                {
                    using var doc = JsonDocument.Parse(Shared.ReadAllText(f));
                    var root = doc.RootElement;
                    if (root.ValueKind != JsonValueKind.Object) continue;
                    string asmName = root.TryGetProperty("assembly", out var av) && av.ValueKind == JsonValueKind.String ? av.GetString() : null;
                    string stamp = root.TryGetProperty("stamp", out var sv) && sv.ValueKind == JsonValueKind.String ? sv.GetString() : null;
                    if (string.IsNullOrEmpty(asmName) || string.IsNullOrEmpty(stamp)) continue;
                    string id = root.TryGetProperty("id", out var iv) && iv.ValueKind == JsonValueKind.String ? iv.GetString() : null;
                    // Lab: thư mục bản vá lưu là của chung mọi phiên; chỉ đếm bản vá của phiên này (id bắt đầu bằng tag phiên)
                    if (!string.IsNullOrEmpty(Paths.Tag) && (id == null || !id.StartsWith(Paths.Tag, StringComparison.Ordinal))) continue;
                    var ctxAsm = ctx?.Assemblies.FirstOrDefault(a => string.Equals(a.Name, asmName, StringComparison.OrdinalIgnoreCase));
                    string dllPath = ctxAsm?.Output ?? Path.Combine(asmDir, asmName + ".dll");
                    if (!File.Exists(dllPath)) continue;
                    string liveStamp = ctxAsm?.Stamp ?? File.GetLastWriteTimeUtc(dllPath).Ticks.ToString();
                    if (liveStamp != stamp) continue;
                    count++;
                    ParseSavedPatchId(id, out int cOrd, out int ord);
                    if (cOrd > maxChainOrd) maxChainOrd = cOrd;
                    if (ord > maxOrd) maxOrd = ord;
                }
                catch (Exception ex) { Log.Swallow("ChainState.InspectPatchJson", ex); }
            }
        }
        catch (Exception ex) { Log.Swallow("ChainState.InspectSavedPatches", ex); }
        return (maxChainOrd, maxOrd, count);
    }

    bool HasSavedPatchesOnDisk() => InspectSavedPatchesOnDisk().count > 0;

    // Đọc/ghi _chain.json qua JsonDocument / Utf8JsonWriter thay vì phản chiếu DTO để an toàn tuyệt đối dưới bản build rối mã (Obfuscar)
    static Dictionary<string, List<StoredSlot>> ReadSlotDict(JsonElement root, string propName)
    {
        var res = new Dictionary<string, List<StoredSlot>>(StringComparer.OrdinalIgnoreCase);
        if (!root.TryGetProperty(propName, out var obj) || obj.ValueKind != JsonValueKind.Object) return res;
        foreach (var prop in obj.EnumerateObject())
        {
            if (prop.Value.ValueKind != JsonValueKind.Array) continue;
            var list = new List<StoredSlot>();
            foreach (var el in prop.Value.EnumerateArray())
            {
                if (el.ValueKind != JsonValueKind.Object) continue;
                var slot = new StoredSlot
                {
                    Key = el.TryGetProperty("key", out var kv) && kv.ValueKind == JsonValueKind.String ? kv.GetString() ?? "" : "",
                    Display = el.TryGetProperty("display", out var dv) && dv.ValueKind == JsonValueKind.String ? dv.GetString() ?? "" : "",
                    TypeName = el.TryGetProperty("typeName", out var tv) && tv.ValueKind == JsonValueKind.String ? tv.GetString() ?? "" : "",
                    MethodName = el.TryGetProperty("methodName", out var mv) && mv.ValueKind == JsonValueKind.String ? tvMethod(mv) : "",
                    IsStatic = el.TryGetProperty("isStatic", out var sv) && sv.ValueKind == JsonValueKind.True,
                    ReturnType = el.TryGetProperty("returnType", out var rv) && rv.ValueKind == JsonValueKind.String ? rv.GetString() ?? "" : "",
                    Escaped = !el.TryGetProperty("escaped", out var ev) || ev.ValueKind == JsonValueKind.True,
                };
                if (el.TryGetProperty("paramTypes", out var pv) && pv.ValueKind == JsonValueKind.Array)
                    foreach (var p in pv.EnumerateArray())
                        if (p.ValueKind == JsonValueKind.String) slot.ParamTypes.Add(p.GetString() ?? "");
                list.Add(slot);
            }
            res[prop.Name] = list;
        }
        return res;
        static string tvMethod(JsonElement e) => e.GetString() ?? "";
    }

    static void WriteSlotDict(Utf8JsonWriter w, string propName, Dictionary<string, List<StoredSlot>> dict)
    {
        w.WritePropertyName(propName);
        w.WriteStartObject();
        if (dict != null)
        {
            foreach (var (k, list) in dict)
            {
                w.WritePropertyName(k);
                w.WriteStartArray();
                if (list != null)
                {
                    foreach (var s in list)
                    {
                        w.WriteStartObject();
                        w.WriteString("key", s.Key ?? "");
                        w.WriteString("display", s.Display ?? "");
                        w.WriteString("typeName", s.TypeName ?? "");
                        w.WriteString("methodName", s.MethodName ?? "");
                        w.WriteBoolean("isStatic", s.IsStatic);
                        w.WriteString("returnType", s.ReturnType ?? "");
                        w.WriteBoolean("escaped", s.Escaped);
                        w.WritePropertyName("paramTypes");
                        w.WriteStartArray();
                        if (s.ParamTypes != null)
                            foreach (var pt in s.ParamTypes) w.WriteStringValue(pt ?? "");
                        w.WriteEndArray();
                        w.WriteEndObject();
                    }
                }
                w.WriteEndArray();
            }
        }
        w.WriteEndObject();
    }

    void EnsureChainLoaded()
    {
        if (chainLoaded) return;
        chainLoaded = true;
        long nowSeq = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() * 1000L;
        long diskSeq = 0;
        int diskOrder = 0;
        int diskChainOrder = 0;
        try
        {
            var f = ChainStateFile;
            if (File.Exists(f))
            {
                using var doc = JsonDocument.Parse(Shared.ReadAllText(f));
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                    throw new InvalidDataException("root JSON value is not an object");
                if (root.TryGetProperty("lastSeq", out var ls) && ls.ValueKind == JsonValueKind.Number) ls.TryGetInt64(out diskSeq);
                if (root.TryGetProperty("lastOrder", out var lo) && lo.ValueKind == JsonValueKind.Number) lo.TryGetInt32(out diskOrder);
                if (root.TryGetProperty("chainOrder", out var co) && co.ValueKind == JsonValueKind.Number) co.TryGetInt32(out diskChainOrder);
                activeChainSlots = ReadSlotDict(root, "activeSlots");
                revertChainAdapters = ReadSlotDict(root, "revertAdapters");
            }
        }
        catch (Exception ex)
        {
            chainReadError = $"could not read persisted hot-patch chain state (_chain.json: {ex.Message})";
            Log.Write("chain state load failed: " + ex.Message);
        }
        var (unityChainOrd, unityOrd, unitySavedCount) = InspectSavedPatchesOnDisk();
        // Chỉ chiều nguy hiểm: Unity đang chạy bản vá có chain mới hơn bản đã lưu (lần ghi chain bị mất). Bản vá của main (không có -c)
        // hay chain trên đĩa mới hơn Unity (Unity chưa áp) không làm sai hành vi; lastOrder chỉ dùng để chọn số thứ tự kế tiếp.
        if (chainReadError == null && unitySavedCount > 0 && unityChainOrd > diskChainOrder)
        {
            chainReadError = $"persisted hot-patch chain state (_chain.json chainOrder={diskChainOrder}, lastOrder={diskOrder}) is out of sync with Unity's applied hot patch (chainOrder={unityChainOrd}, order={unityOrd})";
            Log.Write("chain state out of sync with Unity saved patches: " + chainReadError);
        }
        seq = Math.Max(diskSeq, nowSeq);
        reservedSeqUntil = diskSeq;
        int startOrder = Math.Max(diskOrder, unityOrd);
        patchOrder = startOrder >= 1_000_000_000 ? 0 : Math.Max(0, startOrder);
        reservedOrderUntil = diskOrder >= 1_000_000_000 ? 0 : Math.Max(0, diskOrder);
        lastChainOrder = Math.Max(0, diskChainOrder);
    }

    internal bool NeedsChainHealthOnRevert()
    {
        lock (chainLock)
        {
            EnsureChainLoaded();
            if (chainReadError != null) return true;
            if (ctx == null) return activeChainSlots.Count > 0 || revertChainAdapters.Count > 0;
            foreach (var a in ctx.Assemblies.Where(Editable))
            {
                var sk = AsmStampKey(a);
                if (activeChainSlots.TryGetValue(sk, out var s) && s.Count > 0) return true;
                if (revertChainAdapters.TryGetValue(sk, out var r) && r.Count > 0) return true;
            }
            return false;
        }
    }

    internal void CheckChainStateHealthy(string context)
    {
        lock (chainLock)
        {
            EnsureChainLoaded();
            if (chainReadError != null)
                throw new UnsupportedException($"{context}, and {chainReadError}: needs a full compile");
            if (chainSaveDirty)
            {
                SaveChainStateLocked();
                if (chainSaveDirty)
                {
                    nextChainSaveRetryTick = Environment.TickCount64 + 5000;
                    throw new UnsupportedException($"{context}, and {lastChainSaveError}: needs a full compile");
                }
            }
        }
    }

    // Bộ đếm thế hệ đơn điệu toàn cục (không quay lại số nhỏ hơn khi daemon khởi động lại giữa phiên Unity / lab)
    internal long NextGen()
    {
        lock (chainLock)
        {
            EnsureChainLoaded();
            long nowSeq = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() * 1000L;
            seq = Math.Max(seq + 1, nowSeq);
            if (seq > reservedSeqUntil)
            {
                reservedSeqUntil = seq + SeqReserveBatch;
                SaveChainStateLocked();
            }
            return seq;
        }
    }

    // Số thứ tự kiểu int cho AsmPatch.Id (tương thích int.TryParse của HotPatch.PatchOrder phía bridge Unity khi nạp lại domain)
    internal int NextPatchOrder()
    {
        lock (chainLock)
        {
            EnsureChainLoaded();
            if (patchOrder >= 1_000_000_000) { patchOrder = 0; reservedOrderUntil = 0; }
            patchOrder++;
            if (patchOrder > reservedOrderUntil)
            {
                reservedOrderUntil = patchOrder + OrderReserveBatch;
                SaveChainStateLocked();
            }
            return patchOrder;
        }
    }

    public void FlushChainState()
    {
        lock (chainLock)
        {
            if (!chainLoaded) return;
            reservedSeqUntil = Math.Max(reservedSeqUntil, seq);
            reservedOrderUntil = Math.Max(reservedOrderUntil, patchOrder);
            SaveChainStateLocked();
        }
    }

    void SaveChainStateLocked(bool clearError = false)
    {
        try
        {
            var f = ChainStateFile;
            Directory.CreateDirectory(Path.GetDirectoryName(f));
            using var ms = new MemoryStream();
            using (var w = new Utf8JsonWriter(ms))
            {
                w.WriteStartObject();
                w.WriteNumber("lastSeq", Math.Max(reservedSeqUntil, seq));
                w.WriteNumber("lastOrder", Math.Max(reservedOrderUntil, patchOrder));
                w.WriteNumber("chainOrder", lastChainOrder);
                WriteSlotDict(w, "activeSlots", activeChainSlots);
                WriteSlotDict(w, "revertAdapters", revertChainAdapters);
                w.WriteEndObject();
            }
            File.WriteAllBytes(f + ".tmp", ms.ToArray());
            File.Move(f + ".tmp", f, true);
            chainSaveDirty = false;
            lastChainSaveError = null;
            nextChainSaveRetryTick = 0;
            if (clearError) chainReadError = null;
        }
        catch (Exception ex)
        {
            chainSaveDirty = true;
            lastChainSaveError = $"could not save hot-patch chain state (_chain.json: {ex.Message})";
            Log.Write("chain state save failed: " + ex.Message);
        }
    }

    // Lệnh reset tường minh do đường NeedsReload của client gọi sau khi đã xóa bản vá lưu trên đĩa (G1: không bao giờ xóa chainReadError tại đây)
    public object ResetChainSlots()
    {
        lock (chainLock)
        {
            EnsureChainLoaded();
            bool had = activeChainSlots.Count > 0 || revertChainAdapters.Count > 0 || lastChainOrder != 0;
            activeChainSlots.Clear();
            revertChainAdapters.Clear();
            lastChainOrder = 0;
            if (had || chainSaveDirty)
                SaveChainStateLocked(clearError: false);
        }
        return new { ok = true };
    }

    void PruneChainState(bool clearAllWhenNoPatches = false, bool resetErrorOnFullCompile = false)
    {
        if (ctx == null) return;
        lock (chainLock)
        {
            EnsureChainLoaded();
            bool dirty = false;
            if (clearAllWhenNoPatches)
            {
                if (activeChainSlots.Count > 0 || revertChainAdapters.Count > 0 || lastChainOrder != 0)
                {
                    activeChainSlots.Clear();
                    revertChainAdapters.Clear();
                    lastChainOrder = 0;
                    dirty = true;
                }
            }
            else
            {
                var liveKeys = ctx.Assemblies.Where(Editable).Select(AsmStampKey).ToHashSet(StringComparer.OrdinalIgnoreCase);
                foreach (var k in activeChainSlots.Keys.Where(k => !liveKeys.Contains(k)).ToList())
                {
                    activeChainSlots.Remove(k);
                    dirty = true;
                }
                foreach (var k in revertChainAdapters.Keys.Where(k => !liveKeys.Contains(k)).ToList())
                {
                    revertChainAdapters.Remove(k);
                    dirty = true;
                }
                // Không đặt lastChainOrder về 0 ở đây: bản vá của assembly khác còn sống vẫn mang -cN, về 0 thì lần khởi động sau báo lệch sai
            }
            if (dirty || chainSaveDirty || resetErrorOnFullCompile && chainReadError != null)
                SaveChainStateLocked(clearError: resetErrorOnFullCompile);
        }
    }

    List<StoredSlot> GetActiveSlots(AsmInfo asm)
    {
        lock (chainLock)
        {
            EnsureChainLoaded();
            return activeChainSlots.TryGetValue(AsmStampKey(asm), out var list) ? list.ToList() : new List<StoredSlot>();
        }
    }

    List<StoredSlot> GetRevertAdapters(AsmInfo asm)
    {
        lock (chainLock)
        {
            EnsureChainLoaded();
            return revertChainAdapters.TryGetValue(AsmStampKey(asm), out var list) ? list.ToList() : new List<StoredSlot>();
        }
    }

    static bool StoredSlotsEqual(List<StoredSlot> a, List<StoredSlot> b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a == null || b == null || a.Count != b.Count) return false;
        for (int i = 0; i < a.Count; i++)
        {
            var x = a[i];
            var y = b[i];
            if (x.Key != y.Key || x.Display != y.Display || x.TypeName != y.TypeName || x.MethodName != y.MethodName
                || x.IsStatic != y.IsStatic || x.ReturnType != y.ReturnType || x.Escaped != y.Escaped
                || !x.ParamTypes.SequenceEqual(y.ParamTypes, StringComparer.Ordinal))
                return false;
        }
        return true;
    }

    bool WouldMutateChainLocked(PatchResult r)
    {
        if (r.CommittedSlots != null)
        {
            foreach (var (sk, slots) in r.CommittedSlots)
            {
                if (slots == null || slots.Count == 0)
                {
                    if (activeChainSlots.ContainsKey(sk)) return true;
                }
                else if (!activeChainSlots.TryGetValue(sk, out var prev) || !StoredSlotsEqual(prev, slots))
                {
                    return true;
                }
            }
        }
        if (r.RevertedSlotAsms != null)
        {
            foreach (var (sk, adapters) in r.RevertedSlotAsms)
            {
                if (activeChainSlots.ContainsKey(sk)) return true;
                if (adapters is { Count: > 0 })
                {
                    if (!revertChainAdapters.TryGetValue(sk, out var cur)) return true;
                    if (adapters.Any(ad => !cur.Any(x => x.Key == ad.Key))) return true;
                }
            }
        }
        return false;
    }

    static int MaxPatchOrderOf(List<AsmPatch> patches)
    {
        if (patches == null) return 0;
        int max = 0;
        foreach (var p in patches)
        {
            ParseSavedPatchId(p.Id, out _, out int ord);
            if (ord > max) max = ord;
        }
        return max;
    }

    internal void PrepareChainPatchIds(PatchResult r)
    {
        if (r == null || r.Status != "patch" || r.Ephemeral || r.Patches == null || r.Patches.Count == 0) return;
        lock (chainLock)
        {
            EnsureChainLoaded();
            int maxOrd = MaxPatchOrderOf(r.Patches);
            int targetChainOrd = WouldMutateChainLocked(r) ? (maxOrd > 0 ? maxOrd : lastChainOrder + 1) : lastChainOrder;
            foreach (var p in r.Patches) p.Id = FormatPatchIdWithChain(p.Id, targetChainOrd);
        }
    }

    void CommitChainResult(PatchResult r)
    {
        if (r == null || (r.Status != "patch" && !r.DirectPush) || r.Ephemeral) return;
        if (r.CommittedSlots == null && r.RevertedSlotAsms == null && !chainSaveDirty && lastChainOrder == 0) return;
        lock (chainLock)
        {
            EnsureChainLoaded();
            bool dirty = false;
            if (r.CommittedSlots != null)
            {
                foreach (var (sk, slots) in r.CommittedSlots)
                {
                    if (slots == null || slots.Count == 0)
                    {
                        if (activeChainSlots.Remove(sk)) dirty = true;
                    }
                    else if (!activeChainSlots.TryGetValue(sk, out var prev) || !StoredSlotsEqual(prev, slots))
                    {
                        activeChainSlots[sk] = slots;
                        dirty = true;
                    }
                }
            }
            if (r.RevertedSlotAsms != null)
            {
                foreach (var (sk, adapters) in r.RevertedSlotAsms)
                {
                    if (activeChainSlots.Remove(sk)) dirty = true;
                    if (adapters is { Count: > 0 })
                    {
                        if (!revertChainAdapters.TryGetValue(sk, out var cur)) revertChainAdapters[sk] = cur = new List<StoredSlot>();
                        foreach (var ad in adapters)
                            if (!cur.Any(x => x.Key == ad.Key)) { cur.Add(ad); dirty = true; }
                    }
                }
            }
            if (dirty)
            {
                int maxOrd = MaxPatchOrderOf(r.Patches);
                if (r.Patches == null || r.Patches.Count == 0)
                    lastChainOrder = activeChainSlots.Count == 0 && revertChainAdapters.Count == 0 ? 0 : ++patchOrder;
                else
                    lastChainOrder = maxOrd > 0 ? maxOrd : ++patchOrder;
            }
            if (r.Patches is { Count: > 0 })
                foreach (var p in r.Patches) p.Id = FormatPatchIdWithChain(p.Id, lastChainOrder);

            if (dirty)
            {
                reservedSeqUntil = Math.Max(reservedSeqUntil, seq + SeqReserveBatch);
                bool firstFail = nextChainSaveRetryTick == 0;
                SaveChainStateLocked();
                if (chainSaveDirty && firstFail)
                {
                    Thread.Sleep(15);
                    SaveChainStateLocked();
                }
                if (chainSaveDirty)
                    nextChainSaveRetryTick = Environment.TickCount64 + 5000;
            }
            else if (chainSaveDirty && Environment.TickCount64 >= nextChainSaveRetryTick)
            {
                SaveChainStateLocked();
                if (chainSaveDirty)
                    nextChainSaveRetryTick = Environment.TickCount64 + 5000;
            }

            if (chainSaveDirty && lastChainSaveError != null)
            {
                var warn = $"{lastChainSaveError}; further declaration hot-patches will require a full compile until _chain.json can be saved";
                r.Notes ??= new List<string>();
                if (!r.Notes.Contains(warn)) r.Notes.Add(warn);
            }
        }
    }

    // Sinh class __LabAdapters chuyển tiếp các slot cũ (đã thoát ra ngoài wrapper) về điểm vào gốc trong DLL; không dựng được thì từ chối (D1, E4)
    static string BuildBaselineAdapters(CSharpCompilation dllComp, IEnumerable<StoredSlot> slots,
        out List<(string slotKey, string holderFq, string implName)> adapterSlots, out List<StoredSlot> adaptable,
        IReadOnlyCollection<(Change change, SyntaxTree newTree)> removed = null)
    {
        adapterSlots = new();
        adaptable = new();
        var distinct = slots.GroupBy(x => x.Key).Select(g => g.First()).ToList();
        if (distinct.Count == 0) return null;
        var sb = new StringBuilder();
        sb.AppendLine("internal static class __LabAdapters {");
        int idx = 0;
        static string FQ(ITypeSymbol t) => t.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        static string Esc(string n) => SyntaxFacts.GetKeywordKind(n) != SyntaxKind.None ? "@" + n : n;
        foreach (var s in distinct)
        {
            if (removed != null && removed.Any(x => !x.change.Thunked && x.change.TypeName == s.TypeName
                && (x.change.Name == s.MethodName || x.change.PropName != null && (s.MethodName == "get_" + x.change.PropName || s.MethodName == "set_" + x.change.PropName))))
                throw new UnsupportedException($"removed / changed {s.Display} while wrappers from an earlier hot patch still forward to it: needs a full compile");

            var dllType = dllComp.GetTypeByMetadataName(s.TypeName);
            if (dllType == null || dllType.IsValueType || Holder.HiddenType(dllType))
                throw new UnsupportedException($"reverted / changed {s.Display} while wrappers from an earlier hot patch may still call it, and type {s.TypeName} cannot forward to the baseline DLL: needs a full compile");

            var target = dllType.GetMembers(s.MethodName).OfType<IMethodSymbol>().FirstOrDefault(m =>
                m.MethodKind is MethodKind.Ordinary or MethodKind.PropertyGet or MethodKind.PropertySet
                && (m.MethodKind == MethodKind.Ordinary || m.AssociatedSymbol is IPropertySymbol ap && !ap.IsIndexer)
                && m.Arity == 0 && !m.ReturnsByRef && !m.ReturnsByRefReadonly && m.ExplicitInterfaceImplementations.IsEmpty
                && (m.IsStatic || !s.IsStatic)
                && m.Parameters.Length == s.ParamTypes.Count
                && m.Parameters.All(p => p.RefKind == RefKind.None && !Holder.HiddenType(p.Type))
                && m.Parameters.Select(p => FQ(p.Type)).SequenceEqual(s.ParamTypes));
            if (target == null)
                throw new UnsupportedException($"reverted / changed {s.Display} while wrappers from an earlier hot patch may still call its {(s.IsStatic ? "static" : "instance")} signature, which has no compatible baseline method: needs a full compile");

            string targetRet = target.ReturnsVoid ? "void" : FQ(target.ReturnType);
            if (s.ReturnType != "void" && targetRet != s.ReturnType)
                throw new UnsupportedException($"reverted / changed {s.Display} (return type {s.ReturnType} -> baseline {targetRet}) while wrappers from an earlier hot patch may still expect {s.ReturnType}: needs a full compile");
            if (s.ReturnType == "void" && !target.ReturnsVoid && (target.ReturnType.IsRefLikeType || target.ReturnType.TypeKind == TypeKind.Pointer))
                throw new UnsupportedException($"reverted / changed {s.Display}: baseline return type cannot be discarded in an adapter: needs a full compile");

            string fn = "__adapt_" + idx++;
            string ownerFq = FQ(dllType);
            var declPs = new List<string>();
            var callPs = new List<string>();
            if (!s.IsStatic) declPs.Add(ownerFq + " @this");
            for (int i = 0; i < s.ParamTypes.Count; i++)
            {
                declPs.Add(s.ParamTypes[i] + " __p" + i);
                callPs.Add("__p" + i);
            }
            string recv = target.IsStatic ? ownerFq : "@this";
            string invokeExpr;
            if (target.MethodKind == MethodKind.PropertyGet && target.AssociatedSymbol is IPropertySymbol gp)
                invokeExpr = $"{recv}.{Esc(gp.Name)}";
            else if (target.MethodKind == MethodKind.PropertySet && target.AssociatedSymbol is IPropertySymbol sp && callPs.Count == 1)
                invokeExpr = $"{recv}.{Esc(sp.Name)} = {callPs[0]}";
            else
                invokeExpr = $"{recv}.{Esc(target.Name)}({string.Join(", ", callPs)})";

            string body = s.ReturnType == "void" ? $"{{ {invokeExpr}; }}" : $"{{ return {invokeExpr}; }}";
            sb.AppendLine($"    internal static {s.ReturnType} {fn}({string.Join(", ", declPs)}) {body}");
            adapterSlots.Add((s.Key, "global::__LabAdapters", fn));
            adaptable.Add(s);
        }
        sb.AppendLine("}");
        return sb.ToString();
    }

    // Khi một assembly quay hoàn toàn về bản gốc trên đĩa nhưng trước đó đã phát slot nối thế hệ thoát ra ngoài: phát bản vá rỗng Methods=[] kèm adapter
    AsmPatch BuildRevertAdapterPatch(AsmInfo asm, List<StoredSlot> prevEscaped, out List<StoredSlot> keptAdapters,
        IReadOnlyCollection<(Change change, SyntaxTree newTree)> removed = null)
    {
        keptAdapters = new();
        CheckChainStateHealthy($"reverting hot-patched declarations in {asm.Name}");
        var prevRevert = GetRevertAdapters(asm);
        var allCandidates = prevEscaped.Concat(prevRevert).GroupBy(x => x.Key).Select(g => g.First()).ToList();
        if (allCandidates.Count == 0) return null;
        var baseTemplate = Template(asm);
        var adapterCode = BuildBaselineAdapters(baseTemplate, allCandidates, out var adapterSlots, out keptAdapters, removed);
        if (adapterCode == null || adapterSlots.Count == 0) return null;

        long curSeq = NextGen();
        string chainPrefix = $"LabCodeHotPatch_{Paths.Tag}{asm.Name.Replace('.', '_')}_";
        string name = chainPrefix + curSeq;
        var parse = ParseOptions(asm);
        string src = Holder.BuildChainTree(chainPrefix, curSeq, adapterSlots, adapterCode);
        var tree = CSharpSyntaxTree.ParseText(SourceText.From(src, Encoding.UTF8), parse, $"hotpatch_{curSeq}_revert_chain.cs");
        var comp = baseTemplate.AddSyntaxTrees(tree).WithAssemblyName(name);
        using var pe = new MemoryStream();
        using var pdb = new MemoryStream();
        var emit = comp.Emit(pe, pdb, options: new EmitOptions(debugInformationFormat: DebugInformationFormat.PortablePdb));
        if (!emit.Success)
            throw new UnsupportedException($"reverted / changed {allCandidates[0].Display}, and compiling the baseline adapter failed: needs a full compile");
        byte[] peArr = pe.ToArray(), pdbArr = pdb.ToArray();
        return new AsmPatch
        {
            Id = $"{Paths.Tag}{asm.Name}-{NextPatchOrder()}", Assembly = asm.Name, Stamp = asm.Stamp,
            Dll = Convert.ToBase64String(peArr), Pdb = Convert.ToBase64String(pdbArr),
            DllBytes = peArr, PdbBytes = pdbArr,
            Methods = new List<PatchMethod>(),
        };
    }

    // ---------- C4, M1, L1: Phần đầu tệp (using / extern / #define / #undef) & đối chiếu ngữ nghĩa thành viên ----------

    // #define / #undef chỉ hợp lệ trước token đầu tiên của tệp (CS1032): chỉ đi qua LeadingTrivia của token đầu (E3)
    static SyntaxTriviaList LeadingFileTrivia(SyntaxNode root) =>
        root == null ? default : root.GetFirstToken(includeZeroWidth: true).LeadingTrivia;

    internal static string ActiveDirectivesText(SyntaxNode root)
    {
        if (root == null) return "";
        var sb = new StringBuilder();
        foreach (var tr in LeadingFileTrivia(root))
        {
            if (!tr.HasStructure) continue;
            switch (tr.GetStructure())
            {
                case DefineDirectiveTriviaSyntax def when def.IsActive:
                    sb.Append("#define ").AppendLine(def.Name.ValueText);
                    break;
                case UndefDirectiveTriviaSyntax und when und.IsActive:
                    sb.Append("#undef ").AppendLine(und.Name.ValueText);
                    break;
            }
        }
        return sb.ToString();
    }

    internal static string FileHeaderKey(SyntaxNode root)
    {
        if (root == null) return "";
        var sb = new StringBuilder();
        foreach (var tr in LeadingFileTrivia(root))
        {
            if (!tr.HasStructure) continue;
            switch (tr.GetStructure())
            {
                case DefineDirectiveTriviaSyntax def when def.IsActive:
                    sb.Append("+D:").Append(def.Name.ValueText).Append('\n');
                    break;
                case UndefDirectiveTriviaSyntax und when und.IsActive:
                    sb.Append("-D:").Append(und.Name.ValueText).Append('\n');
                    break;
            }
        }
        if (root is CompilationUnitSyntax cu)
        {
            foreach (var e in cu.Externs) sb.Append("E:").Append(NormTokens(e)).Append('\n');
            foreach (var u in cu.Usings) sb.Append("U:").Append(NormTokens(u)).Append('\n');
            AppendNamespaceHeaders(cu.Members, sb);
        }
        return sb.ToString();
    }

    static void AppendNamespaceHeaders(SyntaxList<MemberDeclarationSyntax> members, StringBuilder sb)
    {
        foreach (var m in members)
        {
            if (m is not BaseNamespaceDeclarationSyntax ns) continue;
            sb.Append("NS:").Append(NormTokens(ns.Name)).Append('\n');
            foreach (var e in ns.Externs) sb.Append("NE:").Append(NormTokens(e)).Append('\n');
            foreach (var u in ns.Usings) sb.Append("NU:").Append(NormTokens(u)).Append('\n');
            AppendNamespaceHeaders(ns.Members, sb);
        }
    }

    static string NormTokens(SyntaxNode n) => n == null ? "" : string.Join(" ", n.DescendantTokens().Select(t => t.Text));

    static bool? ConditionalAttrActive(SyntaxTree tree, AttributeData a)
    {
        if (tree == null || a.AttributeClass == null) return null;
        var condSyms = new List<string>();
        for (var cur = a.AttributeClass; cur != null; cur = cur.BaseType)
            foreach (var ca in cur.GetAttributes())
                if (ca.AttributeClass?.ToDisplayString() == "System.Diagnostics.ConditionalAttribute"
                    && ca.ConstructorArguments.Length == 1 && ca.ConstructorArguments[0].Value is string cs)
                    condSyms.Add(cs);
        if (condSyms.Count == 0) return null;
        var active = ActiveDefinesAt(tree, a.ApplicationSyntaxReference?.Span.Start ?? int.MaxValue);
        return condSyms.Any(active.Contains);
    }

    static string AttrsKey(IEnumerable<AttributeData> attrs, SyntaxTree tree = null) =>
        string.Join(";", attrs.Select(a =>
        {
            string cls = a.AttributeClass?.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) ?? "";
            string ctor = a.AttributeConstructor != null ? Holder.DocId(a.AttributeConstructor) ?? "" : "";
            string cargs = string.Join(",", a.ConstructorArguments.Select(TypedConstKey));
            string nargs = string.Join(",", a.NamedArguments.Select(kv => kv.Key + "=" + TypedConstKey(kv.Value)));
            string cond = ConditionalAttrActive(tree, a) is bool ca ? ":cond=" + ca : "";
            return $"{cls}({ctor})[{cargs}][{nargs}]{cond}";
        }));

    static string TypedConstKey(TypedConstant tc) =>
        tc.Kind == TypedConstantKind.Array
            ? "[" + string.Join(",", tc.Values.Select(TypedConstKey)) + "]"
            : (tc.Type?.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) ?? "") + ":" + (tc.Value?.ToString() ?? "null");

    static string TypeParamsSemKey(System.Collections.Immutable.ImmutableArray<ITypeParameterSymbol> tps, SyntaxTree tree = null) =>
        tps.IsDefaultOrEmpty ? "" : string.Join(";", tps.Select(tp =>
            $"{tp.Name}:{tp.Variance}:{tp.HasReferenceTypeConstraint}:{tp.HasValueTypeConstraint}:{tp.HasUnmanagedTypeConstraint}:{tp.HasNotNullConstraint}:{tp.HasConstructorConstraint}:"
            + string.Join(",", tp.ConstraintTypes.Select(ct => ct.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)))
            + ":" + AttrsKey(tp.GetAttributes(), tree)));

    internal static string TypeHeaderSemKey(INamedTypeSymbol t, SyntaxTree tree = null)
    {
        if (t == null) return "";
        static string FQ(ITypeSymbol s) => s?.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) ?? "";
        return $"{t.TypeKind}:{t.DeclaredAccessibility}:{t.IsAbstract}:{t.IsStatic}:{t.IsReadOnly}:{t.IsRefLikeType}:"
             + $"base={FQ(t.BaseType)}|ifaces={string.Join(",", t.Interfaces.Select(FQ))}|tps={TypeParamsSemKey(t.TypeParameters, tree)}|attrs={AttrsKey(t.GetAttributes(), tree)}";
    }

    internal static string MoveDeclKey(ISymbol s, SyntaxTree tree = null)
    {
        static string FQ(ITypeSymbol t) => t?.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) ?? "";
        return s switch
        {
            IMethodSymbol m => $"M:{m.MethodKind}:{m.Name}:{m.Arity}:{m.IsStatic}:{m.IsAsync}:{m.DeclaredAccessibility}:{m.ReturnsByRef}:{m.ReturnsByRefReadonly}:{FQ(m.ReturnType)}:"
                + string.Join(",", m.Parameters.Select(p => $"{p.RefKind}:{p.IsParams}:{FQ(p.Type)}:{p.Name}:{(p.HasExplicitDefaultValue ? p.ExplicitDefaultValue ?? "null" : "-")}:{AttrsKey(p.GetAttributes(), tree)}"))
                + "|tps=" + TypeParamsSemKey(m.TypeParameters, tree)
                + "|attrs=" + AttrsKey(m.GetAttributes(), tree) + "|retAttrs=" + AttrsKey(m.GetReturnTypeAttributes(), tree),
            IPropertySymbol p => $"P:{p.Name}:{p.IsStatic}:{p.DeclaredAccessibility}:{p.ReturnsByRef}:{p.ReturnsByRefReadonly}:{FQ(p.Type)}:{p.GetMethod != null}:{p.SetMethod != null}:"
                + string.Join(",", p.Parameters.Select(q => $"{q.RefKind}:{q.IsParams}:{FQ(q.Type)}:{q.Name}:{AttrsKey(q.GetAttributes(), tree)}"))
                + "|attrs=" + AttrsKey(p.GetAttributes(), tree)
                + "|gattrs=" + (p.GetMethod != null ? $"{p.GetMethod.DeclaredAccessibility}:{AttrsKey(p.GetMethod.GetAttributes(), tree)}" : "-")
                + "|sattrs=" + (p.SetMethod != null ? $"{p.SetMethod.DeclaredAccessibility}:{p.SetMethod.IsInitOnly}:{AttrsKey(p.SetMethod.GetAttributes(), tree)}" : "-"),
            IFieldSymbol f => $"F:{f.Name}:{f.IsStatic}:{f.IsConst}:{f.IsReadOnly}:{f.IsVolatile}:{f.DeclaredAccessibility}:{FQ(f.Type)}:{(f.HasConstantValue ? f.ConstantValue ?? "null" : "-")}"
                + "|attrs=" + AttrsKey(f.GetAttributes(), tree),
            IEventSymbol e => $"E:{e.Name}:{e.IsStatic}:{e.DeclaredAccessibility}:{FQ(e.Type)}"
                + "|attrs=" + AttrsKey(e.GetAttributes(), tree)
                + "|aattrs=" + (e.AddMethod != null ? AttrsKey(e.AddMethod.GetAttributes(), tree) : "-")
                + "|rattrs=" + (e.RemoveMethod != null ? AttrsKey(e.RemoveMethod.GetAttributes(), tree) : "-"),
            INamedTypeSymbol { TypeKind: TypeKind.Delegate, DelegateInvokeMethod: { } dim } dt =>
                $"D:{dt.Name}:{dt.DeclaredAccessibility}|tps={TypeParamsSemKey(dt.TypeParameters, tree)}|attrs={AttrsKey(dt.GetAttributes(), tree)}|invoke={MoveDeclKey(dim, tree)}",
            _ => s?.GetDocumentationCommentId(),
        };
    }

    // E6: Trong cùng tệp có phần đầu thay đổi, chỉ so gắn kết kiểu / attribute / ràng buộc của khai báo;
    // quyền truy cập, giá trị mặc định tham số và giá trị const để các nhánh access / defaults / const xử lý như main.
    internal static string SameFileDeclBindKey(ISymbol s, SyntaxTree tree = null)
    {
        static string FQ(ITypeSymbol t) => t?.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) ?? "";
        return s switch
        {
            IMethodSymbol m => $"M:{m.MethodKind}:{m.Name}:{m.Arity}:{m.IsStatic}:{m.IsAsync}:{m.ReturnsByRef}:{m.ReturnsByRefReadonly}:{FQ(m.ReturnType)}:"
                + string.Join(",", m.Parameters.Select(p => $"{p.RefKind}:{p.IsParams}:{FQ(p.Type)}:{p.Name}:{AttrsKey(p.GetAttributes(), tree)}"))
                + "|tps=" + TypeParamsSemKey(m.TypeParameters, tree)
                + "|attrs=" + AttrsKey(m.GetAttributes(), tree) + "|retAttrs=" + AttrsKey(m.GetReturnTypeAttributes(), tree),
            IPropertySymbol p => $"P:{p.Name}:{p.IsStatic}:{p.ReturnsByRef}:{p.ReturnsByRefReadonly}:{FQ(p.Type)}:{p.GetMethod != null}:{p.SetMethod != null}:"
                + string.Join(",", p.Parameters.Select(q => $"{q.RefKind}:{q.IsParams}:{FQ(q.Type)}:{q.Name}:{AttrsKey(q.GetAttributes(), tree)}"))
                + "|attrs=" + AttrsKey(p.GetAttributes(), tree)
                + "|gattrs=" + (p.GetMethod != null ? AttrsKey(p.GetMethod.GetAttributes(), tree) : "-")
                + "|sattrs=" + (p.SetMethod != null ? $"{p.SetMethod.IsInitOnly}:{AttrsKey(p.SetMethod.GetAttributes(), tree)}" : "-"),
            IFieldSymbol f => $"F:{f.Name}:{f.IsStatic}:{f.IsConst}:{f.IsReadOnly}:{f.IsVolatile}:{FQ(f.Type)}"
                + "|attrs=" + AttrsKey(f.GetAttributes(), tree),
            IEventSymbol e => $"E:{e.Name}:{e.IsStatic}:{FQ(e.Type)}"
                + "|attrs=" + AttrsKey(e.GetAttributes(), tree)
                + "|aattrs=" + (e.AddMethod != null ? AttrsKey(e.AddMethod.GetAttributes(), tree) : "-")
                + "|rattrs=" + (e.RemoveMethod != null ? AttrsKey(e.RemoveMethod.GetAttributes(), tree) : "-"),
            INamedTypeSymbol { TypeKind: TypeKind.Delegate, DelegateInvokeMethod: { } dim } dt =>
                $"D:{dt.Name}|tps={TypeParamsSemKey(dt.TypeParameters, tree)}|attrs={AttrsKey(dt.GetAttributes(), tree)}|invoke={SameFileDeclBindKey(dim, tree)}",
            _ => s?.GetDocumentationCommentId(),
        };
    }

    static HashSet<string> ActiveDefinesAt(SyntaxTree tree, int pos)
    {
        var set = new HashSet<string>(
            (tree.Options as CSharpParseOptions)?.PreprocessorSymbolNames ?? Enumerable.Empty<string>(),
            StringComparer.Ordinal);
        foreach (var tr in LeadingFileTrivia(tree.GetRoot()))
        {
            if (tr.SpanStart >= pos) break;
            if (!tr.HasStructure) continue;
            switch (tr.GetStructure())
            {
                case DefineDirectiveTriviaSyntax def when def.IsActive:
                    set.Add(def.Name.ValueText);
                    break;
                case UndefDirectiveTriviaSyntax und when und.IsActive:
                    set.Remove(und.Name.ValueText);
                    break;
            }
        }
        return set;
    }

    static bool? ConditionalCallActive(SyntaxTree tree, int pos, IMethodSymbol m)
    {
        var condSyms = new List<string>();
        for (var cur = (m.ReducedFrom ?? m).OriginalDefinition; cur != null; cur = cur.OverriddenMethod?.OriginalDefinition)
            foreach (var a in cur.GetAttributes())
                if (a.AttributeClass?.ToDisplayString() == "System.Diagnostics.ConditionalAttribute"
                    && a.ConstructorArguments.Length == 1 && a.ConstructorArguments[0].Value is string cs)
                    condSyms.Add(cs);
        if (condSyms.Count == 0) return null;
        var active = ActiveDefinesAt(tree, pos);
        return condSyms.Any(active.Contains);
    }

    string SemanticNodeKey(SemanticModel sm, SyntaxNode n)
    {
        static string FQ(ITypeSymbol t) => t?.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) ?? "";
        var sym = sm.GetSymbolInfo(n).Symbol;
        string sk = sym switch
        {
            IMethodSymbol { MethodKind: MethodKind.BuiltinOperator } bop =>
                "builtin:" + bop.Name + ":" + string.Join(",", bop.Parameters.Select(p => FQ(p.Type))) + "->" + FQ(bop.ReturnType),
            ITypeSymbol ts => "type:" + FQ(ts),
            _ => Key(sym),
        };
        string cond = n is InvocationExpressionSyntax && sym is IMethodSymbol cm && ConditionalCallActive(sm.SyntaxTree, n.SpanStart, cm) is bool ca
            ? "|cond:" + ca
            : "";
        string pat = n switch
        {
            AwaitExpressionSyntax aw => "|await:" + Key(sm.GetAwaitExpressionInfo(aw).GetAwaiterMethod),
            ForEachVariableStatementSyntax fev => "|fe:" + Key(sm.GetForEachStatementInfo(fev).GetEnumeratorMethod) + ":" + Key(sm.GetForEachStatementInfo(fev).MoveNextMethod)
                + "|fedecon:" + DeconKey(sm.GetDeconstructionInfo(fev)),
            CommonForEachStatementSyntax fe => "|fe:" + Key(sm.GetForEachStatementInfo(fe).GetEnumeratorMethod) + ":" + Key(sm.GetForEachStatementInfo(fe).MoveNextMethod),
            QueryClauseSyntax qc => "|qc:" + Key(sm.GetQueryClauseInfo(qc).OperationInfo.Symbol) + ":" + Key(sm.GetQueryClauseInfo(qc).CastInfo.Symbol),
            OrderingSyntax ord => "|ord:" + Key(sm.GetSymbolInfo(ord).Symbol),
            SelectOrGroupClauseSyntax sg => "|sg:" + Key(sm.GetSymbolInfo(sg).Symbol),
            AssignmentExpressionSyntax de when de.IsKind(SyntaxKind.SimpleAssignmentExpression) && de.Left is TupleExpressionSyntax or DeclarationExpressionSyntax =>
                "|decon:" + DeconKey(sm.GetDeconstructionInfo(de)),
            RecursivePatternSyntax rp when sm.GetOperation(rp) is IRecursivePatternOperation rpo =>
                "|patdecon:" + Key(rpo.DeconstructSymbol),
            ExpressionSyntax elem when elem.Parent is InitializerExpressionSyntax ie && ie.IsKind(SyntaxKind.CollectionInitializerExpression) =>
                "|colinit:" + Key(sm.GetCollectionInitializerSymbolInfo(elem).Symbol),
            _ => "",
        };
        string conv = n is ExpressionSyntax ex && sm.GetTypeInfo(ex).ConvertedType is { } ct ? FQ(ct) : "";
        return (sk ?? "") + cond + pat + "|" + conv;
    }

    static string DeconKey(DeconstructionInfo di) =>
        (di.Method != null ? Holder.DocId(di.Method) ?? di.Method.Name : "-")
        + "(" + string.Join(",", di.Nested.Select(DeconKey)) + ")";

    static bool SemCompared(SyntaxNode n) =>
        Compared(n) || n is InvocationExpressionSyntax or AwaitExpressionSyntax or CommonForEachStatementSyntax
            or QueryClauseSyntax or OrderingSyntax or SelectOrGroupClauseSyntax or RecursivePatternSyntax
        || n is AssignmentExpressionSyntax de && de.IsKind(SyntaxKind.SimpleAssignmentExpression) && de.Left is TupleExpressionSyntax or DeclarationExpressionSyntax
        || n is ExpressionSyntax elem && elem.Parent is InitializerExpressionSyntax ie && ie.IsKind(SyntaxKind.CollectionInitializerExpression);

    internal bool MemberBodySemanticsMatch(SemanticModel oldModel, SyntaxNode oldDecl, SemanticModel newModel, SyntaxNode newDecl,
        bool checkCallerLocation, out string diffExpr)
    {
        diffExpr = null;
        if (checkCallerLocation)
        {
            foreach (var inv in newDecl.DescendantNodes().Where(x => x is InvocationExpressionSyntax or BaseObjectCreationExpressionSyntax))
            {
                var args = newModel.GetOperation(inv) switch
                {
                    IInvocationOperation io => io.Arguments,
                    IObjectCreationOperation co => co.Arguments,
                    _ => default,
                };
                if (!args.IsDefaultOrEmpty && args.Any(a => a.ArgumentKind == ArgumentKind.DefaultValue
                    && a.Parameter != null && a.Parameter.GetAttributes().Any(at => at.AttributeClass?.Name is "CallerFilePathAttribute" or "CallerLineNumberAttribute")))
                {
                    diffExpr = "[CallerFilePath] / [CallerLineNumber]";
                    return false;
                }
            }
        }
        var oldNodes = oldDecl.DescendantNodesAndSelf().Where(SemCompared).ToList();
        var newNodes = newDecl.DescendantNodesAndSelf().Where(SemCompared).ToList();
        if (oldNodes.Count != newNodes.Count)
        {
            diffExpr = newDecl.ToString();
            if (diffExpr.Length > 50) diffExpr = diffExpr[..47] + "...";
            return false;
        }
        for (int i = 0; i < oldNodes.Count; i++)
        {
            if (SemanticNodeKey(oldModel, oldNodes[i]) != SemanticNodeKey(newModel, newNodes[i]))
            {
                diffExpr = oldNodes[i].ToString();
                if (diffExpr.Length > 50) diffExpr = diffExpr[..47] + "...";
                return false;
            }
        }
        return true;
    }

    // C4: Tệp đã sửa có thay đổi using / extern / #define / #undef -> kiểm ngữ nghĩa mọi kiểu & thành viên trong tệp.
    // Đổi chữ ký khai báo / kiểu / thành viên tĩnh -> biên dịch đủ; chỉ đổi gắn kết thân hàm -> đưa vào force để vá lại tại chỗ.
    internal void CheckHeaderChangedFiles(AsmInfo asm, AsmBaseline b, List<string> files, List<string> partialNewFiles,
        CSharpParseOptions parse, Dictionary<string, HashSet<TextSpan>> force,
        Dictionary<string, HashSet<TextSpan>> headerReboundLambdas,
        Dictionary<string, (SyntaxTree oldTree, SyntaxTree newTree)> parsedEdited,
        Dictionary<string, SyntaxTree> oldTreeMap, ref CSharpCompilation sharedOldComp)
    {
        if (files == null || files.Count == 0) return;
        CSharpCompilation real = null;
        Dictionary<string, SyntaxTree> realTrees = null;
        lock (checkLock)
            if (checks.TryGetValue(asm.Name, out var cst0) && cst0.Last != null)
            {
                real = cst0.Last;
                realTrees = real.SyntaxTrees.Where(t => !string.IsNullOrEmpty(t.FilePath))
                    .GroupBy(t => t.FilePath, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
            }

        var candidates = new List<(string file, SyntaxTree oldTree, SyntaxTree newTree)>();
        foreach (var f in files)
        {
            if (!b.Files.TryGetValue(f, out var st) || Baselines.TextOf(st, f, out _) is not string oldTxt) continue;
            string curTxt = TextOf(f);
            SyntaxTree ot, nt;
            if (parsedEdited != null && parsedEdited.TryGetValue(f, out var cached))
            {
                (ot, nt) = cached;
            }
            else
            {
                ot = CSharpSyntaxTree.ParseText(SourceText.From(oldTxt, Encoding.UTF8), parse, f);
                nt = realTrees != null && realTrees.TryGetValue(f, out var rt0) && rt0.GetText().ToString() == curTxt
                    ? rt0
                    : CSharpSyntaxTree.ParseText(SourceText.From(curTxt, Encoding.UTF8), parse, f);
                if (parsedEdited != null) parsedEdited[f] = (ot, nt);
            }
            if (nt.GetDiagnostics().Any(d => d.Severity == DiagnosticSeverity.Error)) continue;
            if (FileHeaderKey(ot.GetRoot()) != FileHeaderKey(nt.GetRoot()))
                candidates.Add((f, ot, nt));
        }
        if (candidates.Count == 0) return;

        foreach (var (f, ot, nt) in candidates)
            if (!SyntaxDiff.GlobalUsingsEqual(ot.GetRoot(), nt.GetRoot()))
                throw new UnsupportedException($"changed global using directives in {Paths.Rel(f)} (affects name binding across all files in the assembly): needs a full compile");

        if (real == null || realTrees == null)
            throw new UnsupportedException($"changed using / preprocessor directives in {Paths.Rel(candidates[0].file)}, and the quick check could not run to verify bindings: needs a full compile");

        // Dựng / dùng chung 1 bản biên dịch gốc (trước khi sửa) cho assembly này
        var editedAll = files.Concat(partialNewFiles ?? Enumerable.Empty<string>()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var oldComp = GetSharedOldComp(asm, b, real, realTrees, editedAll, parse, parsedEdited, oldTreeMap, ref sharedOldComp);

        foreach (var (f, _, nt) in candidates)
        {
            string rel = Paths.Rel(f);
            if (!realTrees.TryGetValue(f, out var rt) || !rt.GetText().ContentEquals(nt.GetText()) || !oldTreeMap.TryGetValue(f, out var ot))
                throw new UnsupportedException($"changed using / preprocessor directives in {rel}, and could not compare against the quick check build: needs a full compile");

            var oldModel = oldComp.GetSemanticModel(ot);
            var realModel = real.GetSemanticModel(rt);
            SyntaxDiff.InspectSameFileHeaderChange(ot.GetRoot(), rt.GetRoot(), oldModel, realModel, rel, span =>
            {
                if (!force.TryGetValue(f, out var set)) force[f] = set = new HashSet<TextSpan>();
                set.Add(span);
            }, lamSpan =>
            {
                if (headerReboundLambdas == null) return;
                if (!headerReboundLambdas.TryGetValue(f, out var lset)) headerReboundLambdas[f] = lset = new HashSet<TextSpan>();
                lset.Add(lamSpan);
            }, this);
        }
    }
}
