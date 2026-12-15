namespace SharpDeps.Index;

using SharpDeps.Analysis.Contracts.Harness;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;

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

    internal static bool Matches(string saved, int[] starts)
        => saved.Length == 64 ? Layout(starts).EndsWith(saved, StringComparison.Ordinal) : saved == Layout(starts);

    internal static byte[] Header(IndexSnapshot snapshot, CancellationToken token)
    {
        var graph = snapshot.Graph;
        var header = graph with
        {
            Nodes = graph.Nodes.Where(n => n.Kind is HarnessNodeKind.Workspace or HarnessNodeKind.Project).ToArray(),
            SymbolOccurrences = [], LegacyReferences = [], Edges = [], Markdown = null
        };
        return SavedEvidence.Encode(new IndexSnapshot(header, [], [], [], []) { OptionsHash = snapshot.OptionsHash }, token);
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
        var empty = graph with { Variants = [], SymbolOccurrences = [], LegacyReferences = [] };
        var documents = new IndexSnapshot(empty with
        {
            Nodes = graph.Nodes.Where(n => docs.Contains(n.Id)).ToArray(),
            Edges = graph.Edges.Where(DocumentEdge).ToArray()
        }, [], snapshot.Documents, snapshot.Aliases, snapshot.SearchText.Where(t => docs.Contains(t.NodeId)).ToArray());
        var unscoped = documents.Graph.Edges.All(e => e.SourceOccurrenceId == null && e.TargetOccurrenceId == null);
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
            Documents = [], Aliases = [],
            SearchText = snapshot.SearchText.Where(t => !docs.Contains(t.NodeId)).ToArray()
        };
        var relations = new IndexSnapshot(empty with
        {
            Nodes = [], Edges = graph.Edges.Where(e => !DocumentEdge(e)).ToArray(),
            Markdown = null, Diagnostics = null
        }, [], [], [], []);
        var derived = snapshot.ProjectedRelations != null &&
            relations.Graph.Edges.SequenceEqual(snapshot.ProjectedRelations, ReferenceEqualityComparer.Instance);
        var lookup = semantic with { Graph = semantic.Graph with { LegacyReferences = [] }, SearchText = [] };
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
                () => detailBytes = SavedEvidence.Encode(details, token, graph.SymbolOccurrences, lookupNodes: lookup.Graph.Nodes),
                () => lookupBytes = SavedEvidence.Encode(lookup, token),
                () => (edges, chunks) = RelationChunk.Encode(relations, graph.SymbolOccurrences, custom, existing, derived, token));
        }
        catch (AggregateException error)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(error.Flatten().InnerExceptions[0]);
        }
        if (unicodeLines != null) custom.UnionWith(unicodeLines);
        var limited = !SourceDelta.CanAppend(snapshot) || graph.Edges.Any(e => e.ExtensionBinding?.OmissionReason == "metadata-budget" ||
            e.HttpGetDeclaration?.OmissionReason == "metadata-budget");
        var layouts = snapshot.Files.Where(f => !limited && f.Kind == "source" && !f.Deleted &&
            !custom.Contains(f.SourceId) && lines.ContainsKey(f.SourceId))
            .ToDictionary(f => f.SourceId, f => Layout(lines[f.SourceId]));
        return new(detailBytes, edges, markdown, relations.Graph.Edges.Count,
            IndexDatabase.CompressCache(JsonSerializer.SerializeToUtf8Bytes(layouts)),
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
            throw new IndexStoreException("INDEX_INVALID_SNAPSHOT", "Code search data belongs to another snapshot.");
        return lookup with
        {
            Graph = graph with { LegacyReferences = details.Graph.LegacyReferences },
            SearchText = details.SearchText
        };
    }
}

