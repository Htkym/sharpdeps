namespace SharpDeps.Analysis.Roslyn.Symbols;

public sealed record SymbolDeclarationLocation(
    string DocumentId,
    string RelativePath,
    int Start,
    int Length,
    int StartLine,
    int StartCharacter,
    int EndLine,
    int EndCharacter)
{
    public PhysicalSpan ToPhysicalSpan()
        => new(Start, Length, StartLine, StartCharacter, EndLine, EndCharacter);
}

public sealed record IndexedNamespace(
    string Id,
    string ProjectVariantId,
    string Name);

public sealed record IndexedType(
    string Id,
    string ProjectVariantId,
    string? NamespaceId,
    string? ContainingTypeId,
    string Name,
    string FullName,
    string? DocumentationId,
    string Kind,
    string Accessibility,
    bool IsPartial,
    int Arity,
    IReadOnlyList<SymbolDeclarationLocation> Declarations,
    string? AssemblyIdentity,
    string SymbolKey,
    string? Outline = null);

public sealed record IndexedMember(
    string Id,
    string ProjectVariantId,
    string TypeId,
    string Kind,
    string Name,
    string Accessibility,
    string? DocumentationId,
    int Arity,
    string Signature,
    IReadOnlyList<SymbolDeclarationLocation> Declarations,
    string? HarnessSignature = null,
    IReadOnlyList<SymbolDeclarationLocation>? HarnessDeclarations = null);

public sealed record SymbolIndex(
    IReadOnlyList<IndexedNamespace> Namespaces,
    IReadOnlyList<IndexedType> Types,
    IReadOnlyList<IndexedMember> Members,
    IReadOnlyList<SourceDocument> Documents);

/// <summary>One project variant and the compilation that represents it.</summary>
public sealed record SymbolIndexInput(string VariantId, string ProjectName, Compilation Compilation)
{
    internal SyntaxTree[] EvidenceTrees(SourceDocumentRegistry documents)
    {
        var trees = Compilation.SyntaxTrees.ToArray();
        var first = trees.Length;
        while (first > 0 && documents.IsGeneratedTree(VariantId, trees[first - 1])) first--;
        trees.AsSpan(first).Sort(static (left, right) => string.CompareOrdinal(left.FilePath, right.FilePath));
        return trees;
    }
}

public static class SymbolIndexBuilder
{
    /// <summary>
    /// Canonical type display for keys and signatures: fully qualified CLR names, so
    /// "int" and "System.Int32" can never produce two different keys.
    /// </summary>
    public static readonly SymbolDisplayFormat DisplayFormat =
        SymbolDisplayFormat.FullyQualifiedFormat.WithMiscellaneousOptions(
            SymbolDisplayMiscellaneousOptions.EscapeKeywordIdentifiers);

    /// <summary>
    /// Builds the index. The document registry is shared with the evidence collectors
    /// so a file has exactly one document id per analysis.
    /// </summary>
    public static SymbolIndex Build(
        string rootId,
        string rootDirectory,
        IReadOnlyList<SymbolIndexInput> inputs,
        CancellationToken cancellationToken = default)
        => Build(new SourceDocumentRegistry(rootId, rootDirectory), inputs, cancellationToken);

    public static SymbolIndex Build(
        SourceDocumentRegistry documents,
        IReadOnlyList<SymbolIndexInput> inputs,
        CancellationToken cancellationToken = default)
        => Build(documents, inputs, null, cancellationToken);

