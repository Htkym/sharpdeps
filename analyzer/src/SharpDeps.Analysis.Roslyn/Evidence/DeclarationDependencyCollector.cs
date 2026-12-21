// Collects the relations that a declaration states about itself: inheritance,
// interface implementation, member signatures, generic constraints, and attributes.
// Only what the source writes is collected: implicit bases (System.Object), compiler
// generated interfaces (records), and enum underlying types are not emitted, so the
// graph is not filled with implicit dependencies.
//
// Type references are normalized so type arguments, tuple elements, and array
// elements each become their own reference with their own span (see
// docs/analysis-semantics.md). typeof/casts/patterns belong to operation `typeUse`.

namespace SharpDeps.Analysis.Roslyn.Evidence;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;
using System.Text;
using SharpDeps.Analysis.Contracts;
using SharpDeps.Analysis.Contracts.Harness;
using SharpDeps.Analysis.Core.Identity;
using SharpDeps.Analysis.Roslyn.Symbols;

/// <summary>Legacy evidence and optional full Harness input.</summary>
public sealed record DeclarationCollectionResult(
    IReadOnlyList<CollectedEvidence> Evidence,
    IReadOnlyList<CollectedEvidence>? HarnessEvidence = null);

public sealed class DeclarationDependencyCollector
{
    private static readonly byte[] MvcPublicKeyToken = [0xad, 0xb9, 0x79, 0x38, 0x29, 0xdd, 0xae, 0x60];
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private readonly EndpointFacts _endpoints;
    private readonly EvidenceTree _tree = new();
    private readonly SymbolResolver _resolver;
    private readonly SourceDocumentRegistry _documents;
    private readonly string _profileHash;
    private readonly Dictionary<string, IndexedType> _typesById;
    private readonly Dictionary<string, string> _contentHashByDocument;
    private readonly Dictionary<(string Source, string Target), string> _relations = [];
    private readonly HashSet<string> _harnessSeen = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<HarnessDeclarationOwner>> _harnessOwners = new(StringComparer.Ordinal);
    private readonly HashSet<string> _ordinaryMethodIds;
    private readonly Dictionary<string, HarnessHttpGetDeclaration> _httpGetDeclarations = new(StringComparer.Ordinal);
    private readonly List<CollectedEvidence> _results = [];
    private List<CollectedEvidence>? _memberFacts;
    private int _httpGetTemplateChars;
    private CancellationToken _metadataCancellationToken;

    private readonly ExternalTypeRegistry? _externalTypes;

    public DeclarationDependencyCollector(
        SymbolResolver resolver,
        SourceDocumentRegistry documents,
        SymbolIndex index,
        string profileHash,
        ExternalTypeRegistry? externalTypes = null)
    {
        _externalTypes = externalTypes;
        _endpoints = new(resolver, documents, profileHash);
        _resolver = resolver;
        _documents = documents;
        _profileHash = profileHash;
        var lookup = resolver.Lookup(index);
        _typesById = lookup.Types;
        _ordinaryMethodIds = lookup.Methods;
        _contentHashByDocument = lookup.Hashes;
    }

    public IReadOnlyList<CollectedEvidence> Collect(
        IReadOnlyList<SymbolIndexInput> inputs,
        CancellationToken cancellationToken = default)
        => CollectCore(inputs, false, cancellationToken).Evidence;

    /// <summary>Includes resolved member declaration facts without changing report-v2 evidence.</summary>
    public DeclarationCollectionResult CollectWithHarness(
        IReadOnlyList<SymbolIndexInput> inputs,
        CancellationToken cancellationToken = default)
        => CollectCore(inputs, true, cancellationToken);

    internal CollectedEvidence[] CollectMemberSignature(SymbolIndexInput input, SemanticModel model,
        MemberDeclarationSyntax declaration, string owner, CancellationToken token, TextSpan? inserted = null)
    {
        token.ThrowIfCancellationRequested();
        _tree.Begin(declaration.SyntaxTree, true);
        var results = new List<CollectedEvidence>();
        CollectMember(model, input, declaration, owner, results);
        if (inserted is { } span)
            results.RemoveAll(r => r.Evidence.PhysicalSpan is not { } p || !span.Contains(new TextSpan(p.Start, p.Length)));
        return results.Select(result => result with
        {
            HarnessDeclarationOwners = _harnessOwners[result.Evidence.Id]
        }).ToArray();
    }

