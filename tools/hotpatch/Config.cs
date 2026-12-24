// Dấu cấu hình biên dịch: .asmdef / .asmref / .rsp, Packages/manifest.json, define trong ProjectSettings.asset, và các file .cs Unity
// không biên dịch (không thuộc assembly nào). Đổi một trong số đó (assembly mới, tham chiếu mới, define mới, file chuyển sang assembly
// khác) thì Unity phải biên dịch lại; vá nóng và kiểm nhanh vẫn dùng thông tin cũ nên có thể vá sai / báo lỗi sai. Dấu chụp sau mỗi lần
// biên dịch đủ (Snapshot), lưu ra đĩa cùng mốc.
//
// Mã nguồn trên đĩa được quét MỘT lượt mỗi lệnh (SourceScan): Assets, package nhúng trong Packages/ và package "file:" của
// manifest.json. Trước đây quét riêng 6–7 lượt, chỉ trong Assets: ~0,2 s mỗi lần compile trên game 16 nghìn file, và file .cs mới
// trong package không được thấy (compile trả "không có code đổi" trong khi file mới chưa được biên dịch).
using System.Diagnostics;
using System.IO.Enumeration;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace HotPatch;

// file mã nguồn / cấu hình biên dịch trên đĩa lúc này (đường dẫn đầy đủ, dấu '/')
sealed partial class SourceScan
{
    public readonly List<string> Cs = new(), AsmDefs = new(), AsmRefs = new(), Rsps = new();
    public long Ms;
    // giờ ghi + cỡ của mọi file đã quét (lấy luôn từ lượt duyệt thư mục): tìm file đổi / dựng bản kiểm nhanh khỏi hỏi hệ điều hành từng
    // file (~1700 file x 3 lần = ~150 ms mỗi lần compile trên large project)
    public readonly Dictionary<string, (DateTime mtime, long len)> Info = new(StringComparer.OrdinalIgnoreCase);
    public readonly List<string> Roots = new();

    // giờ ghi + cỡ của file (null: không có trên đĩa). File ngoài các thư mục đã quét (hiếm): hỏi hệ điều hành như cũ
    public (DateTime mtime, long len)? Stat(string path)
    {
        if (Info.TryGetValue(path, out var i)) return i;
        if (Covers(path)) return null;
        var fi = new FileInfo(path);
        return fi.Exists ? (fi.LastWriteTimeUtc, fi.Length) : null;
    }

    // file .cs trong thư mục đã quét mà không có trong Info = không tồn tại (hoặc nằm trong thư mục ẩn / ~ mà Unity cũng bỏ qua)
    bool Covers(string path) => path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) &&
                                Roots.Any(r => path.StartsWith(r.TrimEnd('/') + "/", StringComparison.OrdinalIgnoreCase));
}

sealed partial class Patcher
{
    readonly object configLock = new object();
    Dictionary<string, string> configStamp; // khóa -> dấu (giờ ghi, nội dung khối define, "" cho file .cs Unity không biên dịch)
    const string VersionKey = "_v";
    const string Version = "2";            // dạng dấu: đổi thì dấu cũ coi như chưa có
    const string CsPrefix = "cs:";          // file .cs có trên đĩa mà Unity không biên dịch (asmdef có defineConstraints chưa thỏa, test của package...)

    static string ConfigFile => Path.Combine(Paths.Data, "hotpatch-base", "_config.txt");

    sealed record class KnownSourcesCache(Ctx Ctx, HashSet<string> Sources);
    KnownSourcesCache knownCache;

    // thư mục Unity lấy mã nguồn mà người dùng sửa được: Assets, package nhúng (Packages/<tên>/package.json), package "file:" của
    // manifest.json. Library/PackageCache không tính (Unity chép lại từ cache). Tính lại mỗi lệnh (~1 ms): package nhúng thêm vào lúc
    // Unity chưa refresh thì ctx chưa đổi mà file của nó vẫn phải được thấy.
    // phần đắt là đọc + phân tích manifest.json (~0,5–1 ms mỗi lệnh, nằm trên đường tự áp): nhớ danh sách package "file:" theo giờ ghi
    // của manifest. Package nhúng (Packages/<tên>/package.json) vẫn dò mỗi lệnh (rẻ, và thêm package.json vào thư mục có sẵn không đổi giờ
    // ghi của Packages)
    sealed record class CachedFileDeps(string Key, List<string> Deps);
    sealed record class CachedRoots(string Project, long PkMtime, long ManifestMtime, long Ticks, List<string> Roots);
    CachedFileDeps fileDeps;
    CachedRoots cachedSourceRoots;
    static readonly Regex rxPsScriptingDefines = new(@"^(\s*)scriptingDefineSymbols:.*\n(?:\1\s+.*\n)*", RegexOptions.Compiled | RegexOptions.Multiline);
    static readonly Regex rxPsExtraArgs = new(@"^(\s*)additionalCompilerArguments:.*\n(?:\1\s+.*\n)*", RegexOptions.Compiled | RegexOptions.Multiline);

