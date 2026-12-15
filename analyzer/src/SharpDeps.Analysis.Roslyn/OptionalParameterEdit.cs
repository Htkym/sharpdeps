namespace SharpDeps.Analysis.Roslyn;

using System.Security.Cryptography;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;
using SharpDeps.Analysis.Roslyn.Symbols;

internal sealed record OptionalParameterEdit(MethodDeclarationSyntax Method, TextSpan Inserted, SourceText Previous)
{
    internal static OptionalParameterEdit? Find(SyntaxTree tree, int length, string hash, CancellationToken token)
    {
        var text = tree.GetText(token);
        if (text.Length <= length) return null;
        var root = tree.GetCompilationUnitRoot(token);
        if (root.ContainsDiagnostics || root.ContainsDirectives) return null;
        foreach (var syntax in root.DescendantNodes().OfType<MethodDeclarationSyntax>())
        {
            token.ThrowIfCancellationRequested();
            var args = syntax.ParameterList.Parameters;
            if (args.Count < 2 || args[^1] is not { Default.Value: LiteralExpressionSyntax, AttributeLists.Count: 0 } ||
                !syntax.Modifiers.Any(SyntaxKind.StaticKeyword)) continue;
            var span = TextSpan.FromBounds(args.GetSeparator(args.Count - 2).SpanStart, args[^1].Span.End);
            if (span.Length != text.Length - length) continue;
            var before = text.WithChanges(new TextChange(span, ""));
            if (Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(before.ToString()))) == hash)
                return new(syntax, span, before);
            return null;
        }
        return null;
    }

    internal IMethodSymbol? Verify(SemanticModel model, byte[] previousApi, CancellationToken token)
    {
        var tree = model.SyntaxTree;
        if (tree.GetRoot(token).FindNode(Method.Span) is not MethodDeclarationSyntax syntax ||
            model.GetDeclaredSymbol(syntax, token) is not { MethodKind: MethodKind.Ordinary, IsStatic: true,
                DeclaredAccessibility: Accessibility.Public, IsExtensionMethod: false, ContainingType.IsStatic: true,
                PartialDefinitionPart: null, PartialImplementationPart: null, Arity: 0 } method ||
            method.GetAttributes().Length != 0 || method.Parameters[^1] is not { IsOptional: true, HasExplicitDefaultValue: true,
                IsParams: false } || method.ContainingType.GetMembers(method.Name).Length != 1 ||
            PublicApiHashBuilder.MayBindImplicitly(method.Name) || method.ReturnType.SpecialType == SpecialType.None) return null;
        var old = model.Compilation.ReplaceSyntaxTree(tree, tree.WithChangedText(Previous));
        return PublicApiHashBuilder.Compute(old, token).AsSpan().SequenceEqual(previousApi) ? method : null;
    }

    internal bool CanReuseCalls(SemanticModel model, IMethodSymbol method, CancellationToken token)
    {
        var root = model.SyntaxTree.GetCompilationUnitRoot(token);
        if (method.IsExtern || method.ContainingType.DeclaredAccessibility != Accessibility.Public ||
            Method.Modifiers.Count != 2 || Method.ParameterList.Parameters.Any(p => p.Modifiers.Count != 0 || p.AttributeLists.Count != 0) ||
            Method.ParameterList.Parameters[^1] is not { Type: PredefinedTypeSyntax, Default.Value: LiteralExpressionSyntax literal } ||
            literal.IsKind(SyntaxKind.DefaultLiteralExpression) || literal.IsKind(SyntaxKind.NullLiteralExpression) ||
            method.Parameters[^1].Type.SpecialType is not (SpecialType.System_Boolean or SpecialType.System_Char or
                SpecialType.System_Int32 or SpecialType.System_UInt32 or SpecialType.System_Int64 or SpecialType.System_UInt64 or
                SpecialType.System_Single or SpecialType.System_Double or SpecialType.System_String) ||
            model.GetTypeInfo(root.FindNode(literal.Span), token).Type?.SpecialType != method.Parameters[^1].Type.SpecialType)
            return false;
        var lines = model.SyntaxTree.GetLineSpan(Inserted, token);
        return lines.StartLinePosition.Line == lines.EndLinePosition.Line &&
            !Method.DescendantTokens().Any(t => !Inserted.Contains(t.Span) && t.IsKind(SyntaxKind.IdentifierToken)
                && t.ValueText == method.Parameters[^1].Name);
    }
}
