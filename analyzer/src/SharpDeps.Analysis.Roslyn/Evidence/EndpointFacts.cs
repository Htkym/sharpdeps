namespace SharpDeps.Analysis.Roslyn.Evidence;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;
using SharpDeps.Analysis.Core.Identity;
using SharpDeps.Analysis.Roslyn.Symbols;

internal sealed class EndpointFacts(SymbolResolver resolver, SourceDocumentRegistry documents, string profile)
{
    internal void CollectDeclaration(SymbolIndexInput input, ISymbol symbol, SyntaxNode syntax, List<CollectedEvidence> results)
    {
        if (symbol is INamedTypeSymbol type && syntax is TypeDeclarationSyntax { ParameterList: { } parameters })
            foreach (var parameter in type.InstanceConstructors.SelectMany(c => c.Parameters))
                if (parameter.DeclaringSyntaxReferences.FirstOrDefault() is { } reference
                    && reference.SyntaxTree == syntax.SyntaxTree && parameters.Span.Contains(reference.Span))
                    Options(input, type, reference.GetSyntax(), parameter.Type, results);
        if (symbol is IMethodSymbol { MethodKind: MethodKind.Constructor } constructor)
            foreach (var parameter in constructor.Parameters)
                if (parameter.DeclaringSyntaxReferences.FirstOrDefault() is { } reference)
                    Options(input, symbol.ContainingType, reference.GetSyntax(), parameter.Type, results);

        foreach (var attribute in symbol.GetAttributes())
        {
            if (attribute.ApplicationSyntaxReference is not { } reference || reference.SyntaxTree != syntax.SyntaxTree
                || !syntax.Span.Contains(reference.Span)) continue;
            var name = attribute.AttributeClass?.ToDisplayString();
            if (name == "Microsoft.AspNetCore.Components.InjectAttribute" && symbol is IPropertySymbol property)
            {
                Options(input, symbol.ContainingType, syntax, property.Type, results);
                Add(input, symbol.ContainingType, syntax, results, "injects_service", property.Type, hint: property.Name);
                continue;
            }
            if (name == "Microsoft.Extensions.Options.OptionsValidatorAttribute" && symbol is INamedTypeSymbol validator)
                foreach (var contract in validator.AllInterfaces)
                    if (contract is { Name: "IValidateOptions", TypeArguments: [var options] }
                        && contract.ContainingNamespace.ToDisplayString() == "Microsoft.Extensions.Options")
                        Add(input, symbol, reference.GetSyntax(), results, "binds_options", options);
            var template = Template(attribute);
            if (name == "Microsoft.AspNetCore.Components.RouteAttribute" && template is not null)
            {
                Add(input, symbol, reference.GetSyntax(), results, "maps_route", route: Normalize("GET", template), hint: "@page");
                continue;
            }
            if (symbol is not IMethodSymbol || name is not ("Microsoft.AspNetCore.Mvc.HttpGetAttribute"
                or "Microsoft.AspNetCore.Mvc.HttpPostAttribute" or "Microsoft.AspNetCore.Mvc.HttpPutAttribute"
                or "Microsoft.AspNetCore.Mvc.HttpDeleteAttribute" or "Microsoft.AspNetCore.Mvc.HttpPatchAttribute")) continue;
            var verb = attribute.AttributeClass!.Name[4..^9].ToUpperInvariant();
            var controller = symbol.ContainingType.Name;
            if (controller.EndsWith("Controller", StringComparison.OrdinalIgnoreCase)) controller = controller[..^10];
            var prefixes = Routes(symbol.ContainingType).DefaultIfEmpty("");
            var templates = template is null ? Routes(symbol).DefaultIfEmpty("") : [template];
            foreach (var prefix in prefixes)
            foreach (var suffix in templates)
            {
                var route = suffix.StartsWith('/') || suffix.StartsWith("~/", StringComparison.Ordinal)
                    ? suffix.TrimStart('~') : prefix.TrimEnd('/') + "/" + suffix;
                route = route.Replace("[controller]", controller, StringComparison.OrdinalIgnoreCase)
                    .Replace("[action]", symbol.Name, StringComparison.OrdinalIgnoreCase);
                Add(input, symbol, reference.GetSyntax(), results, "maps_route", route: Normalize(verb, route));
            }
        }

        static string? Template(AttributeData attribute) =>
            attribute.ConstructorArguments is [{ Kind: TypedConstantKind.Primitive, Value: string value }, ..] ? value : null;

        static IEnumerable<string> Routes(ISymbol symbol) => symbol.GetAttributes()
            .Where(a => a.AttributeClass?.ToDisplayString() == "Microsoft.AspNetCore.Mvc.RouteAttribute")
            .Select(Template).OfType<string>();
    }