    List<string> SourceRoots()
    {
        string pk = Path.Combine(ctx.Project, "Packages");
        string manifest = Path.Combine(pk, "manifest.json");
        long nowTicks = Environment.TickCount64;
        long pkMtime = Directory.Exists(pk) ? Directory.GetLastWriteTimeUtc(pk).Ticks : -1;
        long manifestMtime = pkMtime >= 0 && File.Exists(manifest) ? File.GetLastWriteTimeUtc(manifest).Ticks : -1;
        var cached = Volatile.Read(ref cachedSourceRoots);
        if (!scanInvalid && cached != null &&
            string.Equals(cached.Project, ctx.Project, StringComparison.OrdinalIgnoreCase) &&
            cached.PkMtime == pkMtime && cached.ManifestMtime == manifestMtime &&
            nowTicks - cached.Ticks < 1000)
            return cached.Roots;

        var list = new List<string> { Paths.Norm(Path.Combine(ctx.Project, "Assets")) };
        if (pkMtime >= 0)
        {
            foreach (var d in Directory.GetDirectories(pk))
                if (File.Exists(Path.Combine(d, "package.json"))) list.Add(Paths.Norm(d));
            string key = manifest + "|" + manifestMtime;
            var curDeps = Volatile.Read(ref fileDeps);
            if (curDeps == null || curDeps.Key != key)
            {
                var deps = new List<string>();
                try
                {
                    if (manifestMtime >= 0)
                    {
                        using var doc = JsonDocument.Parse(Shared.ReadAllText(manifest));
                        foreach (var dep in doc.RootElement.GetProperty("dependencies").EnumerateObject())
                        {
                            if (dep.Value.ValueKind != JsonValueKind.String || dep.Value.GetString() is not { } v || !v.StartsWith("file:", StringComparison.OrdinalIgnoreCase)) continue;
                            var p = v[5..];
                            deps.Add(Path.IsPathRooted(p) ? p : Path.Combine(pk, p));
                        }
                    }
                }
                catch (Exception ex) { Log.Swallow("Config.Manifest", ex); }
                curDeps = new CachedFileDeps(key, deps);
                Volatile.Write(ref fileDeps, curDeps);
            }
            foreach (var full in curDeps.Deps)
                if (Directory.Exists(full)) list.Add(Paths.Norm(full)); // file:x.tgz thì không phải thư mục: Unity giải nén vào cache
        }
        // bỏ trùng và thư mục nằm trong thư mục khác của danh sách
        var roots = new List<string>();
        foreach (var r in list.Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(x => x.Length))
            if (!roots.Any(x => Under(r, x))) roots.Add(r);
        Volatile.Write(ref cachedSourceRoots, new CachedRoots(ctx.Project, pkMtime, manifestMtime, nowTicks, roots));
        return roots;
    }

    static bool Under(string path, string dir) => path.StartsWith(dir.TrimEnd('/') + "/", StringComparison.OrdinalIgnoreCase);

    // mọi file nguồn Unity đang biên dịch (theo ctx) — thread-safe khi CodeIntel đọc song song ngoài rwGate
    HashSet<string> KnownSources(Ctx targetCtx = null)
    {
        var curCtx = targetCtx ?? ctx;
        if (curCtx == null) return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var cached = Volatile.Read(ref knownCache);
        if (cached != null && ReferenceEquals(cached.Ctx, curCtx)) return cached.Sources;
        var set = new HashSet<string>(curCtx.Assemblies.SelectMany(a => a.Sources), StringComparer.OrdinalIgnoreCase);
        Volatile.Write(ref knownCache, new KnownSourcesCache(curCtx, set));
        return set;
    }

