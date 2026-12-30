namespace SharpDeps.Analysis.Roslyn.Evidence;

using Microsoft.CodeAnalysis.Operations;

internal static class AnonymousDataRead
{
    internal static bool Proven(IDynamicMemberReferenceOperation read, SemanticModel model, CancellationToken token)
    {
        if (read.Syntax is not MemberAccessExpressionSyntax
            {
                Expression: ParenthesizedExpressionSyntax { Expression: CastExpressionSyntax { Expression: IdentifierNameSyntax value } },
                Parent: CastExpressionSyntax cast
            } || read.Instance?.Type?.TypeKind != TypeKind.Dynamic ||
            model.GetTypeInfo(cast, token).Type is not { } result || !Scalar(result)) return false;
        IdentifierNameSyntax reference;
        if (cast.Parent is SimpleLambdaExpressionSyntax { Parent: ArgumentSyntax { Parent.Parent: InvocationExpressionSyntax select } } lambda &&
            select.Expression is MemberAccessExpressionSyntax { Expression: IdentifierNameSyntax sequence } &&
            Same(model.GetDeclaredSymbol(lambda.Parameter, token), value))
            reference = sequence;
        else if (cast.FirstAncestorOrSelf<ForEachStatementSyntax>() is { Expression: IdentifierNameSyntax collection } loop &&
            Same(model.GetDeclaredSymbol(loop, token), value) && DirectLoop(loop) && !Captured(value, loop) &&
            loop.Statement.DescendantNodesAndSelf().OfType<IdentifierNameSyntax>().Count(n => n.Identifier.ValueText == value.Identifier.ValueText) == 1)
            reference = collection;
        else return false;

        if (model.GetSymbolInfo(reference, token).Symbol is not ILocalSymbol { RefKind: RefKind.None, Type: INamedTypeSymbol list } local ||
            !IsList(list) || !Initializer(local, out var initial, out var scope) ||
            initial is not BaseObjectCreationExpressionSyntax { Initializer: null, ArgumentList.Arguments.Count: 0 } ||
            !SymbolEqualityComparer.Default.Equals(model.GetTypeInfo(initial, token).Type, list)) return false;
        INamedTypeSymbol? element = null;
        foreach (var use in References(local, scope))
        {
            if (Captured(use, scope)) return false;
            if (use.Parent is MemberAccessExpressionSyntax { Parent: InvocationExpressionSyntax call } access && access.Expression == use)
            {
                if (Bound(call, "System.Collections.Generic.List", "Add") && call.ArgumentList.Arguments is [{ Expression: AnonymousObjectCreationExpressionSyntax item }] &&
                    model.GetTypeInfo(item, token).Type is INamedTypeSymbol { IsAnonymousType: true } shape &&
                    (element == null || SymbolEqualityComparer.Default.Equals(element, shape)) && Data(shape, 0))
                {
                    element = shape;
                    continue;
                }
                if (Bound(call, "System.Linq.Enumerable", "Select") && call.ArgumentList.Arguments is
                    [{ Expression: SimpleLambdaExpressionSyntax { Body: CastExpressionSyntax selectCast } selector }] &&
                    selectCast.Expression is MemberAccessExpressionSyntax { Expression: ParenthesizedExpressionSyntax
                        { Expression: CastExpressionSyntax { Expression: IdentifierNameSyntax parameter } } } &&
                    Same(model.GetDeclaredSymbol(selector.Parameter, token), parameter) &&
                    model.GetTypeInfo(selectCast, token).Type is { } scalar && Scalar(scalar) &&
                    call.Parent is MemberAccessExpressionSyntax { Parent: InvocationExpressionSyntax materialize } &&
                    Bound(materialize, "System.Linq.Enumerable", "ToArray")) continue;
                return false;
            }
            if (use.Parent is ForEachStatementSyntax other && other.Expression == use && DirectLoop(other)) continue;
            if (use.Parent is AnonymousObjectMemberDeclaratorSyntax { Parent: AnonymousObjectCreationExpressionSyntax
                { Parent: EqualsValueClauseSyntax { Parent: VariableDeclaratorSyntax wrapper } } payload } &&
                model.GetDeclaredSymbol(wrapper, token) is ILocalSymbol envelope &&
                envelope.Type is INamedTypeSymbol { IsAnonymousType: true } record &&
                record.GetMembers().OfType<IPropertySymbol>().Count(p => SymbolEqualityComparer.Default.Equals(p.Type, list)) == 1 &&
                record.GetMembers().OfType<IPropertySymbol>().All(p => SymbolEqualityComparer.Default.Equals(p.Type, list) || Data(p.Type, 0)) &&
                Initializer(envelope, out var valueExpression, out var block) && valueExpression == payload &&
                References(envelope, block).All(node => !Captured(node, block) && Serialized(node, record))) continue;
            return false;
        }
        return element != null && element.GetMembers(read.MemberName) is [IPropertySymbol { GetMethod: not null } property] &&
            SymbolEqualityComparer.Default.Equals(result, property.Type);

        bool DirectLoop(ForEachStatementSyntax statement) => statement.Type is not RefTypeSyntax &&
            model.GetForEachStatementInfo(statement) is { ElementConversion.IsIdentity: true, GetEnumeratorMethod: { } iterator } &&
            IsList(iterator.ContainingType);

        static bool Captured(SyntaxNode syntax, SyntaxNode owner) => syntax.Ancestors().TakeWhile(n => n != owner)
            .Any(n => n is AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax or QueryExpressionSyntax);

        bool Same(ISymbol? target, IdentifierNameSyntax syntax) => target != null &&
            SymbolEqualityComparer.Default.Equals(target, model.GetSymbolInfo(syntax, token).Symbol);

        IEnumerable<IdentifierNameSyntax> References(ILocalSymbol variable, BlockSyntax block)
            => block.DescendantNodes().OfType<IdentifierNameSyntax>().Where(n => n.Identifier.ValueText == variable.Name && Same(variable, n));

        bool Initializer(ILocalSymbol variable, out ExpressionSyntax expression, out BlockSyntax scope)
        {
            if (variable.DeclaringSyntaxReferences[0].GetSyntax(token) is VariableDeclaratorSyntax
                { Initializer.Value: { } initializer, Parent.Parent: LocalDeclarationStatementSyntax { Parent: BlockSyntax parent } })
            {
                expression = initializer;
                scope = parent;
                return true;
            }
            expression = null!;
            scope = null!;
            return false;
        }

        bool Serialized(IdentifierNameSyntax use, INamedTypeSymbol payload)
        {
            if (use.Parent is not ArgumentSyntax { Parent.Parent: InvocationExpressionSyntax call } arg ||
                !Bound(call, "System.Text.Json.JsonSerializer", "Serialize") || call.ArgumentList.Arguments[0] != arg ||
                !model.GetConversion(use, token).IsIdentity ||
                model.GetSymbolInfo(call, token).Symbol is not IMethodSymbol { TypeArguments: [var serialized] } method ||
                !SymbolEqualityComparer.Default.Equals(payload, serialized) ||
                !SymbolEqualityComparer.Default.Equals(payload, method.Parameters[0].Type)) return false;
            return call.ArgumentList.Arguments.Count == 1 || call.ArgumentList.Arguments is [_, { Expression: BaseObjectCreationExpressionSyntax options }] &&
                model.GetTypeInfo(options, token).Type is INamedTypeSymbol settings && Framework(settings, "System.Text.Json.JsonSerializerOptions") &&
                (options.ArgumentList == null || options.ArgumentList.Arguments.All(a => model.GetConstantValue(a.Expression, token).HasValue)) &&
                (options.Initializer == null || options.Initializer.Expressions.All(e => e is AssignmentExpressionSyntax
                    { Left: IdentifierNameSyntax, Right: LiteralExpressionSyntax }));
        }

#pragma warning disable RSEXPERIMENTAL002
        bool Bound(InvocationExpressionSyntax call, string type, string method) =>
            model.GetSymbolInfo(call, token).Symbol is IMethodSymbol bound && bound.Name == method &&
            Framework((bound.ReducedFrom ?? bound).ContainingType, type) && model.GetInterceptorMethod(call, token) == null;
#pragma warning restore RSEXPERIMENTAL002
    }

