namespace SharpDeps.Index;

using SharpDeps.Analysis.Contracts.Harness;

internal static class MarkdownBindings
{
    internal static byte[] Encode(IndexSnapshot snapshot, Dictionary<string, int> ids,
        Dictionary<string, HarnessNode> nodes, CancellationToken token)
    {
        using var stream = new MemoryStream();
        using var writer = new SnapshotEncoder(stream);
        writer.Text(snapshot.Graph.WorkspaceId);
        var documents = snapshot.Files.Where(f => f.Kind == "markdown").Select(f => f.SourceId).ToHashSet();
        writer.Write(snapshot.Graph.Nodes.Count(n => !EvidenceParts.IsDocumentNode(n, documents)));
        writer.Items(snapshot.Catalog.DistinctBy(c => (c.NodeId, c.FullName, c.ShortName))
            .OrderBy(c => c.FullName, StringComparer.Ordinal).ToArray(), symbol =>
        {
            token.ThrowIfCancellationRequested();
            var sid = ids.GetValueOrDefault(symbol.NodeId);
            writer.Write7BitEncodedInt(sid);
            if (sid == 0) writer.Write(Convert.FromHexString(symbol.NodeId.AsSpan(5)));
            writer.Write7BitEncodedInt((int)nodes[symbol.NodeId].Kind);
            writer.Text(symbol.FullName);
            writer.Text(symbol.ShortName);
        });
        return IndexDatabase.CompressCache(stream.GetBuffer().AsSpan(0, (int)stream.Length));
    }
}

public sealed partial class IndexReader
{
    internal IndexSnapshot ForMarkdown(HashSet<string> names, IEnumerable<string> links, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var targets = links.Select(Path.GetFileName).ToHashSet(StringComparer.Ordinal);
        if (names.Any(n => n.StartsWith("hsym_", StringComparison.Ordinal)) ||
            targets.Count > 0 && Files(token).Any(f => f.Kind == "source" && targets.Contains(Path.GetFileName(f.RelativePath))) ||
            IndexDatabase.Scalar(connection, transaction, """
                SELECT value FROM meta WHERE key='markdown_bindings'
                  AND (SELECT value FROM meta WHERE key='markdown_unscoped')='1'
                  AND EXISTS (SELECT 1 FROM meta WHERE key='document_ids')
                """) is not byte[] data)
            return ForUpdate(true, token);
        try
        {
            var header = ReadSourceHeader(token, false);
            var docs = SavedEvidence.Decode((byte[])Meta("markdown"), token);
            if (docs.Graph.WorkspaceId != header.Graph.WorkspaceId ||
                docs.Graph.SnapshotId != (string)Meta("markdown_snapshot_id") ||
                docs.Graph.Generation > Generation || docs.Graph.Generation < Generation && ReadMap("rebound_sources") == null ||
                !int.TryParse((string)Meta("code_edge_count"), out var edges) || edges + docs.Graph.Edges.Count != EdgeCount)
                throw Invalid();

            var all = IndexDatabase.SymbolIds(connection, transaction, out var documentIds);
            if (documentIds == null) throw Invalid();
            var ids = all.ToDictionary(p => p.Value, p => p.Key);
            var referenced = docs.Graph.Edges.Select(e => e.TargetNodeId).ToHashSet(StringComparer.Ordinal);
            var nodes = header.Graph.Nodes.Concat(docs.Graph.Nodes).ToDictionary(n => n.Id);
            var catalog = new List<IndexReuseSymbol>();
            using var stream = new MemoryStream(IndexDatabase.Expand(data));
            using var reader = new SnapshotDecoder(stream, token);
            if (reader.Required() != header.Graph.WorkspaceId) throw Invalid();
            var codeCount = reader.ReadInt32();
            if (codeCount + docs.Graph.Nodes.Count != NodeCount) throw Invalid();
            var count = reader.Read7BitEncodedInt() - 1;
            if (count is < 0 or > IndexSnapshotValidator.MaximumCollectionItems) throw Invalid();
            for (var i = 0; i < count; i++)
            {
                token.ThrowIfCancellationRequested();
                var sid = reader.Read7BitEncodedInt();
                var id = sid == 0 ? "hsym_" + Convert.ToHexStringLower(reader.ReadBytes(32)) : ids[sid];
                var kind = (HarnessNodeKind)reader.Read7BitEncodedInt();
                var full = reader.Required();
                var shortName = reader.Required();
                if (names.Contains(shortName) || names.Contains(full))
                    catalog.Add(new(id, full, shortName, null, null, null, null, null));
                else if (!referenced.Contains(id)) continue;
                nodes.TryAdd(id, new(id, kind, full, null, null));
            }
            if (stream.Position != stream.Length || nodes.Count > NodeCount) throw Invalid();
            if (nodes.Count == NodeCount)
                return ForUpdate(true, token);
            var selected = docs with
            {
                Graph = header.Graph with
                {
                    Nodes = nodes.Values.ToArray(), Markdown = docs.Graph.Markdown, Edges = docs.Graph.Edges
                },
                Catalog = catalog, OptionsHash = header.OptionsHash, MarkdownIds = (all, documentIds),
                OmittedCodeNodes = NodeCount - nodes.Count, DeferredCodeEdges = edges,
                DeferredSearchLength = long.Parse((string)Meta("code_search_length"))
            };
            return ReadSnapshot(true, true, token, selected: selected);
        }
        catch (Exception error) when (error is ArgumentException or InvalidDataException or IOException
            or KeyNotFoundException or OverflowException or FormatException or System.Text.Json.JsonException)
        {
            throw Invalid();
        }
    }
}
