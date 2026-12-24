// Mốc: mã nguồn ứng với DLL Unity đang chạy. Mọi bản vá so với mốc (không so với bản vá trước), nên mỗi bản vá là
// trạng thái đầy đủ. Mốc gắn với stamp (giờ ghi) của DLL: Unity biên dịch lại thì stamp đổi, phải chụp mốc mới.
// Mốc được lưu ra Library/UnityLab/hotpatch-base/<assembly>.json: daemon khởi động lại (tự thoát sau 30 phút rảnh, bản build mới)
// vẫn có mốc, không phải biên dịch đủ một lần chỉ vì mất mốc.
//
// Kiểm mốc bằng PDB: PDB Unity sinh ra ghi SHA256 của đúng nội dung từng file lúc biên dịch. Mốc chụp sau khi Unity biên dịch xong, nên
// file được lưu đúng lúc Unity đang biên dịch (AI / người / IDE khác sửa tiếp) sẽ cho mốc là nội dung MỚI trong khi DLL là bản CŨ: lần
// vá sau so nhầm, bỏ sót thay đổi đó mà vẫn báo "đã vá". Giờ nội dung đọc được không khớp checksum thì lấy nội dung cũ từ kho các bản
// daemon từng đọc (theo checksum); không có thì file đó "chưa biết": sửa nó thì biên dịch đủ, không vá sai. Ngược lại, file chỉ bị chạm
// (giờ ghi mới hơn DLL) mà nội dung khớp checksum thì vẫn chụp được mốc (trước đây phải biên dịch đủ một lần).
using System.Reflection.Metadata;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace HotPatch;

sealed class FileState
{
    public DateTime Mtime;
    public string Text;   // null: chưa biết nội dung Unity đã biên dịch (chỉ có Hash từ PDB)
    public string Hash;   // SHA256 (hex) của nội dung Unity đã biên dịch theo PDB; null: PDB không có / không đọc được
}

// Nội dung file: đọc một lần ra byte, tính SHA256 (như trình biên dịch tính cho PDB) và chuỗi (như File.ReadAllText).
// Kho các bản đã đọc theo checksum để lấy lại nội dung Unity đã biên dịch khi file trên đĩa đã đổi.
static class Sources
{
    const int MaxKept = 4000;
    static readonly Dictionary<string, string> byHash = new(StringComparer.OrdinalIgnoreCase);
    static readonly Queue<string> order = new();

    public static (string text, string hash) Read(string path)
    {
        var bytes = Shared.ReadAllBytes(path);
        string text;
        using (var r = new StreamReader(new MemoryStream(bytes), Encoding.UTF8, detectEncodingFromByteOrderMarks: true)) text = r.ReadToEnd();
        var hash = Convert.ToHexString(SHA256.HashData(bytes));
        Keep(hash, text);
        return (text, hash);
    }

    public static void Keep(string hash, string text)
    {
        if (hash == null || text == null) return;
        lock (byHash)
        {
            if (byHash.ContainsKey(hash)) return;
            byHash[hash] = text;
            order.Enqueue(hash);
            while (order.Count > MaxKept) byHash.Remove(order.Dequeue());
        }
    }

    public static string Find(string hash)
    {
        if (hash == null) return null;
        lock (byHash) return byHash.TryGetValue(hash, out var t) ? t : null;
    }

    static readonly Dictionary<string, long> rememberedPdbs = new(StringComparer.OrdinalIgnoreCase);
    static readonly HashSet<string> seededFromDisk = new(StringComparer.OrdinalIgnoreCase);

