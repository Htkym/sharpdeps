namespace SharpDeps.Index;

using System.Collections;
using System.Runtime.InteropServices;
using Microsoft.Data.Sqlite;
using SQLitePCL;

internal sealed class CsrGraphCache
{
    internal readonly record struct Edge(int Source, int Target, int Kind, int Hits = 1, int Certainty = 1)
    {
        internal int Other(int sid) => Source == sid ? Target : Source;
        internal string Name => GraphProjection.Kinds[Kind];
    }

    private const int IdBits = 23;
    private const int IdMask = (1 << IdBits) - 1;
    internal const int MaximumSid = 8_000_000;
    private const int KindShift = IdBits * 2;
    private const int KindMask = 31;
    private const int CertaintyShift = KindShift + 5;
    private const int HitsShift = CertaintyShift + 1;
    private const int HitsLimit = 1 << (64 - HitsShift);
    private readonly byte[] data;
    private ReadOnlySpan<ulong> Edges => MemoryMarshal.Cast<byte,ulong>(data.AsSpan(sizeof(int), incoming.Length * sizeof(ulong)));
    private readonly Dictionary<int,int>? largeCounts;
    private readonly BitArray tests;
    private readonly int[] forward, reverse, incoming;
    internal bool IsTest(int sid) => sid >= 0 && sid < tests.Length && tests[sid];
    internal int InDegree(int sid) => reverse[sid + 1] - reverse[sid];

    internal static CsrGraphCache Load(IndexReader reader, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var db = reader.Handle;
        var capacity = 0;
        BitArray? flags = null;
        var data = ReadCache() ?? ReadRows();
        var graph = new CsrGraphCache(data, token, capacity, flags);
        if (flags != null) return graph;
        using var tests = Prepare("SELECT sid FROM symbols WHERE is_test=1"u8);
        int rc;
        while ((rc = raw.sqlite3_step(tests)) == raw.SQLITE_ROW)
        {
            token.ThrowIfCancellationRequested();
            var sid = raw.sqlite3_column_int64(tests, 0);
            if (sid > 0 && sid < graph.tests.Length) graph.tests[(int)sid] = true;
        }
        token.ThrowIfCancellationRequested();
        SqliteException.ThrowExceptionForRC(rc, db);
        return graph;

        sqlite3_stmt Prepare(ReadOnlySpan<byte> sql)
        {
            SqliteException.ThrowExceptionForRC(raw.sqlite3_prepare_v2(db, sql, out var statement, out _), db);
            return statement;
        }

        byte[]? ReadCache()
        {
            using var stmt = Prepare(CacheSql);
            var result = raw.sqlite3_step(stmt);
            token.ThrowIfCancellationRequested();
            SqliteException.ThrowExceptionForRC(result, db);
            if (result != raw.SQLITE_ROW || raw.sqlite3_column_type(stmt, 0) != raw.SQLITE_BLOB ||
                raw.sqlite3_column_type(stmt, 1) != raw.SQLITE_BLOB) return null;
            if (raw.sqlite3_column_int64(stmt, 2) is > 0 and <= MaximumSid and var last)
                capacity = (int)last;
            if (raw.sqlite3_column_type(stmt, 3) == raw.SQLITE_BLOB)
                flags = new(raw.sqlite3_column_blob(stmt, 3).ToArray());
            return MergeChildren(raw.sqlite3_column_blob(stmt, 0), raw.sqlite3_column_blob(stmt, 1));
        }

        byte[] ReadRows()
        {
            using var count = reader.Command("SELECT COUNT(*) FROM edges");
            var length = (long)count.ExecuteScalar()!;
            if (length > MaximumEdges) throw Invalid();
            return PackOrdered((int)length, ReadEdges());
        }

        IEnumerable<Edge> ReadEdges()
        {
            using var command = reader.Command("SELECT src_sid,dst_sid,kind_id,hit_count,certainty FROM edges ORDER BY src_sid,dst_sid,kind_id");
            using var rows = command.ExecuteReader();
            while (rows.Read())
            {
                token.ThrowIfCancellationRequested();
                yield return new(rows.GetInt32(0),rows.GetInt32(1),rows.GetInt32(2),rows.GetInt32(3),rows.GetInt32(4));
            }
        }
    }

    private static readonly byte[] CacheSql = System.Text.Encoding.UTF8.GetBytes($"""
        SELECT graph.value, children.value, (SELECT max(sid) FROM symbols),
            (SELECT value FROM meta WHERE key='csr_tests' AND length(value)
                BETWEEN (SELECT coalesce(max(sid),0)/8 + 1 FROM symbols WHERE is_test=1) AND {MaximumSid / 8 + 1})
        FROM meta graph, meta children
        WHERE graph.key='csr_rows' AND children.key='csr_children'
            AND length(graph.value) + length(children.value) <= {MaximumEdges * 12 + 2 * sizeof(int)}
        """);

