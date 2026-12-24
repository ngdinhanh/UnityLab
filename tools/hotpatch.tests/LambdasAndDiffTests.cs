using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using HotPatch;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace HotPatch.Tests;

public class LambdasAndDiffTests
{
    [Fact]
    public void IEnumeratorGeneric_DoesNotTriggerUntypedStateMachineDetour_AndExecutesWithoutInvalidCast()
    {
        using var proj = new TempProject();
        var t0 = DateTime.UtcNow.AddSeconds(-10);
        string src = proj.WriteSource("Scripts/CoroGeneric.cs", @"
using System.Collections.Generic;

namespace GameTest
{
    public class SeqGen
    {
        public static IEnumerator<int> Numbers()
        {
            yield return 1;
            yield return 2;
        }
    }
}", t0);
        string dll = proj.CompileAssembly("Game", new[] { src }, extraRefs: new[] { proj.BridgeDll });
        var ctx = proj.MakeCtx(proj.BuildAsmInfo("Game", dll, new[] { src }));
        proj.Snapshot(ctx);

        proj.WriteSource("Scripts/CoroGeneric.cs", @"
using System.Collections.Generic;

namespace GameTest
{
    public class SeqGen
    {
        public static IEnumerator<int> Numbers()
        {
            yield return 10;
            yield return 20;
        }
    }
}", DateTime.UtcNow);

        var res = proj.Patch(ctx);
        Assert.Equal("patch", res.Status);
        // Must NOT detour MoveNext as untyped IEnumerator (which sets <>2__current typed as int via object ref -> InvalidCastException)
        Assert.DoesNotContain(res.Patches[0].Methods, m => m.Name.Contains("MoveNext", StringComparison.Ordinal) && m.Patch.Contains("_sm"));

        var patchBytes = TempProject.GetPatchDllBytes(res.Patches[0]);
        using var alc = new ProbeLoadContext(proj.BridgeDll, dll);
        alc.LoadBytes(File.ReadAllBytes(dll));
        var patchAsm = alc.LoadBytes(patchBytes);

        var pm = res.Patches[0].Methods.First(m => m.Name.Contains("SeqGen::Numbers"));
        var ht = patchAsm.GetType(pm.Holder, throwOnError: true)!;
        var patchMethod = ht.GetMethod(pm.Patch, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)!;

        var en = (IEnumerator<int>)patchMethod.Invoke(null, null)!;
        var items = new List<int>();
        while (en.MoveNext()) items.Add(en.Current);
        Assert.Equal(new[] { 10, 20 }, items);
    }

    [Fact]
    public void StateMachineDetour_PreservesYieldBreakInStringLiteral_AndDetoursMoveNext()
    {
        using var proj = new TempProject();
        var t0 = DateTime.UtcNow.AddSeconds(-10);
        string src = proj.WriteSource("Scripts/CoroStr.cs", @"
using System.Collections;

namespace GameTest
{
    public class CoroStr
    {
        public static string LastMsg;
        public static IEnumerator Run()
        {
            LastMsg = ""before"";
            yield return ""ok"";
            LastMsg = ""after"";
        }
    }
}", t0);
        string dll = proj.CompileAssembly("Game", new[] { src }, extraRefs: new[] { proj.BridgeDll });
        var ctx = proj.MakeCtx(proj.BuildAsmInfo("Game", dll, new[] { src }));
        proj.Snapshot(ctx);

        proj.WriteSource("Scripts/CoroStr.cs", @"
using System.Collections;

namespace GameTest
{
    public class CoroStr
    {
        public static string LastMsg;
        public static IEnumerator Run()
        {
            LastMsg = ""yield break;"";
            yield return ""yield break;"";
            LastMsg = ""done"";
        }
    }
}", DateTime.UtcNow);

        var res = proj.Patch(ctx);
        Assert.Equal("patch", res.Status);
        // StateMachineDetour must succeed and emit a MoveNext detour
        var smPatch = res.Patches[0].Methods.FirstOrDefault(m => m.Name.Contains("MoveNext") && m.Patch.Contains("_sm"));
        Assert.NotNull(smPatch);

        // Verify the emitted patch IL/assembly contains the literal string "yield break;" intact (not rewritten to __st = -1)
        var patchBytes = TempProject.GetPatchDllBytes(res.Patches[0]);
        using var alc = new ProbeLoadContext(proj.BridgeDll, dll);
        alc.LoadBytes(File.ReadAllBytes(dll));
        var patchAsm = alc.LoadBytes(patchBytes);

        var pm = res.Patches[0].Methods.First(m => m.Name.Contains("CoroStr::Run"));
        var ht = patchAsm.GetType(pm.Holder, throwOnError: true)!;
        var runMethod = ht.GetMethod(pm.Patch, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)!;
        var en = (IEnumerator)runMethod.Invoke(null, null)!;
        Assert.True(en.MoveNext());
        Assert.Equal("yield break;", en.Current);
    }

    [Fact]
    public void StateMachineDetour_RejectsUsingVarAcrossYield()
    {
        using var proj = new TempProject();
        var t0 = DateTime.UtcNow.AddSeconds(-10);
        string src = proj.WriteSource("Scripts/CoroUsing.cs", @"
using System;
using System.Collections;

namespace GameTest
{
    public sealed class DummyDisp : IDisposable
    {
        public void Dispose() {}
    }

    public class CoroUsing
    {
        public static IEnumerator Run()
        {
            using var d = new DummyDisp();
            yield return 1;
        }
    }
}", t0);
        string dll = proj.CompileAssembly("Game", new[] { src }, extraRefs: new[] { proj.BridgeDll });
        var ctx = proj.MakeCtx(proj.BuildAsmInfo("Game", dll, new[] { src }));
        proj.Snapshot(ctx);

        proj.WriteSource("Scripts/CoroUsing.cs", @"
using System;
using System.Collections;

namespace GameTest
{
    public sealed class DummyDisp : IDisposable
    {
        public void Dispose() {}
    }

    public class CoroUsing
    {
        public static IEnumerator Run()
        {
            using var d = new DummyDisp();
            yield return 2;
        }
    }
}", DateTime.UtcNow);

        var res = proj.Patch(ctx);
        Assert.Equal("patch", res.Status);
        // StateMachineDetour MUST reject `using var` across yield (must NOT emit _sm MoveNext detour)
        Assert.DoesNotContain(res.Patches[0].Methods, m => m.Name.Contains("MoveNext") && m.Patch.Contains("_sm"));
    }

    [Fact]
    public void StateMachineDetour_StopsAtNestedLocalFunctions()
    {
        using var proj = new TempProject();
        var t0 = DateTime.UtcNow.AddSeconds(-10);
        string src = proj.WriteSource("Scripts/CoroNested.cs", @"
using System.Collections;

namespace GameTest
{
    public class CoroNested
    {
        public static IEnumerator Outer()
        {
            IEnumerator Inner()
            {
                yield break;
            }
            yield return Inner();
        }
    }
}", t0);
        string dll = proj.CompileAssembly("Game", new[] { src }, extraRefs: new[] { proj.BridgeDll });
        var ctx = proj.MakeCtx(proj.BuildAsmInfo("Game", dll, new[] { src }));
        proj.Snapshot(ctx);

        proj.WriteSource("Scripts/CoroNested.cs", @"
using System.Collections;

namespace GameTest
{
    public class CoroNested
    {
        public static IEnumerator Outer()
        {
            IEnumerator Inner()
            {
                yield break;
            }
            var x = Inner();
            yield return x;
        }
    }
}", DateTime.UtcNow);

        // If YieldBreakRewriter recursed into Inner(), it would replace Inner()'s `yield break;` with `{ __st = -1; return false; }`
        // which would fail to compile because Inner() returns IEnumerator, not bool!
        // Thus a successful patch compilation proves YieldBreakRewriter stopped at the nested local function.
        var res = proj.Patch(ctx);
        Assert.Equal("patch", res.Status);
        Assert.Contains(res.Patches[0].Methods, m => m.Name.Contains("MoveNext") && m.Patch.Contains("_sm"));
    }
}
