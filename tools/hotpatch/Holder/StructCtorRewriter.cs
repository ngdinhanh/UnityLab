using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using static Microsoft.CodeAnalysis.CSharp.SyntaxFactory;

namespace HotPatch;

static partial class Holder
{
    // Hàm thay thế cho constructor instance (class / struct): làm đúng trình tự của constructor gốc trong IL
    //   1. khởi tạo field / auto-property / event của kiểu theo thứ tự trong file (thu thập qua tất cả partial tree; trừ ": this(...)")
    //   2. constructor lớp cha (": base(...)", không viết thì base()) hoặc anh em (": this(...)"): gọi KHÔNG ảo qua hàm keo con trỏ hàm
    //   3. thân
    static string Ctor(Change c, BodyRewriter rw, string name, string relPath, out IMethodSymbol selfSym)
    {
        var model = rw.Model;
        var ctor = c.Decl as ConstructorDeclarationSyntax;
        var typeDecl = (TypeDeclarationSyntax)(ctor?.Parent ?? c.Decl);
        selfSym = ctor != null ? model.GetDeclaredSymbol(ctor)
            : rw.Self.InstanceConstructors.FirstOrDefault(m => m.IsImplicitlyDeclared && m.Parameters.Length == 0);
        if (selfSym == null) throw new UnsupportedException($"{c.Display}: could not resolve the constructor");
        rw.CtorMode = true;
        string selfFq = rw.Self.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        if (c.Added)
        {
            if (rw.Self.IsValueType || rw.Self.IsAbstract || HiddenType(rw.Self))
                throw new UnsupportedException($"{c.Display}: new constructor on struct / abstract / internal type needs a full compile");
            for (var bt = rw.Self; bt != null; bt = bt.BaseType)
                if (bt.ToDisplayString() == "UnityEngine.Object")
                    throw new UnsupportedException($"{c.Display}: new constructor on UnityEngine.Object subclass needs a full compile");
        }
        // struct: this là con trỏ tới giá trị (như hàm instance của struct)
        string thisParam = c.Added ? null : (rw.Self.IsValueType ? "ref " : "") + selfFq + " @this";
        var pTexts = ctor == null ? new List<string>() : ctor.ParameterList.Parameters.Select(p => Param(p, rw)).ToList();
        string noRet = null;
        var prefix = HideSignature(c, selfSym, rw.Self, !c.Added, ref thisParam, pTexts, ref noRet, out _);
        string parms = string.Join(", ", pTexts);
        int sigLine = Line(ctor != null ? ctor.Identifier : typeDecl.Identifier);
        string Hash(int line, string file = null) => "#line " + line + " \"" + (file ?? relPath) + "\"\n";
        string cmods = IsInUnsafeScope(c.Decl) ? "unsafe " : "";
        var sb = new StringBuilder();
        sb.Append(Hash(sigLine));
        if (c.Added)
            sb.Append("internal static ").Append(cmods).Append(selfFq).Append(' ').Append(name).Append('(').Append(parms).AppendLine(")");
        else
            sb.Append("internal static ").Append(cmods).Append("void ").Append(name).Append('(').Append(parms.Length > 0 ? thisParam + ", " + parms : thisParam).AppendLine(")");
        sb.AppendLine("{");
        if (c.Added)
            sb.AppendLine($"var @this = ({selfFq})global::System.Runtime.Serialization.FormatterServices.GetUninitializedObject(typeof({selfFq}));");
        foreach (var p in prefix) sb.AppendLine(p);
        // 1. khởi tạo trên TẤT CẢ các phần partial (cùng file và khác file) theo thứ tự nhất quán
        bool chainsThis = ctor?.Initializer?.ThisOrBaseKeyword.IsKind(SyntaxKind.ThisKeyword) == true;
        if (!chainsThis)
        {
            var partialDecls = rw.Self.DeclaringSyntaxReferences
                .OrderBy(x => x.SyntaxTree == typeDecl.SyntaxTree ? 0 : 1)
                .ThenBy(x => x.SyntaxTree.FilePath, StringComparer.OrdinalIgnoreCase)
                .ThenBy(x => x.Span.Start)
                .Select(x => x.GetSyntax()).OfType<TypeDeclarationSyntax>().ToList();
            if (partialDecls.Count == 0) partialDecls.Add(typeDecl);
            foreach (var init in partialDecls.SelectMany(SyntaxDiff.Initializers).OfType<EqualsValueClauseSyntax>())
                if (rw.InitializerStatement(init) is string stmt)
                {
                    string initFile = init.SyntaxTree == typeDecl.SyntaxTree ? relPath : (init.SyntaxTree.FilePath ?? relPath).Replace('\\', '/');
                    sb.Append(Hash(Line(init.Value.GetFirstToken()), initFile)).AppendLine(stmt);
                }
        }
        // 2. constructor lớp cha / anh em (Object() rỗng: bỏ)
        IMethodSymbol target = null;
        var args = new List<string>();
        string call = ctor?.Initializer != null ? ctor.Initializer.ThisOrBaseKeyword.Text + "(...)" : "base()";
        if (ctor?.Initializer != null)
        {
            target = model.GetSymbolInfo(ctor.Initializer).Symbol as IMethodSymbol;
            if (target == null) throw new UnsupportedException($"{c.Display}: could not resolve {call}");
            if (rw.Self.IsValueType)
            {
                sb.Append(Hash(Line(ctor.Initializer.GetFirstToken())));
                if (target.IsImplicitlyDeclared && target.Parameters.Length == 0)
                    sb.AppendLine("@this = default;");
                else
                    sb.Append("@this = new ").Append(selfFq).Append(((ArgumentListSyntax)rw.Visit(ctor.Initializer.ArgumentList)).ToFullString().Trim()).AppendLine(";");
            }
            else
            {
                if (ctor.Initializer.ArgumentList.Arguments.Any(a => a.NameColon != null))
                    throw new UnsupportedException($"{c.Display}: {call} with named arguments");
                args.AddRange(((ArgumentListSyntax)rw.Visit(ctor.Initializer.ArgumentList)).Arguments.Select(a => a.ToFullString().Trim()));
            }
        }
        else if (!rw.Self.IsValueType) // struct: không có constructor lớp cha
        {
            // base() ngầm định: như C# chọn: constructor không tham số, không có thì constructor mà mọi tham số đều có giá trị mặc định
            var bases = rw.Self.BaseType?.InstanceConstructors.Where(m => m.DeclaredAccessibility != Accessibility.Private).ToList() ?? new List<IMethodSymbol>();
            var none = bases.Where(m => m.Parameters.Length == 0).ToList();
            var optional = bases.Where(m => m.Parameters.Length > 0 && m.Parameters.All(p => p.HasExplicitDefaultValue)).ToList();
            target = none.Count == 1 ? none[0] : none.Count == 0 && optional.Count == 1 ? optional[0] : null;
            if (target == null && rw.Self.BaseType?.SpecialType != SpecialType.System_Object)
                throw new UnsupportedException($"{c.Display}: could not pick the base constructor of the implicit base() call");
        }
        if (target != null && target.ContainingType.SpecialType != SpecialType.System_Object && !rw.Self.IsValueType)
        {
            if (target.Parameters.Any(p => p.IsParams)) throw new UnsupportedException($"{c.Display}: {call} to a constructor with params");
            for (int i = args.Count; i < target.Parameters.Length; i++)
                args.Add(DefaultArg(target.Parameters[i]) ?? throw new UnsupportedException($"{c.Display}: {call} omits an optional argument with an unsupported default value"));
            var fn = rw.CtorThunk(target) ?? throw new UnsupportedException($"{c.Display}: {rw.Unsupported}");
            sb.Append(Hash(Line(ctor?.Initializer?.GetFirstToken() ?? (ctor != null ? ctor.Identifier : typeDecl.Identifier))));
            sb.Append(fn).Append('(').Append(string.Join(", ", args.Prepend("@this"))).AppendLine(");");
        }
        // 3. thân
        if (ctor?.Body != null)
        {
            sb.Append(Hash(Line(ctor.Body.OpenBraceToken)));
            sb.AppendLine(rw.Visit(ctor.Body).ToFullString().TrimStart());
        }
        else if (ctor?.ExpressionBody != null)
        {
            sb.Append(Hash(Line(ctor.ExpressionBody.Expression.GetFirstToken())));
            sb.Append(rw.Visit(ctor.ExpressionBody.Expression).ToFullString().Trim()).AppendLine(";");
        }
        if (c.Added) sb.AppendLine("return @this;");
        sb.AppendLine("}");
        return sb.ToString();
    }
}