    private const int MaximumEdges = IndexSnapshotValidator.MaximumCollectionItems * 2;
    internal static readonly string ChildrenQuery =
        $"SELECT value FROM meta WHERE key='csr_children' AND length(value)<={sizeof(int) + MaximumEdges * sizeof(ulong)}";

    private static IndexStoreException Invalid() => new("INDEX_INVALID_SNAPSHOT", "Invalid graph reference.");

    internal static byte[] PackOrdered(int length, IEnumerable<Edge> input)
    {
        if (length > MaximumEdges) throw Invalid();
        var data = new byte[sizeof(int) + sizeof(ulong) * length];
        MemoryMarshal.Write(data, in length);
        var edges = MemoryMarshal.Cast<byte,ulong>(data.AsSpan(sizeof(int)));
        List<int>? large = null;
        var index = 0;
        foreach (var edge in input)
        {
            edges[index++] = Encode(edge, ref large);
        }
        if (large != null)
        {
            var offset = data.Length;
            Array.Resize(ref data, offset + large.Count * sizeof(int));
            CollectionsMarshal.AsSpan(large).CopyTo(MemoryMarshal.Cast<byte,int>(data.AsSpan(offset)));
        }
        return data;
    }

    private static ulong Encode(Edge edge, ref List<int>? large)
    {
        if (edge.Kind < 1 || edge.Kind > KindMask || edge.Kind >= GraphProjection.Kinds.Length ||
            edge.Source is < 1 or > MaximumSid || edge.Target is < 1 or > MaximumSid ||
            edge.Hits < 1 || edge.Certainty is not (1 or 2))
            throw Invalid();
        var hits = edge.Hits;
        if (hits >= HitsLimit)
        {
            (large ??= []).Add(hits);
            hits = 0;
        }
        return (uint)edge.Source | ((ulong)edge.Target << IdBits) | ((ulong)edge.Kind << KindShift)
            | ((ulong)(edge.Certainty - 1) << CertaintyShift) | ((ulong)hits << HitsShift);
    }

    internal static byte[] RemoveSections(byte[] data, HashSet<int> sections)
    {
        if (data.Length < sizeof(int)) throw Invalid();
        var count = MemoryMarshal.Read<int>(data);
        if (count is < 0 or > MaximumEdges || data.Length < sizeof(int) + count * sizeof(ulong)) throw Invalid();
        var rows = MemoryMarshal.Cast<byte, ulong>(data.AsSpan(sizeof(int), count * sizeof(ulong)));
        var kept = 0;
        foreach (var row in rows)
        {
            if (((int)(row >> KindShift) & KindMask) == 20 && row >> HitsShift == 1 && sections.Remove(Target(row)))
                continue;
            rows[kept++] = row;
        }
        if (kept == count) return data;
        data.AsSpan(sizeof(int) + count * sizeof(ulong)).CopyTo(data.AsSpan(sizeof(int) + kept * sizeof(ulong)));
        Array.Resize(ref data, data.Length - (count - kept) * sizeof(ulong));
        MemoryMarshal.Write(data, in kept);
        return data;
    }

    internal static byte[] MergeChildren(ReadOnlySpan<byte> data, ReadOnlySpan<byte> children)
    {
        if (children.Length < sizeof(int)) throw Invalid();
        var length = MemoryMarshal.Read<int>(children);
        if (length is < 0 or > MaximumEdges || children.Length != sizeof(int) + length * sizeof(ulong)) throw Invalid();
        return length == 0 ? data.ToArray() : Merge(data, MemoryMarshal.Cast<byte, ulong>(children[sizeof(int)..]));
    }

    private static byte[] Merge(ReadOnlySpan<byte> data, ReadOnlySpan<ulong> children)
    {
        if (data.Length < sizeof(int)) throw Invalid();
        var count = MemoryMarshal.Read<int>(data);
        if (count < 0 || count > MaximumEdges - children.Length ||
            data.Length < sizeof(int) + count * sizeof(ulong)) throw Invalid();
        var rows = MemoryMarshal.Cast<byte, ulong>(data.Slice(sizeof(int), count * sizeof(ulong)));
        var result = new byte[data.Length + children.Length * sizeof(ulong)];
        var total = count + children.Length;
        MemoryMarshal.Write(result, in total);
        var output = MemoryMarshal.Cast<byte, ulong>(result.AsSpan(sizeof(int), total * sizeof(ulong)));
        var start = 0;
        for (var i = 0; i < children.Length; i++)
        {
            var child = children[i];
            var lo = start;
            var hi = count;
            while (lo < hi)
            {
                var mid = (lo + hi) / 2;
                if (Source(rows[mid]) <= Source(child)) lo = mid + 1;
                else hi = mid;
            }
            rows[start..lo].CopyTo(output[(start + i)..]);
            output[lo + i] = child;
            start = lo;
        }
        var tail = sizeof(int) + start * sizeof(ulong);
        data[tail..].CopyTo(result.AsSpan(tail + children.Length * sizeof(ulong)));
        return result;
    }