    private DeclarationCollectionResult CollectCore(
        IReadOnlyList<SymbolIndexInput> inputs,
        bool includeHarness,
        CancellationToken cancellationToken)
    {
        Begin(includeHarness, cancellationToken);
        foreach (var input in inputs)
        foreach (var tree in includeHarness ? input.EvidenceTrees(_documents) : input.Compilation.SyntaxTrees)
            CollectTree(input, tree);
        return Finish();
    }

    internal void CollectTree(SymbolIndexInput input, SyntaxTree tree)
    {
        _metadataCancellationToken.ThrowIfCancellationRequested();
        var model = input.Compilation.GetSemanticModel(tree);
        StartTree(input, tree);
        foreach (var node in tree.GetRoot(_metadataCancellationToken).DescendantNodes()) Visit(model, input, node);
    }

    internal void Begin(bool includeHarness, CancellationToken token)
    {
        _results.Clear();
        _memberFacts = includeHarness ? [] : null;
        _relations.Clear();
        _harnessSeen.Clear();
        _harnessOwners.Clear();
        _httpGetDeclarations.Clear();
        _httpGetTemplateChars = 0;
        _metadataCancellationToken = token;
    }

    internal void StartTree(SymbolIndexInput input, SyntaxTree tree)
        => _tree.Begin(tree, _resolver.ErrorFreeVariants?.Contains(input.VariantId) == true);

    internal void Visit(SemanticModel model, SymbolIndexInput input, SyntaxNode node)
    {
        if (_memberFacts is not null && node is MemberDeclarationSyntax or VariableDeclaratorSyntax or GenericNameSyntax)
            CollectMemberFacts(model, input, node, _memberFacts);
        if (node is BaseTypeDeclarationSyntax type) CollectTypeDeclaration(model, input, type, _results);
        if (node is DelegateDeclarationSyntax declaration) CollectDelegate(model, input, declaration, _results);
    }

    internal DeclarationCollectionResult Finish()
    {
        // Legacy evidence/counts keep the first owner; Harness retains every owner
        // sharing a declaration type/attribute token (e.g. D a, b).
        var evidence = _results.Select(entry => entry with
        {
            HarnessDeclarationOwners = _harnessOwners[entry.Evidence.Id] is { Count: 1 } single
                ? single.AsReadOnly()
                : Array.AsReadOnly(_harnessOwners[entry.Evidence.Id].Distinct()
                    .OrderBy(owner => owner.SourceMemberId, StringComparer.Ordinal).ToArray())
        }).ToArray();
        return new(evidence, _memberFacts is { Count: > 0 } || _httpGetDeclarations.Count > 0
            ? Array.AsReadOnly(evidence.Select(entry => _httpGetDeclarations.TryGetValue(entry.Evidence.Id, out var declaration)
                ? entry with { HttpGetDeclaration = declaration } : entry).Concat(_memberFacts ?? []).ToArray()) : null);
    }

