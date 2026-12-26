namespace SharpDeps.Index;

using System.Collections;

internal sealed class CsrGraphCache
{
    internal readonly record struct Edge(int Source, int Target, int Kind, int Hits = 1, int Certainty = 1)
    {
        internal (int, int, int) Key => (Source,Target,Kind);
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
    private const byte FollowOutgoing = 1, ContainsMembers = 2, SelfImplements = 4;
    private const byte OutgoingChange = 8, IncomingChange = 16;
    private readonly byte[] impactDirections;
    private bool hasMasks;
    private byte[]? layers;
    private byte[]? changes;
    private const int MaximumEdges = MaximumCollectionItems * 2;
    private readonly Dictionary<int,List<Edge>> outgoingChanges = [], incomingChanges = [];
    private readonly record struct ImpactStep(int Sid, bool ViaImplementation, bool First);
    private ImpactStep[]? spareQueue;
    private byte[]? spareSeen;
    private long BaseEpoch { get; init; }

    internal bool IsTest(int sid) => sid >= 0 && sid < tests.Length && tests[sid];
    internal int InDegree(int sid) => incomingChanges.ContainsKey(sid) ? Adjacent(sid,"incoming").Count()
        : Offset(sid+1,true) - Offset(sid,true);

    private CsrGraphCache(CsrGraphCache previous, BitArray flags)
    {
        data = previous.data;
        incoming = previous.incoming;
        forward = previous.forward;
        reverse = previous.reverse;
        impactDirections = previous.impactDirections;
        largeCounts = previous.largeCounts;
        BaseEpoch = previous.BaseEpoch;
        tests = flags;
        hasMasks = previous.hasMasks;
    }

    internal static CsrGraphCache Load(IndexReader reader, CancellationToken token, CsrGraphCache? previous = null)
    {
        token.ThrowIfCancellationRequested();

        CsrGraphCache graph;
        using (var query = reader.Command($"""
            SELECT CAST(b.value AS INTEGER),
                CASE WHEN CAST(b.value AS INTEGER)<>$previous THEN g.value END,
                CASE WHEN CAST(b.value AS INTEGER)<>$previous THEN
                    (SELECT value FROM main.meta WHERE key='csr_index_v2' AND typeof(value)='blob'
                        AND length(value) BETWEEN 24 AND {MaximumSid * 10 + MaximumEdges * 4 + 64}) END,
                (SELECT value FROM meta WHERE key='csr_tests' AND length(value)<={MaximumSid / 8 + 1})
            FROM meta b,meta g WHERE b.key='csr_base' AND g.key='csr_rows' AND typeof(g.value)='blob'
                AND length(g.value) BETWEEN {sizeof(int)} AND {MaximumEdges * 12 + sizeof(int)}
            """, ("$previous",previous?.BaseEpoch ?? 0)))
        using (var row = query.ExecuteReader())
        {
            if (!row.Read())
            {
                using var count = reader.Command("SELECT count(*) FROM edges");
                var length = (long)count.ExecuteScalar()!;
                if (length > MaximumEdges) throw Invalid();
                return new(PackOrdered((int)length, ReadEdges("edges")), token, ReadFlags(reader,token));
            }
            var epoch = row.GetInt64(0);
            if (epoch < 1 || epoch > reader.Generation) throw Invalid();
            var flags = row[3] is byte[] bits ? new BitArray(bits) : ReadFlags(reader,token);
            if (previous?.BaseEpoch == epoch)
            {
                graph = new(previous,flags);
                PhaseMetrics.Count("query.csr-reused",1);
            }
            else
            {
                var data = (byte[])row[1];
                graph = row[2] is byte[] saved && TryLoad(data, saved, flags, epoch, token) is { } indexed
                    ? indexed : new(data,token,flags) { BaseEpoch = epoch };
            }
            graph.hasMasks &= epoch == reader.Generation && !reader.HasOverlay;
        }
        var countChanges = 0;
        var maximum = 0;
        foreach (var e in ReadEdges("csr_overrides"))
        {
            if (++countChanges > MaximumEdges || !Valid(e) || e.Hits < 0) throw Invalid();
            maximum = Math.Max(maximum,Math.Max(e.Source,e.Target));
            Add(graph.outgoingChanges,e.Source,e);
            Add(graph.incomingChanges,e.Target,e);
        }
        if (maximum != 0)
        {
            graph.hasMasks = false;
            graph.changes = new byte[maximum + 1];
            foreach (var id in graph.outgoingChanges.Keys) graph.changes[id] |= OutgoingChange;
            foreach (var id in graph.incomingChanges.Keys) graph.changes[id] |= IncomingChange;
        }
        if (graph.hasMasks)
        {
            var length = sizeof(long) + graph.impactDirections.Length * 8;
            using var saved = reader.Command("""
                SELECT value FROM main.meta WHERE key='impact_layers_v1' AND typeof(value)='blob' AND length(value)=$length
                """, ("$length",length));
            if (saved.ExecuteScalar() is byte[] layers && MemoryMarshal.Read<long>(layers) == graph.BaseEpoch)
                graph.layers = layers;
        }
        return graph;

        static void Add(Dictionary<int,List<Edge>> changes,int key,Edge edge)
        {
            if (!changes.TryGetValue(key,out var list)) changes.Add(key,list = []);
            list.Add(edge);
        }

        IEnumerable<Edge> ReadEdges(string table)
        {
            using var command = reader.Command($"SELECT src_sid,dst_sid,kind_id,hit_count,certainty FROM {table} ORDER BY 1,2,3");
            using var rows = command.ExecuteReader();
            while (rows.Read())
            {
                token.ThrowIfCancellationRequested();
                yield return new(rows.GetInt32(0),rows.GetInt32(1),rows.GetInt32(2),rows.GetInt32(3),rows.GetInt32(4));
            }
        }
    }

    private static BitArray ReadFlags(IndexReader reader,CancellationToken token)
    {
        using var query = reader.Command($"""
            SELECT coalesce(max(sid),0),(SELECT value FROM meta WHERE key='csr_tests' AND length(value)<={MaximumSid / 8 + 1})
            FROM symbols WHERE is_test=1
            """);
        using var row = query.ExecuteReader();
        if (!row.Read() || row.GetInt64(0) is < 0 or > MaximumSid) throw Invalid();
        var maximum = row.GetInt32(0);
        if (row[1] is byte[] flags && flags.Length > maximum / 8) return new(flags);
        var tests = new BitArray(maximum+1);
        using var command = reader.Command("SELECT sid FROM symbols WHERE is_test=1");
        using var rows = command.ExecuteReader();
        while (rows.Read())
        {
            token.ThrowIfCancellationRequested();
            var sid = rows.GetInt32(0);
            if (sid < 1 || sid > maximum) throw Invalid();
            tests[sid] = true;
        }
        return tests;
    }

    private static IndexStoreException Invalid() => InvalidSnapshot("Invalid graph reference.");

    internal static byte[] PackOrdered(int length, IEnumerable<Edge> input)
    {
        if (length > MaximumEdges) throw Invalid();
        var data = new byte[sizeof(int) + sizeof(ulong) * length];
        MemoryMarshal.Write(data, in length);
        var edges = MemoryMarshal.Cast<byte,ulong>(data.AsSpan(sizeof(int)));
        List<int>? large = null;
        var index = 0;
        foreach (var edge in input) edges[index++] = Encode(edge, ref large);
        if (large != null)
        {
            var offset = data.Length;
            Array.Resize(ref data, offset + large.Count * sizeof(int));
            CollectionsMarshal.AsSpan(large).CopyTo(MemoryMarshal.Cast<byte,int>(data.AsSpan(offset)));
        }
        return data;
    }

    private static bool Valid(Edge edge) => edge.Kind is >= 1 and <= KindMask && edge.Kind < GraphProjection.Kinds.Length
        && edge.Source is >= 1 and <= MaximumSid && edge.Target is >= 1 and <= MaximumSid && edge.Certainty is 1 or 2;

    private static ulong Encode(Edge edge, ref List<int>? large)
    {
        if (!Valid(edge) || edge.Hits < 1) throw Invalid();
        var hits = edge.Hits;
        if (hits >= HitsLimit)
        {
            (large ??= []).Add(hits);
            hits = 0;
        }
        return (uint)edge.Source | ((ulong)edge.Target << IdBits) | ((ulong)edge.Kind << KindShift)
            | ((ulong)(edge.Certainty - 1) << CertaintyShift) | ((ulong)hits << HitsShift);
    }

    internal CsrGraphCache(byte[] data, CancellationToken token, BitArray? flags = null, int capacity = 0)
    {
        this.data = data;
        if (data.Length < sizeof(int) || data.Length % sizeof(int) != 0) throw Invalid();
        var length = MemoryMarshal.Read<int>(data);
        if (length is < 0 or > MaximumEdges || data.Length < sizeof(int) + sizeof(ulong) * length) throw Invalid();
        incoming = new int[length];
        var edges = Edges;
        var extra = MemoryMarshal.Cast<byte,int>(data.AsSpan(sizeof(int) + sizeof(ulong) * length));
        foreach (var edge in edges)
            capacity = Math.Max(capacity, Math.Max(Source(edge), Target(edge)));
        if (capacity > MaximumSid) throw Invalid();
        tests = flags ?? new BitArray(capacity + 1);
        impactDirections = new byte[capacity + 1];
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
            var kind = Kind(edge);
            if (source < previous || source > capacity || target < 1 || target > capacity ||
                kind < 1 || kind >= kindCount) throw Invalid();
            if ((edge >> HitsShift) == 0)
            {
                if (extra.IsEmpty || extra[0] < HitsLimit) throw Invalid();
                (largeCounts ??= []).Add(i, extra[0]);
                extra = extra[1..];
            }
            if (kind is 1 or 3 or 11 || source == target) impactDirections[source] |= FollowOutgoing;
            if (kind == 20) impactDirections[source] |= ContainsMembers;
            if (source == target && kind == 1) impactDirections[source] |= SelfImplements;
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

    internal static byte[] BuildIndex(byte[] rows, byte[] flags, ImpactTargets targets, long epoch, CancellationToken token,
        out byte[] layers)
    {
        var graph = new CsrGraphCache(rows, token, new BitArray(flags), targets.BySid.Length - 1);
        var mask = graph.impactDirections;
        for (var sid = 1; sid < targets.BySid.Length; sid++)
            if (targets.BySid[sid] is > 0 and var id)
                mask[sid] |= (byte)(32 << targets.Labels[id - 1].Group);
        var edges = graph.Edges;
        var next = new byte[mask.Length];
        layers = new byte[sizeof(long) + mask.Length * 8];
        MemoryMarshal.Write(layers, in epoch);
        for (var depth = 0; depth <= 8; depth++)
        {
            token.ThrowIfCancellationRequested();
            foreach (var edge in edges)
                if (Kind(edge) == 20) mask[Source(edge)] |= (byte)(mask[Target(edge)] & 224);
            if (depth == 8) break;
            mask.CopyTo(layers, sizeof(long) + depth * mask.Length);
            mask.CopyTo(next, 0);
            foreach (var edge in edges)
            {
                var kind = Kind(edge);
                if (kind is 18 or 21 or 22) continue;
                var src = Source(edge);
                var dst = Target(edge);
                next[dst] |= (byte)(mask[src] & 224);
                if (kind is 1 or 3 or 11) next[src] |= (byte)(mask[dst] & 224);
            }
            if (mask.AsSpan().SequenceEqual(next))
            {
                for (var i = depth + 1; i < 8; i++) mask.CopyTo(layers, sizeof(long) + i * mask.Length);
                break;
            }
            (mask,next) = (next,mask);
        }
        using var stream = new MemoryStream(24 + (graph.forward.Length * 2 + edges.Length) * 4 + mask.Length + flags.Length);
        using var writer = new BinaryWriter(stream);
        writer.Write("CSI2"u8);
        writer.Write(epoch);
        writer.Write(mask.Length - 1);
        writer.Write(edges.Length);
        writer.Write(flags.Length);
        writer.Write(MemoryMarshal.AsBytes(graph.forward.AsSpan()));
        writer.Write(MemoryMarshal.AsBytes(graph.reverse.AsSpan()));
        writer.Write(MemoryMarshal.AsBytes(graph.incoming.AsSpan()));
        writer.Write(mask);
        writer.Write(flags);
        return stream.ToArray();
    }

    private CsrGraphCache(byte[] rows, BitArray flags, int[] outgoing, int[] inbound, int[] indices, byte[] directions)
    {
        data = rows;
        tests = flags;
        forward = outgoing;
        reverse = inbound;
        incoming = indices;
        impactDirections = directions;
        hasMasks = true;
    }

    internal static CsrGraphCache? TryLoad(byte[] rows, byte[] index, BitArray flags, long epoch, CancellationToken token)
    {
        if (index.Length < 24 || rows.Length < 4 || !index.AsSpan(0,4).SequenceEqual("CSI2"u8) ||
            MemoryMarshal.Read<long>(index.AsSpan(4)) != epoch) return null;
        var header = MemoryMarshal.Cast<byte,int>(index.AsSpan(12,12));
        var maximum = header[0];
        var count = header[1];
        var bytes = header[2];
        if (maximum is < 0 or > MaximumSid || count is < 0 or > MaximumEdges || bytes is < 0 or > MaximumSid / 8 + 1 ||
            count != MemoryMarshal.Read<int>(rows) || rows.Length != 4 + 8 * count ||
            index.Length != 24 + (maximum + 2) * 8 + count * 4 + maximum + 1 + bytes) return null;
        var arrays = MemoryMarshal.Cast<byte,int>(index.AsSpan(24));
        var forward = arrays[..(maximum + 2)];
        var reverse = arrays.Slice(maximum + 2, maximum + 2);
        var incoming = arrays.Slice((maximum + 2) * 2, count);
        if (forward[0] != 0 || reverse[0] != 0 || forward[^1] != count || reverse[^1] != count) return null;
        for (var i = 1; i < forward.Length; i++)
            if (forward[i] < forward[i - 1] || reverse[i] < reverse[i - 1]) return null;
        var edges = MemoryMarshal.Cast<byte,ulong>(rows.AsSpan(4));
        for (var i = 0; i < count; i++)
        {
            if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
            var edge = edges[i];
            var source = Source(edge);
            var offset = incoming[i];
            if ((uint)offset >= (uint)count || (edge >> HitsShift) == 0 ||
                source < 1 || source > maximum || i < forward[source] || i >= forward[source + 1] ||
                Kind(edge) < 1 || Kind(edge) >= GraphProjection.Kinds.Length) return null;
            var target = Target(edges[offset]);
            if (target < 1 || target > maximum || i < reverse[target] || i >= reverse[target + 1] ||
                i > reverse[target] && incoming[i - 1] >= offset) return null;
        }
        var mask = index.AsSpan(index.Length - maximum - 1 - bytes, maximum + 1);
        return new(rows, flags, forward.ToArray(), reverse.ToArray(), incoming.ToArray(), mask.ToArray()) { BaseEpoch = epoch };
    }

    private static int Source(ulong edge) => (int)edge & IdMask;
    private static int Target(ulong edge) => (int)(edge >> IdBits) & IdMask;
    private static int Kind(ulong edge) => (int)(edge >> KindShift) & KindMask;

    private Edge Get(int index)
    {
        var edge = Edges[index];
        var hits = (int)(edge >> HitsShift);
        return new(Source(edge), Target(edge), Kind(edge),
            hits == 0 ? largeCounts![index] : hits, 1 + ((int)(edge >> CertaintyShift) & 1));
    }

    private int Offset(int sid, bool inbound)
        => sid < forward.Length ? (inbound ? reverse : forward)[sid] : incoming.Length;

    private bool Changed(int id, byte side) => changes != null && id < changes.Length && (changes[id] & side) != 0;

    private struct Cursor(CsrGraphCache graph, int sid, bool inbound)
    {
        private int i = graph.Offset(sid,inbound), j;
        private readonly int end = graph.Offset(sid+1,inbound);
        private readonly List<Edge>? delta = graph.Changed(sid, inbound ? IncomingChange : OutgoingChange)
            ? (inbound ? graph.incomingChanges : graph.outgoingChanges)[sid] : null;

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        internal bool Next(ReadOnlySpan<ulong> rows, out int other, out int kind, out bool resolved)
        {
            if (delta != null && j < delta.Count)
            {
                var found = Next(out var edge);
                other = inbound ? edge.Source : edge.Target;
                kind = edge.Kind;
                resolved = edge.Certainty == 1;
                return found;
            }
            if (i >= end)
            {
                other = kind = 0;
                resolved = false;
                return false;
            }
            var packed = rows[inbound ? graph.incoming[i] : i];
            i++;
            other = inbound ? Source(packed) : Target(packed);
            kind = Kind(packed);
            resolved = ((packed >> CertaintyShift) & 1) == 0;
            return true;
        }

        internal bool Next(out Edge edge)
        {
            while (true)
            {
                edge = i < end ? graph.Get(inbound ? graph.incoming[i] : i) : default;
                if (delta == null || j == delta.Count) return i++ < end;
                var order = i == end ? -1 : delta[j].Key.CompareTo(edge.Key);
                if (order <= 0) edge = delta[j++];
                if (order >= 0) i++;
                if (edge.Hits != 0) return true;
            }
        }
    }

    internal IEnumerable<Edge> Adjacent(int sid, string direction = "both")
    {
        if (sid is < 1 or > MaximumSid) yield break;
        for (var side = direction == "incoming" ? 1 : 0; side <= (direction == "outgoing" ? 0 : 1); side++)
        {
            var cursor = new Cursor(this,sid,side == 1);
            while (cursor.Next(out var edge))
                if (side == 0 || edge.Source != sid || direction == "incoming") yield return edge;
        }
    }

    internal void Impact(IEnumerable<int> roots, Action<int> reached, CancellationToken token)
        => Impact(roots, (sid,_,_) => reached(sid), token);

    internal void Impact(IEnumerable<int> roots, Action<int,int,bool> reached, CancellationToken token,
        Func<byte>? neededMask = null)
    {
        const byte resolvedMembers = 1, direct = 2, members = 4, certain = 8;
        var seen = Interlocked.Exchange(ref spareSeen, null) ?? new byte[forward.Length];
        var queue = Interlocked.Exchange(ref spareQueue, null) ?? new ImpactStep[256];
        var count = 0;
        var nextDepth = 0;
        var needed = neededMask?.Invoke() ?? 224;
        var prune = hasMasks && neededMask != null;
        try
        {
            var rows = Edges;
            foreach (var root in roots) Visit(root, true, false, true);
            var start = 0;
            for (var depth = 0; depth <= 8 && start < count && needed != 0; depth++)
            {
                var end = count;
                for (var i = start; i < end; i++)
                {
                    token.ThrowIfCancellationRequested();
                    var step = queue[i];
                    if (step.First) reached(step.Sid, depth, (seen[step.Sid] & certain) != 0);
                }
                token.ThrowIfCancellationRequested();
                needed = neededMask?.Invoke() ?? 224;
                if (depth == 8 || needed == 0) break;
                nextDepth = depth + 1;
                for (; start < end; start++)
                {
                    token.ThrowIfCancellationRequested();
                    var (id, viaImplementation, first) = queue[start];
                    if (Skip(id, depth)) continue;
                    var resolved = (seen[id] & certain) != 0;
                    for (var side = HasOutgoing(id, first ? FollowOutgoing : SelfImplements) ? 0 : 1; side <= 1; side++)
                    {
                        var cursor = new Cursor(this,id,side == 1);
                        while (cursor.Next(rows, out var other, out var kind, out var edgeResolved))
                        {
                            if (!first && kind is not (1 or 3 or 20)) continue;
                            if (side == 0 && other != id)
                            {
                                if (kind is 1 or 3 or 11) Visit(other, false, kind != 11, resolved && edgeResolved);
                                continue;
                            }
                            if (side == 1 && other == id || kind is 18 or 21 or 22 ||
                                viaImplementation && kind is 1 or 3) continue;
                            Visit(other, kind is 1 or 2 or 14 or 15 or >= 23,
                                kind is >= 6 and <= 10 || viaImplementation && kind == 20, resolved && edgeResolved);
                        }
                    }
                }
            }
        }
        finally
        {
            for (var k = 0; k < count; k++) seen[queue[k].Sid] = 0;
            Volatile.Write(ref spareSeen, seen);
            Volatile.Write(ref spareQueue, queue);
        }

        bool Skip(int id, int depth)
        {
            if (!prune || id >= impactDirections.Length) return false;
            var mask = layers != null && depth > 0
                ? layers[sizeof(long) + (8 - depth) * impactDirections.Length + id]
                : impactDirections[id];
            return (mask & needed) == 0;
        }

        bool HasOutgoing(int id, byte direction)
            => id < impactDirections.Length && (impactDirections[id] & direction) != 0 ||
                Changed(id,OutgoingChange);

        void Visit(int id, bool includeMembers, bool viaImplementation, bool resolved)
        {
            if (id is < 1 or > MaximumSid) throw Invalid();
            if (Skip(id, nextDepth)) return;
            if (id >= seen.Length) Array.Resize(ref seen, Math.Max(id + 1, seen.Length * 2));
            var state = seen[id];
            if (state == 0 || !viaImplementation && (state & direct) == 0)
            {
                if (count == queue.Length) Array.Resize(ref queue, count * 2);
                queue[count++] = new(id,viaImplementation,state == 0);
            }
            if (!viaImplementation) seen[id] |= direct;
            if (state == 0) seen[id] |= (byte)(nextDepth << 4);
            if (resolved && seen[id] >> 4 == nextDepth) seen[id] |= certain;
            if (!includeMembers || (state & (resolved ? resolvedMembers : members)) != 0) return;
            seen[id] |= members;
            if (resolved) seen[id] |= resolvedMembers;
            if (!HasOutgoing(id, ContainsMembers)) return;
            var rows = Edges;
            var cursor = new Cursor(this,id,false);
            while (cursor.Next(rows, out var other, out var kind, out var edgeResolved))
                if (kind == 20) Visit(other,false,false,resolved && edgeResolved);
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
