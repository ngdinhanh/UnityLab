using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using static Microsoft.CodeAnalysis.CSharp.SyntaxFactory;

namespace HotPatch;

static partial class Holder
{
    static string WrapTraceBody(Change c, MethodDeclarationSyntax origMethod, IMethodSymbol selfSym, SyntaxNode body, BodyRewriter rw,
        Func<SemanticModel, BodyRewriter> mkSpec, List<string> prefix, string ret, string retCast, int bodyLine, string relPath, TraceWrap trace)
    {
        if (selfSym.IsAsync || origMethod.Modifiers.Any(SyntaxKind.AsyncKeyword) || ContainsYield(origMethod))
            throw new UnsupportedException($"{c.Display}: async / iterator methods are not supported by trace");
        if (selfSym.ReturnsByRef || selfSym.ReturnsByRefReadonly)
            throw new UnsupportedException($"{c.Display}: ref-returning methods are not supported by trace");

        string exprCode = null;
        if (!string.IsNullOrWhiteSpace(trace.Expr))
        {
            var rawExpr = ParseExpression($"(object)({trace.Expr})");
            var synErr = rawExpr.GetDiagnostics().FirstOrDefault(d => d.Severity == DiagnosticSeverity.Error);
            if (synErr != null)
                throw new UnsupportedException($"trace expr syntax error in {c.Display}: {synErr.Id}: {synErr.GetMessage()}");
            SemanticModel specModel;
            if (origMethod.Body != null)
            {
                var exprStmt = ParseStatement($"object __tr_eval = (object)({trace.Expr});");
                if (!rw.Model.TryGetSpeculativeSemanticModel(origMethod.Body.OpenBraceToken.Span.End, exprStmt, out specModel))
                    throw new UnsupportedException($"could not bind trace expr in {c.Display}");
                var specRw = mkSpec(specModel);
                var rewritten = (LocalDeclarationStatementSyntax)specRw.Visit(exprStmt);
                if (specRw.Unsupported != null)
                    throw new UnsupportedException($"trace expr in {c.Display}: {specRw.Unsupported}");
                exprCode = rewritten.Declaration.Variables[0].Initializer!.Value.ToFullString().Trim();
            }
            else
            {
                var specArrow = ArrowExpressionClause(rawExpr);
                if (!rw.Model.TryGetSpeculativeSemanticModel(origMethod.ExpressionBody!.SpanStart, specArrow, out specModel))
                    throw new UnsupportedException($"could not bind trace expr in {c.Display}");
                var specRw = mkSpec(specModel);
                var rewritten = (ArrowExpressionClauseSyntax)specRw.Visit(specArrow);
                if (specRw.Unsupported != null)
                    throw new UnsupportedException($"trace expr in {c.Display}: {specRw.Unsupported}");
                exprCode = rewritten.Expression.ToFullString().Trim();
            }
        }

        string argsCode = null;
        if (trace.CaptureArgs)
        {
            if (selfSym.Parameters.Length == 0)
                argsCode = "__tr_args = global::System.Array.Empty<object>();";
            else
            {
                var elems = selfSym.Parameters.Select(p =>
                {
                    if (p.RefKind == RefKind.Out) return "\"<out>\"";
                    if (p.Type.IsRefLikeType || p.Type.TypeKind == TypeKind.Pointer) return "\"<unboxable>\"";
                    return "(object)@" + p.Name;
                });
                argsCode = "__tr_args = new object[] { " + string.Join(", ", elems) + " };";
            }
        }

        string realRet = retCast ?? ret;
        bool boxRet = !selfSym.ReturnsVoid && !selfSym.ReturnType.IsRefLikeType && selfSym.ReturnType.TypeKind != TypeKind.Pointer;
        string innerBody;
        if (body is ArrowExpressionClauseSyntax arrow)
        {
            string e = arrow.Expression.ToFullString().Trim();
            if (selfSym.ReturnsVoid) innerBody = e + ";";
            else
            {
                string box = boxRet ? "(object)__tr_rv" : "\"<unboxable>\"";
                string retExpr = retCast != null ? $"({ret})__tr_rv" : "__tr_rv";
                innerBody = $"{realRet} __tr_rv = ({e}); if (__tr_on) {{ __tr_ret = {box}; __tr_hasRet = true; }} return {retExpr};";
            }
        }
        else
        {
            innerBody = selfSym.ReturnsVoid
                ? body.ToFullString()
                : new TraceReturnRewriter(realRet, retCast != null ? ret : null, boxRet).Visit(body).ToFullString();
        }

        string ns = string.IsNullOrEmpty(trace.Namespace) ? "UnityLab" : trace.Namespace;
        var w = new StringBuilder();
        w.Append("{ ");
        if (prefix.Count > 0) w.Append(string.Join(" ", prefix)).Append(' ');
        w.Append($"long __tr_t0; bool __tr_on = global::{ns}.Trace.Begin({trace.Id}, out __tr_t0); ");
        w.Append("object[] __tr_args = null; object __tr_val = null; string __tr_valErr = null; object __tr_ret = null; bool __tr_hasRet = false; global::System.Exception __tr_ex = null; ");
        if (argsCode != null || exprCode != null)
        {
            w.Append("if (__tr_on) { ");
            if (argsCode != null) w.Append(argsCode).Append(' ');
            if (exprCode != null)
            {
                w.AppendLine("try {");
                w.AppendLine("#line 1 \"trace-expr\"");
                w.Append("__tr_val = ").Append(exprCode).AppendLine(";");
                w.AppendLine("#line hidden");
                w.Append("} catch (global::System.Exception __ee) { __tr_valErr = __ee.GetType().Name + \": \" + __ee.Message; } ");
            }
            w.Append("} ");
        }
        w.AppendLine("try {");
        w.Append("#line ").Append(bodyLine).Append(" \"").Append(relPath).AppendLine("\"");
        w.AppendLine(innerBody);
        w.AppendLine("#line hidden");
        w.Append("} catch (global::System.Exception __e) { __tr_ex = __e; throw; } ");
        w.Append($"finally {{ if (__tr_on) global::{ns}.Trace.End({trace.Id}, __tr_t0, __tr_args, __tr_val, __tr_valErr, __tr_ret, __tr_hasRet, __tr_ex); }} }}");
        return w.ToString();
    }

