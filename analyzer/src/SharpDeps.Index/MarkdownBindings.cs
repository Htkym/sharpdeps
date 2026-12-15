namespace SharpDeps.Index;

using Microsoft.Data.Sqlite;
using SharpDeps.Analysis.Contracts.Harness;
using SQLitePCL;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

internal static class MarkdownBindings
{
    internal const string StoredMask = """
        SELECT coalesce(sum(1 << CAST(substr(key, -1) AS INTEGER)), 0)
        FROM meta WHERE key GLOB 'markdown_group_[0-8]'
        """;
    private const int Inserted = 8;
    internal const int InsertionBit = 1 << Inserted;
    internal const int AllGroups = 2 * InsertionBit - 1;
    private const int Stride = 36;
    private const int Magic = 0x31444953;
    private static readonly UTF8Encoding Encoding = new(false, true);

    private static bool IsSymbol(string key) => key.Length == 69 && key.StartsWith("hsym_", StringComparison.Ordinal)
        && !key.AsSpan(5).ContainsAnyExcept("0123456789abcdef");

    internal static (byte[] Table, int File, int Owner, int Sid, int Ordinal) ChangeMember(
        byte[] table, string path, string owner, string member, string? previous, int maxSid, CancellationToken token)
    {
        if (!IsSymbol(member) || !IsSymbol(owner) || previous != null && !IsSymbol(previous)) throw new InvalidDataException();
        if (!table.AsSpan().StartsWith("SID1"u8)) table = Pack(Unpack(table), out _);
        using var reader = new BinaryReader(new MemoryStream(table), Encoding);
        var paths = Paths(reader);
        var start = checked((int)reader.BaseStream.Position);
        var count = (table.Length - start) / Stride;
        if (count > IndexSnapshotValidator.MaximumCollectionItems) throw new InvalidDataException();
        var ownerKey = Convert.FromHexString(owner.AsSpan(5));
        var next = Convert.FromHexString(member.AsSpan(5));
        var prior = previous == null ? null : Convert.FromHexString(previous.AsSpan(5));
        var seen = new HashSet<(UInt128 High, UInt128 Low)>(count);
        var ids = new HashSet<int>(count);
        var offset = -1;
        int? parent = null;
        for (var at = start; at < table.Length; at += Stride)
        {
            token.ThrowIfCancellationRequested();
            var sid = BinaryPrimitives.ReadInt32LittleEndian(table.AsSpan(at));
            var key = table.AsSpan(at + sizeof(int), SHA256.HashSizeInBytes);
            var value = (BinaryPrimitives.ReadUInt128BigEndian(key), BinaryPrimitives.ReadUInt128BigEndian(key[16..]));
            if (!seen.Add(value) || !ids.Add(sid) || key.SequenceEqual(next))
                throw new InvalidDataException();
            if (key.SequenceEqual(ownerKey)) parent = sid;
            if (prior != null && key.SequenceEqual(prior)) offset = at;
            maxSid = Math.Max(maxSid, sid);
        }
        if (parent == null || !paths.TryGetValue(":" + path, out var file) || paths.Keys.Any(IsSymbol))
            throw new InvalidDataException();
        if (previous == null)
        {
            offset = table.Length;
            Array.Resize(ref table, checked(offset + Stride));
            BinaryPrimitives.WriteInt32LittleEndian(table.AsSpan(offset), checked(Math.Max(maxSid, paths.Values.Max()) + 1));
        }
        if (offset < 0) throw new InvalidDataException();
        next.CopyTo(table, offset + sizeof(int));
        return (table, file, parent.Value, BinaryPrimitives.ReadInt32LittleEndian(table.AsSpan(offset)), (offset - start) / Stride + 1);
    }

    internal static byte[] Pack(Dictionary<string, int> ids, out Dictionary<int,int> ordinals)
    {
        using var output = new MemoryStream();
        using var writer = new BinaryWriter(output, Encoding, true);
        var other = ids.Where(p => !IsSymbol(p.Key)).ToDictionary();
        var paths = IndexDatabase.CompressCache(JsonSerializer.SerializeToUtf8Bytes(other), quality: 4);
        writer.Write(Magic);
        writer.Write(paths.Length);
        writer.Write(paths);
        ordinals = new(ids.Count - other.Count);
        foreach (var (key,id) in ids)
        {
            if (!IsSymbol(key)) continue;
            ordinals.Add(id, ordinals.Count + 1);
            writer.Write(id);
            writer.Write(Convert.FromHexString(key.AsSpan(5)));
        }
        return output.ToArray();
    }

