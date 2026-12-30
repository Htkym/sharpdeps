// Collects what the code actually uses: object creation, calls, member access, type
// use, and compile-time names. Each body is scanned exactly once (the operation tree
// of that body is visited once, not every descendant root), so a `new Foo()` is one
// piece of evidence instead of a syntax duplicate.
//
// References that cannot be resolved are never promoted to confirmed edges: invalid
// operations, dynamic receivers, and candidate-only symbols are counted and reported
// separately.

namespace SharpDeps.Analysis.Roslyn.Evidence;

using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.CodeAnalysis.Operations;
using static SharpDeps.Analysis.Roslyn.Evidence.EvidenceMetadata;

/// <summary>Reference kinds that the operation collector does not turn into edges.</summary>
public sealed record OperationCollectionStats(
    int BodiesScanned,
    int UnresolvedOperations,
    int DynamicReferences,
    int CandidateOnlySymbols)
{
    internal int ProvenDataReads { get; init; }
}

internal sealed record UnboundCall(string Name, string Path, int Line, int Column, bool Dynamic, bool Test);

public sealed record OperationCollectionResult(IReadOnlyList<CollectedEvidence> Evidence, OperationCollectionStats Stats)
{
    internal UnboundCall[] UnboundCalls { get; init; } = [];
    internal DiagnosticSite? DynamicSite { get; init; }
    internal OperationPartition? Partition { get; init; }
    internal int ReusedTrees { get; init; }
    internal CollectedEvidence[] Declarations { get; init; } = [];
}

internal sealed record OperationSlice(int Count, OperationCollectionStats Stats, byte[]? DeclarationHash = null);
internal sealed record OperationPartition(string Declarations, OperationSlice[] Trees, string? Layout = null);

public sealed class OperationDependencyCollector
{
    private const string DiAssembly = "Microsoft.Extensions.DependencyInjection.Abstractions";
    private DiagnosticSite? _dynamicSite;
    private int _provenDataReads;
    private List<UnboundCall>? _unboundCalls;
    private readonly EvidenceTree _tree;
    private readonly HashSet<string> _seen = [];

    public OperationDependencyCollector(
        SymbolResolver resolver,
        SourceDocumentRegistry documents,
        SymbolIndex index,
        string profileHash)
        => _tree = new(resolver, documents, resolver.Lookup(index), profileHash);

    private OperationDependencyCollector(OperationDependencyCollector source) => _tree = source._tree.Fork();

    internal OperationCollectionResult CollectTrees(SymbolIndexInput input, SyntaxTree[] trees, CancellationToken token)
        => CollectCore([input], trees, token, collectDeclarations: true);

