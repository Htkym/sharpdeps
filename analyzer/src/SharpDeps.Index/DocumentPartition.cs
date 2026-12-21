namespace SharpDeps.Index;

using System.Buffers.Binary;
using System.Security.Cryptography;
using SharpDeps.Analysis.Contracts.Harness;

internal sealed record DocumentPartition(Dictionary<Guid, byte[]> Retained, int Nodes, int Edges, long Search)
{
    internal byte[]? Revision { get; init; }

    internal void Verify(Func<string, byte[]> get, CancellationToken token)
    {
        if (Revision != null && !get("markdown_revision").AsSpan().SequenceEqual(Revision)) throw Invalid();
        foreach (var (uuid,hash) in Retained)
        {
            token.ThrowIfCancellationRequested();
            Check(get("md:" + uuid.ToString("N")), hash, 0);
        }
    }

    private static void Check(byte[] data, ReadOnlySpan<byte> hashes, int index)
    {
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(data, hash);
        if (!hash.SequenceEqual(hashes.Slice(32 * index, 32))) throw Invalid();
    }

    private static string KeyFor(IndexDocumentIdentity doc) => "md:" + doc.DocumentUuid.ToString("N");

    internal static byte[] Encode(IndexSnapshot snapshot, IndexSnapshot documents, CancellationToken token,
        out Dictionary<string, byte[]>? parts)
    {
        var graph = documents.Graph;
        var rest = snapshot.Partition;
        var occurrences = graph.Edges.Any(e => e.TargetOccurrenceId != null)
            ? snapshot.Graph.SymbolOccurrences.ToDictionary(o => o.Id) : null;
        parts = null;
        if (documents.Documents.Count != 0)
        {
            var files = snapshot.Files.Where(f => f.Kind == "markdown" && !f.Deleted)
                .ToDictionary(f => f.RelativePath, f => f.SourceId, StringComparer.Ordinal);
            var nodes = graph.Nodes.ToLookup(n => n.Location?.SourceId);
            var edges = graph.Edges.ToLookup(e => e.Evidence?.SourceId);
            var fields = documents.SearchText.ToLookup(t => t.Path, StringComparer.Ordinal);
            var blocks = new Dictionary<string, byte[]>(StringComparer.Ordinal);
            int nodeCount = 0, edgeCount = 0, fieldCount = 0;
            foreach (var doc in documents.Documents)
            {
                if (rest?.Retained.ContainsKey(doc.DocumentUuid) == true) continue;
                if (!files.TryGetValue(doc.RelativePath, out var source)) return SavedEvidence.Encode(documents, token);
                var group = nodes[source].ToArray();
                var links = edges[source].ToArray();
                var rows = fields[doc.RelativePath].ToArray();
                nodeCount += group.Length;
                edgeCount += links.Length;
                fieldCount += rows.Length;
                blocks.Add(KeyFor(doc), Pack(doc, group, links, rows));
            }
            if (nodeCount != graph.Nodes.Count || edgeCount != graph.Edges.Count || fieldCount != documents.SearchText.Count)
                throw Invalid();
            parts = blocks;
        }
        else return SavedEvidence.Encode(documents, token);

        var header = documents with
        {
            Graph = graph with { Nodes = [], Edges = [] }, SearchText = [],
            Documents = documents.Documents.Select(d => d with { Sections = [], BindingNames = null, BindingHash = null }).ToArray()
        };
        var data = SavedEvidence.Encode(header, token);
        var size = checked(32 * documents.Documents.Count);
        var result = new byte[checked(24 + size + data.Length)];
        "MDP2"u8.CopyTo(result);
        BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(4), graph.Nodes.Count + (rest?.Nodes ?? 0));
        BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(8), graph.Edges.Count + (rest?.Edges ?? 0));
        BinaryPrimitives.WriteInt64LittleEndian(result.AsSpan(12), EvidenceParts.SearchLength(documents.SearchText) + (rest?.Search ?? 0));
        BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(20), documents.Documents.Count);
        var hashes = result.AsSpan(24, size);
        for (var i = 0; i < documents.Documents.Count; i++)
        {
            var doc = documents.Documents[i];
            var hash = hashes.Slice(32 * i, 32);
            if (rest?.Retained.TryGetValue(doc.DocumentUuid, out var prior) == true) prior.CopyTo(hash);
            else SHA256.HashData(parts[KeyFor(doc)], hash);
        }
        data.CopyTo(result, 24 + size);
        return result;

        byte[] Pack(IndexDocumentIdentity document, IReadOnlyList<HarnessNode> nodes,
            IReadOnlyList<HarnessEdge> edges, IReadOnlyList<IndexSearchText> fields)
        {
            var targets = edges.Select(e => e.TargetOccurrenceId).OfType<string>().Distinct()
                .Select(id => occurrences![id] with { Location = null, Declarations = null }).ToArray();
            var part = new IndexSnapshot(graph with { Nodes = nodes, Edges = edges, Diagnostics = null,
                Markdown = null, SymbolOccurrences = targets }, [], [document], [], fields);
            return SavedEvidence.Encode(part, token);
        }
    }

    internal static IndexSnapshot Decode(byte[] bytes, Func<string, byte[]> get, CancellationToken token,
        IReadOnlyList<HarnessSymbolOccurrence>? table = null, IReadOnlySet<string>? changed = null)
    {
        if (!bytes.AsSpan().StartsWith("MDP2"u8)) return SavedEvidence.Decode(bytes, token, table);
        if (bytes.Length <= 24) throw Invalid();
        var length = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(20));
        if (length is < 1 or > IndexSnapshotValidator.MaximumCollectionItems || 24L + 32L * length >= bytes.Length) throw Invalid();
        var hashes = bytes.AsSpan(24, 32 * length);
        var snapshot = SavedEvidence.Decode(bytes[(24 + hashes.Length)..], token);
        if (snapshot.Documents.Count != length) throw Invalid();
        var graph = snapshot.Graph;
        var count = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(4));
        var links = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(8));
        var search = BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(12));
        if (count is < 0 or > IndexSnapshotValidator.MaximumCollectionItems ||
            links is < 0 or > IndexSnapshotValidator.MaximumCollectionItems ||
            search is < 0 or > IndexSnapshotValidator.MaximumSearchTextUtf16) throw Invalid();
        var nodes = new List<HarnessNode>();
        var edges = new List<HarnessEdge>();
        var fields = new List<IndexSearchText>();
        var retained = new Dictionary<Guid, byte[]>();
        var documents = snapshot.Documents.ToArray();
        for (var i = 0; i < documents.Length; i++)
        {
            var doc = documents[i];
            token.ThrowIfCancellationRequested();
            if (changed != null && !changed.Contains(doc.RelativePath))
            {
                retained.Add(doc.DocumentUuid, hashes.Slice(32 * i, 32).ToArray());
                continue;
            }
            var body = get(KeyFor(doc));
            Check(body, hashes, i);
            var part = SavedEvidence.Decode(body, token);
            var document = part.Graph.Nodes.FirstOrDefault(n => n.Kind == HarnessNodeKind.Document);
            if (document?.Location is not { } location || location.ContentHash != doc.ContentHash ||
                part.Graph.Nodes.Any(n => n.Location?.SourceId != location.SourceId) ||
                part.Graph.Edges.Any(e => e.Evidence?.SourceId != location.SourceId) ||
                part.Graph.WorkspaceId != graph.WorkspaceId || part.Graph.Generation > graph.Generation ||
                part.Documents is not [var identity] || identity.RelativePath != doc.RelativePath ||
                identity.DocumentUuid != doc.DocumentUuid || identity.ContentHash != doc.ContentHash ||
                part.SearchText.Any(t => t.Path != doc.RelativePath)) throw Invalid();
            documents[i] = identity;
            nodes.AddRange(part.Graph.Nodes);
            edges.AddRange(part.Graph.Edges);
            fields.AddRange(part.SearchText);
            count -= part.Graph.Nodes.Count;
            links -= part.Graph.Edges.Count;
            search -= EvidenceParts.SearchLength(part.SearchText);
            if (count < 0 || links < 0 || search < 0) throw Invalid();
        }
        if (retained.Count == 0 && (count != 0 || links != 0 || search != 0)) throw Invalid();
        return snapshot with
        {
            Graph = graph with { Nodes = nodes, Edges = edges }, SearchText = fields, Documents = documents,
            Partition = changed == null ? null : new(retained, count, links, search)
        };
    }

    private static IndexStoreException Invalid() => new("INDEX_INVALID_SNAPSHOT", "Invalid document partition.");
}
