namespace SharpDeps.Index;

using System.Buffers;
using System.IO.Compression;
using System.Security.Cryptography;
using SharpDeps.Analysis.Contracts.Harness;

internal sealed record RelationChunk(string Key, byte[]? Data, int[] References)
{
    internal static (byte[], RelationChunk[]) Encode(IndexSnapshot snapshot,
        IReadOnlyList<HarnessSymbolOccurrence> occurrences, HashSet<string> custom,
        IReadOnlyDictionary<string, byte[]> existing, bool derivedIds, CancellationToken token)
    {
        var graph = snapshot.Graph;
        var indices = occurrences.Select((o, i) => (o.Id, i)).ToDictionary(x => x.Id, x => x.i);
        var groups = graph.Edges.GroupBy(e => e.VariantId).ToArray();
        var parts = new RelationChunk[groups.Length];
        Parallel.For(0, parts.Length, new ParallelOptions { CancellationToken = token }, i =>
        {
            var group = groups[i];
            var ordered = group.GroupBy(e => e.Evidence?.SourceId)
                .SelectMany(g => g.OrderBy(e => e.Evidence?.RawSpan?.Start)).ToArray();
            var slots = new HashSet<int>();
            foreach (var edge in ordered)
            {
                if (edge.SourceOccurrenceId != null) slots.Add(indices[edge.SourceOccurrenceId]);
                if (edge.TargetOccurrenceId != null) slots.Add(indices[edge.TargetOccurrenceId]);
            }
            var mapping = slots.ToArray();
            var local = mapping.Select(index => occurrences[index]).ToArray();
            var segment = snapshot with { Graph = graph with
            {
                SnapshotId = group.Key ?? graph.WorkspaceId, Generation = 1, Edges = ordered
            } };
            var nonstandard = new HashSet<string>(StringComparer.Ordinal);
            var raw = SavedEvidence.Serialize(segment, token, local, null, nonstandard, derivedIds).Span;
            var key = KeyFor(raw);
            var bytes = existing.TryGetValue(key, out var saved) && Matches(saved, raw)
                ? null : IndexDatabase.CompressCache(raw, quality: 2);
            if (nonstandard.Count > 0) lock (custom) custom.UnionWith(nonstandard);
            parts[i] = new(key, bytes, mapping);
        });

        using var output = new MemoryStream();
        using var writer = new SnapshotEncoder(output);
        writer.Text(graph.WorkspaceId);
        writer.Text(graph.SnapshotId);
        writer.Write(graph.Generation);
        writer.Items(parts, part =>
        {
            writer.Text(part.Key);
            writer.Items(part.References, writer.Write7BitEncodedInt);
        });
        var manifest = IndexDatabase.Compress(output.GetBuffer().AsSpan(0, (int)output.Length));
        return ([.. "SDR1"u8, .. SHA256.HashData(manifest), .. manifest], parts);
    }

    private static bool Matches(byte[] saved, ReadOnlySpan<byte> raw)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(raw.Length);
        try
        {
            return BrotliDecoder.TryDecompress(saved, buffer.AsSpan(0, raw.Length), out var written) &&
                raw.SequenceEqual(buffer.AsSpan(0, written));
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    internal static string KeyFor(ReadOnlySpan<byte> bytes) => "rel:" + Convert.ToHexStringLower(SHA256.HashData(bytes));

    internal static IReadOnlyList<HarnessEdge> Read(byte[] bytes, HarnessGraphEnvelope graph, int expected,
        IReadOnlyDictionary<string, string>? rebound, Func<string, byte[]> fetch, CancellationToken token)
    {
        if (!bytes.AsSpan().StartsWith("SDR1"u8))
        {
            var prior = SavedEvidence.Decode(bytes, token, graph.SymbolOccurrences, rebound).Graph;
            if (prior.WorkspaceId != graph.WorkspaceId || prior.SnapshotId != graph.SnapshotId
                || prior.Generation != graph.Generation || prior.Edges.Count != expected) throw Invalid();
            return prior.Edges;
        }
        try
        {
            if (bytes.Length <= 36 || !bytes.AsSpan(4, 32).SequenceEqual(SHA256.HashData(bytes.AsSpan(36)))) throw Invalid();
            using var stream = new MemoryStream(IndexDatabase.Expand(bytes[36..]));
            using var reader = new SnapshotDecoder(stream, token);
            if (reader.Required() != graph.WorkspaceId || reader.Required() != graph.SnapshotId ||
                reader.ReadInt64() != graph.Generation) throw Invalid();
            var result = new List<HarnessEdge>(expected);
            var count = reader.Read7BitEncodedInt() - 1;
            if (count < 0 || count > graph.Variants.Count + 1 || count > expected) throw Invalid();
            for (var part = 0; part < count; part++)
            {
                token.ThrowIfCancellationRequested();
                var key = reader.Required();
                if (!key.StartsWith("rel:", StringComparison.Ordinal) || key.Length != 68) throw Invalid();
                var data = fetch(key);
                var local = reader.RequiredItems(() => graph.SymbolOccurrences[reader.Read7BitEncodedInt()]);
                var segment = SavedEvidence.Decode(data, token, local, rebound, partitionKey: key).Graph;
                if (segment.WorkspaceId != graph.WorkspaceId || segment.Generation != 1 || segment.Edges.Count == 0 ||
                    segment.Edges.Count > expected - result.Count ||
                    segment.Edges.Any(e => (e.VariantId ?? graph.WorkspaceId) != segment.SnapshotId)) throw Invalid();
                result.AddRange(segment.Edges);
            }
            if (result.Count != expected || stream.Position != stream.Length) throw Invalid();
            return result;
        }
        catch (Exception error) when (error is IOException or ArgumentException or IndexOutOfRangeException
            or OverflowException or FormatException or InvalidDataException or InvalidCastException or InvalidOperationException)
        {
            throw Invalid();
        }
        static IndexStoreException Invalid() => new("INDEX_INVALID_SNAPSHOT", "Invalid relation partition.");
    }
}
