using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using static Microsoft.CodeAnalysis.CSharp.SyntaxFactory;

namespace HotPatch;

static partial class Holder
{
    internal static bool HiddenType(ITypeSymbol t) => t switch
    {
        IArrayTypeSymbol a => HiddenType(a.ElementType),
        IPointerTypeSymbol p => HiddenType(p.PointedAtType),
        INamedTypeSymbol n => HiddenChain(n) || n.TypeArguments.Any(HiddenType),
        _ => false,
    };

    static bool HiddenChain(INamedTypeSymbol n)
    {
        for (var x = n; x != null; x = x.ContainingType)
            if (x.DeclaredAccessibility is Accessibility.Private or Accessibility.Protected or Accessibility.ProtectedAndInternal or Accessibility.Internal) return true;
        return false;
    }

    internal static INamedTypeSymbol HiddenEnum(ITypeSymbol t) => t is INamedTypeSymbol { TypeKind: TypeKind.Enum, EnumUnderlyingType: { } u } && HiddenType(t) ? u : null;

    static List<string> HideSignature(Change c, IMethodSymbol m, INamedTypeSymbol self, bool detourOnly, ref string thisParam, List<string> pTexts, ref string ret, out string retCast)
    {
        retCast = null;
        var prefix = new List<string>();
        bool hideThis = thisParam != null && HiddenType(self);
        bool hideRet = ret != null && !m.ReturnsVoid && HiddenType(m.ReturnType);
        var hidden = m.Parameters.Where(p => HiddenType(p.Type)).ToList();
        if (!hideThis && !hideRet && hidden.Count == 0) return prefix;
        string why = $"{c.Display}: an internal / private type in the signature";
        bool canHideAdded = c.Added && !c.Override && c.Kind is "method" or "get" or "set"
            && c.Decl is not (OperatorDeclarationSyntax or ConversionOperatorDeclarationSyntax)
            && c.Property is not IndexerDeclarationSyntax;
        bool structThis = hideThis && (c.IsStruct || self.IsValueType);
        if (!detourOnly && (!canHideAdded || structThis || hidden.Any(p => p.IsParams)))
            throw new UnsupportedException(why + " of a new / dispatched method");
        if (structThis && !(thisParam?.StartsWith("ref ") ?? false)) throw new UnsupportedException(why + " (struct)");
        if (hideRet && ((m.ReturnType.IsValueType && HiddenEnum(m.ReturnType) == null) || m.IsAsync || ContainsYield(c.Decl) || m.ReturnsByRef || m.ReturnsByRefReadonly))
            throw new UnsupportedException(why + " (struct / async / iterator / ref return value)");
        if (hidden.Any(p => p.Type.IsValueType && HiddenEnum(p.Type) == null || p.RefKind != RefKind.None) || hidden.Count > 0 && pTexts.Count != m.Parameters.Length)
            throw new UnsupportedException(why + " (struct passed by value / ref / out parameter)");
        string T(ITypeSymbol t) => t.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        if (structThis) { thisParam = "ref byte @this__r"; prefix.Add($"ref {T(self)} @this = ref global::Unity.Collections.LowLevel.Unsafe.UnsafeUtility.As<byte, {T(self)}>(ref @this__r);"); }
        else if (hideThis) { thisParam = "object @this__o"; prefix.Add($"var @this = ({T(self)})@this__o;"); }
        if (hideRet)
        {
            var u = HiddenEnum(m.ReturnType);
            ret = u == null ? "object" : T(u);
            if (u != null) retCast = T(m.ReturnType);
        }
        foreach (var p in hidden)
        {
            int i = m.Parameters.IndexOf(p);
            var u = HiddenEnum(p.Type);
            pTexts[i] = (u == null ? "object" : T(u)) + " __o_" + p.Name;
            prefix.Add($"var @{p.Name} = ({T(p.Type)})__o_{p.Name};");
        }
        return prefix;
    }
}

sealed partial class BodyRewriter
{
    static string CastTarget(ITypeSymbol targetType, ExpressionSyntax visitedArg)
    {
        string tFq = targetType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        string raw = visitedArg.WithoutTrivia().ToFullString();
        bool noParens = visitedArg is ImplicitObjectCreationExpressionSyntax;
        string inner = noParens ? raw : $"({raw})";
        if (Holder.HiddenEnum(targetType) is { } hu)
            return $"({hu.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)})(({tFq}){inner})";
        return Holder.HiddenType(targetType) ? $"(object)(({tFq}){inner})" : $"({tFq}){inner}";
    }

    static ArgumentSyntax ParseArg(string exprText)
    {
        var parsed = ParseArgumentList("(" + exprText + ")");
        return parsed.Arguments.Count == 1 ? parsed.Arguments[0] : Argument(ParseExpression(exprText));
    }

    SyntaxNode RedirectCall(InvocationExpressionSyntax node, IMethodSymbol m, string full)
    {
        string FQ(ITypeSymbol t) => t.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        var args = node.ArgumentList.Arguments;
        if (args.Any(a => !a.RefKindKeyword.IsKind(SyntaxKind.None) || a.NameColon != null) || args.Count != m.Parameters.Length
            || m.Parameters.Any(p => p.IsParams))
        {
            Fail($"calls generic method {m.Name} with named / ref / optional / params arguments");
            return node;
        }
        string recv = "null";
        if (!m.IsStatic)
        {
            switch (node.Expression)
            {
                case SimpleNameSyntax:
                case MemberAccessExpressionSyntax { Expression: ThisExpressionSyntax or BaseExpressionSyntax }:
                    if (!instance) { Fail($"calls instance generic method {m.Name} from a static method"); return node; }
                    recv = "@this";
                    break;
                case MemberAccessExpressionSyntax ma:
                    recv = "(" + ((ExpressionSyntax)Visit(ma.Expression)).WithoutTrivia().ToFullString() + " ?? throw new global::System.NullReferenceException())";
                    break;
                default:
                    Fail($"calls generic method {m.Name} in this form (?., through a delegate)");
                    return node;
            }
        }
        var packed = args.Select((a, i) => CastTarget(m.Parameters[i].Type, (ExpressionSyntax)Visit(a.Expression)));
        var allTypeArgs = Holder.ChainArgs(m.ContainingType).Concat(m.TypeArguments).Select(FQ);
        string call = $"{full}<{string.Join(", ", allTypeArgs)}>({recv}, new object[] {{ {string.Join(", ", packed)} }})";
        return ParseExpression(m.ReturnsVoid ? call : $"(({FQ(m.ReturnType)}){call})").WithTriviaFrom(node);
    }

    Change AddedField(ISymbol s)
    {
        if (s is not (IFieldSymbol or IPropertySymbol { IsIndexer: false }) || AddedFields == null) return null;
        foreach (var r in s.OriginalDefinition.DeclaringSyntaxReferences)
            if (AddedFields.TryGetValue(Holder.NodeKey(r.GetSyntax()), out var c)) return c;
        return null;
    }

    internal string HotFieldText(IFieldSymbol f, Change c, string receiver) =>
        HotField(f, c, ParseExpression(receiver), ParseExpression("x"))?.WithoutTrivia().ToFullString();

