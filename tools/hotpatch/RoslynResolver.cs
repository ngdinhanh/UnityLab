// RoslynResolver.cs — nạp Microsoft.CodeAnalysis*.dll lúc chạy từ bản cài Unity Editor (Editor/Data/DotNetSdkRoslyn)
// để không phải đóng gói ~24 MB (~10.4 MiB nén) DLL Roslyn vào UnityLab.
// QUAN TRỌNG: file này tuyệt đối không dùng bất kỳ kiểu nào từ Microsoft.CodeAnalysis.* để JIT nạp được trước khi gắn Resolving.
using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace HotPatch;

static class RoslynResolver
{
    static int installed;
    static string[] searchDirs = Array.Empty<string>();
    public static string ResolvedDir { get; private set; }

    public static void Install(string[] args)
    {
        if (Interlocked.Exchange(ref installed, 1) != 0) return;
        searchDirs = BuildSearchDirs(args);
        ResolvedDir = searchDirs.FirstOrDefault(HasRoslyn);
        AssemblyLoadContext.Default.Resolving += Resolve;
    }

    static bool HasRoslyn(string dir)
    {
        try
        {
            return !string.IsNullOrEmpty(dir)
                && File.Exists(Path.Combine(dir, "Microsoft.CodeAnalysis.dll"))
                && File.Exists(Path.Combine(dir, "Microsoft.CodeAnalysis.CSharp.dll"));
        }
        catch { return false; }
    }

    static Assembly Resolve(AssemblyLoadContext alc, AssemblyName name)
    {
        string simple = name.Name;
        if (string.IsNullOrEmpty(simple) || simple.EndsWith(".resources", StringComparison.OrdinalIgnoreCase))
            return null;
        bool isRoslyn = simple.Equals("Microsoft.CodeAnalysis", StringComparison.OrdinalIgnoreCase)
            || simple.StartsWith("Microsoft.CodeAnalysis.", StringComparison.OrdinalIgnoreCase);
        if (!isRoslyn) return null;

        foreach (string dir in searchDirs)
        {
            string candidate = Path.Combine(dir, simple + ".dll");
            if (File.Exists(candidate))
            {
                ResolvedDir ??= dir;
                return alc.LoadFromAssemblyPath(candidate);
            }
        }
        return null;
    }

    static string Arg(string[] args, string flag)
    {
        if (args == null) return null;
        int i = Array.IndexOf(args, flag);
        return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
    }

    static string[] BuildSearchDirs(string[] args)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var list = new List<string>();
        void Add(string d)
        {
            if (string.IsNullOrWhiteSpace(d)) return;
            try
            {
                string full = Path.GetFullPath(d.Trim().Trim('"'));
                if (Directory.Exists(full) && seen.Add(full)) list.Add(full);
            }
            catch { }
        }
        void AddFromEditorExe(string exePath)
        {
            if (string.IsNullOrWhiteSpace(exePath)) return;
            try
            {
                string editorDir = Path.GetDirectoryName(Path.GetFullPath(exePath.Trim().Trim('"')));
                if (string.IsNullOrEmpty(editorDir)) return;
                Add(Path.Combine(editorDir, "Data", "DotNetSdkRoslyn"));
                Add(Path.Combine(editorDir, "Data", "Tools", "Roslyn"));
            }
            catch { }
        }

        // 1. Tham số tường minh từ client (khớp chính xác Unity Editor của project)
        Add(Arg(args, "--roslyn-dir"));

        // 2. Biến môi trường ghi đè
        Add(Environment.GetEnvironmentVariable("UNITYLAB_ROSLYN_DIR"));

        // 3. Cạnh HotPatch.dll (môi trường dev hoặc người dùng tự chép cục bộ)
        Add(AppContext.BaseDirectory);