    internal static Dictionary<string,int> Unpack(byte[] bytes)
    {
        if (!bytes.AsSpan().StartsWith("SID1"u8))
            return JsonSerializer.Deserialize<Dictionary<string,int>>(IndexDatabase.Expand(bytes))!;
        using var reader = new BinaryReader(new MemoryStream(bytes), Encoding);
        var ids = Paths(reader);
        while (reader.BaseStream.Position < reader.BaseStream.Length)
        {
            var (key,id) = Entry(reader);
            ids.Add(key,id);
        }
        return ids;
    }

    private static Dictionary<string,int> Paths(BinaryReader reader)
        => JsonSerializer.Deserialize<Dictionary<string,int>>(IndexDatabase.Expand(reader.ReadBytes(PathLength(reader))))!;

    private static int PathLength(BinaryReader reader)
        => PathLength(reader.ReadInt32(), reader.ReadInt32(), reader.BaseStream.Length);

    private static int PathLength(int magic, int length, long size)
    {
        var remaining = size - 8 - length;
        if (magic != Magic || length <= 0 || remaining < 0 || remaining % Stride != 0)
            throw new InvalidDataException();
        return length;
    }

    private static (string Key, int Id) Entry(BinaryReader reader)
    {
        Span<byte> row = stackalloc byte[Stride];
        reader.BaseStream.ReadExactly(row);
        return Entry(row);
    }

    private static (string Key, int Id) Entry(ReadOnlySpan<byte> row)
        => ("hsym_" + Convert.ToHexStringLower(row[4..]), BinaryPrimitives.ReadInt32LittleEndian(row));

    private static int Bucket(string name)
    {
        var start = name.LastIndexOf('.') + 1;
        return start == name.Length ? 0 : name[start] & 7;
    }

    private const int FilterBits = 64_000;

    private static (int First, int Second) Bits(string name)
    {
        uint hash = 2166136261;
        foreach (var ch in name) hash = unchecked((hash ^ ch) * 16777619);
        return ((int)(hash % FilterBits), (int)((hash >> 16) % FilterBits));
    }

    private static void Mark(byte[] filter, string name)
    {
        var (first, second) = Bits(name);
        filter[first >> 3] |= (byte)(1 << (first & 7));
        filter[second >> 3] |= (byte)(1 << (second & 7));
    }

    private static bool Maybe(byte[] data, string name)
    {
        var (first, second) = Bits(name);
        return (data[36 + (first >> 3)] & 1 << (first & 7)) != 0
            && (data[36 + (second >> 3)] & 1 << (second & 7)) != 0;
    }

    private static IEnumerable<int> Buckets(IndexReuseSymbol symbol)
    {
        var shortKey = Bucket(symbol.ShortName);
        yield return shortKey;
        var fullKey = Bucket(symbol.FullName);
        if (shortKey != fullKey)
            yield return fullKey;
    }

    internal static void Write(IndexSnapshot snapshot, Dictionary<string,int> ids,
        Dictionary<string,HarnessNode> nodes, Dictionary<int,int> ordinals, GraphProjection.Insert insert, CancellationToken token)
    {
        var groups = snapshot.Catalog.DistinctBy(s => (s.NodeId, s.FullName, s.ShortName))
            .OrderBy(c => c.FullName, StringComparer.Ordinal).SelectMany(s => Buckets(s), (symbol,key) => (symbol,key))
            .ToLookup(x => x.key, x => x.symbol);
        var documents = snapshot.Files.Where(f => f.Kind == "markdown").Select(f => f.SourceId).ToHashSet();
        var count = snapshot.Graph.Nodes.Count(n => !EvidenceParts.IsDocumentNode(n, documents));
        insert("DELETE FROM meta WHERE key='markdown_bindings' OR key GLOB 'markdown_group_*'");
        insert("INSERT OR REPLACE INTO meta VALUES('markdown_group_count',$count)", ("$count",count));
        foreach (var group in groups)
            insert("INSERT INTO meta VALUES($name,$data)", ("$name", "markdown_group_" + group.Key),
                ("$data", Encode(snapshot.Graph.WorkspaceId, group.ToArray(), Resolve, token)));
        insert("INSERT INTO meta VALUES('markdown_group_mask',$mask)", ("$mask", groups.Sum(g => 1 << g.Key)));

        (int, HarnessNodeKind) Resolve(IndexReuseSymbol symbol)
        {
            var sid = ids.GetValueOrDefault(symbol.NodeId);
            return (sid == 0 ? 0 : ordinals[sid], nodes[symbol.NodeId].Kind);
        }
    }

