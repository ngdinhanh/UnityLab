using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Loader;
using System.Text;
using HotPatch;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Emit;
using Microsoft.CodeAnalysis.Text;
using Xunit;

[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace HotPatch.Tests;

internal sealed class TempProject : IDisposable
{
    public string Root { get; }
    public string AssetsDir { get; }
    public string ScriptAssembliesDir { get; }
    public string BridgeDll { get; }
    public string DataDir { get; }
    public List<string> ExtraRefs { get; } = new();
    public long Domain { get; private set; } = 1000001;
    public object PatcherInstance { get; private set; }

    private static readonly Assembly HotPatchAsm = typeof(Ctx).Assembly;
    private static readonly Type PatcherType = HotPatchAsm.GetType("HotPatch.Patcher", throwOnError: true)!;
    private static readonly Type PathsType = HotPatchAsm.GetType("HotPatch.Paths", throwOnError: true)!;
    private static readonly Type BridgeType = HotPatchAsm.GetType("HotPatch.Bridge", throwOnError: true)!;

    public TempProject()
    {
        Root = Path.Combine(Path.GetTempPath(), "ul-hp-test-" + Guid.NewGuid().ToString("N")[..10]);
        AssetsDir = Path.Combine(Root, "Assets");
        ScriptAssembliesDir = Path.Combine(Root, "Library", "ScriptAssemblies");
        DataDir = Path.Combine(Root, "Library", "UnityLab");
        Directory.CreateDirectory(AssetsDir);
        Directory.CreateDirectory(Path.Combine(Root, "Packages"));
        Directory.CreateDirectory(Path.Combine(Root, "ProjectSettings"));
        Directory.CreateDirectory(ScriptAssembliesDir);
        Directory.CreateDirectory(DataDir);
        File.WriteAllText(Path.Combine(Root, "Packages", "manifest.json"), "{\"dependencies\":{}}\n");
        File.WriteAllText(Path.Combine(Root, "ProjectSettings", "ProjectVersion.txt"), "m_EditorVersion: 6000.3.25f1\n");
        File.WriteAllText(Path.Combine(Root, "ProjectSettings", "ProjectSettings.asset"), "%YAML 1.1\n");

        // Compile a lightweight UnityLab.Editor.dll + UnityEngine/UnityEditor stub DLL so Roslyn/HotPatch has full symbols
        BridgeDll = Path.Combine(ScriptAssembliesDir, "UnityLab.Editor.dll");
        var bridgeSrc = Path.Combine(Root, "Temp", "BridgeStub.cs");
        Directory.CreateDirectory(Path.GetDirectoryName(bridgeSrc)!);
        File.WriteAllText(bridgeSrc, BridgeStubSource);
        CompileAssembly("UnityLab.Editor", new[] { bridgeSrc }, BridgeDll, Array.Empty<string>());

        SetStaticPaths();
        PatcherInstance = Activator.CreateInstance(PatcherType)!;
    }

    private static void SetStaticMember(Type t, string name, object value)
    {
        var p = t.GetProperty(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
        if (p != null) { p.SetValue(null, value); return; }
        var f = t.GetField(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
        if (f != null) { f.SetValue(null, value); return; }
        throw new MissingMemberException(t.FullName, name);
    }

    public void SetStaticPaths()
    {
        SetStaticMember(PathsType, "Project", Root);
        SetStaticMember(PathsType, "ClientProject", Root);
        SetStaticMember(PathsType, "Data", DataDir);
        SetStaticMember(PathsType, "Base", null);
        SetStaticMember(PathsType, "Tag", "");
        SetStaticMember(BridgeType, "Namespace", "UnityLab");
    }

    public string WriteSource(string relPath, string code, DateTime? utcTime = null)
    {
        string full = Path.Combine(AssetsDir, relPath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, code, new UTF8Encoding(false));
        if (utcTime.HasValue) File.SetLastWriteTimeUtc(full, utcTime.Value);
        return full.Replace('\\', '/');
    }

    public static IReadOnlyList<MetadataReference> BclReferences()
    {
        var tpa = (AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") as string ?? "")
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var list = new List<MetadataReference>();
        foreach (var p in tpa)
        {
            if (File.Exists(p) && seen.Add(Path.GetFileName(p)))
                list.Add(MetadataReference.CreateFromFile(p));
        }
        return list;
    }

    public string CompileAssembly(
        string asmName,
        IEnumerable<string> sourceFiles,
        string outputDll = null,
        IEnumerable<string> extraRefs = null,
        bool emitPdb = true,
        bool allowUnsafe = false,
        OptimizationLevel opt = OptimizationLevel.Debug,
        string[] defines = null)
    {
        outputDll ??= Path.Combine(ScriptAssembliesDir, asmName + ".dll");
        Directory.CreateDirectory(Path.GetDirectoryName(outputDll)!);
        var parseOpts = new CSharpParseOptions(LanguageVersion.CSharp10, preprocessorSymbols: defines);
        var trees = sourceFiles.Select(f =>
        {
            using var fs = File.OpenRead(f);
            return CSharpSyntaxTree.ParseText(SourceText.From(fs, Encoding.UTF8), parseOpts, f);
        }).ToList();
        var refs = new List<MetadataReference>(BclReferences());
        foreach (var r in extraRefs ?? Array.Empty<string>())
        {
            if (File.Exists(r)) refs.Add(MetadataReference.CreateFromFile(r));
        }
        var comp = CSharpCompilation.Create(
            asmName,
            trees,
            refs,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, optimizationLevel: opt, allowUnsafe: allowUnsafe));
        string pdbPath = Path.ChangeExtension(outputDll, ".pdb");
        if (emitPdb)
        {
            using var pe = File.Create(outputDll);
            using var pdb = File.Create(pdbPath);
            var res = comp.Emit(pe, pdb, options: new EmitOptions(debugInformationFormat: DebugInformationFormat.PortablePdb));
            Assert.True(res.Success, asmName + " baseline compile failed: " + string.Join("\n", res.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)));
        }
        else
        {
            using var pe = File.Create(outputDll);
            var res = comp.Emit(pe);
            Assert.True(res.Success, asmName + " baseline compile failed: " + string.Join("\n", res.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)));
            if (File.Exists(pdbPath)) File.Delete(pdbPath);
        }
        return outputDll;
    }

    public AsmInfo BuildAsmInfo(string name, string dllPath, IEnumerable<string> sources, IEnumerable<string> refs = null, IEnumerable<string> analyzers = null, string[] defines = null)
    {
        var allRefs = new List<string>();
        var tpa = (AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") as string ?? "")
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
        allRefs.AddRange(tpa.Where(File.Exists));
        if (File.Exists(BridgeDll)) allRefs.Add(BridgeDll);
        if (refs != null) allRefs.AddRange(refs);
        return new AsmInfo
        {
            Name = name,
            Output = dllPath.Replace('\\', '/'),
            Sources = sources.Select(s => s.Replace('\\', '/')).ToList(),
            References = allRefs.Select(r => r.Replace('\\', '/')).Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
            Defines = defines?.ToList() ?? new List<string>(),
            LangVersion = "10",
            Stamp = File.GetLastWriteTimeUtc(dllPath).Ticks.ToString(),
            Analyzers = analyzers?.Select(a => a.Replace('\\', '/')).ToList() ?? new List<string>(),
            Loaded = true,
        };
    }

    public Ctx MakeCtx(params AsmInfo[] asms)
    {
        var bridgeAsm = new AsmInfo
        {
            Name = "UnityLab.Editor",
            Output = BridgeDll.Replace('\\', '/'),
            Sources = new List<string>(),
            References = new List<string>(),
            Stamp = File.GetLastWriteTimeUtc(BridgeDll).Ticks.ToString(),
            Loaded = true,
        };
        var list = new List<AsmInfo>(asms) { bridgeAsm };
        return new Ctx
        {
            Project = Root.Replace('\\', '/'),
            Domain = Domain,
            CodeOptimization = "Debug",
            Supported = true,
            InlineCheck = true,
            HotFields = true,
            NewTypes = true,
            HotRef = true,
            CrossAsm = true,
            CoroutineMessages = true,
            SwapAbi = true,
            Assemblies = list,
        };
    }

    public object Snapshot(Ctx ctx)
    {
        SetStaticPaths();
        var m = PatcherType.GetMethod("Snapshot", BindingFlags.Public | BindingFlags.Instance)!;
        return m.Invoke(PatcherInstance, new object[] { new Request { Domain = ctx.Domain, Ctx = ctx } })!;
    }

    public PatchResult Patch(Ctx ctx, bool force = false, bool noPartial = false, string codeOpt = "Debug")
    {
        SetStaticPaths();
        ctx.CodeOptimization = codeOpt;
        var m = PatcherType.GetMethod("Patch", BindingFlags.Public | BindingFlags.Instance)!;
        return (PatchResult)m.Invoke(PatcherInstance, new object[] { new Request { Domain = ctx.Domain, Ctx = ctx, Force = force, NoPartial = noPartial } })!;
    }

    public object Check(Ctx ctx)
    {
        SetStaticPaths();
        var m = PatcherType.GetMethod("Check", BindingFlags.Public | BindingFlags.Instance)!;
        return m.Invoke(PatcherInstance, new object[] { new Request { Domain = ctx.Domain, Ctx = ctx } })!;
    }

    public object Eval(Ctx ctx, string code)
    {
        SetStaticPaths();
        var m = PatcherType.GetMethod("Eval", BindingFlags.Public | BindingFlags.Instance)!;
        return m.Invoke(PatcherInstance, new object[] { new Request { Domain = ctx.Domain, Ctx = ctx, Code = code } })!;
    }

    public object CodeUnityMap(Ctx ctx, string kind = null, string file = null)
    {
        SetStaticPaths();
        var m = PatcherType.GetMethod("CodeUnityMap", BindingFlags.Public | BindingFlags.Instance)!;
        return m.Invoke(PatcherInstance, new object[] { new Request { Domain = ctx.Domain, Ctx = ctx, Kind = kind, File = file } })!;
    }

    public object CodeSym(Ctx ctx, string symbol = null, string file = null, int? line = null, int? col = null)
    {
        SetStaticPaths();
        var m = PatcherType.GetMethod("CodeSym", BindingFlags.Public | BindingFlags.Instance)!;
        return m.Invoke(PatcherInstance, new object[] { new Request { Domain = ctx.Domain, Ctx = ctx, Symbol = symbol, File = file, Line = line, Column = col } })!;
    }

    public object CodeXref(Ctx ctx, string symbol = null)
    {
        SetStaticPaths();
        var m = PatcherType.GetMethod("CodeXref", BindingFlags.Public | BindingFlags.Instance)!;
        return m.Invoke(PatcherInstance, new object[] { new Request { Domain = ctx.Domain, Ctx = ctx, Symbol = symbol } })!;
    }

    public object CodeImpact(Ctx ctx, string symbol = null)
    {
        SetStaticPaths();
        var m = PatcherType.GetMethod("CodeImpact", BindingFlags.Public | BindingFlags.Instance)!;
        return m.Invoke(PatcherInstance, new object[] { new Request { Domain = ctx.Domain, Ctx = ctx, Symbol = symbol } })!;
    }

    public object Untrace(Ctx ctx)
    {
        SetStaticPaths();
        var m = PatcherType.GetMethod("Untrace", BindingFlags.Public | BindingFlags.Instance)!;
        return m.Invoke(PatcherInstance, new object[] { new Request { Domain = ctx.Domain, Ctx = ctx } })!;
    }

    public static byte[] GetPatchDllBytes(AsmPatch patch)
    {
        if (patch.DllBytes != null) return patch.DllBytes;
        if (!string.IsNullOrEmpty(patch.Dll)) return Convert.FromBase64String(patch.Dll);
        return Array.Empty<byte>();
    }

    public static TProp GetAnonProp<TProp>(object obj, string propName)
    {
        Assert.NotNull(obj);
        var p = obj.GetType().GetProperty(propName, BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase);
        Assert.True(p != null, $"Missing property '{propName}' on {obj.GetType().FullName}");
        return (TProp)p!.GetValue(obj)!;
    }

    public void Dispose()
    {
        try { Directory.Delete(Root, recursive: true); } catch { }
    }

    private const string BridgeStubSource = @"
using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace UnityEngine
{
    public class Object {}
    public class Component : Object {}
    public class Behaviour : Component {}
    public class MonoBehaviour : Behaviour {}
    public class ScriptableObject : Object {}
    [AttributeUsage(AttributeTargets.All)]
    public sealed class TooltipAttribute : Attribute { public TooltipAttribute(string s) {} }
    [AttributeUsage(AttributeTargets.Field)]
    public sealed class SerializeField : Attribute {}
    [AttributeUsage(AttributeTargets.Field)]
    public sealed class SerializeReference : Attribute {}
    public static class Debug { public static void Log(object m) {} }
}

namespace UnityEngine.Serialization
{
    [AttributeUsage(AttributeTargets.Field)]
    public sealed class FormerlySerializedAsAttribute : Attribute { public FormerlySerializedAsAttribute(string oldName) {} }
}

namespace UnityEngine.SceneManagement { public static class SceneManager {} }
namespace UnityEditor.SceneManagement { public static class EditorSceneManager {} }

namespace UnityEditor
{
    public class Editor : UnityEngine.ScriptableObject {}
    public class EditorWindow : UnityEngine.ScriptableObject {}
    public class PropertyDrawer {}
}

namespace Unity.Jobs
{
    public interface IJob { void Execute(); }
    public interface IJobParallelFor { void Execute(int index); }
    public interface IJobFor { void Execute(int index); }
}

namespace Unity.Burst
{
    [AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct | AttributeTargets.Method)]
    public sealed class BurstCompileAttribute : Attribute {}
}

namespace UnityLab
{
    public delegate ref T HotRefGetter<T>(object closure);
    public sealed class HotFieldBox<T> { public T f; }

    public static class HotRef
    {
        public static ref T F<T>(ref HotRefGetter<T> cache, object o, string name)
            => throw new NotImplementedException(""Test stub"");
    }

    public static class HotFields
    {
        static readonly ConditionalWeakTable<object, Dictionary<string, object>> Instances = new();
        static readonly Dictionary<string, object> Statics = new();
        public static HotFieldBox<T> Get<T>(object owner, string key, Func<T> init)
        {
            var map = Instances.GetOrCreateValue(owner);
            lock (map)
            {
                if (!map.TryGetValue(key, out var box))
                {
                    box = new HotFieldBox<T> { f = init != null ? init() : default };
                    map[key] = box;
                }
                return (HotFieldBox<T>)box;
            }
        }
        public static HotFieldBox<T> Get<T>(object owner, string key, Func<T> init, string carryFrom)
        {
            var map = Instances.GetOrCreateValue(owner);
            lock (map)
            {
                if (!map.TryGetValue(key, out var box))
                {
                    if (!string.IsNullOrEmpty(carryFrom) && map.TryGetValue(carryFrom, out var prev) && prev is HotFieldBox<T> pb)
                        box = new HotFieldBox<T> { f = pb.f };
                    else
                        box = new HotFieldBox<T> { f = init != null ? init() : default };
                    map[key] = box;
                }
                return (HotFieldBox<T>)box;
            }
        }
        public static HotFieldBox<T> Static<T>(string key, Func<T> init)
        {
            lock (Statics)
            {
                if (!Statics.TryGetValue(key, out var box))
                {
                    box = new HotFieldBox<T> { f = init != null ? init() : default };
                    Statics[key] = box;
                }
                return (HotFieldBox<T>)box;
            }
        }
        public static Func<T> Carry<T>(object owner, Type type, string oldKey, string oldName, Func<T> init) => init;
    }

    public static class Trace
    {
        public static bool Begin(int id, out long t0) { t0 = 0; return true; }
        public static void End(int id, long t0, object[] args, object exprVal, string exprErr, object ret, bool hasRet, Exception ex) {}
    }
}
";
}

internal sealed class ProbeLoadContext : AssemblyLoadContext, IDisposable
{
    public void Dispose() => Unload();
    private readonly Dictionary<string, string> _bySimpleName = new(StringComparer.OrdinalIgnoreCase);

    public ProbeLoadContext(params string[] probeDllPaths) : base(isCollectible: true)
    {
        foreach (var p in probeDllPaths)
        {
            if (File.Exists(p))
                _bySimpleName[Path.GetFileNameWithoutExtension(p)] = p;
        }
    }

    protected override Assembly Load(AssemblyName assemblyName)
    {
        if (assemblyName.Name != null && _bySimpleName.TryGetValue(assemblyName.Name, out var p))
            return LoadFromStream(new MemoryStream(File.ReadAllBytes(p)));
        return null;
    }

    public Assembly LoadBytes(byte[] dll) => LoadFromStream(new MemoryStream(dll));
}