    private void CollectMemberFacts(SemanticModel model, SymbolIndexInput input, SyntaxNode declaration,
        List<CollectedEvidence> results)
    {
        if (declaration is GenericNameSyntax { Identifier.ValueText: "IHubContext" } hub
            && model.GetTypeInfo(hub).Type is INamedTypeSymbol { TypeArguments.Length: > 0 } context
            && context.ContainingNamespace.ToDisplayString() == "Microsoft.AspNetCore.SignalR"
            && hub.FirstAncestorOrSelf<TypeDeclarationSyntax>() is { } containingType)
            _endpoints.Add(input, model.GetDeclaredSymbol(containingType), hub, results, "uses_hub_context", context.TypeArguments[0]);

        if (declaration is TypeDeclarationSyntax syntax && model.GetDeclaredSymbol(syntax) is { } namedType)
        {
            foreach (var contract in namedType.AllInterfaces)
            {
                if (_resolver.IsExternal(contract, input.VariantId)) continue;
                foreach (var target in contract.GetMembers())
                {
                    if (target is not (IMethodSymbol { MethodKind: MethodKind.Ordinary } or IPropertySymbol or IEventSymbol)
                        || namedType.FindImplementationForInterfaceMember(target) is not { } source
                        || source.ContainingType.TypeKind == TypeKind.Interface
                        || source is IMethodSymbol { ExplicitInterfaceImplementations.Length: > 0 }
                            or IPropertySymbol { ExplicitInterfaceImplementations.Length: > 0 }
                            or IEventSymbol { ExplicitInterfaceImplementations.Length: > 0 }
                        || source.DeclaringSyntaxReferences.FirstOrDefault() is not { } reference) continue;
                    var site = reference.GetSyntax(_metadataCancellationToken);
                    var span = source.Locations.FirstOrDefault(l => l.SourceTree == site.SyntaxTree)?.SourceSpan ?? site.Span;
                    AddMemberFact(input, source, target, site, span, "implements", results);
                }
            }
            _endpoints.CollectDeclaration(input, namedType, syntax, results);
            return;
        }

        (ISymbol? Symbol, TextSpan Span) member = declaration switch
        {
            ConstructorDeclarationSyntax constructor => (model.GetDeclaredSymbol(constructor), constructor.Identifier.Span),
            MethodDeclarationSyntax method => (model.GetDeclaredSymbol(method),
                method.ExplicitInterfaceSpecifier?.Span ?? method.Identifier.Span),
            PropertyDeclarationSyntax property => (model.GetDeclaredSymbol(property),
                property.ExplicitInterfaceSpecifier?.Span ?? property.Identifier.Span),
            IndexerDeclarationSyntax indexer => (model.GetDeclaredSymbol(indexer),
                indexer.ExplicitInterfaceSpecifier?.Span ?? indexer.ThisKeyword.Span),
            EventDeclarationSyntax @event => (model.GetDeclaredSymbol(@event),
                @event.ExplicitInterfaceSpecifier?.Span ?? @event.Identifier.Span),
            VariableDeclaratorSyntax variable when variable.Parent?.Parent is EventFieldDeclarationSyntax
                => (model.GetDeclaredSymbol(variable), variable.Identifier.Span),
            _ => (null, default)
        };
        if (member.Symbol is null || member.Symbol.IsImplicitlyDeclared) return;
        _endpoints.CollectDeclaration(input, member.Symbol, declaration, results);
        switch (member.Symbol)
        {
            case IMethodSymbol method:
                AddMemberFact(input, method, method.OverriddenMethod, declaration, member.Span, "overrides", results);
                foreach (var target in method.ExplicitInterfaceImplementations)
                    AddMemberFact(input, method, target, declaration, member.Span, "implements_explicitly", results);
                break;
            case IPropertySymbol property:
                AddMemberFact(input, property, property.OverriddenProperty, declaration, member.Span, "overrides", results);
                foreach (var target in property.ExplicitInterfaceImplementations)
                    AddMemberFact(input, property, target, declaration, member.Span, "implements_explicitly", results);
                break;
            case IEventSymbol @event:
                AddMemberFact(input, @event, @event.OverriddenEvent, declaration, member.Span, "overrides", results);
                foreach (var target in @event.ExplicitInterfaceImplementations)
                    AddMemberFact(input, @event, target, declaration, member.Span, "implements_explicitly", results);
                break;
        }
    }