    internal static void Insert(string workspace, MemberInsertion added, int ordinal, GraphProjection.Insert execute, CancellationToken token)
    {
        var payload = Encode(workspace, [added.Binding], _ => (ordinal, added.Member.Kind), token);
        execute("INSERT INTO meta VALUES($name,$data)", ("$name", "markdown_group_" + Inserted), ("$data", payload));
        execute("UPDATE meta SET value=value | $bit WHERE key='markdown_group_mask'", ("$bit", InsertionBit));
    }

    private static byte[] Encode(string workspace, IndexReuseSymbol[] symbols,
        Func<IndexReuseSymbol, (int Ordinal, HarnessNodeKind Kind)> resolve, CancellationToken token)
    {
        var filter = symbols.Length >= 512 ? new byte[FilterBits / 8] : null;
        using var stream = new MemoryStream();
        using var writer = new SnapshotEncoder(stream);
        writer.Text(workspace);
        writer.Items(symbols, symbol =>
        {
            token.ThrowIfCancellationRequested();
            if (filter != null)
            {
                Mark(filter, symbol.FullName);
                Mark(filter, symbol.ShortName);
            }
            var (ordinal, kind) = resolve(symbol);
            writer.Write7BitEncodedInt(ordinal);
            if (ordinal == 0) writer.Write(Convert.FromHexString(symbol.NodeId.AsSpan(5)));
            writer.Write7BitEncodedInt((int)kind);
            writer.Text(symbol.FullName);
            writer.Text(symbol.ShortName);
        });
        var payload = IndexDatabase.CompressCache(stream.GetBuffer().AsSpan(0, (int)stream.Length));
        if (filter != null)
        {
            payload = [.. "MGF1"u8, .. new byte[32], .. filter, .. payload];
            SHA256.HashData(payload.AsSpan(36), payload.AsSpan(4, 32));
        }
        return payload;
    }

    internal sealed record Target(string Id, string Name, HarnessNodeKind Kind, int Sid);

    internal static byte[] Targets(HarnessGraphEnvelope graph, Dictionary<string,HarnessNode> nodes,
        Dictionary<string,int> ids)
    {
        var targets = graph.Edges.Where(e => e.Kind is "mentions_symbol" or "documents_symbol")
            .Select(e => e.TargetNodeId).Distinct().Select(id => new Target(id, nodes[id].Name, nodes[id].Kind, ids.GetValueOrDefault(id)));
        return IndexDatabase.Compress(JsonSerializer.SerializeToUtf8Bytes(targets));
    }

    internal static IEnumerable<(int Ordinal, string? Key, HarnessNodeKind Kind, string Full, string ShortName)> Matches(
        int mask, string workspace, HashSet<string> names, Func<string,object> meta, CancellationToken token)
    {
        if (names.Count == 0) yield break;
        var requested = InsertionBit;
        foreach (var name in names) requested |= 1 << Bucket(name);
        for (var bucket = 0; bucket <= Inserted; bucket++)
        {
            if ((mask & requested & (1 << bucket)) == 0) continue;
            var data = (byte[])meta("markdown_group_" + bucket);
            if (data.AsSpan().StartsWith("MGF1"u8))
            {
                if (data.Length <= 36 + FilterBits / 8 ||
                    !data.AsSpan(4, 32).SequenceEqual(SHA256.HashData(data.AsSpan(36)))) throw new InvalidDataException();
                if (!names.Any(name => bucket == Bucket(name) && Maybe(data, name))) continue;
                data = data[(36 + FilterBits / 8)..];
            }
            var bytes = IndexDatabase.Expand(data);
            using var stream = new MemoryStream(bytes);
            using var reader = new SnapshotDecoder(stream, token);
            if (reader.Required() != workspace) throw new InvalidDataException();
            var count = reader.Read7BitEncodedInt() - 1;
            if (count is < 0 or > IndexSnapshotValidator.MaximumCollectionItems) throw new InvalidDataException();
            for (var i = 0; i < count; i++)
            {
                token.ThrowIfCancellationRequested();
                var ordinal = reader.Read7BitEncodedInt();
                var offset = (int)stream.Position;
                if (ordinal == 0) stream.Position += 32;
                var kind = (HarnessNodeKind)reader.Read7BitEncodedInt();
                var full = reader.Required();
                var shortName = reader.Required();
                var matched = names.Contains(shortName) ? shortName : names.Contains(full) ? full : null;
                if (matched == null || bucket != Inserted && bucket != Bucket(matched)) continue;
                var key = ordinal == 0 ? "hsym_" + Convert.ToHexStringLower(bytes.AsSpan(offset, 32)) : null;
                yield return (ordinal, key, kind, full, shortName);
            }
            if (stream.Position != stream.Length) throw new InvalidDataException();
        }
    }

