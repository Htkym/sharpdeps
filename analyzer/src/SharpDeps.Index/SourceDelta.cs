namespace SharpDeps.Index;

using System.Security.Cryptography;
using System.Text.Json;
using SharpDeps.Analysis.Contracts.Harness;

internal sealed record ExternalReference(HarnessNode Node, HarnessSymbolOccurrence Occurrence, HarnessLegacyReference Legacy,
    IndexReuseSymbol Binding, bool Unique)
{
    internal IndexSearchText Search => new(Node.Id, Node.Name, Node.Signature ?? "", "", "", "");
    internal long Size => Unique ? (long)Node.Name.Length + (Node.Signature?.Length ?? 0) : 0;
}

internal sealed record SourceDelta(string SourceId, int Length, int PreviousEdges, HarnessEdge[] Edges,
    HarnessSymbolOccurrence[] Declarations, ExternalReference[] Added, ExternalReference[] Removed)
{
    private const int MaxAdded = 16;
    private const int MaxText = 64 * 1024;
    internal const int MaxChanges = 16;

    internal static bool CanAppend(IndexSnapshot snapshot)
    {
        const int limit = IndexSnapshotValidator.MaximumCollectionItems - MaxChanges * MaxAdded;
        return snapshot.Graph.SymbolOccurrences.Count <= limit && snapshot.Graph.LegacyReferences.Count <= limit &&
            snapshot.Catalog.Count <= limit && snapshot.Catalog.Sum(CatalogSize) <=
                IndexSnapshotValidator.MaximumReuseCatalogUtf16 - MaxChanges * MaxText;
    }

    private static long CatalogSize(IndexReuseSymbol symbol) => (long)symbol.FullName.Length + symbol.ShortName.Length +
        (symbol.DocumentationId?.Length ?? 0) + (symbol.Project?.Length ?? 0) + (symbol.Namespace?.Length ?? 0) +
        (symbol.VariantId?.Length ?? 0) + (symbol.SourceId?.Length ?? 0);

    internal bool Fits => Added.Length <= MaxAdded && Added.Sum(a => CatalogSize(a.Binding)) <= MaxText &&
        Added.All(a => a.Node.Name.Length <= IndexSnapshotValidator.MaximumSearchFieldUtf16 &&
            a.Node.Signature?.Length is not > IndexSnapshotValidator.MaximumSearchFieldUtf16);
    internal IEnumerable<string> ReferenceNames() => Added.Concat(Removed).SelectMany(a => new[]
        { a.Node.Id, a.Binding.FullName, a.Binding.ShortName, a.Binding.DocumentationId }).OfType<string>();

    internal const string NameChanges = """
        SELECT coalesce((SELECT value FROM meta WHERE key='body_names'), x'')
        WHERE EXISTS (SELECT 1 FROM meta WHERE key GLOB 'body:*')
        """;

    internal static bool RequiresCatalog(object? data, HashSet<string> names)
    {
        if (data is not byte[] bytes) return false;
        if (bytes.Length == 0) return true;
        var reader = new Utf8JsonReader(IndexDatabase.Expand(bytes));
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartArray) throw Invalid();
        var match = false;
        while (reader.Read() && reader.TokenType == JsonTokenType.String)
            match |= names.Contains(reader.GetString()!);
        if (reader.TokenType != JsonTokenType.EndArray || reader.Read()) throw Invalid();
        return match;
    }

    internal int NodeChange => Added.Count(a => a.Unique) - Removed.Count(a => a.Unique);
    internal int EdgeChange => Edges.Length - PreviousEdges;
    internal long SearchChange => Added.Sum(a => a.Size) - Removed.Sum(a => a.Size);

    internal SourceDelta? Then(SourceDelta next)
    {
        if (SourceId != next.SourceId || Edges.Length != next.PreviousEdges) return null;
        var result = next with
        {
            PreviousEdges = PreviousEdges,
            Added = [..Added.Except(next.Removed), ..next.Added.Except(Removed)],
            Removed = [..Removed.Except(next.Added), ..next.Removed.Except(Added)]
        };
        return result.Fits && result.NodeChange == NodeChange + next.NodeChange &&
            result.SearchChange == SearchChange + next.SearchChange ? result : null;
    }

    internal byte[] Encode()
    {
        var bytes = IndexDatabase.Compress(JsonSerializer.SerializeToUtf8Bytes(this));
        return [..SHA256.HashData(bytes), ..bytes];
    }

    internal static SourceDelta Decode(byte[] data)
    {
        try
        {
            if (data.Length <= 32 || !data.AsSpan(0,32).SequenceEqual(SHA256.HashData(data.AsSpan(32)))) throw Invalid();
            return JsonSerializer.Deserialize<SourceDelta>(IndexDatabase.Expand(data[32..])) ?? throw Invalid();
        }
        catch (Exception e) when (e is JsonException or InvalidDataException or InvalidOperationException) { throw Invalid(); }
    }

    internal IndexSnapshot Apply(IndexSnapshot saved, IReadOnlyDictionary<string,string>? hashes,
        IReadOnlyList<HarnessEdge>? edges)
    {
        if (!Fits || hashes == null || !hashes.TryGetValue(SourceId, out var hash) || Length < 0 ||
            PreviousEdges < 0 || Edges.Any(e => e.Evidence?.SourceId != SourceId)) throw Invalid();
        var graph = saved.Graph;
        var workspace = Guid.ParseExact(graph.WorkspaceId[3..], "N");
        var updates = Declarations.ToDictionary(o => o.Id);
        var drop = Removed.Where(a => a.Unique).Select(a => a.Node.Id).ToHashSet();
        var removed = Removed.Select(a => a.Occurrence.Id).ToHashSet();
        var added = Added.Where(a => a.Unique).ToArray();
        var deferred = saved.DeferredSearchLength.HasValue;
        HarnessLocation Bind(HarnessLocation location) => hashes.TryGetValue(location.SourceId, out var sha)
            ? location with { ContentHash = sha } : location;
        HarnessSymbolOccurrence Update(HarnessSymbolOccurrence prior)
        {
            if (!updates.Remove(prior.Id, out var next)) return prior;
            if (prior.LogicalSymbolId != next.LogicalSymbolId || prior.VariantId != next.VariantId ||
                next.Location == null || next.Declarations == null || next.Declarations.Any(d => d.SourceId != SourceId) ||
                prior.Declarations == null || prior.Declarations.Any(d => d.SourceId != SourceId))
                throw Invalid();
            return next with { Location = Bind(next.Location), Declarations = next.Declarations.Select(Bind).ToArray() };
        }
        HarnessEdge Rebind(HarnessEdge edge)
        {
            if (edge.Evidence!.ContentHash == hash) return edge;
            var result = edge with { Evidence = Bind(edge.Evidence) };
            return result with { Id = SavedEvidence.EdgeId(workspace, result) ?? throw Invalid() };
        }
        var occurrences = graph.SymbolOccurrences.Where(o => !removed.Contains(o.Id)).Select(Update)
            .Concat(Added.Select(a => a.Occurrence)).OrderBy(o => o.Id, StringComparer.Ordinal).ToArray();
        var relations = edges?.Where(e => e.Evidence?.SourceId != SourceId).Concat(Edges.Select(Rebind)).ToArray();
        if (updates.Count != 0 || relations != null && relations.Length != edges!.Count + EdgeChange) throw Invalid();
        return saved with
        {
            Graph = graph with
            {
                Nodes = graph.Nodes.Where(n => !drop.Contains(n.Id)).Select(n =>
                    n.Kind == HarnessNodeKind.SourceFile && n.Location?.SourceId == SourceId
                        ? n with { Location = n.Location with { RawSpan = new(0,Length), ContentHash = hash } } : n)
                    .Concat(added.Select(a => a.Node)).ToArray(),
                SymbolOccurrences = occurrences,
                LegacyReferences = deferred ? [] : graph.LegacyReferences.Where(l => !removed.Contains(l.OccurrenceId!))
                    .Concat(Added.Select(a => a.Legacy)).OrderBy(l => l.LegacyId, StringComparer.Ordinal)
                    .ThenBy(l => l.OccurrenceId, StringComparer.Ordinal).ToArray(),
                Edges = relations ?? []
            },
            Catalog = IndexReuseSymbol.Ordered(saved.Catalog.Except(Removed.Select(a => a.Binding)).Concat(Added.Select(a => a.Binding))),
            SearchText = deferred ? [] : saved.SearchText.Where(t => !drop.Contains(t.NodeId)).Concat(added.Select(a => a.Search)).ToArray()
        };
    }

    private static IndexStoreException Invalid() => new("INDEX_INVALID_SNAPSHOT", "Invalid saved source delta.");
}