    internal static SymbolIndex Build(SourceDocumentRegistry documents, IReadOnlyList<SymbolIndexInput> inputs,
        INamedTypeSymbol? selected, CancellationToken cancellationToken, IReadOnlySet<string>? selectedPaths = null)
    {
        var namespaces = new Dictionary<string, IndexedNamespace>();
        var types = new List<IndexedType>();
        var members = new List<IndexedMember>();
        foreach (var input in inputs)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var variant = input.VariantId;
            foreach (var type in selected is null ? EnumerateTypes(input.Compilation.Assembly.GlobalNamespace) : [selected])
            {
                if (selectedPaths != null && !type.DeclaringSyntaxReferences.Any(r => selectedPaths.Contains(r.SyntaxTree.FilePath)))
                    continue;
                if ((type.IsImplicitlyDeclared || IsCompilerGenerated(type) &&
                    !type.DeclaringSyntaxReferences.Any(r => documents.IsCapturedTree(variant, r.SyntaxTree))) &&
                    !IsTopLevelEntryPoint(type)) continue;

                var ns = NamespaceOf(type);
                var namespaceId = ns.Length == 0 ? null : Identity.NamespaceId(variant, ns);
                if (namespaceId != null) namespaces.TryAdd(namespaceId, new(namespaceId, variant, ns));

                var documentation = type.GetDocumentationCommentId();
                var key = TypeKeyOf(type, documentation);
                var id = Identity.TypeId(variant, key);
                var parent = type.ContainingType is { } outer ? Identity.TypeId(variant, TypeKeyOf(outer)) : null;
                var (declarations, _) = Declarations(type, documents, variant, cancellationToken);
                types.Add(new(id, variant, namespaceId, parent, type.Name, FullNameOf(type), documentation,
                    KindOf(type), AccessibilityOf(type), IsPartial(type), type.Arity, declarations,
                    type.ContainingAssembly?.Identity.ToString(), key, SymbolOutlineExtractor.Extract(type, declarations, cancellationToken)));

                var extensions = type.GetTypeMembers().Where(t => t.IsExtension).SelectMany(t => t.GetMembers());
                foreach (var member in type.GetMembers().Concat(extensions).Concat(LocalFunctions(type, input.Compilation, cancellationToken)))
                {
                    if (member is INamedTypeSymbol or IMethodSymbol
                        { MethodKind: MethodKind.PropertyGet or MethodKind.PropertySet or MethodKind.EventAdd or MethodKind.EventRemove })
                        continue;

                    var declaration = member;
                    if (member.IsImplicitlyDeclared)
                    {
                        if (member is IFieldSymbol { AssociatedSymbol: IPropertySymbol property })
                        {
                            if (!property.DeclaringSyntaxReferences.Any(r => r.GetSyntax(cancellationToken) is PropertyDeclarationSyntax p &&
                                p.DescendantNodes().Any(n => n is FieldExpressionSyntax))) continue;
                            declaration = property;
                        }
                        else if (type.IsUnion && member is IMethodSymbol { MethodKind: MethodKind.Constructor, Parameters.Length: > 0 })
                            declaration = type;
                        else if (member is not IMethodSymbol { MethodKind: MethodKind.DelegateInvoke }
                            && !(type.IsUnion && member is IPropertySymbol)
                            && !(type.IsRecord && member is IMethodSymbol { MethodKind: MethodKind.Ordinary,
                                DeclaredAccessibility: Accessibility.Public, CanBeReferencedByName: true })) continue;
                    }

                    var (sites, projected) = Declarations(declaration, documents, variant, cancellationToken);
                    if (sites.Length == 0) continue;
                    var memberKey = MemberKey(member, type, out var documentationId);
                    var normalized = SymbolResolver.NormalizeHarnessMember(member)!;
                    var local = member is IMethodSymbol { MethodKind: MethodKind.LocalFunction };
                    var signature = local ? memberKey : ReferenceEquals(normalized, member)
                        ? SymbolResolver.HarnessSignatureOf(member, documentationId)
                        : SymbolResolver.HarnessSignatureOf(normalized);
                    members.Add(new(Identity.MemberId(variant, memberKey), variant, id, MemberKindOf(member),
                        local ? $"{normalized.Name}.{member.Name}" : member.Name, AccessibilityOf(member), documentationId,
                        (member as IMethodSymbol)?.Arity ?? 0, MemberSignatureOf(member), sites, signature, projected));
                }
            }
        }

