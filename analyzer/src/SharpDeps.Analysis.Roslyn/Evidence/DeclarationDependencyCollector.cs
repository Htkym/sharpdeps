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
        if (node is not (BaseTypeDeclarationSyntax or DelegateDeclarationSyntax) ||
            model.GetDeclaredSymbol(node, _metadataCancellationToken) is not INamedTypeSymbol symbol) return;
        if (node is TypeDeclarationSyntax syntax) CollectTypeFacts(input, symbol, syntax);
        var id = Identity.TypeId(input.VariantId, SymbolIndexBuilder.TypeKeyOf(symbol));
        if (!_tree.Index.Types.ContainsKey(id)) return;
        var owner = new EvidenceTree.Owner(id, null, null, PublicSurface.IsExternallyVisible(symbol));
        if (node is DelegateDeclarationSyntax callback)
        {
            Signature(model, input, owner, callback.ReturnType, callback.ParameterList.Parameters, callback.ConstraintClauses);
            Attributes(model, input, owner, callback.AttributeLists);
            return;
        }

        var type = (BaseTypeDeclarationSyntax)node;
        if (type.BaseList is { } bases)
            foreach (var parent in bases.Types) CollectType(model, input, owner, parent.Type, null);
        Attributes(model, input, owner, type.AttributeLists);
        if (type is not TypeDeclarationSyntax named) return;
        Constraints(model, input, owner, named.ConstraintClauses);
        if (named is RecordDeclarationSyntax { ParameterList.Parameters: [var first, ..] } record)
        {
            var constructor = _tree.Resolver.ResolveMemberId(model.GetDeclaredSymbol(first, _metadataCancellationToken), input.VariantId);
            Signature(model, input, new(id, constructor, constructor, owner.PublicSurface), null, record.ParameterList.Parameters);
        }
        else if (named is UnionDeclarationSyntax { ParameterList: { } cases })
            Signature(model, input, owner, null, cases.Parameters);
        foreach (var member in named.Members) CollectMember(model, input, member, id);
    }

    internal CollectedEvidence[] Finish()
        => _results.Select(entry => entry with
        {
            HarnessDeclarationOwners = _harnessOwners[entry.Evidence.Id] is { Count: 1 } single
                ? single.AsReadOnly()
                : Array.AsReadOnly(_harnessOwners[entry.Evidence.Id].Distinct()
                    .OrderBy(owner => owner.SourceMemberId, StringComparer.Ordinal).ToArray())
        }).Concat(_memberFacts).ToArray();

    private void CollectTypeFacts(SymbolIndexInput input, INamedTypeSymbol namedType, TypeDeclarationSyntax syntax)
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
                AddMemberFact(input, source, target, site, span, "implements");
            }
        }
        _tree.Endpoints.CollectDeclaration(input, namedType, syntax, _memberFacts);
    }

    private void CollectMemberFacts(SymbolIndexInput input, ISymbol symbol, SyntaxNode declaration, TextSpan span)
    {
        _tree.Endpoints.CollectDeclaration(input, symbol, declaration, _memberFacts);
        switch (symbol)
        {
            case IMethodSymbol method:
                AddMemberFact(input, method, method.OverriddenMethod, declaration, span, "overrides");
                foreach (var target in method.ExplicitInterfaceImplementations)
                    AddMemberFact(input, method, target, declaration, span, "implements_explicitly");
                break;
            case IPropertySymbol property:
                AddMemberFact(input, property, property.OverriddenProperty, declaration, span, "overrides");
                foreach (var target in property.ExplicitInterfaceImplementations)
                    AddMemberFact(input, property, target, declaration, span, "implements_explicitly");
                break;
            case IEventSymbol @event:
                AddMemberFact(input, @event, @event.OverriddenEvent, declaration, span, "overrides");
                foreach (var target in @event.ExplicitInterfaceImplementations)
                    AddMemberFact(input, @event, target, declaration, span, "implements_explicitly");
                break;
        }
    }

    private void AddMemberFact(SymbolIndexInput input, ISymbol source, ISymbol? target,
        SyntaxNode declaration, TextSpan writtenSpan, string kind)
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
        _memberFacts.Add(new CollectedEvidence(
            new(evidenceId, relationId, sourceTypeId, targetTypeId, sourceMemberId, targetMemberId, kind,
                document.Origin, document.Id, physicalSpan, null, contentHash, "resolved", PublicSurface.IsExternallyVisible(source)),
            ownerVariant, indexedTarget?.ProjectVariantId, external,
            CanonicalSourceMemberId: sourceMemberId,
            CanonicalTargetMemberId: targetMemberId,
            TargetSymbol: external ? _tree.Resolver.DescribeHarnessTarget(targetType, target, input.VariantId) : null,
            Producer: "roslyn-declaration"));
    }

    private void CollectMember(SemanticModel model, SymbolIndexInput input, MemberDeclarationSyntax member, string sourceTypeId)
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
                CollectMemberFacts(input, symbol, declaration, memberSpan);
            var id = _tree.Resolver.ResolveMemberId(symbol, input.VariantId);
            var owner = new EvidenceTree.Owner(sourceTypeId, id, id, PublicSurface.IsExternallyVisible(symbol));
            Signature(model, input, owner, type, parameters, constraints);
            Attributes(model, input, owner, member.AttributeLists, symbol is IMethodSymbol { MethodKind: MethodKind.Ordinary });
        }
    }

    private void Signature(SemanticModel model, SymbolIndexInput input, EvidenceTree.Owner owner,
        TypeSyntax? type, SeparatedSyntaxList<ParameterSyntax> parameters, SyntaxList<TypeParameterConstraintClauseSyntax> constraints = default)
    {
        if (type != null) CollectType(model, input, owner, type, "signature");
        foreach (var parameter in parameters)
            if (parameter.Type is { } value) CollectType(model, input, owner, value, "signature");
        Constraints(model, input, owner, constraints);
    }

    private void Constraints(SemanticModel model, SymbolIndexInput input, EvidenceTree.Owner owner,
        SyntaxList<TypeParameterConstraintClauseSyntax> clauses)
    {
        foreach (var clause in clauses)
        foreach (var constraint in clause.Constraints)
            if (constraint is TypeConstraintSyntax value) CollectType(model, input, owner, value.Type, "constraint");
    }

    private void Attributes(SemanticModel model, SymbolIndexInput input, EvidenceTree.Owner owner,
        SyntaxList<AttributeListSyntax> lists, bool ordinaryMethod = false)
    {
        foreach (var list in lists)
        foreach (var attribute in list.Attributes)
        {
            var info = model.GetSymbolInfo(attribute, _metadataCancellationToken);
            if (info.Symbol is not IMethodSymbol constructor) continue;
            var count = _results.Count;
            AddEvidence(input, owner, constructor.ContainingType, attribute.Name, "attribute");
            if (ordinaryMethod && owner.MemberId != null && _tree.Index.Methods.Contains(owner.MemberId)
                && _results.Count > count && HttpGetDeclaration(model, attribute, constructor, info) is { } declaration)
                _results[^1] = _results[^1] with { HttpGetDeclaration = declaration };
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

    private void CollectType(SemanticModel model, SymbolIndexInput input, EvidenceTree.Owner owner, TypeSyntax syntax, string? kind)
    {
        var type = model.GetTypeInfo(syntax, _metadataCancellationToken).Type;
        kind ??= type?.TypeKind == TypeKind.Interface ? "implements" : "inherits";
        if (type is INamedTypeSymbol { IsAnonymousType: false } named)
        {
            AddEvidence(input, owner, named.OriginalDefinition, syntax, kind);
        }
        switch (syntax)
        {
            case ArrayTypeSyntax array: Nested(array.ElementType); break;
            case NullableTypeSyntax nullable: Nested(nullable.ElementType); break;
            case PointerTypeSyntax pointer: Nested(pointer.ElementType); break;
            case TupleTypeSyntax tuple:
                foreach (var element in tuple.Elements) Nested(element.Type);
                break;
            default:
                var name = syntax switch
                {
                    QualifiedNameSyntax qualified => qualified.Right,
                    AliasQualifiedNameSyntax alias => alias.Name,
                    _ => syntax
                };
                if (name is GenericNameSyntax generic)
                    foreach (var argument in generic.TypeArgumentList.Arguments) Nested(argument);
                break;
        }

        void Nested(TypeSyntax value) => CollectType(model, input, owner, value,
            kind is "inherits" or "implements" ? "signature" : kind);
    }

    private void AddEvidence(SymbolIndexInput input, EvidenceTree.Owner owner, ITypeSymbol target, SyntaxNode syntax, string kind)
    {
        if (_tree.TypeReference(input.VariantId, owner, target, syntax, kind, declaration: true) is not { } row) return;
        if (!_harnessOwners.TryGetValue(row.Evidence.Id, out var owners))
        {
            _harnessOwners.Add(row.Evidence.Id, owners = []);
            _results.Add(row);
        }
        owners.Add(new(owner.MemberId, owner.PublicSurface));
    }
}