    // Một lượt duyệt mỗi thư mục gốc. Bỏ thư mục / file bắt đầu bằng '.' và thư mục kết thúc bằng '~' như Unity (.git, Samples~...).
    // Có watcher đang theo dõi đúng các thư mục này (ScanCache.cs): dùng lượt quét trước + cập nhật file watcher báo đổi
    SourceScan ScanSources() => CachedScan();

    SourceScan FullScan(List<string> roots)
    {
        var sw = Stopwatch.StartNew();
        var scan = new SourceScan();
        var opts = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = 0 };
        foreach (var root in roots)
        {
            if (!Directory.Exists(root)) continue;
            scan.Roots.Add(root);
            var files = new FileSystemEnumerable<(string path, DateTime mtime, long len)>(root,
                (ref FileSystemEntry e) => (e.ToFullPath(), e.LastWriteTimeUtc.UtcDateTime, e.Length), opts)
            {
                ShouldIncludePredicate = (ref FileSystemEntry e) => !e.IsDirectory && !e.FileName.StartsWith(".") && Kind(e.FileName) != null,
                ShouldRecursePredicate = (ref FileSystemEntry e) => !e.FileName.StartsWith(".") && !e.FileName.EndsWith("~"),
            };
            foreach (var (f, mtime, len) in files)
            {
                var n = f.Replace('\\', '/');
                scan.AddOrUpdate(n, Kind(n), mtime, len);
            }
        }
        scan.Ms = sw.ElapsedMilliseconds;
        return scan;
    }

    static string Kind(ReadOnlySpan<char> name)
    {
        if (name.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)) return ".cs";
        if (name.EndsWith(".asmdef", StringComparison.OrdinalIgnoreCase)) return ".asmdef";
        if (name.EndsWith(".asmref", StringComparison.OrdinalIgnoreCase)) return ".asmref";
        if (name.EndsWith(".rsp", StringComparison.OrdinalIgnoreCase)) return ".rsp";
        return null;
    }

    ((string, long, long) stamp, List<(string key, string hash)> values) psDefines;

    Dictionary<string, string> ConfigNow(SourceScan scan)
    {
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [VersionKey] = Version };
        // giờ ghi lấy từ lượt quét (đã có), không hỏi hệ điều hành từng file
        foreach (var f in scan.AsmDefs.Concat(scan.AsmRefs).Concat(scan.Rsps))
            d[Paths.Rel(f)] = (scan.Stat(f)?.mtime ?? File.GetLastWriteTimeUtc(f)).Ticks.ToString();
        var manifest = Path.Combine(ctx.Project, "Packages", "manifest.json");
        if (File.Exists(manifest)) d["Packages/manifest.json"] = File.GetLastWriteTimeUtc(manifest).Ticks.ToString();
        // ProjectSettings.asset bị Unity ghi lại vì đủ thứ lý do: chỉ lấy phần define và tham số trình biên dịch.
        // Đọc + regex + băm cả file mỗi lệnh (~1–3 ms): nhớ theo giờ ghi + cỡ
        var ps = Path.Combine(ctx.Project, "ProjectSettings", "ProjectSettings.asset");
        var psi = new FileInfo(ps);
        if (psi.Exists)
        {
            var stamp = (ps, psi.LastWriteTimeUtc.Ticks, psi.Length);
            if (psDefines.stamp != stamp)
            {
                var text = Shared.ReadAllText(ps);
                var found = new List<(string, string)>();
                foreach (var (key, rx) in new[] { ("scriptingDefineSymbols", rxPsScriptingDefines), ("additionalCompilerArguments", rxPsExtraArgs) })
                {
                    var m = rx.Match(text);
                    if (m.Success) found.Add(("ProjectSettings:" + key, Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(m.Value)))));
                }
                psDefines = (stamp, found);
            }
            foreach (var (key, hash) in psDefines.values) d[key] = hash;
        }
        // file .cs không thuộc assembly nào của Unity: lúc biên dịch đủ có mà Unity vẫn bỏ (asmdef có defineConstraints chưa thỏa, test của
        // package không nằm trong testables...) thì lần sau không coi là file mới nữa; có sau lần biên dịch đó thì là file mới
        var k = KnownSources();
        foreach (var f in scan.Cs)
            if (!k.Contains(f)) d[CsPrefix + Paths.Rel(f)] = "";
        return d;
    }

    string FullOf(string rel) => Path.IsPathRooted(rel) ? rel : Path.Combine(ctx.Project, rel);

    Dictionary<string, string> EnsureConfigStamp()
    {
        lock (configLock)
        {
            configStamp ??= LoadConfig();
            return configStamp;
        }
    }

    // so với dấu lúc biên dịch đủ gần nhất -> (lý do, config): config = cấu hình biên dịch đổi (asmdef, define...: kiểm nhanh cũng không
    // tin được), không config = file .cs mới Unity chưa biết (kiểm nhanh vẫn kiểm được). Giống -> (null, false).
    (string why, bool config) ConfigChanged(SourceScan scan)
    {
        var stamp = EnsureConfigStamp();
        var now = ConfigNow(scan);
        if (stamp == null)
        {
            // chưa có dấu (lần đầu, hoặc dấu dạng cũ): coi cấu hình hiện tại là đã biên dịch
            var fresh = DropFresh(now);
            SaveConfig(now);
            return (fresh == null ? null : "new file " + fresh, false);
        }
        string cfg = null, cs = null;
        Dictionary<string, string> updated = null;
        foreach (var key in now.Keys.Union(stamp.Keys).ToList())
        {
            now.TryGetValue(key, out var a);
            stamp.TryGetValue(key, out var b);
            if (a == b) continue;
            if (key.StartsWith(CsPrefix))
            {
                if (a != null) cs ??= "new file " + key[CsPrefix.Length..]; // file Unity bỏ qua bị xóa: không ảnh hưởng gì
            }
            else if (a != null && SeenByLastCompile(key))
            {
                updated ??= new Dictionary<string, string>(stamp, StringComparer.OrdinalIgnoreCase);
                updated[key] = a;
            }
            else cfg ??= key + (a == null ? " (deleted)" : b == null ? " (new)" : "");
        }
        if (updated != null) SaveConfig(updated);
        return cfg != null ? (cfg, true) : (cs, false);
    }

    // file cấu hình (asmdef, asmref, rsp, manifest: dấu là giờ ghi) đổi TRƯỚC lần biên dịch đủ gần nhất (DLL mới hơn): Unity đã biên dịch
    // với nó, chỉ là lúc đó không ai chụp mốc (daemon chưa chạy, hoặc bản build cũ khi compile --no-hot) -> không bắt biên dịch đủ thêm lần
    // nữa. Biên dịch hỏng thì DLL không đổi nên vẫn tính là đổi.
    // So với DLL của chính các assembly chịu ảnh hưởng của file đó (không phải DLL mới nhất của cả project): asmdef của A đổi, A biên dịch
    // hỏng mà B (không liên quan) biên dịch xong sau đó thì thay đổi của A vẫn chưa được biên dịch. Không biết assembly nào -> coi là đổi.
    bool SeenByLastCompile(string key)
    {
        if (key.Contains(':') && !Path.IsPathRooted(key)) return false; // "ProjectSettings:..." (băm), khóa phiên bản
        var f = FullOf(key);
        if (!File.Exists(f)) return false;
        var owners = ConfigOwners(f);
        if (owners.Count == 0) return false;
        var fileTime = File.GetLastWriteTimeUtc(f);
        // mọi assembly chịu ảnh hưởng đều đã biên dịch lại sau lần sửa file
        return owners.All(a => File.Exists(a.Output) && fileTime < File.GetLastWriteTimeUtc(a.Output));
    }

    // assembly mà một file cấu hình biên dịch tác động: manifest.json -> mọi assembly; .asmdef -> assembly của nó; .rsp -> assembly dùng nó;
    // còn lại (.asmref, .rsp không ai khai) -> assembly có mã nguồn nằm dưới thư mục của file
    List<AsmInfo> ConfigOwners(string file)
    {
        var editable = ctx.Assemblies.Where(Editable).ToList();
        var n = Paths.Norm(file);
        if (Path.GetFileName(n).Equals("manifest.json", StringComparison.OrdinalIgnoreCase)) return editable;
        bool Same(string p) => !string.IsNullOrEmpty(p) && string.Equals(Paths.Norm(p), n, StringComparison.OrdinalIgnoreCase);
        if (n.EndsWith(".asmdef", StringComparison.OrdinalIgnoreCase))
        {
            var own = editable.Where(a => Same(a.AsmDef)).ToList();
            if (own.Count > 0) return own;
        }
        if (n.EndsWith(".rsp", StringComparison.OrdinalIgnoreCase))
        {
            var users = editable.Where(a => a.ResponseFiles?.Any(Same) == true).ToList();
            if (users.Count > 0) return users;
        }
        var dir = Path.GetDirectoryName(n)?.Replace('\\', '/');
        return string.IsNullOrEmpty(dir) ? new List<AsmInfo>() : editable.Where(a => a.Sources.Any(s => Under(s, dir))).ToList();
    }

    // Chưa có dấu cũ để biết file .cs lạ nào có từ trước: file lạ mới hơn mọi DLL thì có lẽ vừa thêm sau lần biên dịch -> bỏ khỏi danh
    // sách "Unity bỏ" (để lần sau vẫn là file mới). -> file đầu tiên bị bỏ (null: không có)
    string DropFresh(Dictionary<string, string> now)
    {
        var newest = ctx.Assemblies.Where(a => File.Exists(a.Output)).Select(a => File.GetLastWriteTimeUtc(a.Output)).DefaultIfEmpty(DateTime.MinValue).Max();
        string fresh = null;
        foreach (var key in now.Keys.Where(x => x.StartsWith(CsPrefix)).ToList())
            if (File.GetLastWriteTimeUtc(FullOf(key[CsPrefix.Length..])) > newest) { now.Remove(key); fresh ??= key[CsPrefix.Length..]; }
        return fresh;
    }

    // Unity refresh mà không biên dịch lúc đang Play (có thể hoãn tới khi thoát Play): ghi nhận cấu hình đã được xem, nhưng giữ danh sách
    // file .cs "Unity bỏ" cũ: file mới thêm mà Unity chỉ hoãn biên dịch không được coi là Unity bỏ. (Không Play mà refresh xong vẫn không
    // biên dịch thì file lạ đúng là Unity bỏ: ghi nhận luôn, không thì lần sau lại báo "file mới" mãi.)
    Dictionary<string, string> KeepCsEntries(Dictionary<string, string> now)
    {
        var stamp = EnsureConfigStamp();
        var d = now.Where(kv => !kv.Key.StartsWith(CsPrefix)).ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.OrdinalIgnoreCase);
        if (stamp == null)
        {
            DropFresh(now);
            foreach (var kv in now.Where(kv => kv.Key.StartsWith(CsPrefix))) d[kv.Key] = kv.Value;
        }
        else
            foreach (var kv in stamp.Where(kv => kv.Key.StartsWith(CsPrefix))) d[kv.Key] = kv.Value;
        return d;
    }

    // file .cs Unity đã bỏ qua lúc biên dịch đủ gần nhất (không phải file mới)
    bool IgnoredByUnity(string file)
    {
        var key = CsPrefix + Paths.Rel(file);
        lock (configLock)
        {
            configStamp ??= LoadConfig(); // kiểm nhanh có thể chạy trước ConfigChanged (vá nóng bị tắt ngay từ đầu: game có gói Hot Reload...)
            return configStamp != null && configStamp.ContainsKey(key);
        }
    }

    void SaveConfig(Dictionary<string, string> d)
    {
        lock (configLock)
        {
            configStamp = d;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(ConfigFile));
                File.WriteAllLines(ConfigFile, d.Select(kv => kv.Key + "\t" + kv.Value));
            }
            catch (Exception ex) { Log.Swallow("Config.SaveConfig", ex); }
        }
    }

    static Dictionary<string, string> LoadConfig()
    {
        try
        {
            if (!File.Exists(ConfigFile)) return null;
            var d = Shared.ReadAllLines(ConfigFile).Select(l => l.Split('\t')).Where(p => p.Length == 2)
                .ToDictionary(p => p[0], p => p[1], StringComparer.OrdinalIgnoreCase);
            return d.TryGetValue(VersionKey, out var v) && v == Version ? d : null;
        }
        catch (Exception ex) { Log.Swallow("Config.LoadConfig", ex); return null; }
    }
}
