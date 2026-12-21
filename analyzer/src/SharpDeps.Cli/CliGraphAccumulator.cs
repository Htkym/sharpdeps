namespace SharpDeps.Cli;

using SharpDeps.Analysis.Contracts.Harness;

internal sealed class CliGraphAccumulator(HarnessGraphEnvelope header)
{
    private readonly Dictionary<string, HarnessNode> nodes = header.Nodes.ToDictionary(n => n.Id);
    private readonly Dictionary<string, HarnessEdge> edges = header.Edges.ToDictionary(e => e.Id);
    private readonly Dictionary<string, HarnessVariant> variants = header.Variants.ToDictionary(v => v.Id);
    private readonly Dictionary<string, HarnessSymbolOccurrence> occurrences = header.SymbolOccurrences.ToDictionary(o => o.Id);
    private readonly List<HarnessLegacyReference> legacy = [];
    private HarnessMarkdownIdentity? markdown = header.Markdown;
    private HarnessCoverage coverage = header.Coverage;

    public void Add(HarnessGraphEnvelope graph)
    {
        if (header.Format != graph.Format || header.SchemaVersion != graph.SchemaVersion
            || header.IdentityVersion != graph.IdentityVersion || header.WorkspaceId != graph.WorkspaceId
            || header.SnapshotId != graph.SnapshotId || header.Generation != graph.Generation
            || markdown is not null && graph.Markdown is not null && markdown != graph.Markdown)
            throw new CliIndexException("CLI_GRAPH_MERGE_CONFLICT");
        AddById(nodes, graph.Nodes, n => n.Id);
        AddById(variants, graph.Variants, v => v.Id);
        AddById(occurrences, graph.SymbolOccurrences, o => o.Id);
        AddById(edges, graph.Edges, e => e.Id);
        legacy.AddRange(graph.LegacyReferences);
        markdown ??= graph.Markdown;
        if (graph.Coverage > coverage) coverage = graph.Coverage;
    }

    public HarnessGraphEnvelope Freeze() => header with
    {
        Nodes = Array.AsReadOnly(nodes.Values.OrderBy(n => n.Id, StringComparer.Ordinal).ToArray()),
        Variants = Array.AsReadOnly(variants.Values.OrderBy(v => v.Id, StringComparer.Ordinal).ToArray()),
        SymbolOccurrences = Array.AsReadOnly(occurrences.Values.OrderBy(o => o.Id, StringComparer.Ordinal).ToArray()),
        Edges = Array.AsReadOnly(edges.Values.OrderBy(e => e.Id, StringComparer.Ordinal).ToArray()),
        LegacyReferences = legacy.Count == 0 ? header.LegacyReferences
            : Array.AsReadOnly(header.LegacyReferences.Concat(legacy).Distinct().ToArray()),
        Markdown = markdown,
        Coverage = coverage
    };

    private static void AddById<T>(Dictionary<string, T> target, IEnumerable<T> values, Func<T, string> id) where T : notnull
    {
        foreach (var value in values)
        {
            var key = id(value);
            if (target.TryGetValue(key, out var old) && !EqualityComparer<T>.Default.Equals(old, value))
                throw new CliIndexException("CLI_GRAPH_MERGE_CONFLICT");
            target[key] = value;
        }
    }
}
