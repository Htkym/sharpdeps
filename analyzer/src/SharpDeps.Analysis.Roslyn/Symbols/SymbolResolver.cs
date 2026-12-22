// A type declared in a referenced project must resolve to the id of the *defining*
// project variant, not to a copy owned by the referencing project. Project variants
// are matched by assembly name through the resolved reference closure, which keeps
// multi-targeted projects apart ("Domain" exists as net10.0 and netstandard2.0).
//
// Types the solution does not declare are external: they are keyed by assembly
// identity so the same referenced type is one node and no NuGet package is guessed.

namespace SharpDeps.Analysis.Roslyn.Symbols;

using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Microsoft.CodeAnalysis;
using SharpDeps.Analysis.Roslyn.Evidence;

public sealed class SymbolResolver
{
    private readonly IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> _definingVariantByAssembly;
    internal IReadOnlySet<string>? IndexedVariants { get; init; }
    internal IReadOnlySet<string>? ErrorFreeVariants { get; init; }
    private readonly ConcurrentDictionary<string, VariantCache> _variants = new(StringComparer.Ordinal);

    private readonly ConditionalWeakTable<SymbolIndex, Lazy<EvidenceIndex>> _indices = new();

    internal sealed class EvidenceIndex(SymbolIndex index)
    {
        internal readonly Dictionary<string, IndexedType> Types = index.Types.ToDictionary(t => t.Id, StringComparer.Ordinal);
        internal readonly HashSet<string> Methods = index.Members.Where(m => m.Kind == "method").Select(m => m.Id).ToHashSet(StringComparer.Ordinal);
        internal readonly Dictionary<string, string> Hashes = index.Documents.ToDictionary(d => d.Id, d => d.ContentHash, StringComparer.Ordinal);
    }

    internal EvidenceIndex Lookup(SymbolIndex index)
        => _indices.GetValue(index, static key => new(() => new EvidenceIndex(key))).Value;

    private sealed class VariantCache
    {
        internal readonly ConcurrentDictionary<ISymbol, string> Ids = new(ReferenceEqualityComparer.Instance);
        internal readonly ConcurrentDictionary<ISymbol, HarnessTargetSymbol> Targets = new(ReferenceEqualityComparer.Instance);
    }

    private VariantCache Cache(string variantKey) => _variants.GetOrAdd(variantKey, static _ => new VariantCache());

    /// <param name="definingVariantByAssembly">
    /// For every project variant key: the assembly name of the variant itself and of
    /// every project it references (direct or transitive) mapped to that project's
    /// variant key. Built by <see cref="SemanticReferenceMap"/>.
    /// </param>
    public SymbolResolver(IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> definingVariantByAssembly)
    {
        _definingVariantByAssembly = definingVariantByAssembly;
    }

    /// <summary>
    /// Resolves the id of a type, or null when the type cannot be determined
    /// (type parameters, error types, anonymous types). Callers record null as
    /// unresolved instead of fabricating an edge.
    /// </summary>
    public string? ResolveTypeId(ITypeSymbol? type, string ownerVariantKey)
    {
        var target = Normalize(type);
        if (target is null)
        {
            return null;
        }

        var ids = Cache(ownerVariantKey).Ids;
        if (ids.TryGetValue(target, out var id)) return id;
        var key = SymbolIndexBuilder.TypeKeyOf(target);
        return ids.GetOrAdd(target, DeclaringVariantOf(target, ownerVariantKey) is { } variantKey
            ? Core.Identity.Identity.TypeId(variantKey, key)
            : Core.Identity.Identity.ExternalTypeId(AssemblyIdentityOf(target), key));
    }

