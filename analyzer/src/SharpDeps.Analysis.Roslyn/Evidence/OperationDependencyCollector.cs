// Collects what the code actually uses: object creation, calls, member access, type
// use, and compile-time names. Each body is scanned exactly once (the operation tree
// of that body is visited once, not every descendant root), so a `new Foo()` is one
// piece of evidence instead of a syntax duplicate.
//
// References that cannot be resolved are never promoted to confirmed edges: invalid
// operations, dynamic receivers, and candidate-only symbols are counted and reported
// separately.

namespace SharpDeps.Analysis.Roslyn.Evidence;

using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;
using Microsoft.CodeAnalysis.Text;
using SharpDeps.Analysis.Contracts;
using SharpDeps.Analysis.Contracts.Harness;
using SharpDeps.Analysis.Core.Diagnostics;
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
    IReadOnlyList<CollectedEvidence>? HarnessEvidence = null)
{
    internal CallSite[]? Calls { get; init; }
    internal OperationPartition? Partition { get; init; }
    internal int ReusedTrees { get; init; }
    internal CollectedEvidence[] Declarations { get; init; } = [];
}

internal enum CallSiteKind : byte { Existing, Argument, Return, ReturnWithComparison }
internal sealed record CallSite(int Start, int ReceiverLength, int Index, string? Method, CallSiteKind Kind)
{
    internal bool IsReturn => Kind is CallSiteKind.Return or CallSiteKind.ReturnWithComparison;
}

internal sealed record OperationSlice(int Primary, int Additional, OperationCollectionStats Stats, CallSite[]? Calls = null,
    byte[]? DeclarationHash = null);
internal sealed record OperationPartition(string Declarations, OperationSlice[] Trees, string? Layout = null,
    HarnessTargetSymbol[]? StringMethods = null);

public sealed class OperationDependencyCollector
{
    private const string DiAssembly = "Microsoft.Extensions.DependencyInjection.Abstractions";
    private static readonly byte[] DiPublicKeyToken = [0xad, 0xb9, 0x79, 0x38, 0x29, 0xdd, 0xae, 0x60];
    private readonly EndpointFacts _endpoints;
    private readonly EvidenceTree _tree = new();
    private readonly SymbolResolver _resolver;
    private readonly SymbolIndex _index;
    private readonly SourceDocumentRegistry _documents;
    private readonly Dictionary<string, IndexedType> _typesById;
    private readonly string _profileHash;
    private readonly HashSet<string> _seen = [];
    private readonly Dictionary<(string Source, string Target), string> _relations = [];

    private readonly ExternalTypeRegistry? _externalTypes;

    public OperationDependencyCollector(
        SymbolResolver resolver,
        SourceDocumentRegistry documents,
        SymbolIndex index,
        string profileHash,
        ExternalTypeRegistry? externalTypes = null)
    {
        _externalTypes = externalTypes;
        _endpoints = new(resolver, documents, profileHash);
        _resolver = resolver;
        _index = index;
        _documents = documents;
        _typesById = resolver.Lookup(index).Types;
        _profileHash = profileHash;
    }

    private OperationDependencyCollector(OperationDependencyCollector source)
    {
        _resolver = source._resolver;
        _index = source._index;
        _documents = source._documents;
        _typesById = source._typesById;
        _profileHash = source._profileHash;
        _endpoints = source._endpoints;
    }

    internal OperationCollectionResult CollectTrees(SymbolIndexInput input, SyntaxTree[] trees, CancellationToken token)
        => CollectCore([input], trees, token, collectDeclarations: true);

