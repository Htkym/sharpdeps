namespace SharpDeps.Analysis.Roslyn.Evidence;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;
using SharpDeps.Analysis.Core.Identity;
using SharpDeps.Analysis.Roslyn.Symbols;
using SharpDeps.Analysis.Contracts;
using SharpDeps.Analysis.Contracts.Harness;

public sealed record CollectedEvidence(
    EvidenceRecord Evidence,
    string SourceVariantId,
    string? SourceNamespaceId,
    string? TargetVariantId,
    string? TargetNamespaceId,
    bool TargetIsExternal,
    string? CanonicalSourceMemberId = null,
    string? CanonicalTargetMemberId = null,
    string? Access = null,
    HarnessTargetSymbol? TargetSymbol = null,
    string? Producer = null,
    IReadOnlyList<HarnessDeclarationOwner>? HarnessDeclarationOwners = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] HarnessExtensionBinding? ExtensionBinding = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] HarnessHttpGetDeclaration? HttpGetDeclaration = null,
    string? Route = null)
{
    /// <summary>A type that depends on itself must not be reported as a cycle.</summary>
    public bool IsSelfReference => Evidence.SourceEntityId == Evidence.TargetEntityId;

    /// <summary>Same namespace: aggregation must not turn this into a namespace self-edge.</summary>
    public bool SameNamespace
        => SourceNamespaceId is not null && SourceNamespaceId == TargetNamespaceId;

    /// <summary>Same project variant: aggregation must not turn this into a project self-edge.</summary>
    public bool SameProjectVariant
        => SourceVariantId == TargetVariantId;
}

/// <summary>Owner-specific declaration provenance, separate from legacy type aggregation.</summary>
public sealed record HarnessDeclarationOwner(string? SourceMemberId, bool PublicSurface);

/// <summary>Normalized external identity inputs; legacy hashes are lookup keys, not signatures.</summary>
public sealed record HarnessTargetSymbol(
    string LegacyTypeId,
    string? LegacyMemberId,
    string Kind,
    string Name,
    string CanonicalSignature,
    string AssemblyIdentity,
    string TypeCanonicalSignature,
    string TypeName)
{
    public override int GetHashCode() => (LegacyMemberId ?? LegacyTypeId)?.GetHashCode(StringComparison.Ordinal) ?? 0;
}

/// <summary>Effective accessibility, including the containing types.</summary>
public static class PublicSurface
{    public static bool IsExternallyVisible(ISymbol? symbol)
    {
        for (var current = symbol; current is not null; current = current.ContainingType)
        {
            if (!IsExternallyVisibleAccessibility(current))
            {
                return false;
            }
        }

        return symbol is not null;
    }

    private static bool IsExternallyVisibleAccessibility(ISymbol symbol) => symbol.DeclaredAccessibility switch
    {
        Microsoft.CodeAnalysis.Accessibility.Public => true,
        Microsoft.CodeAnalysis.Accessibility.Protected => true,
        Microsoft.CodeAnalysis.Accessibility.ProtectedOrInternal => true,
        // A file-local type reports NotApplicable; everything else here is internal,
        // private, or private-protected and therefore not external surface.
        _ => false
    };
}