    private void Options(SymbolIndexInput input, INamedTypeSymbol owner, SyntaxNode syntax, ITypeSymbol type,
        List<CollectedEvidence> results)
    {
        if (type is INamedTypeSymbol { Name: "IOptions" or "IOptionsMonitor" or "IOptionsSnapshot", TypeArguments: [var options] }
            && type.ContainingNamespace.ToDisplayString() == "Microsoft.Extensions.Options")
            Add(input, owner, syntax, results, "binds_options", options);
    }

    internal void CollectInvocation(SemanticModel model, IInvocationOperation call, SymbolIndexInput input, ISymbol? owner,
        List<CollectedEvidence> results, CancellationToken token)
    {
        var method = call.TargetMethod;
        switch (method.Name)
        {
            case "Configure" or "BindConfiguration"
                when method.ContainingNamespace.ToDisplayString() == "Microsoft.Extensions.DependencyInjection"
                    && method.TypeArguments is [var options]:
                var section = method.Name == "BindConfiguration"
                    ? call.Arguments.FirstOrDefault(a => a.Parameter?.Name == "configSectionPath")?.Value
                    : call.Arguments.Select(a => Unwrap(a.Value)).OfType<IInvocationOperation>()
                        .FirstOrDefault(a => a.TargetMethod.Name == "GetSection"
                            && a.TargetMethod.ContainingNamespace.ToDisplayString() == "Microsoft.Extensions.Configuration")
                        ?.Arguments.FirstOrDefault()?.Value;
                if (section?.ConstantValue.Value is string) Add(input, owner, section.Syntax, results, "binds_options", options);
                break;
            case "OpenComponent" when method.ContainingType.ToDisplayString() == "Microsoft.AspNetCore.Components.Rendering.RenderTreeBuilder":
                var child = method.TypeArguments.FirstOrDefault()
                    ?? call.Arguments.Select(a => a.Value).OfType<ITypeOfOperation>().FirstOrDefault()?.TypeOperand;
                if (child is not null)
                    Add(input, owner?.ContainingType, call.Syntax, results, "renders_component", child, hint: "<" + child.Name);
                break;
            case "MapGet" or "MapPost" or "MapPut" or "MapDelete" or "MapPatch" or "MapHub"
                when method.ContainingNamespace.ToDisplayString() == "Microsoft.AspNetCore.Builder":
                if (Pattern(call) is not { } pattern || Group(model, call, token, 0) is not { } prefix) return;
                ISymbol? target = method.Name == "MapHub" ? method.TypeArguments.FirstOrDefault()
                    : call.Arguments.Select(a => a.Value).OfType<IDelegateCreationOperation>()
                        .Select(d => d.Target).OfType<IMethodReferenceOperation>().FirstOrDefault()?.Method;
                var verb = method.Name[3..].ToUpperInvariant();
                Add(input, target ?? owner, call.Syntax, results, "maps_route", route: Normalize(verb, prefix + "/" + pattern.Trim('/')));
                break;
            case "GetAsync" or "PostAsync" or "PutAsync" or "DeleteAsync" or "PatchAsync" or "GetFromJsonAsync"
                or "PostAsJsonAsync" or "PutAsJsonAsync" or "PatchAsJsonAsync"
                when method.ContainingType.ToDisplayString() is "System.Net.Http.HttpClient" or "System.Net.Http.Json.HttpClientJsonExtensions":
                var argument = call.Arguments.FirstOrDefault(a => a.Parameter?.Name == "requestUri")?.Value;
                var path = argument?.ConstantValue.Value as string;
                if (path is null && argument is IInterpolatedStringOperation interpolated)
                {
                    if (interpolated.Parts.FirstOrDefault() is not IInterpolatedStringTextOperation) return;
                    path = string.Concat(interpolated.Parts.Select(p =>
                        p is IInterpolatedStringTextOperation part ? part.Text.ConstantValue.Value as string : "{}"));
                }
                if (string.IsNullOrEmpty(path) || path.Contains("://", StringComparison.Ordinal)) return;
                var http = method.Name.StartsWith("Delete", StringComparison.Ordinal) ? "DELETE"
                    : method.Name.StartsWith("Patch", StringComparison.Ordinal) ? "PATCH"
                    : method.Name.StartsWith("Post", StringComparison.Ordinal) ? "POST" : method.Name[..3].ToUpperInvariant();
                Add(input, owner, call.Syntax, results, "calls_endpoint", route: Normalize(http, path.Split('?', '#')[0]));
                break;
        }
    }