    // Đọc trước các file nguồn vừa sửa trên đĩa và vừa được Unity biên dịch theo PDB trong Library/ScriptAssemblies (ngoài khóa gate, ~1-3 ms):
    // cả khi compile trả sớm vì kẹt hay hotSnapshot chạy nền, dù người gọi sửa tiếp file ngay sau đó (trước khi AutoWarm / snapshot chạy),
    // kho byHash vẫn giữ đúng nội dung khớp checksum PDB của bản đang / vừa biên dịch.
    public static int RememberCompiled(long sinceMs = 0)
    {
        int n = 0;
        try
        {
            var root = Paths.Base ?? Paths.Project;
            var recentCutoff = sinceMs > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(sinceMs - 10000).UtcDateTime : DateTime.UtcNow.AddMinutes(-2);
            var enumOpts = new System.IO.EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = 0 };
            foreach (var sub in new[] { "Assets", "Packages" })
            {
                var subDir = Path.Combine(root, sub);
                if (!Directory.Exists(subDir)) continue;
                int kept = 0;
                var recent = new System.IO.Enumeration.FileSystemEnumerable<string>(subDir,
                    (ref System.IO.Enumeration.FileSystemEntry e) => e.ToFullPath(), enumOpts)
                {
                    ShouldIncludePredicate = (ref System.IO.Enumeration.FileSystemEntry e) =>
                        !e.IsDirectory && !e.FileName.StartsWith(".") && e.FileName.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) && e.LastWriteTimeUtc.UtcDateTime >= recentCutoff,
                    ShouldRecursePredicate = (ref System.IO.Enumeration.FileSystemEntry e) =>
                        !e.FileName.StartsWith(".") && !e.FileName.EndsWith("~"),
                };
                foreach (var cs in recent)
                {
                    try { Read(cs); n++; if (++kept >= 80) break; } catch (Exception ex) { Log.Swallow("Sources.Remember.cs", ex); }
                }
            }
            var dir = Path.Combine(root, "Library", "ScriptAssemblies");
            if (!Directory.Exists(dir)) return n;
            var cutoff = sinceMs > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(sinceMs - 2000).UtcDateTime : DateTime.MinValue;
            foreach (var pdb in Directory.GetFiles(dir, "*.pdb"))
            {
                DateTime mtime;
                try { mtime = File.GetLastWriteTimeUtc(pdb); } catch { continue; }
                if (mtime < cutoff) continue;
                lock (rememberedPdbs)
                    if (rememberedPdbs.TryGetValue(pdb, out var prev) && prev == mtime.Ticks) continue;
                string asmName = Path.GetFileNameWithoutExtension(pdb);
                lock (seededFromDisk) { if (seededFromDisk.Add(asmName)) Baselines.SeedHashes(asmName); }
                var hashes = PdbHashes(Path.ChangeExtension(pdb, ".dll"));
                if (hashes == null) continue;
                foreach (var (doc, hash) in hashes)
                {
                    if (doc.Contains("/Library/PackageCache/", StringComparison.OrdinalIgnoreCase)) continue;
                    if (Find(hash) != null) continue;
                    var local = Paths.FromBase(doc);
                    if (File.Exists(local)) { try { Read(local); n++; } catch (Exception ex) { Log.Swallow("Sources.Remember.local", ex); } }
                    if (Find(hash) == null && local != doc && File.Exists(doc)) { try { Read(doc); n++; } catch (Exception ex) { Log.Swallow("Sources.Remember.doc", ex); } }
                }
                lock (rememberedPdbs) rememberedPdbs[pdb] = mtime.Ticks;
            }
        }
        catch (Exception ex) { Log.Swallow("Sources.Remember", ex); }
        return n;
    }

    // SHA256 của từng file nguồn theo PDB của DLL (đường dẫn chuẩn hóa '/'). null: không có PDB / không đọc được / không phải SHA256.
    public static Dictionary<string, string> PdbHashes(string dll)
    {
        try
        {
            var pdb = Path.ChangeExtension(dll, ".pdb");
            if (!File.Exists(pdb)) return null;
            using var fs = new MemoryStream(Shared.ReadAllBytes(pdb));
            using var provider = MetadataReaderProvider.FromPortablePdbStream(fs);
            var md = provider.GetMetadataReader();
            var sha256 = new Guid("8829d00f-11b8-4213-878b-770e8597ac16");
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var h in md.Documents)
            {
                var d = md.GetDocument(h);
                if (d.Hash.IsNil || md.GetGuid(d.HashAlgorithm) != sha256) continue;
                var name = md.GetString(d.Name);
                if (!Path.IsPathRooted(name)) continue; // code sinh ra (source generator): không có trên đĩa
                var normName = Paths.Norm(name);
                var hex = Convert.ToHexString(md.GetBlobBytes(d.Hash));
                map[normName] = hex;
                // project đổi tên / chốt từ template hoặc spare: đường dẫn tuyệt đối trong PDB còn mang thư mục cũ -> giữ thêm khóa tương đối Assets/...
                if (Paths.Base == null)
                {
                    int ai = normName.IndexOf("/Assets/", StringComparison.OrdinalIgnoreCase);
                    if (ai >= 0) map.TryAdd("rel:" + normName[(ai + 1)..], hex);
                }
            }
            return map;
        }
        catch { return null; }
    }
}

