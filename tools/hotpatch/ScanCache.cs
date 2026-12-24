// Quét mã nguồn theo watcher: duyệt cả cây thư mục mỗi lệnh tốn 55–250 ms trên large project (đo 14/11/2026: chiếm 60–90% thời gian
// "ghi file -> code mới chạy", phần dựng bản vá chỉ 10–17 ms). Watcher (Speculate.Watch) đã theo dõi đúng các thư mục gốc: giữ lượt
// quét trước, mỗi lệnh chỉ hỏi lại giờ ghi / cỡ của file watcher báo đổi.
//
// Khi nào quét đủ như cũ: chưa có watcher (lệnh đầu, chế độ chạy một lần), thư mục gốc đổi, watcher tràn bộ đệm (Error), có sự kiện thư
// mục (đổi tên / xóa / thêm cả thư mục: Windows chỉ báo thư mục, không báo từng file trong đó). Watcher có thể báo trễ (luồng nền bận
// lúc Roslyn biên dịch song song): client tự áp gửi kèm file nó vừa thấy đổi (Request.Touched), và cứ 30 s rảnh daemon quét đủ một lần
// để đối chiếu (Verify trong SpecLoop: lệch thì ghi log, thay lượt quét).
using System.Collections.Concurrent;
using System.Diagnostics;

namespace HotPatch;

sealed partial class Patcher
{
    SourceScan scanCache;
    string scanCacheKey;
    volatile bool scanInvalid = true;
    readonly ConcurrentDictionary<string, byte> scanDirty = new(StringComparer.OrdinalIgnoreCase);
    readonly object scanLock = new();
    long lastFullScanTicks;
    long fullScanWatchGen; // thế hệ watcher lúc bắt đầu lượt quét đủ đang giữ: phải khớp watchGen hiện tại, không phụ thuộc độ phân giải đồng hồ

    // watcher báo file nguồn / cấu hình đổi (đã lọc đuôi)
    void ScanTouched(string path) { scanDirty[path.Replace('\\', '/')] = 0; Interlocked.Increment(ref scanEvents); }

    // không còn tin được lượt quét giữ lại
    void ScanInvalidate() { scanInvalid = true; Volatile.Write(ref cachedSourceRoots, null); Interlocked.Increment(ref scanEvents); }

    SourceScan CachedScan()
    {
        lock (scanLock)
        {
            var sw = Stopwatch.StartNew();
            var roots = SourceRoots();
            string key = string.Join("|", roots);
            var c = scanCache;
            long curWatchGen = Volatile.Read(ref watchGen);
            if (c != null && !scanInvalid && key == scanCacheKey && key == watchedKey && watchers.Count > 0 && curWatchGen > 0 && fullScanWatchGen == curWatchGen)
            {
                c.IsFull = false;
                if (scanDirty.IsEmpty) { c.Ms = sw.ElapsedMilliseconds; return c; }
                var dirtyDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var p in scanDirty.Keys.ToList())
                {
                    scanDirty.TryRemove(p, out _);
                    Restat(c, p);
                    if (Path.GetDirectoryName(p) is string d && d.Length > 0) dirtyDirs.Add(d.Replace('\\', '/'));
                }
                // quét nông thư mục chứa file vừa đổi (~0,03 ms / thư mục): bắt ngay file .cs / .rsp / .asmdef tạo mới hoặc xóa cùng lúc trước khi FileSystemWatcher kịp báo
                foreach (var dir in dirtyDirs) RestatSiblings(c, dir);
                c.Ms = sw.ElapsedMilliseconds;
                return c;
            }
            // quét đủ. Xóa danh sách đổi TRƯỚC khi quét: sự kiện tới trong lúc quét còn nằm lại, lần sau hỏi lại (thừa nhưng đúng)
            fullScanWatchGen = curWatchGen;
            scanDirty.Clear();
            scanInvalid = false;
            var full = FullScan(roots);
            full.Ms = sw.ElapsedMilliseconds;
            scanCache = full;
            scanCacheKey = key;
            lastFullScanTicks = DateTime.UtcNow.Ticks;
            full.IsFull = true;
            return full;
        }
    }

    internal static bool SameScanInfo(SourceScan a, SourceScan b) =>
        a != null && b != null && a.Info.Count == b.Info.Count
        && a.Info.All(kv => b.Info.TryGetValue(kv.Key, out var v) && v == kv.Value);

    static void RestatSiblings(SourceScan s, string dir)
    {
        var root = s.Roots.FirstOrDefault(r => string.Equals(dir, r.TrimEnd('/'), StringComparison.OrdinalIgnoreCase) || Under(dir + "/x", r));
        if (root == null) return;
        var seenOnDisk = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (Directory.Exists(dir))
        {
            var opts = new EnumerationOptions { RecurseSubdirectories = false, IgnoreInaccessible = true, AttributesToSkip = 0 };
            var entries = new System.IO.Enumeration.FileSystemEnumerable<(string path, DateTime mtime, long len)>(dir,
                (ref System.IO.Enumeration.FileSystemEntry e) => (e.ToFullPath(), e.LastWriteTimeUtc.UtcDateTime, e.Length), opts)
            {
                ShouldIncludePredicate = (ref System.IO.Enumeration.FileSystemEntry e) => !e.IsDirectory && !e.FileName.StartsWith(".") && Kind(e.FileName) != null,
            };
            foreach (var (fp, mtime, len) in entries)
            {
                var p = fp.Replace('\\', '/');
                seenOnDisk.Add(p);
                var rel = p[(root.TrimEnd('/').Length + 1)..].Split('/');
                bool skip = false;
                for (int i = 0; i < rel.Length; i++)
                    if (rel[i].StartsWith('.') || i < rel.Length - 1 && rel[i].EndsWith('~')) { skip = true; break; }
                if (skip) continue;
                var kind = Kind(p);
                s.AddOrUpdate(p, kind, mtime, len);
            }
        }
        string dirKey = dir.TrimEnd('/');
        if (s.ByDir.TryGetValue(dirKey, out var dirFiles) && dirFiles.Count > 0)
        {
            List<string> gone = null;
            foreach (var old in dirFiles)
                if (!seenOnDisk.Contains(old)) (gone ??= new()).Add(old);
            if (gone != null)
                foreach (var old in gone) s.RemoveFile(old, Kind(old));
        }
    }

    // hỏi lại một file: còn / mất / giờ ghi mới. Cùng luật bỏ qua như FullScan (thư mục / file '.', thư mục '~')
    static void Restat(SourceScan s, string p)
    {
        var kind = Kind(p);
        if (kind == null) return;
        var root = s.Roots.FirstOrDefault(r => Under(p, r));
        if (root == null) return;
        var rel = p[(root.TrimEnd('/').Length + 1)..].Split('/');
        for (int i = 0; i < rel.Length; i++)
            if (rel[i].StartsWith('.') || i < rel.Length - 1 && rel[i].EndsWith('~')) return;
        var fi = new FileInfo(p);
        if (fi.Exists)
            s.AddOrUpdate(p, kind, fi.LastWriteTimeUtc, fi.Length);
        else
            s.RemoveFile(p, kind);
    }

    long scanEvents; // số sự kiện watcher (VerifyScan: có sự kiện trong lúc quét đủ thì bỏ lượt đối chiếu này)

    // SpecLoop gọi khi rảnh, ngoài khóa chung (quét đủ 55–250 ms ở game lớn: không bắt lệnh của client chờ): quét đủ, so với lượt quét
    // giữ lại. Lệch (watcher lỡ sự kiện) thì ghi log và dùng lượt quét đủ
    void VerifyScan()
    {
        if (DateTime.UtcNow.Ticks - Interlocked.Read(ref lastFullScanTicks) < TimeSpan.FromSeconds(30).Ticks) return;
        List<string> roots = null;
        long events = 0;
        Gate(() => { if (scanCache != null && !scanInvalid) { roots = scanCache.Roots.ToList(); events = Interlocked.Read(ref scanEvents); } });
        if (roots == null) return;
        var full = FullScan(roots);
        Interlocked.Exchange(ref lastFullScanTicks, DateTime.UtcNow.Ticks);
        Gate(() =>
        {
            if (Interlocked.Read(ref scanEvents) != events || scanInvalid || scanCache == null) return;
            var held = CachedScan();
            if (!held.Roots.SequenceEqual(roots, StringComparer.OrdinalIgnoreCase)) return;
            int diff = full.Info.Count(kv => !held.Info.TryGetValue(kv.Key, out var v) || v != kv.Value) + held.Info.Keys.Count(k => !full.Info.ContainsKey(k));
            if (diff == 0) return;
            Log.Write($"scan cache missed {diff} file change(s) (watcher): replaced by a full scan");
            scanCache = full;
        });
    }
}

