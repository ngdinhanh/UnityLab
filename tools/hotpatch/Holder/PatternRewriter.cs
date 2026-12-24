using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using static Microsoft.CodeAnalysis.CSharp.SyntaxFactory;

namespace HotPatch;

sealed partial class BodyRewriter
{
    public override SyntaxNode VisitInterpolation(InterpolationSyntax node)
    {
        var n = (InterpolationSyntax)base.VisitInterpolation(node);
        if (n.Expression is not ParenthesizedExpressionSyntax && n.Expression.ToString().Contains("::"))
            n = n.WithExpression(ParenthesizedExpression(n.Expression.WithoutTrivia()).WithTriviaFrom(n.Expression));
        return n;
    }

    // x?.HàmMới(a); (câu lệnh): hàm thay thế là static nhận this -> if ((x) is { } t) Holder.HàmMới(t, a);
    int condSeq;
    public override SyntaxNode VisitExpressionStatement(ExpressionStatementSyntax node)
    {
        if (node.Expression is ConditionalAccessExpressionSyntax { WhenNotNull: InvocationExpressionSyntax { Expression: MemberBindingExpressionSyntax } inv } ca
            && Sym(inv) is IMethodSymbol { IsStatic: false, ReducedFrom: null, ContainingType.TypeKind: TypeKind.Class } m && AddedName(m) is string h)
        {
            CheckUnchainedUse(m, node);
            string t = "__hrc" + condSeq++;
            var recv = ((ExpressionSyntax)Visit(ca.Expression)).WithoutTrivia().ToFullString();
            var args = (ArgumentListSyntax)Visit(inv.ArgumentList);
            if (m.Parameters.Any(p => Holder.HiddenType(p.Type)))
            {
                if (inv.ArgumentList.Arguments.Any(a => a.NameColon != null) || args.Arguments.Count < m.Parameters.Count(p => !p.IsParams))
                {
                    Fail($"calls {m.Name} with named / omitted default arguments and an internal / private parameter type");
                    return node;
                }
                var mapped = args.Arguments.ToList();
                for (int i = 0; i < mapped.Count && i < m.Parameters.Length; i++)
                    if (!m.Parameters[i].IsParams && Holder.HiddenType(m.Parameters[i].Type))
                        mapped[i] = Argument(ParseExpression(CastTarget(m.Parameters[i].Type, mapped[i].Expression))).WithTriviaFrom(mapped[i]);
                args = ArgumentList(SeparatedList(mapped));
            }
            args = args.WithArguments(args.Arguments.Insert(0, Argument(IdentifierName(t))));
            var call = InvocationExpression(ParseExpression(h), CallerArgs(inv, args)).ToFullString();
            return ParseStatement($"if (({recv}) is {{ }} {t}) {call};").WithTriviaFrom(node);
        }
        return base.VisitExpressionStatement(node);
    }

    public override SyntaxNode VisitCastExpression(CastExpressionSyntax node)
    {
        if (Model.GetOperation(node) is Microsoft.CodeAnalysis.Operations.IConversionOperation { OperatorMethod: IMethodSymbol conv } op && AddedName(conv) is string h)
        {
            CheckUnchainedUse(conv, node);
            string call = $"{h}({((ExpressionSyntax)Visit(node.Expression)).WithoutTrivia().ToFullString()})";
            // Bảo toàn ép kiểu ngoài (vd. (long)s khi explicit operator int(S) vừa thêm trả về int)
            if (op.Type != null && !SymbolEqualityComparer.Default.Equals(op.Type, conv.ReturnType))
                call = $"(({op.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)})({call}))";
            return ParseExpression(call).WithTriviaFrom(node);
        }
        return base.VisitCastExpression(node);
    }

