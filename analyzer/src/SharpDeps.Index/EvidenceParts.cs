namespace SharpDeps.Index;

internal sealed record EvidenceParts(byte[]? Code, byte[]? Relations, byte[]? Markdown, int CodeEdges, byte[]? Layouts = null,
    byte[]? MarkdownInputs = null, long CodeSearchLength = 0, bool Unscoped = false, RelationChunk[]? Chunks = null)
{
    internal Dictionary<string, byte[]>? DocumentParts { get; init; }

    internal static bool IsDocumentNode(HarnessNode n, HashSet<string> sources)
        => n.Kind is HarnessNodeKind.Document or HarnessNodeKind.Section
                or HarnessNodeKind.FrontMatter or HarnessNodeKind.CodeFence or HarnessNodeKind.LinkTarget
                or HarnessNodeKind.SymbolMention || n.Location != null && sources.Contains(n.Location.SourceId);

    internal static string Layout(int[] starts)
        => $"{starts.Length}/" + Convert.ToHexStringLower(SHA256.HashData(MemoryMarshal.AsBytes(starts.AsSpan())));

    internal static byte[] Header(IndexSnapshot snapshot, bool markdownEdit, CancellationToken token)
    {
        var graph = snapshot.Graph;
        var header = graph with
        {
            Nodes = graph.Nodes.Where(n => n.Kind is HarnessNodeKind.Workspace or HarnessNodeKind.Project).ToArray(),
            SymbolOccurrences = [], Edges = [], Markdown = null
        };
        var data = SavedEvidence.Serialize(new IndexSnapshot(header, [], [], []) { OptionsHash = snapshot.OptionsHash },
            token, null, null).Span;
        if (!markdownEdit || data.Length > 65536) return IndexDatabase.CompressCache(data, quality: 3);
        const int brotliUncompressed = 1 << 20, lengthOffset = 4;
        const byte finalEmptyBlock = 3;
        var literal = new byte[data.Length + 4];
        var brotliBlock = brotliUncompressed | ((data.Length - 1) << lengthOffset);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(literal, brotliBlock);
        data.CopyTo(literal.AsSpan(3));
        literal[^1] = finalEmptyBlock;
        return literal;
    }

    internal static EvidenceParts Encode(IndexSnapshot snapshot, IReadOnlyDictionary<string,int[]> lines,
        IReadOnlyDictionary<string, byte[]> existing, CancellationToken token, IEnumerable<string>? unicodeLines = null)
    {
        if (snapshot.DeferredNodeCount.HasValue) return new(null, null, null, 0);
        if (snapshot.OptionsHash is null)
            return new(SavedEvidence.Encode(snapshot, token), null, null, 0);
        var graph = snapshot.Graph;
        var sources = snapshot.Files.Where(f => f.Kind == "markdown").Select(f => f.SourceId).ToHashSet();
        var docs = graph.Nodes.Where(n => IsDocumentNode(n, sources))
            .Select(n => n.Id).ToHashSet();
        var scopedDocuments = graph.SymbolOccurrences.Any(o => docs.Contains(o.LogicalSymbolId));
        bool DocumentEdge(HarnessEdge e) => (scopedDocuments || e.SourceOccurrenceId == null || e.TargetOccurrenceId == null)
            && (docs.Contains(e.SourceNodeId) || docs.Contains(e.TargetNodeId));
        var empty = graph with { Variants = [], SymbolOccurrences = [] };
        var documents = new IndexSnapshot(empty with
        {
            Nodes = graph.Nodes.Where(n => docs.Contains(n.Id)).ToArray(),
            Edges = graph.Edges.Where(DocumentEdge).ToArray()
        }, [], snapshot.Documents, snapshot.SearchText.Where(t => docs.Contains(t.NodeId)).ToArray());
        var unscoped = !scopedDocuments && documents.Graph.Edges.All(e => e.SourceOccurrenceId == null);
        Dictionary<string, byte[]>? fragments = null;
        var markdown = unscoped
            ? DocumentPartition.Encode(snapshot, documents, token, out fragments)
            : SavedEvidence.Encode(documents, token, graph.SymbolOccurrences);
        if (snapshot.DeferredCodeEdges is { } retained)
        {
            if (documents.Graph.Edges.Count != graph.Edges.Count) throw new InvalidDataException();
            return new(null, null, markdown, retained, Unscoped: unscoped) { DocumentParts = fragments };
        }
        var semantic = snapshot with
        {
            Graph = graph with
            {
                Nodes = graph.Nodes.Where(n => !docs.Contains(n.Id)).ToArray(),
                Edges = [], Markdown = null, Diagnostics = null
            },
            Documents = [],
            SearchText = snapshot.SearchText.Where(t => !docs.Contains(t.NodeId)).ToArray()
        };
        var relations = new IndexSnapshot(empty with
        {
            Nodes = [], Edges = graph.Edges.Where(e => !DocumentEdge(e)).ToArray(),
            Markdown = null, Diagnostics = null
        }, [], [], []);
        var derived = snapshot.ProjectedRelations != null &&
            relations.Graph.Edges.SequenceEqual(snapshot.ProjectedRelations, ReferenceEqualityComparer.Instance);
        var lookup = semantic with { SearchText = [] };
        var details = semantic with
        {
            Graph = semantic.Graph with { Nodes = [], SymbolOccurrences = [], Variants = [] }, Catalog = []
        };
        byte[]? detailBytes = null, lookupBytes = null, edges = null;
        RelationChunk[]? chunks = null;
        var custom = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            Parallel.Invoke(new ParallelOptions { CancellationToken = token },
                () => detailBytes = SavedEvidence.Encode(details, token, lookupNodes: lookup.Graph.Nodes),
                () => lookupBytes = SavedEvidence.Encode(lookup, token),
                () => (edges, chunks) = RelationChunk.Encode(relations, graph.SymbolOccurrences, custom, existing, derived, token));
        }
        catch (AggregateException error)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(error.Flatten().InnerExceptions[0]);
        }
        if (unicodeLines != null) custom.UnionWith(unicodeLines);
        var limited = graph.Edges.Any(e => e.ExtensionBinding?.OmissionReason == "metadata-budget" ||
            e.HttpGetDeclaration?.OmissionReason == "metadata-budget");
        var layouts = snapshot.Files.Where(f => !limited && f.Kind == "source" && !f.Deleted &&
            !custom.Contains(f.SourceId) && lines.ContainsKey(f.SourceId))
            .ToDictionary(f => f.SourceId, f => Layout(lines[f.SourceId]));
        return new(detailBytes, edges, markdown, relations.Graph.Edges.Count,
            IndexDatabase.CompressCache(IndexJson.Bytes(layouts)),
            lookupBytes, SearchLength(details.SearchText), unscoped, chunks) { DocumentParts = fragments };
    }

    internal static long SearchLength(IReadOnlyList<IndexSearchText> rows)
        => rows.Sum(t => (long)t.Name.Length + t.Signature.Length + t.Heading.Length + t.Body.Length + t.Path.Length);

    internal static IndexSnapshot Merge(IndexSnapshot lookup, byte[] bytes, CancellationToken token)
    {
        var graph = lookup.Graph;
        var details = SavedEvidence.Decode(bytes, token, graph.SymbolOccurrences, lookupNodes: graph.Nodes);
        if (details.Graph.WorkspaceId != graph.WorkspaceId || details.Graph.Generation != graph.Generation
            || details.Graph.SnapshotId != graph.SnapshotId)
            throw InvalidSnapshot("Code search data belongs to another snapshot.");
        return lookup with { SearchText = details.SearchText };
    }
}

