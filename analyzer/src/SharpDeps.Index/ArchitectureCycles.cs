namespace SharpDeps.Index;

using System.Buffers.Binary;

internal sealed record ArchitectureCycle(bool Project, string[] Members, string[] Witness, string Evidence)
{
    [System.Text.Json.Serialization.JsonIgnore] internal string? File { get; init; }
    [System.Text.Json.Serialization.JsonIgnore] internal int Line { get; init; }
}

internal sealed class ArchitectureCycles(CancellationToken token)
{
    internal const string Key = "scc_summary_v1";
    private readonly record struct Arc(int Kind, int File, int Line, long Hits);
    private readonly Dictionary<int, (string? Project, string? Namespace)> scopes = [];
    private readonly Dictionary<string, string> projects = [];
    private readonly Dictionary<(string From, string To), Arc> projectEdges = [], namespaceEdges = [];

    internal void AddSymbol(int sid, string nodeId, IReadOnlyDictionary<string, HarnessNode> nodes)
    {
        token.ThrowIfCancellationRequested();
        string? ns = null;
        for (var depth = 0; nodes.TryGetValue(nodeId, out var node); depth++)
        {
            if (depth >= 4096) throw InvalidSnapshot("Cyclic symbol ancestry.");
            if (node.Kind == HarnessNodeKind.Namespace) ns = node.Name;
            if (node.Kind == HarnessNodeKind.Project)
            {
                projects[node.Id] = node.Name;
                scopes[sid] = (node.Id, ns);
                break;
            }
            if (node.ParentId == null) break;
            nodeId = node.ParentId;
        }
    }

    internal static bool IsCodeDependency(int kind) =>
        kind > 0 && kind < GraphProjection.Kinds.Length && kind is not (16 or 17 or 20 or 27);

    internal void AddEdge(int source, int target, int kind, int file, int line, int hits)
    {
        token.ThrowIfCancellationRequested();
        if (!IsCodeDependency(kind) || !scopes.TryGetValue(source, out var from) ||
            !scopes.TryGetValue(target, out var to)) return;
        Add(projectEdges, from.Project, to.Project);
        Add(namespaceEdges, from.Namespace, to.Namespace);

        void Add(Dictionary<(string, string), Arc> edges, string? left, string? right)
        {
            if (left == null || right == null || left == right) return;
            ref var edge = ref CollectionsMarshal.GetValueRefOrAddDefault(edges, (left, right), out var present);
            edge = !present || (file,line,kind).CompareTo((edge.File,edge.Line,edge.Kind)) < 0
                ? new(kind, file, line, edge.Hits + hits) : edge with { Hits = edge.Hits + hits };
        }
    }

    internal ArchitectureCycle[] Summary(IReadOnlyDictionary<int, string> paths)
    {
        var cycles = new List<ArchitectureCycle>();
        Collect(projectEdges, true);
        Collect(namespaceEdges, false);
        return cycles.ToArray();

        void Collect(Dictionary<(string From, string To), Arc> edges, bool project)
        {
            string Name(string id) => project ? projects[id] : id;
            var graph = edges.Keys.GroupBy(p => p.From).ToDictionary(g => g.Key,
                g => g.Select(p => p.To).OrderBy(Name, StringComparer.Ordinal).ToArray());
            foreach (var members in Components(graph))
            {
                var cut = members.SelectMany(from => graph[from].Where(members.Contains).Select(to => (from,to)))
                    .OrderBy(pair => edges[pair].Hits)
                    .ThenBy(pair => Name(pair.from), StringComparer.Ordinal)
                    .ThenBy(pair => Name(pair.to), StringComparer.Ordinal).First();
                var edge = edges[cut];
                var evidence = $"{GraphProjection.Kinds[edge.Kind]} at {paths[edge.File]}:{edge.Line} (x{edge.Hits})";
                var witness = new List<string> { Name(cut.from) };
                var previous = new Dictionary<string, string> { [cut.to] = cut.from };
                var queue = new Queue<string>();
                queue.Enqueue(cut.to);
                while (!previous.ContainsKey(cut.from) && queue.TryDequeue(out var current))
                {
                    token.ThrowIfCancellationRequested();
                    foreach (var next in graph[current])
                        if (members.Contains(next) && previous.TryAdd(next, current)) queue.Enqueue(next);
                }
                for (var id = previous[cut.from]; id != cut.from; id = previous[id]) witness.Add(Name(id));
                witness.Add(Name(cut.from));
                witness.Reverse();
                cycles.Add(new(project, members.Select(Name).Order(StringComparer.Ordinal).ToArray(), witness.ToArray(), evidence)
                    { File = paths[edge.File], Line = edge.Line });
            }
        }
    }

