namespace SharpDeps.Analysis.Roslyn.Symbols;

using SharpDeps.Analysis.Roslyn.Evidence;

public static class PublicApiHashBuilder
{
    internal static readonly SymbolDisplayFormat Signature = Format(SymbolDisplayPropertyStyle.ShowReadWriteDescriptor);

    internal static SymbolDisplayFormat Format(SymbolDisplayPropertyStyle style) => new(
        typeQualificationStyle: SymbolDisplayTypeQualificationStyle.NameAndContainingTypesAndNamespaces,
        genericsOptions: SymbolDisplayGenericsOptions.IncludeTypeParameters | SymbolDisplayGenericsOptions.IncludeTypeConstraints
            | SymbolDisplayGenericsOptions.IncludeVariance,
        memberOptions: SymbolIndexBuilder.SignatureMembers
            | SymbolDisplayMemberOptions.IncludeAccessibility | SymbolDisplayMemberOptions.IncludeModifiers
            | SymbolDisplayMemberOptions.IncludeConstantValue | SymbolDisplayMemberOptions.IncludeExplicitInterface,
        parameterOptions: SymbolIndexBuilder.SignatureParameters | SymbolDisplayParameterOptions.IncludeName
            | SymbolDisplayParameterOptions.IncludeDefaultValue | SymbolDisplayParameterOptions.IncludeExtensionThis,
        propertyStyle: style,
        miscellaneousOptions: SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier
            | SymbolDisplayMiscellaneousOptions.EscapeKeywordIdentifiers);

    public static byte[] Compute(Compilation compilation, CancellationToken cancellationToken = default)
        => Scan(compilation.Assembly, cancellationToken, fingerprint: true)!;

    internal sealed record AddedMembers(HashSet<string> Members, HashSet<string> BaseTypes);

    internal static bool MayBindImplicitly(string name) =>
        name is "Main" or "Length" or "Count" or "Item" or "Current" or "GetEnumerator" or "GetAsyncEnumerator"
            or "GetAwaiter" or "IsCompleted" or "MoveNext" or "MoveNextAsync" or "Dispose" or "DisposeAsync"
            or "Deconstruct" or "Add" or "Slice" or "Empty" or "Where" or "Select" or "SelectMany"
            or "OrderBy" or "ThenBy" or "OrderByDescending" or "ThenByDescending" or "GroupBy"
            or "Join" or "GroupJoin" or "Cast" or "Create" or "Builder" or "GetResult" or "GetPinnableReference";

    internal static AddedMembers? NewMembers(Compilation compilation, byte[] priorHash,
        IReadOnlySet<string> priorNames, CancellationToken token, ISymbol? inserted = null)
    {
        var names = new HashSet<string>();
        var baseTypes = new HashSet<string>();
        var skipped = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
        var types = SymbolIndexBuilder.EnumerateTypes(compilation.Assembly.GlobalNamespace).ToArray();
        foreach (var type in types)
        {
            token.ThrowIfCancellationRequested();
            if (type.TypeKind != TypeKind.Class || type.IsRecord || type.IsExtension || type.IsFileLocal ||
                type.DeclaredAccessibility != Accessibility.Public || type.AllInterfaces.Length != 0 ||
                type.BaseType?.SpecialType != SpecialType.System_Object) continue;
            if (inserted != null && !SymbolEqualityComparer.Default.Equals(inserted.ContainingType, type)) continue;
            IEnumerable<ISymbol> candidates = inserted != null ? [inserted]
                : type.GetMembers().OfType<IPropertySymbol>().Where(p => p.IsStatic);
            foreach (var member in candidates)
            {
                if (member.IsImplicitlyDeclared || member.DeclaredAccessibility != Accessibility.Public ||
                    member.GetAttributes().Length != 0 || priorNames.Contains(member.Name) ||
                    MayBindImplicitly(member.Name)) continue;
                if (!type.IsStatic && !type.IsSealed)
                {
                    if (types.Any(t => SymbolEqualityComparer.Default.Equals(t.BaseType?.OriginalDefinition, type))) continue;
                    baseTypes.Add(type.Name);
                }
                if (member is IPropertySymbol { IsIndexer: false, GetMethod: { } getter, SetMethod: null })
                {
                    names.Add(getter.Name);
                    skipped.Add(getter);
                }
                else if (member is not IMethodSymbol { MethodKind: MethodKind.Ordinary, IsStatic: true, Arity: 0, Parameters.Length: 0 })
                    continue;
                names.Add(member.Name);
                skipped.Add(member);
            }
        }
        return skipped.Count > 0 && Scan(compilation.Assembly, token, fingerprint: true, skipped: skipped).AsSpan().SequenceEqual(priorHash)
            ? new(names, baseTypes) : null;
    }

    internal static byte[]? Scan(IAssemblySymbol assembly, CancellationToken token, bool fingerprint,
        Action<ISymbol, string?>? visit = null, HashSet<ISymbol>? skipped = null)
    {
        List<string>? entries = fingerprint ? [] : null;
        if (entries != null)
            foreach (var attribute in assembly.GetAttributes())
                if (attribute.AttributeClass?.ToDisplayString() == "System.Runtime.CompilerServices.InternalsVisibleToAttribute")
                    entries.Add(attribute.ToString()!);

        foreach (var type in SymbolIndexBuilder.EnumerateTypes(assembly.GlobalNamespace))
        {
            token.ThrowIfCancellationRequested();
            if (type.IsFileLocal || type.DeclaredAccessibility == Accessibility.Private) continue;
            var publish = visit != null && PublicSurface.IsExternallyVisible(type);
            if (!publish && entries == null) continue;
            entries?.Add($"{type.TypeKind} {type.IsRecord} {type.DeclaredAccessibility} {type.IsAbstract} {type.IsSealed} "
                + $"{type.ToDisplayString(Signature)} : {type.BaseType?.ToDisplayString(Signature)} "
                + string.Join(",", type.Interfaces.Select(i => i.ToDisplayString(Signature)).Order(StringComparer.Ordinal)));
            if (publish) visit!(type, null);
            foreach (var member in type.GetMembers())
            {
                if (member is INamedTypeSymbol || member.DeclaredAccessibility == Accessibility.Private || skipped?.Contains(member) == true) continue;
                var signature = entries != null ? member.ToDisplayString(Signature) : null;
                entries?.Add($"{member.Kind} {signature}");
                if (publish && member is not IMethodSymbol { AssociatedSymbol: not null } && PublicSurface.IsExternallyVisible(member))
                    visit!(member, signature);
            }
        }
        if (entries == null) return null;
        entries.Sort(StringComparer.Ordinal);
        return SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', entries)));
    }
}
