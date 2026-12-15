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

internal readonly record struct TextResize(int Start, int Width, int Change)
{
    internal int End => Start + Width;

    internal HarnessRawSpan Move(HarnessRawSpan span) =>
        span.Start >= End ? new(checked(span.Start + Change), span.Length)
        : span.End <= Start ? span : new(span.Start, checked(span.Length + Change));
}

internal readonly record struct EdgeWindow(int Start, int End, int Shift)
{
    internal bool Fits(int length)
    {
        var previous = (long)length - Shift;
        return Start >= 0 && End >= Start && End + (long)Shift >= 0 && End <= previous + 1 &&
            previous >= 0 && previous <= IndexSnapshotValidator.MaximumInputFileBytes;
    }
}

internal sealed record SourceDelta(string SourceId, int Length, int PreviousEdges, HarnessEdge[] Edges,
    HarnessSymbolOccurrence[] Declarations, ExternalReference[] Added, ExternalReference[] Removed)
{
    public TextResize? Resize { get; init; }
    public EdgeWindow? Window { get; init; }

    internal const int MaxComparedEdges = 16 * 1024;
    internal const int MaxReplacedEdges = 1024;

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

    internal bool Fits
    {
        get
        {
            if (Length < 0 || Length > IndexSnapshotValidator.MaximumInputFileBytes || PreviousEdges < 0) return false;
            if (Resize is { } edit)
                return Window == null && PreviousEdges == 0 && Declarations.Length == 0 &&
                    (edit.Width > 0 ? Edges.Length == 0 : edit.Width == 0 && Edges.Length is > 0 and <= MaxReplacedEdges) &&
                    Added.Length == 0 && Removed.Length == 0 && edit.Start >= 0 &&
                    edit.Width + (long)edit.Change > 0 && edit.Start + (long)edit.Width <= IndexSnapshotValidator.MaximumInputFileBytes &&
                    edit.Start + (long)edit.Width + edit.Change <= Length;
            if (Window is { } window && (!window.Fits(Length) || PreviousEdges + (long)Edges.Length > MaxReplacedEdges))
                return false;
            return Added.Length <= MaxAdded && Added.Sum(a => CatalogSize(a.Binding)) <= MaxText &&
                Added.All(a => a.Node.Name.Length <= IndexSnapshotValidator.MaximumSearchFieldUtf16 &&
                    a.Node.Signature?.Length is not > IndexSnapshotValidator.MaximumSearchFieldUtf16);
        }
    }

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

    internal SourceDelta? Compact(HarnessEdge[] prior, int oldLength)
    {
        var shift = Length - oldLength;
        if (Edges.Any(e => e.Evidence?.RawSpan == null) || prior.Any(e => e.Evidence?.RawSpan == null)) return null;
        var pending = new Dictionary<HarnessEdge, HarnessEdge>(Edges.Length);
        foreach (var edge in Edges)
            if (!pending.TryAdd(Key(edge, 0), edge)) return null;

        var start = oldLength;
        foreach (var edge in prior)
            if (!pending.ContainsKey(Key(edge, 0))) start = Math.Min(start, Position(edge));
        var end = Math.Max(start, -shift);
        foreach (var edge in prior)
        {
            var offset = Position(edge);
            if (offset >= end && !pending.ContainsKey(Key(edge, shift))) end = offset + 1;
        }
        var removed = 0;
        foreach (var edge in prior)
        {
            var offset = Position(edge);
            if (offset >= start && offset < end) removed++;
            else if (!pending.Remove(Key(edge, offset < start ? 0 : shift))) return null;
        }
        var result = this with { Window = new(start, end, shift), PreviousEdges = removed, Edges = pending.Values.ToArray() };
        return result.Fits ? result : null;

        static int Position(HarnessEdge e) => e.Evidence!.RawSpan!.Value.Start;
        static HarnessEdge Key(HarnessEdge e, int offset)
            => e with { Id = "", Evidence = Translate(e.Evidence!, offset) };
    }

    private static HarnessLocation Translate(HarnessLocation location, int offset)
    {
        var span = location.RawSpan ?? throw Invalid();
        return location with { ContentHash = null, RawSpan = new(checked(span.Start + offset), span.Length) };
    }

    internal SourceDelta? Then(SourceDelta next)
    {
        if (SourceId != next.SourceId || Window != null || next.Window != null) return null;
        if (Resize is { } first)
            return Edges.Length == 0 && next.Edges.Length == 0 && next.Resize is { } second && Fits && next.Fits &&
                first.Start == second.Start &&
                first.Width + first.Change == second.Width && Length + second.Change == next.Length
                ? next with { Resize = first with { Change = first.Change + second.Change } } : null;
        if (next.Resize != null || Edges.Length != next.PreviousEdges) return null;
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
        if (!Fits || hashes == null || !hashes.TryGetValue(SourceId, out var hash) ||
            Edges.Any(e => e.Evidence?.SourceId != SourceId)) throw Invalid();
        if (Resize is { } resize) return ApplyResize(saved, edges, hash, resize);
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
                next.Location == null || next.Declarations == null || prior.Declarations == null ||
                !next.Declarations.Any(d => d.SourceId == SourceId) || !prior.Declarations.Any(d => d.SourceId == SourceId) ||
                !next.Declarations.Where(d => d.SourceId != SourceId).Select(Bind).SequenceEqual(
                    prior.Declarations.Where(d => d.SourceId != SourceId).Select(Bind)))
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

        IEnumerable<HarnessEdge> Retained(IReadOnlyList<HarnessEdge> items)
        {
            foreach (var edge in items)
            {
                if (edge.Evidence?.SourceId != SourceId) yield return edge;
                else if (Window is { } window)
                {
                    var start = edge.Evidence.RawSpan?.Start ?? throw Invalid();
                    if (start < window.Start) yield return Rebind(edge);
                    else if (start >= window.End)
                        yield return Rebind(edge with { Evidence = Translate(edge.Evidence, window.Shift) });
                }
            }
        }

        var relations = edges == null ? null : Retained(edges).Concat(Edges.Select(Rebind)).ToArray();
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

    private IndexSnapshot ApplyResize(IndexSnapshot saved, IReadOnlyList<HarnessEdge>? edges, string hash, TextResize edit)
    {
        var graph = saved.Graph;
        if (edit.Change == 0) return saved with { Graph = graph with { Edges = edges ?? [] } };
        var workspace = Guid.ParseExact(graph.WorkspaceId[3..], "N");

        HarnessLocation Shift(HarnessLocation location) => location.SourceId != SourceId ? location : location with
        {
            ContentHash = hash, RawSpan = location.RawSpan is { } span ? edit.Move(span) : null
        };

        HarnessEdge MoveEdge(HarnessEdge item, bool inserted)
        {
            if (item.Evidence?.SourceId != SourceId) return item;
            var edge = item with { Evidence = inserted ? item.Evidence with { ContentHash = hash } : Shift(item.Evidence) };
            return edge with { Id = SavedEvidence.EdgeId(workspace, edge) ?? throw Invalid() };
        }

        return saved with
        {
            Graph = graph with
            {
                Nodes = graph.Nodes.Select(n => n.Location?.SourceId == SourceId
                    ? n with { Location = Shift(n.Location) } : n).ToArray(),
                SymbolOccurrences = graph.SymbolOccurrences.Select(o =>
                    o.Location?.SourceId != SourceId && o.Declarations?.Any(v => v.SourceId == SourceId) != true ? o : o with
                    {
                        Location = o.Location == null ? null : Shift(o.Location),
                        Declarations = o.Declarations?.Select(Shift).ToArray()
                    }).ToArray(),
                Edges = edges?.Select(e => MoveEdge(e, false)).Concat(Edges.Select(e => MoveEdge(e, true))).ToArray() ?? []
            }
        };
    }

    private static IndexStoreException Invalid() => new("INDEX_INVALID_SNAPSHOT", "Invalid saved source delta.");
}