    internal OperationCollectionResult CollectProject(SymbolIndexInput input, CancellationToken token,
        OperationPartition? prior = null, CollectedEvidence[]? saved = null,
        IReadOnlyDictionary<string, string>? hashes = null, bool rebindOperations = false)
    {
        var trees = input.EvidenceTrees(_documents);
        if (_externalTypes is not null || trees.Length < 2)
            return CollectCore([input], trees, token, collectDeclarations: true);

        var documents = new SourceDocument[trees.Length];
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var retainedSourcesMatch = true;
        for (var i = 0; i < trees.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            if (_documents.ResolveTreeDocument(input.VariantId, trees[i]) is not { } document || !ids.Add(document.Id))
                return CollectCore([input], trees, token, collectDeclarations: true);
            documents[i] = document;
            if (document.Origin != "userSource" && hashes?.GetValueOrDefault(document.Id) != document.ContentHash)
                retainedSourcesMatch = false;
        }

        string? layout = null;
        var declarationsByFile = new byte[]?[trees.Length];
        var shape = _resolver.ErrorFreeVariants?.Contains(input.VariantId) == true
            ? DeclarationHash(trees, documents, declarationsByFile, token, out layout) : null;
        CollectedEvidence[]? declarations = null;
        var parts = new OperationCollectionResult[trees.Length];
        var retained = 0;
        if (retainedSourcesMatch && shape != null && prior?.Declarations == shape && prior.Trees.Length == trees.Length &&
            saved != null && hashes != null)
        {
            var extra = saved.Length - prior.Trees.Sum(s => s.Additional);
            var first = extra - prior.Trees.Sum(s => s.Primary);
            if (first < 0) throw new InvalidDataException();
            if (layout != null && layout == prior.Layout)
            {
                PhaseMetrics.Count("declarations.projects-reused", 1);
                declarations = saved[..first];
                var current = documents.ToDictionary(d => d.Id, d => d.ContentHash);
                for (var i = 0; i < declarations.Length; i++)
                {
                    token.ThrowIfCancellationRequested();
                    var row = declarations[i];
                    if (current.TryGetValue(row.Evidence.DocumentId, out var hash) && hash != row.Evidence.SourceContentHash)
                        declarations[i] = row with { Evidence = row.Evidence with { SourceContentHash = hash } };
                }
            }
            var edit = ProjectBuildRecipeCache.EditFor(input.Compilation);
            for (var i = 0; i < trees.Length; i++)
            {
                var slice = prior.Trees[i];
                var doc = documents[i];
                if (!rebindOperations && hashes.TryGetValue(doc.Id, out var hash) && !HasFactory(saved.AsSpan(first, slice.Primary)))
                {
                    var primary = new ArraySegment<CollectedEvidence>(saved, first, slice.Primary);
                    var rest = new ArraySegment<CollectedEvidence>(saved, extra, slice.Additional);
                    if (hash == doc.ContentHash)
                    {
                        parts[i] = new(primary, slice.Stats, rest.Count == 0 ? primary : [.. primary, .. rest]) { Calls = slice.Calls };
                        retained++;
                    }
                    else if (edit is not null && hash == edit.PreviousHash && trees[i] == edit.Body.SyntaxTree
                        && RefreshMethod(input, doc, edit, primary, rest, slice, token) is { } refreshed)
                        parts[i] = refreshed;
                }
                first += slice.Primary;
                extra += slice.Additional;
            }
        }

        void CollectTree(int i)
        {
            if (parts[i] is null)
                parts[i] = new OperationDependencyCollector(this).CollectCore([input], [trees[i]], token,
                    trackCalls: documents[i].Origin == "userSource", collectDeclarations: declarations is null);
            else if (declarations is null)
            {
                var collector = new DeclarationDependencyCollector(_resolver, _documents, _index, _profileHash);
                collector.Begin(true, token);
                collector.CollectTree(input, trees[i]);
                parts[i] = parts[i] with { Declarations = Finish(collector) };
            }
        }
        if (trees.Length - retained < 32 || Environment.ProcessorCount == 1)
        {
            for (var i = 0; i < trees.Length; i++) CollectTree(i);
        }
        else
        {
            var pending = Enumerable.Range(0, trees.Length).Where(i => parts[i] == null || declarations is null)
                .OrderByDescending(i => trees[i].Length);
            var parallel = new ParallelOptions { MaxDegreeOfParallelism = Environment.ProcessorCount, CancellationToken = token };
            Parallel.ForEach(Partitioner.Create(pending, EnumerablePartitionerOptions.NoBuffering), parallel, CollectTree);
        }
        var partition = shape == null ? null : new OperationPartition(shape, parts.Select((p, i) => new OperationSlice(
            p.Evidence.Count, (p.HarnessEvidence?.Count ?? p.Evidence.Count) - p.Evidence.Count, p.Stats, p.Calls, declarationsByFile[i])).ToArray(),
            layout, parts.Any(p => p.Calls != null) ? StringMethods(input) : null);
        var stats = new OperationCollectionStats(parts.Sum(p => p.Stats.BodiesScanned), parts.Sum(p => p.Stats.UnresolvedOperations),
            parts.Sum(p => p.Stats.DynamicReferences), parts.Sum(p => p.Stats.CandidateOnlySymbols));
        var legacy = parts.SelectMany(p => p.Evidence).ToArray();
        var result = new OperationCollectionResult(legacy, stats)
        {
            Partition = partition, ReusedTrees = retained,
            Declarations = declarations ?? parts.SelectMany(p => p.Declarations).ToArray()
        };
        if (parts.All(p => p.HarnessEvidence is null)) return result;

        var output = new List<CollectedEvidence>(legacy.Length);
        var displayChars = 0;
        foreach (var part in parts)
        {
            token.ThrowIfCancellationRequested();
            var rows = part.HarnessEvidence ?? part.Evidence;
            for (var i = 0; i < part.Evidence.Count; i++)
            {
                if (rows[i].ExtensionBinding is { } binding)
                {
                    displayChars += (binding.ReceiverTypeDisplay?.Length ?? 0) + (binding.ConstructedMethodDisplay?.Length ?? 0);
                    if (displayChars > HarnessExtensionBinding.MaximumSnapshotDisplayUtf16 || binding.OmissionReason == "metadata-budget")
                        return CollectCore([input], trees, token, collectDeclarations: true);
                }
                output.Add(rows[i]);
            }
        }
        foreach (var part in parts)
            if (part.HarnessEvidence is { } rows) output.AddRange(rows.Skip(part.Evidence.Count));
        return result with { HarnessEvidence = output.AsReadOnly() };
    }

