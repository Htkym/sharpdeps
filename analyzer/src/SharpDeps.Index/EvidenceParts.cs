namespace SharpDeps.Index;

using SharpDeps.Analysis.Contracts.Harness;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;

internal sealed record EvidenceParts(byte[]? Code, byte[]? Relations, byte[]? Markdown, int CodeEdges, byte[]? Layouts = null)
{
    internal static string Layout(int[] starts)
        => Convert.ToHexStringLower(SHA256.HashData(MemoryMarshal.AsBytes(starts.AsSpan())));

    internal static EvidenceParts Encode(IndexSnapshot snapshot, IReadOnlyDictionary<string,int[]> lines, CancellationToken token)
    {
        if (snapshot.OptionsHash is null)
            return new(SavedEvidence.Encode(snapshot, token), null, null, 0);
        var graph = snapshot.Graph;
        var sources = snapshot.Files.Where(f => f.Kind == "markdown").Select(f => f.SourceId).ToHashSet();
        var docs = graph.Nodes.Where(n => n.Kind is HarnessNodeKind.Document or HarnessNodeKind.Section
                or HarnessNodeKind.FrontMatter or HarnessNodeKind.CodeFence or HarnessNodeKind.LinkTarget
                or HarnessNodeKind.SymbolMention || n.Location != null && sources.Contains(n.Location.SourceId))
            .Select(n => n.Id).ToHashSet();
        bool DocumentEdge(HarnessEdge e) => docs.Contains(e.SourceNodeId) || docs.Contains(e.TargetNodeId);
        var empty = graph with { Variants = [], SymbolOccurrences = [], LegacyReferences = [] };
        var documents = new IndexSnapshot(empty with
        {
            Nodes = graph.Nodes.Where(n => docs.Contains(n.Id)).ToArray(),
            Edges = graph.Edges.Where(DocumentEdge).ToArray()
        }, [], snapshot.Documents, snapshot.Aliases, snapshot.SearchText.Where(t => docs.Contains(t.NodeId)).ToArray());
        var markdown = SavedEvidence.Encode(documents, token, graph.SymbolOccurrences);
        if (snapshot.DeferredCodeEdges is { } retained)
        {
            if (documents.Graph.Edges.Count != graph.Edges.Count) throw new InvalidDataException();
            return new(null, null, markdown, retained);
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
        var custom = new HashSet<string>(StringComparer.Ordinal);
        var edges = SavedEvidence.Encode(relations, token, graph.SymbolOccurrences, custom);
        var limited = graph.Edges.Any(e => e.ExtensionBinding?.OmissionReason == "metadata-budget" ||
            e.HttpGetDeclaration?.OmissionReason == "metadata-budget");
        var layouts = snapshot.Files.Where(f => !limited && f.Kind == "source" && !f.Deleted &&
            !custom.Contains(f.SourceId) && lines.ContainsKey(f.SourceId))
            .ToDictionary(f => f.SourceId, f => Layout(lines[f.SourceId]));
        return new(SavedEvidence.Encode(semantic, token), edges, markdown, relations.Graph.Edges.Count,
            IndexDatabase.CompressCache(JsonSerializer.SerializeToUtf8Bytes(layouts)));
    }
}

public sealed partial class IndexReader
{
    private IndexSnapshot ReadEvidence(bool forUpdate, CancellationToken token)
    {
        var rebound = ReadMap("rebound_sources");
        var code = SavedEvidence.Decode((byte[])Meta("evidence"), token, rebound: rebound);
        if (IndexDatabase.Scalar(connection, transaction, "SELECT value FROM meta WHERE key='code_edge_count'") is not string count)
        {
            if (code.Graph.Nodes.Count != NodeCount || code.Graph.Edges.Count != EdgeCount) throw Invalid();
            return code;
        }
        var graph = code.Graph;
        var docs = SavedEvidence.Decode((byte[])Meta("markdown"), token, graph.SymbolOccurrences);
        if (docs.Graph.WorkspaceId != graph.WorkspaceId || !int.TryParse(count, out var deferred)
            || deferred is < 0 or > IndexSnapshotValidator.MaximumCollectionItems
            || deferred + docs.Graph.Edges.Count != EdgeCount
            || graph.Nodes.Count + docs.Graph.Nodes.Count != NodeCount) throw Invalid();
        var edges = docs.Graph.Edges;
        if (forUpdate && IndexDatabase.Scalar(connection, transaction,
            "SELECT 1 FROM meta WHERE key='relations' AND typeof(value)='blob' AND length(value)>0") is null)
            throw Invalid();
        if (!forUpdate)
        {
            var relations = SavedEvidence.Decode((byte[])Meta("relations"), token, graph.SymbolOccurrences, rebound).Graph;
            if (relations.WorkspaceId != graph.WorkspaceId || relations.SnapshotId != graph.SnapshotId
                || relations.Generation != graph.Generation || relations.Edges.Count != deferred) throw Invalid();
            edges = relations.Edges.Concat(edges).OrderBy(e => e.Id, StringComparer.Ordinal).ToArray();
        }
        return code with
        {
            Graph = graph with
            {
                Nodes = graph.Nodes.Concat(docs.Graph.Nodes).OrderBy(n => n.Id, StringComparer.Ordinal).ToArray(),
                Edges = edges, SnapshotId = docs.Graph.SnapshotId, Generation = docs.Graph.Generation,
                Markdown = docs.Graph.Markdown, Diagnostics = docs.Graph.Diagnostics, Coverage = docs.Graph.Coverage
            },
            DeferredCodeEdges = forUpdate ? deferred : null,
            SourceLayouts = forUpdate ? ReadMap("source_layouts") : null,
            Documents = docs.Documents, Aliases = docs.Aliases,
            SearchText = code.SearchText.Concat(docs.SearchText).OrderBy(t => t.NodeId, StringComparer.Ordinal).ToArray()
        };
    }

    private Dictionary<string,string>? ReadMap(string key) =>
        IndexDatabase.Scalar(connection, transaction, "SELECT value FROM meta WHERE key=$key", ("$key", key)) is byte[] data
            ? JsonSerializer.Deserialize<Dictionary<string,string>>(IndexDatabase.Expand(data)) : null;
}
