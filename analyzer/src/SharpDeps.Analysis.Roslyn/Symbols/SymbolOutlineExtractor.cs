namespace SharpDeps.Analysis.Roslyn.Symbols;

using Microsoft.CodeAnalysis;
using System.Text;

internal static class SymbolOutlineExtractor
{
    internal static string? Extract(INamedTypeSymbol type, IReadOnlyList<SymbolDeclarationLocation> declarations,
        CancellationToken token)
    {
        if (!declarations.Any(d => d.EndLine - d.StartLine >= 80)) return null;
        var lines = new StringBuilder();
        var remaining = 1500;
        var members = type.GetMembers()
            .Where(m => !m.IsImplicitlyDeclared && m is not IMethodSymbol { AssociatedSymbol: not null })
            .Select(m => (Member: m, Syntax: Declaration(m)));
        if (type.DeclaringSyntaxReferences.Length > 1)
            members = members.OrderBy(m => m.Syntax?.SyntaxTree.FilePath, StringComparer.Ordinal)
                .ThenBy(m => m.Syntax?.Span.Start);
        foreach (var (member, syntax) in members)
        {
            token.ThrowIfCancellationRequested();
            if (syntax is null) continue;
            var attribute = member is IPropertySymbol ? member.GetAttributes().Select(a => a.AttributeClass?.Name)
                .FirstOrDefault(name => name is "InjectAttribute" or "ParameterAttribute") : null;
            if (attribute is null && member.DeclaredAccessibility == Accessibility.Private
                && member is not IMethodSymbol { MethodKind: MethodKind.Constructor }) continue;
            var span = syntax.SyntaxTree.GetLineSpan(syntax.Span);
            var prefix = attribute is null ? "" : $"[{attribute[..^9]}] ";
            var line = $"{span.StartLinePosition.Line + 1}-{span.EndLinePosition.Line + 1} {prefix}"
                + member.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat) + "\n";
            remaining -= Encoding.UTF8.GetByteCount(line);
            if (remaining < 0) break;
            lines.Append(line);
        }
        return lines.Length == 0 ? null : lines.ToString();

        static SyntaxReference? Declaration(ISymbol symbol)
        {
            var parts = symbol.DeclaringSyntaxReferences;
            return parts.Length <= 1 ? parts.FirstOrDefault() : parts
                .OrderBy(part => part.SyntaxTree.FilePath, StringComparer.Ordinal).ThenBy(part => part.Span.Start).First();
        }
    }
}