sealed partial class SourceScan
{
    public bool IsFull;
    public long InfoHash;
    public readonly Dictionary<string, HashSet<string>> ByDir = new(StringComparer.OrdinalIgnoreCase);

    internal static long EntryHash(string path, DateTime mtime, long len)
    {
        long x = unchecked((long)StringComparer.OrdinalIgnoreCase.GetHashCode(path) * (long)0x9E3779B97F4A7C15UL ^ mtime.Ticks * 31 ^ len * 0x100000001B3L);
        return x ^ (x >> 29);
    }

    static string DirOf(string p)
    {
        int i = p.LastIndexOf('/');
        return i > 0 ? p[..i] : "";
    }

    public void AddOrUpdate(string p, string kind, DateTime mtime, long len)
    {
        if (Info.TryGetValue(p, out var prev))
        {
            if (prev.mtime == mtime && prev.len == len) return;
            unchecked { InfoHash -= EntryHash(p, prev.mtime, prev.len); }
        }
        else
        {
            (kind switch { ".cs" => Cs, ".asmdef" => AsmDefs, ".asmref" => AsmRefs, _ => Rsps }).Add(p);
            var d = DirOf(p);
            if (!ByDir.TryGetValue(d, out var set)) ByDir[d] = set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            set.Add(p);
        }
        Info[p] = (mtime, len);
        unchecked { InfoHash += EntryHash(p, mtime, len); }
    }

    public void RemoveFile(string p, string kind)
    {
        if (!Info.Remove(p, out var prev)) return;
        unchecked { InfoHash -= EntryHash(p, prev.mtime, prev.len); }
        (kind switch { ".cs" => Cs, ".asmdef" => AsmDefs, ".asmref" => AsmRefs, _ => Rsps })
            .RemoveAll(x => string.Equals(x, p, StringComparison.OrdinalIgnoreCase));
        var d = DirOf(p);
        if (ByDir.TryGetValue(d, out var set))
        {
            set.Remove(p);
            if (set.Count == 0) ByDir.Remove(d);
        }
    }

    public SourceScan Clone()
    {
        var c = new SourceScan { InfoHash = InfoHash };
        c.Cs.AddRange(Cs); c.AsmDefs.AddRange(AsmDefs); c.AsmRefs.AddRange(AsmRefs); c.Rsps.AddRange(Rsps); c.Roots.AddRange(Roots);
        foreach (var kv in Info) c.Info[kv.Key] = kv.Value;
        foreach (var kv in ByDir) c.ByDir[kv.Key] = new HashSet<string>(kv.Value, StringComparer.OrdinalIgnoreCase);
        return c;
    }
}
