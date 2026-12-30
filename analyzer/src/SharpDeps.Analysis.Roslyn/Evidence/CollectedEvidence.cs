namespace SharpDeps.Analysis.Roslyn.Evidence;

internal enum TargetLimitation : byte { None, LocalFunction, BackingField, DelegateInvoke, SynthesizedMember }

public sealed record CollectedEvidence(
    EvidenceRecord Evidence,
    string SourceVariantId,
    string? TargetVariantId,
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
    internal TargetLimitation Limitation { get; init; }
}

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
{
    public static bool IsExternallyVisible(ISymbol? symbol)
    {
        for (var current = symbol; current is not null; current = current.ContainingType)
            if (current.DeclaredAccessibility is not (Accessibility.Public or Accessibility.Protected or Accessibility.ProtectedOrInternal))
                return false;
        return symbol is not null;
    }
}

internal static class EvidenceMetadata
{
    internal static string? TemplateIssue(string template, int literalLength, int used = 0)
    {
        if (literalLength > HarnessHttpGetDeclaration.MaximumLiteralSpanUtf16
            || template.Length > HarnessHttpGetDeclaration.MaximumTemplateUtf16
            || template.Length > HarnessHttpGetDeclaration.MaximumSnapshotTemplateUtf16 - used) return "metadata-budget";
        return template.Any(char.IsControl) || !System.Text.Unicode.Utf16.IsValid(template) ? "semantic-unavailable" : null;
    }

    internal static bool TryCount(HarnessExtensionBinding binding, ref int used)
    {
        var length = (long)(binding.ReceiverTypeDisplay?.Length ?? 0) + (binding.ConstructedMethodDisplay?.Length ?? 0);
        if (length > HarnessExtensionBinding.MaximumSnapshotDisplayUtf16 - used) return false;
        used += (int)length;
        return true;
    }

    internal static HarnessHttpGetDeclaration OmittedHttpGet(string reason)
        => new(HarnessHttpGetDeclarationState.Omitted, OmissionReason: reason);

    internal static HarnessExtensionBinding OmittedBinding(string reason)
        => new(HarnessExtensionBindingState.Omitted, OmissionReason: reason);
}