    // Extended property pattern: is { Sub.Hp: > 0 } hoặc { Hp: > 0 }. Không được biến ExpressionColon thành @this.Sub.Hp hay HotFields...
    public override SyntaxNode VisitSubpattern(SubpatternSyntax node)
    {
        if (node.ExpressionColon is ExpressionColonSyntax ec)
        {
            for (ExpressionSyntax cur = ec.Expression; cur != null; cur = cur is MemberAccessExpressionSyntax ma ? ma.Expression : null)
            {
                var sym = Sym(cur);
                if (sym != null)
                {
                    CheckAccess(sym, cur is MemberAccessExpressionSyntax m ? Model.GetTypeInfo(m.Expression).Type : null);
                    if (AddedField(sym) != null || ChangedConst(sym, cur) != null
                        || (sym is IPropertySymbol sp && (AddedAccessor(sp, false) != null || AddedAccessor(sp, true) != null)))
                    {
                        Fail($"property pattern uses changed/added member '{sym.Name}'");
                        return node;
                    }
                }
            }
            return node.WithPattern((PatternSyntax)Visit(node.Pattern));
        }
        return base.VisitSubpattern(node);
    }

    // Bảo toàn tên thành viên suy ra cho anonymous projection (new { f } -> new { f = ... }) khi biểu thức viết lại thành Get_f(@this) / HotFields...
    public override SyntaxNode VisitAnonymousObjectMemberDeclarator(AnonymousObjectMemberDeclaratorSyntax node)
    {
        var visited = (AnonymousObjectMemberDeclaratorSyntax)base.VisitAnonymousObjectMemberDeclarator(node);
        if (node.NameEquals == null && node.Expression is IdentifierNameSyntax id && visited.Expression is not IdentifierNameSyntax)
        {
            string want = id.Identifier.ValueText;
            string tail = visited.Expression is MemberAccessExpressionSyntax ma ? ma.Name.Identifier.ValueText : null;
            if (tail != want)
                return visited.WithNameEquals(NameEquals(IdentifierName(id.Identifier)).WithTrailingTrivia(Space));
        }
        return visited;
    }

    // Bảo toàn tên phần tử suy ra cho tuple literal ((hp, obj.f)) khi viết lại làm mất/đổi tên phần tử thành .f hay mất tên
    public override SyntaxNode VisitTupleExpression(TupleExpressionSyntax node)
    {
        var args = new List<ArgumentSyntax>(node.Arguments.Count);
        bool changed = false;
        foreach (var a in node.Arguments)
        {
            var va = (ArgumentSyntax)Visit(a);
            if (a.NameColon == null)
            {
                string inferred = a.Expression switch
                {
                    IdentifierNameSyntax id => id.Identifier.ValueText,
                    MemberAccessExpressionSyntax ma => ma.Name.Identifier.ValueText,
                    _ => null,
                };
                if (!string.IsNullOrEmpty(inferred))
                {
                    string vTail = va.Expression switch
                    {
                        IdentifierNameSyntax vid => vid.Identifier.ValueText,
                        MemberAccessExpressionSyntax vma => vma.Name.Identifier.ValueText,
                        _ => null,
                    };
                    if (vTail != inferred)
                        va = va.WithNameColon(NameColon(IdentifierName(inferred)).WithTrailingTrivia(Space));
                }
            }
            if (va != a) changed = true;
            args.Add(va);
        }
        return changed ? node.WithArguments(SeparatedList(args)) : node;
    }