internal sealed class EvidenceTree(SymbolResolver resolver, SourceDocumentRegistry documents,
    SymbolResolver.EvidenceIndex index, string profileHash)
{
    internal SymbolResolver Resolver => resolver;
    internal SourceDocumentRegistry Documents => documents;
    internal SymbolResolver.EvidenceIndex Index => index;
    internal string ProfileHash => profileHash;
    internal EndpointFacts Endpoints { get; } = new(resolver, documents, profileHash);
    internal EvidenceTree Fork() => new(resolver, documents, index, profileHash);

    private readonly Dictionary<(string Source, string Target), string> _relations = [];
    private SyntaxTree? _tree;
    private string? _variant;
    private SourceDocument? _document;
    private CancellationToken _token;
    private bool? _hasErrors;

    internal bool Begin(SymbolIndexInput input, SyntaxTree tree, CancellationToken token)
    {
        var errorFree = resolver.ErrorFreeVariants?.Contains(input.VariantId) == true;
        _tree = tree;
        _variant = input.VariantId;
        _document = null;
        _token = token;
        _hasErrors = errorFree ? false : null;
        _relations.Clear();
        return errorFree;
    }

    internal SourceDocument Document(string variant, SyntaxTree tree)
    {
        var document = tree == _tree && variant == _variant
            ? _document ??= documents.ResolveTreeDocument(variant, tree)
            : documents.ResolveTreeDocument(variant, tree);
        return document ?? throw new InvalidOperationException("An evidence tree with a file path must resolve to a document.");
    }

    internal static PhysicalSpan Position(TextSpan span, FileLinePositionSpan lines)
        => new(span.Start, span.Length, lines.StartLinePosition.Line, lines.StartLinePosition.Character,
            lines.EndLinePosition.Line, lines.EndLinePosition.Character);

    internal readonly record struct Owner(string TypeId, string? NamespaceId, string? MemberId, string? CanonicalId, bool PublicSurface);

    internal CollectedEvidence? TypeReference(string variant, Owner source, ITypeSymbol target, SyntaxNode syntax, string kind,
        bool declaration, ISymbol? member = null, string? access = null)
    {
        var tree = syntax.SyntaxTree;
        if (string.IsNullOrEmpty(tree.FilePath) || resolver.ResolveTypeId(target, variant) is not { } targetId) return null;
        var document = Document(variant, tree);
        var lines = tree.GetLineSpan(syntax.Span, _token);
        var span = Position(syntax.Span, lines);
        var mapped = documents.MappedLocationFor(syntax, lines);
        if (document.Origin == "generatedSource" && mapped != null && documents.RazorExpression(mapped, syntax) is { } razor)
        {
            document = documents.RazorDocument(razor);
            span = razor.ToPhysicalSpan();
            mapped = null;
        }
        if (!_relations.TryGetValue((source.TypeId, targetId), out var relation))
            _relations[(source.TypeId, targetId)] = relation = Identity.RelationId("symbolResolved", source.TypeId, targetId, profileHash);
        var id = Identity.EvidenceId(relation, kind, document.Id, $"{span.StartLine}:{span.StartCharacter}:{span.Length}");
        var external = !index.Types.TryGetValue(targetId, out var targetType);
        var hash = declaration ? index.Hashes.GetValueOrDefault(document.Id, document.ContentHash) : document.ContentHash;

        return new CollectedEvidence(
            new EvidenceRecord(id, relation, source.TypeId, targetId, source.TypeId, source.MemberId,
                targetId, resolver.ResolveMemberId(member, variant), kind, document.Origin, document.Id,
                span, mapped, hash, "resolved", source.PublicSurface, null),
            SourceVariantId: variant,
            SourceNamespaceId: source.NamespaceId,
            TargetVariantId: targetType?.ProjectVariantId,
            TargetNamespaceId: targetType?.NamespaceId,
            TargetIsExternal: external,
            CanonicalSourceMemberId: source.CanonicalId,
            CanonicalTargetMemberId: resolver.ResolveCanonicalTargetMemberId(member, variant),
            Access: access,
            TargetSymbol: external ? resolver.DescribeHarnessTarget(target, member, variant) : null,
            Producer: declaration ? "roslyn-declaration" : "roslyn-operation");
    }

    internal bool HasErrors(SemanticModel model, SyntaxNode node, CancellationToken token)
    {
        _hasErrors ??= model.GetDiagnostics(cancellationToken: token).Any(d => d.Severity == DiagnosticSeverity.Error);
        return _hasErrors.Value && model.GetDiagnostics(node.Span, token).Any(d => d.Severity == DiagnosticSeverity.Error);
    }
}