    sealed class TraceReturnRewriter : CSharpSyntaxRewriter
    {
        readonly string realRet, castRet;
        readonly bool boxRet;
        public TraceReturnRewriter(string realRet, string castRet, bool boxRet)
        { this.realRet = realRet; this.castRet = castRet; this.boxRet = boxRet; }
        public override SyntaxNode VisitSimpleLambdaExpression(SimpleLambdaExpressionSyntax node) => node;
        public override SyntaxNode VisitParenthesizedLambdaExpression(ParenthesizedLambdaExpressionSyntax node) => node;
        public override SyntaxNode VisitAnonymousMethodExpression(AnonymousMethodExpressionSyntax node) => node;
        public override SyntaxNode VisitLocalFunctionStatement(LocalFunctionStatementSyntax node) => node;
        public override SyntaxNode VisitReturnStatement(ReturnStatementSyntax node)
        {
            if (node.Expression == null) return node;
            string e = node.Expression.ToFullString().Trim();
            string box = boxRet ? "(object)__tr_rv" : "\"<unboxable>\"";
            string retExpr = castRet != null ? $"({castRet})__tr_rv" : "__tr_rv";
            return ParseStatement($"{{ {realRet} __tr_rv = ({e}); if (__tr_on) {{ __tr_ret = {box}; __tr_hasRet = true; }} return {retExpr}; }}")
                .WithTriviaFrom(node);
        }
    }

    internal static bool RegistersDelegate(SyntaxNode decl)
    {
        foreach (var l in decl.DescendantNodes().OfType<AnonymousFunctionExpressionSyntax>())
        {
            var p = l.Parent;
            if (p is AssignmentExpressionSyntax a && a.Right == l) return true;
            if (p is ArgumentSyntax { Parent.Parent: InvocationExpressionSyntax inv })
            {
                var name = inv.Expression switch
                {
                    MemberAccessExpressionSyntax ma => ma.Name.Identifier.Text,
                    SimpleNameSyntax sn => sn.Identifier.Text,
                    _ => "",
                };
                if (name.StartsWith("Add") || name.StartsWith("Register") || name.StartsWith("Subscribe") || name.StartsWith("Listen")) return true;
            }
        }
        return false;
    }

    internal static bool ContainsYield(SyntaxNode n) => n.DescendantNodes(x => !(x is LambdaExpressionSyntax || x is LocalFunctionStatementSyntax || x is AnonymousMethodExpressionSyntax))
        .Any(x => x is YieldStatementSyntax);
}

