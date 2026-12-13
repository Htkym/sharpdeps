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
                if (member is INamedTypeSymbol || member.DeclaredAccessibility == Accessibility.Private) continue;
                entries.Add($"{member.Kind} {member.ToDisplayString(Signature)}");
            }
        }
        entries.Sort(StringComparer.Ordinal);
        return SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', entries)));
    }
}