    /// <summary>Resolves the id of a member, or null when it cannot be determined.</summary>
    public string? ResolveMemberId(ISymbol? member, string ownerVariantKey)
    {
        if (member is null || member is INamedTypeSymbol || member is ITypeSymbol)
        {
            return null;
        }

        var ids = Cache(ownerVariantKey).Ids;
        if (ids.TryGetValue(member, out var id)) return id;
        var containingType = Normalize(member.ContainingType);
        if (containingType is null)
        {
            return null;
        }

        var key = SymbolIndexBuilder.MemberKey(member, containingType, out _);
        var owner = DeclaringVariantOf(containingType, ownerVariantKey) ?? AssemblyIdentityOf(containingType);
        return ids.GetOrAdd(member, Core.Identity.Identity.MemberId(owner, key));
    }

    public static ISymbol? NormalizeHarnessMember(ISymbol? member)
    {
        while (member is IMethodSymbol { MethodKind: MethodKind.AnonymousFunction or MethodKind.LocalFunction })
            member = member.ContainingSymbol;
        if (member is IMethodSymbol { AssociatedSymbol: not null } accessor)
            member = accessor.AssociatedSymbol;
        if (member is IMethodSymbol method)
        {
            method = (method.ReducedFrom ?? method).OriginalDefinition;
            return method.PartialDefinitionPart ?? method;
        }
        return member is IPropertySymbol or IFieldSymbol or IEventSymbol ? member.OriginalDefinition : null;
    }

    public string? ResolveCanonicalMemberId(ISymbol? member, string ownerVariantKey)
        => ResolveMemberId(NormalizeHarnessMember(member), ownerVariantKey);

    // A lexical body owner is not the callee. Unindexed locals remain unresolved in the projection.
    public string? ResolveCanonicalTargetMemberId(ISymbol? member, string ownerVariantKey)
        => member is IMethodSymbol { MethodKind: MethodKind.LocalFunction or MethodKind.AnonymousFunction }
            ? ResolveMemberId(member, ownerVariantKey)
            : ResolveCanonicalMemberId(member, ownerVariantKey);

    private static readonly SymbolDisplayFormat SignatureFormat = SymbolIndexBuilder.DisplayFormat
        .WithMemberOptions(SymbolDisplayMemberOptions.IncludeContainingType | SymbolDisplayMemberOptions.IncludeType
            | SymbolDisplayMemberOptions.IncludeParameters | SymbolDisplayMemberOptions.IncludeExplicitInterface
            | SymbolDisplayMemberOptions.IncludeRef)
        .WithParameterOptions(SymbolDisplayParameterOptions.IncludeType | SymbolDisplayParameterOptions.IncludeParamsRefOut)
        .WithGenericsOptions(SymbolDisplayGenericsOptions.IncludeTypeParameters);

    public static string HarnessSignatureOf(ISymbol symbol)
        => string.Concat(symbol.GetDocumentationCommentId(), "|", symbol.ToDisplayString(SignatureFormat));

    public HarnessTargetSymbol? DescribeHarnessTarget(ITypeSymbol target, ISymbol? member, string ownerVariantKey)
    {
        var type = Normalize(target);
        var typeId = ResolveTypeId(type, ownerVariantKey);
        if (type is null || typeId is null) return null;
        var normalized = NormalizeHarnessMember(member);
        var targets = Cache(ownerVariantKey).Targets;
        var key = normalized ?? type;
        if (targets.TryGetValue(key, out var prior) && prior.LegacyTypeId == typeId) return prior;
        var typeSignature = SymbolIndexBuilder.TypeKeyOf(type);
        var typeName = type.ToDisplayString(SymbolIndexBuilder.DisplayFormat);
        var kind = normalized is null ? "type" : SymbolIndexBuilder.MemberKindOf(normalized);
        var description = new HarnessTargetSymbol(typeId, ResolveMemberId(normalized, ownerVariantKey), kind, normalized?.Name ?? typeName,
            normalized is null ? typeSignature : HarnessSignatureOf(normalized), AssemblyIdentityOf(type), typeSignature, typeName);
        targets.TryAdd(key, description);
        return description;
    }

    /// <summary>True when the type is defined outside the analyzed projects.</summary>
    public bool IsExternal(ITypeSymbol? type, string ownerVariantKey)
        => Normalize(type) is { } target && DeclaringVariantOf(target, ownerVariantKey) is null;