    private OperationCollectionResult? RefreshMethod(SymbolIndexInput input, SourceDocument source, ProjectBuildRecipeCache.BodyEdit edit,
        ArraySegment<CollectedEvidence> primary, ArraySegment<CollectedEvidence> extra, OperationSlice slice, CancellationToken token)
    {
        if (source.Origin != "userSource" || slice.Stats.BodiesScanned <= 1) return null;
        var tree = edit.Body.SyntaxTree;
        var delta = edit.Body.Span.Length - edit.Before.Length;
        var rebase = delta != 0 || tree.GetLineSpan(edit.Body.Span, token).EndLinePosition !=
            edit.Previous.SyntaxTree.GetLineSpan(edit.Before, token).EndLinePosition;
        var methodStart = edit.Body.Parent!.SpanStart;
        var changed = new OperationDependencyCollector(this).CollectCore([input], [tree], token, trackCalls: true, body: edit.Body);
        var rows = changed.HarnessEvidence ?? changed.Evidence;
        if (changed.Stats.BodiesScanned != 1 ||
            Merge(primary, rows.Take(changed.Evidence.Count), out var first) is not { } updated ||
            Merge(extra, rows.Skip(changed.Evidence.Count), out _) is not { } additional) return null;

        var stats = changed.Stats with { BodiesScanned = slice.Stats.BodiesScanned };
        if (slice.Stats is not { UnresolvedOperations: 0, DynamicReferences: 0, CandidateOnlySymbols: 0 })
        {
            var priorTree = edit.Previous.SyntaxTree;
            var prior = input with { Compilation = input.Compilation.ReplaceSyntaxTree(tree, priorTree) };
            var old = new OperationDependencyCollector(this).CollectCore([prior], [priorTree], token, body: edit.Previous).Stats;
            if (old.BodiesScanned != 1 || old.UnresolvedOperations > slice.Stats.UnresolvedOperations
                || old.DynamicReferences > slice.Stats.DynamicReferences || old.CandidateOnlySymbols > slice.Stats.CandidateOnlySymbols) return null;
            stats = new(stats.BodiesScanned, slice.Stats.UnresolvedOperations - old.UnresolvedOperations + stats.UnresolvedOperations,
                slice.Stats.DynamicReferences - old.DynamicReferences + stats.DynamicReferences,
                slice.Stats.CandidateOnlySymbols - old.CandidateOnlySymbols + stats.CandidateOnlySymbols);
        }
        var shift = updated.Count - primary.Count;
        var calls = (slice.Calls ?? []).Where(c => c.Start < edit.Before.Start)
            .Concat((changed.Calls ?? []).Select(c => c with { Index = c.Index + first }))
            .Concat((slice.Calls ?? []).Where(c => c.Start >= edit.Before.End)
                .Select(c => c with { Start = c.Start + delta, Index = c.Index + shift })).ToArray();
        PhaseMetrics.Count("operations.bodies-reused", slice.Stats.BodiesScanned - 1);
        return new(updated, stats, additional.Count == 0 ? updated : [.. updated, .. additional]) { Calls = calls.Length == 0 ? null : calls };

        List<CollectedEvidence>? Merge(ArraySegment<CollectedEvidence> saved, IEnumerable<CollectedEvidence> inserted, out int start)
        {
            var result = new List<CollectedEvidence>(saved.Count);
            start = -1;
            foreach (var row in saved)
            {
                token.ThrowIfCancellationRequested();
                var evidence = row.Evidence;
                if (evidence.PhysicalSpan is not { } span || evidence.DocumentId != source.Id
                    || evidence.SourceContentHash != edit.PreviousHash || evidence.MappedLocation is not null) return null;
                if (start < 0 && span.Start >= methodStart)
                {
                    start = result.Count;
                    result.AddRange(inserted);
                }
                if (edit.Before.Contains(new TextSpan(span.Start, span.Length))) continue;
                if (rebase && span.Start >= edit.Before.End)
                {
                    var offset = span.Start + delta;
                    var position = tree.GetLineSpan(new(offset, span.Length), token);
                    var line = position.StartLinePosition;
                    var key = row.Producer == "roslyn-endpoint" ? $"{offset}:{span.Length}" : $"{line.Line}:{line.Character}:{span.Length}";
                    evidence = evidence with
                    {
                        Id = Identity.EvidenceId(evidence.RelationId, evidence.Kind, source.Id, key),
                        PhysicalSpan = new(offset, span.Length, line.Line, line.Character,
                            position.EndLinePosition.Line, position.EndLinePosition.Character)
                    };
                }
                result.Add(row with { Evidence = evidence with { SourceContentHash = source.ContentHash } });
            }
            if (start < 0)
            {
                start = result.Count;
                result.AddRange(inserted);
            }
            return result;
        }
    }

    private sealed record DeclarationDigest(byte[] Shape, byte[] Positions);
    private static readonly ConditionalWeakTable<SyntaxTree, DeclarationDigest> declarationsByTree = new();

    private string DeclarationHash(SyntaxTree[] trees, SourceDocument[] documents, byte[]?[] declarations,
        CancellationToken token, out string? layout)
    {
        using var positions = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Append(digest, _profileHash);
        for (var i = 0; i < trees.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            Append(digest, documents[i].Id);
            Append(digest, trees[i].FilePath);
            if (documents[i].Origin != "userSource") continue;
            var entry = declarationsByTree.GetValue(trees[i], tree =>
            {
                using var spans = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                return new(DeclarationHash(tree, token, spans), spans.GetHashAndReset());
            });
            positions.AppendData(entry.Positions);
            declarations[i] = entry.Shape;
            digest.AppendData(entry.Shape);
        }
        layout = Convert.ToHexString(positions.GetHashAndReset());
        return Convert.ToHexString(digest.GetHashAndReset());
    }