    internal CsrGraphCache(byte[] data, CancellationToken token, int capacity = 0, BitArray? flags = null)
    {
        this.data = data;
        if (data.Length < sizeof(int) || data.Length % sizeof(int) != 0) throw Invalid();
        var length = MemoryMarshal.Read<int>(data);
        if (length is < 0 or > MaximumEdges || data.Length < sizeof(int) + sizeof(ulong) * length) throw Invalid();
        incoming = new int[length];
        var edges = Edges;
        var extra = MemoryMarshal.Cast<byte,int>(data.AsSpan(sizeof(int) + sizeof(ulong) * length));
        if (capacity == 0 || capacity > Math.Max(1024, length * 4))
        {
            capacity = 0;
            foreach (var edge in edges)
                capacity = Math.Max(capacity, Math.Max(Source(edge), Target(edge)));
            if (capacity > MaximumSid) throw Invalid();
        }
        tests = flags ?? new BitArray(capacity + 1);
        forward = new int[capacity + 2];
        reverse = new int[capacity + 2];
        var previous = 1;
        var kindCount = GraphProjection.Kinds.Length;
        for (var i = 0; i < length; i++)
        {
            if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
            var edge = edges[i];
            var source = Source(edge);
            var target = Target(edge);
            var kind = (int)(edge >> KindShift) & KindMask;
            if (source < previous || source > capacity || target < 1 || target > capacity ||
                kind < 1 || kind >= kindCount) throw Invalid();
            if ((edge >> HitsShift) == 0)
            {
                if (extra.IsEmpty || extra[0] < HitsLimit) throw Invalid();
                (largeCounts ??= []).Add(i, extra[0]);
                extra = extra[1..];
            }
            previous = source;
            forward[source + 1]++;
            reverse[target]++;
        }
        if (!extra.IsEmpty) throw Invalid();
        for (var i = 1; i < forward.Length; i++)
        {
            forward[i] += forward[i - 1];
            reverse[i] += reverse[i - 1];
        }
        for (var i = length - 1; i >= 0; i--) incoming[--reverse[Target(edges[i])]] = i;
    }

    private static int Source(ulong edge) => (int)edge & IdMask;
    private static int Target(ulong edge) => (int)(edge >> IdBits) & IdMask;

    private Edge Get(int index)
    {
        var edge = Edges[index];
        var hits = (int)(edge >> HitsShift);
        return new(Source(edge), Target(edge), (int)(edge >> KindShift) & KindMask,
            hits == 0 ? largeCounts![index] : hits, 1 + ((int)(edge >> CertaintyShift) & 1));
    }

    internal IEnumerable<Edge> Adjacent(int sid, string direction = "both")
    {
        if (sid < 1 || sid >= forward.Length - 1) yield break;
        if (direction != "incoming")
            for (var i = forward[sid]; i < forward[sid+1]; i++) yield return Get(i);
        if (direction != "outgoing")
            for (var i = reverse[sid]; i < reverse[sid+1]; i++)
            {
                var edge = Get(incoming[i]);
                if (edge.Source != sid || direction == "incoming") yield return edge;
            }
    }

    internal IEnumerable<int> Impact(IEnumerable<int> roots, CancellationToken token)
    {
        var seen = new HashSet<int>();
        var queue = new List<(int Sid, bool ViaImplementation)>();
        foreach (var root in roots) Visit(root, true);
        var start = 0;
        for (var depth = 0; depth <= 8 && start < queue.Count; depth++)
        {
            var end = queue.Count;
            for (; start < end; start++)
            {
                token.ThrowIfCancellationRequested();
                var (id, viaImplementation) = queue[start];
                yield return id;
                if (depth == 8) continue;
                foreach (var edge in Adjacent(id))
                {
                    if (edge.Target != id)
                    {
                        if (edge.Kind is 1 or 3 or 11) Visit(edge.Target, false, edge.Kind != 11);
                        continue;
                    }
                    if (edge.Kind is 18 or 21 or 22 || viaImplementation && edge.Kind is 1 or 3) continue;
                    Visit(edge.Source, edge.Kind is 1 or 2 or 14 or 15 or >= 23,
                        edge.Kind is >= 6 and <= 10 || viaImplementation && edge.Kind == 20);
                }
            }
        }

        void Visit(int id, bool includeMembers, bool viaImplementation = false)
        {
            if (!seen.Add(id)) return;
            queue.Add((id,viaImplementation));
            if (includeMembers)
                foreach (var e in Adjacent(id,"outgoing"))
                    if (e.Kind == 20 && seen.Add(e.Target)) queue.Add((e.Target,false));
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
