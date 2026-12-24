using Microsoft.CodeAnalysis;

namespace HotPatch;

// Đổi public / private / protected / internal của thành viên không ảo: lúc chạy không có gì đổi (bản vá bỏ kiểm quyền truy cập, DLL giữ
// thành viên cũ). Nhưng code CHƯA sửa có thể gắn khác khi Unity biên dịch đủ: overload vừa thấy được / vừa bị che, extension method
// cùng tên, thành viên lớp cha / lớp con cùng tên. Có thành viên cùng tên như vậy -> biên dịch đủ. Thu hẹp quyền mà còn chỗ gọi: kiểm
// nhanh (biên dịch cả assembly đúng luật C#) đã báo lỗi.
sealed partial class Patcher
{
    void AccessRebinds(Compilation self, Dictionary<SyntaxTree, SemanticModel> models, List<(SyntaxTree tree, List<Change> changes, string rel)> changesByTree)
    {
        foreach (var (tree, changes, _) in changesByTree)
            foreach (var c in changes.Where(c => c.Kind == "access" && c.Decl != null))
            {
                var model = models[tree];
                var sym = model.GetDeclaredSymbol(c.Decl);
                if (sym is IMethodSymbol { AssociatedSymbol: { } assoc }) sym = assoc;
                if (sym == null) throw new UnsupportedException($"changed the access of {c.Display}: could not resolve it", Culprit.Of(c));
                var type = sym.ContainingType;
                bool Related(INamedTypeSymbol t)
                {
                    for (var b = type; b != null; b = b.BaseType) if (SymbolEqualityComparer.Default.Equals(b.OriginalDefinition, t.OriginalDefinition)) return true;
                    for (var b = t; b != null; b = b.BaseType) if (SymbolEqualityComparer.Default.Equals(b.OriginalDefinition, type.OriginalDefinition)) return true;
                    return false;
                }
                var other = self.GetSymbolsWithName(sym.Name, SymbolFilter.Member)
                    .Where(o => !SymbolEqualityComparer.Default.Equals(o.OriginalDefinition, sym.OriginalDefinition))
                    .FirstOrDefault(o => o is IMethodSymbol { IsExtensionMethod: true } || o.ContainingType != null && (sym is IMethodSymbol { MethodKind: MethodKind.Constructor }
                        ? SymbolEqualityComparer.Default.Equals(o.ContainingType.OriginalDefinition, type.OriginalDefinition) // constructor không kế thừa
                        : Related(o.ContainingType)));
                // thành viên cùng tên ở assembly tham chiếu (lớp cha ngoài, extension method của thư viện)
                other ??= sym is not IMethodSymbol { MethodKind: MethodKind.Constructor } && type.BaseType is { } bt && !SymbolEqualityComparer.Default.Equals(bt.ContainingAssembly, type.ContainingAssembly)
                    ? Enumerable.Range(0, 1).SelectMany(_ => Bases(bt)).SelectMany(b => b.GetMembers(sym.Name)).FirstOrDefault() : null;
                if (other != null)
                    throw new UnsupportedException($"changed the access of {c.Display}, and {other.ToDisplayString()} has the same name: calls that were not edited may pick a different member after a full compile", Culprit.Of(c));
            }
    }

    static IEnumerable<INamedTypeSymbol> Bases(INamedTypeSymbol t) { for (; t != null; t = t.BaseType) yield return t; }
}
