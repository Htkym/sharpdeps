namespace SharpDeps.Index;

internal sealed class ImpactTargets(int[] bySid, List<(int Group, string Label)> labels)
{
    internal readonly int[] BySid = bySid;
    internal readonly List<(int Group, string Label)> Labels = labels;
    internal readonly int[] Totals = [labels.Count(t => t.Group == 0), labels.Count(t => t.Group == 1), labels.Count(t => t.Group == 2)];

    internal sealed record Ranked(int[] BySid, int[] LabelIds, List<(int Group, string Label)> Labels, int[] Totals);

    internal static Ranked ReadRanked(IndexReader reader, CsrGraphCache graph, CancellationToken token)
    {
        var targets = Read(reader, token);
        var ranks = targets.BySid;
        var candidates = new List<(int Sid, int Degree, string Label)>(targets.Labels.Count);
        for (var sid = 1; sid < ranks.Length; sid++)
        {
            if ((sid & 4095) == 0) token.ThrowIfCancellationRequested();
            if (ranks[sid] is > 0 and var id)
                candidates.Add((sid, graph.InDegree(sid), targets.Labels[id - 1].Label));
        }
        candidates.Sort(static (a,b) => a.Degree != b.Degree
            ? b.Degree.CompareTo(a.Degree) : string.CompareOrdinal(a.Label,b.Label));
        var ids = new int[candidates.Count];
        for (var i = 0; i < candidates.Count; i++)
        {
            var sid = candidates[i].Sid;
            ids[i] = ranks[sid] - 1;
            ranks[sid] = i + 1;
        }
        return new(ranks,ids,targets.Labels,targets.Totals);
    }

    internal byte[] Encode(long epoch)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write("IMT1"u8);
        writer.Write(epoch);
        writer.Write(BySid.Length - 1);
        writer.Write(BySid.Count(id => id != 0));
        writer.Write(Labels.Count);
        for (var sid = 1; sid < BySid.Length; sid++)
            if (BySid[sid] != 0)
            {
                writer.Write(sid);
                writer.Write(BySid[sid]);
            }
        foreach (var (group,label) in Labels)
        {
            writer.Write((byte)group);
            writer.Write(label);
        }
        return stream.ToArray();
    }

    internal static byte[]? Advance(object? stored, long prior, long epoch, CancellationToken token)
    {
        if (stored is not byte[] { Length: >= 24 and <= 67108864 } bytes || Decode(bytes,prior,token) == null)
            return null;
        System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(4),epoch);
        return bytes;
    }

    private static ImpactTargets Read(IndexReader reader, CancellationToken token)
    {
        using var query = reader.Command("""
            SELECT t.value, CAST(e.value AS INTEGER) FROM main.meta t, main.meta e
            WHERE t.key='impact_targets_v1' AND e.key='state_epoch' AND typeof(t.value)='blob'
                AND length(t.value) BETWEEN 24 AND 67108864
            """);
        using var row = query.ExecuteReader();
        var saved = row.Read() ? Decode((byte[])row[0], row.GetInt64(1), token) : null;
        if (saved == null) return Collect(sql => reader.Command(sql), token);
        if (!reader.HasOverlay) return saved;
        using var removed = reader.Command("SELECT sid FROM masked_symbols UNION ALL SELECT sid FROM delta.symbols");
        using var rows = removed.ExecuteReader();
        while (rows.Read())
        {
            var sid = rows.GetInt32(0);
            if (sid > 0 && sid < saved.BySid.Length) saved.BySid[sid] = 0;
        }
        return Collect(sql => reader.Command(sql), token, saved);
    }

    private static ImpactTargets? Decode(byte[] bytes, long epoch, CancellationToken token)
    {
        using var stream = new MemoryStream(bytes);
        using var input = new BinaryReader(stream, new UTF8Encoding(false,true));
        if (!bytes.AsSpan(0,4).SequenceEqual("IMT1"u8)) return null;
        stream.Position = 4;
        if (input.ReadInt64() != epoch) return null;
        var maximum = input.ReadInt32();
        var entries = input.ReadInt32();
        var count = input.ReadInt32();
        if (maximum is < 0 or > CsrGraphCache.MaximumSid || entries < 0 || entries > maximum ||
            count < 0 || count > entries || bytes.Length < 24 + 8 * entries + 2 * count) return null;
        var ids = new int[maximum + 1];
        var previous = 0;
        for (var i = 0; i < entries; i++)
        {
            token.ThrowIfCancellationRequested();
            var sid = input.ReadInt32();
            var id = input.ReadInt32();
            if (sid <= previous || sid > maximum || id < 1 || id > count) return null;
            ids[sid] = id;
            previous = sid;
        }
        var labels = new List<(int,string)>(count);
        try
        {
            for (var i = 0; i < count; i++)
            {
                token.ThrowIfCancellationRequested();
                var group = input.ReadByte();
                if (group > 2) return null;
                labels.Add((group,input.ReadString()));
            }
        }
        catch (Exception e) when (e is IOException or FormatException or DecoderFallbackException) { return null; }
        return stream.Position == stream.Length ? new(ids, labels) : null;
    }

    internal static ImpactTargets Collect(Func<string,SqliteCommand> query, CancellationToken token, ImpactTargets? saved = null)
    {
        var schema = saved == null ? "" : "delta.";
        using var maximum = query($"SELECT coalesce(max(sid),0) FROM {schema}symbols");
        if (maximum.ExecuteScalar() is not long size || size is < 0 or > CsrGraphCache.MaximumSid)
            throw InvalidSnapshot("Invalid symbol ID.");
        var bySid = new int[Math.Max(size + 1, saved?.BySid.Length ?? 0)];
        var labels = new List<(int, string)>();
        var ids = new Dictionary<(int, string),int>();
        if (saved != null)
            for (var sid = 1; sid < saved.BySid.Length; sid++)
                if (saved.BySid[sid] > 0) Add(sid,saved.Labels[saved.BySid[sid]-1]);
        using var command = query($"""
            SELECT sid,kind,CASE WHEN kind IN (10,11) THEN (SELECT path FROM {schema}files WHERE file_id=s.file_id)
                ELSE full_name END FROM {schema}symbols s WHERE kind IN (10,11,12,14)
            """);
        using var rows = command.ExecuteReader();
        while (rows.Read())
        {
            token.ThrowIfCancellationRequested();
            var sid = rows.GetInt64(0);
            if (sid < 1 || sid > size || bySid[sid] != 0) throw InvalidSnapshot("Invalid impact target.");
            var kind = rows.GetInt32(1);
            var label = rows.GetString(2);
            if (kind == 14 && label.LastIndexOf('.') is > 0 and var end) label = label[..end];
            Add((int)sid,(kind switch { 14 => 0, 12 => 1, _ => 2 },label));
        }
        return new(bySid,labels);

        void Add(int sid, (int,string) target)
        {
            if (!ids.TryGetValue(target, out var id))
            {
                labels.Add(target);
                ids.Add(target, id = labels.Count);
            }
            bySid[sid] = id;
        }
    }
}