    internal OperationCollectionResult CollectProject(SymbolIndexInput input, CancellationToken token,
        OperationPartition? prior = null, CollectedEvidence[]? saved = null,
        IReadOnlyDictionary<string, string>? hashes = null, bool rebindOperations = false, UnboundCall[]? savedCalls = null)
    {
        var trees = input.EvidenceTrees(_tree.Documents);
        if (trees.Length < 2) return CollectTrees(input, trees, token);

        var documents = new SourceDocument[trees.Length];
        var ids = new HashSet<string>();
        var retainedSourcesMatch = true;
        for (var i = 0; i < trees.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            if (_tree.Documents.ResolveTreeDocument(input.VariantId, trees[i]) is not { } document || !ids.Add(document.Id))
                return CollectTrees(input, trees, token);
            documents[i] = document;
            if (document.Origin != "userSource" && hashes?.GetValueOrDefault(document.Id) != document.ContentHash)
                retainedSourcesMatch = false;
        }

        string? layout = null;
        var declarationsByFile = new byte[]?[trees.Length];
        var shape = _tree.Resolver.ErrorFreeVariants?.Contains(input.VariantId) == true
            ? DeclarationHash(trees, documents, declarationsByFile, token, out layout) : null;
        CollectedEvidence[]? declarations = null;
        var parts = new OperationCollectionResult[trees.Length];
        var retained = 0;
        if (retainedSourcesMatch && shape != null && prior?.Declarations == shape && prior.Trees.Length == trees.Length &&
            saved != null && hashes != null)
        {
            var first = saved.Length - prior.Trees.Sum(s => s.Count);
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
            else if (!rebindOperations)
            {
                var changed = Enumerable.Range(0, trees.Length).Where(i =>
                    hashes.GetValueOrDefault(documents[i].Id) != documents[i].ContentHash).Take(2).ToArray();
                if (changed is [var edited] && documents[edited].Origin == "userSource" &&
                    !trees[edited].GetRoot(token).ContainsDirectives)
                    declarations = RefreshDeclarations(input, trees[edited], documents[edited].Id, saved.AsSpan(0,first), token);
            }
            var byPath = savedCalls is { Length: > 0 } ? savedCalls.ToLookup(c => c.Path) : null;
            var edit = ProjectBuildRecipeCache.EditFor(input.Compilation);
            for (var i = 0; i < trees.Length; i++)
            {
                var slice = prior.Trees[i];
                var doc = documents[i];
                if (!rebindOperations && slice.Stats.ProvenDataReads == 0 && hashes.TryGetValue(doc.Id, out var hash) &&
                    !HasFactory(saved.AsSpan(first, slice.Count)))
                {
                    var retainedRows = new ArraySegment<CollectedEvidence>(saved, first, slice.Count);
                    if (hash == doc.ContentHash)
                    {
                        parts[i] = new(retainedRows, slice.Stats) { UnboundCalls = byPath?[doc.RelativePath].ToArray() ?? [] };
                        retained++;
                    }
                    else if (edit is not null && hash == edit.PreviousHash && trees[i] == edit.Body.SyntaxTree
                        && RefreshMethod(input, doc, edit, retainedRows, slice, byPath?[doc.RelativePath], token) is { } refreshed)
                        parts[i] = refreshed;
                }
                first += slice.Count;
            }
        }

        void CollectTree(int i)
        {
            if (parts[i] is null)
                parts[i] = new OperationDependencyCollector(this).CollectCore([input], [trees[i]], token,
                    collectDeclarations: declarations is null);
            else if (declarations is null)
            {
                var collector = new DeclarationDependencyCollector(_tree.Fork());
                collector.CollectTree(input, trees[i], token);
                parts[i] = parts[i] with { Declarations = collector.Finish() };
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
            p.Evidence.Count, p.Stats, declarationsByFile[i])).ToArray(), layout);
        var stats = new OperationCollectionStats(parts.Sum(p => p.Stats.BodiesScanned), parts.Sum(p => p.Stats.UnresolvedOperations),
            parts.Sum(p => p.Stats.DynamicReferences), parts.Sum(p => p.Stats.CandidateOnlySymbols))
            { ProvenDataReads = parts.Sum(p => p.Stats.ProvenDataReads) };
        var rows = parts.SelectMany(p => p.Evidence).ToArray();
        var displayChars = 0;
        foreach (var row in rows)
        {
            token.ThrowIfCancellationRequested();
            if (row.ExtensionBinding is not { } binding) continue;
            if (!TryCount(binding, ref displayChars) || binding.OmissionReason == "metadata-budget")
                return CollectTrees(input, trees, token);
        }
        return new(rows, stats)
        {
            UnboundCalls = stats is { DynamicReferences: 0, UnresolvedOperations: 0, CandidateOnlySymbols: 0 }
                ? [] : parts.SelectMany(p => p.UnboundCalls).ToArray(),
            DynamicSite = stats.DynamicReferences == 0 ? null : parts.FirstOrDefault(p => p.DynamicSite != null)?.DynamicSite,
            Partition = partition, ReusedTrees = retained,
            Declarations = declarations ?? parts.SelectMany(p => p.Declarations).ToArray()
        };
    }

    private CollectedEvidence[]? RefreshDeclarations(SymbolIndexInput input, SyntaxTree tree, string document,
        ReadOnlySpan<CollectedEvidence> previous, CancellationToken token)
    {
        var start = -1;
        var end = -1;
        for (var i = 0; i < previous.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var evidence = previous[i].Evidence;
            if (evidence.DocumentId != document) continue;
            if (evidence.MappedLocation != null || end >= 0 && end != i) return null;
            if (start < 0) start = i;
            end = i + 1;
        }
        if (start < 0) return null;
        var collector = new DeclarationDependencyCollector(_tree.Fork());
        collector.CollectTree(input, tree, token);
        var current = collector.Finish();
        if (current.Any(r => r.Evidence.DocumentId != document || r.Evidence.MappedLocation != null)) return null;
        return [.. previous[..start], .. current, .. previous[end..]];
    }

    private OperationCollectionResult? RefreshMethod(SymbolIndexInput input, SourceDocument source, ProjectBuildRecipeCache.BodyEdit edit,
        ArraySegment<CollectedEvidence> saved, OperationSlice slice, IEnumerable<UnboundCall>? calls, CancellationToken token)
    {
        var previous = slice.Stats;
        if (source.Origin != "userSource" || previous.BodiesScanned <= 1) return null;
        var tree = edit.Body.SyntaxTree;
        var delta = edit.Body.Span.Length - edit.Before.Length;
        var rebase = delta != 0 || tree.GetLineSpan(edit.Body.Span, token).EndLinePosition !=
            edit.Previous.SyntaxTree.GetLineSpan(edit.Before, token).EndLinePosition;
        var methodStart = edit.Body.Parent!.SpanStart;
        var changed = new OperationDependencyCollector(this).CollectCore([input], [tree], token, body: edit.Body);
        if (changed.Stats.BodiesScanned != 1 || Merge() is not { } updated) return null;

        var stats = changed.Stats;
        if (previous is { UnresolvedOperations: 0, DynamicReferences: 0, CandidateOnlySymbols: 0 })
            stats = stats with { BodiesScanned = previous.BodiesScanned };
        else
        {
            var priorTree = edit.Previous.SyntaxTree;
            var prior = input with { Compilation = input.Compilation.ReplaceSyntaxTree(tree, priorTree) };
            var old = new OperationDependencyCollector(this).CollectCore([prior], [priorTree], token, body: edit.Previous).Stats;
            if (old.BodiesScanned != 1 || old.UnresolvedOperations > previous.UnresolvedOperations || old.ProvenDataReads != 0
                || old.DynamicReferences > previous.DynamicReferences || old.CandidateOnlySymbols > previous.CandidateOnlySymbols) return null;
            stats = new(previous.BodiesScanned, previous.UnresolvedOperations - old.UnresolvedOperations + stats.UnresolvedOperations,
                previous.DynamicReferences - old.DynamicReferences + stats.DynamicReferences,
                previous.CandidateOnlySymbols - old.CandidateOnlySymbols + stats.CandidateOnlySymbols)
                { ProvenDataReads = stats.ProvenDataReads };
        }
        if (calls != null)
        {
            var oldLines = edit.Previous.SyntaxTree.GetText(token).Lines;
            var newLines = tree.GetText(token).Lines;
            var retained = new List<UnboundCall>(changed.UnboundCalls);
            foreach (var call in calls)
            {
                if ((uint)(call.Line - 1) >= oldLines.Count || call.Column < 1 ||
                    call.Column > oldLines[call.Line - 1].Span.Length) return null;
                var position = oldLines[call.Line - 1].Start + call.Column - 1;
                if (edit.Before.Contains(position)) continue;
                var at = newLines.GetLinePosition(position < edit.Before.End ? position : position + delta);
                retained.Add(call with { Line = at.Line + 1, Column = at.Character + 1 });
            }
            changed = changed with { UnboundCalls = retained.OrderBy(c => c.Line).ThenBy(c => c.Column).ToArray() };
        }
        PhaseMetrics.Count("operations.bodies-reused", previous.BodiesScanned - 1);
        return changed with { Evidence = updated, Stats = stats };

        List<CollectedEvidence>? Merge()
        {
            var result = new List<CollectedEvidence>(saved.Count);
            var insertedRows = false;
            foreach (var row in saved)
            {
                token.ThrowIfCancellationRequested();
                var evidence = row.Evidence;
                if (evidence.PhysicalSpan is not { } span || evidence.DocumentId != source.Id
                    || evidence.SourceContentHash != edit.PreviousHash || evidence.MappedLocation is not null) return null;
                if (!insertedRows && span.Start >= methodStart)
                {
                    insertedRows = true;
                    result.AddRange(changed.Evidence);
                }
                if (edit.Before.Contains(new TextSpan(span.Start, span.Length))) continue;
                var id = evidence.Id;
                if (rebase && span.Start >= edit.Before.End)
                {
                    var offset = new TextSpan(span.Start + delta, span.Length);
                    span = EvidenceTree.Position(offset, tree.GetLineSpan(offset, token));
                    id = EvidenceTree.EvidenceId(evidence.RelationId, evidence.Kind, source.Id, span, row.Producer == "roslyn-endpoint");
                }
                result.Add(row with { Evidence = evidence with { Id = id, PhysicalSpan = span, SourceContentHash = source.ContentHash } });
            }
            if (!insertedRows) result.AddRange(changed.Evidence);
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
        Append(digest, _tree.ProfileHash);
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
        Span<int> location = stackalloc int[4];
        var root = tree.GetRoot(token);
        var text = tree.GetText(token).ToString();
        if (root.ContainsDiagnostics)
        {
            digest.AppendData(BitConverter.GetBytes(-1));
            Append(digest, text);
            return digest.GetHashAndReset();
        }
        var start = 0;
        foreach (var body in ProjectBuildRecipe.MethodBodies(root))
        {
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
            if (generic) location[3] = content.Length;
            positions.AppendData(MemoryMarshal.AsBytes(location));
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
        SyntaxTree[]? selectedTrees, CancellationToken cancellationToken, bool collectDeclarations = false,
        SyntaxNode? body = null)
    {
        _seen.Clear();
        _dynamicSite = null;
        _provenDataReads = 0;
        _unboundCalls = null;
        var declarations = collectDeclarations ? new DeclarationDependencyCollector(_tree) : null;
        var results = new List<CollectedEvidence>();
        var extensionDisplayChars = 0;
        var bodies = 0;
        var unresolved = 0;
        var dynamic = 0;
        var candidateOnly = 0;

        foreach (var input in inputs)
        {
            cancellationToken.ThrowIfCancellationRequested();

            foreach (var tree in selectedTrees ?? input.Compilation.SyntaxTrees)
            {
                _tree.Begin(input, tree, cancellationToken);
                var model = _tree.Model;
                foreach (var root in body is null ? BodyRoots(tree.GetRoot(cancellationToken).DescendantNodes(), declarations) : [body])
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (model.GetOperation(root, cancellationToken) is not { } operation) continue;
                    var owner = model.GetEnclosingSymbol(root.SpanStart, cancellationToken);
                    if (owner is IFieldSymbol { IsImplicitlyDeclared: true, AssociatedSymbol: IPropertySymbol property })
                        owner = property;
                    bodies++;
                    foreach (var node in operation.DescendantsAndSelf())
                        CollectOperation(node, owner, results, ref extensionDisplayChars, ref unresolved, ref dynamic, ref candidateOnly);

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
                            AddEvidence(owner, type, written, "typeUse", results);
                    }
                }
            }
        }

        var stats = new OperationCollectionStats(bodies, unresolved, dynamic, candidateOnly) { ProvenDataReads = _provenDataReads };
        return new(results.AsReadOnly(), stats)
        {
            UnboundCalls = _unboundCalls?.ToArray() ?? [],
            DynamicSite = _dynamicSite,
            Declarations = declarations?.Finish() ?? []
        };
    }

    internal static IEnumerable<IMethodSymbol> MemberCalls(SemanticModel model, MemberDeclarationSyntax member, CancellationToken token)
    {
        var nodes = member.DescendantNodesAndSelf(n => n == member || n is not BaseTypeDeclarationSyntax);
        foreach (var root in BodyRoots(nodes, null))
        {
            token.ThrowIfCancellationRequested();
            if (model.GetOperation(root, token) is not { } body) continue;
            foreach (var operation in body.DescendantsAndSelf())
            {
                token.ThrowIfCancellationRequested();
                if (operation is not IInvocationOperation call ||
                    call.TargetMethod.MethodKind is MethodKind.LocalFunction or MethodKind.AnonymousFunction ||
                    SymbolResolver.NormalizeHarnessMember(call.TargetMethod) is not IMethodSymbol target ||
                    target.ContainingType is null or { TypeKind: TypeKind.Error or TypeKind.Dynamic } ||
                    model.GetSymbolInfo(call.Syntax, token) is { Symbol: null, CandidateSymbols.IsEmpty: false }) continue;
                yield return target;
            }
        }
    }

    private static IEnumerable<SyntaxNode> BodyRoots(IEnumerable<SyntaxNode> nodes, DeclarationDependencyCollector? declarations)
    {
        foreach (var node in nodes)
        {
            declarations?.Visit(node);
            switch (node)
            {
                case BaseMethodDeclarationSyntax method:
                    if (method.Body != null) yield return method.Body;
                    if (method.ExpressionBody != null) yield return method.ExpressionBody;
                    if (method is ConstructorDeclarationSyntax { Initializer: { } initializer }) yield return initializer;
                    break;
                case AccessorDeclarationSyntax accessor:
                    if (accessor.Body != null) yield return accessor.Body;
                    if (accessor.ExpressionBody != null) yield return accessor.ExpressionBody;
                    break;
                case ArrowExpressionClauseSyntax { Parent: PropertyDeclarationSyntax or IndexerDeclarationSyntax or EventDeclarationSyntax } arrow:
                    yield return arrow;
                    break;
                case VariableDeclaratorSyntax { Initializer.Value: { } value, Parent.Parent: FieldDeclarationSyntax or EventFieldDeclarationSyntax }:
                    yield return value;
                    break;
                case PropertyDeclarationSyntax { Initializer.Value: { } initial }:
                    yield return initial;
                    break;
                case GlobalStatementSyntax global:
                    yield return global.Statement;
                    break;
                case AttributeArgumentSyntax argument:
                    yield return argument.Expression;
                    break;
            }
        }
    }

    private void RecordUnboundCall(SyntaxNode syntax, ISymbol? owner, bool dynamic)
    {
        if (syntax is not InvocationExpressionSyntax invocation) return;
        var name = invocation.Expression switch
        {
            MemberAccessExpressionSyntax member => member.Name,
            MemberBindingExpressionSyntax binding => binding.Name,
            SimpleNameSyntax simple => simple,
            _ => null
        };
        if (name == null || name.Identifier.IsMissing ||
            _tree.Documents.ResolveTreeDocument(_tree.Variant, syntax.SyntaxTree) is not { } document) return;
        var start = syntax.SyntaxTree.GetLineSpan(name.Span, _tree.Token).StartLinePosition;
        (_unboundCalls ??= []).Add(new(name.Identifier.ValueText, document.RelativePath, start.Line + 1, start.Character + 1, dynamic,
            owner is IMethodSymbol && owner.GetAttributes().Any(a => HarnessGraphProjector.IsTestAttribute(a.AttributeClass?.Name))));
    }

    private void CollectOperation(IOperation operation, ISymbol? owner, List<CollectedEvidence> results,
        ref int extensionDisplayChars, ref int unresolved, ref int dynamic, ref int candidateOnly)
    {
        var syntax = operation.Syntax;
        if (operation is IInvocationOperation or IMemberReferenceOperation)
        {
            var call = operation as IInvocationOperation;
            ISymbol member = call?.TargetMethod ?? ((IMemberReferenceOperation)operation).Member;
            if (member is IMethodSymbol { ReducedFrom: { } reduced }) member = reduced;
            if (member.ContainingType is not { } type || member is IMethodSymbol && type.TypeKind is TypeKind.Error or TypeKind.Dynamic)
            {
                RecordUnboundCall(syntax, owner, false);
                unresolved++;
                return;
            }

            var indexer = member is IPropertySymbol { IsIndexer: true, ContainingType.IsExtension: true };
            var bind = indexer || !_tree.ErrorFree && member is not IEventSymbol
                || call != null && (member is IMethodSymbol { IsExtensionMethod: true } || RegistrationKind(member.Name) != null);
            var info = bind ? _tree.Model.GetSymbolInfo(syntax, _tree.Token) : default;
            if (info.Symbol is null && !info.CandidateSymbols.IsEmpty)
            {
                RecordUnboundCall(syntax, owner, false);
                candidateOnly++;
                return;
            }

            if (call == null)
            {
                if (indexer)
                {
                    if (!SymbolEqualityComparer.Default.Equals(info.Symbol, member))
                    {
                        unresolved++;
                        return;
                    }
                    member = member.OriginalDefinition;
                }
                AddEvidence(owner, member.ContainingType, syntax, "memberAccess", results, member,
                    member is IMethodSymbol ? null : AccessOf(operation));
                return;
            }

            var previousCount = results.Count;
            AddEvidence(owner, type, syntax, "calls", results, member);
            if (results.Count > previousCount && ExtensionBinding(call, info) is { } binding)
            {
                if (binding.State == HarnessExtensionBindingState.Saved && !TryCount(binding, ref extensionDisplayChars))
                    binding = OmittedBinding("metadata-budget");
                results[previousCount] = results[previousCount] with { ExtensionBinding = binding };
            }
#pragma warning disable RSEXPERIMENTAL002
            if (!call.IsImplicit && syntax is InvocationExpressionSyntax invocation &&
                _tree.Model.GetInterceptorMethod(invocation, _tree.Token) is { OriginalDefinition: { } interceptor })
                AddEvidence(owner, interceptor.ContainingType, syntax, "intercepted_by", results, interceptor);
#pragma warning restore RSEXPERIMENTAL002
            _tree.CollectInvocation(call, owner, results);
            CollectRegistration(call, info, owner, results);
            return;
        }

        ITypeSymbol? target;
        switch (operation)
        {
            case IObjectCreationOperation creation:
                if (creation.Type is null or { TypeKind: TypeKind.Error or TypeKind.Dynamic })
                    unresolved++;
                else AddEvidence(owner, creation.Type, syntax, "constructs", results, creation.Constructor);
                return;
            case ITypeOfOperation typeOf:
                target = typeOf.TypeOperand;
                break;
            case IDefaultValueOperation:
            case IConversionOperation conversion when IsWrittenConversion(conversion):
                target = operation.Type;
                break;
            case IArrayCreationOperation { Type: IArrayTypeSymbol array }:
                target = array.ElementType;
                break;
            case IIsTypeOperation { TypeOperand: { } operand }:
                target = operand;
                break;
            case INameOfOperation:
                if (ReferencedTypeOf(operation.ChildOperations.FirstOrDefault()) is { } referenced)
                    AddEvidence(owner, referenced, syntax, "compileTimeName", results);
                return;
            case IInvalidOperation:
                RecordUnboundCall(syntax, owner, false);
                unresolved++;
                return;
            case IDynamicMemberReferenceOperation access when _tree.ErrorFree && AnonymousDataRead.Proven(access, _tree.Model, _tree.Token):
                _provenDataReads++;
                return;
            case ILiteralOperation { Type.TypeKind: TypeKind.Dynamic }:
            case IDynamicInvocationOperation or IDynamicMemberReferenceOperation or IDynamicIndexerAccessOperation:
                if (operation is IDynamicInvocationOperation) RecordUnboundCall(syntax, owner, true);
                _dynamicSite ??= DiagnosticSite.From(syntax.GetLocation(), (operation as IDynamicMemberReferenceOperation)?.MemberName);
                dynamic++;
                return;
            default:
                if (operation.Kind == OperationKind.None &&
                    _tree.Model.GetSymbolInfo(syntax, _tree.Token) is { Symbol: null, CandidateSymbols.Length: > 0 } candidates)
                {
                    if (operation.Parent is INameOfOperation { ConstantValue.HasValue: true } name &&
                        candidates.CandidateReason == CandidateReason.MemberGroup && !_tree.HasErrors(name.Syntax) &&
                        NameOwner(syntax, candidates) is { } declaring)
                    {
                        AddEvidence(owner, declaring, name.Syntax, "compileTimeName", results);
                        return;
                    }
                    RecordUnboundCall(syntax, owner, false);
                    candidateOnly++;
                }
                else if (operation.Type?.TypeKind == TypeKind.Error)
                {
                    RecordUnboundCall(syntax, owner, false);
                    unresolved++;
                }
                return;
        }

        if (target is null) unresolved++;
        else AddEvidence(owner, target, syntax, "typeUse", results);
    }

    private INamedTypeSymbol? NameOwner(SyntaxNode syntax, SymbolInfo group)
    {
        var first = group.CandidateSymbols[0].ContainingType;
        if (group.CandidateSymbols.All(s => SymbolEqualityComparer.Default.Equals(s.ContainingType, first)))
            return first;
        return syntax is MemberAccessExpressionSyntax access &&
            _tree.Model.GetSymbolInfo(access.Expression, _tree.Token).Symbol is INamedTypeSymbol { TypeKind: not TypeKind.Error } type
            ? type : null;
    }

    private static readonly SymbolDisplayFormat ReceiverFormat = SymbolIndexBuilder.DisplayFormat.WithMiscellaneousOptions(
        SymbolDisplayFormat.FullyQualifiedFormat.MiscellaneousOptions
            | SymbolDisplayMiscellaneousOptions.EscapeKeywordIdentifiers
            | SymbolDisplayMiscellaneousOptions.UseSpecialTypes
            | SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier);
    private static readonly SymbolDisplayFormat MethodFormat = ReceiverFormat
        .WithMemberOptions(SymbolIndexBuilder.SignatureMembers | SymbolDisplayMemberOptions.IncludeModifiers)
        .WithParameterOptions(SymbolIndexBuilder.SignatureParameters
            | SymbolDisplayParameterOptions.IncludeName | SymbolDisplayParameterOptions.IncludeExtensionThis)
        .WithGenericsOptions(SymbolDisplayGenericsOptions.IncludeTypeParameters);

    private HarnessExtensionBinding? ExtensionBinding(IInvocationOperation invocation, SymbolInfo info)
    {
        if (!invocation.TargetMethod.IsExtensionMethod
            || invocation.Syntax is not InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax member }
            || !member.IsKind(SyntaxKind.SimpleMemberAccessExpression)) return null;
        if (info.Symbol is not IMethodSymbol { ReducedFrom: not null } reduced
            || reduced.MethodKind != MethodKind.ReducedExtension || info.CandidateReason != CandidateReason.None
            || !info.CandidateSymbols.IsEmpty) return null;
        var definition = (invocation.TargetMethod.ReducedFrom ?? invocation.TargetMethod).OriginalDefinition;
        if (!SymbolEqualityComparer.Default.Equals(reduced.ReducedFrom.OriginalDefinition, definition)
            || _tree.HasErrors(invocation.Syntax))
            return OmittedBinding("semantic-unavailable");
        var constructed = reduced.GetConstructedReducedFrom();
        if (constructed is null || !constructed.IsStatic || !constructed.IsExtensionMethod || constructed.Parameters.IsEmpty
            || !SymbolEqualityComparer.Default.Equals(constructed.OriginalDefinition, definition))
            return OmittedBinding("semantic-unavailable");
        if (constructed.Arity > 16 || constructed.Parameters.Length > 64) return OmittedBinding("metadata-budget");
        var receiver = _tree.Model.GetTypeInfo(member.Expression, _tree.Token).Type;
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

    private static string? RegistrationKind(string method) => method switch
    {
        "AddScoped" or "TryAddScoped" or "AddKeyedScoped" or "TryAddKeyedScoped" => "registers_scoped",
        "AddTransient" or "TryAddTransient" or "AddKeyedTransient" or "TryAddKeyedTransient" => "registers_transient",
        "AddSingleton" or "TryAddSingleton" or "AddKeyedSingleton" or "TryAddKeyedSingleton" => "registers_singleton",
        "AddHostedService" => "registers_hosted",
        "AddHttpClient" => "registers_http_client",
        _ => null
    };

    private static bool HasFactory(ReadOnlySpan<CollectedEvidence> rows)
    {
        foreach (var row in rows)
            if (row.TargetSymbol is { } target && RegistrationKind(target.Name) != null
                && target.CanonicalSignature.Contains("System.Func", StringComparison.Ordinal)) return true;
        return false;
    }

    private void CollectRegistration(IInvocationOperation invocation, SymbolInfo info, ISymbol? owner, List<CollectedEvidence> results)
    {
        var method = invocation.TargetMethod.ReducedFrom ?? invocation.TargetMethod;
        if (!method.IsExtensionMethod || method.Parameters is not [{ Type.Name: "IServiceCollection" }, ..]
            || method.Parameters[0].Type.ToDisplayString() != "Microsoft.Extensions.DependencyInjection.IServiceCollection"
            || info.Symbol is not IMethodSymbol bound || info.CandidateReason != CandidateReason.None
            || !info.CandidateSymbols.IsEmpty || _tree.HasErrors(invocation.Syntax)) return;

        if (owner is IMethodSymbol { IsImplicitlyDeclared: true, Name: "<Main>$" }) owner = owner.ContainingType;
        if (!_tree.Resolver.IsExternal(method.ContainingType, _tree.Variant))
        {
            AddEvidence(owner, method.ContainingType, invocation.Syntax, "calls_registration", results,
                member: method);
            return;
        }

        var assembly = method.ContainingAssembly;
        if (RegistrationKind(method.Name) is not { } kind || bound.TypeArguments.Length > 2
            || method.Locations.Any(location => !location.IsInMetadata)
            || method.ContainingNamespace.ToDisplayString() is not ("Microsoft.Extensions.DependencyInjection"
                or "Microsoft.Extensions.DependencyInjection.Extensions")
            || assembly.Name is not (DiAssembly or "Microsoft.Extensions.Hosting.Abstractions" or "Microsoft.Extensions.Http")
            || !assembly.Identity.PublicKeyToken.AsSpan().SequenceEqual(EvidenceTree.AspNetKeyToken)) return;

        var types = bound.TypeArguments.Length == 0
            ? invocation.Arguments.OrderBy(a => a.Parameter?.Ordinal).Select(a => a.Value)
                .OfType<ITypeOfOperation>().Select(t => t.TypeOperand).ToArray()
            : bound.TypeArguments.ToArray();
        if (types.Length is 0 or > 2 || !RegistrationType(types[0], out var service)) return;
        var factory = invocation.Arguments.FirstOrDefault(a => a.Parameter?.Type is INamedTypeSymbol
            { DelegateInvokeMethod: { ReturnsVoid: false, Parameters: [{ Type.Name: "IServiceProvider" }, ..] } });
        var implementations = factory is null ? [types[^1]] : FactoryResults(factory.Value, _tree.Model.Compilation, _tree.Token);
        var site = new List<CollectedEvidence>();
        AddEvidence(owner, service, invocation.Syntax, kind + "_service", site);
        if (site.Count == 0) return;
        foreach (var type in implementations)
        {
            if (!RegistrationType(type, out var implementation)
                || factory is not null && (implementation.IsAbstract || implementation.TypeKind != TypeKind.Class)
                || bound.TypeArguments.IsEmpty && !Assignable(service, implementation)
                || factory is not null && !_tree.Model.Compilation.ClassifyCommonConversion(implementation, service).IsImplicit) continue;
            AddEvidence(owner, implementation, invocation.Syntax, kind + "_implementation", site);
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
                        && method.ContainingAssembly.Identity.PublicKeyToken.AsSpan().SequenceEqual(EvidenceTree.AspNetKeyToken):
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
            IAssignmentOperation assignment when assignment.Target == storage =>
                assignment is ICompoundAssignmentOperation or ICoalesceAssignmentOperation ? "readWrite" : "write",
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

    private static ITypeSymbol? ReferencedTypeOf(IOperation? operation) => operation switch
    {
        IMemberReferenceOperation reference => reference.Member.ContainingType,
        IInvocationOperation invocation => invocation.TargetMethod.ContainingType,
        IObjectCreationOperation creation => creation.Type,
        ITypeOfOperation typeOf => typeOf.TypeOperand,
        _ => null
    };

    private void AddEvidence(
        ISymbol? owner,
        ITypeSymbol target,
        SyntaxNode? syntax,
        string kind,
        List<CollectedEvidence> results,
        ISymbol? member = null,
        string? access = null)
    {
        if (syntax is null || owner is null) return;
        var variant = _tree.Variant;
        if (!ReferenceEquals(_lastOwner, owner) || _lastVariant != variant)
        {
            var type = owner switch
            {
                INamedTypeSymbol named => named,
                IMethodSymbol { AssociatedSymbol: { } associated } => associated.ContainingType,
                _ => owner.ContainingType
            };
            if (type is null) return;
            var sameType = ReferenceEquals(_lastType, type) && _lastVariant == variant;
            var id = sameType ? _source.TypeId : Identity.TypeId(variant, SymbolIndexBuilder.TypeKeyOf(type));
            _source = new(id, _tree.Resolver.ResolveMemberId(owner, variant), _tree.Resolver.ResolveCanonicalMemberId(owner, variant),
                PublicSurface.IsExternallyVisible(owner));
            _lastType = type;
            _lastOwner = owner;
            _lastVariant = variant;
        }
        if (_tree.TypeReference(_source, target, syntax, kind, declaration: false, member, access) is { } row
            && _seen.Add(row.Evidence.Id)) results.Add(row);
    }

    /// <summary>
    /// Owner of the reference: accessors are attributed to the property or event they
    /// belong to, lambdas and local functions to the member that contains them.
    /// </summary>
    private ISymbol? _lastOwner;
    private INamedTypeSymbol? _lastType;
    private string? _lastVariant;
    private EvidenceTree.Owner _source;
}