    private static bool Framework(INamedTypeSymbol type, string name) =>
        type.Locations.All(l => l.IsInMetadata) && type.ContainingNamespace.ToDisplayString() + "." + type.Name == name &&
        type.ContainingAssembly.Identity is { PublicKeyToken.Length: 8 } identity &&
        (identity.Name, Convert.ToHexString(identity.PublicKeyToken.AsSpan())) switch
        {
            ("System.Collections" or "System.Linq", "B03F5F7F11D50A3A") => true,
            ("System.Text.Json", "CC7B13FFCD2DDD51") => true,
            ("System.Private.CoreLib", "7CEC85D7BEA7798E") => true,
            _ => false
        };

    private static bool IsList(INamedTypeSymbol type) => type.TypeArguments is [{ SpecialType: SpecialType.System_Object }] &&
        Framework(type, "System.Collections.Generic.List");

    private static bool Scalar(ITypeSymbol type) => type.SpecialType is >= SpecialType.System_Boolean and <= SpecialType.System_Double
        or SpecialType.System_String;

    private static bool Data(ITypeSymbol type, int depth) =>
        Scalar(type) || depth < 8 && type is INamedTypeSymbol { IsAnonymousType: true } record &&
        record.GetMembers().OfType<IPropertySymbol>().All(p => Data(p.Type, depth + 1));
}