sealed partial class BodyRewriter
{
    // Một biểu thức khởi tạo (field / auto-property / event field-like) thành câu lệnh gán vào @this. null: bỏ (field mới thêm: HotFields
    // khởi tạo lười ở lần đọc đầu). Hỗ trợ field khởi tạo nằm ở partial syntax tree khác.
    public string InitializerStatement(EqualsValueClauseSyntax init)
    {
        var decl = init.Parent;
        if (AddedFields != null && AddedFields.ContainsKey(Holder.NodeKey(decl))) return null;
        var initModel = init.SyntaxTree == Model.SyntaxTree ? Model : Model.Compilation.GetSemanticModel(init.SyntaxTree);
        var sym = initModel.GetDeclaredSymbol(decl);
        (string field, ITypeSymbol type, bool direct) target = sym switch
        {
            IFieldSymbol f => (f.Name, f.Type, !f.IsReadOnly),
            IPropertySymbol p => ($"<{p.Name}>k__BackingField", p.Type, false),
            IEventSymbol e => (e.Name, e.Type, false),
            _ => (null, null, false),
        };
        if (target.field == null) { Fail("initializer of " + decl.Kind()); return null; }
        string T = target.type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        var rw = new BodyRewriter(initModel, Self, false, Self.IsValueType, names)
        {
            AddedSet = AddedSet, AddedFields = AddedFields, AllAdded = AllAdded, Thunks = Thunks, Expanding = Expanding, AddedMethodNames = AddedMethodNames,
            Global = Global, GlobalById = GlobalById, Dll = Dll, BaseDirect = BaseDirect, BaseDirectById = BaseDirectById, Redirect = Redirect, RedirectById = RedirectById, ParamRenamed = ParamRenamed,
            ParamRenamedFamilies = ParamRenamedFamilies, ParamRenamedFastNames = ParamRenamedFastNames, ParamRenamedDocIds = ParamRenamedDocIds,
            NonThunkedAdded = NonThunkedAdded, NonThunkedDocIds = NonThunkedDocIds,
            UnchainedDeclChanges = UnchainedDeclChanges, UnchainedDocIds = UnchainedDocIds,
            EscapedDecls = EscapedDecls, EscapedDocIds = EscapedDocIds,
            ConstLits = ConstLits, ChangedDefaults = ChangedDefaults, FieldInits = FieldInits,
            CallerMember = sym.Name, CallerFile = Holder.CallerPath(init.SyntaxTree.FilePath),
        };
        string value = init.Value is InitializerExpressionSyntax arr ? "new " + T + " " + rw.Visit(arr).ToFullString().Trim() : rw.Visit(init.Value).ToFullString().Trim();
        if (rw.Unsupported != null) { Fail($"initializer of {sym.Name}: {rw.Unsupported}"); return null; }
        if (target.direct) return $"@this.{Escape(target.field)} = {value};";
        return FieldSetter(target.field, target.type) is string fn ? $"{fn}({(Self.IsValueType ? "ref " : "")}@this, {value});" : null;
    }