    internal static byte[] DeclarationHash(SyntaxTree tree, CancellationToken token, IncrementalHash? positions = null)
    {
        using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Append(digest, tree.FilePath);
        Span<int> location = stackalloc int[3];
        var root = tree.GetRoot(token);
        var text = tree.GetText(token).ToString();
        if (root.ContainsDiagnostics)
        {
            digest.AppendData(BitConverter.GetBytes(-1));
            Append(digest, text);
            return digest.GetHashAndReset();
        }
        var start = 0;
        foreach (var method in root.DescendantNodes(n => n is not MethodDeclarationSyntax).OfType<MethodDeclarationSyntax>())
        {
            var body = (SyntaxNode?)method.Body ?? method.ExpressionBody;
            if (body == null || body.ContainsDirectives) continue;
            Append(digest, text.AsSpan(start, body.SpanStart - start));
            start = body.Span.End;
            if (positions == null) continue;
            var content = text.AsSpan(body.SpanStart, body.Span.Length);
            var generic = content.Contains('<');
            location.Clear();
            if (generic || text.AsSpan(start).IndexOfAnyExcept(" \t\r\n};") >= 0)
            {
                var end = tree.GetLineSpan(body.Span, token).EndLinePosition;
                location[0] = start;
                location[1] = end.Line;
                location[2] = end.Character;
            }
            positions.AppendData(MemoryMarshal.AsBytes(location));
            positions.AppendData(BitConverter.GetBytes(generic ? content.Length : 0));
            if (generic) positions.AppendData(MemoryMarshal.AsBytes(content));
        }
        Append(digest, text.AsSpan(start));
        return digest.GetHashAndReset();
    }

    private static void Append(IncrementalHash digest, ReadOnlySpan<char> part)
    {
        Span<byte> size = stackalloc byte[sizeof(int)];
        BitConverter.TryWriteBytes(size, part.Length);
        digest.AppendData(size);
        digest.AppendData(MemoryMarshal.AsBytes(part));
    }

    public OperationCollectionResult Collect(
        IReadOnlyList<SymbolIndexInput> inputs,
        CancellationToken cancellationToken = default)
        => CollectCore(inputs, null, cancellationToken);

    private OperationCollectionResult CollectCore(IReadOnlyList<SymbolIndexInput> inputs,
        SyntaxTree[]? selectedTrees, CancellationToken cancellationToken, bool trackCalls = false, bool collectDeclarations = false,
        SyntaxNode? body = null)
    {
        var declarations = collectDeclarations
            ? new DeclarationDependencyCollector(_resolver, _documents, _index, _profileHash, _externalTypes) : null;
        declarations?.Begin(true, cancellationToken);
        var results = new List<CollectedEvidence>();
        var harnessOnlyEvidence = new List<CollectedEvidence>();
        var extensionBindings = new List<(int Index, HarnessExtensionBinding Binding)>();
        var extensionDisplayChars = 0;
        List<CallSite>? calls = null;
        var bodies = 0;
        var unresolved = 0;
        var dynamic = 0;
        var candidateOnly = 0;

        foreach (var input in inputs)
        {
            cancellationToken.ThrowIfCancellationRequested();

            foreach (var tree in selectedTrees ?? input.Compilation.SyntaxTrees)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var model = input.Compilation.GetSemanticModel(tree);
                var errorFree = _resolver.ErrorFreeVariants?.Contains(input.VariantId) == true;
                _tree.Begin(tree, errorFree);

                declarations?.StartTree(input, tree);
                foreach (var root in body is null ? BodyRoots(model, input, declarations, cancellationToken) : [body])
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (model.GetOperation(root) is not { } operation)
                    {
                        continue;
                    }

                    var owner = model.GetEnclosingSymbol(root.SpanStart);
                    bodies++;

                    foreach (var node in operation.DescendantsAndSelf())
                    {
                        var prior = results.Count;
                        CollectOperation(
                            model,
                            errorFree,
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
                        if (errorFree && trackCalls && (prior < results.Count || node is IParameterReferenceOperation) &&
                            StringCall(node, prior, model, cancellationToken) is { } site)
                            (calls ??= []).Add(site);
                    }

                    // These written types have no dedicated operation (for example a
                    // generic method's type arguments or a local declaration's type).
                    foreach (var syntax in root.DescendantNodesAndSelf())
                    {
                        if (syntax is TypeArgumentListSyntax arguments)
                        {
                            foreach (var argument in arguments.Arguments) RecordType(argument);
                            continue;
                        }
                        var written = syntax switch
                        {
                            VariableDeclarationSyntax local when local.Parent is not FieldDeclarationSyntax
                                and not EventFieldDeclarationSyntax && !local.Type.IsVar => local.Type,
                            DeclarationPatternSyntax pattern => pattern.Type,
                            TypePatternSyntax pattern => pattern.Type,
                            RecursivePatternSyntax pattern => pattern.Type,
                            _ => null
                        };
                        if (written is not null) RecordType(written);
                    }

                    void RecordType(TypeSyntax written)
                    {
                        if (model.GetTypeInfo(written, cancellationToken).Type is { } type)
                            AddEvidence(input, owner, type, written, "typeUse", results);
                    }
                }
            }
        }