public sealed partial class IndexReader
{
    internal bool HasCompleteCodeCatalog(CancellationToken token)
    {
        var graph = OptionalMeta("source_header") is byte[] header
            ? SavedEvidence.Decode(header, token).Graph : ReadEvidence(true, true, token).Graph;
        return graph.Generation == Generation && graph.SnapshotId == (string)Meta("snapshot_id")
            && graph.Diagnostics?.Any(d => d.Code == "cli.completeCodeCatalog") == true;
    }

    private IndexSnapshot ReadEvidence(bool forUpdate, bool markdownOnly, CancellationToken token)
    {
        var rebound = ReadMap("rebound_sources");
        var deltas = new List<SourcePartition>();
        using (var command = Command("SELECT evidence FROM source_partitions"))
        using (var rows = command.ExecuteReader())
            while (ReadRow(rows, token))
            {
                if (deltas.Count >= MaximumCollectionItems) throw Invalid();
                deltas.Add(SourcePartition.Decode((byte[])rows[0]));
            }
        var extra = deltas.Sum(d => d.EdgeChange);
        IndexSnapshot code;
        if (OptionalMeta("markdown_inputs") is byte[] inputs)
        {
            var lookup = SavedEvidence.Decode(inputs, token, rebound: rebound);
            if (!long.TryParse((string)Meta("code_search_length"), out var length) || length < 0 ||
                Scalar(
                    "SELECT 1 FROM meta WHERE key='evidence' AND typeof(value)='blob' AND length(value)>0") is null)
                throw Invalid();
            code = markdownOnly ? lookup with { DeferredSearchLength = length }
                : EvidenceParts.Merge(lookup, (byte[])Meta("evidence"), token);

        }
        else code = SavedEvidence.Decode((byte[])Meta("evidence"), token, rebound: rebound);
        if (OptionalMeta("code_edge_count") is not string count)
        {
            if (code.DeferredSearchLength != null || code.Graph.Nodes.Count != NodeCount || code.Graph.Edges.Count != EdgeCount) throw Invalid();
            return code;
        }
        if (!int.TryParse(count, out var deferred) || deferred < 0 || deferred < extra ||
            deferred > MaximumCollectionItems || (long)deferred - extra > MaximumCollectionItems)
            throw Invalid();
        var graph = code.Graph;
        if (forUpdate && Scalar(
            "SELECT 1 FROM meta WHERE key='relations' AND typeof(value)='blob' AND length(value)>0") is null)
            throw Invalid();
        var relations = forUpdate ? null : RelationChunk.Read((byte[])Meta("relations"), graph, deferred - extra, rebound,
            key => (byte[])Meta(key), token);
        if (deltas.Count > 0)
        {
            var bindings = OptionalMeta("source_bindings");
            code = SourcePartition.Apply(code, rebound, relations, deltas,
                bindings is byte[] bytes ? ReferenceChanges.Decode(bytes) : new([],[]));
            graph = code.Graph;
            if (!forUpdate) relations = graph.Edges;
        }
        if (!markdownOnly && EvidenceParts.SearchLength(code.SearchText) != long.Parse((string)Meta("code_search_length"))) throw Invalid();
        var docs = DocumentPartition.Decode((byte[])Meta("markdown"), key => (byte[])Meta(key), token, graph.SymbolOccurrences);
        if (docs.Graph.WorkspaceId != graph.WorkspaceId || deferred + docs.Graph.Edges.Count != EdgeCount
            || graph.Nodes.Count + docs.Graph.Nodes.Count != NodeCount) throw Invalid();
        var current = docs.Graph;
        if (current.Generation != Generation)
        {
            if (current.Generation >= Generation || current.SnapshotId != (string)Meta("markdown_snapshot_id") ||
                rebound == null) throw Invalid();
            var header = SavedEvidence.Decode((byte[])Meta("source_header"), token).Graph;
            if (header.WorkspaceId != graph.WorkspaceId || header.Coverage != current.Coverage) throw Invalid();
            current = header;
        }
        var edges = docs.Graph.Edges;
        if (!forUpdate) edges = relations!.Concat(edges).OrderBy(e => e.Id, StringComparer.Ordinal).ToArray();
        return code with
        {
            Graph = graph with
            {
                Nodes = graph.Nodes.Concat(docs.Graph.Nodes).OrderBy(n => n.Id, StringComparer.Ordinal).ToArray(),
                Edges = edges, SnapshotId = current.SnapshotId, Generation = current.Generation,
                Markdown = docs.Graph.Markdown, Diagnostics = current.Diagnostics, Coverage = current.Coverage
            },
            DeferredCodeEdges = forUpdate ? deferred : null,
            EditProofs = forUpdate && !markdownOnly ? EditProofs : null,
            ReboundSources = rebound,
            SourceLayouts = forUpdate && !markdownOnly ? ReadMap("source_layouts") : null,
            Documents = docs.Documents,
            SearchText = code.SearchText.Concat(docs.SearchText).OrderBy(t => t.NodeId, StringComparer.Ordinal).ToArray()
        };
    }

