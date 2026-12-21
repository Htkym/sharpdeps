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

public sealed class DeclarationDependencyCollector
{
    private static readonly byte[] MvcPublicKeyToken = [0xad, 0xb9, 0x79, 0x38, 0x29, 0xdd, 0xae, 0x60];
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private readonly EvidenceTree _tree;
    private readonly HashSet<string> _harnessSeen = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<HarnessDeclarationOwner>> _harnessOwners = new(StringComparer.Ordinal);
    private readonly List<CollectedEvidence> _results = [];
    private readonly List<CollectedEvidence> _memberFacts = [];
    private int _httpGetTemplateChars;
    private CancellationToken _metadataCancellationToken;

    public DeclarationDependencyCollector(
        SymbolResolver resolver,
        SourceDocumentRegistry documents,
        SymbolIndex index,
        string profileHash) : this(new EvidenceTree(resolver, documents, resolver.Lookup(index), profileHash))
    {
    }

    internal DeclarationDependencyCollector(EvidenceTree tree) => _tree = tree;

    public IReadOnlyList<CollectedEvidence> Collect(
        IReadOnlyList<SymbolIndexInput> inputs,
        CancellationToken cancellationToken = default)
    {
        Begin(cancellationToken);
        foreach (var input in inputs)
        foreach (var tree in input.EvidenceTrees(_tree.Documents))
            CollectTree(input, tree);
        return Finish();
    }

    internal void CollectTree(SymbolIndexInput input, SyntaxTree tree)
    {
        _metadataCancellationToken.ThrowIfCancellationRequested();
        var model = input.Compilation.GetSemanticModel(tree);
        _tree.Begin(input, tree, _metadataCancellationToken);
        foreach (var node in tree.GetRoot(_metadataCancellationToken).DescendantNodes()) Visit(model, input, node);
    }

    internal void Begin(CancellationToken token)
    {
        _results.Clear();
        _memberFacts.Clear();
        _harnessSeen.Clear();
        _harnessOwners.Clear();
        _httpGetTemplateChars = 0;
        _metadataCancellationToken = token;
    }

    internal void Visit(SemanticModel model, SymbolIndexInput input, SyntaxNode node)
    {
        if (node is GenericNameSyntax { Identifier.ValueText: "IHubContext" } hub
            && model.GetTypeInfo(hub).Type is INamedTypeSymbol { TypeArguments.Length: > 0 } context
            && context.ContainingNamespace.ToDisplayString() == "Microsoft.AspNetCore.SignalR"
            && hub.FirstAncestorOrSelf<TypeDeclarationSyntax>() is { } containingType)
            _tree.Endpoints.Add(input, model.GetDeclaredSymbol(containingType), hub, _memberFacts, "uses_hub_context", context.TypeArguments[0]);
        if (node is BaseTypeDeclarationSyntax type) CollectTypeDeclaration(model, input, type, _results);
        if (node is DelegateDeclarationSyntax declaration) CollectDelegate(model, input, declaration, _results);
    }

    internal CollectedEvidence[] Finish()
        => _results.Select(entry => entry with
        {
            HarnessDeclarationOwners = _harnessOwners[entry.Evidence.Id] is { Count: 1 } single
                ? single.AsReadOnly()
                : Array.AsReadOnly(_harnessOwners[entry.Evidence.Id].Distinct()
                    .OrderBy(owner => owner.SourceMemberId, StringComparer.Ordinal).ToArray())
        }).Concat(_memberFacts).ToArray();