    private void AddMemberFact(SymbolIndexInput input, ISymbol source, ISymbol? target,
        SyntaxNode declaration, TextSpan writtenSpan, string kind, List<CollectedEvidence> results)
    {
        if (target?.ContainingType is not { } targetType
            || _resolver.ResolveTypeId(source.ContainingType, input.VariantId) is not { } sourceTypeId
            || !_typesById.ContainsKey(sourceTypeId)
            || _resolver.ResolveCanonicalMemberId(source, input.VariantId) is not { } sourceMemberId
            || _resolver.ResolveTypeId(targetType, input.VariantId) is not { } targetTypeId
            || _resolver.ResolveCanonicalTargetMemberId(target, input.VariantId) is not { } targetMemberId)
            return;
        var ownerVariant = _typesById[sourceTypeId].ProjectVariantId;
        var tree = declaration.SyntaxTree;
        if (string.IsNullOrEmpty(tree.FilePath) || writtenSpan.IsEmpty) return;
        var document = _documents.ResolveTreeDocument(ownerVariant, tree)
            ?? throw new InvalidOperationException("An evidence tree with a file path must resolve to a document.");
        var span = tree.GetLineSpan(writtenSpan);
        var physicalSpan = new PhysicalSpan(writtenSpan.Start, writtenSpan.Length,
            span.StartLinePosition.Line, span.StartLinePosition.Character,
            span.EndLinePosition.Line, span.EndLinePosition.Character);
        var relationId = Identity.RelationId("symbolResolved", sourceMemberId, targetMemberId, _profileHash);
        var evidenceId = Identity.EvidenceId(relationId, kind, document.Id,
            $"{physicalSpan.StartLine}:{physicalSpan.StartCharacter}:{physicalSpan.Length}");
        if (!_harnessSeen.Add(evidenceId)) return;
        var external = _resolver.IsExternal(targetType, input.VariantId);
        var contentHash = _contentHashByDocument.GetValueOrDefault(document.Id, document.ContentHash);
        results.Add(new CollectedEvidence(
            new EvidenceRecord(evidenceId, relationId, sourceTypeId, targetTypeId,
                sourceTypeId, sourceMemberId, targetTypeId, targetMemberId, kind, document.Origin,
                document.Id, physicalSpan, null, contentHash, "resolved",
                PublicSurface.IsExternallyVisible(source), null),
            SourceVariantId: ownerVariant,
            SourceNamespaceId: NamespaceOf(sourceTypeId),
            TargetVariantId: TargetVariantOf(targetTypeId),
            TargetNamespaceId: NamespaceOf(targetTypeId),
            TargetIsExternal: external,
            CanonicalSourceMemberId: sourceMemberId,
            CanonicalTargetMemberId: targetMemberId,
            TargetSymbol: external ? _resolver.DescribeHarnessTarget(targetType, target, input.VariantId) : null,
            Producer: "roslyn-declaration"));
    }

    private void CollectTypeDeclaration(
        SemanticModel model,
        SymbolIndexInput input,
        BaseTypeDeclarationSyntax declaration,
        List<CollectedEvidence> results)
    {
        if (model.GetDeclaredSymbol(declaration) is not INamedTypeSymbol type)
        {
            return;
        }

        var sourceTypeId = Identity.TypeId(input.VariantId, SymbolIndexBuilder.TypeKeyOf(type));
        if (!_typesById.ContainsKey(sourceTypeId))
        {
            // Not part of the index (implicit or generated): declarations about it are
            // not part of the model either.
            return;
        }

        var publicSurface = PublicSurface.IsExternallyVisible(type);

        if (declaration.BaseList is not null)
        {
            foreach (var baseType in declaration.BaseList.Types)
            {
                // Interfaces are implemented, everything else is inherited. Only the
                // written base list is considered, so implicit object bases stay out.
                var target = model.GetTypeInfo(baseType.Type).Type;
                var kind = target?.TypeKind == TypeKind.Interface ? "implements" : "inherits";
                CollectTypeSyntax(model, input, baseType.Type, sourceTypeId, null, publicSurface, kind, results);
            }
        }

        CollectAttributes(model, input, declaration.AttributeLists, sourceTypeId, null, publicSurface, results);

        if (declaration is not TypeDeclarationSyntax typeDeclaration)
        {
            return;
        }

        CollectConstraints(model, input, typeDeclaration.ConstraintClauses, sourceTypeId, null, publicSurface, results);

        if (declaration is UnionDeclarationSyntax { ParameterList: { } cases })
        {
            foreach (var entry in cases.Parameters)
            {
                if (entry.Type is { } caseType)
                    CollectTypeSyntax(model, input, caseType, sourceTypeId, null, publicSurface, "signature", results);
            }
        }

        if (declaration is RecordDeclarationSyntax record && record.ParameterList is not null)
        {
            // Positional record parameters become properties; their types are part of
            // the type's surface, attributed to the primary constructor.
            var constructorId = record.ParameterList.Parameters.Count > 0
                ? _resolver.ResolveMemberId(model.GetDeclaredSymbol(record.ParameterList.Parameters[0]), input.VariantId)
                : null;
            foreach (var parameter in record.ParameterList.Parameters)
            {
                if (parameter.Type is not null)
                {
                    CollectTypeSyntax(
                        model,
                        input,
                        parameter.Type,
                        sourceTypeId,
                        constructorId,
                        publicSurface,
                        "signature",
                        results);
                }
            }
        }

        foreach (var member in typeDeclaration.Members)
        {
            CollectMember(model, input, member, sourceTypeId, results);
        }
    }