    // Hàm ghi field của Self qua reflection (FieldInfo nhớ sẵn). Nếu Self là struct: dùng SetValueDirect(__makeref(@o), @v) với `ref decl @o` để KHÔNG đóng hộp!
    public string FieldSetter(string field, ITypeSymbol type)
    {
        if (Thunks == null) { Fail("assigning " + field); return null; }
        if (Self.IsValueType && (Holder.HiddenType(Self) || OpenGeneric(Self) || Self.IsRefLikeType || Holder.HiddenType(type)))
            throw new UnsupportedException($"assigning {Self.Name}.{field} on hidden/generic/ref struct needs a full compile");
        string decl = Self.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        string key = decl + "::" + field;
        if (Thunks.Setters.TryGetValue(key, out var known)) return known;
        string fn = $"__hrs{Thunks.Seq}_{Thunks.Setters.Count}";
        string T = Holder.HiddenType(type) ? "object" : type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        const string flags = "global::System.Reflection.BindingFlags.Instance | global::System.Reflection.BindingFlags.Public | " +
                             "global::System.Reflection.BindingFlags.NonPublic | global::System.Reflection.BindingFlags.DeclaredOnly";
        string lit = SymbolDisplay.FormatLiteral(field, true);
        if (Self.IsValueType)
        {
            Thunks.Code.Add(
                $"static global::System.Reflection.FieldInfo {fn}_f;\n" +
                $"internal static void {fn}(ref {decl} @o, {T} @v) => ({fn}_f ??= typeof({decl}).GetField({lit}, {flags})\n" +
                $"    ?? throw new global::System.MissingFieldException(\"{decl}\", {lit})).SetValueDirect(__makeref(@o), @v);");
        }
        else
        {
            Thunks.Code.Add(
                $"static global::System.Reflection.FieldInfo {fn}_f;\n" +
                $"internal static void {fn}(object @o, {T} @v) => ({fn}_f ??= typeof({decl}).GetField({lit}, {flags})\n" +
                $"    ?? throw new global::System.MissingFieldException(\"{decl}\", {lit})).SetValue(@o, @v);");
        }
        Thunks.Setters[key] = fn;
        return fn;
    }