    internal void Add(SymbolIndexInput input, ISymbol? owner, SyntaxNode site, List<CollectedEvidence> results,
        string kind, ITypeSymbol? target = null, string? route = null, string? hint = null)
    {
        var key = input.VariantId;
        if (resolver.ResolveTypeId(owner as INamedTypeSymbol ?? owner?.ContainingType, key) is not { } sourceId
            || (route ?? resolver.ResolveTypeId(target, key)) is not { } targetId
            || target is not null && resolver.IsExternal(target, key)
            || documents.ResolveTreeDocument(key, site.SyntaxTree) is not { } document) return;
        var member = owner is IMethodSymbol { IsImplicitlyDeclared: true, Name: "<Main>$" } ? null
            : resolver.ResolveCanonicalMemberId(owner, key);
        var mapped = documents.RazorLocation(site.SyntaxTree, site.Span, hint ?? owner?.Name);
        if (mapped is not null) document = documents.RazorDocument(mapped);
        var line = site.GetLocation().GetLineSpan();
        var span = mapped?.ToPhysicalSpan() ?? new(site.Span.Start, site.Span.Length, line.StartLinePosition.Line,
            line.StartLinePosition.Character, line.EndLinePosition.Line, line.EndLinePosition.Character);
        var relation = Identity.RelationId("symbolResolved", member ?? sourceId, targetId, profile);
        var id = Identity.EvidenceId(relation, kind, document.Id, $"{span.Start}:{span.Length}");
        results.Add(new(new(id, relation, sourceId, targetId, sourceId, member, targetId, null, kind,
            document.Origin, document.Id, span, null, document.ContentHash, "resolved", false, null),
            key, null, null, null, false, member, Producer: "roslyn-endpoint", Route: route));
    }

    private static IOperation Unwrap(IOperation value)
    {
        while (value is IConversionOperation conversion) value = conversion.Operand;
        return value;
    }

    private static string Normalize(string verb, string path) => $"{verb} /{path.Trim('/')}";

    private static string? Pattern(IInvocationOperation call)
        => call.Arguments.FirstOrDefault(a => a.Parameter?.Name is "pattern" or "prefix")?.Value.ConstantValue.Value as string;

    private static string? Group(SemanticModel model, IInvocationOperation call, CancellationToken token, int depth)
    {
        if (depth > 16) return null;
        var receiver = call.Instance ?? call.Arguments.FirstOrDefault(a => a.Parameter?.Ordinal == 0)?.Value;
        while (receiver is IConversionOperation conversion) receiver = conversion.Operand;
        if (receiver is ILocalReferenceOperation local
            && local.Local.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax(token) is VariableDeclaratorSyntax
                { Initializer.Value: { } expression } && expression.SyntaxTree == model.SyntaxTree)
            receiver = model.GetOperation(expression, token);
        if (receiver is not IInvocationOperation { TargetMethod.Name: "MapGroup" } group)
            return receiver?.Type?.Name == "RouteGroupBuilder" ? null : "";
        return Pattern(group) is { } segment && Group(model, group, token, depth + 1) is { } parent
            ? parent + "/" + segment.Trim('/') : null;
    }
}
