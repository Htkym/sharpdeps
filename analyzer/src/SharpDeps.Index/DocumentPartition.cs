namespace SharpDeps.Index;

using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using SharpDeps.Analysis.Core.Identity;
using SharpDeps.Analysis.Contracts.Harness;

internal sealed record DocumentPartition(int Selected, int Nodes, int Edges, long Search, byte[] Hashes)
{
    internal long DataVersion { get; init; }

    internal void Verify(IReadOnlyList<IndexDocumentIdentity> documents, Func<string, byte[]> get,
        long dataVersion, CancellationToken token)
    {
        if (DataVersion == dataVersion)
        {
            Read(Selected);
            return;
        }
        for (var i = 0; i < documents.Count; i++) Read(i);

        void Read(int index)
        {
            token.ThrowIfCancellationRequested();
            Check(get(KeyFor(documents[index])), Hashes, index);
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
        parts = null;
        if (rest != null)
        {
            var document = documents.Documents[rest.Selected];
            parts = new(StringComparer.Ordinal)
            {
                [KeyFor(document)] = Pack(document, graph.Nodes, graph.Edges, documents.SearchText)
            };
        }
        else if (documents.Documents.Count > 1)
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
                return SavedEvidence.Encode(documents, token);
            parts = blocks;
        }
        else return SavedEvidence.Encode(documents, token);

        var header = documents with
        {
            Graph = graph with { Nodes = [], Edges = [] }, SearchText = [],
            Documents = documents.Documents.Select(d => d with { Sections = [], BindingNames = null, BindingHash = null, Paragraphs = null }).ToArray()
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
        rest?.Hashes.CopyTo(hashes);
        for (var i = 0; i < documents.Documents.Count; i++)
        {
            if (rest != null && rest.Selected != i) continue;
            SHA256.HashData(parts[KeyFor(documents.Documents[i])], hashes.Slice(32 * i, 32));
        }
        data.CopyTo(result, 24 + size);
        return result;

        byte[] Pack(IndexDocumentIdentity document, IReadOnlyList<HarnessNode> nodes,
            IReadOnlyList<HarnessEdge> edges, IReadOnlyList<IndexSearchText> fields)
        {
            var part = new IndexSnapshot(graph with { Nodes = nodes, Edges = edges, Diagnostics = null,
                Markdown = null }, [], [document], [], fields);
            if (rest == null && documents.Aliases.Count == 0 && document.TailStart != null)
                part = Translate(part, document, token) ?? part;
            return SavedEvidence.Encode(part, token);
        }
    }

    internal static IndexSnapshot Decode(byte[] bytes, Func<string, byte[]> get, CancellationToken token,
        IReadOnlyList<HarnessSymbolOccurrence>? table = null, string? relative = null)
    {
        if (!bytes.AsSpan().StartsWith("MDP2"u8)) return SavedEvidence.Decode(bytes, token, table);
        if (bytes.Length <= 24) throw Invalid();
        var length = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(20));
        if (length is < 2 or > IndexSnapshotValidator.MaximumCollectionItems || 24L + 32L * length >= bytes.Length) throw Invalid();
        var hashes = bytes.AsSpan(24, 32 * length);
        var snapshot = SavedEvidence.Decode(bytes[(24 + hashes.Length)..], token);
        if (snapshot.Documents.Count != length) throw Invalid();
        if (relative != null && !snapshot.Documents.Any(d => d.RelativePath == relative)) relative = null;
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
        var selected = -1;
        var documents = snapshot.Documents.ToArray();
        for (var i = 0; i < documents.Length; i++)
        {
            var doc = documents[i];
            if (relative != null && doc.RelativePath != relative) continue;
            token.ThrowIfCancellationRequested();
            selected = i;
            var body = get(KeyFor(doc));
            Check(body, hashes, i);
            var part = SavedEvidence.Decode(body, token, documentPart: true);
            var document = part.Graph.Nodes.FirstOrDefault(n => n.Kind == HarnessNodeKind.Document);
            if (document?.Location is not { } location || location.ContentHash != doc.ContentHash ||
                part.Graph.Nodes.Any(n => n.Location?.SourceId != location.SourceId) ||
                part.Graph.Edges.Any(e => e.Evidence?.SourceId != location.SourceId) ||
                part.Graph.WorkspaceId != graph.WorkspaceId || part.Graph.Generation > graph.Generation ||
                part.Documents is not [var identity] || identity.RelativePath != doc.RelativePath ||
                identity.DocumentUuid != doc.DocumentUuid || identity.ContentHash != doc.ContentHash ||
                part.SearchText.Any(t => t.Path != doc.RelativePath)) throw Invalid();
            if (identity.LocalKeys && identity.MentionCount is not (>= 0 and <= 16_384)) throw Invalid();
            if (identity.LocalKeys && relative == null)
            {
                part = Translate(part, identity, token) ?? throw Invalid();
                identity = part.Documents[0];
            }
            documents[i] = identity;
            nodes.AddRange(part.Graph.Nodes);
            edges.AddRange(part.Graph.Edges);
            fields.AddRange(part.SearchText);
            count -= part.Graph.Nodes.Count;
            links -= part.Graph.Edges.Count;
            search -= EvidenceParts.SearchLength(part.SearchText);
            if (count < 0 || links < 0 || search < 0) throw Invalid();
        }
        if (selected < 0 || relative == null && (count != 0 || links != 0 || search != 0)) throw Invalid();
        return snapshot with
        {
            Graph = graph with { Nodes = nodes, Edges = edges }, SearchText = fields, Documents = documents,
            Partition = relative == null ? null : new(selected, count, links, search, hashes.ToArray())
        };
    }