        return new(namespaces.Values.OrderBy(n => n.ProjectVariantId, StringComparer.Ordinal)
                .ThenBy(n => n.Name, StringComparer.Ordinal).ToArray(),
            types.OrderBy(t => t.Id, StringComparer.Ordinal).ToArray(),
            members.OrderBy(m => m.Id, StringComparer.Ordinal).ToArray(), documents.Documents);
    }

    /// <summary>Stable declaration key: documentation id first, structural key second.</summary>
    public static string TypeKeyOf(INamedTypeSymbol type) => TypeKeyOf(type, type.GetDocumentationCommentId());

    internal static string TypeKeyOf(INamedTypeSymbol type, string? documentationId)
    {
        var ownerType = SymbolResolver.OwningReportType(type);
        var keyDocumentation = ReferenceEquals(type, ownerType) ? documentationId : ownerType.GetDocumentationCommentId();
        type = ownerType;
        var fallback = string.IsNullOrWhiteSpace(keyDocumentation);
        var key = Identity.TypeKey(keyDocumentation, fallback ? NamespaceOf(type) : null,
            fallback ? ContainingTypeNames(type) : null, type.Name, type.Arity);
        return WithFileScope(type, key);
    }

    private static string WithFileScope(INamedTypeSymbol type, string key)
    {
        for (var owner = type; owner is not null; owner = owner.ContainingType)
        {
            if (owner.IsFileLocal)
            {
                var file = owner.DeclaringSyntaxReferences.FirstOrDefault()?.SyntaxTree.FilePath;
                return key + "|file:" + Identity.NormalizeRelativePath(file ?? owner.MetadataName);
            }
        }
        return key;
    }

    private static IEnumerable<ISymbol> LocalFunctions(INamedTypeSymbol type, Compilation compilation, CancellationToken token)
    {
        foreach (var part in type.DeclaringSyntaxReferences)
        {
            var syntax = part.GetSyntax(token);
            if (syntax is TypeDeclarationSyntax declaration && !declaration.ContainsDiagnostics &&
                declaration.OpenBraceToken.IsKind(SyntaxKind.OpenBraceToken) &&
                part.SyntaxTree.TryGetText(out var text) && text.Length <= 32 * 1024 &&
                text.ToString().AsSpan(syntax.SpanStart, syntax.Span.Length).Count('{') == 1) continue;
            SemanticModel? model = null;
            foreach (var node in syntax.DescendantNodes(n => n == syntax || n is not BaseTypeDeclarationSyntax))
            {
                if (node is not LocalFunctionStatementSyntax local) continue;
                model ??= compilation.GetSemanticModel(part.SyntaxTree);
                if (model.GetDeclaredSymbol(local, token) is { } method) yield return method;
            }
        }
    }

    private static IReadOnlyList<string> ContainingTypeNames(INamedTypeSymbol type)
    {
        var names = new List<string>();
        for (var outer = type.ContainingType; outer is not null; outer = outer.ContainingType)
        {
            names.Insert(0, outer.Name);
        }

        return names;
    }

    internal static IEnumerable<INamedTypeSymbol> EnumerateTypes(INamespaceOrTypeSymbol root)
    {
        if (root is INamespaceSymbol ns)
            foreach (var child in ns.GetNamespaceMembers().OrderBy(n => n.Name, StringComparer.Ordinal))
                foreach (var nested in EnumerateTypes(child)) yield return nested;

        foreach (var type in root.GetTypeMembers().OrderBy(t => t.Name, StringComparer.Ordinal))
        {
            if (root is INamedTypeSymbol && type.IsExtension) continue;
            yield return type;
            foreach (var nested in EnumerateTypes(type)) yield return nested;
        }
    }

    private static (SymbolDeclarationLocation[] Declared, SymbolDeclarationLocation[] Projected) Declarations(
        ISymbol symbol, SourceDocumentRegistry documents, string variant, CancellationToken token)
    {
        var locations = new List<SymbolDeclarationLocation>();
        List<SymbolDeclarationLocation>? fields = symbol is IFieldSymbol or IEventSymbol ? [] : null;
        foreach (var syntax in symbol.DeclaringSyntaxReferences) Collect(syntax);
        var declared = Ordered(locations);
        if (fields != null) return (declared, Ordered(fields));
        if (symbol is not IMethodSymbol { PartialImplementationPart: { } part }) return (declared, declared);

        foreach (var syntax in part.DeclaringSyntaxReferences) Collect(syntax);
        return (declared, Ordered(locations.Distinct()));

        void Collect(SyntaxReference syntax)
        {
            token.ThrowIfCancellationRequested();
            var tree = syntax.SyntaxTree;
            if (documents.ResolveTreeDocument(variant, tree) is not { } document) return;
            Add(locations, syntax.Span);
            if (fields != null)
                Add(fields, syntax.GetSyntax(token) is VariableDeclaratorSyntax
                    { Parent: VariableDeclarationSyntax { Parent: BaseFieldDeclarationSyntax field } } ? field.Span : syntax.Span);

            void Add(List<SymbolDeclarationLocation> target, TextSpan span)
            {
                if (documents.RazorLocation(tree, span, symbol is INamedTypeSymbol ? null : symbol.Name) is { } razor)
                    target.Add(razor.Location);
                var lines = tree.GetLineSpan(span, token);
                target.Add(new(document.Id, document.RelativePath, span.Start, span.Length,
                    lines.StartLinePosition.Line, lines.StartLinePosition.Character,
                    lines.EndLinePosition.Line, lines.EndLinePosition.Character));
            }
        }

        static SymbolDeclarationLocation[] Ordered(IEnumerable<SymbolDeclarationLocation> sites) =>
            sites.OrderBy(s => s.DocumentId, StringComparer.Ordinal).ThenBy(s => s.Start).ToArray();
    }

    /// <summary>The compiler-generated type that owns top-level statements.</summary>
    internal static bool IsTopLevelEntryPoint(INamedTypeSymbol type)
        => type.GetMembers().OfType<IMethodSymbol>()
            .Any(method => method.Name is "<Main>$" && method.IsImplicitlyDeclared);

    private static bool IsCompilerGenerated(INamedTypeSymbol type)
        => type.Name.StartsWith('<')
            || type.Name.Contains("AnonymousType", StringComparison.Ordinal)
            || type.GetAttributes().Any(attribute =>
                attribute.AttributeClass?.Name is "CompilerGeneratedAttribute" or "GeneratedCodeAttribute");

    /// <summary>Partial declarations merge into one type with several locations.</summary>
    private static bool IsPartial(INamedTypeSymbol type)
        => type.DeclaringSyntaxReferences.Any(r =>
            r.GetSyntax() is TypeDeclarationSyntax declaration && declaration.Modifiers.Any(SyntaxKind.PartialKeyword));

    private static string NamespaceOf(INamedTypeSymbol type)
        => type.ContainingNamespace is { IsGlobalNamespace: false } ns ? ns.ToDisplayString() : string.Empty;

    private static string FullNameOf(INamedTypeSymbol type)
        => type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat
            .WithGlobalNamespaceStyle(SymbolDisplayGlobalNamespaceStyle.Omitted));

    private static string KindOf(INamedTypeSymbol type) => type switch
    {
        { TypeKind: TypeKind.Interface } => "interface",
        { TypeKind: TypeKind.Enum } => "enum",
        { TypeKind: TypeKind.Delegate } => "delegate",
        { IsUnion: true } => "union",
        { TypeKind: TypeKind.Struct } => type.IsRecord ? "record" : "struct",
        { TypeKind: TypeKind.Class } => type.IsRecord ? "record" : "class",
        _ => "unknown"
    };

    private static string AccessibilityOf(ISymbol symbol) => symbol is INamedTypeSymbol { IsFileLocal: true }
        ? "file" : symbol.DeclaredAccessibility switch
        {
            Accessibility.Public => "public",
            Accessibility.Internal => "internal",
            Accessibility.Protected or Accessibility.ProtectedOrInternal => "protected",
            Accessibility.Private or Accessibility.ProtectedAndInternal => "private",
            _ => "unknown"
        };

    internal static string MemberKey(ISymbol member, INamedTypeSymbol type, out string? documentationId)
    {
        if (member is IMethodSymbol { MethodKind: MethodKind.LocalFunction } local &&
            local.DeclaringSyntaxReferences.FirstOrDefault() is { } reference)
        {
            documentationId = null;
            var owner = SymbolResolver.NormalizeHarnessMember(local)!;
            var localKey = new StringBuilder("local:").Append(TypeKeyOf(type)).Append('|')
                .Append(owner.GetDocumentationCommentId() ?? owner.Name).Append('|').Append(local.Name);
            for (var node = reference.GetSyntax(); node.Parent != null &&
                node is not (MemberDeclarationSyntax and not GlobalStatementSyntax); node = node.Parent)
                localKey.Append('/').Append(node.Parent.ChildNodes().TakeWhile(sibling => sibling != node).Count());
            return localKey.ToString();
        }
        documentationId = member.GetDocumentationCommentId();
        var fallback = string.IsNullOrWhiteSpace(documentationId);
        var key = Identity.MemberKey(documentationId, fallback ? TypeKeyOf(type) : string.Empty, member.Name,
            fallback && member is IMethodSymbol method ? ParameterTypeKeys(method) : null);
        return fallback ? key : WithFileScope(type, key);
    }

    internal static string MemberKindOf(ISymbol member) => member switch
    {
        IMethodSymbol { MethodKind: MethodKind.Constructor or MethodKind.StaticConstructor } => "constructor",
        IMethodSymbol => "method",
        IPropertySymbol => "property",
        IFieldSymbol => "field",
        IEventSymbol => "event",
        _ => "other"
    };

    /// <summary>
    /// Parameter types in the same fully qualified format the member key hashes, so
    /// the key and the display string never disagree.
    /// </summary>
    public static string[] ParameterTypeKeys(IMethodSymbol method)
        => method.Parameters
            .Select(parameter => parameter.Type.ToDisplayString(DisplayFormat))
            .ToArray();

    internal const SymbolDisplayMemberOptions SignatureMembers = SymbolDisplayMemberOptions.IncludeContainingType
        | SymbolDisplayMemberOptions.IncludeType | SymbolDisplayMemberOptions.IncludeParameters | SymbolDisplayMemberOptions.IncludeRef;
    internal const SymbolDisplayParameterOptions SignatureParameters = SymbolDisplayParameterOptions.IncludeType
        | SymbolDisplayParameterOptions.IncludeParamsRefOut;
    private static readonly SymbolDisplayFormat ParameterFormat = DisplayFormat.WithParameterOptions(SignatureParameters);

    internal static string MemberSignatureOf(ISymbol member) => member switch
    {
        IMethodSymbol method =>
            (method.Arity == 0 ? "" : $"`{method.Arity}")
            + $"({string.Join(", ", method.Parameters.Select(p => p.ToDisplayString(ParameterFormat)))})"
            + $" -> {method.ReturnType.ToDisplayString(DisplayFormat)}",
        IPropertySymbol property => property.Type.ToDisplayString(DisplayFormat),
        IFieldSymbol field => field.Type.ToDisplayString(DisplayFormat),
        IEventSymbol @event => @event.Type.ToDisplayString(DisplayFormat),
        _ => string.Empty
    };
}