sealed class AsmBaseline
{
    public string Stamp;
    public readonly Dictionary<string, FileState> Files = new(StringComparer.OrdinalIgnoreCase);
}

sealed class Baselines
{
    readonly Dictionary<string, AsmBaseline> map = new();

    // force: chụp lại ngay (client gọi sau mỗi lần Unity biên dịch đủ). Không force: chỉ chụp khi chắc mã nguồn chưa đổi sau
    // lần biên dịch, không thì trả null kèm lý do. Có PDB: "chắc" theo checksum từng file; không có PDB: mọi file cũ hơn DLL.
    public AsmBaseline Get(AsmInfo a, bool force, out string reason)
    {
        reason = null;
        map.TryGetValue(a.Name, out var prev);
        if (!force && prev != null && prev.Stamp == a.Stamp) return prev;
        AsmBaseline b;
        if (!force && (b = Load(a)) != null) return map[a.Name] = b;
        if (string.IsNullOrEmpty(a.Stamp) || !File.Exists(a.Output))
        {
            reason = $"{a.Name} has not been compiled by Unity yet";
            return null;
        }
        var pdb = Sources.PdbHashes(a.Output);
        // phiên lab: PDB phải là của lab (Library chép từ bản chính mà Unity chưa biên dịch lại thì PDB ghi đường dẫn của bản chính): không thì
        // không biết bản lab đã biên dịch, coi như không có PDB (file mới hơn DLL -> biên dịch đủ, không vá sai)
        if (pdb != null && Paths.Base != null)
        {
            var root = Paths.Norm(Paths.Base).TrimEnd('/') + "/";
            if (!pdb.Keys.Any(k => k.StartsWith(root, StringComparison.OrdinalIgnoreCase))) pdb = null;
        }
        if (!force && (pdb == null || pdb.Count == 0))
        {
            var dllTime = File.GetLastWriteTimeUtc(a.Output);
            foreach (var s in a.Sources)
                if (File.Exists(s) && File.GetLastWriteTimeUtc(s) > dllTime)
                {
                    reason = $"{Paths.Rel(s)} was edited after Unity last compiled {a.Name}, no baseline to compare against: do one full compile";
                    return null;
                }
        }
        b = new AsmBaseline { Stamp = a.Stamp };
        var unknown = new List<string>();
        foreach (var s in a.Sources)
        {
            var key = Paths.ToBase(s);
            string compiled = null;
            bool inPdb = pdb != null && pdb.Count > 0 && (pdb.TryGetValue(key, out compiled) || (Paths.Base == null && pdb.TryGetValue("rel:" + Paths.Rel(s), out compiled)));
            // Đường nhanh sau biên dịch đủ: SHA256 trong PDB mới khớp đúng bản trong mốc cũ -> dùng lại nội dung cũ, khỏi đọc lại + băm hàng nghìn file không đổi
            if (inPdb && prev != null && prev.Files.TryGetValue(s, out var prevSt) && prevSt.Text != null && string.Equals(prevSt.Hash, compiled, StringComparison.OrdinalIgnoreCase))
            {
                var curMtime = File.GetLastWriteTimeUtc(s);
                if (prevSt.Mtime.Year >= 2000 && curMtime == prevSt.Mtime)
                {
                    b.Files[s] = prevSt;
                    continue;
                }
                if (File.Exists(s))
                {
                    // File trên đĩa có thể đã bị sửa sau lúc Unity đọc để biên dịch; vẫn giữ đúng nội dung khớp PDB và đặt Mtime=MinValue để lần vá sau đọc lại đĩa
                    b.Files[s] = new FileState { Mtime = DateTime.MinValue, Text = prevSt.Text, Hash = compiled };
                    continue;
                }
                continue;
            }
            if (!File.Exists(s)) continue;
            var mtime = File.GetLastWriteTimeUtc(s);
            var (text, hash) = Sources.Read(s);
            // daemon của một phiên lab: PDB ghi đường dẫn trong lab (Paths.Base), file đọc ở worktree của phiên
            if (pdb == null || pdb.Count == 0 || !inPdb || compiled == hash)
            {
                b.Files[s] = new FileState { Mtime = mtime, Text = text, Hash = inPdb ? hash : null };
                continue;
            }
            // trên đĩa đã khác bản Unity vừa biên dịch: lấy bản cũ theo checksum (giờ ghi MinValue để lần sau luôn đọc lại file mà so).
            // Phiên lab: bản lab đang chạy nằm ở file cùng tên trong lab (lab không bao giờ nhận code của phiên)
            var old = Sources.Find(compiled) ?? Paths.BaseText(s, compiled);
            b.Files[s] = new FileState { Mtime = DateTime.MinValue, Text = old, Hash = compiled };
            if (old == null) unknown.Add(Paths.Rel(s));
        }
        if (unknown.Count > 0)
            Log.Write($"baseline {a.Name}: {unknown.Count} files differ from what Unity compiled (PDB checksum), old content unknown: {string.Join(", ", unknown.Take(5))}");
        map[a.Name] = b;
        Save(a.Name, b);
        return b;
    }

