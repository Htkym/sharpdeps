namespace SharpDeps.Analysis.Roslyn.Evidence;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;
using SharpDeps.Analysis.Core.Identity;
using SharpDeps.Analysis.Roslyn.Symbols;

internal sealed class EndpointFacts(SymbolResolver resolver, SourceDocumentRegistry documents, string profile)
{
    private const string Builder = "Microsoft.AspNetCore.Components.Rendering.RenderTreeBuilder";
    private const string Components = "Microsoft.AspNetCore.Components";
    private const string SignalR = "Microsoft.AspNetCore.SignalR";
    private const string Ef = "Microsoft.EntityFrameworkCore";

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

        if (symbol is INamedTypeSymbol declared)
        {
            foreach (var contract in declared.Interfaces)
                if (contract is { Name: "IEntityTypeConfiguration", TypeArguments: [var entity] }
                    && contract.ContainingNamespace.ToDisplayString() == Ef)
                    Add(input, symbol, syntax, results, "persists_entity", entity);
            if (Base(declared, "Hub", SignalR) is { } hub)
            {
                Methods(declared, "invoke:");
                if (hub.TypeArguments is [INamedTypeSymbol client])
                {
                    Methods(client, "on:");
                    foreach (var parent in client.AllInterfaces) Methods(parent, "on:");
                }
            }
        }
        if (symbol is IPropertySymbol { Type: INamedTypeSymbol { Name: "DbSet", TypeArguments: [var row] } set }
            && set.ContainingNamespace.ToDisplayString() == Ef && Base(symbol.ContainingType, "DbContext", Ef) is not null)
            Add(input, symbol.ContainingType, syntax, results, "persists_entity", row);

        void Methods(INamedTypeSymbol owner, string direction)
        {
            foreach (var method in owner.GetMembers().OfType<IMethodSymbol>())
            {
                if (method.MethodKind != MethodKind.Ordinary || method.IsStatic || method.DeclaredAccessibility != Accessibility.Public) continue;
                var alias = method.GetAttributes().FirstOrDefault(a => a.AttributeClass?.ToDisplayString() == SignalR + ".HubMethodNameAttribute");
                Add(input, method, syntax, results, "hub_method", route: direction + (alias is null ? method.Name : Template(alias) ?? method.Name));
            }
        }