    private void CollectDelegate(
        SemanticModel model,
        SymbolIndexInput input,
        DelegateDeclarationSyntax declaration,
        List<CollectedEvidence> results)
    {
        if (model.GetDeclaredSymbol(declaration) is not INamedTypeSymbol type)
        {
            return;
        }

        var sourceTypeId = Identity.TypeId(input.VariantId, SymbolIndexBuilder.TypeKeyOf(type));
        if (!_typesById.ContainsKey(sourceTypeId))
        {
            return;
        }

        var publicSurface = PublicSurface.IsExternallyVisible(type);
        CollectTypeSyntax(model, input, declaration.ReturnType, sourceTypeId, null, publicSurface, "signature", results);
        foreach (var parameter in declaration.ParameterList.Parameters)
        {
            if (parameter.Type is not null)
            {
                CollectTypeSyntax(model, input, parameter.Type, sourceTypeId, null, publicSurface, "signature", results);
            }
        }

        CollectConstraints(model, input, declaration.ConstraintClauses, sourceTypeId, null, publicSurface, results);
        CollectAttributes(model, input, declaration.AttributeLists, sourceTypeId, null, publicSurface, results);
    }

    private void CollectMember(
        SemanticModel model,
        SymbolIndexInput input,
        MemberDeclarationSyntax member,
        string sourceTypeId,
        List<CollectedEvidence> results)
    {
        switch (member)
        {
            case MethodDeclarationSyntax method:
            {
                var symbol = model.GetDeclaredSymbol(method);
                Emit(
                    model,
                    input,
                    [method.ReturnType],
                    method.ParameterList.Parameters,
                    sourceTypeId,
                    symbol,
                    method.ConstraintClauses,
                    method.AttributeLists,
                    results);
                return;
            }

            case ConstructorDeclarationSyntax constructor:
            {
                Emit(
                    model,
                    input,
                    [],
                    constructor.ParameterList.Parameters,
                    sourceTypeId,
                    model.GetDeclaredSymbol(constructor),
                    SyntaxFactory.List<TypeParameterConstraintClauseSyntax>(),
                    constructor.AttributeLists,
                    results);
                return;
            }

            case PropertyDeclarationSyntax property:
            {
                var symbol = model.GetDeclaredSymbol(property);
                Emit(
                    model,
                    input,
                    [property.Type],
                    null,
                    sourceTypeId,
                    symbol,
                    SyntaxFactory.List<TypeParameterConstraintClauseSyntax>(),
                    property.AttributeLists,
                    results);
                return;
            }

            case IndexerDeclarationSyntax indexer:
            {
                Emit(
                    model,
                    input,
                    [indexer.Type],
                    indexer.ParameterList.Parameters,
                    sourceTypeId,
                    model.GetDeclaredSymbol(indexer),
                    SyntaxFactory.List<TypeParameterConstraintClauseSyntax>(),
                    indexer.AttributeLists,
                    results);
                return;
            }

            case EventDeclarationSyntax eventDeclaration:
            {
                Emit(
                    model,
                    input,
                    [eventDeclaration.Type],
                    null,
                    sourceTypeId,
                    model.GetDeclaredSymbol(eventDeclaration),
                    SyntaxFactory.List<TypeParameterConstraintClauseSyntax>(),
                    eventDeclaration.AttributeLists,
                    results);
                return;
            }

            case FieldDeclarationSyntax field:
            {
                foreach (var variable in field.Declaration.Variables)
                {
                    var symbol = model.GetDeclaredSymbol(variable);
                    Emit(
                        model,
                        input,
                        [field.Declaration.Type],
                        null,
                        sourceTypeId,
                        symbol,
                        SyntaxFactory.List<TypeParameterConstraintClauseSyntax>(),
                        field.AttributeLists,
                        results);
                }

                return;
            }

            case EventFieldDeclarationSyntax eventField:
            {
                foreach (var variable in eventField.Declaration.Variables)
                {
                    Emit(
                        model,
                        input,
                        [eventField.Declaration.Type],
                        null,
                        sourceTypeId,
                        model.GetDeclaredSymbol(variable),
                        SyntaxFactory.List<TypeParameterConstraintClauseSyntax>(),
                        eventField.AttributeLists,
                        results);
                }

                return;
            }

            case OperatorDeclarationSyntax @operator:
            {
                Emit(
                    model,
                    input,
                    [@operator.ReturnType],
                    @operator.ParameterList.Parameters,
                    sourceTypeId,
                    model.GetDeclaredSymbol(@operator),
                    SyntaxFactory.List<TypeParameterConstraintClauseSyntax>(),
                    @operator.AttributeLists,
                    results);
                return;
            }

            case ConversionOperatorDeclarationSyntax conversion:
            {
                Emit(
                    model,
                    input,
                    [conversion.Type],
                    conversion.ParameterList.Parameters,
                    sourceTypeId,
                    model.GetDeclaredSymbol(conversion),
                    SyntaxFactory.List<TypeParameterConstraintClauseSyntax>(),
                    conversion.AttributeLists,
                    results);
                return;
            }

            default:
                return;
        }
    }

