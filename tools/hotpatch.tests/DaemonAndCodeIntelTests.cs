using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Text.Json;
using System.Threading.Tasks;
using HotPatch;
using Microsoft.CodeAnalysis;
using Xunit;

namespace HotPatch.Tests;

public class DaemonAndCodeIntelTests
{
    [Fact]
    public void Check_NullGenerators_SuppressesGeneratorSensitiveErrors_WhereasValidGeneratorsReportsThem()
    {
        using var proj = new TempProject();
        var t0 = DateTime.UtcNow.AddSeconds(-10);
        string src = proj.WriteSource("Scripts/GenUser.cs", @"
namespace GameTest
{
    public class GenUser
    {
        public int Run() => 42;
    }
}", t0);
        string dll = proj.CompileAssembly("Game", new[] { src }, extraRefs: new[] { proj.BridgeDll });

        // 1. With a nonexistent analyzer DLL -> gens == null -> GeneratorSensitive CS0246/CS0103 must NOT be reported
        var asmBadGen = proj.BuildAsmInfo("Game", dll, new[] { src }, analyzers: new[] { Path.Combine(proj.Root, "MissingGen.dll") });
        var ctxBadGen = proj.MakeCtx(asmBadGen);
        proj.Snapshot(ctxBadGen);

        proj.WriteSource("Scripts/GenUser.cs", @"
namespace GameTest
{
    public class GenUser
    {
        public int Run()
        {
            MissingGeneratedType x = null;
            return x == null ? 1 : 0;
        }
    }
}", DateTime.UtcNow);

        var resBadGen = proj.Check(ctxBadGen);
        Assert.Equal("ok", TempProject.GetAnonProp<string>(resBadGen, "status"));
        var errsBadGen = TempProject.GetAnonProp<List<string>>(resBadGen, "errors");
        Assert.Empty(errsBadGen);

        // 2. With valid (empty) analyzer list -> gens != null && !genFailed -> CS0246 IS reported
        using var proj2 = new TempProject();
        string src2 = proj2.WriteSource("Scripts/GenUser2.cs", @"
namespace GameTest
{
    public class GenUser2
    {
        public int Run() => 42;
    }
}", t0);
        string dll2 = proj2.CompileAssembly("Game2", new[] { src2 }, extraRefs: new[] { proj2.BridgeDll });
        var asmGoodGen = proj2.BuildAsmInfo("Game2", dll2, new[] { src2 }, analyzers: Array.Empty<string>());
        var ctxGoodGen = proj2.MakeCtx(asmGoodGen);
        proj2.Snapshot(ctxGoodGen);

        proj2.WriteSource("Scripts/GenUser2.cs", @"
namespace GameTest
{
    public class GenUser2
    {
        public int Run()
        {
            MissingGeneratedType x = null;
            return x == null ? 1 : 0;
        }
    }
}", DateTime.UtcNow);

        var resGoodGen = proj2.Check(ctxGoodGen);
        Assert.Equal("errors", TempProject.GetAnonProp<string>(resGoodGen, "status"));
        var errsGoodGen = TempProject.GetAnonProp<List<string>>(resGoodGen, "errors");
        Assert.Contains(errsGoodGen, e => e.Contains("CS0246"));
    }

    [Fact]
    public void Baseline_EmptyOrMissingPdb_DoesNotRecordDirtyDiskEditsAsBaseline()
    {
        using var proj = new TempProject();
        var tOld = DateTime.UtcNow.AddSeconds(-30);
        string src = proj.WriteSource("Scripts/NoPdb.cs", @"
namespace GameTest
{
    public class NoPdb
    {
        public static int Value() => 1;
    }
}", tOld);
        // Compile WITHOUT PDB so PdbHashes is null / Count == 0
        string dll = proj.CompileAssembly("Game", new[] { src }, extraRefs: new[] { proj.BridgeDll }, emitPdb: false);
        File.SetLastWriteTimeUtc(dll, tOld.AddSeconds(5));

        // Now edit the file on disk AFTER DLL timestamp before Patcher ever saw the baseline
        proj.WriteSource("Scripts/NoPdb.cs", @"
namespace GameTest
{
    public class NoPdb
    {
        public static int Value() => 999;
    }
}", DateTime.UtcNow);

        var ctx = proj.MakeCtx(proj.BuildAsmInfo("Game", dll, new[] { src }));
        var res = proj.Patch(ctx);
        // Must NOT silently treat dirty disk edit as baseline and return "nochange"
        Assert.Equal("fallback", res.Status);
        Assert.Contains("no baseline", res.Reason ?? "", StringComparison.OrdinalIgnoreCase);

        // Also test Sources.PdbHashes directly on an empty/missing PDB and Baselines.Get when PdbHashes.Count == 0
        var hpAsm = typeof(Ctx).Assembly;
        var sourcesType = hpAsm.GetType("HotPatch.Sources", throwOnError: true)!;
        var pdbHashes = sourcesType.GetMethod("PdbHashes", BindingFlags.Public | BindingFlags.Static)!;
        Assert.Null(pdbHashes.Invoke(null, new object[] { dll }));
    }

    [Fact]
    public void EvalPatched_HonorsAssemblyParseOptions_AndCarryFromOnRenamedField()
    {
        using var proj = new TempProject();
        var t0 = DateTime.UtcNow.AddSeconds(-10);
        string src = proj.WriteSource("Scripts/EvalTarget.cs", @"
using UnityEngine;

namespace GameTest
{
    public class EvalTarget
    {
        public int oldHp = 50;
        public int Calc() => oldHp;
    }
}", t0);
        string dll = proj.CompileAssembly("Game", new[] { src }, extraRefs: new[] { proj.BridgeDll }, defines: new[] { "CUSTOM_EVAL_DEF" });
        var asmInfo = proj.BuildAsmInfo("Game", dll, new[] { src }, defines: new[] { "CUSTOM_EVAL_DEF" });
        var ctx = proj.MakeCtx(asmInfo);
        proj.Snapshot(ctx);

        // Patch: rename oldHp -> newHp with [FormerlySerializedAs("oldHp")] AND use #if CUSTOM_EVAL_DEF
        proj.WriteSource("Scripts/EvalTarget.cs", @"
using UnityEngine;
using UnityEngine.Serialization;

namespace GameTest
{
    public class EvalTarget
    {
        [FormerlySerializedAs(""oldHp"")]
        public int newHp = 77;
        public int Calc()
        {
#if CUSTOM_EVAL_DEF
            return newHp + 1;
#else
            return -1;
#endif
        }
    }
}", DateTime.UtcNow);

        var patchRes = proj.Patch(ctx);
        Assert.True(patchRes.Status == "patch", $"Expected patch, got {patchRes.Status}: {patchRes.Reason} | {string.Join("; ", patchRes.Errors ?? new List<string>())}");

        // Eval code referencing both the patched method/field under CUSTOM_EVAL_DEF
        var evalRes = proj.Eval(ctx, @"
var t = new GameTest.EvalTarget();
#if CUSTOM_EVAL_DEF
int val = t.newHp;
#else
int val = -999;
#endif
return val;
");
        Assert.True(TempProject.GetAnonProp<string>(evalRes, "status") == "ok",
            "Eval failed: " + JsonSerializer.Serialize(evalRes, J.O));
        Assert.True(TempProject.GetAnonProp<int>(evalRes, "hotCalls") >= 1);
    }

    [Fact]
    public void CodeIntel_ClassifiesEditorTypesAsEditor_ParsesXmlDocs_ResolvesFieldsCtorNested_AndSkipsZeroMatchImpact()
    {
        using var proj = new TempProject();
        var t0 = DateTime.UtcNow.AddSeconds(-10);
        string src = proj.WriteSource("Scripts/IntelSample.cs", @"
using UnityEngine;
using UnityEditor;

namespace GameTest
{
    /// <summary>Custom editor for Enemy.</summary>
    public class EnemyEditor : Editor {}

    /// <summary>Tool window.</summary>
    public class MyToolWindow : EditorWindow {}

    public class MyPropDrawer : PropertyDrawer {}

    public class RealAsset : ScriptableObject {}

    public class Outer
    {
        /// <summary>Nested inner class.</summary>
        public class Inner
        {
            /// <summary>Current hit points.</summary>
            public int hp = 10;

            public Inner(int startHp)
            {
                hp = startHp;
            }
        }

        public Inner Make() => new Inner(5);
    }
}", t0);
        string dll = proj.CompileAssembly("Game", new[] { src }, extraRefs: new[] { proj.BridgeDll });
        var ctx = proj.MakeCtx(proj.BuildAsmInfo("Game", dll, new[] { src }));

        // 1. CodeImpact 0-match fast skip BEFORE Intel cache is populated
        var impactMiss = proj.CodeImpact(ctx, "CompletelyNonExistentSymbolXYZ");
        Assert.Equal("not_found", TempProject.GetAnonProp<string>(impactMiss, "status"));
        var latestIntelField = typeof(Ctx).Assembly.GetType("HotPatch.Patcher")!
            .GetField("latestIntel", BindingFlags.NonPublic | BindingFlags.Instance)!;
        Assert.Null(latestIntelField.GetValue(proj.PatcherInstance));

        // 2. CodeUnityMap: Editor, EditorWindow, PropertyDrawer -> "editors", NOT "scriptableObjects"
        var mapAll = proj.CodeUnityMap(ctx, kind: "all");
        string mapJson = JsonSerializer.Serialize(mapAll, J.O);
        using var mapDoc = JsonDocument.Parse(mapJson);
        var editors = mapDoc.RootElement.GetProperty("editors").EnumerateArray().Select(e => e.GetProperty("fullName").GetString()).ToList();
        var sos = mapDoc.RootElement.GetProperty("scriptableObjects").EnumerateArray().Select(e => e.GetProperty("fullName").GetString()).ToList();
        Assert.Contains("GameTest.EnemyEditor", editors);
        Assert.Contains("GameTest.MyToolWindow", editors);
        Assert.Contains("GameTest.MyPropDrawer", editors);
        Assert.DoesNotContain("GameTest.EnemyEditor", sos);
        Assert.DoesNotContain("GameTest.MyToolWindow", sos);
        Assert.Contains("GameTest.RealAsset", sos);

        // 3. DocumentationMode.Parse + VariableDeclaratorSyntax field lookup by line + Outer+Inner + .ctor
        var lines = File.ReadAllLines(src);
        int hpLine = Array.FindIndex(lines, l => l.Contains("public int hp = 10;")) + 1;
        var symField = proj.CodeSym(ctx, file: src, line: hpLine);
        string symFieldJson = JsonSerializer.Serialize(symField, J.O);
        using (var d = JsonDocument.Parse(symFieldJson))
        {
            var first = d.RootElement.GetProperty("symbols")[0];
            Assert.Equal("field", first.GetProperty("kind").GetString());
            Assert.Equal("hp", first.GetProperty("name").GetString());
            Assert.Contains("Current hit points", first.GetProperty("doc").GetString() ?? "");
        }

        var symInner = proj.CodeSym(ctx, symbol: "GameTest.Outer+Inner");
        using (var d = JsonDocument.Parse(JsonSerializer.Serialize(symInner, J.O)))
        {
            var first = d.RootElement.GetProperty("symbols")[0];
            Assert.Equal("Inner", first.GetProperty("name").GetString());
            Assert.Contains("Nested inner class", first.GetProperty("doc").GetString() ?? "");
        }

        var symCtor = proj.CodeSym(ctx, symbol: "Outer+Inner..ctor");
        using (var d = JsonDocument.Parse(JsonSerializer.Serialize(symCtor, J.O)))
        {
            Assert.True(d.RootElement.GetProperty("count").GetInt32() >= 1);
            var first = d.RootElement.GetProperty("symbols")[0];
            Assert.Equal(".ctor", first.GetProperty("name").GetString());
        }

        var xrefCtor = proj.CodeXref(ctx, symbol: "Outer+Inner..ctor");
        using (var d = JsonDocument.Parse(JsonSerializer.Serialize(xrefCtor, J.O)))
        {
            Assert.Equal("ok", d.RootElement.GetProperty("status").GetString());
            Assert.True(d.RootElement.GetProperty("total").GetInt32() >= 1);
        }
    }

    [Fact]
    public void Verify_DetectsAddedImplicitOperator()
    {
        using var proj = new TempProject();
        var t0 = DateTime.UtcNow.AddSeconds(-10);
        string src = proj.WriteSource("Scripts/ImplicitOp.cs", @"
namespace GameTest
{
    public class NumBox
    {
        public int V;
        public NumBox(int v) { V = v; }
    }

    public class Caller
    {
        public static int Test() => 1;
    }
}", t0);
        string dll = proj.CompileAssembly("Game", new[] { src }, extraRefs: new[] { proj.BridgeDll });
        var ctx = proj.MakeCtx(proj.BuildAsmInfo("Game", dll, new[] { src }));
        proj.Snapshot(ctx);
        proj.Check(ctx); // populate checks[asm].Last

        // Add implicit operator on NumBox
        proj.WriteSource("Scripts/ImplicitOp.cs", @"
namespace GameTest
{
    public class NumBox
    {
        public int V;
        public NumBox(int v) { V = v; }
        public static implicit operator int(NumBox b) => b.V;
    }

    public class Caller
    {
        public static int Test() => 1;
    }
}", DateTime.UtcNow);

        var res = proj.Patch(ctx, noPartial: true);
        Assert.Equal("fallback", res.Status);
        Assert.Contains("implicit", res.Reason ?? "", StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void InlineScan_DetectsNewobjCalls()
    {
        using var proj = new TempProject();
        string src = proj.WriteSource("Scripts/InlineNewobj.cs", @"
namespace GameTest
{
    public class SmallObj
    {
        public int X;
        public SmallObj() { X = 1; }
    }

    public class Maker
    {
        public static SmallObj Make() => new SmallObj();
    }
}");
        string dll = proj.CompileAssembly("Game", new[] { src }, extraRefs: new[] { proj.BridgeDll }, opt: OptimizationLevel.Release);

        var inlineScanType = typeof(Ctx).Assembly.GetType("HotPatch.InlineScan", throwOnError: true)!;
        var calledDirectly = inlineScanType.GetMethod("CalledDirectly", BindingFlags.Public | BindingFlags.Static)!;
        var arg = new[] { (dll, File.GetLastWriteTimeUtc(dll).Ticks.ToString()) };
        var called = (HashSet<string>)calledDirectly.Invoke(null, new object[] { arg })!;
        Assert.Contains("GameTest.SmallObj::.ctor", called);
    }

    [Fact]
    public void BurstScan_FlagsVirtualAndInterfaceDispatchInsideBurstJob()
    {
        using var proj = new TempProject();
        string src = proj.WriteSource("Scripts/BurstVirt.cs", @"
using Unity.Burst;
using Unity.Jobs;

namespace GameTest
{
    public interface IWorker
    {
        int Compute(int x);
    }

    public struct ConcreteWorker : IWorker
    {
        public int Compute(int x) => x + 7;
    }

    [BurstCompile]
    public struct MyBurstJob : IJob
    {
        public void Execute()
        {
            IWorker w = new ConcreteWorker();
            _ = w.Compute(3);
        }
    }
}");
        string dll = proj.CompileAssembly("Game", new[] { src }, extraRefs: new[] { proj.BridgeDll });

        var burstScanType = typeof(Ctx).Assembly.GetType("HotPatch.BurstScan", throwOnError: true)!;
        var reachable = burstScanType.GetMethod("Reachable", BindingFlags.Public | BindingFlags.Static)!;
        var arg = new[] { (dll, File.GetLastWriteTimeUtc(dll).Ticks.ToString()) };
        var set = (HashSet<string>)reachable.Invoke(null, new object[] { arg })!;

        Assert.Contains("GameTest.MyBurstJob::Execute", set);
        Assert.Contains("GameTest.ConcreteWorker::Compute", set);
    }

    [Fact]
    public async Task Speculate_ExpireTraceIfNeeded_RestoresStateAndNotifiesUnity()
    {
        using var proj = new TempProject();
        var t0 = DateTime.UtcNow.AddSeconds(-10);
        string src = proj.WriteSource("Scripts/TraceTarget.cs", @"
namespace GameTest
{
    public class TraceTarget
    {
        public static int Add(int a, int b) => a + b;
    }
}", t0);
        string dll = proj.CompileAssembly("Game", new[] { src }, extraRefs: new[] { proj.BridgeDll });
        var ctx = proj.MakeCtx(proj.BuildAsmInfo("Game", dll, new[] { src }));
        proj.Snapshot(ctx);

        // Start a mock Unity bridge HTTP server to catch /trace { action: "stop", expired: true }
        var tcp = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        tcp.Start();
        int bridgePort = ((IPEndPoint)tcp.LocalEndpoint).Port;
        tcp.Stop();

        string stopTraceBody = null;
        var stopSignal = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{bridgePort}/");
        listener.Start();
        _ = Task.Run(async () =>
        {
            while (listener.IsListening)
            {
                try
                {
                    var c = await listener.GetContextAsync();
                    using var sr = new StreamReader(c.Request.InputStream);
                    string body = await sr.ReadToEndAsync();
                    if (c.Request.Url!.AbsolutePath == "/trace")
                    {
                        stopTraceBody = body;
                        stopSignal.TrySetResult(true);
                    }
                    byte[] okBytes = System.Text.Encoding.UTF8.GetBytes("{\"ok\":true}");
                    c.Response.ContentType = "application/json";
                    c.Response.ContentLength64 = okBytes.Length;
                    await c.Response.OutputStream.WriteAsync(okBytes);
                    c.Response.Close();
                }
                catch { break; }
            }
        });

        File.WriteAllText(Path.Combine(proj.DataDir, "bridge.json"), JsonSerializer.Serialize(new { port = bridgePort }));
        File.WriteAllText(Path.Combine(proj.DataDir, "token.txt"), "test-bridge-tok");

        // Invoke Trace with minimum TtlMs (200ms)
        proj.SetStaticPaths();
        var traceMethod = typeof(Ctx).Assembly.GetType("HotPatch.Patcher")!.GetMethod("Trace", BindingFlags.Public | BindingFlags.Instance)!;
        var traceRes = traceMethod.Invoke(proj.PatcherInstance, new object[]
        {
            new Request { Domain = ctx.Domain, Ctx = ctx, Method = "GameTest.TraceTarget.Add", TraceId = 77, TtlMs = 200 }
        })!;
        Assert.True(TempProject.GetAnonProp<string>(traceRes, "status") == "patch",
            "Expected trace patch, got: " + JsonSerializer.Serialize(traceRes, J.O));

        await Task.Delay(320);

        // Calling Check triggers ExpireTraceIfNeeded(), clears activeTrace, and notifies Unity /trace stop
        proj.Check(ctx);
        var activeTraceField = typeof(Ctx).Assembly.GetType("HotPatch.Patcher")!.GetField("activeTrace", BindingFlags.NonPublic | BindingFlags.Instance)!;
        Assert.Null(activeTraceField.GetValue(proj.PatcherInstance));

        var received = await Task.WhenAny(stopSignal.Task, Task.Delay(3000));
        Assert.Same(stopSignal.Task, received);
        Assert.NotNull(stopTraceBody);
        Assert.Contains("\"stop\"", stopTraceBody);
        Assert.Contains("\"expired\":true", stopTraceBody);
    }
}
