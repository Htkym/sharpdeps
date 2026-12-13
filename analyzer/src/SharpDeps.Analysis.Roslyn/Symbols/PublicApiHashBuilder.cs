namespace SharpDeps.Analysis.Roslyn.Symbols;

using Microsoft.CodeAnalysis;
using System.Security.Cryptography;
using System.Text;

public static class PublicApiHashBuilder
{
    private static readonly SymbolDisplayFormat Signature = new(
        typeQualificationStyle: SymbolDisplayTypeQualificationStyle.NameAndContainingTypesAndNamespaces,
        genericsOptions: SymbolDisplayGenericsOptions.IncludeTypeParameters | SymbolDisplayGenericsOptions.IncludeTypeConstraints
            | SymbolDisplayGenericsOptions.IncludeVariance,
        memberOptions: SymbolDisplayMemberOptions.IncludeContainingType | SymbolDisplayMemberOptions.IncludeType
            | SymbolDisplayMemberOptions.IncludeAccessibility | SymbolDisplayMemberOptions.IncludeModifiers
            | SymbolDisplayMemberOptions.IncludeParameters | SymbolDisplayMemberOptions.IncludeRef
            | SymbolDisplayMemberOptions.IncludeConstantValue | SymbolDisplayMemberOptions.IncludeExplicitInterface,
        parameterOptions: SymbolDisplayParameterOptions.IncludeType | SymbolDisplayParameterOptions.IncludeName
            | SymbolDisplayParameterOptions.IncludeParamsRefOut | SymbolDisplayParameterOptions.IncludeDefaultValue
            | SymbolDisplayParameterOptions.IncludeExtensionThis,
        propertyStyle: SymbolDisplayPropertyStyle.ShowReadWriteDescriptor,
        miscellaneousOptions: SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier
            | SymbolDisplayMiscellaneousOptions.EscapeKeywordIdentifiers);

    public static byte[] Compute(Compilation compilation, CancellationToken cancellationToken = default)
        => Compute(compilation, null, cancellationToken);

    internal sealed record AddedProperties(HashSet<string> Members, HashSet<string> BaseTypes);

    internal static AddedProperties? NewStaticProperties(Compilation compilation, byte[] priorHash,
        IReadOnlySet<string> priorNames, CancellationToken token)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        var baseTypes = new HashSet<string>(StringComparer.Ordinal);
        var skipped = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
        var types = SymbolIndexBuilder.EnumerateTypes(compilation.Assembly.GlobalNamespace).ToArray();
        foreach (var type in types)
        {
            token.ThrowIfCancellationRequested();
            if (type.TypeKind != TypeKind.Class || type.IsRecord || type.IsExtension || type.IsFileLocal ||
                type.DeclaredAccessibility != Accessibility.Public || type.AllInterfaces.Length != 0 ||
                type.BaseType?.SpecialType != SpecialType.System_Object) continue;
            foreach (var property in type.GetMembers().OfType<IPropertySymbol>())
            {
                if (!property.IsStatic || property.IsImplicitlyDeclared || property.GetMethod is null ||
                    property.DeclaredAccessibility != Accessibility.Public || property.SetMethod != null ||
                    property.IsIndexer || property.GetAttributes().Length != 0 || priorNames.Contains(property.Name) ||
                    property.Name is "Length" or "Count" or "Item" or "Current" or "GetEnumerator" or "GetAsyncEnumerator"
                        or "GetAwaiter" or "IsCompleted" or "MoveNext" or "MoveNextAsync" or "Dispose" or "DisposeAsync"
                        or "Deconstruct" or "Add" or "Slice" or "Empty" or "Where" or "Select" or "SelectMany"
                        or "OrderBy" or "ThenBy" or "OrderByDescending" or "ThenByDescending" or "GroupBy"
                        or "Join" or "GroupJoin" or "Cast" or "Create" or "Builder" or "GetResult" or "GetPinnableReference") continue;
                if (!type.IsStatic && !type.IsSealed)
                {
                    if (types.Any(t => SymbolEqualityComparer.Default.Equals(t.BaseType?.OriginalDefinition, type))) continue;
                    baseTypes.Add(type.Name);
                }
                names.Add(property.Name);
                names.Add(property.GetMethod.Name);
                skipped.Add(property);
                skipped.Add(property.GetMethod);
            }
        }
        return skipped.Count > 0 && Compute(compilation, skipped, token).AsSpan().SequenceEqual(priorHash)
            ? new(names, baseTypes) : null;
    }

    private static byte[] Compute(Compilation compilation, HashSet<ISymbol>? skipped, CancellationToken cancellationToken)
    {
        var entries = new List<string>();
        foreach (var attribute in compilation.Assembly.GetAttributes())
            if (attribute.AttributeClass?.ToDisplayString() == "System.Runtime.CompilerServices.InternalsVisibleToAttribute")
                entries.Add(attribute.ToString()!);

        foreach (var type in SymbolIndexBuilder.EnumerateTypes(compilation.Assembly.GlobalNamespace))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (type.IsFileLocal || type.DeclaredAccessibility == Accessibility.Private) continue;
            entries.Add($"{type.TypeKind} {type.IsRecord} {type.DeclaredAccessibility} {type.IsAbstract} {type.IsSealed} "
                + $"{type.ToDisplayString(Signature)} : {type.BaseType?.ToDisplayString(Signature)} "
                + string.Join(",", type.Interfaces.Select(i => i.ToDisplayString(Signature)).Order(StringComparer.Ordinal)));
            foreach (var member in type.GetMembers())
            {
                if (member is INamedTypeSymbol || member.DeclaredAccessibility == Accessibility.Private || skipped?.Contains(member) == true) continue;
                entries.Add($"{member.Kind} {member.ToDisplayString(Signature)}");
            }
        }
        entries.Sort(StringComparer.Ordinal);
        return SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', entries)));
    }
}
