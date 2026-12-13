namespace SharpDeps.Index;

internal sealed class CsrGraphCache
{
    internal readonly record struct Edge(int Source, int Target, int Kind, int File, int Line, int Hits, int Certainty = 1)
    {
        internal int Other(int sid) => Source == sid ? Target : Source;
        internal string Name => GraphProjection.Kinds[Kind];
    }

    private readonly Edge[] edges;
    private readonly HashSet<int> tests = [];
    internal bool IsTest(int sid) => tests.Contains(sid);
    private readonly (int[] Offsets, int[] Indices) forward, reverse;
    private static readonly object Gate = new();
    private static (string Path, long Version, long Epoch, string Snapshot, CsrGraphCache Graph) cached;

    internal static CsrGraphCache Load(IndexReader reader, CancellationToken token)
    {
        using var version = reader.Command("PRAGMA data_version");
        var dataVersion = Convert.ToInt64(version.ExecuteScalar());
        var snapshot = (string)reader.Meta("snapshot_id");
        lock (Gate)
        {
            if (cached.Path == reader.IndexPath && cached.Version == dataVersion && cached.Epoch == reader.Generation &&
                cached.Snapshot == snapshot) return cached.Graph;
            using var command = reader.Command("SELECT src_sid,dst_sid,kind_id,site_file_id,first_line,hit_count,certainty FROM edges");
            using var rows = command.ExecuteReader();
            var data = new List<Edge>();
            while (rows.Read())
            {
                token.ThrowIfCancellationRequested();
                var edge = new Edge(rows.GetInt32(0),rows.GetInt32(1),rows.GetInt32(2),rows.GetInt32(3),
                    rows.GetInt32(4),rows.GetInt32(5),rows.GetInt32(6));
                if (edge.Kind < 1 || edge.Kind >= GraphProjection.Kinds.Length || edge.Source < 1 || edge.Target < 1
                    || Math.Max(edge.Source,edge.Target) > 8_000_000 || data.Count >= IndexSnapshotValidator.MaximumCollectionItems * 2)
                    throw new IndexStoreException("INDEX_INVALID_SNAPSHOT","Invalid graph reference.");
                data.Add(edge);
            }
            var graph = new CsrGraphCache(data.ToArray());
            using var testQuery = reader.Command("SELECT sid FROM symbols WHERE is_test=1");
            using var testRows = testQuery.ExecuteReader();
            while (testRows.Read()) graph.tests.Add(testRows.GetInt32(0));
            cached = (reader.IndexPath,dataVersion,reader.Generation,snapshot,graph);
            return graph;
        }
    }

    internal CsrGraphCache(Edge[] edges)
    {
        this.edges = edges;
        var count = edges.Length == 0 ? 0 : edges.Max(e => Math.Max(e.Source,e.Target));
        forward = Build(e => e.Source);
        reverse = Build(e => e.Target);

        (int[],int[]) Build(Func<Edge,int> key)
        {
            var offsets = new int[count+2];
            foreach (var edge in edges) offsets[key(edge)+1]++;
            for (var i = 1; i < offsets.Length; i++) offsets[i] += offsets[i-1];
            var next = (int[])offsets.Clone();
            var indices = new int[edges.Length];
            for (var i = 0; i < edges.Length; i++) indices[next[key(edges[i])]++] = i;
            return (offsets,indices);
        }
    }

    internal IEnumerable<Edge> Adjacent(int sid, string direction = "both")
    {
        if (sid < 1 || sid + 1 >= forward.Offsets.Length) yield break;
        if (direction != "incoming")
            for (var i = forward.Offsets[sid]; i < forward.Offsets[sid+1]; i++) yield return edges[forward.Indices[i]];
        if (direction != "outgoing")
            for (var i = reverse.Offsets[sid]; i < reverse.Offsets[sid+1]; i++)
            {
                var edge = edges[reverse.Indices[i]];
                if (edge.Source != sid || direction == "incoming") yield return edge;
            }
    }

    internal IEnumerable<Edge[]> Shortest(int source, int target, string direction, Func<Edge,bool> accept, CancellationToken token)
    {
        if (source == target) { yield return []; yield break; }
        var left = new Dictionary<int,Edge[]> { [source] = [] };
        var right = new Dictionary<int,Edge[]> { [target] = [] };
        List<int> front = [source], back = [target];
        var opposite = direction switch { "incoming" => "outgoing", "outgoing" => "incoming", _ => "both" };
        for (var depth = 0; depth < 8 && front.Count > 0 && back.Count > 0; depth++)
        {
            var fromLeft = front.Count <= back.Count;
            var seen = fromLeft ? left : right;
            var other = fromLeft ? right : left;
            var next = new List<int>();
            var found = 0;
            foreach (var id in fromLeft ? front : back)
            {
                token.ThrowIfCancellationRequested();
                foreach (var edge in Adjacent(id,fromLeft ? direction : opposite))
                {
                    var to = edge.Other(id);
                    if (!accept(edge)) continue;
                    if (other.TryGetValue(to,out var suffix))
                    {
                        yield return fromLeft ? [..seen[id],edge,..suffix] : [..suffix,edge,..seen[id]];
                        if (++found == 3) yield break;
                    }
                    else if (!seen.ContainsKey(to))
                    {
                        seen[to] = fromLeft ? [..seen[id],edge] : [edge,..seen[id]];
                        next.Add(to);
                    }
                }
            }
            if (found > 0) yield break;
            if (fromLeft) front = next; else back = next;
        }
    }
}
