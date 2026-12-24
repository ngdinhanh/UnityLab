using System;
using System.IO;
using System.Linq;
using System.Reflection;
using HotPatch;
using Xunit;

namespace HotPatch.Tests;

public class HolderRegressionTests
{
    [Fact]
    public void StructCtor_ReadonlyFieldAndGetOnlyProp_MutatesInPlaceWithoutBoxing()
    {
        using var proj = new TempProject();
        var t0 = DateTime.UtcNow.AddSeconds(-10);
        string src = proj.WriteSource("Scripts/MyStruct.cs", @"
namespace GameTest
{
    public struct MyStruct
    {
        public readonly int Id;
        public string Label { get; }

        public MyStruct(int id)
        {
            Id = id;
            Label = ""init"";
        }
    }
}", t0);
        string dll = proj.CompileAssembly("Game", new[] { src }, extraRefs: new[] { proj.BridgeDll });
        var ctx = proj.MakeCtx(proj.BuildAsmInfo("Game", dll, new[] { src }));
        proj.Snapshot(ctx);

        // Edit struct ctor body: assign different readonly field & get-only auto-prop
        proj.WriteSource("Scripts/MyStruct.cs", @"
namespace GameTest
{
    public struct MyStruct
    {
        public readonly int Id;
        public string Label { get; }

        public MyStruct(int id)
        {
            Id = id * 10 + 7;
            Label = ""patched:"" + id;
        }
    }
}", DateTime.UtcNow);

        var res = proj.Patch(ctx);
        Assert.Equal("patch", res.Status);
        Assert.NotNull(res.Patches);
        Assert.Single(res.Patches);

        var patchBytes = TempProject.GetPatchDllBytes(res.Patches[0]);
        using var alc = new ProbeLoadContext(proj.BridgeDll, dll);
        var baseAsm = alc.LoadBytes(File.ReadAllBytes(dll));
        var patchAsm = alc.LoadBytes(patchBytes);

        var sType = baseAsm.GetType("GameTest.MyStruct", throwOnError: true)!;
        var pm = res.Patches[0].Methods.FirstOrDefault(m => m.Name.Contains(".ctor"));
        Assert.True(pm != null, "Missing .ctor in patched methods. Full result: " + System.Text.Json.JsonSerializer.Serialize(new { res.Status, res.Reason, Methods = res.Patches.SelectMany(p => p.Methods).Select(m => m.Name), res.Deferred }, J.O));
        var holderType = patchAsm.GetType(pm!.Holder, throwOnError: true)!;
        var patchMethod = holderType.GetMethod(pm.Patch, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)!;

        // Invoke patched ctor: void Patch(ref MyStruct @this, int id)
        object boxed = Activator.CreateInstance(sType)!;
        object[] args = { boxed, 4 };
        patchMethod.Invoke(null, args);
        object mutated = args[0];

        Assert.Equal(47, sType.GetField("Id")!.GetValue(mutated));
        Assert.Equal("patched:4", sType.GetProperty("Label")!.GetValue(mutated));
    }

    [Fact]
    public void StructCtor_HiddenTypeStruct_FallsBackCleanly()
    {
        using var proj = new TempProject();
        var t0 = DateTime.UtcNow.AddSeconds(-10);
        string src = proj.WriteSource("Scripts/HiddenStruct.cs", @"
namespace GameTest
{
    public class Outer
    {
        private struct HiddenVal
        {
            public readonly int X;
            public HiddenVal(int x)
            {
                X = x;
            }
            public int GetX() => X;
        }

        public static int Run() => new HiddenVal(3).GetX();
    }
}", t0);
        string dll = proj.CompileAssembly("Game", new[] { src }, extraRefs: new[] { proj.BridgeDll });
        var ctx = proj.MakeCtx(proj.BuildAsmInfo("Game", dll, new[] { src }));
        proj.Snapshot(ctx);

        proj.WriteSource("Scripts/HiddenStruct.cs", @"
namespace GameTest
{
    public class Outer
    {
        private struct HiddenVal
        {
            public readonly int X;
            public HiddenVal(int x)
            {
                X = x + 100;
            }
            public int GetX() => X;
        }

        public static int Run() => new HiddenVal(3).GetX();
    }
}", DateTime.UtcNow);

        var res = proj.Patch(ctx, noPartial: true);
        Assert.Equal("fallback", res.Status);
        Assert.Contains("full compile", res.Reason ?? "", StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void BaseGenericMethod_CallsPatchedBaseHolder_NotBaselineDll()
    {
        using var proj = new TempProject();
        var t0 = DateTime.UtcNow.AddSeconds(-10);
        string src = proj.WriteSource("Scripts/BaseGen.cs", @"
namespace GameTest
{
    public class BaseCls
    {
        public string Echo<T>(T v) => ""base-old:"" + v;
    }

    public class DerivedCls : BaseCls
    {
        public string CallBase() => ""derived:"" + base.Echo<int>(99);
    }
}", t0);
        string dll = proj.CompileAssembly("Game", new[] { src }, extraRefs: new[] { proj.BridgeDll });
        var ctx = proj.MakeCtx(proj.BuildAsmInfo("Game", dll, new[] { src }));
        proj.Snapshot(ctx);

        proj.WriteSource("Scripts/BaseGen.cs", @"
namespace GameTest
{
    public class BaseCls
    {
        public string Echo<T>(T v) => ""base-new:"" + v;
    }

    public class DerivedCls : BaseCls
    {
        public string CallBase() => ""derived-new:"" + base.Echo<int>(99);
    }
}", DateTime.UtcNow);

        var res = proj.Patch(ctx);
        Assert.True(res.Status == "patch", $"Expected patch, got {res.Status}: {res.Reason} | {string.Join("; ", res.Errors ?? new())}");
        var patchBytes = TempProject.GetPatchDllBytes(res.Patches[0]);

        using var alc = new ProbeLoadContext(proj.BridgeDll, dll);
        var baseAsm = alc.LoadBytes(File.ReadAllBytes(dll));
        var patchAsm = alc.LoadBytes(patchBytes);

        var dType = baseAsm.GetType("GameTest.DerivedCls", throwOnError: true)!;
        var instance = Activator.CreateInstance(dType)!;
        var pm = res.Patches[0].Methods.FirstOrDefault(m => m.Name.Contains("DerivedCls::CallBase"));
        Assert.True(pm != null, "Missing DerivedCls::CallBase, got: " + string.Join(", ", res.Patches[0].Methods.Select(m => m.Name)));
        var holderType = patchAsm.GetType(pm!.Holder, throwOnError: true)!;
        var patchMethod = holderType.GetMethod(pm.Patch, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)!;
        var actual = (string)patchMethod.Invoke(null, new object[] { instance })!;
        Assert.Equal("derived-new:base-new:99", actual);
    }

    [Fact]
    public void VisitCastExpression_PreservesLongCastOverload()
    {
        using var proj = new TempProject();
        var t0 = DateTime.UtcNow.AddSeconds(-10);
        string src = proj.WriteSource("Scripts/CastOverload.cs", @"
namespace GameTest
{
    public class CastTarget
    {
        public static string Pick(int x) => ""int:"" + x;
        public static string Pick(long x) => ""long:"" + x;

        public static string CallIt(short s) => Pick((long)s);
    }
}", t0);
        string dll = proj.CompileAssembly("Game", new[] { src }, extraRefs: new[] { proj.BridgeDll });
        var ctx = proj.MakeCtx(proj.BuildAsmInfo("Game", dll, new[] { src }));
        proj.Snapshot(ctx);

        proj.WriteSource("Scripts/CastOverload.cs", @"
namespace GameTest
{
    public class CastTarget
    {
        public static string Pick(int x) => ""int:"" + x;
        public static string Pick(long x) => ""long:"" + x;

        public static string CallIt(short s) => ""patched:"" + Pick((long)s);
    }
}", DateTime.UtcNow);

        var res = proj.Patch(ctx);
        Assert.Equal("patch", res.Status);
        var patchBytes = TempProject.GetPatchDllBytes(res.Patches[0]);

        using var alc = new ProbeLoadContext(proj.BridgeDll, dll);
        alc.LoadBytes(File.ReadAllBytes(dll));
        var patchAsm = alc.LoadBytes(patchBytes);

        var pm = res.Patches[0].Methods.First(m => m.Name.Contains("CallIt"));
        var holderType = patchAsm.GetType(pm.Holder, throwOnError: true)!;
        var patchMethod = holderType.GetMethod(pm.Patch, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)!;
        var actual = (string)patchMethod.Invoke(null, new object[] { (short)12 })!;
        Assert.Equal("patched:long:12", actual);
    }

    [Fact]
    public void HideSignature_ImplicitOperatorLambdaAndTargetTypedNew()
    {
        using var proj = new TempProject();
        var t0 = DateTime.UtcNow.AddSeconds(-10);
        string src = proj.WriteSource("Scripts/HideSig.cs", @"
using System;

namespace GameTest
{
    public class BoxOwner
    {
        private class HiddenBox
        {
            public int V;
            public HiddenBox() { V = 1; }
            public HiddenBox(int v) { V = v; }
            public static implicit operator HiddenBox(int x) => new HiddenBox(x);
        }

        private string UseHidden(HiddenBox b, Func<int, int> fn, HiddenBox def)
        {
            return $""{b.V}:{fn(b.V)}:{def.V}"";
        }

        public string Run()
        {
            return UseHidden(5, x => x + 1, new());
        }
    }
}", t0);
        string dll = proj.CompileAssembly("Game", new[] { src }, extraRefs: new[] { proj.BridgeDll });
        var ctx = proj.MakeCtx(proj.BuildAsmInfo("Game", dll, new[] { src }));
        proj.Snapshot(ctx);

        proj.WriteSource("Scripts/HideSig.cs", @"
using System;

namespace GameTest
{
    public class BoxOwner
    {
        private class HiddenBox
        {
            public int V;
            public HiddenBox() { V = 1; }
            public HiddenBox(int v) { V = v; }
            public static implicit operator HiddenBox(int x) => new HiddenBox(x);
        }

        private string UseHidden(HiddenBox b, Func<int, int> fn, HiddenBox def)
        {
            return $""{b.V}:{fn(b.V)}:{def.V}"";
        }

        public string Run()
        {
            return UseHidden(9, x => x * 2, new());
        }
    }
}", DateTime.UtcNow);

        var res = proj.Patch(ctx);
        Assert.True(res.Status == "patch", $"Expected patch, got {res.Status}: {res.Reason} | {string.Join("; ", res.Errors ?? new())}");
        var patchBytes = TempProject.GetPatchDllBytes(res.Patches[0]);

        // Verify the compiled patch DLL metadata contains the implicit operator call & lambda without compiler errors
        using var pe = new System.Reflection.PortableExecutable.PEReader(new MemoryStream(patchBytes));
        var md = System.Reflection.Metadata.PEReaderExtensions.GetMetadataReader(pe);
        var memberRefNames = new System.Collections.Generic.List<string>();
        foreach (var h in md.MemberReferences)
            memberRefNames.Add(md.GetString(md.GetMemberReference(h).Name));
        Assert.Contains("op_Implicit", memberRefNames);
        Assert.Contains(res.Patches[0].Methods, m => m.Name.Contains("BoxOwner::Run"));
    }

    [Fact]
    public void PartialClassCtor_CollectsFieldInitializersAcrossAllPartialTrees()
    {
        using var proj = new TempProject();
        var t0 = DateTime.UtcNow.AddSeconds(-10);
        string srcA = proj.WriteSource("Scripts/PartialA.cs", @"
namespace GameTest
{
    public partial class MultiPart
    {
        public int FromA = 10;
        public MultiPart() {}
        public static int Probe() => new MultiPart().FromA;
    }
}", t0);
        string srcB = proj.WriteSource("Scripts/PartialB.cs", @"
namespace GameTest
{
    public partial class MultiPart
    {
        public int FromB = 200;
    }
}", t0);
        string srcC = proj.WriteSource("Scripts/PartialC.cs", @"
namespace GameTest
{
    public partial class MultiPart
    {
        public static int Probe2() => 0;
    }
}", t0);
        string dll = proj.CompileAssembly("Game", new[] { srcA, srcB, srcC }, extraRefs: new[] { proj.BridgeDll });
        var ctx = proj.MakeCtx(proj.BuildAsmInfo("Game", dll, new[] { srcA, srcB, srcC }));
        proj.Snapshot(ctx);
        proj.Check(ctx);

        // Edit PartialC.cs to add a parameterized constructor:
        // Patcher groups all partial files and Holder.Ctor collects field initializers across PartialA.cs and PartialB.cs
        proj.WriteSource("Scripts/PartialC.cs", @"
namespace GameTest
{
    public partial class MultiPart
    {
        public MultiPart(int delta) { FromA += delta; FromB += 1; }
        public static int Probe2()
        {
            var m = new MultiPart(5);
            return m.FromA * 1000 + m.FromB;
        }
    }
}", DateTime.UtcNow);

        var res = proj.Patch(ctx);
        Assert.True(res.Status == "patch", $"Expected patch, got {res.Status}: {res.Reason} | {string.Join("; ", res.Errors ?? new())}");
        var patchBytes = TempProject.GetPatchDllBytes(res.Patches[0]);

        using var alc = new ProbeLoadContext(proj.BridgeDll, dll);
        alc.LoadBytes(File.ReadAllBytes(dll));
        var patchAsm = alc.LoadBytes(patchBytes);

        var pm = res.Patches[0].Methods.FirstOrDefault(m => m.Name.Contains("MultiPart::Probe2"));
        Assert.True(pm != null, "Missing MultiPart::Probe2 in patched methods: " + string.Join(", ", res.Patches[0].Methods.Select(m => m.Name)));
        var holderType = patchAsm.GetType(pm!.Holder, throwOnError: true)!;
        var patchMethod = holderType.GetMethod(pm.Patch, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)!;
        int combined = (int)patchMethod.Invoke(null, null)!;
        Assert.Equal(15201, combined);
    }

    [Fact]
    public void Record_FieldTypeChange_RejectedCleanly()
    {
        using var proj = new TempProject();
        var t0 = DateTime.UtcNow.AddSeconds(-10);
        string src = proj.WriteSource("Scripts/MyRecord.cs", @"
namespace GameTest
{
    public record PlayerData
    {
        public int Score;
    }
}", t0);
        string dll = proj.CompileAssembly("Game", new[] { src }, extraRefs: new[] { proj.BridgeDll });
        var ctx = proj.MakeCtx(proj.BuildAsmInfo("Game", dll, new[] { src }));
        proj.Snapshot(ctx);

        proj.WriteSource("Scripts/MyRecord.cs", @"
namespace GameTest
{
    public record PlayerData
    {
        public float Score;
    }
}", DateTime.UtcNow);

        var res = proj.Patch(ctx, noPartial: true);
        Assert.Equal("fallback", res.Status);
    }

    [Fact]
    public void CtorInitializer_BaseAndThisRepatchTracking_Works()
    {
        // 1. Default parameter value change on base/sibling ctor repatches `: base(v)` and `: this()`
        using (var proj = new TempProject())
        {
            var t0 = DateTime.UtcNow.AddSeconds(-10);
            string src = proj.WriteSource("Scripts/CtorChain.cs", @"
namespace GameTest
{
    public class ChainBase
    {
        public int X;
        public ChainBase(int x, int bonus = 10) { X = x + bonus; }
    }

    public class ChainChild : ChainBase
    {
        public int Y;
        public ChainChild() : this(10) { Y = 1; }
        public ChainChild(int v, int extra = 2) : base(v) { Y = extra; }
    }
}", t0);
            string dll = proj.CompileAssembly("Game", new[] { src }, extraRefs: new[] { proj.BridgeDll });
            var ctx = proj.MakeCtx(proj.BuildAsmInfo("Game", dll, new[] { src }));
            proj.Snapshot(ctx);
            proj.Check(ctx);

            proj.WriteSource("Scripts/CtorChain.cs", @"
namespace GameTest
{
    public class ChainBase
    {
        public int X;
        public ChainBase(int x, int bonus = 100) { X = x + bonus; }
    }

    public class ChainChild : ChainBase
    {
        public int Y;
        public ChainChild() : this(10) { Y = 1; }
        public ChainChild(int v, int extra = 20) : base(v) { Y = extra; }
    }
}", DateTime.UtcNow);

            var res = proj.Patch(ctx, noPartial: true);
            Assert.True(res.Status == "patch", $"Expected patch, got {res.Status}: {res.Reason}");
            var patchBytes = TempProject.GetPatchDllBytes(res.Patches[0]);
            using var alc = new ProbeLoadContext(proj.BridgeDll, dll);
            var baseAsm = alc.LoadBytes(File.ReadAllBytes(dll));
            var patchAsm = alc.LoadBytes(patchBytes);
            var childType = baseAsm.GetType("GameTest.ChainChild", throwOnError: true)!;

            var twoArgCtor = res.Patches[0].Methods.FirstOrDefault(m => m.Name.Contains("ChainChild::.ctor") && patchAsm.GetType(m.Holder)!.GetMethod(m.Patch, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)!.GetParameters().Length == 3);
            Assert.NotNull(twoArgCtor);
            var inst = System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(childType);
            patchAsm.GetType(twoArgCtor!.Holder)!.GetMethod(twoArgCtor.Patch, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)!
                .Invoke(null, new object[] { inst, 5, 20 });
            Assert.Equal(105, childType.GetField("X")!.GetValue(inst));
        }

        // 2. Added better-matching overload on ChainBase is tracked on `: base(v)` (clean fallback, no silent stale call)
        using (var proj = new TempProject())
        {
            var t0 = DateTime.UtcNow.AddSeconds(-10);
            string src = proj.WriteSource("Scripts/CtorChain2.cs", @"
namespace GameTest
{
    public class ChainBase
    {
        public int X;
        public ChainBase(object x) { X = 1; }
    }

    public class ChainChild : ChainBase
    {
        public ChainChild(int v) : base(v) {}
    }
}", t0);
            string dll = proj.CompileAssembly("Game", new[] { src }, extraRefs: new[] { proj.BridgeDll });
            var ctx = proj.MakeCtx(proj.BuildAsmInfo("Game", dll, new[] { src }));
            proj.Snapshot(ctx);
            proj.Check(ctx);

            proj.WriteSource("Scripts/CtorChain2.cs", @"
namespace GameTest
{
    public class ChainBase
    {
        public int X;
        public ChainBase(object x) { X = 1; }
        public ChainBase(int x) { X = x + 100; }
    }

    public class ChainChild : ChainBase
    {
        public ChainChild(int v) : base(v) {}
    }
}", DateTime.UtcNow);

            var res = proj.Patch(ctx, noPartial: true);
            Assert.Equal("fallback", res.Status);
            Assert.Contains("ChainChild", res.Reason ?? "");
        }
    }

    [Fact]
    public void EnumToString_AndInterpolatedEnum_DetectedAndRejectedForFullCompile()
    {
        // 1. enum.ToString()
        using (var proj = new TempProject())
        {
            var t0 = DateTime.UtcNow.AddSeconds(-10);
            string src = proj.WriteSource("Scripts/EnumToStr.cs", @"
namespace GameTest
{
    public enum Mode { Idle, Active }
    public class EnumReader
    {
        public Mode Current = Mode.Idle;
        public string Read() => Current.ToString();
    }
}", t0);
            string dll = proj.CompileAssembly("Game", new[] { src }, extraRefs: new[] { proj.BridgeDll });
            var ctx = proj.MakeCtx(proj.BuildAsmInfo("Game", dll, new[] { src }));
            proj.Snapshot(ctx);

            proj.WriteSource("Scripts/EnumToStr.cs", @"
namespace GameTest
{
    public enum Mode { Idle, Active, Boost }
    public class EnumReader
    {
        public Mode Current = Mode.Idle;
        public string Read() => Current.ToString();
    }
}", DateTime.UtcNow);

            var res = proj.Patch(ctx, noPartial: true);
            Assert.Equal("fallback", res.Status);
            Assert.Contains("ToString", res.Reason ?? "", StringComparison.OrdinalIgnoreCase);
        }

        // 2. C# 10 interpolated enum $""s={e}""
        using (var proj = new TempProject())
        {
            var t0 = DateTime.UtcNow.AddSeconds(-10);
            string src = proj.WriteSource("Scripts/EnumInterp.cs", @"
namespace GameTest
{
    public enum Mode { Idle, Active }
    public class EnumInterpReader
    {
        public Mode Current = Mode.Idle;
        public string Read() => $""s={Current}"";
    }
}", t0);
            string dll = proj.CompileAssembly("Game", new[] { src }, extraRefs: new[] { proj.BridgeDll });
            var ctx = proj.MakeCtx(proj.BuildAsmInfo("Game", dll, new[] { src }));
            proj.Snapshot(ctx);

            proj.WriteSource("Scripts/EnumInterp.cs", @"
namespace GameTest
{
    public enum Mode { Idle, Active, Boost }
    public class EnumInterpReader
    {
        public Mode Current = Mode.Idle;
        public string Read() => $""s={Current}"";
    }
}", DateTime.UtcNow);

            var res = proj.Patch(ctx, noPartial: true);
            Assert.Equal("fallback", res.Status);
            Assert.Contains("enum", res.Reason ?? "", StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void ModernCSharpPatterns_ExtendedPropertyPattern_AndThisRefStruct_PatchAndExecute()
    {
        using var proj = new TempProject();
        var t0 = DateTime.UtcNow.AddSeconds(-10);
        string src = proj.WriteSource("Scripts/ModernSyntax.cs", @"
namespace GameTest
{
    public struct Stats
    {
        public int Hp;
    }

    public class HolderObj
    {
        public Stats Sub;
    }

    public static class StatsExt
    {
        public static void Heal(this ref Stats s, int amt) { s.Hp += amt; }
    }

    public class Runner
    {
        public string Run(HolderObj o)
        {
            var st = new Stats { Hp = 10 };
            st.Heal(5);
            bool ok = o is { Sub.Hp: > 0 };
            return $""old|{ok}|{st.Hp}"";
        }
    }
}", t0);
        string dll = proj.CompileAssembly("Game", new[] { src }, extraRefs: new[] { proj.BridgeDll });
        var ctx = proj.MakeCtx(proj.BuildAsmInfo("Game", dll, new[] { src }));
        proj.Snapshot(ctx);

        proj.WriteSource("Scripts/ModernSyntax.cs", @"
namespace GameTest
{
    public struct Stats
    {
        public int Hp;
    }

    public class HolderObj
    {
        public Stats Sub;
    }

    public static class StatsExt
    {
        public static void Heal(this ref Stats s, int amt) { s.Hp += amt * 2; }
    }

    public class Runner
    {
        public string Run(HolderObj o)
        {
            var st = new Stats { Hp = 10 };
            st.Heal(5);
            bool ok = o is { Sub.Hp: > 0 };
            return $""new|{ok}|{st.Hp}"";
        }
    }
}", DateTime.UtcNow);

        var res = proj.Patch(ctx);
        Assert.True(res.Status == "patch", $"Expected patch, got {res.Status}: {res.Reason}");
        var patchBytes = TempProject.GetPatchDllBytes(res.Patches[0]);

        using var alc = new ProbeLoadContext(proj.BridgeDll, dll);
        var baseAsm = alc.LoadBytes(File.ReadAllBytes(dll));
        var patchAsm = alc.LoadBytes(patchBytes);

        var runnerType = baseAsm.GetType("GameTest.Runner", throwOnError: true)!;
        var holderObjType = baseAsm.GetType("GameTest.HolderObj", throwOnError: true)!;
        var statsType = baseAsm.GetType("GameTest.Stats", throwOnError: true)!;

        var runner = Activator.CreateInstance(runnerType)!;
        var ho = Activator.CreateInstance(holderObjType)!;
        var subVal = Activator.CreateInstance(statsType)!;
        statsType.GetField("Hp")!.SetValue(subVal, 42);
        holderObjType.GetField("Sub")!.SetValue(ho, subVal);

        var pm = res.Patches[0].Methods.FirstOrDefault(m => m.Name.Contains("Runner::Run"));
        Assert.True(pm != null, "Expected Runner::Run in patched methods, got: " + string.Join(", ", res.Patches[0].Methods.Select(m => m.Name)));
        var hType = patchAsm.GetType(pm!.Holder, throwOnError: true)!;
        var patchMethod = hType.GetMethod(pm.Patch, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)!;
        var actual = (string)patchMethod.Invoke(null, new object[] { runner, ho })!;
        Assert.Equal("new|True|15", actual);

        // Also invoke the patched `this ref Stats` extension method directly to verify ref mutation
        var pmHeal = res.Patches[0].Methods.FirstOrDefault(m => m.Name.Contains("StatsExt::Heal"));
        Assert.NotNull(pmHeal);
        var healType = patchAsm.GetType(pmHeal!.Holder, throwOnError: true)!;
        var healMethod = healType.GetMethod(pmHeal.Patch, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)!;
        object boxedStats = Activator.CreateInstance(statsType)!;
        statsType.GetField("Hp")!.SetValue(boxedStats, 10);
        object[] healArgs = { boxedStats, 5 };
        healMethod.Invoke(null, healArgs);
        Assert.Equal(20, statsType.GetField("Hp")!.GetValue(healArgs[0]));
    }

    [Fact]
    public void SyntaxDiff_TooltipNonSerialized_NotFalsePositiveForNonSerializedAttribute()
    {
        using var proj = new TempProject();
        var t0 = DateTime.UtcNow.AddSeconds(-10);
        string src = proj.WriteSource("Scripts/TooltipField.cs", @"
using UnityEngine;

namespace GameTest
{
    public class TooltipTarget : MonoBehaviour
    {
        [Tooltip(""NonSerialized"")]
        public int Health = 100;
    }
}", t0);
        string dll = proj.CompileAssembly("Game", new[] { src }, extraRefs: new[] { proj.BridgeDll });
        var ctx = proj.MakeCtx(proj.BuildAsmInfo("Game", dll, new[] { src }));
        proj.Snapshot(ctx);

        // Adding a new serialized field with [Tooltip("NonSerialized")] must treat it as Serialized (not NonSerialized!)
        proj.WriteSource("Scripts/TooltipField.cs", @"
using UnityEngine;

namespace GameTest
{
    public class TooltipTarget : MonoBehaviour
    {
        [Tooltip(""NonSerialized"")]
        public int Health = 100;

        [Tooltip(""NonSerialized"")]
        public int Armor = 50;
    }
}", DateTime.UtcNow);

        var res = proj.Patch(ctx);
        Assert.Equal("patch", res.Status);
        var armorField = res.Patches[0].Fields?.FirstOrDefault(f => f.Name == "Armor");
        Assert.NotNull(armorField);
        Assert.Equal("NonSerialized", armorField!.Tooltip);
    }
}
