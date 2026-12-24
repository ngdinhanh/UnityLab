using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using static Microsoft.CodeAnalysis.CSharp.SyntaxFactory;

namespace HotPatch;

// Hàm keo cho base.X() của một class phụ (mỗi hàm của kiểu cha một hàm keo, dùng chung trong class phụ)
sealed class ThunkSink
{
    public long Seq;
    public readonly List<string> Code = new();
    public readonly Dictionary<IMethodSymbol, string> Names = new(SymbolEqualityComparer.Default);
    public readonly Dictionary<string, string> Setters = new(); // "Kiểu::field" -> hàm ghi field qua reflection (field readonly trong constructor)
    public readonly Dictionary<string, string> Casts = new();   // hàm keo trả object thay kiểu ẩn -> kiểu thật để ép lại ở chỗ gọi
}

sealed partial class BodyRewriter
{
    public override SyntaxNode VisitThisExpression(ThisExpressionSyntax node)
    {
        if (!instance) { Fail("uses 'this' in a static member"); return node; }
        return IdentifierName("@this").WithTriviaFrom(node);
    }

    // base. dạng chưa hỗ trợ (dạng hỗ trợ được chặn trước ở VisitInvocationExpression / VisitMemberAccessExpression / VisitAssignmentExpression)
    public override SyntaxNode VisitBaseExpression(BaseExpressionSyntax node)
    {
        Fail("this form of base. (only calling methods and reading / assigning properties of the base type are supported)");
        return node;
    }