    // File của mốc có nội dung so được với hiện tại không. Mốc "chưa biết" (Text null): hiện tại khớp checksum Unity đã biên dịch thì nhận
    // luôn làm mốc; không thì tìm trong kho; vẫn không có -> null (người gọi phải biên dịch đủ).
    public static string TextOf(FileState st, string path, out string current)
    {
        current = null;
        if (st.Text != null) return st.Text;
        // giờ ghi lấy TRƯỚC khi đọc (như Get): file ghi đè giữa hai bước thì giờ ghi trong mốc là của bản cũ, lần sau so lại (không bỏ sót)
        var mtime = File.GetLastWriteTimeUtc(path);
        var (text, hash) = Sources.Read(path);
        current = text;
        if (hash == st.Hash) { st.Text = text; st.Mtime = mtime; return text; }
        return st.Text = Sources.Find(st.Hash) ?? Paths.BaseText(path, st.Hash);
    }

    public void Clear() => map.Clear();

    // mốc đã có của đúng DLL hiện tại (không chụp mới; có trên đĩa thì nạp)
    public AsmBaseline Peek(AsmInfo a)
    {
        if (map.TryGetValue(a.Name, out var b) && b.Stamp == a.Stamp) return b;
        return (b = Load(a)) != null ? map[a.Name] = b : null;
    }

    // mô tả mốc đang có (để ghi nhật ký)
    public string Describe(AsmInfo a)
    {
        string mem = map.TryGetValue(a.Name, out var b) ? b.Stamp : "none";
        string disk = "none";
        try { if (File.Exists(FileOf(a.Name))) disk = JsonSerializer.Deserialize<Stored>(Shared.ReadAllText(FileOf(a.Name)))?.Stamp ?? "?"; } catch { disk = "corrupt"; }
        return $"memory={mem} disk={disk}";
    }