    public override SyntaxNode VisitAssignmentExpression(AssignmentExpressionSyntax node)
    {
        var leftSym = Sym(node.Left);
        if (leftSym is IPropertySymbol assignProp)
        {
            var recvType = ReceiverTypeOf(node.Left, node.Parent is InitializerExpressionSyntax ? node.Parent.Parent : null);
            if (assignProp.SetMethod != null && !(CtorMode && node.IsKind(SyntaxKind.SimpleAssignmentExpression) && CtorOnlyTarget(node.Left) != null))
                CheckAccess(assignProp.SetMethod, recvType);
            if (!node.IsKind(SyntaxKind.SimpleAssignmentExpression) && assignProp.GetMethod != null)
                CheckAccess(assignProp.GetMethod, recvType);
        }
        else if (leftSym is IEventSymbol assignEv && (node.IsKind(SyntaxKind.AddAssignmentExpression) || node.IsKind(SyntaxKind.SubtractAssignmentExpression)))
        {
            var recvType = ReceiverTypeOf(node.Left, null);
            var evAccSym = node.IsKind(SyntaxKind.AddAssignmentExpression) ? assignEv.AddMethod : assignEv.RemoveMethod;
            if (evAccSym != null) CheckAccess(evAccSym, recvType);
        }
        if (CtorMode && node.IsKind(SyntaxKind.SimpleAssignmentExpression) && node.Parent is ExpressionStatementSyntax && CtorOnlyTarget(node.Left) is { } t)
        {
            if (FieldSetter(t.field, t.type) is string setter)
            {
                var thisArg = Self.IsValueType
                    ? Argument(null, Token(SyntaxKind.RefKeyword).WithTrailingTrivia(Space), IdentifierName("@this"))
                    : Argument(IdentifierName("@this"));
                return InvocationExpression(IdentifierName(setter), ArgumentList(SeparatedList(new[] { thisArg, Argument((ExpressionSyntax)Visit(node.Right)) }))).WithTriviaFrom(node);
            }
            return node;
        }
        if (node.IsKind(SyntaxKind.SimpleAssignmentExpression) && node.Parent is ExpressionStatementSyntax
            && node.Left is IdentifierNameSyntax or MemberAccessExpressionSyntax { Expression: not BaseExpressionSyntax }
            && Sym(node.Left) is IEventSymbol { IsStatic: false } ev && FieldLikeEvent(ev)
            && SymbolEqualityComparer.Default.Equals(ev.ContainingType?.OriginalDefinition, Self.OriginalDefinition))
        {
            ExpressionSyntax target = null;
            if (node.Left is MemberAccessExpressionSyntax ma && ma.Expression is not ThisExpressionSyntax)
            {
                if (Self.IsValueType && !IsWritableStructLvalue(ma.Expression)) { Fail("assigns event " + ev.Name + " on non-lvalue struct"); return node; }
                var visitedTarget = ((ExpressionSyntax)Visit(ma.Expression)).WithoutTrivia();
                target = Self.IsValueType ? visitedTarget : ParenthesizedExpression(visitedTarget);
            }
            if (target == null && !instance) { Fail("assigns instance event " + ev.Name + " in a static method"); return node; }
            if (FieldSetter(ev.Name, ev.Type) is string evSetter)
            {
                var targetExpr = target ?? IdentifierName("@this");
                var firstArg = Self.IsValueType
                    ? Argument(null, Token(SyntaxKind.RefKeyword).WithTrailingTrivia(Space), targetExpr)
                    : Argument(targetExpr);
                return InvocationExpression(IdentifierName(evSetter), ArgumentList(SeparatedList(new[] { firstArg, Argument((ExpressionSyntax)Visit(node.Right)) }))).WithTriviaFrom(node);
            }
            return node;
        }
        if (node.Left is MemberAccessExpressionSyntax { Expression: BaseExpressionSyntax } left && node.IsKind(SyntaxKind.SimpleAssignmentExpression)
            && node.Parent is ExpressionStatementSyntax && Sym(left) is IPropertySymbol { IsIndexer: false } p)
        {
            var s = p;
            while (s.SetMethod == null && s.OverriddenProperty != null) s = s.OverriddenProperty;
            if (s.SetMethod == null) { Fail("base." + p.Name + " has no setter"); return node; }
            if (BaseDirectName(s.SetMethod) is string directSet)
            {
                if (!instance || isStruct) { Fail("base." + p.Name + " in a static method / struct"); return node; }
                return ParseExpression($"{directSet}(@this, {((ExpressionSyntax)Visit(node.Right)).WithoutTrivia().ToFullString()})").WithTriviaFrom(node);
            }
            return BaseThunk(s.SetMethod, "set " + p.Name) is string fn ? CallThunk(fn, new[] { Argument((ExpressionSyntax)Visit(node.Right)) }, node) : node;
        }
        if (node.IsKind(SyntaxKind.SimpleAssignmentExpression) && node.Parent is ExpressionStatementSyntax && node.Left is ElementAccessExpressionSyntax ea
            && Sym(ea) is IPropertySymbol { IsIndexer: true } nix && AddedAccessor(nix, true) is string ixSet)
        {
            CheckUnchainedUse(nix.SetMethod, node);
            var recv = AccessorReceiver(nix, ea.Expression);
            var args = ((BracketedArgumentListSyntax)Visit(ea.ArgumentList)).Arguments.Select(x => x.WithoutTrivia().ToFullString()).ToList();
            if (recv != "") args.Insert(0, recv);
            args.Add(((ExpressionSyntax)Visit(node.Right)).WithoutTrivia().ToFullString());
            return ParseExpression($"{ixSet}({string.Join(", ", args)})").WithTriviaFrom(node);
        }
        if ((node.IsKind(SyntaxKind.AddAssignmentExpression) || node.IsKind(SyntaxKind.SubtractAssignmentExpression)) && Sym(node.Left) is IEventSymbol nev
            && AddedAccessorOf(node.IsKind(SyntaxKind.AddAssignmentExpression) ? nev.AddMethod : nev.RemoveMethod) is string evAcc)
        {
            CheckUnchainedUse(node.IsKind(SyntaxKind.AddAssignmentExpression) ? nev.AddMethod : nev.RemoveMethod, node);
            if (node.Parent is not ExpressionStatementSyntax) { Fail("uses new event " + nev.Name + " += / -= inside an expression"); return node; }
            string recv = "";
            if (!nev.IsStatic)
            {
                var rs = node.Left is MemberAccessExpressionSyntax em ? em.Expression : null;
                if (rs == null || rs is ThisExpressionSyntax) { if (!instance) Fail("uses new instance event " + nev.Name + " in a static method"); recv = "@this"; }
                else recv = $"({((ExpressionSyntax)Visit(rs)).WithoutTrivia().ToFullString()}) ?? throw new global::System.NullReferenceException()";
                if (nev.ContainingType.IsValueType) { Fail("new event " + nev.Name + " of a struct"); return node; }
            }
            var val = ((ExpressionSyntax)Visit(node.Right)).WithoutTrivia().ToFullString();
            return ParseExpression($"{evAcc}({(recv == "" ? "" : recv + ", ")}{val})").WithTriviaFrom(node);
        }
        if (Sym(node.Left) is IPropertySymbol { IsIndexer: false } np && (AddedAccessor(np, false) != null || AddedAccessor(np, true) != null))
        {
            if (node.IsKind(SyntaxKind.SimpleAssignmentExpression) && node.Parent is ExpressionStatementSyntax && AddedAccessor(np, true) is string setHolder)
            {
                CheckUnchainedUse(np.SetMethod, node);
                var recvSyntax = node.Left is MemberAccessExpressionSyntax lm ? lm.Expression : null;
                if (recvSyntax != null && recvSyntax is not ThisExpressionSyntax && np.IsStatic) recvSyntax = null;
                var recv = AccessorReceiver(np, recvSyntax);
                var value = ((ExpressionSyntax)Visit(node.Right)).WithoutTrivia().ToFullString();
                if (Holder.HiddenEnum(np.Type) is { } peu) value = $"({peu.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)})({value})";
                return ParseExpression($"{setHolder}({(recv == "" ? "" : recv + ", ")}{value})").WithTriviaFrom(node);
            }
            return AddedPropertyAssign(node, np);
        }
        return base.VisitAssignmentExpression(node);
    }