    /// <summary>Collects return type, parameters, constraints, and attributes of one member.</summary>
    private void Emit(
        SemanticModel model,
        SymbolIndexInput input,
        IReadOnlyList<TypeSyntax> returnTypes,
        IReadOnlyList<ParameterSyntax>? parameters,
        string sourceTypeId,
        ISymbol? symbol,
        SyntaxList<TypeParameterConstraintClauseSyntax> constraintClauses,
        SyntaxList<AttributeListSyntax> attributes,
        List<CollectedEvidence> results)
    {
        var publicSurface = PublicSurface.IsExternallyVisible(symbol);
        var memberId = symbol is null ? null : _resolver.ResolveMemberId(symbol, input.VariantId);

        foreach (var returnType in returnTypes)
        {
            CollectTypeSyntax(model, input, returnType, sourceTypeId, memberId, publicSurface, "signature", results);
        }

        if (parameters is not null)
        {
            foreach (var parameter in parameters)
            {
                if (parameter.Type is not null)
                {
                    CollectTypeSyntax(
                        model,
                        input,
                        parameter.Type,
                        sourceTypeId,
                        memberId,
                        publicSurface,
                        "signature",
                        results);
                }
            }
        }

        CollectConstraints(model, input, constraintClauses, sourceTypeId, memberId, publicSurface, results);
        CollectAttributes(model, input, attributes, sourceTypeId, memberId, publicSurface, results,
            symbol is IMethodSymbol { MethodKind: MethodKind.Ordinary });
    }

    private void CollectConstraints(
        SemanticModel model,
        SymbolIndexInput input,
        SyntaxList<TypeParameterConstraintClauseSyntax> constraintClauses,
        string sourceTypeId,
        string? sourceMemberId,
        bool publicSurface,
        List<CollectedEvidence> results)
    {
        foreach (var constraint in constraintClauses
                     .SelectMany(clause => clause.Constraints)
                     .OfType<TypeConstraintSyntax>())
        {
            CollectTypeSyntax(
                model,
                input,
                constraint.Type,
                sourceTypeId,
                sourceMemberId,
                publicSurface,
                "constraint",
                results);
        }
    }

    private void CollectAttributes(
        SemanticModel model,
        SymbolIndexInput input,
        SyntaxList<AttributeListSyntax> attributeLists,
        string sourceTypeId,
        string? sourceMemberId,
        bool publicSurface,
        List<CollectedEvidence> results,
        bool ordinaryMethod = false)
    {
        foreach (var attribute in attributeLists.SelectMany(list => list.Attributes))
        {
            var info = model.GetSymbolInfo(attribute, _metadataCancellationToken);
            if (info.Symbol is not IMethodSymbol constructor)
            {
                continue;
            }

            var attributeType = constructor.ContainingType;
            var previousCount = results.Count;
            AddEvidence(
                input,
                attributeType,
                attribute.Name,
                sourceTypeId,
                sourceMemberId,
                publicSurface,
                "attribute",
                results);
            if (_memberFacts is not null && ordinaryMethod && sourceMemberId is not null && _ordinaryMethodIds.Contains(sourceMemberId)
                && results.Count > previousCount && HttpGetDeclaration(model, attribute, constructor, info) is { } declaration)
                _httpGetDeclarations.Add(results[^1].Evidence.Id, declaration);
        }
    }