        // 4. Cạnh dotnet.exe của chính Unity 6 (<Unity>/Editor/Data/NetCoreRuntime/dotnet.exe -> ../DotNetSdkRoslyn)
        try
        {
            string procExe = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(procExe))
            {
                string dataDir = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(procExe)!, ".."));
                Add(Path.Combine(dataDir, "DotNetSdkRoslyn"));
                Add(Path.Combine(dataDir, "Tools", "Roslyn"));
            }
        }
        catch { }

        // 5. Biến môi trường UNITY_EXE
        AddFromEditorExe(Environment.GetEnvironmentVariable("UNITY_EXE"));

        // 6. Dò đúng bản Unity từ ProjectSettings/ProjectVersion.txt của --project / --base
        string proj = Arg(args, "--base") ?? Arg(args, "--project");
        string wantVer = ReadProjectUnityVersion(proj);
        var hubRoots = UnityHubRoots();
        if (!string.IsNullOrEmpty(wantVer))
        {
            foreach (string r in hubRoots)
            {
                Add(Path.Combine(r, wantVer, "Editor", "Data", "DotNetSdkRoslyn"));
                Add(Path.Combine(r, wantVer, "Editor", "Data", "Tools", "Roslyn"));
            }
            foreach (var (ver, loc) in UnityHubEditorsV2())
            {
                if (string.Equals(ver, wantVer, StringComparison.OrdinalIgnoreCase))
                    AddFromEditorExe(loc);
            }
        }

        // 7. Fallback: bất kỳ bản Unity đã cài (ưu tiên Unity 6 và bản mới nhất)
        var installed = new List<(string ver, string rosDir)>();
        foreach (string r in hubRoots)
        {
            try
            {
                if (!Directory.Exists(r)) continue;
                foreach (string verDir in Directory.GetDirectories(r))
                {
                    string vName = Path.GetFileName(verDir);
                    string d1 = Path.Combine(verDir, "Editor", "Data", "DotNetSdkRoslyn");
                    if (HasRoslyn(d1)) installed.Add((vName, d1));
                    else
                    {
                        string d2 = Path.Combine(verDir, "Editor", "Data", "Tools", "Roslyn");
                        if (HasRoslyn(d2)) installed.Add((vName, d2));
                    }
                }
            }
            catch { }
        }
        foreach (var (ver, loc) in UnityHubEditorsV2())
        {
            try
            {
                string edDir = Path.GetDirectoryName(loc);
                if (string.IsNullOrEmpty(edDir)) continue;
                string d1 = Path.Combine(edDir, "Data", "DotNetSdkRoslyn");
                if (HasRoslyn(d1)) installed.Add((ver ?? "", d1));
            }
            catch { }
        }
        installed.Sort((a, b) => CompareUnityVersionDesc(a.ver, b.ver));
        foreach (var (_, rosDir) in installed) Add(rosDir);

        return list.ToArray();
    }

    static string ReadProjectUnityVersion(string project)
    {
        if (string.IsNullOrWhiteSpace(project)) return null;
        try
        {
            string f = Path.Combine(project, "ProjectSettings", "ProjectVersion.txt");
            if (!File.Exists(f)) return null;
            var m = Regex.Match(File.ReadAllText(f), @"m_EditorVersion:\s*(\S+)");
            return m.Success ? m.Groups[1].Value : null;
        }
        catch { return null; }
    }

    static List<string> UnityHubRoots()
    {
        var roots = new List<string>();
        try
        {
            string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            if (!string.IsNullOrEmpty(appData))
            {
                string secFile = Path.Combine(appData, "UnityHub", "secondaryInstallPath.json");
                if (File.Exists(secFile))
                {
                    string sec = JsonSerializer.Deserialize<string>(File.ReadAllText(secFile));
                    if (!string.IsNullOrWhiteSpace(sec)) roots.Add(sec);
                }
            }
        }
        catch { }
        roots.Add(@"C:\Program Files\Unity\Hub\Editor");
        return roots;
    }

    static List<(string ver, string loc)> UnityHubEditorsV2()
    {
        var list = new List<(string, string)>();
        try
        {
            string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            if (string.IsNullOrEmpty(appData)) return list;
            string f = Path.Combine(appData, "UnityHub", "editors-v2.json");
            if (!File.Exists(f)) return list;
            using var doc = JsonDocument.Parse(File.ReadAllText(f));
            if (!doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array) return list;
            foreach (var item in data.EnumerateArray())
            {
                string ver = item.TryGetProperty("version", out var v) ? v.GetString() : null;
                if (!item.TryGetProperty("location", out var loc)) continue;
                if (loc.ValueKind == JsonValueKind.String) list.Add((ver, loc.GetString()));
                else if (loc.ValueKind == JsonValueKind.Array)
                {
                    foreach (var el in loc.EnumerateArray())
                        if (el.ValueKind == JsonValueKind.String) { list.Add((ver, el.GetString())); break; }
                }
            }
        }
        catch { }
        return list;
    }

    static int CompareUnityVersionDesc(string a, string b)
    {
        bool a6 = a != null && a.StartsWith("6000.", StringComparison.Ordinal);
        bool b6 = b != null && b.StartsWith("6000.", StringComparison.Ordinal);
        if (a6 != b6) return b6.CompareTo(a6);
        return string.Compare(b ?? "", a ?? "", StringComparison.OrdinalIgnoreCase);
    }
}
