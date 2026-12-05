// Collects what the code actually uses: object creation, calls, member access, type
// use, and compile-time names. Each body is scanned exactly once (the operation tree
// of that body is visited once, not every descendant root), so a `new Foo()` is one
// piece of evidence instead of a syntax duplicate.
//
// References that cannot be resolved are never promoted to confirmed edges: invalid
// operations, dynamic receivers, and candidate-only symbols are counted and reported
// separately.

namespace SharpDeps.Analysis.Roslyn.Evidence;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;
using SharpDeps.Analysis.Contracts;
using SharpDeps.Analysis.Contracts.Harness;
using SharpDeps.Analysis.Core.Identity;
using SharpDeps.Analysis.Roslyn.Symbols;

/// <summary>Reference kinds that the operation collector does not turn into edges.</summary>
public sealed record OperationCollectionStats(
    int BodiesScanned,
    int UnresolvedOperations,
    int DynamicReferences,
    int CandidateOnlySymbols);

/// <summary>Evidence preserves report-v2; non-null HarnessEvidence is the full immutable harness input.</summary>
public sealed record OperationCollectionResult(
    IReadOnlyList<CollectedEvidence> Evidence,
    OperationCollectionStats Stats,
    IReadOnlyList<CollectedEvidence>? HarnessEvidence = null);

public sealed class OperationDependencyCollector
{
    private const string DiAssembly = "Microsoft.Extensions.DependencyInjection.Abstractions";
    private static readonly byte[] DiPublicKeyToken = [0xad, 0xb9, 0x79, 0x38, 0x29, 0xdd, 0xae, 0x60];
    private readonly SymbolResolver _resolver;
    private readonly SourceDocumentRegistry _documents;
    private readonly Dictionary<string, IndexedType> _typesById;
    private readonly string _profileHash;
    private readonly HashSet<string> _seen = [];

    private readonly ExternalTypeRegistry? _externalTypes;

    public OperationDependencyCollector(
        SymbolResolver resolver,
        SourceDocumentRegistry documents,
        SymbolIndex index,
        string profileHash,
        ExternalTypeRegistry? externalTypes = null)
    {
        _externalTypes = externalTypes;
        _resolver = resolver;
        _documents = documents;
        _typesById = index.Types.ToDictionary(type => type.Id, StringComparer.Ordinal);
        _profileHash = profileHash;
    }