    private void CollectTypeFacts(SymbolIndexInput input, INamedTypeSymbol namedType, TypeDeclarationSyntax syntax,
        List<CollectedEvidence> results)
    {
        foreach (var contract in namedType.AllInterfaces)
        {
            if (_tree.Resolver.IsExternal(contract, input.VariantId)) continue;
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
        _tree.Endpoints.CollectDeclaration(input, namedType, syntax, results);
    }

    private void CollectMemberFacts(SymbolIndexInput input, ISymbol symbol, SyntaxNode declaration, TextSpan span,
        List<CollectedEvidence> results)
    {
        _tree.Endpoints.CollectDeclaration(input, symbol, declaration, results);
        switch (symbol)
        {
            case IMethodSymbol method:
                AddMemberFact(input, method, method.OverriddenMethod, declaration, span, "overrides", results);
                foreach (var target in method.ExplicitInterfaceImplementations)
                    AddMemberFact(input, method, target, declaration, span, "implements_explicitly", results);
                break;
            case IPropertySymbol property:
                AddMemberFact(input, property, property.OverriddenProperty, declaration, span, "overrides", results);
                foreach (var target in property.ExplicitInterfaceImplementations)
                    AddMemberFact(input, property, target, declaration, span, "implements_explicitly", results);
                break;
            case IEventSymbol @event:
                AddMemberFact(input, @event, @event.OverriddenEvent, declaration, span, "overrides", results);
                foreach (var target in @event.ExplicitInterfaceImplementations)
                    AddMemberFact(input, @event, target, declaration, span, "implements_explicitly", results);
                break;
        }
    }

    private void AddMemberFact(SymbolIndexInput input, ISymbol source, ISymbol? target,
        SyntaxNode declaration, TextSpan writtenSpan, string kind, List<CollectedEvidence> results)
    {
        if (target?.ContainingType is not { } targetType
            || _tree.Resolver.ResolveTypeId(source.ContainingType, input.VariantId) is not { } sourceTypeId
            || !_tree.Index.Types.TryGetValue(sourceTypeId, out var owner)
            || _tree.Resolver.ResolveCanonicalMemberId(source, input.VariantId) is not { } sourceMemberId
            || _tree.Resolver.ResolveTypeId(targetType, input.VariantId) is not { } targetTypeId
            || _tree.Resolver.ResolveCanonicalTargetMemberId(target, input.VariantId) is not { } targetMemberId)
            return;
        var ownerVariant = owner.ProjectVariantId;
        var tree = declaration.SyntaxTree;
        if (string.IsNullOrEmpty(tree.FilePath) || writtenSpan.IsEmpty) return;
        var document = _tree.Document(ownerVariant, tree);
        var physicalSpan = EvidenceTree.Position(writtenSpan, tree.GetLineSpan(writtenSpan, _metadataCancellationToken));
        var relationId = Identity.RelationId("symbolResolved", sourceMemberId, targetMemberId, _tree.ProfileHash);
        var evidenceId = Identity.EvidenceId(relationId, kind, document.Id,
            $"{physicalSpan.StartLine}:{physicalSpan.StartCharacter}:{physicalSpan.Length}");
        if (!_harnessSeen.Add(evidenceId)) return;
        var external = _tree.Resolver.IsExternal(targetType, input.VariantId);
        var indexedTarget = _tree.Index.Types.GetValueOrDefault(targetTypeId);
        var contentHash = _tree.Index.Hashes.GetValueOrDefault(document.Id, document.ContentHash);
        results.Add(new CollectedEvidence(
            new EvidenceRecord(evidenceId, relationId, sourceTypeId, targetTypeId,
                sourceTypeId, sourceMemberId, targetTypeId, targetMemberId, kind, document.Origin,
                document.Id, physicalSpan, null, contentHash, "resolved",
                PublicSurface.IsExternallyVisible(source), null),
            SourceVariantId: ownerVariant,
            SourceNamespaceId: owner.NamespaceId,
            TargetVariantId: indexedTarget?.ProjectVariantId,
            TargetNamespaceId: indexedTarget?.NamespaceId,
            TargetIsExternal: external,
            CanonicalSourceMemberId: sourceMemberId,
            CanonicalTargetMemberId: targetMemberId,
            TargetSymbol: external ? _tree.Resolver.DescribeHarnessTarget(targetType, target, input.VariantId) : null,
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

        if (declaration is TypeDeclarationSyntax named)
            CollectTypeFacts(input, type, named, _memberFacts);
        var sourceTypeId = Identity.TypeId(input.VariantId, SymbolIndexBuilder.TypeKeyOf(type));
        if (!_tree.Index.Types.ContainsKey(sourceTypeId))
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
                ? _tree.Resolver.ResolveMemberId(model.GetDeclaredSymbol(record.ParameterList.Parameters[0]), input.VariantId)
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
        if (!_tree.Index.Types.ContainsKey(sourceTypeId))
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

    private void CollectMember(SemanticModel model, SymbolIndexInput input, MemberDeclarationSyntax member,
        string sourceTypeId, List<CollectedEvidence> results)
    {
        switch (member)
        {
            case MethodDeclarationSyntax method:
                Emit(method, method.ReturnType, method.ExplicitInterfaceSpecifier?.Span ?? method.Identifier.Span,
                    method.ParameterList.Parameters, method.ConstraintClauses);
                break;
            case ConstructorDeclarationSyntax constructor:
                Emit(constructor, null, constructor.Identifier.Span, constructor.ParameterList.Parameters);
                break;
            case PropertyDeclarationSyntax property:
                Emit(property, property.Type, property.ExplicitInterfaceSpecifier?.Span ?? property.Identifier.Span);
                break;
            case IndexerDeclarationSyntax indexer:
                Emit(indexer, indexer.Type, indexer.ExplicitInterfaceSpecifier?.Span ?? indexer.ThisKeyword.Span,
                    indexer.ParameterList.Parameters);
                break;
            case EventDeclarationSyntax @event:
                Emit(@event, @event.Type, @event.ExplicitInterfaceSpecifier?.Span ?? @event.Identifier.Span);
                break;
            case BaseFieldDeclarationSyntax field:
                foreach (var variable in field.Declaration.Variables)
                    Emit(variable, field.Declaration.Type, field is EventFieldDeclarationSyntax ? variable.Identifier.Span : default);
                break;
            case OperatorDeclarationSyntax op:
                Emit(op, op.ReturnType, default, op.ParameterList.Parameters);
                break;
            case ConversionOperatorDeclarationSyntax conversion:
                Emit(conversion, conversion.Type, default, conversion.ParameterList.Parameters);
                break;
        }

        void Emit(SyntaxNode declaration, TypeSyntax? type, TextSpan memberSpan,
            SeparatedSyntaxList<ParameterSyntax> parameters = default, SyntaxList<TypeParameterConstraintClauseSyntax> constraints = default)
        {
            var symbol = model.GetDeclaredSymbol(declaration, _metadataCancellationToken);
            if (!memberSpan.IsEmpty && symbol is { IsImplicitlyDeclared: false })
                CollectMemberFacts(input, symbol, declaration, memberSpan, _memberFacts);
            var visible = PublicSurface.IsExternallyVisible(symbol);
            var id = _tree.Resolver.ResolveMemberId(symbol, input.VariantId);
            if (type is not null)
                CollectTypeSyntax(model, input, type, sourceTypeId, id, visible, "signature", results);
            foreach (var parameter in parameters)
                if (parameter.Type is { } value)
                    CollectTypeSyntax(model, input, value, sourceTypeId, id, visible, "signature", results);
            CollectConstraints(model, input, constraints, sourceTypeId, id, visible, results);
            CollectAttributes(model, input, member.AttributeLists, sourceTypeId, id, visible, results,
                symbol is IMethodSymbol { MethodKind: MethodKind.Ordinary });
        }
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
            if (ordinaryMethod && sourceMemberId is not null && _tree.Index.Methods.Contains(sourceMemberId)
                && results.Count > previousCount && HttpGetDeclaration(model, attribute, constructor, info) is { } declaration)
                results[^1] = results[^1] with { HttpGetDeclaration = declaration };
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
        var source = new EvidenceTree.Owner(sourceTypeId, _tree.Index.Types.GetValueOrDefault(sourceTypeId)?.NamespaceId,
            sourceMemberId, sourceMemberId, publicSurface);
        if (_tree.TypeReference(input.VariantId, source, target, syntax, kind, declaration: true) is not { } row) return;
        if (_harnessOwners.TryGetValue(row.Evidence.Id, out var owners))
        {
            owners.Add(new(sourceMemberId, publicSurface));
            return;
        }
        _harnessOwners.Add(row.Evidence.Id, [new(sourceMemberId, publicSurface)]);
        results.Add(row);
    }
}
