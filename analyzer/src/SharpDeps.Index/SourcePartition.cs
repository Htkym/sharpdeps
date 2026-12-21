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

internal sealed record ReferenceChanges(ExternalReference[] Added, ExternalReference[] Removed)
{
    internal static ReferenceChanges Decode(byte[] data) =>
        JsonSerializer.Deserialize<ReferenceChanges>(IndexDatabase.Expand(data)) ?? throw Invalid();

    internal ReferenceChanges Merge(ReferenceChanges next)
    {
        var entries = Added.Concat(Removed).ToDictionary(r => r.Occurrence.Id);
        var added = Added.Select(r => r.Occurrence.Id).ToHashSet();
        foreach (var reference in next.Added.Concat(next.Removed))
        {
            var id = reference.Occurrence.Id;
            if (!entries.Remove(id)) entries.Add(id, reference);
            if (next.Added.Contains(reference)) added.Add(id);
            else added.Remove(id);
        }
        return new(entries.Values.Where(r => added.Contains(r.Occurrence.Id)).ToArray(),
            entries.Values.Where(r => !added.Contains(r.Occurrence.Id)).ToArray());
    }

    internal IEnumerable<string> ReferenceNames() => Added.Concat(Removed).SelectMany(a => new[]
        { a.Node.Id, a.Binding.FullName, a.Binding.ShortName, a.Binding.DocumentationId }).OfType<string>();