    public string FieldGetter(INamedTypeSymbol owner, string field, ITypeSymbol type, bool isStatic)
    {
        if (Thunks == null) { Fail("reading " + field); return null; }
        string decl = owner.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        string key = "get:" + decl + "::" + field;
        if (Thunks.Setters.TryGetValue(key, out var known)) return known;
        string fn = $"__hrg{Thunks.Seq}_{Thunks.Setters.Count}";
        if (Holder.HiddenType(type)) { Fail("reads " + field + " of a private nested delegate type"); return null; }
        string T = type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        string flags = (isStatic ? "global::System.Reflection.BindingFlags.Static" : "global::System.Reflection.BindingFlags.Instance") +
                       " | global::System.Reflection.BindingFlags.Public | global::System.Reflection.BindingFlags.NonPublic | global::System.Reflection.BindingFlags.DeclaredOnly";
        string lit = SymbolDisplay.FormatLiteral(field, true);
        string fi = $"({fn}_f ??= typeof({decl}).GetField({lit}, {flags})\n    ?? throw new global::System.MissingFieldException(\"{decl}\", {lit}))";
        Thunks.Code.Add(
            $"static global::System.Reflection.FieldInfo {fn}_f;\n" +
            (isStatic
                ? $"internal static {T} {fn}() => ({T}){fi}.GetValue(null);"
                : $"internal static {T} {fn}(object @o) => ({T}){fi}.GetValue(@o ?? throw new global::System.NullReferenceException());"));
        Thunks.Setters[key] = fn;
        return fn;
    }

    static bool FieldLikeEvent(ISymbol s) => s is IEventSymbol e && e.DeclaringSyntaxReferences.Any(r => r.GetSyntax() is VariableDeclaratorSyntax);

    ExpressionSyntax EventRead(IEventSymbol e, ExpressionSyntax recv, SyntaxNode trivia)
    {
        if (!e.IsStatic && recv == null && !instance) { Fail("uses instance event " + e.Name + " in a static method"); return null; }
        if (e.ContainingType is not INamedTypeSymbol owner || owner.IsValueType || OpenGeneric(owner)) { Fail("reads / invokes event " + e.Name + " of a struct / generic type"); return null; }
        if (FieldGetter(owner, e.Name, e.Type, e.IsStatic) is not string fn) return null;
        var call = e.IsStatic ? $"{fn}()" : $"{fn}({(recv == null ? "@this" : "(" + recv.WithoutTrivia().ToFullString() + ")")})";
        return ParseExpression(call).WithTriviaFrom(trivia);
    }