    public override SyntaxNode VisitElementAccessExpression(ElementAccessExpressionSyntax node)
    {
        if (Sym(node) is not IPropertySymbol { IsIndexer: true } ix) return base.VisitElementAccessExpression(node);
        bool write = node.Parent is AssignmentExpressionSyntax a && a.Left == node;
        if (!write && ix.GetMethod != null)
            CheckAccess(ix.GetMethod, ReceiverTypeOf(node, null));
        if (write) return base.VisitElementAccessExpression(node);
        if (AddedAccessor(ix, false) is not string get) return base.VisitElementAccessExpression(node);
        CheckUnchainedUse(ix.GetMethod, node);
        if (node.Parent is PrefixUnaryExpressionSyntax or PostfixUnaryExpressionSyntax || node.Parent is ArgumentSyntax { RefKindKeyword.RawKind: not 0 })
        { Fail("new indexer: only reading it and assigning it in a statement (x[i] = v;) are supported"); return node; }
        var args = ((BracketedArgumentListSyntax)Visit(node.ArgumentList)).Arguments.Select(x => x.WithoutTrivia().ToFullString());
        var recv = AccessorReceiver(ix, node.Expression);
        return ParseExpression($"{get}({string.Join(", ", (recv == "" ? args : args.Prepend(recv)))})").WithTriviaFrom(node);
    }