    internal SourceEdits? EditProofs => field ??= OptionalMeta("edit_proofs") is byte[] data
            ? IndexJson.Expand<SourceEdits>(data) : null;

    internal IndexSnapshot ForSourceEdit(CancellationToken token)
        => ReadSnapshot(true, true, token, sourceOnly: true);

    private (IndexSnapshot Header, IndexSnapshot Documents) ReadPartitions(CancellationToken token, IReadOnlySet<string>? changed = null)
    {
        var header = ReadSourceHeader(token, changed == null);
        var docs = DocumentPartition.Decode((byte[])Meta("markdown"), key => (byte[])Meta(key), token, changed: changed);
        var rebound = changed == null || docs.Graph.Generation < Generation ? ReadMap("rebound_sources") : null;
        if (docs.Graph.WorkspaceId != header.Graph.WorkspaceId || docs.Graph.SnapshotId != (string)Meta("markdown_snapshot_id")
            || docs.Graph.Generation > Generation || docs.Graph.Generation != Generation && rebound == null)
            throw Invalid();
        return (header with { ReboundSources = rebound }, docs);
    }

    private IndexSnapshot ReadSourceHeader(CancellationToken token, bool sourceEdit = true)
    {
        var nodes = NodeCount;
        var total = EdgeCount;
        if (Scalar("""
            SELECT count(*) FROM meta WHERE key IN ('markdown','markdown_inputs','relations','evidence')
                AND typeof(value)='blob' AND length(value)>0
            """) is not 4L || nodes is < 1 or > MaximumCollectionItems || total is < 0 or > MaximumCollectionItems ||
            Meta("code_edge_count") is not string count || !int.TryParse(count, out var edges) || edges < 0 || edges > total ||
            Meta("code_search_length") is not string size || !long.TryParse(size, out var length) ||
            length is < 0 or > MaximumSearchTextUtf16 ||
            Meta("markdown_snapshot_id") is not string id || string.IsNullOrWhiteSpace(id)) throw Invalid();
        return SavedEvidence.Decode((byte[])Meta("source_header"), token) with
        {
            EditProofs = sourceEdit ? EditProofs : null, SourceLayouts = sourceEdit ? ReadMap("source_layouts") : null,
            DeferredNodeCount = nodes, DeferredCodeEdges = sourceEdit ? total : edges,
            DeferredSearchLength = sourceEdit ? null : length
        };
    }

    private Dictionary<string,string>? ReadMap(string key) =>
        OptionalMeta(key) is byte[] data
            ? IndexJson.Expand<Dictionary<string,string>>(data) : null;
}