    private static IndexSnapshot? Translate(IndexSnapshot part, IndexDocumentIdentity doc, CancellationToken token)
    {
        var graph = part.Graph;
        if (graph.Nodes.FirstOrDefault(n => n.Kind == HarnessNodeKind.Document) is not { Location: { } location } root ||
            doc.ScopeId != graph.WorkspaceId || location.SourceVersion != doc.ContentHash ||
            location.ContentHash != doc.ContentHash || doc.MentionCount is not (>= 0 and <= 16_384)) return null;
        var source = new DocumentKeys(doc, root.Id, location.SourceId, doc.LocalKeys ? null : doc.ContentHash);
        var target = source with { Hash = doc.LocalKeys ? doc.ContentHash : null };
        var ids = source.Rebind(target, graph.Nodes, graph.Edges.Count(e => e.Producer == "sharpdeps-markdown/1"),
            doc.MentionCount.Value, null, token);
        var nodes = new HarnessNode[graph.Nodes.Count];
        for (var i = 0; i < nodes.Length; i++)
        {
            var n = graph.Nodes[i];
            if (n.Kind is not (HarnessNodeKind.Section or HarnessNodeKind.Document or HarnessNodeKind.SourceFile) &&
                !ids.ContainsKey(n.Id)) return null;
            nodes[i] = n with { Id = Id(n.Id), ParentId = n.ParentId == null ? null : Id(n.ParentId) };
        }
        var edges = new HarnessEdge[graph.Edges.Count];
        for (var i = 0; i < edges.Length; i++)
        {
            var e = graph.Edges[i];
            var from = Id(e.SourceNodeId);
            var to = Id(e.TargetNodeId);
            string id;
            if (e.Producer == "markdown-symbol-resolver")
            {
                if (!doc.LocalKeys && e.Id != MarkdownIdentity.ResolverId(e.SourceNodeId, e.TargetNodeId, e.Kind)) return null;
                id = doc.LocalKeys ? MarkdownIdentity.ResolverId(from, to, e.Kind) : "";
            }
            else if (e.Producer == "sharpdeps-markdown/1" && ids.TryGetValue(e.Id, out var mapped)) id = mapped;
            else return null;
            edges[i] = e with { Id = id, SourceNodeId = from, TargetNodeId = to };
        }
        return part with
        {
            Graph = graph with { Nodes = nodes, Edges = edges },
            SearchText = part.SearchText.Select(t => t with { NodeId = Id(t.NodeId) }).ToArray(),
            Documents = [doc with { LocalKeys = !doc.LocalKeys }]
        };

        string Id(string id) => ids.GetValueOrDefault(id, id);
    }

    private static IndexStoreException Invalid() => new("INDEX_INVALID_SNAPSHOT", "Invalid document partition.");
}

internal sealed record DocumentKeys(IndexDocumentIdentity Doc, string Document, string Source, string? Hash)
{
    internal string Id(string kind, int index)
    {
        var ordinal = index.ToString(CultureInfo.InvariantCulture);
        if (Hash == null) return "\0" + kind + ordinal;
        return kind == "mention" ? MarkdownIdentity.ResolverId(Document, Hash, kind, ordinal)
            : MarkdownIdentity.OccurrenceId(Document, Doc.ScopeId, Source, Hash, Hash, Doc.ParserVersion, Doc.OptionsHash, kind, ordinal);
    }

    internal Dictionary<string, string> Rebind(DocumentKeys target, IReadOnlyList<HarnessNode> nodes, int edges, int mentions,
        int? firstEdge, CancellationToken token, int edgeDelta = 1)
    {
        var ids = new Dictionary<string, string>(StringComparer.Ordinal);
        if (Hash != null || target.Hash != null)
        {
            Map("frontmatter", nodes.Count(n => n.Kind == HarnessNodeKind.FrontMatter));
            Map("link-target", nodes.Count(n => n.Kind == HarnessNodeKind.LinkTarget));
            Map("code-fence", nodes.Count(n => n.Kind == HarnessNodeKind.CodeFence));
            Map("mention", mentions);
            Map("edge", edges);
        }
        else if (firstEdge is { } start) Map("edge", edges, start);
        return ids;

        void Map(string kind, int count, int start = 0)
        {
            for (int i = start; i < count; i++)
            {
                token.ThrowIfCancellationRequested();
                if (kind == "edge" && edgeDelta < 0 && i >= firstEdge && i + edgeDelta < firstEdge) continue;
                ids.Add(Id(kind, i), target.Id(kind, kind == "edge" && i >= firstEdge ? i + edgeDelta : i));
            }
        }
    }
}