    private IEnumerable<HashSet<string>> Components(Dictionary<string, string[]> graph)
    {
        var number = new Dictionary<string, int>();
        var low = new Dictionary<string, int>();
        var active = new Stack<string>();
        var open = new HashSet<string>();
        var frames = new Stack<(string Node, int Next)>();
        foreach (var start in graph.Keys.Order(StringComparer.Ordinal))
        {
            if (number.ContainsKey(start)) continue;
            Enter(start);
            while (frames.TryPop(out var frame))
            {
                token.ThrowIfCancellationRequested();
                var (node, index) = frame;
                if (graph.TryGetValue(node, out var neighbors) && index < neighbors.Length)
                {
                    frames.Push((node, index + 1));
                    var next = neighbors[index];
                    if (!number.TryGetValue(next, out var seen)) Enter(next);
                    else if (open.Contains(next)) low[node] = Math.Min(low[node], seen);
                    continue;
                }
                if (frames.TryPeek(out var parent)) low[parent.Node] = Math.Min(low[parent.Node], low[node]);
                if (low[node] != number[node]) continue;
                var member = active.Pop();
                open.Remove(member);
                if (member == node) continue;
                var component = new HashSet<string> { member };
                do
                {
                    member = active.Pop();
                    open.Remove(member);
                    component.Add(member);
                } while (member != node);
                yield return component;
            }
        }

        void Enter(string node)
        {
            low[node] = number[node] = number.Count;
            active.Push(node);
            open.Add(node);
            frames.Push((node, 0));
        }
    }

    internal static ArchitectureCycle[] Recompute(Func<string, SqliteCommand> command, bool overlay, CancellationToken token)
    {
        var nodes = new Dictionary<string, HarnessNode>();
        ReadNodes("main");
        if (overlay) ReadNodes("delta");
        var summary = new ArchitectureCycles(token);
        var paths = new Dictionary<int, string>();
        using (var query = command("SELECT file_id,path FROM all_files"))
        using (var rows = query.ExecuteReader())
            while (rows.Read()) paths[rows.GetInt32(0)] = rows.GetString(1);
        using (var query = command("SELECT sid,node_id FROM symbols JOIN exact_catalog USING(sid) WHERE is_test=0"))
        using (var rows = query.ExecuteReader())
            while (rows.Read()) summary.AddSymbol(rows.GetInt32(0), rows.GetString(1), nodes);
        using (var query = command("SELECT src_sid,dst_sid,kind_id,site_file_id,first_line,hit_count FROM edges"))
        using (var rows = query.ExecuteReader())
            while (rows.Read()) summary.AddEdge(rows.GetInt32(0), rows.GetInt32(1), rows.GetInt32(2),
                rows.GetInt32(3), rows.GetInt32(4), rows.GetInt32(5));
        return summary.Summary(paths);

        void ReadNodes(string schema)
        {
            using var query = command($"SELECT value FROM {schema}.meta WHERE key IN ('markdown_inputs','evidence') ORDER BY key DESC LIMIT 1");
            if (query.ExecuteScalar() is not byte[] data) throw InvalidSnapshot("Missing symbol data.");
            foreach (var node in SavedEvidence.Decode(data, token).Graph.Nodes) nodes[node.Id] = node;
        }
    }

    internal static byte[] Encode(ArchitectureCycle[] cycles, long epoch)
    {
        var json = IndexJson.Bytes(cycles);
        var data = new byte[sizeof(long) + json.Length];
        BinaryPrimitives.WriteInt64LittleEndian(data, epoch);
        json.CopyTo(data, sizeof(long));
        return data;
    }

    internal static bool Current(byte[] data, long epoch)
        => data.Length > sizeof(long) && BinaryPrimitives.ReadInt64LittleEndian(data) == epoch;
}

public sealed partial class IndexReader
{
    internal ArchitectureCycle[] ReadCycles(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!HasOverlay && OptionalMeta(ArchitectureCycles.Key) is byte[] bytes && ArchitectureCycles.Current(bytes, Generation))
        {
            try
            {
                var cycles = JsonSerializer.Deserialize(bytes.AsSpan(sizeof(long)), IndexJson.Default.ArchitectureCycleArray);
                if (cycles != null && cycles.All(c => c is { Members.Length: >= 2, Witness.Length: >= 3, Evidence.Length: > 0 }
                    && c.Witness[0] == c.Witness[^1] && !c.Members.Contains(null) && !c.Witness.Contains(null))) return cycles;
            }
            catch (JsonException) { }
        }
        return ArchitectureCycles.Recompute(sql => Command(sql), HasOverlay, token);
    }
}