    private HarnessHttpGetDeclaration? HttpGetDeclaration(SemanticModel model, AttributeSyntax attribute, IMethodSymbol constructor, SymbolInfo info)
    {
        if (attribute.Parent is not AttributeListSyntax list || list.Target is { } target && target.Identifier.ValueText != "method") return null;
        var type = constructor.ContainingType;
        var assembly = type.ContainingAssembly;
        if (constructor.MethodKind != MethodKind.Constructor || constructor.IsStatic || constructor.DeclaredAccessibility != Accessibility.Public
            || type.MetadataName != "HttpGetAttribute" || type.ContainingType is not null
            || type.ContainingNamespace.ToDisplayString() != "Microsoft.AspNetCore.Mvc"
            || type.DeclaredAccessibility != Accessibility.Public || type.Locations.IsEmpty
            || type.Locations.Any(location => !location.IsInMetadata || location.IsInSource)
            || assembly is null || assembly.Name != "Microsoft.AspNetCore.Mvc.Core" || !assembly.Identity.PublicKeyToken.SequenceEqual(MvcPublicKeyToken)
            || info.CandidateReason != CandidateReason.None || !info.CandidateSymbols.IsEmpty
            || !SymbolEqualityComparer.Default.Equals(info.Symbol, constructor)
            || constructor.Parameters.Length > 1
            || constructor.Parameters.Length == 1 && (constructor.Parameters[0].Type.SpecialType != SpecialType.System_String
                || constructor.Parameters[0].RefKind != RefKind.None)) return null;
        if (_tree.HasErrors(model, attribute, _metadataCancellationToken))
            return OmittedHttpGet("semantic-unavailable");
        if (constructor.Parameters.IsEmpty) return OmittedHttpGet("no-template");
        var arguments = attribute.ArgumentList?.Arguments.Where(argument => argument.NameEquals is null).ToArray() ?? [];
        if (arguments.Length != 1 || arguments[0].NameColon is { } name && name.Name.Identifier.ValueText != "template")
            return OmittedHttpGet("semantic-unavailable");
        if (arguments[0].Expression is not LiteralExpressionSyntax literal || !literal.IsKind(SyntaxKind.StringLiteralExpression))
            return OmittedHttpGet("nonliteral-template");
        var template = literal.Token.ValueText;
        if (literal.Span.Length > HarnessHttpGetDeclaration.MaximumLiteralSpanUtf16
            || template.Length > HarnessHttpGetDeclaration.MaximumTemplateUtf16
            || template.Length > HarnessHttpGetDeclaration.MaximumSnapshotTemplateUtf16 - _httpGetTemplateChars)
            return OmittedHttpGet("metadata-budget");
        if (template.Any(char.IsControl)) return OmittedHttpGet("semantic-unavailable");
        try { _ = StrictUtf8.GetByteCount(template); }
        catch (EncoderFallbackException) { return OmittedHttpGet("semantic-unavailable"); }
        _httpGetTemplateChars += template.Length;
        return new(HarnessHttpGetDeclarationState.Saved, template, new(literal.Span.Start, literal.Span.Length));
    }

    private static HarnessHttpGetDeclaration OmittedHttpGet(string reason)
        => new(HarnessHttpGetDeclarationState.Omitted, OmissionReason: reason);

    /// <summary>
    /// Adds a reference for the written type and, recursively, for its type arguments,
    /// tuple elements, array/nullable/pointer element types. Each nested type keeps its
    /// own span so the evidence points at what was written.
    /// </summary>
    private void CollectTypeSyntax(
        SemanticModel model,
        SymbolIndexInput input,
        TypeSyntax syntax,
        string sourceTypeId,
        string? sourceMemberId,
        bool publicSurface,
        string kind,
        List<CollectedEvidence> results)
    {
        var type = model.GetTypeInfo(syntax).Type;

        // Arrays/pointers/nullable wrappers are normalized away: their element type is
        // collected from its own syntax below.
        var primary = NormalizeDefinition(type);
        if (primary is not null)
        {
            AddEvidence(input, primary, syntax, sourceTypeId, sourceMemberId, publicSurface, kind, results);
        }

        foreach (var nested in NestedTypeSyntaxes(syntax))
        {
            CollectTypeSyntax(model, input, nested, sourceTypeId, sourceMemberId, publicSurface, kind, results);
        }
    }

    private static INamedTypeSymbol? NormalizeDefinition(ITypeSymbol? type) => type switch
    {
        null => null,
        INamedTypeSymbol { IsAnonymousType: true } => null,
        INamedTypeSymbol named => named.OriginalDefinition,
        _ => null
    };