    (string field, ITypeSymbol type)? CtorOnlyTarget(ExpressionSyntax left)
    {
        if (left is not (IdentifierNameSyntax or MemberAccessExpressionSyntax { Expression: ThisExpressionSyntax })) return null;
        var s = Sym(left);
        if (s == null || s.IsStatic || !SymbolEqualityComparer.Default.Equals(s.ContainingType?.OriginalDefinition, Self.OriginalDefinition)) return null;
        if (AddedField(s) != null) return null;
        switch (s)
        {
            case IFieldSymbol { IsReadOnly: true } f: return (f.Name, f.Type);
            case IPropertySymbol p when (p.SetMethod == null || p.SetMethod.IsInitOnly) && IsAuto(p): return ($"<{p.Name}>k__BackingField", p.Type);
            case IEventSymbol e when e.DeclaringSyntaxReferences.Any(r => r.GetSyntax() is VariableDeclaratorSyntax): return (e.Name, e.Type);
        }
        return null;
    }

    static bool IsAuto(IPropertySymbol p) => p.DeclaringSyntaxReferences.Select(r => r.GetSyntax()).OfType<PropertyDeclarationSyntax>()
        .Any(d => d.ExpressionBody == null && d.AccessorList != null && d.AccessorList.Accessors.All(a => a.Body == null && a.ExpressionBody == null));

    static bool OpenGeneric(INamedTypeSymbol t)
    {
        for (var x = t; x != null; x = x.ContainingType)
            if (x.TypeArguments.Any(a => a.TypeKind == TypeKind.TypeParameter)) return true;
        return false;
    }

    public string CtorThunk(IMethodSymbol ctor) => BaseThunk(ctor, ctor.ContainingType.Name + "(...)");

    public override SyntaxNode VisitObjectCreationExpression(ObjectCreationExpressionSyntax node)
    {
        if (Model.GetSymbolInfo(node).Symbol is IMethodSymbol ctor)
        {
            CheckAccess(ctor);
            if (AddedName(ctor) is string ctorHolder)
            {
                if (node.Initializer != null) { Fail($"uses new constructor of {ctor.ContainingType?.Name} with an object / collection initializer"); return node; }
                CheckUnchainedUse(ctor, node);
                var visitedArgs = node.ArgumentList != null ? (ArgumentListSyntax)Visit(node.ArgumentList) : ArgumentList();
                return InvocationExpression(ParseExpression(ctorHolder), CallerArgs(node, visitedArgs)).WithTriviaFrom(node);
            }
        }
        if (Model.GetTypeInfo(node).Type is INamedTypeSymbol { TypeKind: TypeKind.Delegate } delType && node.ArgumentList?.Arguments.Count == 1)
        {
            var argExpr = node.ArgumentList.Arguments[0].Expression;
            if (Sym(argExpr) is IMethodSymbol dm && AddedName(dm) is string dHolder)
            {
                CheckAccess(dm);
                ExpressionSyntax recvExpr = argExpr is MemberAccessExpressionSyntax dma ? dma.Expression : null;
                return BuildMethodGroupDelegate(node, delType, recvExpr, dm, dHolder) ?? node;
            }
        }
        return WithCallerArgs(node, base.VisitObjectCreationExpression(node));
    }

    public override SyntaxNode VisitImplicitObjectCreationExpression(ImplicitObjectCreationExpressionSyntax node)
    {
        if (Model.GetSymbolInfo(node).Symbol is IMethodSymbol ctor)
        {
            CheckAccess(ctor);
            if (AddedName(ctor) is string ctorHolder)
            {
                if (node.Initializer != null) { Fail($"uses new constructor of {ctor.ContainingType?.Name} with an object / collection initializer"); return node; }
                CheckUnchainedUse(ctor, node);
                var visitedArgs = (ArgumentListSyntax)Visit(node.ArgumentList);
                return InvocationExpression(ParseExpression(ctorHolder), CallerArgs(node, visitedArgs)).WithTriviaFrom(node);
            }
        }
        return WithCallerArgs(node, base.VisitImplicitObjectCreationExpression(node));
    }
}