    internal static Dictionary<string,Target[]>? ForLiteral(int mask, string workspace,
        HashSet<string> names, Func<string,object> meta, Func<sqlite3_blob> openIds, CancellationToken token)
    {
        var matches = Matches(mask, workspace, names, meta, token).ToList();
        if (matches.Count == 0) return null;
        using var table = openIds();
        var size = raw.sqlite3_blob_bytes(table);
        Span<byte> row = stackalloc byte[Stride];
        if (raw.sqlite3_blob_read(table, row[..8], 0) != raw.SQLITE_OK) throw new InvalidDataException();
        var start = 8 + PathLength(BinaryPrimitives.ReadInt32LittleEndian(row),
            BinaryPrimitives.ReadInt32LittleEndian(row[4..]), size);
        var result = new Dictionary<string,List<Target>>(StringComparer.Ordinal);
        foreach (var (ordinal, value, kind, full, shortName) in matches)
        {
            token.ThrowIfCancellationRequested();
            if (ordinal != 0 && raw.sqlite3_blob_read(table, row, Offset(size, start, ordinal)) != raw.SQLITE_OK)
                throw new InvalidDataException();
            var (key, sid) = ordinal != 0 ? Entry(row) : (value!, 0);
            if (names.Contains(shortName)) Add(shortName);
            if (full != shortName && names.Contains(full)) Add(full);
            void Add(string token)
            {
                if (!result.TryGetValue(token, out var list)) result.Add(token, list = []);
                list.Add(new(key, full, kind, sid));
            }
        }
        return result.ToDictionary(p => p.Key, p => p.Value.DistinctBy(t => t.Id)
            .OrderBy(t => t.Id, StringComparer.Ordinal).ToArray(), StringComparer.Ordinal);
    }

    private static int Offset(long size, long start, int ordinal)
    {
        if (ordinal < 1 || ordinal > (size - start) / Stride) throw new InvalidDataException();
        return checked((int)(start + (ordinal - 1L) * Stride));
    }

    private static (string Key, int Id) At(BinaryReader table, long start, int ordinal)
    {
        table.BaseStream.Position = Offset(table.BaseStream.Length, start, ordinal);
        return Entry(table);
    }

    internal static Dictionary<string,int> Select(SqliteConnection connection, long row, int mask,
        Dictionary<string,HarnessNode> nodes, List<IndexReuseSymbol> catalog,
        string workspace, HashSet<string> names, Func<string,object> meta, CancellationToken token)
    {
        using var table = new BinaryReader(new SqliteBlob(connection, "meta", "value", row, true), Encoding);
        var ids = Paths(table);
        var start = table.BaseStream.Position;
        var targets = JsonSerializer.Deserialize<Target[]>(IndexDatabase.Expand((byte[])meta("markdown_targets")))!;
        foreach (var target in targets)
        {
            nodes.Add(target.Id, new(target.Id,target.Kind,target.Name,null,null));
            if (target.Sid > 0) ids.Add(target.Id,target.Sid);
        }
        foreach (var (ordinal, value, kind, full, shortName) in Matches(mask, workspace, names, meta, token))
        {
            var key = value;
            if (ordinal != 0)
            {
                var entry = At(table, start, ordinal);
                key = entry.Key;
                ids[key] = entry.Id;
            }
            catalog.Add(new(key!, full, shortName, null, null, null, null, null));
            nodes.TryAdd(key!, new(key!, kind, full, null, null));
        }
        return ids;
    }
}