sealed partial class BodyRewriter
{
    // C2: Kiểm lambda / hàm cục bộ (kể cả không đổi chữ) có tham chiếu thành viên vừa thêm / đổi khai báo / đổi tên tham số / đổi hằng hay không
    internal bool NeedsLambdaRebind(SyntaxNode lambdaNode, out string mustReason, out HashSet<string> calledLocals)
    {
        string foundMust = null;
        HashSet<string> foundLocals = null;
        bool rebind = false;
        var visitedLocals = new HashSet<SyntaxNode>();
        static bool SymInside(ISymbol s, SyntaxNode scope) =>
            s.DeclaringSyntaxReferences.Any(r => r.SyntaxTree == scope.SyntaxTree && scope.Span.Contains(r.Span));

        void ScanScope(SyntaxNode scope, string reasonPrefix)
        {
            string localMust = null;
            void Flag(string why)
            {
                rebind = true;
                if (why != null) localMust ??= reasonPrefix != null ? $"{reasonPrefix} ({why})" : why;
            }
            foreach (var n in scope.DescendantNodes())
            {
                if (n is CastExpressionSyntax && Model.GetOperation(n) is Microsoft.CodeAnalysis.Operations.IConversionOperation { OperatorMethod: IMethodSymbol conv } && AddedName(conv) != null)
                    Flag(IsNonThunkedSym(conv) ? $"uses changed conversion {conv.Name} whose old entry point cannot forward" : null);
                else if (n is BinaryExpressionSyntax or PrefixUnaryExpressionSyntax or PostfixUnaryExpressionSyntax
                         && Model.GetSymbolInfo(n).Symbol is IMethodSymbol { MethodKind: MethodKind.UserDefinedOperator } uop && AddedName(uop) != null)
                    Flag(IsNonThunkedSym(uop) ? $"uses changed operator {uop.Name} whose old entry point cannot forward" : null);

                if (n is InvocationExpressionSyntax inv)
                {
                    var isym = Sym(inv.Expression) as IMethodSymbol;
                    if (isym != null && NeedsPositionalNamedArgs(inv, isym))
                        Flag($"calls {isym.Name} with named arguments after parameter rename");
                }

                if (ChangedDefaults != null && ChangedDefaults.Count > 0 && n is InvocationExpressionSyntax or BaseObjectCreationExpressionSyntax)
                {
                    var args = Model.GetOperation(n) switch
                    {
                        Microsoft.CodeAnalysis.Operations.IInvocationOperation iop => iop.Arguments,
                        Microsoft.CodeAnalysis.Operations.IObjectCreationOperation cop => cop.Arguments,
                        _ => default,
                    };
                    if (!args.IsDefaultOrEmpty && args.Any(a => a.ArgumentKind == Microsoft.CodeAnalysis.Operations.ArgumentKind.DefaultValue
                        && a.Parameter?.ContainingSymbol is IMethodSymbol dm && ChangedDefaults.Contains(Patcher.MemberKeyOf(dm.OriginalDefinition))))
                        Flag(null);
                }

                if (n is not (SimpleNameSyntax or MemberAccessExpressionSyntax or ElementAccessExpressionSyntax)) continue;
                var sym = Sym(n);
                if (sym == null) continue;
                if (sym is IMethodSymbol { MethodKind: MethodKind.LocalFunction } lf && !SymInside(lf, lambdaNode))
                {
                    if (ReferenceEquals(scope, lambdaNode))
                        (foundLocals ??= new HashSet<string>(StringComparer.Ordinal)).Add(lf.Name);
                    foreach (var lr in lf.DeclaringSyntaxReferences)
                        if (lr.SyntaxTree == lambdaNode.SyntaxTree && visitedLocals.Add(lr.GetSyntax()))
                            ScanScope(lr.GetSyntax(), $"calls local function {lf.Name}");
                    continue;
                }
                if (ChangedConst(sym, n) != null) { Flag(null); continue; }
                if (sym is IMethodSymbol rm && RedirectName(rm) != null) { Flag(null); continue; }
                if (AddedField(sym) is Change afc) { Flag(afc.TypeChangedField ? $"uses field or property {sym.Name} whose declaration changed" : null); continue; }
                if (sym is IMethodSymbol am && (AddedName(am) != null || n.Parent is InvocationExpressionSyntax && n is MemberAccessExpressionSyntax { Expression: BaseExpressionSyntax } && BaseDirectName(am) != null))
                {
                    Flag(IsNonThunkedSym(am) ? $"references changed method {am.Name} whose old entry point cannot forward" : null);
                    continue;
                }
                if (sym is IPropertySymbol pp && (AddedAccessor(pp, false) != null || AddedAccessor(pp, true) != null))
                {
                    Flag(IsNonThunkedSym(pp.GetMethod) || IsNonThunkedSym(pp.SetMethod)
                        ? $"references changed property {pp.Name} whose old accessor cannot forward"
                        : null);
                    continue;
                }
                if (sym is IEventSymbol ev && (AddedAccessorOf(ev.AddMethod) != null || AddedAccessorOf(ev.RemoveMethod) != null))
                {
                    Flag(IsNonThunkedSym(ev.AddMethod) || IsNonThunkedSym(ev.RemoveMethod)
                        ? $"references changed event {ev.Name}"
                        : null);
                }
            }
            if (localMust != null)
                foundMust ??= localMust;
        }

        ScanScope(lambdaNode, null);
        mustReason = foundMust;
        calledLocals = foundLocals;
        return rebind;
    }
}