    // base.M(...) -> chuyển hướng generic nếu M được patched qua Redirect, gọi thẳng BaseDirect, gọi non-virtual, hoặc hàm keo BaseThunk
    SyntaxNode RewriteBaseCall(InvocationExpressionSyntax node, MemberAccessExpressionSyntax baseCall)
    {
        var sym = Sym(baseCall);
        if (sym is IMethodSymbol bmRedir && RedirectName(bmRedir) is string rfull)
            return RedirectCall(node, bmRedir, rfull);
        if (sym is IMethodSymbol { MethodKind: MethodKind.Ordinary } dm && BaseDirectName(dm) is string direct)
        {
            CheckUnchainedUse(dm, node);
            if (!instance || isStruct) { Fail("base." + dm.Name + " in a static method / struct"); return node; }
            var da = (ArgumentListSyntax)Visit(node.ArgumentList);
            da = da.WithArguments(da.Arguments.Insert(0, Argument(IdentifierName("@this"))));
            return InvocationExpression(ParseExpression(direct), CallerArgs(node, da)).WithTriviaFrom(node);
        }
        if (sym is not IMethodSymbol { MethodKind: MethodKind.Ordinary } bm) { Fail("base." + baseCall.Name + " (called through a delegate / property)"); return node; }
        if (!bm.IsVirtual && !bm.IsAbstract && !bm.IsOverride && instance && !isStruct && Self.BaseType != null)
        {
            var asBase = ParenthesizedExpression(CastExpression(ParseTypeName(Self.BaseType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)), IdentifierName("@this")));
            var baseMember = MemberAccessExpression(SyntaxKind.SimpleMemberAccessExpression, asBase, ((SimpleNameSyntax)Visit(baseCall.Name)).WithoutTrivia());
            if (NeedsPositionalNamedArgs(node, bm))
                return RewriteNamedArgsToPositional(node, bm, baseMember);
            var nvArgs = (ArgumentListSyntax)Visit(node.ArgumentList);
            return InvocationExpression(baseMember, CallerArgs(node, nvArgs)).WithTriviaFrom(node);
        }
        if (NeedsPositionalNamedArgs(node, bm)) { Fail($"base.{bm.Name}: named arguments on virtual base call after parameter rename"); return node; }
        if (node.ArgumentList.Arguments.Count < bm.Parameters.Count(p => !p.IsParams)) { Fail($"base.{bm.Name}: omits optional arguments"); return node; }
        if (BaseThunk(bm, bm.Name) is not string fn) return node;
        var visitedArgs = (ArgumentListSyntax)Visit(node.ArgumentList);
        return CallThunk(fn, visitedArgs.Arguments, node);
    }

    string BaseThunk(IMethodSymbol m, string what)
    {
        if (Thunks == null) { Fail("base." + what); return null; }
        var refs = m.DeclaringSyntaxReferences.Concat(m.AssociatedSymbol?.DeclaringSyntaxReferences ?? Enumerable.Empty<SyntaxReference>());
        if (refs.Any(r => AddedSet != null && AddedSet.Contains(r.GetSyntax()) || AllAdded != null && AllAdded.Contains(Holder.NodeKey(r.GetSyntax()))))
        {
            Fail($"base.{what}: method just added to the base type");
            return null;
        }
        bool ctor = m.MethodKind == MethodKind.Constructor;
        if (!ctor && (!instance || isStruct)) { Fail($"base.{what} in a static method / struct"); return null; }
        if (m.IsGenericMethod || OpenGeneric(m.ContainingType)) { Fail($"base.{what}: generic method / open generic type"); return null; }
        if (m.IsAbstract || m.ReturnsByRef || m.ReturnsByRefReadonly) { Fail($"base.{what}: abstract method / returns by ref"); return null; }
        bool needsDynCall = !ctor && !m.ReturnsVoid && !Holder.ReturnsInRegister(m.ReturnType);
        if (!needsDynCall && ((CSharpParseOptions)Model.SyntaxTree.Options).LanguageVersion < LanguageVersion.CSharp9) { Fail($"base.{what}: needs C# 9 (function pointers)"); return null; }
        if (m.Parameters.Any(p => p.Type.TypeKind is TypeKind.Dynamic or TypeKind.FunctionPointer or TypeKind.TypeParameter))
        {
            Fail($"base.{what}: unsupported parameter type");
            return null;
        }
        if (Thunks.Names.TryGetValue(m, out var known)) return known;
        string Ty(ITypeSymbol t) => t.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        if ((m.ReturnsVoid ? m.Parameters.Select(p => p.Type) : m.Parameters.Select(p => p.Type).Append(m.ReturnType)).Any(t => Holder.HiddenType(t) && (t.IsValueType || t.TypeKind == TypeKind.TypeParameter))
            || m.Parameters.Any(p => Holder.HiddenType(p.Type) && p.RefKind != RefKind.None))
        {
            Fail($"base.{what}: internal / private struct or ref parameter in the signature");
            return null;
        }
        string Sig(ITypeSymbol t) => Holder.HiddenType(t) ? "object" : Ty(t);
        string Mod(IParameterSymbol p) => p.RefKind switch { RefKind.Ref => "ref ", RefKind.Out => "out ", RefKind.In => "in ", _ => "" };
        string PName(IParameterSymbol p, int i) => string.IsNullOrEmpty(p.Name) ? "__p" + i : "@" + p.Name;
        string decl = Ty(m.ContainingType);
        string ret = m.ReturnsVoid ? "void" : Sig(m.ReturnType);
        string fn = $"__hrb{Thunks.Seq}_{Thunks.Names.Count}";
        var ps = m.Parameters.Select((p, i) => (p.IsParams ? "params " : "") + Mod(p) + Sig(p.Type) + " " + PName(p, i));
        var args = m.Parameters.Select((p, i) => Mod(p) + PName(p, i));
        var fpTypes = m.Parameters.Select(p => Mod(p) + Sig(p.Type)).Prepend("object").Append(ret);
        if (!m.ReturnsVoid && Holder.HiddenType(m.ReturnType)) Thunks.Casts[fn] = Ty(m.ReturnType);
        var types = m.Parameters.Select(p => $"typeof({Ty(p.Type)})" + (p.RefKind != RefKind.None ? ".MakeByRefType()" : ""));
        const string flags = "global::System.Reflection.BindingFlags.Instance | global::System.Reflection.BindingFlags.Public | " +
                             "global::System.Reflection.BindingFlags.NonPublic | global::System.Reflection.BindingFlags.DeclaredOnly";
        if (needsDynCall)
        {
            var sigTypes = m.Parameters.Select(p => $"typeof({Sig(p.Type)})" + (p.RefKind != RefKind.None ? ".MakeByRefType()" : "")).Prepend("typeof(object)");
            var ldArgs = new StringBuilder();
            for (int pi = 0; pi < m.Parameters.Length; pi++)
            {
                ldArgs.Append($"        __il.Emit(global::System.Reflection.Emit.OpCodes.Ldarg, {pi + 1});\n");
                if (Holder.HiddenType(m.Parameters[pi].Type))
                    ldArgs.Append($"        __il.Emit(global::System.Reflection.Emit.OpCodes.Castclass, typeof({Ty(m.Parameters[pi].Type)}));\n");
            }
            Thunks.Code.Add(
                $"unsafe delegate {ret} {fn}_D({string.Join(", ", ps.Prepend("object @this"))});\n" +
                $"static {fn}_D {fn}_d;\n" +
                $"internal static unsafe {ret} {fn}({string.Join(", ", ps.Prepend("object @this"))}) {{\n" +
                $"    if ({fn}_d == null) {{\n" +
                $"        var __m = typeof({decl}).GetMethod(\"{m.MetadataName}\", {flags}, null, new global::System.Type[] {{ {string.Join(", ", types)} }}, null)\n" +
                $"            ?? throw new global::System.MissingMethodException(\"{decl}\", \"{m.MetadataName}\");\n" +
                $"        var __dm = new global::System.Reflection.Emit.DynamicMethod(\"{fn}\", typeof({ret}), new global::System.Type[] {{ {string.Join(", ", sigTypes)} }}, typeof({decl}), true);\n" +
                $"        var __il = __dm.GetILGenerator();\n" +
                $"        __il.Emit(global::System.Reflection.Emit.OpCodes.Ldarg_0);\n" +
                $"        __il.Emit(global::System.Reflection.Emit.OpCodes.Castclass, typeof({decl}));\n" +
                ldArgs +
                $"        __il.Emit(global::System.Reflection.Emit.OpCodes.Call, __m);\n" +
                $"        __il.Emit(global::System.Reflection.Emit.OpCodes.Ret);\n" +
                $"        {fn}_d = ({fn}_D)__dm.CreateDelegate(typeof({fn}_D));\n" +
                $"    }}\n" +
                $"    return {fn}_d({string.Join(", ", args.Prepend("@this"))});\n" +
                "}");
        }
        else
        {
            Thunks.Code.Add(
                $"static global::System.IntPtr {fn}_p;\n" +
                $"internal static unsafe {ret} {fn}({string.Join(", ", ps.Prepend("object @this"))}) {{\n" +
                $"    if ({fn}_p == global::System.IntPtr.Zero)\n" +
                $"        {fn}_p = (typeof({decl}).{(ctor ? "GetConstructor(" : $"GetMethod(\"{m.MetadataName}\", ")}{flags}, null, new global::System.Type[] {{ {string.Join(", ", types)} }}, null)\n" +
                $"            ?? throw new global::System.MissingMethodException(\"{decl}\", \"{m.MetadataName}\")).MethodHandle.GetFunctionPointer();\n" +
                $"    {(m.ReturnsVoid ? "" : "return ")}((delegate*<{string.Join(", ", fpTypes)}>){fn}_p)({string.Join(", ", args.Prepend("@this"))});\n" +
                "}");
        }
        Thunks.Names[m] = fn;
        return fn;
    }

    ExpressionSyntax CallThunk(string fn, IEnumerable<ArgumentSyntax> args, SyntaxNode trivia)
    {
        ExpressionSyntax call = InvocationExpression(IdentifierName(fn), ArgumentList(SeparatedList(args.Prepend(Argument(IdentifierName("@this"))))));
        if (Thunks != null && Thunks.Casts.TryGetValue(fn, out var t)) call = ParenthesizedExpression(CastExpression(ParseTypeName(t), call));
        return call.WithTriviaFrom(trivia);
    }

    // base.Prop (đọc). base.M(...) đã chặn ở VisitInvocationExpression
    SyntaxNode BaseMember(MemberAccessExpressionSyntax node)
    {
        var p = Sym(node) as IPropertySymbol;
        bool written = node.Parent is AssignmentExpressionSyntax a && a.Left == node
                       || node.Parent is ArgumentSyntax arg && !arg.RefKindKeyword.IsKind(SyntaxKind.None)
                       || node.Parent is PostfixUnaryExpressionSyntax
                       || node.Parent is PrefixUnaryExpressionSyntax pu && (pu.IsKind(SyntaxKind.PreIncrementExpression) || pu.IsKind(SyntaxKind.PreDecrementExpression));
        if (p is { IsIndexer: false } && !written)
        {
            var g = p;
            while (g.GetMethod == null && g.OverriddenProperty != null) g = g.OverriddenProperty;
            if (g.GetMethod != null)
            {
                if (BaseDirectName(g.GetMethod) is string direct)
                {
                    if (!instance || isStruct) { Fail("base." + p.Name + " in a static method / struct"); return node; }
                    return ParseExpression($"{direct}(@this)").WithTriviaFrom(node);
                }
                return BaseThunk(g.GetMethod, "get " + p.Name) is string fn ? CallThunk(fn, Array.Empty<ArgumentSyntax>(), node) : node;
            }
        }
        Fail("base." + node.Name + " (only calling methods and reading / assigning properties of the base type are supported)");
        return node;
    }
}