public sealed partial class IndexReader
{
    internal IndexSnapshot? ForLiteralMarkdown(HashSet<string> names, CancellationToken token)
        => ForMarkdown(names, [], token, literalOnly: true);

    internal IndexSnapshot ForMarkdown(HashSet<string> names, IEnumerable<string> links, CancellationToken token)
        => ForMarkdown(names, links, token, literalOnly: false)!;

    private IndexSnapshot? ForMarkdown(HashSet<string> names, IEnumerable<string> links, CancellationToken token, bool literalOnly)
    {
        token.ThrowIfCancellationRequested();
        var targets = links.Select(Path.GetFileName).ToHashSet(StringComparer.Ordinal);
        if (names.Any(n => n.StartsWith("hsym_", StringComparison.Ordinal)) ||
            targets.Count > 0 && Files(token).Any(f => f.Kind == "source" && targets.Contains(Path.GetFileName(f.RelativePath))) ||
            IndexDatabase.Scalar(connection, transaction, """
                SELECT rowid FROM meta WHERE key='symbol_ids' AND EXISTS(SELECT 1 FROM meta WHERE key='markdown_group_mask')
                  AND (SELECT value FROM meta WHERE key='markdown_unscoped')='1'
                  AND EXISTS (SELECT 1 FROM meta WHERE key='document_ids')
                """) is not long row)
            return ForUpdate(true, token);
        try
        {
            if (SourceDelta.RequiresCatalog(IndexDatabase.Scalar(connection, transaction, SourceDelta.NameChanges), names))
                return ForUpdate(true, token);
            var header = ReadSourceHeader(token, false);
            if (!int.TryParse((string)Meta("markdown_group_mask"), out var mask) || mask is < 0 or > MarkdownBindings.AllGroups)
                throw Invalid();
            if (IndexDatabase.Scalar(connection, transaction, MarkdownBindings.StoredMask) is not long saved || saved != mask)
                return ForUpdate(true, token);
            if (literalOnly && MarkdownBindings.Matches(mask, header.Graph.WorkspaceId, names, Meta, token).Any())
                return null;
            var docs = DocumentPartition.Decode((byte[])Meta("markdown"), key => (byte[])Meta(key), token);
            if (docs.Graph.WorkspaceId != header.Graph.WorkspaceId ||
                docs.Graph.SnapshotId != (string)Meta("markdown_snapshot_id") ||
                docs.Graph.Generation > Generation || docs.Graph.Generation < Generation && ReadMap("rebound_sources") == null ||
                !int.TryParse((string)Meta("code_edge_count"), out var edges) || edges + docs.Graph.Edges.Count != EdgeCount)
                throw Invalid();

            var nodes = header.Graph.Nodes.Concat(docs.Graph.Nodes).ToDictionary(n => n.Id);
            var catalog = new List<IndexReuseSymbol>();
            if (!int.TryParse((string)Meta("markdown_group_count"), out var count) || count + docs.Graph.Nodes.Count != NodeCount)
                throw Invalid();
            var all = MarkdownBindings.Select(connection, row, mask, nodes, catalog, header.Graph.WorkspaceId, literalOnly ? [] : names, Meta, token);
            if (ReadInsertion(token) is { } added && (names.Contains(added.Binding.ShortName) || names.Contains(added.Binding.FullName)))
                return ForUpdate(true, token);
            var documentIds = Unpack<Dictionary<string,int>>("document_ids");
            foreach (var pair in documentIds) all.Add(pair.Key,pair.Value);
            if (nodes.Count > NodeCount) throw Invalid();
            if (nodes.Count == NodeCount)
                return ForUpdate(true, token);
            var selected = docs with
            {
                Graph = header.Graph with
                {
                    Nodes = nodes.Values.ToArray(), Markdown = docs.Graph.Markdown, Edges = docs.Graph.Edges
                },
                Catalog = catalog, OptionsHash = header.OptionsHash, MarkdownIds = (all, documentIds),
                OmittedCodeNodes = NodeCount - nodes.Count, DeferredCodeEdges = edges,
                DeferredSearchLength = long.Parse((string)Meta("code_search_length"))
            };
            return ReadSnapshot(true, true, token, selected: selected);
        }
        catch (Exception error) when (error is ArgumentException or InvalidDataException or IOException
            or KeyNotFoundException or OverflowException or FormatException or InvalidOperationException or System.Text.Json.JsonException)
        {
            throw Invalid();
        }
    }
}