    ExpressionSyntax HotField(ISymbol sym, Change c, ExpressionSyntax receiver, SyntaxNode trivia)
    {
        if (sym is IPropertySymbol prop) return HotProperty(prop, c, receiver, trivia);
        var f = (IFieldSymbol)sym;
        string T = f.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        if (f.IsConst)
        {
            if (!f.HasConstantValue) { Fail("new const " + f.Name); return null; }
            var v = f.ConstantValue;
            ExpressionSyntax lit = v switch
            {
                null => LiteralExpression(SyntaxKind.NullLiteralExpression),
                string s => LiteralExpression(SyntaxKind.StringLiteralExpression, Literal(s)),
                bool b => LiteralExpression(b ? SyntaxKind.TrueLiteralExpression : SyntaxKind.FalseLiteralExpression),
                char ch => LiteralExpression(SyntaxKind.CharacterLiteralExpression, Literal(ch)),
                int i => LiteralExpression(SyntaxKind.NumericLiteralExpression, Literal(i)),
                uint u => LiteralExpression(SyntaxKind.NumericLiteralExpression, Literal(u)),
                long l => LiteralExpression(SyntaxKind.NumericLiteralExpression, Literal(l)),
                ulong ul => LiteralExpression(SyntaxKind.NumericLiteralExpression, Literal(ul)),
                float fl => LiteralExpression(SyntaxKind.NumericLiteralExpression, Literal(fl)),
                double d => LiteralExpression(SyntaxKind.NumericLiteralExpression, Literal(d)),
                decimal m => LiteralExpression(SyntaxKind.NumericLiteralExpression, Literal(m)),
                _ => ParseExpression(Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture)),
            };
            return ParseExpression($"(({T})({lit.ToFullString()}))").WithTriviaFrom(trivia);
        }
        for (var bt = f.ContainingType.BaseType; bt != null; bt = bt.BaseType)
            if (bt.GetMembers(f.Name).Length > 0) { Fail($"new field {f.Name} has the same name as a member of {bt.Name}"); return null; }
        var declNode = f.OriginalDefinition.DeclaringSyntaxReferences[0].GetSyntax() as VariableDeclaratorSyntax;
        string key = Holder.HotFieldKey(c, f.Name, f.IsStatic, declNode?.Initializer?.Value);
        string init = "null";
        if (declNode != null && FieldInits != null && FieldInits.TryGetValue(Holder.NodeKey(declNode), out var gInit))
        {
            var targs = Holder.ChainArgs(f.ContainingType).Select(a => a.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat));
            init = $"() => ({T}){gInit}<{string.Join(", ", targs)}>()";
        }
        else if (declNode?.Initializer?.Value is ExpressionSyntax value && !Expanding.Contains(f.OriginalDefinition))
        {
            var model = Model.Compilation.GetSemanticModel(declNode.SyntaxTree);
            var owner = f.OriginalDefinition.ContainingType;
            var rw = new BodyRewriter(model, owner, false, false, names)
            {
                AddedSet = AddedSet, AddedFields = AddedFields, AllAdded = AllAdded, Thunks = Thunks, Expanding = Expanding, AddedMethodNames = AddedMethodNames,
                Global = Global, GlobalById = GlobalById, Dll = Dll, BaseDirect = BaseDirect, BaseDirectById = BaseDirectById, Redirect = Redirect, RedirectById = RedirectById, ParamRenamed = ParamRenamed,
                ParamRenamedFamilies = ParamRenamedFamilies, ParamRenamedFastNames = ParamRenamedFastNames, ParamRenamedDocIds = ParamRenamedDocIds,
                NonThunkedAdded = NonThunkedAdded, NonThunkedDocIds = NonThunkedDocIds,
                UnchainedDeclChanges = UnchainedDeclChanges, UnchainedDocIds = UnchainedDocIds,
                EscapedDecls = EscapedDecls, EscapedDocIds = EscapedDocIds,
                ConstLits = ConstLits, ChangedDefaults = ChangedDefaults, FieldInits = FieldInits,
                CallerMember = f.Name, CallerFile = Holder.CallerPath(declNode.SyntaxTree.FilePath),
            };
            Expanding.Add(f.OriginalDefinition);
            string text;
            try { text = value is InitializerExpressionSyntax arr ? "new " + T + " " + rw.Visit(arr).ToFullString() : rw.Visit(value).ToFullString(); }
            finally { Expanding.Remove(f.OriginalDefinition); }
            if (rw.Unsupported != null) { Fail($"initializer of new field {f.Name}: {rw.Unsupported}"); return null; }
            init = $"() => {text.Trim()}";
        }
        else if (c.Serialized && UnityDefault(f.Type, T) is string def)
            init = def;
        string keyLit = SymbolDisplay.FormatLiteral(key, true);
        if (c.CarryFrom != null)
        {
            string typeOf = $"typeof({f.ContainingType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)})";
            init = $"global::{Bridge.Namespace}.HotFields.Carry<{T}>({(f.IsStatic ? "null" : receiver.ToFullString().Trim())}, {typeOf}, {SymbolDisplay.FormatLiteral(c.TypeName + "::" + c.CarryFrom, true)}, {SymbolDisplay.FormatLiteral(c.CarryFrom, true)}, {init})";
        }
        string staticKey = Holder.IsGenericChain(f.ContainingType)
            ? $"{keyLit} + \"@\" + typeof({f.ContainingType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)}).TypeHandle.Value"
            : keyLit;
        string owner2 = f.IsStatic ? $"Static<{T}>({staticKey}, {init})" : $"Get<{T}>({receiver.ToFullString().Trim()}, {keyLit}, {init})";
        return ParseExpression("global::" + Bridge.Namespace + ".HotFields." + owner2 + ".f").WithTriviaFrom(trivia);
    }

    ExpressionSyntax HotProperty(IPropertySymbol p, Change c, ExpressionSyntax receiver, SyntaxNode trivia)
    {
        string T = p.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        for (var bt = p.ContainingType.BaseType; bt != null; bt = bt.BaseType)
            if (bt.GetMembers(p.Name).Length > 0) { Fail($"new property {p.Name} has the same name as a member of {bt.Name}"); return null; }
        var pd = p.OriginalDefinition.DeclaringSyntaxReferences[0].GetSyntax() as PropertyDeclarationSyntax;
        string key = Holder.HotFieldKey(c, p.Name, p.IsStatic, pd?.Initializer?.Value), init = "null";
        if (pd != null && FieldInits != null && FieldInits.TryGetValue(Holder.NodeKey(pd), out var gInit))
        {
            var targs = Holder.ChainArgs(p.ContainingType).Select(a => a.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat));
            init = $"() => ({T}){gInit}<{string.Join(", ", targs)}>()";
        }
        else if (pd is { Initializer.Value: ExpressionSyntax value } && !Expanding.Contains(p.OriginalDefinition))
        {
            var model = Model.Compilation.GetSemanticModel(pd.SyntaxTree);
            var rw = new BodyRewriter(model, p.OriginalDefinition.ContainingType, false, false, names)
            {
                AddedSet = AddedSet, AddedFields = AddedFields, AllAdded = AllAdded, Thunks = Thunks, Expanding = Expanding, AddedMethodNames = AddedMethodNames,
                Global = Global, GlobalById = GlobalById, Dll = Dll, BaseDirect = BaseDirect, BaseDirectById = BaseDirectById, Redirect = Redirect, RedirectById = RedirectById, ParamRenamed = ParamRenamed,
                ParamRenamedFamilies = ParamRenamedFamilies, ParamRenamedFastNames = ParamRenamedFastNames, ParamRenamedDocIds = ParamRenamedDocIds,
                NonThunkedAdded = NonThunkedAdded, NonThunkedDocIds = NonThunkedDocIds,
                UnchainedDeclChanges = UnchainedDeclChanges, UnchainedDocIds = UnchainedDocIds,
                EscapedDecls = EscapedDecls, EscapedDocIds = EscapedDocIds,
                ConstLits = ConstLits, ChangedDefaults = ChangedDefaults, FieldInits = FieldInits,
                CallerMember = p.Name, CallerFile = Holder.CallerPath(pd.SyntaxTree.FilePath),
            };
            Expanding.Add(p.OriginalDefinition);
            string text;
            try { text = value is InitializerExpressionSyntax arr ? "new " + T + " " + rw.Visit(arr).ToFullString() : rw.Visit(value).ToFullString(); }
            finally { Expanding.Remove(p.OriginalDefinition); }
            if (rw.Unsupported != null) { Fail($"initializer of new property {p.Name}: {rw.Unsupported}"); return null; }
            init = $"() => {text.Trim()}";
        }
        string keyLit = SymbolDisplay.FormatLiteral(key, true);
        string staticKey = Holder.IsGenericChain(p.ContainingType)
            ? $"{keyLit} + \"@\" + typeof({p.ContainingType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)}).TypeHandle.Value"
            : keyLit;
        string owner = p.IsStatic ? $"Static<{T}>({staticKey}, {init})" : $"Get<{T}>({receiver.ToFullString().Trim()}, {keyLit}, {init})";
        return ParseExpression("global::" + Bridge.Namespace + ".HotFields." + owner + ".f").WithTriviaFrom(trivia);
    }

    static string UnityDefault(ITypeSymbol t, string T)
    {
        if (t.SpecialType == SpecialType.System_String) return "() => \"\"";
        if (t is IArrayTypeSymbol { Rank: 1 } arr)
            return $"() => global::System.Array.Empty<{arr.ElementType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)}>()";
        if (t is not INamedTypeSymbol { TypeKind: TypeKind.Class, IsAbstract: false } nt) return null;
        if (nt.OriginalDefinition.ToDisplayString() == "System.Collections.Generic.List<T>") return $"() => new {T}()";
        bool unityObject = false;
        for (var b = nt; b != null; b = b.BaseType) if (b.ToDisplayString() == "UnityEngine.Object") unityObject = true;
        bool serializable = nt.GetAttributes().Any(a => a.AttributeClass?.Name == "SerializableAttribute");
        bool defaultCtor = nt.InstanceConstructors.Any(c => c.Parameters.Length == 0);
        return !unityObject && serializable && defaultCtor ? $"() => new {T}()" : null;
    }

    string AddedAccessor(IPropertySymbol p, bool setter)
    {
        var acc = setter ? p.SetMethod : p.GetMethod;
        return acc == null ? null : AddedAccessorOf(acc);
    }

    string AddedAccessorOf(IMethodSymbol acc)
    {
        if (acc == null) return null;
        if (Global != null)
            foreach (var r in acc.OriginalDefinition.DeclaringSyntaxReferences)
                for (var n = r.GetSyntax(); n != null && n is not BaseTypeDeclarationSyntax; n = n.Parent)
                {
                    if (Global.TryGetValue(n, out var g)) return g;
                    if (n is BasePropertyDeclarationSyntax) break;
                }
        if (GlobalById != null && Holder.DocId(acc) is string id && GlobalById.TryGetValue(id, out var gid)) return gid;
        return null;
    }

    SyntaxNode AddedPropertyAssign(AssignmentExpressionSyntax node, IPropertySymbol p)
    {
        if (node.Parent is InitializerExpressionSyntax ie && (ie.IsKind(SyntaxKind.ObjectInitializerExpression) || ie.IsKind(SyntaxKind.WithInitializerExpression)))
        {
            Fail($"uses new / changed property {p.Name} in an object initializer");
            return node;
        }
        if (p.SetMethod == null) { Fail($"property {p.Name} has no setter"); return node; }
        bool simple = node.IsKind(SyntaxKind.SimpleAssignmentExpression);
        if (!simple && p.GetMethod == null) { Fail($"property {p.Name} has no getter"); return node; }
        string op = node.Kind() switch
        {
            SyntaxKind.SimpleAssignmentExpression => "=",
            SyntaxKind.CoalesceAssignmentExpression => "??=",
            SyntaxKind.AddAssignmentExpression => "+",
            SyntaxKind.SubtractAssignmentExpression => "-",
            SyntaxKind.MultiplyAssignmentExpression => "*",
            SyntaxKind.DivideAssignmentExpression => "/",
            SyntaxKind.ModuloAssignmentExpression => "%",
            SyntaxKind.AndAssignmentExpression => "&",
            SyntaxKind.OrAssignmentExpression => "|",
            SyntaxKind.ExclusiveOrAssignmentExpression => "^",
            SyntaxKind.LeftShiftAssignmentExpression => "<<",
            SyntaxKind.RightShiftAssignmentExpression => ">>",
            _ => null,
        };
        if (op == null) { Fail($"unsupported assignment on new / changed property {p.Name}"); return node; }
        string rhs = ((ExpressionSyntax)Visit(node.Right)).WithoutTrivia().ToFullString();
        bool isNullableProp = p.Type.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T;
        string isNull = isNullableProp ? "!__o.HasValue" : "(object)__o == null";
        if (op == "??=" && isNullableProp && Model.GetTypeInfo(node).Type is { } exprResType
            && exprResType.OriginalDefinition.SpecialType != SpecialType.System_Nullable_T)
        {
            string resT = exprResType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
            return EmitAddedPropertyWrite(node, node.Left, p, (_, read, write) =>
                $"{ p.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) } __o = {read}; if (!__o.HasValue) {{ {resT} __rhs = ({rhs}); __o = __rhs; {write("__o")}; return __rhs; }} return __o.GetValueOrDefault();",
                resT);
        }
        return EmitAddedPropertyWrite(node, node.Left, p, (propT, read, write) =>
            op == "=" ? $"{propT} __v = ({rhs}); {write("__v")}; return __v;"
            : op == "??=" ? $"{propT} __o = {read}; if ({isNull}) {{ __o = ({rhs}); {write("__o")}; }} return __o;"
            : $"{propT} __v = ({propT})(({read}) {op} ({rhs})); {write("__v")}; return __v;");
    }

    SyntaxNode AddedPropertyIncDec(ExpressionSyntax node, ExpressionSyntax operand, IPropertySymbol p, bool inc, bool post)
    {
        if (p.GetMethod == null || p.SetMethod == null) { Fail($"property {p.Name} needs both get and set for ++ / --"); return node; }
        string sign = inc ? "+" : "-";
        return EmitAddedPropertyWrite(node, operand, p, (propT, read, write) =>
            post ? $"{propT} __o = {read}; {propT} __v = ({propT})(__o {sign} 1); {write("__v")}; return __o;"
                 : $"{propT} __v = ({propT})(({read}) {sign} 1); {write("__v")}; return __v;");
    }

    SyntaxNode EmitAddedPropertyWrite(ExpressionSyntax whole, ExpressionSyntax target, IPropertySymbol p, Func<string, string, Func<string, string>, string> mkBody, string customRetT = null)
    {
        if (AddedAccessor(p, false) != null) CheckUnchainedUse(p.GetMethod, whole);
        if (AddedAccessor(p, true) != null) CheckUnchainedUse(p.SetMethod, whole);
        if (!p.IsStatic && p.ContainingType.IsValueType) { Fail($"new / changed property {p.Name} of a struct"); return whole; }
        string propT = p.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        string retT = customRetT ?? propT;
        string ownerT = p.ContainingType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        bool hidePropT = Holder.HiddenType(p.Type);
        var propEnumU = Holder.HiddenEnum(p.Type)?.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        if (p.IsStatic)
        {
            string read = AddedAccessor(p, false) is string gh ? (hidePropT ? $"(({propT}){gh}())" : $"{gh}()") : $"{ownerT}.{Escape(p.Name)}";
            string Write(string v) => AddedAccessor(p, true) is string sh ? $"{sh}({(propEnumU != null ? $"({propEnumU})({v})" : v)})" : $"{ownerT}.{Escape(p.Name)} = {v}";
            return ParseExpression($"((global::System.Func<{retT}>)(() => {{ {mkBody(propT, read, Write)} }}))()").WithTriviaFrom(whole);
        }
        var recvSyntax = target is MemberAccessExpressionSyntax lm ? lm.Expression : null;
        string recvExpr;
        if (recvSyntax == null || recvSyntax is ThisExpressionSyntax)
        {
            if (!instance) { Fail($"uses new instance property {p.Name} in a static method"); return whole; }
            recvExpr = "@this";
        }
        else recvExpr = ((ExpressionSyntax)Visit(recvSyntax)).WithoutTrivia().ToFullString();
        string iread = AddedAccessor(p, false) is string igh ? (hidePropT ? $"(({propT}){igh}(__r))" : $"{igh}(__r)") : $"__r.{Escape(p.Name)}";
        string IWrite(string v) => AddedAccessor(p, true) is string ish ? $"{ish}(__r, {(propEnumU != null ? $"({propEnumU})({v})" : v)})" : $"__r.{Escape(p.Name)} = {v}";
        return ParseExpression($"((global::System.Func<{ownerT}, {retT}>)(__r => {{ if ((object)__r == null) throw new global::System.NullReferenceException(); {mkBody(propT, iread, IWrite)} }}))({recvExpr})").WithTriviaFrom(whole);
    }

    SyntaxNode AddedPropertyRead(SimpleNameSyntax name, ExpressionSyntax recvSyntax, SyntaxNode whole)
    {
        if (Sym(whole) is not IPropertySymbol p) return null;
        var parent = whole.Parent;
        if (parent is AssignmentExpressionSyntax a && a.Left == whole
            || parent is PrefixUnaryExpressionSyntax pu && (pu.IsKind(SyntaxKind.PreIncrementExpression) || pu.IsKind(SyntaxKind.PreDecrementExpression))
            || parent is PostfixUnaryExpressionSyntax po && (po.IsKind(SyntaxKind.PostIncrementExpression) || po.IsKind(SyntaxKind.PostDecrementExpression)))
            return null;
        if (AddedAccessor(p, false) is not string get) return null;
        CheckUnchainedUse(p.GetMethod, whole);
        if (parent is ArgumentSyntax arg && !arg.RefKindKeyword.IsKind(SyntaxKind.None) && !arg.RefKindKeyword.IsKind(SyntaxKind.InKeyword))
        {
            Fail($"passes property {p.Name} by ref / out");
            return null;
        }
        string gcall = get + "(" + AccessorReceiver(p, recvSyntax) + ")";
        if (Holder.HiddenType(p.Type)) gcall = $"(({p.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)}){gcall})";
        return ParseExpression(gcall).WithTriviaFrom(whole);
    }

    string AccessorReceiver(IPropertySymbol p, ExpressionSyntax recvSyntax)
    {
        if (p.IsStatic) return "";
        if (p.ContainingType.IsValueType) { Fail($"new property {p.Name} of a struct"); return "@this"; }
        if (recvSyntax == null || recvSyntax is ThisExpressionSyntax)
        {
            if (!instance) Fail($"uses new instance property {p.Name} in a static method");
            return "@this";
        }
        var recv = ((ExpressionSyntax)Visit(recvSyntax)).WithoutTrivia().ToFullString();
        return $"({recv}) ?? throw new global::System.NullReferenceException()";
    }

    public override SyntaxNode VisitMemberAccessExpression(MemberAccessExpressionSyntax node)
    {
        if (node.Expression is BaseExpressionSyntax) return BaseMember(node);
        var sym = Sym(node);
        // Tuple / anonymous type members (.f, .Item1): giữ nguyên, không bị đánh nhầm là field/member của kiểu chứa
        if (sym?.ContainingType is { IsTupleType: true } or { IsAnonymousType: true })
            return base.VisitMemberAccessExpression(node);
        var recvType = ReceiverTypeOf(node, null);
        if (sym != null)
        {
            CheckAccess(sym, recvType);
            if (sym is IPropertySymbol mp && mp.GetMethod != null
                && !(node.Parent is AssignmentExpressionSyntax maAsg && maAsg.Left == node && maAsg.IsKind(SyntaxKind.SimpleAssignmentExpression)))
                CheckAccess(mp.GetMethod, recvType);
        }
        if (ChangedConst(sym, node) is ExpressionSyntax cv) return cv;
        if (sym is IEventSymbol ev && FieldLikeEvent(ev) && !IsAddRemoveTarget(node) && !(node.Parent is AssignmentExpressionSyntax asg && asg.Left == node))
            return EventRead(ev, ev.IsStatic || node.Expression is ThisExpressionSyntax ? null : (ExpressionSyntax)Visit(node.Expression), node) ?? node;
        if (AddedPropertyRead(node.Name, node.Expression, node) is SyntaxNode prop) return prop;
        if (!(node.Parent is InvocationExpressionSyntax inv && inv.Expression == node)
            && !(node.Parent is ArgumentSyntax { Parent.Parent: ObjectCreationExpressionSyntax oc } && Model.GetTypeInfo(oc).Type is { TypeKind: TypeKind.Delegate })
            && sym is IMethodSymbol mg && AddedName(mg) is string mgHolder)
        {
            CheckAccess(mg);
            return AddedMethodGroup(node, node.Expression, mg, mgHolder) ?? node;
        }
        if (sym is (IFieldSymbol or IPropertySymbol) and var f && AddedField(f) is Change c)
        {
            CheckAccess(f);
            if (f.IsStatic) return HotField(f, c, null, node) ?? node;
            var recv = (ExpressionSyntax)Visit(node.Expression);
            return HotField(f, c, ParenthesizedExpression(recv.WithoutTrivia()), node) ?? node;
        }
        var visited = base.VisitMemberAccessExpression(node);
        return visited is MemberAccessExpressionSyntax v && HiddenInDll(node, sym) is INamedTypeSymbol ct
            ? v.WithExpression(sym.IsStatic ? TypeExpr(ct) : ParenthesizedExpression(CastExpression(ParseTypeName(ct.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)), ParenthesizedExpression(v.Expression.WithoutTrivia()))))
            : visited;
    }

    INamedTypeSymbol HiddenInDll(MemberAccessExpressionSyntax node, ISymbol s)
    {
        if (Dll == null || node.Expression is ThisExpressionSyntax or BaseExpressionSyntax) return null;
        if (s is not (IMethodSymbol { MethodKind: MethodKind.Ordinary, ReducedFrom: null } or IPropertySymbol { IsIndexer: false } or IFieldSymbol or IEventSymbol)) return null;
        if (s.ContainingType is not { TypeKind: TypeKind.Class } ct) return null;
        if (Model.GetTypeInfo(node.Expression).Type is not INamedTypeSymbol { TypeKind: TypeKind.Class } rt) return null;
        if (SymbolEqualityComparer.Default.Equals(rt.OriginalDefinition, ct.OriginalDefinition)) return null;
        var target = MetaName(ct.OriginalDefinition);
        for (var t = Dll.GetTypeByMetadataName(MetaName(rt.OriginalDefinition)); t != null; t = t.BaseType)
        {
            if (MetaName(t.OriginalDefinition) == target) return null;
            if (t.GetMembers(s.Name).Length > 0) return ct;
        }
        return null;
    }

    static bool SharesHierarchyOrInterface(ITypeSymbol t, string targetMeta)
    {
        if (t == null || string.IsNullOrEmpty(targetMeta)) return false;
        if (t is ITypeParameterSymbol tp)
            return tp.ConstraintTypes.Any(ct => SharesHierarchyOrInterface(ct, targetMeta));
        if (t is not INamedTypeSymbol nt) return Holder.TypeMetaName(t) == targetMeta;
        for (var cur = nt; cur != null; cur = cur.BaseType)
            if (Holder.TypeMetaName(cur) == targetMeta) return true;
        foreach (var iface in nt.AllInterfaces)
            if (Holder.TypeMetaName(iface) == targetMeta) return true;
        return false;
    }

    ITypeSymbol ResolveMetaTypeInComp(string meta)
    {
        if (string.IsNullOrEmpty(meta)) return null;
        if (meta.EndsWith("[]", StringComparison.Ordinal))
            return ResolveMetaTypeInComp(meta[..^2]) is { } el ? Model.Compilation.CreateArrayTypeSymbol(el) : null;
        if (Model.Compilation.GetTypeByMetadataName(meta) is { } direct) return direct;
        foreach (var mr in Model.Compilation.References)
            if (Model.Compilation.GetAssemblyOrModuleSymbol(mr) is IAssemblySymbol asmSym && asmSym.GetTypeByMetadataName(meta) is { } found)
                return found;
        return null;
    }

    bool TypesShareLineage(ITypeSymbol callType, string famMeta)
    {
        if (callType == null || string.IsNullOrEmpty(famMeta)) return false;
        if (SharesHierarchyOrInterface(callType, famMeta)) return true;
        if (ResolveMetaTypeInComp(famMeta) is INamedTypeSymbol famType && Holder.TypeMetaName(callType) is string callMeta)
            return SharesHierarchyOrInterface(famType, callMeta);
        return false;
    }

    bool ReceiverConvertsToExt(ITypeSymbol recvType, string extMeta, bool extOpenTypeParam)
    {
        if (recvType == null) return false;
        if (extOpenTypeParam && string.IsNullOrEmpty(extMeta)) return true;
        if (string.IsNullOrEmpty(extMeta)) return false;
        if (ResolveMetaTypeInComp(extMeta) is not ITypeSymbol extSym)
            return SharesHierarchyOrInterface(recvType, extMeta);
        if (extSym is INamedTypeSymbol { IsGenericType: true } gExt && gExt.IsUnboundGenericType == false)
        {
            if (SharesHierarchyOrInterface(recvType, extMeta)) return true;
            if (recvType.TypeKind == TypeKind.Array && extMeta.StartsWith("System.Collections", StringComparison.Ordinal)) return true;
            if (extMeta == "System.Nullable`1" && recvType.IsValueType) return true;
            if (extMeta is "System.Span`1" or "System.ReadOnlySpan`1"
                && (recvType.TypeKind == TypeKind.Array || recvType.SpecialType == SpecialType.System_String))
                return true;
            return false;
        }
        return Model.Compilation.ClassifyConversion(recvType, extSym).IsImplicit;
    }

    bool IsParamRenamedFamilyMatch(InvocationExpressionSyntax node, IMethodSymbol m)
    {
        var orig = (m.ReducedFrom ?? m).OriginalDefinition;
        if (ParamRenamedName(m) != null) return true;
        if (ParamRenamedDocIds != null && Holder.DocId(orig) is string docId && ParamRenamedDocIds.Contains(docId)) return true;
        if (ParamRenamedFastNames == null || !ParamRenamedFastNames.Contains(orig.Name) || ParamRenamedFamilies == null) return false;
        ITypeSymbol callRecvType = null;
        if (m.ReducedFrom != null)
            callRecvType = node.Expression is MemberAccessExpressionSyntax ema ? Model.GetTypeInfo(ema.Expression).Type : Self;
        else if (!orig.IsStatic)
            callRecvType = node.Expression is MemberAccessExpressionSyntax ima ? Model.GetTypeInfo(ima.Expression).Type : Self;
        else if (orig.IsExtensionMethod && orig.Parameters.Length > 0)
            callRecvType = node.ArgumentList.Arguments.Count > 0 ? Model.GetTypeInfo(node.ArgumentList.Arguments[0].Expression).Type : orig.Parameters[0].Type;

        foreach (var fam in ParamRenamedFamilies)
        {
            if (fam.Name != orig.Name) continue;
            if (TypesShareLineage(orig.ContainingType, fam.OwnerMeta)) return true;
            if (callRecvType != null && TypesShareLineage(callRecvType, fam.OwnerMeta)) return true;
            if ((fam.ExtRecvMeta != null || fam.ExtOpenTypeParam) && callRecvType != null
                && ReceiverConvertsToExt(callRecvType, fam.ExtRecvMeta, fam.ExtOpenTypeParam))
                return true;
        }
        return false;
    }

    bool NeedsPositionalNamedArgs(InvocationExpressionSyntax node, IMethodSymbol m) =>
        m != null && node.ArgumentList.Arguments.Any(a => a.NameColon != null) && IsParamRenamedFamilyMatch(node, m);

    SyntaxNode RewriteNamedArgsToPositional(InvocationExpressionSyntax node, IMethodSymbol tm, ExpressionSyntax customTargetExpr = null)
    {
        if (Model.GetOperation(node) is not Microsoft.CodeAnalysis.Operations.IInvocationOperation io)
        {
            Fail($"could not inspect named arguments in call to {tm.Name}");
            return node;
        }
        var fullMethod = io.TargetMethod;
        bool reducedExt = tm.ReducedFrom != null;
        int paramOffset = reducedExt ? 1 : 0;
        int slotCount = fullMethod.Parameters.Length - paramOffset;
        if (slotCount < 0) { Fail($"could not map parameters of {tm.Name}"); return node; }

        ITypeSymbol actualRecvType = null;
        if (!reducedExt && !fullMethod.IsStatic && customTargetExpr == null)
        {
            if (node.Expression is MemberAccessExpressionSyntax rma && rma.Expression is not (ThisExpressionSyntax or BaseExpressionSyntax))
                actualRecvType = Model.GetTypeInfo(rma.Expression).Type;
            else
                actualRecvType = Self;
        }
        bool mayBeValueRecv = !reducedExt && !fullMethod.IsStatic && customTargetExpr == null
                              && (actualRecvType == null || actualRecvType.IsValueType || !actualRecvType.IsReferenceType);

        var explicitBySlot = new Dictionary<int, (int lexIdx, ArgumentSyntax synArg, Microsoft.CodeAnalysis.Operations.IArgumentOperation argOp)>();
        bool isIncreasing = true;
        int lastSlot = -1;
        for (int i = 0; i < node.ArgumentList.Arguments.Count; i++)
        {
            var synArg = node.ArgumentList.Arguments[i];
            var argOp = io.Arguments.FirstOrDefault(a => a.Syntax == synArg)
                        ?? (synArg.NameColon != null
                            ? io.Arguments.FirstOrDefault(a => a.Parameter?.Name == synArg.NameColon.Name.Identifier.ValueText)
                            : io.Arguments.FirstOrDefault(a => a.ArgumentKind == Microsoft.CodeAnalysis.Operations.ArgumentKind.ParamArray
                                                               && a.Value?.Syntax != null
                                                               && a.Value.Syntax.Span.Contains(synArg.Span)));
            if (argOp?.Parameter == null)
            {
                Fail($"could not map named argument in call to {tm.Name}");
                return node;
            }
            int slot = argOp.Parameter.Ordinal - paramOffset;
            if (slot < 0 || slot >= slotCount || explicitBySlot.ContainsKey(slot))
            {
                Fail($"calls {tm.Name} with unsupported named / params arguments after parameter rename");
                return node;
            }
            if (slot <= lastSlot) isIncreasing = false;
            lastSlot = slot;
            explicitBySlot[slot] = (i, synArg, argOp);
        }

        bool inOrderOrConst = isIncreasing || node.ArgumentList.Arguments.All(a => Model.GetConstantValue(a.Expression).HasValue);
        if (!inOrderOrConst)
        {
            if (node.Expression is MemberBindingExpressionSyntax
                || mayBeValueRecv
                || isStruct && reducedExt && (node.Expression is not MemberAccessExpressionSyntax maStruct || maStruct.Expression is ThisExpressionSyntax)
                || fullMethod.Parameters.Any(p => p.RefKind != RefKind.None || p.Type.IsRefLikeType || p.Type.TypeKind == TypeKind.Pointer)
                || !fullMethod.ReturnsVoid && (fullMethod.ReturnType.IsRefLikeType || fullMethod.ReturnType.TypeKind == TypeKind.Pointer)
                || node.ArgumentList.DescendantNodes().Any(x => x is AwaitExpressionSyntax or DeclarationExpressionSyntax))
            {
                Fail($"calls {tm.Name} with reordered side-effecting / ref named arguments or a struct receiver after parameter rename");
                return node;
            }
        }

        var slotExprs = new string[slotCount];
        for (int s = 0; s < slotCount; s++)
        {
            var param = fullMethod.Parameters[s + paramOffset];
            string pT = param.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
            if (explicitBySlot.TryGetValue(s, out var ex))
            {
                if (inOrderOrConst)
                {
                    string mod = ex.synArg.RefKindKeyword.IsKind(SyntaxKind.None) ? "" : ex.synArg.RefKindKeyword.Text + " ";
                    var visitedArg = (ExpressionSyntax)Visit(ex.synArg.Expression);
                    if (mod == "" && param.RefKind == RefKind.None)
                    {
                        var elemType = ex.argOp.ArgumentKind == Microsoft.CodeAnalysis.Operations.ArgumentKind.ParamArray && param.Type is IArrayTypeSymbol pas
                            ? pas.ElementType
                            : param.Type;
                        slotExprs[s] = CastTarget(elemType, visitedArg);
                    }
                    else slotExprs[s] = mod + visitedArg.WithoutTrivia().ToFullString();
                }
                else
                {
                    if (ex.argOp.ArgumentKind == Microsoft.CodeAnalysis.Operations.ArgumentKind.ParamArray && param.Type is IArrayTypeSymbol pas2)
                        slotExprs[s] = $"new {pas2.ElementType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)}[] {{ __na{ex.lexIdx} }}";
                    else
                        slotExprs[s] = $"__na{ex.lexIdx}";
                }
            }
            else if (param.IsParams && param.Type is IArrayTypeSymbol paType)
            {
                slotExprs[s] = $"global::System.Array.Empty<{paType.ElementType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)}>()";
            }
            else
            {
                string callerVal = null;
                foreach (var attr in param.GetAttributes())
                    switch (attr.AttributeClass?.ToDisplayString())
                    {
                        case "System.Runtime.CompilerServices.CallerMemberNameAttribute":
                            callerVal = $"({pT})({SymbolDisplay.FormatLiteral(CallerMember ?? "", true)})";
                            break;
                        case "System.Runtime.CompilerServices.CallerFilePathAttribute":
                            callerVal = $"({pT})({SymbolDisplay.FormatLiteral(CallerFile ?? "", true)})";
                            break;
                        case "System.Runtime.CompilerServices.CallerLineNumberAttribute":
                            callerVal = $"({pT})({Holder.Line(node.ArgumentList.OpenParenToken)})";
                            break;
                    }
                string defVal = callerVal ?? Holder.DefaultArg(param);
                if (defVal == null)
                {
                    Fail($"calls {tm.Name} omitting optional parameter {param.Name} whose default value cannot be written as C#");
                    return node;
                }
                slotExprs[s] = defVal;
            }
        }

        string targs = fullMethod.IsGenericMethod
            ? "<" + string.Join(", ", fullMethod.TypeArguments.Select(x => x.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat))) + ">"
            : "";
        string ownerFq = fullMethod.ContainingType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);

        if (inOrderOrConst)
        {
            if (reducedExt && customTargetExpr == null && node.Expression is not MemberBindingExpressionSyntax)
            {
                var p0 = fullMethod.Parameters[0];
                string p0Fq = p0.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
                string extRecv;
                if (node.Expression is MemberAccessExpressionSyntax ema && ema.Expression is not ThisExpressionSyntax)
                    extRecv = ((ExpressionSyntax)Visit(ema.Expression)).WithoutTrivia().ToFullString();
                else
                {
                    if (!instance) { Fail($"calls extension method {tm.Name} on 'this' in a static method"); return node; }
                    extRecv = "@this";
                }
                string firstExtArg = p0.RefKind switch
                {
                    RefKind.Ref => $"ref {extRecv}",
                    RefKind.In => $"in {extRecv}",
                    _ => $"({p0Fq})({extRecv})",
                };
                var allExtArgs = ArgumentList(SeparatedList(slotExprs.Prepend(firstExtArg).Select(ParseArg)));
                return InvocationExpression(ParseExpression($"{ownerFq}.{Escape(fullMethod.Name)}{targs}"), allExtArgs).WithTriviaFrom(node);
            }
            var posArgs = ArgumentList(SeparatedList(slotExprs.Select(ParseArg)));
            if (!reducedExt && !fullMethod.IsStatic && !mayBeValueRecv && customTargetExpr == null && node.Expression is not MemberBindingExpressionSyntax)
            {
                string instRecv;
                if (node.Expression is MemberAccessExpressionSyntax ima && ima.Expression is not ThisExpressionSyntax)
                    instRecv = ((ExpressionSyntax)Visit(ima.Expression)).WithoutTrivia().ToFullString();
                else
                {
                    if (!instance) { Fail($"calls instance method {tm.Name} in a static method"); return node; }
                    instRecv = "@this";
                }
                return InvocationExpression(ParseExpression($"(({ownerFq})({instRecv})).{Escape(fullMethod.Name)}{targs}"), posArgs).WithTriviaFrom(node);
            }
            var targetExpr = WithTypeArgs(customTargetExpr ?? (ExpressionSyntax)Visit(node.Expression), fullMethod.Name, targs);
            return InvocationExpression(targetExpr, posArgs).WithTriviaFrom(node);
        }

        var delTypeArgs = new List<string>();
        var lamParams = new List<string>();
        var passVals = new List<string>();
        bool hasSideEffectRecv = customTargetExpr == null && node.Expression is MemberAccessExpressionSyntax maRecv
                                 && maRecv.Expression is not ThisExpressionSyntax && (reducedExt || !fullMethod.IsStatic);
        string innerCallTarget;
        string extraFirstArg = null;
        if (hasSideEffectRecv)
        {
            var ma = (MemberAccessExpressionSyntax)node.Expression;
            var recvType = reducedExt ? fullMethod.Parameters[0].Type : fullMethod.ContainingType;
            delTypeArgs.Add(recvType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat));
            lamParams.Add("__nr");
            passVals.Add($"({recvType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)})({((ExpressionSyntax)Visit(ma.Expression)).WithoutTrivia().ToFullString()})");
            if (reducedExt)
            {
                innerCallTarget = $"{ownerFq}.{Escape(fullMethod.Name)}{targs}";
                extraFirstArg = "__nr";
            }
            else innerCallTarget = $"__nr.{Escape(fullMethod.Name)}{targs}";
        }
        else if (reducedExt && customTargetExpr == null)
        {
            if (!instance) { Fail($"calls extension method {tm.Name} on 'this' in a static method"); return node; }
            string p0Fq = fullMethod.Parameters[0].Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
            innerCallTarget = $"{ownerFq}.{Escape(fullMethod.Name)}{targs}";
            extraFirstArg = $"({p0Fq})(@this)";
        }
        else if (!reducedExt && !fullMethod.IsStatic && !fullMethod.ContainingType.IsValueType && customTargetExpr == null)
        {
            if (!instance) { Fail($"calls instance method {tm.Name} in a static method"); return node; }
            innerCallTarget = $"(({ownerFq})@this).{Escape(fullMethod.Name)}{targs}";
        }
        else
        {
            innerCallTarget = WithTypeArgs(customTargetExpr ?? (ExpressionSyntax)Visit(node.Expression), fullMethod.Name, targs).WithoutTrivia().ToFullString();
        }

        for (int i = 0; i < node.ArgumentList.Arguments.Count; i++)
        {
            var synA = node.ArgumentList.Arguments[i];
            var opA = explicitBySlot.Values.First(x => x.lexIdx == i).argOp;
            ITypeSymbol pType = opA.ArgumentKind == Microsoft.CodeAnalysis.Operations.ArgumentKind.ParamArray && opA.Parameter.Type is IArrayTypeSymbol pat
                ? pat.ElementType
                : opA.Parameter.Type;
            string pTFq = pType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
            delTypeArgs.Add(pTFq);
            lamParams.Add($"__na{i}");
            passVals.Add(CastTarget(pType, (ExpressionSyntax)Visit(synA.Expression)));
        }
        if (delTypeArgs.Count > 16)
        {
            Fail($"calls {tm.Name} with more than 16 reordered named arguments after parameter rename");
            return node;
        }
        string innerArgs = extraFirstArg != null ? string.Join(", ", slotExprs.Prepend(extraFirstArg)) : string.Join(", ", slotExprs);
        string delType = fullMethod.ReturnsVoid
            ? $"global::System.Action<{string.Join(", ", delTypeArgs)}>"
            : $"global::System.Func<{string.Join(", ", delTypeArgs.Append(fullMethod.ReturnType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)))}>";
        return ParseExpression($"(({delType})(({string.Join(", ", lamParams)}) => {innerCallTarget}({innerArgs})))({string.Join(", ", passVals)})").WithTriviaFrom(node);
    }

    static ExpressionSyntax WithTypeArgs(ExpressionSyntax expr, string methodName, string targs)
    {
        if (string.IsNullOrEmpty(targs) || expr == null) return expr;
        var gName = (SimpleNameSyntax)ParseName(Escape(methodName) + targs);
        return expr switch
        {
            MemberAccessExpressionSyntax ma => ma.WithName(gName),
            MemberBindingExpressionSyntax mb => mb.WithName(gName),
            SimpleNameSyntax => gName,
            _ => expr,
        };
    }

    public override SyntaxNode VisitInvocationExpression(InvocationExpressionSyntax node)
    {
        if (node.Expression is IdentifierNameSyntax { Identifier.ValueText: "nameof" } && node.ArgumentList.Arguments.Count == 1
            && Model.GetSymbolInfo(node).Symbol == null && Model.GetConstantValue(node) is { HasValue: true, Value: string nameVal })
        {
            var argSym = Sym(node.ArgumentList.Arguments[0].Expression);
            if (argSym != null) CheckAccess(argSym);
            return LiteralExpression(SyntaxKind.StringLiteralExpression, Literal(nameVal)).WithTriviaFrom(node);
        }
        if (node.Expression is MemberAccessExpressionSyntax { Expression: BaseExpressionSyntax } baseCall)
            return RewriteBaseCall(node, baseCall);
        var target = Sym(node.Expression);
        if (target is IMethodSymbol rm && RedirectName(rm) is string rfull) return RedirectCall(node, rm, rfull);
        CheckCallByName(node, target);
        var h = AddedName(target);
        if (h == null && target is IMethodSymbol prm && NeedsPositionalNamedArgs(node, prm))
            return RewriteNamedArgsToPositional(node, prm);
        if (h != null)
        {
            var tm = (IMethodSymbol)target;
            CheckUnchainedUse(tm, node);
            bool ext = tm.ReducedFrom != null;
            ExpressionSyntax recv = null;
            ExpressionSyntax rawRecvExpr = null;
            switch (node.Expression)
            {
                case SimpleNameSyntax when !ext:
                case MemberAccessExpressionSyntax { Expression: ThisExpressionSyntax }:
                    break;
                case MemberAccessExpressionSyntax when tm.IsStatic && !ext:
                    break;
                case MemberAccessExpressionSyntax ma when ext || tm.ContainingType is { TypeKind: TypeKind.Class }:
                    rawRecvExpr = ma.Expression;
                    recv = (ExpressionSyntax)Visit(ma.Expression);
                    if (!ext) recv = ParseExpression("(" + recv.WithoutTrivia().ToFullString() + ") ?? throw new global::System.NullReferenceException()");
                    break;
                case MemberAccessExpressionSyntax ma when !ext && tm.ContainingType is { TypeKind: TypeKind.Struct } && IsWritableStructLvalue(ma.Expression):
                    rawRecvExpr = ma.Expression;
                    recv = ((ExpressionSyntax)Visit(ma.Expression)).WithoutTrivia();
                    break;
                default:
                    Fail("calls new method " + target.Name + " in this form (?., on a non-variable struct expression, through a delegate)");
                    return base.VisitInvocationExpression(node);
            }
            var args = (ArgumentListSyntax)Visit(node.ArgumentList);
            var extParams = (tm.ReducedFrom ?? tm).Parameters;
            var callParams = ext ? extParams.Skip(1).ToList() : tm.Parameters.ToList();
            if (callParams.Any(p => Holder.HiddenType(p.Type)))
            {
                if (node.ArgumentList.Arguments.Any(a => a.NameColon != null) || args.Arguments.Count < callParams.Count(p => !p.IsParams))
                {
                    Fail($"calls {tm.Name} with named / omitted default arguments and an internal / private parameter type");
                    return node;
                }
                var mappedArgs = args.Arguments.ToList();
                for (int i = 0; i < mappedArgs.Count && i < callParams.Count; i++)
                {
                    if (!callParams[i].IsParams && Holder.HiddenType(callParams[i].Type))
                        mappedArgs[i] = Argument(ParseExpression(CastTarget(callParams[i].Type, mappedArgs[i].Expression))).WithTriviaFrom(mappedArgs[i]);
                }
                args = ArgumentList(SeparatedList(mappedArgs));
            }
            if (ext || !target.IsStatic)
            {
                var self0 = recv ?? IdentifierName("@this");
                if (ext && extParams.Length > 0 && Holder.HiddenEnum(extParams[0].Type) is { } rhu)
                    self0 = ParseExpression($"({rhu.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)})({self0.WithoutTrivia().ToFullString()})");
                ArgumentSyntax first;
                if (ext && extParams.Length > 0 && extParams[0].RefKind != RefKind.None)
                {
                    if (extParams[0].RefKind == RefKind.Ref)
                    {
                        if (rawRecvExpr != null && !IsWritableStructLvalue(rawRecvExpr))
                        {
                            Fail($"calls extension method {tm.Name}(this ref ...) on non-lvalue");
                            return node;
                        }
                        if (rawRecvExpr == null && (!instance || !isStruct))
                        {
                            Fail($"calls extension method {tm.Name}(this ref ...) from invalid 'this'");
                            return node;
                        }
                        first = Argument(null, Token(SyntaxKind.RefKeyword).WithTrailingTrivia(Space), self0.WithoutTrivia());
                    }
                    else if (extParams[0].RefKind == RefKind.In)
                        first = Argument(null, Token(SyntaxKind.InKeyword).WithTrailingTrivia(Space), self0.WithoutTrivia());
                    else
                        first = Argument(self0);
                }
                else
                {
                    first = !ext && tm.ContainingType.IsValueType ? Argument(null, Token(SyntaxKind.RefKeyword).WithTrailingTrivia(Space), self0) : Argument(self0);
                }
                if (!ext && recv == null && !instance) { Fail("calls new instance method " + target.Name + " from a static method"); return node; }
                args = args.WithArguments(args.Arguments.Insert(0, first));
            }
            ExpressionSyntax invExpr = InvocationExpression(ParseExpression(h), CallerArgs(node, args));
            if (!tm.ReturnsVoid && Holder.HiddenType(tm.ReturnType) && node.Parent is not ExpressionStatementSyntax)
                invExpr = ParenthesizedExpression(CastExpression(ParseTypeName(tm.ReturnType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)), invExpr));
            return invExpr.WithTriviaFrom(node);
        }
        return WithCallerArgs(node, base.VisitInvocationExpression(node));
    }

    public override SyntaxNode VisitIdentifierName(IdentifierNameSyntax node) => RewriteName(node, (SimpleNameSyntax)base.VisitIdentifierName(node));

    public override SyntaxNode VisitGenericName(GenericNameSyntax node) => RewriteName(node, (SimpleNameSyntax)base.VisitGenericName(node));

    SyntaxNode RewriteName(SimpleNameSyntax node, SimpleNameSyntax visited)
    {
        if (node is IdentifierNameSyntax { IsVar: true }) return visited;
        var sym = Sym(node);
        if (sym == null) return visited;
        if (Captured != null && Captured.TryGetValue(sym, out var cap) && Standalone(node))
            return ParseExpression(cap).WithTriviaFrom(visited);
        if (Standalone(node) && ChangedConst(sym, visited) is ExpressionSyntax cv) return cv;
        if (sym is IMethodSymbol rd && RedirectName(rd) != null && !(node.Parent is InvocationExpressionSyntax || node.Parent is MemberAccessExpressionSyntax { Parent: InvocationExpressionSyntax }))
        {
            Fail($"uses generic method {rd.Name} as a delegate");
            return visited;
        }
        CheckAccess(sym);
        if (sym is IPropertySymbol sp && sp.GetMethod != null && Standalone(node)
            && !(node.Parent is AssignmentExpressionSyntax sa && sa.Left == node && sa.IsKind(SyntaxKind.SimpleAssignmentExpression)))
            CheckAccess(sp.GetMethod);
        if (AddedField(sym) is Change fc)
        {
            if (!Standalone(node)) { Fail("uses new field " + sym.Name + " in this form (object initializer, ?., nameof)"); return visited; }
            if (sym.IsStatic || sym is IFieldSymbol { IsConst: true }) return HotField(sym, fc, null, visited) ?? visited;
            if (!instance) { Fail("uses new field " + sym.Name + " in a static method"); return visited; }
            return HotField(sym, fc, IdentifierName("@this"), visited) ?? visited;
        }
        if (!Standalone(node)) return visited;
        if (sym is IPropertySymbol && AddedPropertyRead(node, null, node) is SyntaxNode prop) return prop;
        if (sym is IMethodSymbol { MethodKind: not MethodKind.LocalFunction } am && AddedName(am) is string added)
        {
            if (node.Parent is ArgumentSyntax { Parent.Parent: ObjectCreationExpressionSyntax oc } && Model.GetTypeInfo(oc).Type is { TypeKind: TypeKind.Delegate })
                return visited;
            return AddedMethodGroup(node, null, am, added) ?? visited;
        }
        switch (sym.Kind)
        {
            case SymbolKind.NamedType:
                var nt = (INamedTypeSymbol)sym;
                return nt.ContainingType != null ? Qualified(nt.ContainingType, visited) : visited;
            case SymbolKind.Field:
            case SymbolKind.Property:
            case SymbolKind.Method:
            case SymbolKind.Event:
            {
                if (sym is IMethodSymbol { MethodKind: MethodKind.LocalFunction }) return visited;
                var ct = sym.ContainingType;
                if (ct == null || !InSelfChain(ct)) return visited;
                if (sym is IEventSymbol fe && FieldLikeEvent(fe) && !IsAddRemoveTarget(node) && !(node.Parent is AssignmentExpressionSyntax fa && fa.Left == node))
                    return EventRead(fe, null, visited) ?? visited;
                if (sym.IsStatic || sym is IFieldSymbol { IsConst: true })
                    return MemberAccessExpression(SyntaxKind.SimpleMemberAccessExpression, TypeExpr(ct), visited.WithoutTrivia()).WithTriviaFrom(visited);
                if (!instance)
                {
                    Fail("uses instance member " + sym.Name + " in a static method");
                    return visited;
                }
                if (sym is IEventSymbol && !IsAddRemoveTarget(node))
                {
                    Fail("reads / invokes event " + sym.Name + " of its own class (only += / -= are supported)");
                    return visited;
                }
                return MemberAccessExpression(SyntaxKind.SimpleMemberAccessExpression, IdentifierName("@this"), visited.WithoutTrivia()).WithTriviaFrom(visited);
            }
        }
        return visited;
    }

    ITypeSymbol ReceiverTypeOf(SyntaxNode site, SyntaxNode initTarget)
    {
        if (site is MemberAccessExpressionSyntax ma)
        {
            if (ma.Expression is ThisExpressionSyntax or BaseExpressionSyntax) return null;
            if (Sym(ma.Expression) is ITypeSymbol or INamespaceSymbol) return null;
            return Model.GetTypeInfo(ma.Expression).Type;
        }
        if (site is ElementAccessExpressionSyntax ea)
            return Model.GetTypeInfo(ea.Expression).Type;
        if (site is MemberBindingExpressionSyntax or ElementBindingExpressionSyntax)
        {
            // Hỗ trợ x?.ProtectedMember (CS1540): tìm biểu thức receiver của ConditionalAccessExpressionSyntax bao quanh
            var ca = site.Ancestors().OfType<ConditionalAccessExpressionSyntax>().FirstOrDefault(c => c.WhenNotNull.Span.Contains(site.Span));
            if (ca != null)
            {
                var rt = Model.GetTypeInfo(ca.Expression).Type;
                if (rt is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nrt && nrt.TypeArguments.Length == 1)
                    return nrt.TypeArguments[0];
                return rt;
            }
        }
        if (initTarget != null)
            return Model.GetTypeInfo(initTarget).Type;
        return null;
    }

    bool TypeDerivesFrom(ITypeSymbol derived, INamedTypeSymbol target)
    {
        if (derived == null) return false;
        if (derived is ITypeParameterSymbol tp)
            return tp.ConstraintTypes.Any(c => TypeDerivesFrom(c, target));
        if (derived is not INamedTypeSymbol nt) return false;
        for (var t = nt; t != null; t = t.BaseType)
            if (SymbolEqualityComparer.Default.Equals(t.OriginalDefinition, target.OriginalDefinition)) return true;
        return false;
    }

    bool CanAccessProtected(INamedTypeSymbol ct, ITypeSymbol recvType, bool isStatic)
    {
        if (Encloses(ct)) return true;
        for (var encl = Self; encl != null; encl = encl.ContainingType)
        {
            if (!TypeDerivesFrom(encl, ct)) continue;
            if (isStatic || recvType == null) return true;
            if (TypeDerivesFrom(recvType, encl)) return true;
        }
        return false;
    }

    void CheckAccess(ISymbol sym, ITypeSymbol recvType = null)
    {
        if (sym is not (IFieldSymbol or IPropertySymbol or IMethodSymbol or IEventSymbol or INamedTypeSymbol)) return;
        if (sym is IMethodSymbol { MethodKind: MethodKind.LocalFunction or MethodKind.AnonymousFunction }) return;
        if (InaccessibleInternal(sym)) { Fail($"uses {sym.Name} (internal to assembly {sym.ContainingAssembly?.Name})"); return; }
        bool first = true;
        for (var cur = sym; cur != null; cur = cur.ContainingType, first = false)
        {
            var ct = cur.ContainingType;
            if (ct == null) break;
            bool curStatic = !first || cur.IsStatic;
            var curRecv = first ? recvType : null;
            switch (cur.DeclaredAccessibility)
            {
                case Accessibility.Private:
                    if (!Encloses(ct)) { Fail($"uses {cur.Name} (private to {ct.Name})"); return; }
                    break;
                case Accessibility.Protected:
                case Accessibility.ProtectedAndInternal:
                    if (first && cur is IMethodSymbol { MethodKind: MethodKind.Constructor })
                    {
                        if (!Encloses(ct)) { Fail($"uses protected constructor of {ct.Name}"); return; }
                    }
                    else if (!CanAccessProtected(ct, curRecv, curStatic))
                    {
                        Fail($"uses {cur.Name} (protected member of {ct.Name})");
                        return;
                    }
                    break;
                case Accessibility.ProtectedOrInternal:
                {
                    var asm = cur.ContainingAssembly;
                    var own = OwnAssembly();
                    bool internalOk = SameAssembly(asm) || (own != null && asm != null && asm.GivesAccessTo(own));
                    if (!internalOk)
                    {
                        if (first && cur is IMethodSymbol { MethodKind: MethodKind.Constructor })
                        {
                            if (!Encloses(ct)) { Fail($"uses protected constructor of {ct.Name}"); return; }
                        }
                        else if (!CanAccessProtected(ct, curRecv, curStatic))
                        {
                            Fail($"uses {cur.Name} (protected internal member of {ct.Name})");
                            return;
                        }
                    }
                    break;
                }
            }
        }
    }

    IAssemblySymbol ownAsm;
    bool ownResolved;
    IAssemblySymbol OwnAssembly()
    {
        if (ownResolved) return ownAsm;
        ownResolved = true;
        var comp = Model?.Compilation;
        var selfAsm = Self?.ContainingAssembly;
        if (comp != null && comp.AssemblyName is string an && an.StartsWith(SelfPrefix, StringComparison.Ordinal))
            ownAsm = comp.SourceModule.ReferencedAssemblySymbols.FirstOrDefault(x => SelfPrefix + x.Name.Replace('.', '_') == an);
        if (ownAsm == null && selfAsm != null && !SymbolEqualityComparer.Default.Equals(selfAsm, comp?.Assembly)) ownAsm = selfAsm;
        return ownAsm;
    }
    const string SelfPrefix = "LabCodeHotPatchSelf_";

    bool SameAssembly(IAssemblySymbol a)
    {
        if (a == null) return true;
        var comp = Model?.Compilation;
        if (comp != null && SymbolEqualityComparer.Default.Equals(a, comp.Assembly)) return true;
        if (Self != null && SymbolEqualityComparer.Default.Equals(a, Self.ContainingAssembly)) return true;
        var own = OwnAssembly();
        if (own != null && (SymbolEqualityComparer.Default.Equals(a, own) || string.Equals(a.Name, own.Name, StringComparison.Ordinal))) return true;
        if (a.Name.StartsWith("LabCodeNew_", StringComparison.Ordinal))
            return own == null || a.Name.StartsWith($"LabCodeNew_{Paths.Tag}{own.Name.Replace('.', '_')}_", StringComparison.Ordinal);
        return false;
    }

    bool InaccessibleInternal(ISymbol sym)
    {
        for (var s = sym; s != null; s = s.ContainingType)
        {
            var acc = s.DeclaredAccessibility;
            if (acc is not (Accessibility.Internal or Accessibility.ProtectedAndInternal or Accessibility.ProtectedOrInternal)) continue;
            var asm = s.ContainingAssembly;
            if (SameAssembly(asm)) continue;
            var own = OwnAssembly();
            if (own != null && asm.GivesAccessTo(own)) continue;
            if (acc == Accessibility.ProtectedOrInternal && s.ContainingType is { } pct && InSelfChain(pct)) continue;
            return true;
        }
        return false;
    }

    bool Encloses(INamedTypeSymbol ct)
    {
        for (var t = Self; t != null; t = t.ContainingType)
            if (SymbolEqualityComparer.Default.Equals(t.OriginalDefinition, ct.OriginalDefinition)) return true;
        return false;
    }

    SyntaxNode AddedMethodGroup(ExpressionSyntax node, ExpressionSyntax recvSyntax, IMethodSymbol m, string holderName)
    {
        if (node.Ancestors().OfType<InvocationExpressionSyntax>().Any(i => i.Expression is IdentifierNameSyntax { Identifier.ValueText: "nameof" }))
            return LiteralExpression(SyntaxKind.StringLiteralExpression, Literal(m.Name)).WithTriviaFrom(node);
        var ti = Model.GetTypeInfo(node);
        var d = (ti.ConvertedType ?? ti.Type) as INamedTypeSymbol;
        if (d is not { TypeKind: TypeKind.Delegate })
        {
            Fail("uses new / changed method " + m.Name + " other than by calling it");
            return null;
        }
        return BuildMethodGroupDelegate(node, d, recvSyntax, m, holderName);
    }

    SyntaxNode BuildMethodGroupDelegate(ExpressionSyntax site, INamedTypeSymbol d, ExpressionSyntax recvSyntax, IMethodSymbol m, string holderName)
    {
        CheckUnchainedUse(m, site, asDelegate: true);
        SyntaxNode cur = site;
        while (cur.Parent is ParenthesizedExpressionSyntax or CastExpressionSyntax) cur = cur.Parent;
        if (cur.Parent is AssignmentExpressionSyntax sub && sub.IsKind(SyntaxKind.SubtractAssignmentExpression) && sub.Right == cur
            || cur.Parent is BinaryExpressionSyntax bin && (bin.IsKind(SyntaxKind.EqualsExpression) || bin.IsKind(SyntaxKind.NotEqualsExpression))
            || cur.Parent is ArgumentSyntax { Parent.Parent: InvocationExpressionSyntax remInv }
               && Sym(remInv) is IMethodSymbol rm && (rm.Name == "RemoveListener" || rm.Name == "Remove" && rm.ContainingType?.ToDisplayString() == "System.Delegate"))
        {
            Fail($"unsubscribing or comparing delegate for changed / new method {m.Name} (-= / RemoveListener) needs a full compile so delegate identity matches");
            return null;
        }
        var invoke = d.DelegateInvokeMethod;
        if (invoke == null) { Fail($"could not inspect delegate type {d.Name} for {m.Name}"); return null; }
        static string PMod(IParameterSymbol p) => p.RefKind switch { RefKind.Ref => "ref ", RefKind.Out => "out ", RefKind.In => "in ", _ => "" };
        bool ext = m.ReducedFrom != null;
        var mParams = ext ? (m.ReducedFrom ?? m).Parameters.Skip(1).ToList() : m.Parameters.ToList();
        var declPs = invoke.Parameters.Select((p, i) => $"{PMod(p)}{p.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)} __a{i}").ToList();
        var passArgs = invoke.Parameters.Select((p, i) =>
            i < mParams.Count && !mParams[i].IsParams && Holder.HiddenType(mParams[i].Type) && p.RefKind == RefKind.None
                ? CastTarget(mParams[i].Type, IdentifierName($"__a{i}"))
                : $"{PMod(p)}__a{i}").ToList();
        string WrapDelCall(string cExpr) => !invoke.ReturnsVoid && !m.ReturnsVoid && Holder.HiddenType(m.ReturnType)
            ? $"({invoke.ReturnType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)})({cExpr})"
            : cExpr;
        string delT = d.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        if (!ext && m.IsStatic)
        {
            var stText = $"(({delT})(({string.Join(", ", declPs)}) => {WrapDelCall($"{holderName}({string.Join(", ", passArgs)})")}))";
            return ParseExpression(stText).WithTriviaFrom(site);
        }
        if (!ext && m.ContainingType.IsValueType)
        {
            Fail($"creates delegate to new / changed struct method {m.Name}");
            return null;
        }
        if (recvSyntax == null || recvSyntax is ThisExpressionSyntax)
        {
            if (!instance) { Fail($"uses instance method {m.Name} in a static method"); return null; }
            var selfArgs = passArgs.Prepend("@this");
            var instText = $"(({delT})(({string.Join(", ", declPs)}) => {WrapDelCall($"{holderName}({string.Join(", ", selfArgs)})")}))";
            return ParseExpression(instText).WithTriviaFrom(site);
        }
        var recvType = ext ? (m.ReducedFrom ?? m).Parameters[0].Type : m.ContainingType;
        string recvT = recvType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        string visitedRecv = ((ExpressionSyntax)Visit(recvSyntax)).WithoutTrivia().ToFullString();
        var rArgs = passArgs.Prepend("__r");
        if (ext || recvType.IsValueType)
        {
            var extText = $"((global::System.Func<{recvT}, {delT}>)(__r => ({string.Join(", ", declPs)}) => {WrapDelCall($"{holderName}({string.Join(", ", rArgs)})")}))({visitedRecv})";
            return ParseExpression(extText).WithTriviaFrom(site);
        }
        var instOtherText = $"((global::System.Func<{recvT}, {delT}>)(__r => {{ if ((object)__r == null) global::System.GC.KeepAlive(new global::System.Func<global::System.Type>(((object)__r).GetType)); return ({string.Join(", ", declPs)}) => {WrapDelCall($"{holderName}({string.Join(", ", rArgs)})")}; }}))({visitedRecv})";
        return ParseExpression(instOtherText).WithTriviaFrom(site);
    }
}