    // ---------- lưu / nạp ----------

    sealed class Stored
    {
        public string Stamp { get; set; }
        public Dictionary<string, StoredFile> Files { get; set; }
    }

    sealed class StoredFile
    {
        public long Mtime { get; set; }
        public string Text { get; set; }
        public string Hash { get; set; }
    }

    static string FileOf(string asm) => Path.Combine(Paths.Data, "hotpatch-base", asm + ".json");

    static readonly object saveLock = new();

    static readonly Dictionary<string, long> saveSeq = new(); // assembly -> số thứ tự lần lưu mới nhất
    static long saveCounter;
    static readonly System.Collections.Concurrent.BlockingCollection<(string asm, Stored data, long seq)> saveQueue = new();
    static int saveWorkerStarted;

    static void EnsureSaveWorker()
    {
        if (Interlocked.CompareExchange(ref saveWorkerStarted, 1, 0) != 0) return;
        new Thread(() =>
        {
            foreach (var (asm, data, seq) in saveQueue.GetConsumingEnumerable())
            {
                try
                {
                    lock (saveLock)
                    {
                        lock (saveSeq) if (saveSeq[asm] != seq) continue;
                        try
                        {
                            var f = FileOf(asm);
                            Directory.CreateDirectory(Path.GetDirectoryName(f));
                            var bytes = JsonSerializer.SerializeToUtf8Bytes(data);
                            File.WriteAllBytes(f + ".tmp", bytes);
                            File.Move(f + ".tmp", f, true);
                        }
                        catch (Exception ex) { Log.Swallow("Baselines.Save", ex); }
                    }
                }
                finally { Interlocked.Decrement(ref pendingSaves); }
            }
        }) { IsBackground = true, Name = "save-baseline" }.Start();
    }

    // ghi trên một luồng nền duy nhất (tránh mở hàng chục luồng mỗi lần biên dịch đủ). Hai lần lưu cùng assembly: lần cũ tự bỏ qua
    static void Save(string asm, AsmBaseline b)
    {
        var data = new Stored { Stamp = b.Stamp, Files = b.Files.ToDictionary(kv => kv.Key, kv => new StoredFile { Mtime = kv.Value.Mtime.Ticks, Text = kv.Value.Text, Hash = kv.Value.Hash }) };
        long seq;
        lock (saveSeq) saveSeq[asm] = seq = ++saveCounter;
        Interlocked.Increment(ref pendingSaves);
        EnsureSaveWorker();
        saveQueue.Add((asm, data, seq));
    }

    static int pendingSaves;

    // Daemon sắp thoát (quit: bản build mới thay, rảnh lâu): chờ các lần ghi mốc đang dở (tối đa ms). Environment.Exit cắt ngang luồng ghi:
    // mốc vừa chụp sau một lần biên dịch đủ chưa kịp xuống đĩa thì daemon mới không có mốc, lần vá sau phải biên dịch đủ thêm một lần.
    public static void WaitSaves(int ms)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (Volatile.Read(ref pendingSaves) > 0 && sw.ElapsedMilliseconds < ms) Thread.Sleep(20);
    }

    static AsmBaseline Load(AsmInfo a)
    {
        lock (saveLock)
        {
            try
            {
                var f = FileOf(a.Name);
                if (string.IsNullOrEmpty(a.Stamp) || !File.Exists(f)) return null;
                var data = JsonSerializer.Deserialize<Stored>(Shared.ReadAllText(f));
                if (data?.Stamp != a.Stamp || data.Files == null) return null;
                var b = new AsmBaseline { Stamp = data.Stamp };
                foreach (var kv in data.Files)
                {
                    b.Files[kv.Key] = new FileState { Mtime = new DateTime(kv.Value.Mtime, DateTimeKind.Utc), Text = kv.Value.Text, Hash = kv.Value.Hash };
                    Sources.Keep(kv.Value.Hash, kv.Value.Text);
                }
                return b;
            }
            catch { return null; }
        }
    }

    // nạp sẵn kho hash từ mốc đã lưu trên đĩa (cho daemon mới mở khi /remember chạy trước Warm)
    public static void SeedHashes(string asm)
    {
        lock (saveLock)
        {
            try
            {
                var f = FileOf(asm);
                if (!File.Exists(f)) return;
                var data = JsonSerializer.Deserialize<Stored>(Shared.ReadAllText(f));
                if (data?.Files == null) return;
                foreach (var kv in data.Files) Sources.Keep(kv.Value.Hash, kv.Value.Text);
            }
            catch (Exception ex) { Log.Swallow("Baselines.SeedHashes", ex); }
        }
    }
}