    private string? DeclaringVariantOf(INamedTypeSymbol type, string ownerVariantKey)
    {
        var assemblyName = type.ContainingAssembly?.Name;
        if (string.IsNullOrEmpty(assemblyName))
        {
            return null;
        }

        return _definingVariantByAssembly.TryGetValue(ownerVariantKey, out var map)
            && map.TryGetValue(assemblyName, out var variantKey)
            && (IndexedVariants is null || IndexedVariants.Contains(variantKey))
                ? variantKey
                : null;
    }

    /// <summary>
    /// Reduces a type to a definition symbol: constructed generics resolve to their
    /// definition (type arguments are collected separately), and arrays/pointers
    /// resolve to their element type.
    /// </summary>
    private static INamedTypeSymbol? Normalize(ITypeSymbol? type) => type switch
    {
        null => null,
        IArrayTypeSymbol array => Normalize(array.ElementType),
        IPointerTypeSymbol pointer => Normalize(pointer.PointedAtType),
        ITypeParameterSymbol => null,
        IDynamicTypeSymbol => null,
        IErrorTypeSymbol => null,
        INamedTypeSymbol { IsAnonymousType: true } => null,
        INamedTypeSymbol named => OwningReportType(named).OriginalDefinition,
        _ => null
    };

    internal static INamedTypeSymbol OwningReportType(INamedTypeSymbol type)
    {
        while (type is { IsExtension: true, ContainingType: { } owner })
            type = owner;
        return type;
    }

    private static string AssemblyIdentityOf(INamedTypeSymbol type)
        => type.ContainingAssembly?.Identity.ToString() ?? "unknown, Version=0.0.0.0";
}

/// <summary>
/// Builds the per-variant "assembly name → defining variant" map from the resolved
/// project references (direct and transitive), matching how the loader compiles.
/// </summary>
public static class SemanticReferenceMap
{
    public static IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> Build(
        Solution solution, Func<Project, string?> variantKeyOf)
        => Build(solution, variantKeyOf, out _);

    internal static IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> Build(
        Solution solution, Func<Project, string?> variantKeyOf, out Dictionary<ProjectId, HashSet<ProjectId>> dependencies)
    {
        var result = new Dictionary<string, IReadOnlyDictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
        dependencies = [];
        var csharpOnly = solution.Projects.All(p => p.Language == LanguageNames.CSharp);
        foreach (var project in solution.Projects.Where(p => p.Language == LanguageNames.CSharp))
        {
            var owner = variantKeyOf(project);
            if (string.IsNullOrEmpty(owner)) continue;
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (!string.IsNullOrEmpty(project.AssemblyName)) map[project.AssemblyName] = owner;
            var all = dependencies[project.Id] = Traverse(true);
            foreach (var id in csharpOnly ? all : Traverse(false))
            {
                if (solution.GetProject(id) is not { Language: LanguageNames.CSharp, AssemblyName.Length: > 0 } target) continue;
                if (variantKeyOf(target) is { Length: > 0 } key) map[target.AssemblyName] = key;
            }
            result[owner] = map;

            HashSet<ProjectId> Traverse(bool includeOtherLanguages) =>
                Closure(References(project), id => solution.GetProject(id) is { } dependency
                    && (includeOtherLanguages || dependency.Language == LanguageNames.CSharp) ? References(dependency) : []);
        }
        return result;

        static IEnumerable<ProjectId> References(Project project) => project.ProjectReferences.Select(r => r.ProjectId);
    }

    internal static HashSet<T> Closure<T>(IEnumerable<T> roots, Func<T, IEnumerable<T>> references) where T : notnull
    {
        var seen = new HashSet<T>();
        var pending = new Queue<T>(roots);
        while (pending.TryDequeue(out var item))
            if (seen.Add(item))
                foreach (var reference in references(item)) pending.Enqueue(reference);
        return seen;
    }
}