    public OperationCollectionResult Collect(
        IReadOnlyList<SymbolIndexInput> inputs,
        CancellationToken cancellationToken = default)
    {
        var results = new List<CollectedEvidence>();
        var harnessOnlyEvidence = new List<CollectedEvidence>();
        var extensionBindings = new Dictionary<string, HarnessExtensionBinding>(StringComparer.Ordinal);
        var extensionDisplayChars = 0;
        var bodies = 0;
        var unresolved = 0;
        var dynamic = 0;
        var candidateOnly = 0;

        foreach (var input in inputs)
        {
            cancellationToken.ThrowIfCancellationRequested();

            foreach (var tree in input.Compilation.SyntaxTrees)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var model = input.Compilation.GetSemanticModel(tree);

                foreach (var root in BodyRoots(tree))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (model.GetOperation(root) is not { } operation)
                    {
                        continue;
                    }

                    var owner = model.GetEnclosingSymbol(root.SpanStart);
                    bodies++;

                    foreach (var node in new[] { operation }.Concat(operation.Descendants()))
                    {
                        CollectOperation(
                            model,
                            node,
                            input,
                            owner,
                            results,
                            harnessOnlyEvidence,
                            extensionBindings,
                            ref extensionDisplayChars,
                            ref unresolved,
                            ref dynamic,
                            ref candidateOnly,
                            cancellationToken);
                    }

                    // These written types have no dedicated operation (for example a
                    // generic method's type arguments or a local declaration's type).
                    foreach (var syntax in root.DescendantNodesAndSelf())
                    {
                        IEnumerable<TypeSyntax> writtenTypes = syntax switch
                        {
                            TypeArgumentListSyntax arguments => arguments.Arguments,
                            VariableDeclarationSyntax local when local.Parent is not FieldDeclarationSyntax
                                and not EventFieldDeclarationSyntax && !local.Type.IsVar => [local.Type],
                            DeclarationPatternSyntax pattern => [pattern.Type],
                            TypePatternSyntax pattern => [pattern.Type],
                            RecursivePatternSyntax { Type: not null } pattern => [pattern.Type],
                            _ => []
                        };
                        foreach (var written in writtenTypes)
                        {
                            var type = model.GetTypeInfo(written, cancellationToken).Type;
                            if (type is not null)
                            {
                                AddEvidence(input, owner, type, written, "typeUse", results);
                            }
                        }
                    }
                }
            }
        }

        return new OperationCollectionResult(
            results,
            new OperationCollectionStats(bodies, unresolved, dynamic, candidateOnly),
            harnessOnlyEvidence.Count == 0 && extensionBindings.Count == 0 ? null : Array.AsReadOnly(results
                .Select(entry => extensionBindings.TryGetValue(entry.Evidence.Id, out var binding)
                    ? entry with { ExtensionBinding = binding } : entry)
                .Concat(harnessOnlyEvidence).ToArray()));
    }

    /// <summary>
    /// Syntax nodes whose operation tree covers a body exactly once. Lambdas and local
    /// functions are not roots: they are reached from the body that contains them.
    /// </summary>
    private static IEnumerable<SyntaxNode> BodyRoots(SyntaxTree tree)
    {
        foreach (var node in tree.GetRoot().DescendantNodes(descendIntoChildren: _ => true))
        {
            switch (node)
            {
                case BaseMethodDeclarationSyntax method:
                    if (method.Body is not null)
                    {
                        yield return method.Body;
                    }

                    if (method.ExpressionBody is not null)
                    {
                        yield return method.ExpressionBody;
                    }

                    if (method is ConstructorDeclarationSyntax { Initializer: not null } constructor)
                    {
                        yield return constructor.Initializer;
                    }

                    break;

                case AccessorDeclarationSyntax accessor:
                    if (accessor.Body is not null)
                    {
                        yield return accessor.Body;
                    }

                    if (accessor.ExpressionBody is not null)
                    {
                        yield return accessor.ExpressionBody;
                    }

                    break;

                case ArrowExpressionClauseSyntax arrow:
                    // Property/indexer expression bodies; method arrows are covered above.
                    if (arrow.Parent is PropertyDeclarationSyntax or IndexerDeclarationSyntax or EventDeclarationSyntax)
                    {
                        yield return arrow;
                    }

                    break;

                case VariableDeclaratorSyntax { Initializer.Value: not null } declarator
                    when declarator.Parent?.Parent is FieldDeclarationSyntax or EventFieldDeclarationSyntax:
                    yield return declarator.Initializer.Value;
                    break;

                case PropertyDeclarationSyntax { Initializer.Value: not null } property:
                    yield return property.Initializer.Value;
                    break;

                case GlobalStatementSyntax global:
                    // The statement is the operation root; the global statement node
                    // itself has no operation.
                    yield return global.Statement;
                    break;

                case AttributeArgumentSyntax argument:
                    yield return argument.Expression;
                    break;
            }
        }
    }

    private void CollectOperation(
        SemanticModel model,
        IOperation operation,
        SymbolIndexInput input,
        ISymbol? owner,
        List<CollectedEvidence> results,
        List<CollectedEvidence> harnessOnlyEvidence,
        Dictionary<string, HarnessExtensionBinding> extensionBindings,
        ref int extensionDisplayChars,
        ref int unresolved,
        ref int dynamic,
        ref int candidateOnly,
        CancellationToken cancellationToken)
    {
        switch (operation)
        {
            case IObjectCreationOperation creation:
                if (creation.Type is null || creation.Type.TypeKind is TypeKind.Error or TypeKind.Dynamic)
                {
                    unresolved++;
                    return;
                }

                AddEvidence(input, owner, creation.Type, creation.Syntax, "constructs", results, creation.Constructor);
                return;

            case IInvocationOperation invocation:
            {
                var target = invocation.TargetMethod.ReducedFrom ?? invocation.TargetMethod;
                if (target.ContainingType is null
                    || target.ContainingType.TypeKind is TypeKind.Error or TypeKind.Dynamic)
                {
                    unresolved++;
                    return;
                }

                // Virtual and interface calls are recorded against the declaration that
                // the compiler bound to; the runtime implementation is not guessed.
                if (HasCandidatesOnly(model, invocation.Syntax))
                {
                    candidateOnly++;
                    return;
                }

                var previousCount = results.Count;
                AddEvidence(
                    input,
                    owner,
                    target.ContainingType,
                    invocation.Syntax,
                    "calls",
                    results,
                    member: target);
                if (results.Count > previousCount
                    && ExtensionBinding(model, invocation, cancellationToken) is { } binding)
                {
                    if (binding.State == HarnessExtensionBindingState.Saved)
                    {
                        var chars = binding.ReceiverTypeDisplay!.Length + binding.ConstructedMethodDisplay!.Length;
                        if (chars > HarnessExtensionBinding.MaximumSnapshotDisplayUtf16 - extensionDisplayChars)
                            binding = OmittedBinding("metadata-budget");
                        else extensionDisplayChars += chars;
                    }
                    extensionBindings.Add(results[^1].Evidence.Id, binding);
                }
                CollectScopedRegistration(model, invocation, input, owner, harnessOnlyEvidence, cancellationToken);
                return;
            }

            case IMethodReferenceOperation methodReference:
            {
                var target = methodReference.Method.ReducedFrom ?? methodReference.Method;
                if (target.ContainingType is null
                    || target.ContainingType.TypeKind is TypeKind.Error or TypeKind.Dynamic)
                {
                    unresolved++;
                    return;
                }
                if (HasCandidatesOnly(model, methodReference.Syntax))
                {
                    candidateOnly++;
                    return;
                }

                // Taking a delegate/event handler is a reference, not a call to its runtime target.
                // Keep new occurrences out of report-v2 and its external-type registry.
                AddEvidence(input, owner, target.ContainingType, methodReference.Syntax,
                    "memberAccess", harnessOnlyEvidence, member: target, harnessOnly: true);
                return;
            }

            case IPropertyReferenceOperation property:
            {
                var target = property.Property;
                if (target.ContainingType is null)
                {
                    unresolved++;
                    return;
                }

                var info = model.GetSymbolInfo(property.Syntax, cancellationToken);
                if (info.Symbol is null && info.CandidateSymbols.Length > 0)
                {
                    candidateOnly++;
                    return;
                }

                if (target is { IsIndexer: true, ContainingType.IsExtension: true })
                {
                    if (!SymbolEqualityComparer.Default.Equals(info.Symbol, target))
                    {
                        unresolved++;
                        return;
                    }
                    target = target.OriginalDefinition;
                }

                AddEvidence(
                    input,
                    owner,
                    target.ContainingType,
                    property.Syntax,
                    "memberAccess",
                    results,
                    member: target,
                    access: AccessOf(property));
                return;
            }

            case IFieldReferenceOperation field:
                if (field.Field.ContainingType is null)
                {
                    unresolved++;
                    return;
                }

                if (HasCandidatesOnly(model, field.Syntax))
                {
                    candidateOnly++;
                    return;
                }

                AddEvidence(
                    input,
                    owner,
                    field.Field.ContainingType,
                    field.Syntax,
                    "memberAccess",
                    results,
                    member: field.Field,
                    access: AccessOf(field));
                return;

            case IEventReferenceOperation eventReference:
                if (eventReference.Event.ContainingType is null)
                {
                    unresolved++;
                    return;
                }

                AddEvidence(
                    input,
                    owner,
                    eventReference.Event.ContainingType,
                    eventReference.Syntax,
                    "memberAccess",
                    results,
                    member: eventReference.Event,
                    access: AccessOf(eventReference));
                return;

            case ITypeOfOperation typeOf:
                if (typeOf.TypeOperand is null)
                {
                    unresolved++;
                    return;
                }

                AddEvidence(input, owner, typeOf.TypeOperand, typeOf.Syntax, "typeUse", results);
                return;

            case IDefaultValueOperation defaultValue:
                if (defaultValue.Type is null)
                {
                    unresolved++;
                    return;
                }

                AddEvidence(input, owner, defaultValue.Type, defaultValue.Syntax, "typeUse", results);
                return;

            case IArrayCreationOperation array when array.Type is IArrayTypeSymbol arrayType:
                AddEvidence(input, owner, arrayType.ElementType, array.Syntax, "typeUse", results);
                return;

            case IIsTypeOperation isType when isType.TypeOperand is not null:
                AddEvidence(input, owner, isType.TypeOperand, isType.Syntax, "typeUse", results);
                return;

            case IConversionOperation conversion when IsWrittenConversion(conversion):
                if (conversion.Type is null)
                {
                    unresolved++;
                    return;
                }

                AddEvidence(input, owner, conversion.Type, conversion.Syntax, "typeUse", results);
                return;

            case INameOfOperation nameOf:
            {
                // The child identifies the member or type whose name is used; a local or
                // parameter name has no type dependency.
                var referenced = ReferencedTypeOf(nameOf.ChildOperations.FirstOrDefault());
                if (referenced is null)
                {
                    return;
                }

                AddEvidence(input, owner, referenced, nameOf.Syntax, "compileTimeName", results);
                return;
            }

            case IInvalidOperation:
                unresolved++;
                return;

            case ILiteralOperation literal when literal.Type?.TypeKind == TypeKind.Dynamic:
                dynamic++;
                return;

            case IDynamicInvocationOperation or IDynamicMemberReferenceOperation or IDynamicIndexerAccessOperation:
                dynamic++;
                return;

            default:
                // An incompatible method group can have no typed operation but still carry candidate symbols.
                if (operation.Kind == OperationKind.None && HasCandidatesOnly(model, operation.Syntax))
                {
                    candidateOnly++;
                }
                else if (operation.Type?.TypeKind == TypeKind.Error)
                {
                    unresolved++;
                }

                return;
        }
    }

    private static HarnessExtensionBinding? ExtensionBinding(SemanticModel model, IInvocationOperation invocation,
        CancellationToken cancellationToken)
    {
        if (!invocation.TargetMethod.IsExtensionMethod
            || invocation.Syntax is not InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax member }
            || !member.IsKind(SyntaxKind.SimpleMemberAccessExpression)) return null;
        var info = model.GetSymbolInfo(invocation.Syntax, cancellationToken);
        if (info.Symbol is not IMethodSymbol { ReducedFrom: not null } reduced
            || reduced.MethodKind != MethodKind.ReducedExtension || info.CandidateReason != CandidateReason.None
            || !info.CandidateSymbols.IsEmpty) return null;
        var definition = (invocation.TargetMethod.ReducedFrom ?? invocation.TargetMethod).OriginalDefinition;
        if (!SymbolEqualityComparer.Default.Equals(reduced.ReducedFrom.OriginalDefinition, definition)
            || model.GetDiagnostics(invocation.Syntax.Span, cancellationToken).Any(d => d.Severity == DiagnosticSeverity.Error))
            return OmittedBinding("semantic-unavailable");
        var constructed = reduced.GetConstructedReducedFrom();
        if (constructed is null || !constructed.IsStatic || !constructed.IsExtensionMethod || constructed.Parameters.IsEmpty
            || !SymbolEqualityComparer.Default.Equals(constructed.OriginalDefinition, definition))
            return OmittedBinding("semantic-unavailable");
        if (constructed.Arity > 16 || constructed.Parameters.Length > 64) return OmittedBinding("metadata-budget");
        var receiver = model.GetTypeInfo(member.Expression, cancellationToken).Type;
        var nodes = 0;
        if (!ClosedDisplayType(receiver, 0, ref nodes) || !ClosedDisplayType(constructed.ReturnType, 0, ref nodes))
            return OmittedBinding("unsupported-type");
        foreach (var type in constructed.TypeArguments)
            if (!ClosedDisplayType(type, 0, ref nodes)) return OmittedBinding("unsupported-type");
        foreach (var parameter in constructed.Parameters)
            if (!ClosedDisplayType(parameter.Type, 0, ref nodes)) return OmittedBinding("unsupported-type");

        var format = SymbolIndexBuilder.DisplayFormat.WithMiscellaneousOptions(
            SymbolDisplayFormat.FullyQualifiedFormat.MiscellaneousOptions
                | SymbolDisplayMiscellaneousOptions.EscapeKeywordIdentifiers
                | SymbolDisplayMiscellaneousOptions.UseSpecialTypes
                | SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier);
        var receiverDisplay = receiver!.ToDisplayString(format);
        var methodDisplay = constructed.ToDisplayString(format
            .WithMemberOptions(SymbolDisplayMemberOptions.IncludeContainingType | SymbolDisplayMemberOptions.IncludeType
                | SymbolDisplayMemberOptions.IncludeParameters | SymbolDisplayMemberOptions.IncludeRef | SymbolDisplayMemberOptions.IncludeModifiers)
            .WithParameterOptions(SymbolDisplayParameterOptions.IncludeType | SymbolDisplayParameterOptions.IncludeParamsRefOut
                | SymbolDisplayParameterOptions.IncludeName | SymbolDisplayParameterOptions.IncludeExtensionThis)
            .WithGenericsOptions(SymbolDisplayGenericsOptions.IncludeTypeParameters));
        if (receiverDisplay.Length > HarnessExtensionBinding.MaximumReceiverDisplayUtf16
            || methodDisplay.Length > HarnessExtensionBinding.MaximumMethodDisplayUtf16)
            return OmittedBinding("metadata-budget");
        if (string.IsNullOrWhiteSpace(receiverDisplay) || string.IsNullOrWhiteSpace(methodDisplay)
            || receiverDisplay.Any(char.IsControl) || methodDisplay.Any(char.IsControl))
            return OmittedBinding("unsupported-type");
        return new(HarnessExtensionBindingState.Saved, receiverDisplay, methodDisplay);
    }

    private static bool ClosedDisplayType(ITypeSymbol? type, int depth, ref int nodes)
    {
        if (type is null || depth >= 16 || ++nodes > 256) return false;
        if (type is IArrayTypeSymbol array)
            return array.Rank is > 0 and <= 32 && ClosedDisplayType(array.ElementType, depth + 1, ref nodes);
        if (type is not INamedTypeSymbol named || named.IsAnonymousType || named.IsUnboundGenericType
            || named.TypeKind is TypeKind.Error or TypeKind.Dynamic) return false;
        if (named.ContainingType is not null && !ClosedDisplayType(named.ContainingType, depth + 1, ref nodes)) return false;
        foreach (var argument in named.TypeArguments)
            if (!ClosedDisplayType(argument, depth + 1, ref nodes)) return false;
        return true;
    }

    private static HarnessExtensionBinding OmittedBinding(string reason)
        => new(HarnessExtensionBindingState.Omitted, OmissionReason: reason);

    private void CollectScopedRegistration(SemanticModel model, IInvocationOperation invocation,
        SymbolIndexInput input, ISymbol? owner, List<CollectedEvidence> results, CancellationToken cancellationToken)
    {
        if (invocation.TargetMethod.Name != "AddScoped") return;
        var info = model.GetSymbolInfo(invocation.Syntax, cancellationToken);
        if (info.Symbol is not IMethodSymbol bound || info.CandidateReason != CandidateReason.None
            || !info.CandidateSymbols.IsEmpty || bound.TypeArguments.Length != 2) return;
        var definition = (bound.ReducedFrom ?? bound).OriginalDefinition;
        var assembly = definition.ContainingAssembly;
        if (definition.Name != "AddScoped" || !definition.IsStatic || !definition.IsExtensionMethod
            || definition.MethodKind != MethodKind.Ordinary || definition.Arity != 2
            || definition.DeclaredAccessibility != Accessibility.Public || definition.Locations.IsEmpty
            || definition.Locations.Any(location => !location.IsInMetadata || location.IsInSource)
            || definition.Parameters.Length != 1 || definition.Parameters[0].RefKind != RefKind.None
            || definition.ContainingType is not { } declaringType
            || declaringType.DeclaredAccessibility != Accessibility.Public
            || declaringType.MetadataName != "ServiceCollectionServiceExtensions"
            || declaringType.ContainingType is not null
            || definition.ContainingNamespace.ToDisplayString() != "Microsoft.Extensions.DependencyInjection"
            || assembly is null || assembly.Name != DiAssembly || !assembly.Identity.PublicKeyToken.SequenceEqual(DiPublicKeyToken)
            || !SymbolEqualityComparer.Default.Equals(definition,
                (invocation.TargetMethod.ReducedFrom ?? invocation.TargetMethod).OriginalDefinition)
            || definition.Parameters[0].Type is not INamedTypeSymbol collection
            || collection.MetadataName != "IServiceCollection" || collection.Arity != 0
            || collection.ContainingType is not null
            || collection.ContainingNamespace.ToDisplayString() != "Microsoft.Extensions.DependencyInjection"
            || !SymbolEqualityComparer.Default.Equals(collection.ContainingAssembly, assembly)
            || !SymbolEqualityComparer.Default.Equals(definition.ReturnType, collection)
            || _resolver.ResolveCanonicalMemberId(owner, input.VariantId) is null) return;

        if (!ConcreteNamedType(bound.TypeArguments[0], out var service)
            || !ConcreteNamedType(bound.TypeArguments[1], out var implementation)
            || _resolver.ResolveTypeId(service, input.VariantId) is null
            || _resolver.ResolveTypeId(implementation, input.VariantId) is null
            || _resolver.DescribeHarnessTarget(service, null, input.VariantId) is not { } serviceTarget
            || _resolver.DescribeHarnessTarget(implementation, null, input.VariantId) is not { } implementationTarget
            || model.GetDiagnostics(invocation.Syntax.Span, cancellationToken).Any(d => d.Severity == DiagnosticSeverity.Error))
            return;

        var pair = new List<CollectedEvidence>(2);
        AddEvidence(input, owner, service, invocation.Syntax, "registers_scoped_service", pair, harnessOnly: true);
        AddEvidence(input, owner, implementation, invocation.Syntax, "registers_scoped_implementation", pair, harnessOnly: true);
        if (pair.Count != 2)
        {
            foreach (var entry in pair) _seen.Remove(entry.Evidence.Id);
            return;
        }
        results.Add(pair[0] with
        {
            TargetIsExternal = _resolver.IsExternal(service, input.VariantId),
            TargetSymbol = _resolver.IsExternal(service, input.VariantId) ? serviceTarget : null,
            Producer = "roslyn-di-registration"
        });
        results.Add(pair[1] with
        {
            TargetIsExternal = _resolver.IsExternal(implementation, input.VariantId),
            TargetSymbol = _resolver.IsExternal(implementation, input.VariantId) ? implementationTarget : null,
            Producer = "roslyn-di-registration"
        });
    }

    private static bool ConcreteNamedType(ITypeSymbol type, out INamedTypeSymbol named)
    {
        named = null!;
        if (type is not INamedTypeSymbol candidate || !candidate.IsReferenceType
            || candidate.TypeKind is TypeKind.Error or TypeKind.Dynamic || candidate.IsAnonymousType) return false;
        for (INamedTypeSymbol? current = candidate; current is not null; current = current.ContainingType)
            if (current.Arity != 0 || current.IsUnboundGenericType) return false;
        named = candidate;
        return true;
    }

    /// <summary>Classifies the referenced storage, not its receiver or an index argument.</summary>
    private static string? AccessOf(IOperation reference)
    {
        for (var ancestor = reference.Parent; ancestor is not null; ancestor = ancestor.Parent)
            if (ancestor is INameOfOperation) return null;

        var storage = reference;
        // A tuple assignment writes its elements; receivers inside those elements still read.
        while (storage.Parent is ITupleOperation or IParenthesizedOperation)
            storage = storage.Parent;
        return storage.Parent switch
        {
            ICompoundAssignmentOperation compound when compound.Target == storage => "readWrite",
            ICoalesceAssignmentOperation coalesce when coalesce.Target == storage => "readWrite",
            IAssignmentOperation assignment when assignment.Target == storage => "write",
            IIncrementOrDecrementOperation increment when increment.Target == storage => "readWrite",
            IArgumentOperation argument when argument.Value == storage => argument.Parameter?.RefKind switch
            {
                RefKind.Out => "write",
                RefKind.Ref => "readWrite",
                _ => "read"
            },
            IEventAssignmentOperation assignment when assignment.EventReference == storage => "write",
            _ => "read"
        };
    }

    private static bool IsWrittenConversion(IConversionOperation conversion)
        => !conversion.Conversion.IsImplicit
           && conversion.Syntax is CastExpressionSyntax or BinaryExpressionSyntax or ForEachStatementSyntax or
               VariableDeclarationSyntax;

    /// <summary>The type a referenced symbol belongs to, for compile-time names.</summary>
    private static ITypeSymbol? ReferencedTypeOf(IOperation? operation) => operation switch
    {
        null => null,
        IPropertyReferenceOperation property => property.Property.ContainingType,
        IFieldReferenceOperation field => field.Field.ContainingType,
        IEventReferenceOperation eventReference => eventReference.Event.ContainingType,
        IMethodReferenceOperation method => method.Method.ContainingType,
        IInvocationOperation invocation => invocation.TargetMethod.ContainingType,
        IObjectCreationOperation creation => creation.Type,
        ITypeOfOperation typeOf => typeOf.TypeOperand,
        // Locals and parameters are names, not type dependencies.
        ILocalReferenceOperation or IParameterReferenceOperation => null,
        _ => null
    };

    /// <summary>True when the syntax bound to candidates only (no confirmed symbol).</summary>
    private static bool HasCandidatesOnly(SemanticModel model, SyntaxNode? syntax)
    {
        if (syntax is null)
        {
            return false;
        }

        var info = model.GetSymbolInfo(syntax);
        return info.Symbol is null && info.CandidateSymbols.Length > 0;
    }

    private void AddEvidence(
        SymbolIndexInput input,
        ISymbol? owner,
        ITypeSymbol target,
        SyntaxNode? syntax,
        string kind,
        List<CollectedEvidence> results,
        ISymbol? member = null,
        string? access = null,
        bool harnessOnly = false)
    {
        if (syntax is null)
        {
            return;
        }

        var sourceTypeId = SourceTypeIdOf(owner, input);
        if (sourceTypeId is null)
        {
            return;
        }

        var targetTypeId = _resolver.ResolveTypeId(target, input.VariantId);
        if (targetTypeId is null)
        {
            return;
        }

        if (!harnessOnly && !_typesById.ContainsKey(targetTypeId))
        {
            _externalTypes?.Register(targetTypeId, SymbolResolver.ReportDisplayName(target));
        }

        var tree = syntax.SyntaxTree;
        if (string.IsNullOrEmpty(tree.FilePath))
        {
            return;
        }

        var document = _documents.ResolveTreeDocument(input.VariantId, tree)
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

        var relationId = Identity.RelationId("symbolResolved", sourceTypeId, targetTypeId, _profileHash);
        var evidenceId = Identity.EvidenceId(relationId, kind, document.Id, spanKey);
        if (!_seen.Add(evidenceId))
        {
            return;
        }

        var sourceMemberId = _resolver.ResolveMemberId(owner, input.VariantId);
        var targetMemberId = member is null ? null : _resolver.ResolveMemberId(member, input.VariantId);
        var contentHash = document.ContentHash;

        results.Add(new CollectedEvidence(
            new EvidenceRecord(
                evidenceId,
                relationId,
                sourceTypeId,
                targetTypeId,
                sourceTypeId,
                sourceMemberId,
                targetTypeId,
                targetMemberId,
                kind,
                document.Origin,
                document.Id,
                physicalSpan,
                _documents.MappedLocationFor(syntax),
                contentHash,
                "resolved",
                PublicSurface.IsExternallyVisible(owner),
                null),
            SourceVariantId: input.VariantId,
            SourceNamespaceId: NamespaceOf(sourceTypeId),
            TargetVariantId: TargetVariantOf(targetTypeId),
            TargetNamespaceId: NamespaceOf(targetTypeId),
            TargetIsExternal: !_typesById.ContainsKey(targetTypeId),
            CanonicalSourceMemberId: _resolver.ResolveCanonicalMemberId(owner, input.VariantId),
            CanonicalTargetMemberId: _resolver.ResolveCanonicalTargetMemberId(member, input.VariantId),
            Access: access,
            TargetSymbol: !_typesById.ContainsKey(targetTypeId)
                ? _resolver.DescribeHarnessTarget(target, member, input.VariantId) : null,
            Producer: "roslyn-operation"));

    }

    /// <summary>
    /// Owner of the reference: accessors are attributed to the property or event they
    /// belong to, lambdas and local functions to the member that contains them.
    /// </summary>
    private static string? SourceTypeIdOf(ISymbol? owner, SymbolIndexInput input)
    {
        var containingType = owner switch
        {
            INamedTypeSymbol type => type,
            IMethodSymbol { AssociatedSymbol: not null } accessor => accessor.AssociatedSymbol!.ContainingType,
            _ => owner?.ContainingType
        };

        return containingType is null
            ? null
            : Identity.TypeId(input.VariantId, SymbolIndexBuilder.TypeKeyOf(containingType));
    }

    private string? NamespaceOf(string typeId)
        => _typesById.TryGetValue(typeId, out var type) ? type.NamespaceId : null;

    private string? TargetVariantOf(string typeId)
        => _typesById.TryGetValue(typeId, out var type) ? type.ProjectVariantId : null;
}