public sealed partial class IndexReader
{
    private IndexSnapshot ReadEvidence(bool forUpdate, bool markdownOnly, CancellationToken token)
    {
        var rebound = ReadMap("rebound_sources");
        var addition = ReadInsertion(token);
        var deltas = new List<SourceDelta>();
        using (var command = Command("SELECT value FROM meta WHERE key GLOB 'body:*' ORDER BY key"))
        using (var rows = command.ExecuteReader())
            while (ReadRow(rows, token))
            {
                if (deltas.Count >= SourceDelta.MaxChanges || addition != null) throw Invalid();
                deltas.Add(SourceDelta.Decode((byte[])rows[0]));
            }
        var extra = addition?.EdgeChange ?? deltas.Sum(d => d.EdgeChange);
        IndexSnapshot code;
        if (IndexDatabase.Scalar(connection, transaction, "SELECT value FROM meta WHERE key='markdown_inputs'") is byte[] inputs)
        {
            var lookup = SavedEvidence.Decode(inputs, token, rebound: rebound);
            if (!long.TryParse((string)Meta("code_search_length"), out var length) || length < 0 ||
                IndexDatabase.Scalar(connection, transaction,
                    "SELECT 1 FROM meta WHERE key='evidence' AND typeof(value)='blob' AND length(value)>0") is null)
                throw Invalid();
            code = markdownOnly ? lookup with { DeferredSearchLength = length }
                : EvidenceParts.Merge(lookup, (byte[])Meta("evidence"), token);
            if (!markdownOnly && EvidenceParts.SearchLength(code.SearchText) +
                (addition?.SearchChange ?? deltas.Sum(d => d.SearchChange)) != length) throw Invalid();
        }
        else code = SavedEvidence.Decode((byte[])Meta("evidence"), token, rebound: rebound);
        if (IndexDatabase.Scalar(connection, transaction, "SELECT value FROM meta WHERE key='code_edge_count'") is not string count)
        {
            if (code.DeferredSearchLength != null || code.Graph.Nodes.Count != NodeCount || code.Graph.Edges.Count != EdgeCount) throw Invalid();
            return code;
        }
        if (!int.TryParse(count, out var deferred) || deferred < 0 || deferred < extra ||
            deferred > IndexSnapshotValidator.MaximumCollectionItems || (long)deferred - extra > IndexSnapshotValidator.MaximumCollectionItems)
            throw Invalid();
        var graph = code.Graph;
        if (forUpdate && IndexDatabase.Scalar(connection, transaction,
            "SELECT 1 FROM meta WHERE key='relations' AND typeof(value)='blob' AND length(value)>0") is null)
            throw Invalid();
        var relations = forUpdate ? null : RelationChunk.Read((byte[])Meta("relations"), graph, deferred - extra, rebound,
            key => (byte[])Meta(key), token);
        if (addition != null)
        {
            code = addition.Apply(code, rebound, relations);
            graph = code.Graph;
            relations = graph.Edges;
        }
        foreach (var delta in deltas)
        {
            code = delta.Apply(code, rebound, relations);
            graph = code.Graph;
            if (!forUpdate) relations = graph.Edges;
        }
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
            Documents = docs.Documents, Aliases = docs.Aliases,
            SearchText = code.SearchText.Concat(docs.SearchText).OrderBy(t => t.NodeId, StringComparer.Ordinal).ToArray()
        };
    }

    private MemberInsertion? ReadInsertion(CancellationToken token)
    {
        using var command = Command("SELECT key,value FROM meta WHERE key IN ('member_insertion','member_replacement')");
        using var rows = command.ExecuteReader();
        if (!ReadRow(rows, token)) return null;
        if (rows[1] is not byte[] bytes) throw Invalid();
        var edit = MemberInsertion.Decode(bytes);
        if ((edit.Previous == null) != (rows.GetString(0) == "member_insertion") || ReadRow(rows, token)) throw Invalid();
        return edit;
    }

    internal SourceEdits? EditProofs => field ??= IndexDatabase.Scalar(connection, transaction,
        "SELECT value FROM meta WHERE key='edit_proofs'") is byte[] data
            ? JsonSerializer.Deserialize<SourceEdits>(IndexDatabase.Expand(data)) : null;

    internal IndexSnapshot ForSourceEdit(CancellationToken token)
        => ReadSnapshot(true, true, token, sourceOnly: true);

    private IndexSnapshot ReadSourceHeader(CancellationToken token, bool sourceEdit = true)
    {
        if (IndexDatabase.Scalar(connection, transaction, """
            SELECT count(*) FROM meta WHERE key IN ('markdown','markdown_inputs','relations','evidence')
                AND typeof(value)='blob' AND length(value)>0
            """) is not 4L || NodeCount is < 1 or > IndexSnapshotValidator.MaximumCollectionItems ||
            EdgeCount is < 0 or > IndexSnapshotValidator.MaximumCollectionItems ||
            Meta("code_edge_count") is not string count || !int.TryParse(count, out var edges) || edges < 0 || edges > EdgeCount ||
            Meta("code_search_length") is not string size || !long.TryParse(size, out var length) ||
            length is < 0 or > IndexSnapshotValidator.MaximumSearchTextUtf16 ||
            Meta("markdown_snapshot_id") is not string id || string.IsNullOrWhiteSpace(id)) throw Invalid();
        return SavedEvidence.Decode((byte[])Meta("source_header"), token) with
        {
            EditProofs = sourceEdit ? EditProofs : null, SourceLayouts = sourceEdit ? ReadMap("source_layouts") : null,
            DeferredNodeCount = NodeCount, DeferredCodeEdges = EdgeCount
        };
    }

    private Dictionary<string,string>? ReadMap(string key) =>
        IndexDatabase.Scalar(connection, transaction, "SELECT value FROM meta WHERE key=$key", ("$key", key)) is byte[] data
            ? JsonSerializer.Deserialize<Dictionary<string,string>>(IndexDatabase.Expand(data)) : null;
}