        foreach (var attribute in symbol.GetAttributes())
        {
            if (attribute.ApplicationSyntaxReference is not { } reference || reference.SyntaxTree != syntax.SyntaxTree
                || !syntax.Span.Contains(reference.Span)) continue;
            var name = attribute.AttributeClass?.ToDisplayString();
            if (name == "System.Text.Json.Serialization.JsonDerivedTypeAttribute"
                && attribute.ConstructorArguments is [{ Value: INamedTypeSymbol derived }, ..])
                Add(input, symbol, reference.GetSyntax(), results, "serializes_polymorphic", derived);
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

    private static INamedTypeSymbol? Base(INamedTypeSymbol type, string name, string ns)
    {
        for (var current = type.BaseType; current is not null; current = current.BaseType)
            if (current.Name == name && current.ContainingNamespace.ToDisplayString() == ns) return current;
        return null;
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
        if (method.IsGenericMethod && (method.Name != "OpenComponent" || method.ContainingType.ToDisplayString() != Builder))
            for (var i = 0; i < method.Arity; i++)
                if (method.TypeParameters[i].ConstraintTypes.Any(IsComponent))
                    Add(input, owner, call.Syntax, results, "renders_component", method.TypeArguments[i]);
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
            case "InvokeAsync" or "InvokeVoidAsync" when method.ContainingNamespace.ToDisplayString() == "Microsoft.JSInterop"
                && method.ContainingType.Name is "IJSRuntime" or "JSRuntimeExtensions" or "IJSObjectReference" or "JSObjectReferenceExtensions":
                if (JavaScript(call, model, token) is { } script)
                    Add(input, owner, call.Syntax, results, "calls_js", route: script);
                break;
            case "InvokeAsync" or "On" when method.ContainingType.Name is "HubConnection" or "HubConnectionExtensions"
                && method.ContainingNamespace.ToDisplayString() == SignalR + ".Client":
                if (call.Arguments.FirstOrDefault(a => a.Parameter?.Name == "methodName")?.Value.ConstantValue.Value is string name)
                    Add(input, owner, call.Syntax, results, "calls_endpoint", route: (method.Name == "On" ? "on:" : "invoke:") + name);
                break;
            case "NavigateTo" when method.ContainingType.ToDisplayString() == Components + ".NavigationManager":
                Navigate(owner, call.Arguments.FirstOrDefault(a => a.Parameter?.Ordinal == 0)?.Value, null);
                break;
            case "AddAttribute" or "AddComponentParameter" when method.ContainingType.ToDisplayString() == Builder
                && call.Arguments is [_, { Value.ConstantValue.Value: string attribute }, { Value: var value }]:
                if (attribute == "Type" && Unwrap(value) is ITypeOfOperation component && Opened(call) == "DynamicComponent")
                    Add(input, owner?.ContainingType, call.Syntax, results, "renders_component", component.TypeOperand, hint: "<DynamicComponent");
                if (attribute.Equals("href", StringComparison.OrdinalIgnoreCase) && Opened(call) is ("NavLink" or "MudNavLink") and var link)
                    Navigate(owner?.ContainingType, value, "<" + link);
                break;
            case "OpenComponent" when method.ContainingType.ToDisplayString() == Builder:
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
            case "AddHttpClient" or "ConfigureHttpClient" when method.ContainingNamespace.ToDisplayString() == "Microsoft.Extensions.DependencyInjection":
                if ((method.Name == "AddHttpClient" ? method : (call.Arguments.FirstOrDefault()?.Value as IInvocationOperation)?.TargetMethod)
                    is not { Name: "AddHttpClient", TypeArguments: [.., var client] }) break;
                foreach (var argument in call.Arguments)
                {
                    if (argument.Value is not IDelegateCreationOperation { Target: IAnonymousFunctionOperation lambda }) continue;
                    foreach (var assignment in lambda.Body.Descendants().OfType<ISimpleAssignmentOperation>())
                        if (assignment.Target is IPropertyReferenceOperation
                            { Property.Name: "BaseAddress", Instance: IParameterReferenceOperation receiver } property
                            && SymbolEqualityComparer.Default.Equals(receiver.Parameter.ContainingSymbol, lambda.Symbol)
                            && property.Property.ContainingType.ToDisplayString() == "System.Net.Http.HttpClient"
                            && assignment.Value is IObjectCreationOperation { Arguments: [{ Value.ConstantValue.Value: string address }, ..] }
                            && Uri.TryCreate(address, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https")
                            Add(input, client, assignment.Syntax, results, "http_base", route: uri.AbsolutePath[..(uri.AbsolutePath.LastIndexOf('/') + 1)]);
                }
                break;
            case "GetAsync" or "PostAsync" or "PutAsync" or "DeleteAsync" or "PatchAsync" or "GetFromJsonAsync"
                or "PostAsJsonAsync" or "PutAsJsonAsync" or "PatchAsJsonAsync"
                when method.ContainingType.ToDisplayString() is "System.Net.Http.HttpClient" or "System.Net.Http.Json.HttpClientJsonExtensions":
                if (PathOf(call.Arguments.FirstOrDefault(a => a.Parameter?.Name == "requestUri")?.Value) is not { } path) return;
                var http = method.Name.StartsWith("Delete", StringComparison.Ordinal) ? "DELETE"
                    : method.Name.StartsWith("Patch", StringComparison.Ordinal) ? "PATCH"
                    : method.Name.StartsWith("Post", StringComparison.Ordinal) ? "POST" : method.Name[..3].ToUpperInvariant();
                Add(input, owner, call.Syntax, results, path.StartsWith('/') ? "calls_endpoint" : "calls_relative", route: Normalize(http, path));
                break;
        }

        void Navigate(ISymbol? source, IOperation? uri, string? hint)
        {
            if (PathOf(uri) is { } target)
                Add(input, source, call.Syntax, results, "calls_endpoint", route: Normalize("GET", target), hint: hint);
        }
    }

    private static string? JavaScript(IInvocationOperation call, SemanticModel model, CancellationToken token)
    {
        if (Identifier(call) is not { Length: > 0 } name) return null;
        if (name == "import") return Import(call);
        var receiver = call.Instance ?? call.Arguments.FirstOrDefault()?.Value;
        if (receiver is not null && Unwrap(receiver) is ILocalReferenceOperation local
            && local.Local.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax(token) is VariableDeclaratorSyntax { Initializer.Value: { } expression }
            && model.GetOperation(expression, token) is IAwaitOperation { Operation: IInvocationOperation import }
            && Identifier(import) == "import")
            return Import(import) is { } path ? path + "#" + name : null;
        return name.StartsWith("window.", StringComparison.Ordinal) ? name[7..] :
            name.StartsWith("globalThis.", StringComparison.Ordinal) ? name[11..] : name;

        static string? Identifier(IInvocationOperation invocation) =>
            invocation.Arguments.FirstOrDefault(a => a.Parameter?.Name == "identifier")?.Value.ConstantValue.Value as string;

        static string? Import(IInvocationOperation invocation)
        {
            var args = invocation.Arguments.FirstOrDefault(a => a.Parameter?.Name == "args")?.Value;
            if (args is not IArrayCreationOperation { Initializer.ElementValues: [var first, ..] }
                || Unwrap(first).ConstantValue.Value is not string uri) return null;
            var path = uri.Split('?', '#')[0];
            if (path.StartsWith("//", StringComparison.Ordinal) || path.Contains(':')) return null;
            return path.StartsWith("./", StringComparison.Ordinal) ? path[2..] : path.TrimStart('/');
        }
    }

    private static bool IsComponent(ITypeSymbol type) =>
        type.Name == "IComponent" && type.ContainingNamespace.ToDisplayString() == Components;

    private static string? Opened(IInvocationOperation call)
    {
        if (call.Parent is not IExpressionStatementOperation { Parent: IBlockOperation block } statement) return null;
        for (var i = block.Operations.IndexOf(statement) - 1; i >= 0; i--)
            if (block.Operations[i] is IExpressionStatementOperation { Operation: IInvocationOperation prior }
                && prior.TargetMethod.Name is "OpenComponent" or "CloseComponent" or "OpenElement" or "CloseElement"
                && prior.Instance?.Syntax.IsEquivalentTo(call.Instance?.Syntax) == true)
                return prior.TargetMethod.Name == "OpenComponent" ? prior.TargetMethod.TypeArguments.FirstOrDefault()?.Name : null;
        return null;
    }

    private static string? PathOf(IOperation? uri)
    {
        if (uri is null) return null;
        var path = Fold(Unwrap(uri));
        if (string.IsNullOrEmpty(path) || path.StartsWith("{}", StringComparison.Ordinal)
            || path.Contains("://", StringComparison.Ordinal) || path.StartsWith("//", StringComparison.Ordinal)) return null;
        var end = path.IndexOfAny(['?', '#']);
        return end < 0 ? path : path[..end];

        static string Fold(IOperation value) => value switch
        {
            { ConstantValue.Value: string text } => text,
            IInterpolatedStringOperation interpolated => string.Concat(interpolated.Parts.Select(Fold)),
            IInterpolatedStringTextOperation text => Fold(text.Text),
            IInterpolationOperation part => Fold(part.Expression),
            IBinaryOperation { OperatorKind: BinaryOperatorKind.Add } sum => Fold(sum.LeftOperand) + Fold(sum.RightOperand),
            _ => "{}"
        };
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
        return value is IInvocationOperation { TargetMethod.Name: "TypeCheck", Arguments: [var arg] } check
            && check.TargetMethod.ContainingNamespace.ToDisplayString() == "Microsoft.AspNetCore.Components.CompilerServices"
            ? Unwrap(arg.Value) : value;
    }

    private static string Normalize(string verb, string path) => $"{verb} /{path.Trim('/')}";

    private static string? Pattern(IInvocationOperation call)
        => call.Arguments.FirstOrDefault(a => a.Parameter?.Name is "pattern" or "prefix")?.Value.ConstantValue.Value as string;

    private static string? Group(SemanticModel model, IInvocationOperation call, CancellationToken token, int depth)
    {
        if (depth > 16) return null;
        var receiver = call.Instance ?? call.Arguments.FirstOrDefault(a => a.Parameter?.Ordinal == 0)?.Value;
        if (receiver is not null) receiver = Unwrap(receiver);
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