    internal const string NameChanges = """
        SELECT coalesce((SELECT value FROM meta WHERE key='body_names'), x'')
        WHERE EXISTS (SELECT 1 FROM meta WHERE key='source_bindings')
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

    private static IndexStoreException Invalid() => new("INDEX_INVALID_SNAPSHOT", "Invalid source bindings.");
}

internal sealed record SourcePartition(string SourceId, int Length, int PreviousEdges, HarnessEdge[] Edges,
    HarnessSymbolOccurrence[] Declarations)
{
    internal ReferenceChanges References { get; init; } = new([], []);
    internal HashSet<string> Rewritten { get; init; } = [];
    internal bool MovedLines { get; init; }
    internal const int MaxComparedEdges = 16 * 1024;
    internal bool Fits => Length >= 0 && Length <= IndexSnapshotValidator.MaximumInputFileBytes && PreviousEdges >= 0
        && Edges.Length <= MaxComparedEdges && Edges.All(e => e.Evidence?.SourceId == SourceId)
        && References.Added.All(a => a.Node.Name.Length <= IndexSnapshotValidator.MaximumSearchFieldUtf16 &&
            a.Node.Signature?.Length is not > IndexSnapshotValidator.MaximumSearchFieldUtf16);

    internal int NodeChange => References.Added.Count(a => a.Unique) - References.Removed.Count(a => a.Unique);
    internal int EdgeChange => Edges.Length - PreviousEdges;
    internal long SearchChange => References.Added.Sum(a => a.Size) - References.Removed.Sum(a => a.Size);

    internal byte[] Encode()
    {
        var bytes = IndexDatabase.Compress(JsonSerializer.SerializeToUtf8Bytes(this));
        return [..SHA256.HashData(bytes), ..bytes];
    }

    internal static SourcePartition Decode(byte[] data)
    {
        try
        {
            if (data.Length <= 32 || !data.AsSpan(0,32).SequenceEqual(SHA256.HashData(data.AsSpan(32)))) throw Invalid();
            var partition = JsonSerializer.Deserialize<SourcePartition>(IndexDatabase.Expand(data[32..]));
            return partition is { Fits: true } ? partition : throw Invalid();
        }
        catch (Exception e) when (e is JsonException or InvalidDataException or InvalidOperationException) { throw Invalid(); }
    }

    internal static IndexSnapshot Apply(IndexSnapshot saved, IReadOnlyDictionary<string,string>? hashes,
        IReadOnlyList<HarnessEdge>? edges, List<SourcePartition> changes, ReferenceChanges references)
    {
        if (hashes == null || changes.Any(d => !hashes.ContainsKey(d.SourceId))) throw Invalid();
        var graph = saved.Graph;
        var workspace = Guid.ParseExact(graph.WorkspaceId[3..], "N");
        var files = changes.ToDictionary(d => d.SourceId);
        var updates = changes.SelectMany(d => d.Declarations.Select(o => (d.SourceId, Occurrence:o)))
            .ToDictionary(p => (p.SourceId,p.Occurrence.Id), p => p.Occurrence);
        var removed = references.Removed.Select(a => a.Occurrence.Id).ToHashSet();
        var drop = references.Removed.Select(a => a.Node.Id).ToHashSet();
        var deferred = saved.DeferredSearchLength.HasValue;
        HarnessLocation Bind(HarnessLocation location) => hashes.TryGetValue(location.SourceId, out var sha)
            ? location with { ContentHash = sha } : location;
        HarnessSymbolOccurrence Update(HarnessSymbolOccurrence prior)
        {
            if (prior.Declarations is not { Count: > 0 } parts) return prior;
            HarnessLocation[]? next = null;
            foreach (var part in parts)
            {
                if (!updates.Remove((part.SourceId,prior.Id),out var current)) continue;
                if (prior.LogicalSymbolId != current.LogicalSymbolId || prior.VariantId != current.VariantId ||
                    current.Declarations == null || current.Declarations.Count != parts.Count) throw Invalid();
                next ??= parts.ToArray();
                for (var i = 0; i < next.Length; i++)
                {
                    if (parts[i].SourceId != current.Declarations[i].SourceId) throw Invalid();
                    if (parts[i].SourceId == part.SourceId) next[i] = Bind(current.Declarations[i]);
                }
            }
            return next == null ? prior : prior with { Location = next[0], Declarations = next };
        }
        HarnessEdge Rebind(HarnessEdge edge)
        {
            var current = Bind(edge.Evidence!);
            if (current == edge.Evidence) return edge;
            var result = edge with { Evidence = current };
            return result with { Id = SavedEvidence.EdgeId(workspace, result) ?? throw Invalid() };
        }
        var occurrences = graph.SymbolOccurrences.Where(o => !removed.Contains(o.Id)).Select(Update)
            .Concat(references.Added.Select(a => a.Occurrence)).OrderBy(o => o.Id, StringComparer.Ordinal).ToArray();
        drop.ExceptWith(occurrences.Select(o => o.LogicalSymbolId));
        var added = references.Added.DistinctBy(a => a.Node.Id).ExceptBy(graph.Nodes.Select(n => n.Id), a => a.Node.Id).ToArray();
        var relations = edges?.Where(e => e.Evidence == null || !files.ContainsKey(e.Evidence.SourceId))
            .Concat(changes.SelectMany(d => d.Edges).Select(Rebind)).ToArray();
        if (updates.Count != 0 || relations != null && relations.Length != edges!.Count + changes.Sum(d => d.EdgeChange)) throw Invalid();
        return saved with
        {
            Graph = graph with
            {
                Nodes = graph.Nodes.Where(n => !drop.Contains(n.Id)).Select(n =>
                    n is { Kind: HarnessNodeKind.SourceFile, Location: { } site } && files.TryGetValue(site.SourceId, out var file)
                    ? n with { Location = Bind(site) with { RawSpan = new(0,file.Length) } } : n)
                    .Concat(added.Select(a => a.Node)).ToArray(),
                SymbolOccurrences = occurrences,
                LegacyReferences = deferred ? [] : graph.LegacyReferences.Where(l => !removed.Contains(l.OccurrenceId!))
                    .Concat(references.Added.Select(a => a.Legacy)).OrderBy(l => l.LegacyId, StringComparer.Ordinal)
                    .ThenBy(l => l.OccurrenceId, StringComparer.Ordinal).ToArray(),
                Edges = relations ?? []
            },
            Catalog = IndexReuseSymbol.Ordered(saved.Catalog.Except(references.Removed.Select(a => a.Binding)).Concat(references.Added.Select(a => a.Binding))),
            SearchText = deferred ? [] : saved.SearchText.Where(t => !drop.Contains(t.NodeId)).Concat(added.Select(a => a.Search)).ToArray()
        };
    }

    private static IndexStoreException Invalid() => new("INDEX_INVALID_SNAPSHOT", "Invalid saved source partition.");
}