static class Paths
{
    static string project = "", projectRoot = "";
    static string clientProject, clientRoot;
    static string baseDir, baseRoot;
    static string resolvedDataProject, resolvedData;

    public static string Project
    {
        get => project;
        set
        {
            project = value ?? "";
            projectRoot = string.IsNullOrEmpty(project) ? "" : Norm(project).TrimEnd('/') + "/";
            resolvedDataProject = null;
        }
    }
    // đường dẫn project phía client (vd. junction trỏ vào spare mở sẵn, trong khi Unity thấy thư mục thật ở Project)
    public static string ClientProject
    {
        get => clientProject;
        set
        {
            clientProject = value;
            clientRoot = string.IsNullOrEmpty(clientProject) ? null : Norm(clientProject).TrimEnd('/') + "/";
        }
    }

    // Daemon của một phiên lab (--base): Project là worktree của phiên, Base là project lab mà Unity đang chạy. DLL, PDB, tham chiếu là của
    // lab; mã nguồn đọc ở phiên. Mốc của một file = nội dung file cùng tên trong lab (lab chỉ nhận asset của phiên, không nhận code).
    public static string Base
    {
        get => baseDir;
        set
        {
            baseDir = value;
            baseRoot = string.IsNullOrEmpty(baseDir) ? null : Norm(baseDir).TrimEnd('/') + "/";
        }
    }
    // tiền tố tên assembly sinh ra (--tag): nhiều daemon vá cùng một Unity (lab) thì tên bản vá / kiểu mới / eval không trùng nhau
    public static string Tag = "";

    // đường dẫn phía client (junction) -> đường dẫn tương ứng trong Project mà Unity đang mở
    public static string ToProject(string p)
    {
        var n = Norm(p);
        var cRoot = clientRoot;
        var pRoot = projectRoot;
        if (string.IsNullOrEmpty(cRoot) || string.Equals(cRoot, pRoot, StringComparison.OrdinalIgnoreCase)) return n;
        return n.StartsWith(cRoot, StringComparison.OrdinalIgnoreCase) ? pRoot + n[cRoot.Length..] : n;
    }

    // đường dẫn trong phiên -> đường dẫn tương ứng trong lab (không phải phiên lab, hoặc ngoài project: giữ nguyên)
    public static string ToBase(string p)
    {
        var bRoot = baseRoot;
        if (bRoot == null) return p;
        var n = Norm(p);
        var root = projectRoot;
        return n.StartsWith(root, StringComparison.OrdinalIgnoreCase) ? bRoot + n[root.Length..] : n;
    }

    // đường dẫn trong PDB của lab -> đường dẫn tương ứng trong worktree của phiên
    public static string FromBase(string p)
    {
        var bRoot = baseRoot;
        if (bRoot == null) return p;
        var n = Norm(p);
        var pRoot = projectRoot;
        return n.StartsWith(bRoot, StringComparison.OrdinalIgnoreCase) ? pRoot + n[bRoot.Length..] : n;
    }