    public override SyntaxNode VisitBinaryExpression(BinaryExpressionSyntax node)
    {
        if (Model.GetSymbolInfo(node).Symbol is IMethodSymbol { MethodKind: MethodKind.UserDefinedOperator } op && AddedName(op) is string h)
        {
            CheckUnchainedUse(op, node);
            var l = ((ExpressionSyntax)Visit(node.Left)).WithoutTrivia().ToFullString();
            var r = ((ExpressionSyntax)Visit(node.Right)).WithoutTrivia().ToFullString();
            return ParseExpression($"{h}({l}, {r})").WithTriviaFrom(node);
        }
        return base.VisitBinaryExpression(node);
    }

    public override SyntaxNode VisitPrefixUnaryExpression(PrefixUnaryExpressionSyntax node)
    {
        if (Model.GetSymbolInfo(node).Symbol is IMethodSymbol { MethodKind: MethodKind.UserDefinedOperator } op && AddedName(op) is string h)
        {
            CheckUnchainedUse(op, node);
            if (node.IsKind(SyntaxKind.PreIncrementExpression) || node.IsKind(SyntaxKind.PreDecrementExpression)) { Fail("uses new operator " + op.Name + " as ++ / --"); return node; }
            return ParseExpression($"{h}({((ExpressionSyntax)Visit(node.Operand)).WithoutTrivia().ToFullString()})").WithTriviaFrom(node);
        }
        if ((node.IsKind(SyntaxKind.PreIncrementExpression) || node.IsKind(SyntaxKind.PreDecrementExpression))
            && Sym(node.Operand) is IPropertySymbol { IsIndexer: false } pp)
        {
            var rt = ReceiverTypeOf(node.Operand, null);
            if (pp.GetMethod != null) CheckAccess(pp.GetMethod, rt);
            if (pp.SetMethod != null) CheckAccess(pp.SetMethod, rt);
            if (AddedAccessor(pp, false) != null || AddedAccessor(pp, true) != null)
                return AddedPropertyIncDec(node, node.Operand, pp, node.IsKind(SyntaxKind.PreIncrementExpression), post: false);
        }
        return base.VisitPrefixUnaryExpression(node);
    }

    public override SyntaxNode VisitPostfixUnaryExpression(PostfixUnaryExpressionSyntax node)
    {
        if (Model.GetSymbolInfo(node).Symbol is IMethodSymbol { MethodKind: MethodKind.UserDefinedOperator } op && AddedName(op) is string h)
        { Fail("uses new operator " + op.Name + " as ++ / --"); return node; }
        if ((node.IsKind(SyntaxKind.PostIncrementExpression) || node.IsKind(SyntaxKind.PostDecrementExpression))
            && Sym(node.Operand) is IPropertySymbol { IsIndexer: false } pp)
        {
            var rt = ReceiverTypeOf(node.Operand, null);
            if (pp.GetMethod != null) CheckAccess(pp.GetMethod, rt);
            if (pp.SetMethod != null) CheckAccess(pp.SetMethod, rt);
            if (AddedAccessor(pp, false) != null || AddedAccessor(pp, true) != null)
                return AddedPropertyIncDec(node, node.Operand, pp, node.IsKind(SyntaxKind.PostIncrementExpression), post: true);
        }
        return base.VisitPostfixUnaryExpression(node);
    }