        var stats = new OperationCollectionStats(bodies, unresolved, dynamic, candidateOnly);
        var sites = calls?.Where((s, i) => !s.IsReturn ||
            i + 1 == calls.Count || calls[i + 1].Start >= s.Start + s.ReceiverLength).ToArray();
        if (harnessOnlyEvidence.Count == 0 && extensionBindings.Count == 0)
            return new(results, stats) { Calls = sites, Declarations = Finish(declarations) };
        var harness = new CollectedEvidence[results.Count + harnessOnlyEvidence.Count];
        results.CopyTo(harness);
        foreach (var (index, binding) in extensionBindings)
            harness[index] = harness[index] with { ExtensionBinding = binding };
        harnessOnlyEvidence.CopyTo(harness, results.Count);
        return new(results, stats, Array.AsReadOnly(harness)) { Calls = sites, Declarations = Finish(declarations) };
    }

    private static CollectedEvidence[] Finish(DeclarationDependencyCollector? declarations)
    {
        if (declarations is null) return [];
        var collected = declarations.Finish();
        return (collected.HarnessEvidence ?? collected.Evidence).ToArray();
    }

    private HarnessTargetSymbol[]? StringMethods(SymbolIndexInput input)
    {
        var type = input.Compilation.GetSpecialType(SpecialType.System_String);
        if (!type.IsSealed || type.ContainingAssembly?.Identity is not { Name: "System.Runtime", Version.Major: 10 or 11 } assembly ||
            Convert.ToHexString(assembly.PublicKeyToken.AsSpan()) != "B03F5F7F11D50A3A" ||
            !_resolver.IsExternal(type, input.VariantId)) return null;
        return type.GetMembers().OfType<IMethodSymbol>().Where(m => m is
            {
                IsStatic: false, MethodKind: MethodKind.Ordinary, Arity: 0,
                DeclaredAccessibility: Accessibility.Public, RefKind: RefKind.None,
                ReturnType.SpecialType: SpecialType.System_String, ReturnNullableAnnotation: not NullableAnnotation.Annotated
            } && m.GetAttributes().IsEmpty && m.GetReturnTypeAttributes().IsEmpty &&
                m.Parameters.All(p => p is { RefKind: RefKind.None, IsOptional: false, IsParams: false } &&
                    (p.Type.SpecialType is SpecialType.System_String or SpecialType.System_Int32 or SpecialType.System_Char ||
                     p.Type is { TypeKind: TypeKind.Enum, Name: nameof(StringComparison) })))
            .Select(m => _resolver.DescribeHarnessTarget(type, m, input.VariantId)).OfType<HarnessTargetSymbol>().ToArray();
    }

    private static CallSite? StringCall(IOperation operation, int index, SemanticModel model, CancellationToken token)
    {
        if (operation.Type?.SpecialType != SpecialType.System_String) return null;
        var receiver = operation;
        string? name = null;
        if (operation is IInvocationOperation
            {
                TargetMethod: { IsStatic: false, Arity: 0, Parameters.Length: 0, ContainingType.SpecialType: SpecialType.System_String } method,
                Instance: { Type.SpecialType: SpecialType.System_String } instance,
                Syntax: InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax member }
            } && member.IsKind(SyntaxKind.SimpleMemberAccessExpression) && instance.Syntax == member.Expression &&
            member.Expression.Span.End + method.Name.Length + 3 == operation.Syntax.Span.End)
        {
            receiver = instance;
            name = method.Name;
        }
        else if (operation is not IParameterReferenceOperation &&
            (operation is not IInvocationOperation { Syntax: InvocationExpressionSyntax, TargetMethod.RefKind: RefKind.None } ||
             operation.Syntax.Parent is not (ArrowExpressionClauseSyntax or ReturnStatementSyntax))) return null;
        var argument = receiver is IParameterReferenceOperation { Syntax: IdentifierNameSyntax, Parameter.RefKind: RefKind.None }
            && operation.Parent is IArgumentOperation { ArgumentKind: ArgumentKind.Explicit, Parameter.RefKind: RefKind.None,
                Parent: IInvocationOperation, Syntax: ArgumentSyntax arg }
            && arg.Expression == operation.Syntax && model.GetTypeInfo(receiver.Syntax, token).Nullability.FlowState == NullableFlowState.NotNull;
        if (!argument && name == null && operation is not IInvocationOperation) return null;
        var syntax = operation.Syntax;
        if (syntax.FirstAncestorOrSelf<MethodDeclarationSyntax>() is not { } declaration) return null;
        var body = (SyntaxNode?)declaration.Body ?? declaration.ExpressionBody;
        if (body == null || !body.Span.Contains(syntax.Span) || !ProjectBuildRecipe.CanIgnoreBody(body) ||
            syntax.Ancestors().TakeWhile(n => n != declaration).Any(n => n is AnonymousFunctionExpressionSyntax or
                LocalFunctionStatementSyntax or AttributeSyntax or QueryExpressionSyntax)) return null;
        if (name != null || argument)
            return new(receiver.Syntax.SpanStart, receiver.Syntax.Span.Length, index, name,
                argument ? CallSiteKind.Argument : CallSiteKind.Existing);
        if (declaration.ReturnType is not PredefinedTypeSyntax type || !type.Keyword.IsKind(SyntaxKind.StringKeyword) ||
            model.GetTypeInfo(syntax, token).Nullability.FlowState == NullableFlowState.MaybeNull) return null;
        var comparison = operation.Type.ContainingAssembly.GetTypeByMetadataName("System.StringComparison");
        var bound = comparison != null && model.LookupSymbols(syntax.Span.End - 1, name: nameof(StringComparison)) is [var symbol] &&
            SymbolEqualityComparer.Default.Equals(symbol, comparison);
        return new(syntax.SpanStart, syntax.Span.Length, index, null,
            bound ? CallSiteKind.ReturnWithComparison : CallSiteKind.Return);
    }

    /// <summary>
    /// Syntax nodes whose operation tree covers a body exactly once. Lambdas and local
    /// functions are not roots: they are reached from the body that contains them.
    /// </summary>
    private static IEnumerable<SyntaxNode> BodyRoots(SemanticModel model, SymbolIndexInput input,
        DeclarationDependencyCollector? declarations, CancellationToken token)
    {
        foreach (var node in model.SyntaxTree.GetRoot(token).DescendantNodes())
        {
            declarations?.Visit(model, input, node);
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
        bool errorFree,
        IOperation operation,
        SymbolIndexInput input,
        ISymbol? owner,
        List<CollectedEvidence> results,
        List<CollectedEvidence> harnessOnlyEvidence,
        List<(int Index, HarnessExtensionBinding Binding)> extensionBindings,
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
                var info = !errorFree || target.IsExtensionMethod || Registrations.ContainsKey(target.Name)
                    ? model.GetSymbolInfo(invocation.Syntax, cancellationToken) : default;
                if (info.Symbol is null && info.CandidateSymbols.Length > 0)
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
                    && ExtensionBinding(model, invocation, info, cancellationToken) is { } binding)
                {
                    if (binding.State == HarnessExtensionBindingState.Saved)
                    {
                        var chars = binding.ReceiverTypeDisplay!.Length + binding.ConstructedMethodDisplay!.Length;
                        if (chars > HarnessExtensionBinding.MaximumSnapshotDisplayUtf16 - extensionDisplayChars)
                            binding = OmittedBinding("metadata-budget");
                        else extensionDisplayChars += chars;
                    }
                    extensionBindings.Add((previousCount, binding));
                }
                _endpoints.CollectInvocation(model, invocation, input, owner, harnessOnlyEvidence, cancellationToken);
                CollectRegistration(model, invocation, info, input, owner, harnessOnlyEvidence, cancellationToken);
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
                if (!errorFree && HasCandidatesOnly(model, methodReference.Syntax))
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

                var info = !errorFree || target is { IsIndexer: true, ContainingType.IsExtension: true }
                    ? model.GetSymbolInfo(property.Syntax, cancellationToken) : default;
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

                if (!errorFree && HasCandidatesOnly(model, field.Syntax))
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

    private static readonly SymbolDisplayFormat ReceiverFormat = SymbolIndexBuilder.DisplayFormat.WithMiscellaneousOptions(
        SymbolDisplayFormat.FullyQualifiedFormat.MiscellaneousOptions
            | SymbolDisplayMiscellaneousOptions.EscapeKeywordIdentifiers
            | SymbolDisplayMiscellaneousOptions.UseSpecialTypes
            | SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier);
    private static readonly SymbolDisplayFormat MethodFormat = ReceiverFormat
        .WithMemberOptions(SymbolDisplayMemberOptions.IncludeContainingType | SymbolDisplayMemberOptions.IncludeType
            | SymbolDisplayMemberOptions.IncludeParameters | SymbolDisplayMemberOptions.IncludeRef | SymbolDisplayMemberOptions.IncludeModifiers)
        .WithParameterOptions(SymbolDisplayParameterOptions.IncludeType | SymbolDisplayParameterOptions.IncludeParamsRefOut
            | SymbolDisplayParameterOptions.IncludeName | SymbolDisplayParameterOptions.IncludeExtensionThis)
        .WithGenericsOptions(SymbolDisplayGenericsOptions.IncludeTypeParameters);

    private HarnessExtensionBinding? ExtensionBinding(SemanticModel model, IInvocationOperation invocation, SymbolInfo info,
        CancellationToken cancellationToken)
    {
        if (!invocation.TargetMethod.IsExtensionMethod
            || invocation.Syntax is not InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax member }
            || !member.IsKind(SyntaxKind.SimpleMemberAccessExpression)) return null;
        if (info.Symbol is not IMethodSymbol { ReducedFrom: not null } reduced
            || reduced.MethodKind != MethodKind.ReducedExtension || info.CandidateReason != CandidateReason.None
            || !info.CandidateSymbols.IsEmpty) return null;
        var definition = (invocation.TargetMethod.ReducedFrom ?? invocation.TargetMethod).OriginalDefinition;
        if (!SymbolEqualityComparer.Default.Equals(reduced.ReducedFrom.OriginalDefinition, definition)
            || _tree.HasErrors(model, invocation.Syntax, cancellationToken))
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

        var receiverDisplay = receiver!.ToDisplayString(ReceiverFormat);
        var methodDisplay = constructed.ToDisplayString(MethodFormat);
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

    private static readonly Dictionary<string, string> Registrations = new(StringComparer.Ordinal)
    {
        ["AddScoped"] = "registers_scoped", ["TryAddScoped"] = "registers_scoped", ["AddKeyedScoped"] = "registers_scoped",
        ["AddTransient"] = "registers_transient", ["TryAddTransient"] = "registers_transient", ["AddKeyedTransient"] = "registers_transient",
        ["AddSingleton"] = "registers_singleton", ["TryAddSingleton"] = "registers_singleton", ["AddKeyedSingleton"] = "registers_singleton",
        ["TryAddKeyedScoped"] = "registers_scoped", ["TryAddKeyedTransient"] = "registers_transient",
        ["TryAddKeyedSingleton"] = "registers_singleton", ["AddHostedService"] = "registers_hosted",
        ["AddHttpClient"] = "registers_http_client"
    };

    private static bool HasFactory(ReadOnlySpan<CollectedEvidence> rows)
    {
        foreach (var row in rows)
            if (row.TargetSymbol is { } target && Registrations.ContainsKey(target.Name)
                && target.CanonicalSignature.Contains("System.Func", StringComparison.Ordinal)) return true;
        return false;
    }

    private void CollectRegistration(SemanticModel model, IInvocationOperation invocation, SymbolInfo info,
        SymbolIndexInput input, ISymbol? owner, List<CollectedEvidence> results, CancellationToken cancellationToken)
    {
        var method = invocation.TargetMethod.ReducedFrom ?? invocation.TargetMethod;
        if (!method.IsExtensionMethod || method.Parameters is not [{ Type.Name: "IServiceCollection" }, ..]
            || method.Parameters[0].Type.ToDisplayString() != "Microsoft.Extensions.DependencyInjection.IServiceCollection"
            || info.Symbol is not IMethodSymbol bound || info.CandidateReason != CandidateReason.None
            || !info.CandidateSymbols.IsEmpty || _tree.HasErrors(model, invocation.Syntax, cancellationToken)) return;

        if (owner is IMethodSymbol { IsImplicitlyDeclared: true, Name: "<Main>$" }) owner = owner.ContainingType;
        if (!_resolver.IsExternal(method.ContainingType, input.VariantId))
        {
            AddEvidence(input, owner, method.ContainingType, invocation.Syntax, "calls_registration", results,
                member: method, harnessOnly: true);
            return;
        }

        var assembly = method.ContainingAssembly;
        if (!Registrations.TryGetValue(method.Name, out var kind) || bound.TypeArguments.Length > 2
            || method.Locations.Any(location => !location.IsInMetadata)
            || method.ContainingNamespace.ToDisplayString() is not ("Microsoft.Extensions.DependencyInjection"
                or "Microsoft.Extensions.DependencyInjection.Extensions")
            || assembly.Name is not (DiAssembly or "Microsoft.Extensions.Hosting.Abstractions" or "Microsoft.Extensions.Http")
            || !assembly.Identity.PublicKeyToken.SequenceEqual(DiPublicKeyToken)) return;

        var types = bound.TypeArguments.Length == 0
            ? invocation.Arguments.OrderBy(a => a.Parameter?.Ordinal).Select(a => a.Value)
                .OfType<ITypeOfOperation>().Select(t => t.TypeOperand).ToArray()
            : bound.TypeArguments.ToArray();
        if (types.Length is 0 or > 2 || !RegistrationType(types[0], out var service)) return;
        var factory = invocation.Arguments.FirstOrDefault(a => a.Parameter?.Type is INamedTypeSymbol
            { DelegateInvokeMethod: { ReturnsVoid: false, Parameters: [{ Type.Name: "IServiceProvider" }, ..] } });
        var implementations = factory is null ? [types[^1]] : FactoryResults(factory.Value, model.Compilation, cancellationToken);
        var site = new List<CollectedEvidence>();
        AddEvidence(input, owner, service, invocation.Syntax, kind + "_service", site, harnessOnly: true);
        if (site.Count == 0) return;
        foreach (var type in implementations)
        {
            if (!RegistrationType(type, out var implementation)
                || factory is not null && (implementation.IsAbstract || implementation.TypeKind != TypeKind.Class)
                || bound.TypeArguments.IsEmpty && !Assignable(service, implementation)
                || factory is not null && !model.Compilation.ClassifyCommonConversion(implementation, service).IsImplicit) continue;
            AddEvidence(input, owner, implementation, invocation.Syntax, kind + "_implementation", site, harnessOnly: true);
        }
        if (site.Count == 1)
        {
            _seen.Remove(site[0].Evidence.Id);
            return;
        }
        foreach (var row in site) results.Add(row with { Producer = "roslyn-di-registration" });
    }

    private static bool RegistrationType(ITypeSymbol type, out INamedTypeSymbol named)
    {
        named = null!;
        if (type is not INamedTypeSymbol { IsReferenceType: true, IsAnonymousType: false } candidate
            || candidate.TypeKind is TypeKind.Error or TypeKind.Dynamic) return false;
        if (!candidate.IsUnboundGenericType)
            for (var current = candidate; current is not null; current = current.ContainingType)
                if (current.Arity != 0) return false;
        named = candidate.OriginalDefinition;
        return true;
    }

    private static bool Assignable(INamedTypeSymbol service, INamedTypeSymbol implementation)
    {
        if (service.Arity != implementation.Arity) return false;
        for (var current = implementation; current is not null; current = current.BaseType)
            if (SymbolEqualityComparer.Default.Equals(service, current.OriginalDefinition)) return true;
        return implementation.AllInterfaces.Any(i => SymbolEqualityComparer.Default.Equals(service, i.OriginalDefinition));
    }

    private static List<ITypeSymbol> FactoryResults(IOperation factory, Compilation compilation, CancellationToken token)
    {
        var types = new List<ITypeSymbol>();
        var methods = new HashSet<IMethodSymbol>(SymbolEqualityComparer.Default);
        Collect(factory, 0);
        return types;

        void Returns(IOperation operation, int depth)
        {
            if (operation is IReturnOperation ret) Collect(ret.ReturnedValue, depth + 1);
            else if (operation is not (IAnonymousFunctionOperation or ILocalFunctionOperation))
                foreach (var child in operation.ChildOperations) Returns(child, depth);
        }

        void Collect(IOperation? value, int depth)
        {
            if (value is null || depth > 12) return;
            token.ThrowIfCancellationRequested();
            switch (value)
            {
                case IDelegateCreationOperation d: Collect(d.Target, depth + 1); break;
                case IConversionOperation c: Collect(c.Operand, depth + 1); break;
                case IAnonymousFunctionOperation lambda: Returns(lambda.Body, depth); break;
                case IConditionalOperation conditional:
                    Collect(conditional.WhenTrue, depth + 1);
                    Collect(conditional.WhenFalse, depth + 1);
                    break;
                case ICoalesceOperation fallback:
                    Collect(fallback.Value, depth + 1);
                    Collect(fallback.WhenNull, depth + 1);
                    break;
                case ISwitchExpressionOperation choice:
                    foreach (var arm in choice.Arms) Collect(arm.Value, depth + 1);
                    break;
                case IObjectCreationOperation { Type: { } created }: types.Add(created); break;
                case IInvocationOperation { TargetMethod: var method, Type: { } result }
                    when method.Name is "GetRequiredService" or "GetService" or "GetKeyedService" or "GetRequiredKeyedService"
                        or "CreateInstance" && method.ContainingAssembly.Name == DiAssembly
                        && method.ContainingAssembly.Identity.PublicKeyToken.SequenceEqual(DiPublicKeyToken):
                    types.Add(result);
                    break;
                case ILocalReferenceOperation local:
                    if (local.Local.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax(token)
                        is VariableDeclaratorSyntax { Initializer.Value: { } expression })
                        Collect(compilation.GetSemanticModel(expression.SyntaxTree).GetOperation(expression, token), depth + 1);
                    break;
                case IMethodReferenceOperation or IInvocationOperation:
                    var target = value is IMethodReferenceOperation reference ? reference.Method : ((IInvocationOperation)value).TargetMethod;
                    if (methods.Add(target) && target.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax(token) is { } syntax
                        && compilation.ContainsSyntaxTree(syntax.SyntaxTree)
                        && compilation.GetSemanticModel(syntax.SyntaxTree).GetOperation(syntax, token) is { } body)
                        Returns(body is ILocalFunctionOperation { Body: { } localBody } ? localBody : body, depth + 1);
                    break;
            }
        }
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

        var external = !_typesById.TryGetValue(targetTypeId, out var targetType);
        if (!harnessOnly && external)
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
        if (!_seen.Add(evidenceId))
        {
            return;
        }

        if (!ReferenceEquals(_lastOwner, owner) || _ownerVariant != input.VariantId)
        {
            _lastMemberId = _resolver.ResolveMemberId(owner, input.VariantId);
            _lastCanonicalId = _resolver.ResolveCanonicalMemberId(owner, input.VariantId);
            _lastPublic = PublicSurface.IsExternallyVisible(owner);
            _lastOwner = owner;
            _ownerVariant = input.VariantId;
        }
        var targetMemberId = member is null ? null : _resolver.ResolveMemberId(member, input.VariantId);
        var contentHash = document.ContentHash;

        results.Add(new CollectedEvidence(
            new EvidenceRecord(
                evidenceId,
                relationId,
                sourceTypeId,
                targetTypeId,
                sourceTypeId,
                _lastMemberId,
                targetTypeId,
                targetMemberId,
                kind,
                document.Origin,
                document.Id,
                physicalSpan,
                _documents.MappedLocationFor(syntax, span),
                contentHash,
                "resolved",
                _lastPublic,
                null),
            SourceVariantId: input.VariantId,
            SourceNamespaceId: _lastNamespaceId,
            TargetVariantId: targetType?.ProjectVariantId,
            TargetNamespaceId: targetType?.NamespaceId,
            TargetIsExternal: external,
            CanonicalSourceMemberId: _lastCanonicalId,
            CanonicalTargetMemberId: _resolver.ResolveCanonicalTargetMemberId(member, input.VariantId),
            Access: access,
            TargetSymbol: external
                ? _resolver.DescribeHarnessTarget(target, member, input.VariantId) : null,
            Producer: "roslyn-operation"));

    }

    /// <summary>
    /// Owner of the reference: accessors are attributed to the property or event they
    /// belong to, lambdas and local functions to the member that contains them.
    /// </summary>
    private ISymbol? _lastOwner;
    private string? _ownerVariant;
    private string? _lastMemberId;
    private string? _lastCanonicalId;
    private bool _lastPublic;
    private INamedTypeSymbol? _lastType;
    private string? _lastVariant;
    private string? _lastTypeId;
    private string? _lastNamespaceId;

    private string? SourceTypeIdOf(ISymbol? owner, SymbolIndexInput input)
    {
        var containingType = owner switch
        {
            INamedTypeSymbol type => type,
            IMethodSymbol { AssociatedSymbol: not null } accessor => accessor.AssociatedSymbol!.ContainingType,
            _ => owner?.ContainingType
        };

        if (containingType is null) return null;
        if (!ReferenceEquals(containingType, _lastType) || _lastVariant != input.VariantId)
        {
            _lastTypeId = Identity.TypeId(input.VariantId, SymbolIndexBuilder.TypeKeyOf(containingType));
            _lastNamespaceId = _typesById.GetValueOrDefault(_lastTypeId)?.NamespaceId;
            _lastType = containingType;
            _lastVariant = input.VariantId;
        }
        return _lastTypeId;
    }
}