internal sealed partial class EvidenceTree(SymbolResolver resolver, SourceDocumentRegistry documents,
    SymbolResolver.EvidenceIndex index, string profileHash)
{
    internal static ReadOnlySpan<byte> AspNetKeyToken => [0xad, 0xb9, 0x79, 0x38, 0x29, 0xdd, 0xae, 0x60];
    internal SymbolResolver Resolver => resolver;
    internal SourceDocumentRegistry Documents => documents;
    internal SymbolResolver.EvidenceIndex Index => index;
    internal string ProfileHash => profileHash;
    internal EvidenceTree Fork() => new(resolver, documents, index, profileHash);

    private readonly Dictionary<(string Source, string Target), string> _relations = [];
    private SourceDocument? _document;
    private bool? _hasErrors;
    internal SemanticModel Model { get; private set; } = null!;
    internal string Variant { get; private set; } = null!;
    internal CancellationToken Token { get; private set; }
    internal bool ErrorFree { get; private set; }

    internal void Begin(SymbolIndexInput input, SyntaxTree tree, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Model = input.Compilation.GetSemanticModel(tree);
        Variant = input.VariantId;
        Token = token;
        ErrorFree = resolver.ErrorFreeVariants?.Contains(Variant) == true;
        _hasErrors = ErrorFree ? false : null;
        _document = null;
        _relations.Clear();
    }

    internal SourceDocument Document(string variant, SyntaxTree tree)
    {
        var document = tree == Model.SyntaxTree && variant == Variant
            ? _document ??= documents.ResolveTreeDocument(variant, tree)
            : documents.ResolveTreeDocument(variant, tree);
        return document ?? throw new InvalidOperationException("An evidence tree with a file path must resolve to a document.");
    }

    internal static PhysicalSpan Position(TextSpan span, FileLinePositionSpan lines)
        => new(span.Start, span.Length, lines.StartLinePosition.Line, lines.StartLinePosition.Character,
            lines.EndLinePosition.Line, lines.EndLinePosition.Character);

    internal static string EvidenceId(string relation, string kind, string document, PhysicalSpan span, bool endpoint = false) =>
        Identity.EvidenceId(relation, kind, document, endpoint ? $"{span.Start}:{span.Length}"
            : $"{span.StartLine}:{span.StartCharacter}:{span.Length}");

    internal string Relation(string source, string target) =>
        _relations.TryGetValue((source, target), out var id) ? id
            : _relations[(source, target)] = Identity.RelationId("symbolResolved", source, target, profileHash);

    internal readonly record struct Owner(string TypeId, string? MemberId, string? CanonicalId, bool PublicSurface);

    internal CollectedEvidence? TypeReference(Owner source, ITypeSymbol target, SyntaxNode syntax, string kind,
        bool declaration, ISymbol? member = null, string? access = null)
    {
        var variant = Variant;
        var tree = syntax.SyntaxTree;
        if (string.IsNullOrEmpty(tree.FilePath) || resolver.ResolveTypeId(target, variant) is not { } targetId) return null;
        var document = Document(variant, tree);
        var lines = tree.GetLineSpan(syntax.Span, Token);
        var span = Position(syntax.Span, lines);
        var mapped = documents.MappedLocationFor(syntax, lines);
        if (document.Origin == "generatedSource" && mapped != null && documents.RazorExpression(mapped, syntax) is { } razor)
        {
            (document, span) = razor;
            mapped = null;
        }
        var relation = Relation(source.TypeId, targetId);
        var id = EvidenceId(relation, kind, document.Id, span);
        var external = !index.Types.TryGetValue(targetId, out var targetType);
        if (!external && kind == "constructs" &&
            member is IMethodSymbol { MethodKind: MethodKind.Constructor, IsImplicitlyDeclared: true, Parameters.Length: 0 })
            member = null;
        var hash = declaration ? index.Hashes.GetValueOrDefault(document.Id, document.ContentHash) : document.ContentHash;

        return new CollectedEvidence(
            new(id, relation, source.TypeId, targetId, source.MemberId, resolver.ResolveMemberId(member, variant),
                kind, document.Origin, document.Id, span, mapped, hash, "resolved", source.PublicSurface),
            variant, targetType?.ProjectVariantId, external,
            CanonicalSourceMemberId: source.CanonicalId,
            CanonicalTargetMemberId: resolver.ResolveCanonicalTargetMemberId(member, variant),
            Access: access,
            TargetSymbol: external ? resolver.DescribeHarnessTarget(target, member, variant) : null,
            Producer: declaration ? "roslyn-declaration" : "roslyn-operation")
        {
            Limitation = external ? TargetLimitation.None : member switch
            {
                IMethodSymbol { MethodKind: MethodKind.LocalFunction } => TargetLimitation.LocalFunction,
                IFieldSymbol { IsImplicitlyDeclared: true, AssociatedSymbol: IPropertySymbol } => TargetLimitation.BackingField,
                IMethodSymbol { MethodKind: MethodKind.DelegateInvoke } => TargetLimitation.DelegateInvoke,
                { IsImplicitlyDeclared: true } => TargetLimitation.SynthesizedMember,
                _ => TargetLimitation.None
            }
        };
    }

    internal bool HasErrors(SyntaxNode node)
    {
        _hasErrors ??= Model.GetDiagnostics(cancellationToken: Token).Any(d => d.Severity == DiagnosticSeverity.Error);
        return _hasErrors.Value && Model.GetDiagnostics(node.Span, Token).Any(d => d.Severity == DiagnosticSeverity.Error);
    }
}