    public override SyntaxNode VisitMemberBindingExpression(MemberBindingExpressionSyntax node)
    {
        var sym = Sym(node);
        if (sym != null)
        {
            var rt = ReceiverTypeOf(node, null);
            CheckAccess(sym, rt);
            if (sym is IPropertySymbol bp)
            {
                bool write = node.Parent is AssignmentExpressionSyntax a && a.Left == node;
                if (!write && bp.GetMethod != null) CheckAccess(bp.GetMethod, rt);
                if (AddedAccessor(bp, false) != null || AddedAccessor(bp, true) != null)
                    Fail($"uses new / changed property {bp.Name} with ?.");
            }
        }
        return base.VisitMemberBindingExpression(node);
    }

    public override SyntaxNode VisitElementBindingExpression(ElementBindingExpressionSyntax node)
    {
        if (Sym(node) is IPropertySymbol { IsIndexer: true } ix)
        {
            bool write = node.Parent is AssignmentExpressionSyntax a && a.Left == node;
            if (!write && ix.GetMethod != null)
                CheckAccess(ix.GetMethod, ReceiverTypeOf(node, null));
            if (AddedAccessor(ix, false) != null || AddedAccessor(ix, true) != null)
                Fail($"uses new / changed indexer with ?.");
        }
        return base.VisitElementBindingExpression(node);
    }

    bool IsWritableStructLvalue(ExpressionSyntax expr)
    {
        while (expr is ParenthesizedExpressionSyntax pe) expr = pe.Expression;
        switch (expr)
        {
            case ThisExpressionSyntax:
                return instance && isStruct;
            case IdentifierNameSyntax:
            {
                var s = Sym(expr);
                if (s is ILocalSymbol loc)
                {
                    if (loc.IsConst || loc.IsFixed || (loc.IsRef && loc.RefKind == RefKind.RefReadOnly)) return false;
                    foreach (var r in loc.DeclaringSyntaxReferences)
                    {
                        var declSyn = r.GetSyntax();
                        if (declSyn.Parent is CommonForEachStatementSyntax or UsingStatementSyntax or FixedStatementSyntax) return false;
                        if (declSyn.Parent?.Parent is UsingStatementSyntax or FixedStatementSyntax) return false;
                        if (declSyn.Parent?.Parent is LocalDeclarationStatementSyntax lds && !lds.UsingKeyword.IsKind(SyntaxKind.None)) return false;
                    }
                    return true;
                }
                if (s is IParameterSymbol ps) return ps.RefKind != RefKind.In;
                if (s is IFieldSymbol f) return !f.IsConst && !f.IsReadOnly && (f.IsStatic || instance);
                return false;
            }
            case MemberAccessExpressionSyntax ma:
            {
                if (Sym(ma) is not IFieldSymbol f || f.IsConst || f.IsReadOnly) return false;
                if (f.IsStatic) return true;
                var rt = Model.GetTypeInfo(ma.Expression).Type;
                return rt != null && (rt.IsReferenceType || IsWritableStructLvalue(ma.Expression));
            }
            case ElementAccessExpressionSyntax ea:
                return Model.GetTypeInfo(ea.Expression).Type is IArrayTypeSymbol;
            default:
                return false;
        }
    }

    static bool Standalone(SimpleNameSyntax n)
    {
        var p = n.Parent;
        switch (p)
        {
            case MemberAccessExpressionSyntax ma when ma.Name == n: return false;
            case MemberBindingExpressionSyntax: return false;
            case QualifiedNameSyntax q when q.Right == n: return false;
            case AliasQualifiedNameSyntax: return false;
            case NameColonSyntax: return false;
            case NameEqualsSyntax: return false;
            case BaseExpressionColonSyntax: return false;
            case AssignmentExpressionSyntax a when a.Left == n && a.Parent is InitializerExpressionSyntax ie &&
                                                   (ie.IsKind(SyntaxKind.ObjectInitializerExpression) || ie.IsKind(SyntaxKind.WithInitializerExpression)):
                return false;
        }
        return true;
    }
}