    // nội dung bản lab đã biên dịch của file p (checksum PDB = hash); null: không phải phiên lab / file lab đã khác bản biên dịch
    public static string BaseText(string p, string hash)
    {
        if (baseDir == null || hash == null) return null;
        var b = ToBase(p);
        if (!File.Exists(b)) return null;
        var (text, h) = Sources.Read(b);
        return string.Equals(h, hash, StringComparison.OrdinalIgnoreCase) ? text : null;
    }

    // Thư mục dữ liệu của bridge trong Library: client truyền --data (cùng quy tắc với dataDir của client.mjs). Không truyền: Library/UnityLab
    // (từ 0.6.0) nếu có bridge.json, không thì Library/PsdUiBridge của bản cũ (PSD UI Bridge, tới 0.5.0) nếu có, còn lại Library/UnityLab.
    static string data;
    public static string Data
    {
        get
        {
            if (data != null) return data;
            var cur = project;
            if (resolvedData != null && string.Equals(resolvedDataProject, cur, StringComparison.OrdinalIgnoreCase)) return resolvedData;
            string now = Path.Combine(cur, "Library", "UnityLab"), old = Path.Combine(cur, "Library", "PsdUiBridge");
            resolvedData = File.Exists(Path.Combine(now, "bridge.json")) || !File.Exists(Path.Combine(old, "bridge.json")) ? now : old;
            resolvedDataProject = cur;
            return resolvedData;
        }
        set => data = value;
    }

    public static string Norm(string p) => Path.GetFullPath(p).Replace('\\', '/');

    public static string Rel(string p)
    {
        var n = p.IndexOf('\\') < 0 && Path.IsPathRooted(p) && !p.Contains("/../") && !p.Contains("/./") ? p : Norm(p);
        var root = projectRoot;
        return root.Length > 0 && n.StartsWith(root, StringComparison.OrdinalIgnoreCase) ? n[root.Length..] : n;
    }
}

// Nhật ký ngắn của daemon (Library/UnityLab/hotpatch.log, quá 512 KB thì bắt đầu lại): để gỡ lỗi khi mất mốc, vá không như ý.
// Ghi ở luồng nền: lệnh patch ghi log trước khi trả kết quả, ghi thẳng xuống đĩa (kiểm cỡ + mở / ghi / đóng file) nằm trên đường trả.
static class Log
{
    static readonly System.Collections.Concurrent.BlockingCollection<string> queue = new();
    static int pending;

    static Log()
    {
        new Thread(() =>
        {
            var batch = new System.Text.StringBuilder();
            foreach (var first in queue.GetConsumingEnumerable())
            {
                batch.Clear().Append(first);
                int n = 1;
                while (queue.TryTake(out var more)) { batch.Append(more); n++; }
                try
                {
                    var f = Path.Combine(Paths.Data, "hotpatch.log");
                    if (File.Exists(f) && new FileInfo(f).Length > 512 * 1024) File.Delete(f);
                    File.AppendAllText(f, batch.ToString());
                }
                catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"[Log] {ex.GetType().Name}: {ex.Message}"); }
                Interlocked.Add(ref pending, -n);
            }
        }) { IsBackground = true, Name = "log" }.Start();
    }

    static readonly bool debugSwallow = Environment.GetEnvironmentVariable("UNITYLAB_DEBUG") == "1";

    public static void Swallow(string tag, Exception ex)
    {
        if (debugSwallow) Write($"[swallow:{tag}] {ex?.GetType().Name}: {ex?.Message}");
    }

    public static void Write(string line)
    {
        Interlocked.Increment(ref pending);
        queue.Add($"{DateTime.Now:HH:mm:ss.fff} [{Environment.ProcessId}] {line}\n");
    }

    // trước khi thoát: chờ ghi hết
    public static void Flush(int ms)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (Volatile.Read(ref pending) > 0 && sw.ElapsedMilliseconds < ms) Thread.Sleep(5);
    }
}