    private static IEnumerable<TypeSyntax> NestedTypeSyntaxes(TypeSyntax syntax)
    {
        switch (syntax)
        {
            case GenericNameSyntax generic:
                foreach (var argument in generic.TypeArgumentList.Arguments)
                {
                    yield return argument;
                }

                break;
            case QualifiedNameSyntax qualified when qualified.Right is GenericNameSyntax generic:
                foreach (var argument in generic.TypeArgumentList.Arguments)
                {
                    yield return argument;
                }
                break;
            case AliasQualifiedNameSyntax alias when alias.Name is GenericNameSyntax generic:
                foreach (var argument in generic.TypeArgumentList.Arguments)
                {
                    yield return argument;
                }
                break;
            case ArrayTypeSyntax array:
                yield return array.ElementType;
                break;
            case NullableTypeSyntax nullable:
                yield return nullable.ElementType;
                break;
            case PointerTypeSyntax pointer:
                yield return pointer.ElementType;
                break;
            case TupleTypeSyntax tuple:
                foreach (var element in tuple.Elements)
                {
                    yield return element.Type;
                }

                break;
        }
    }

    private void AddEvidence(
        SymbolIndexInput input,
        ITypeSymbol target,
        SyntaxNode syntax,
        string sourceTypeId,
        string? sourceMemberId,
        bool publicSurface,
        string kind,
        List<CollectedEvidence> results)
    {
        var targetTypeId = _resolver.ResolveTypeId(target, input.VariantId);
        if (targetTypeId is null)
        {
            return;
        }

        var external = !_typesById.TryGetValue(targetTypeId, out var targetType);
        if (external)
        {
            _externalTypes?.Register(targetTypeId, target);
        }

        var tree = syntax.SyntaxTree;
        if (string.IsNullOrEmpty(tree.FilePath))
        {
            return;
        }

        var document = _tree.Resolve(_documents, input.VariantId, tree)
            ?? throw new InvalidOperationException("An evidence tree with a file path must resolve to a document.");
        var span = tree.GetLineSpan(syntax.Span);
        var physicalSpan = new PhysicalSpan(
            syntax.Span.Start,
            syntax.Span.Length,
            span.StartLinePosition.Line,
            span.StartLinePosition.Character,
            span.EndLinePosition.Line,
            span.EndLinePosition.Character);
        var spanKey = $"{physicalSpan.StartLine}:{physicalSpan.StartCharacter}:{physicalSpan.Length}";

        if (!_relations.TryGetValue((sourceTypeId, targetTypeId), out var relationId))
            _relations[(sourceTypeId, targetTypeId)] = relationId = Identity.RelationId("symbolResolved", sourceTypeId, targetTypeId, _profileHash);
        var evidenceId = Identity.EvidenceId(relationId, kind, document.Id, spanKey);
        if (_harnessOwners.TryGetValue(evidenceId, out var owners))
        {
            owners.Add(new(sourceMemberId, publicSurface));
            return;
        }
        _harnessOwners.Add(evidenceId, [new(sourceMemberId, publicSurface)]);

        var contentHash = _contentHashByDocument.TryGetValue(document.Id, out var hash)
            ? hash
            : document.ContentHash;

        results.Add(new CollectedEvidence(
            new EvidenceRecord(
                evidenceId,
                relationId,
                sourceTypeId,
                targetTypeId,
                sourceTypeId,
                sourceMemberId,
                targetTypeId,
                null,
                kind,
                document.Origin,
                document.Id,
                physicalSpan,
                _documents.MappedLocationFor(syntax, span),
                contentHash,
                "resolved",
                publicSurface,
                null),
            SourceVariantId: input.VariantId,
            SourceNamespaceId: NamespaceOf(sourceTypeId),
            TargetVariantId: targetType?.ProjectVariantId,
            TargetNamespaceId: targetType?.NamespaceId,
            TargetIsExternal: external,
            CanonicalSourceMemberId: sourceMemberId,
            TargetSymbol: external
                ? _resolver.DescribeHarnessTarget(target, null, input.VariantId) : null,
            Producer: "roslyn-declaration"));
    }

    private string? NamespaceOf(string typeId)
        => _typesById.TryGetValue(typeId, out var type) ? type.NamespaceId : null;

    private string? TargetVariantOf(string typeId)
        => _typesById.TryGetValue(typeId, out var type) ? type.ProjectVariantId : null;
}
