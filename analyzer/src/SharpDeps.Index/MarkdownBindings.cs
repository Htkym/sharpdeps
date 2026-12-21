namespace SharpDeps.Index;

using SharpDeps.Analysis.Contracts.Harness;
using SharpDeps.Analysis.Core.Identity;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

internal static class MarkdownBindings
{
    private const int Stride = 36;
    private const int Magic = 0x31444953;
    private static readonly UTF8Encoding Encoding = new(false, true);

    private static bool IsSymbol(string key) => key.Length == 69 && key.StartsWith("hsym_", StringComparison.Ordinal)
        && !key.AsSpan(5).ContainsAnyExcept("0123456789abcdef");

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

    private sealed record Binding(IndexReuseSymbol Symbol, HarnessNodeKind Kind, int Sid);
    private sealed record Catalog(string Workspace, byte[] Revision, Dictionary<string,int> Paths, ILookup<string, Binding> Names);
    private static volatile Catalog? recent;

    private static Catalog Remember(string workspace, byte[] revision, Dictionary<string,int> paths, Binding[] bindings)
    {
        var names = bindings.SelectMany(b => Keys(b.Symbol), (binding, key) => (binding, key))
            .ToLookup(pair => pair.key, pair => pair.binding, StringComparer.Ordinal);
        return recent = new(workspace, revision, paths, names);

        static IEnumerable<string> Keys(IndexReuseSymbol symbol)
        {
            yield return symbol.NodeId;
            yield return symbol.FullName;
            if (symbol.ShortName != symbol.FullName) yield return symbol.ShortName;
            if (symbol.DocumentationId != null) yield return symbol.DocumentationId;
            if (symbol.SourceId != null) yield return symbol.SourceId;
        }
    }

    private static byte[] Digest(byte[] ids, byte[] data) => [.. SHA256.HashData(ids), .. SHA256.HashData(data)];

    internal static void Write(IndexSnapshot snapshot, Dictionary<string,int> ids,
        Dictionary<string,HarnessNode> nodes, Dictionary<int,int> ordinals, byte[] packed,
        GraphProjection.Insert insert, CancellationToken token)
    {
        var documents = snapshot.Files.Where(f => f.Kind == "markdown").Select(f => f.SourceId).ToHashSet();
        var count = snapshot.Graph.Nodes.Count(n => !EvidenceParts.IsDocumentNode(n, documents));
        var bindings = snapshot.Catalog.Select(s => new Binding(s, nodes[s.NodeId].Kind, ids.GetValueOrDefault(s.NodeId))).ToArray();
        using var stream = new MemoryStream();
        using var writer = new SnapshotEncoder(stream);
        writer.Text(snapshot.Graph.WorkspaceId);
        writer.Items(bindings, binding =>
        {
            token.ThrowIfCancellationRequested();
            var symbol = binding.Symbol;
            writer.Write7BitEncodedInt(binding.Sid == 0 ? 0 : ordinals[binding.Sid]);
            if (binding.Sid == 0) writer.Text(symbol.NodeId);
            writer.Write7BitEncodedInt((int)binding.Kind);
            writer.Text(symbol.FullName); writer.Text(symbol.ShortName); writer.Text(symbol.DocumentationId);
            writer.Text(symbol.Project); writer.Text(symbol.Namespace); writer.Text(symbol.VariantId); writer.Text(symbol.SourceId);
        });
        var data = IndexDatabase.CompressCache(stream.GetBuffer().AsSpan(0, (int)stream.Length));
        var revision = Guid.NewGuid().ToByteArray();
        const string keys = "('symbol_ids','markdown_bindings','markdown_hash')";
        foreach (var (operation, when) in new[] { ("INSERT", $"NEW.key IN {keys}"), ("DELETE", $"OLD.key IN {keys}"),
            ("UPDATE", $"OLD.key IN {keys} OR NEW.key IN {keys}") })
            insert($"""
                CREATE TRIGGER IF NOT EXISTS bindings_{operation} AFTER {operation} ON meta WHEN {when}
                BEGIN UPDATE meta SET value=randomblob(16) WHERE key='markdown_revision'; END;
                """);
        insert("""
            INSERT OR REPLACE INTO meta VALUES('markdown_bindings',$data),('markdown_hash',$hash),
                ('markdown_group_count',$count),('markdown_revision',$revision)
            """, ("$data", data), ("$hash", Digest(packed, data)), ("$count", count), ("$revision", revision));
        Remember(snapshot.Graph.WorkspaceId, revision, ids.Where(p => !IsSymbol(p.Key)).ToDictionary(), bindings);
    }

    private static Catalog Read(Func<string,object> meta, CancellationToken token)
    {
        var revision = (byte[])meta("markdown_revision");
        if (revision.Length != 16) throw new InvalidDataException();
        if (recent is { } cached && revision.AsSpan().SequenceEqual(cached.Revision)) return cached;
        var packed = (byte[])meta("symbol_ids");
        var data = (byte[])meta("markdown_bindings");
        if (!Digest(packed, data).AsSpan().SequenceEqual((byte[])meta("markdown_hash"))) throw new InvalidDataException();
        using var table = new BinaryReader(new MemoryStream(packed), Encoding);
        var paths = Paths(table);
        var start = (int)table.BaseStream.Position;
        using var reader = new SnapshotDecoder(new MemoryStream(IndexDatabase.Expand(data)), token);
        var workspace = reader.Required();
        var bindings = reader.RequiredItems(() =>
        {
            var ordinal = reader.Read7BitEncodedInt();
            var (key, sid) = ordinal == 0 ? (reader.Required(), 0) :
                Entry(packed.AsSpan(checked(start + (ordinal - 1) * Stride), Stride));
            var kind = (HarnessNodeKind)reader.Read7BitEncodedInt();
            return new Binding(new(key, reader.Required(), reader.Required(), reader.Text(),
                reader.Text(), reader.Text(), reader.Text(), reader.Text()), kind, sid);
        });
        if (reader.BaseStream.Position != reader.BaseStream.Length) throw new InvalidDataException();
        return Remember(workspace, revision, paths, bindings);
    }

    internal static Dictionary<string,int> Select(HarnessGraphEnvelope graph, HashSet<string> names,
        Dictionary<string,HarnessNode> nodes, List<IndexReuseSymbol> catalog, List<HarnessSymbolOccurrence> occurrences,
        IReadOnlyList<IndexFile> files, HashSet<string> links, Func<string,object> meta, CancellationToken token)
    {
        var cache = Read(meta, token);
        if (cache.Workspace != graph.WorkspaceId) throw new InvalidDataException();
        var workspace = Guid.ParseExact(graph.WorkspaceId[3..], "N");
        var ids = new Dictionary<string,int>(cache.Paths);
        var projects = graph.Variants.ToDictionary(v => v.Id, v => v.ProjectId);
        var sources = files.ToDictionary(f => f.SourceId);
        if (links.Count > 0)
        {
            var targets = links.GetAlternateLookup<ReadOnlySpan<char>>();
            foreach (var file in files)
            {
                if (file.Deleted || file.Kind != "source" || !targets.Contains(Path.GetFileName(file.RelativePath.AsSpan()))) continue;
                names.Add(file.SourceId);
                var id = "cli-file:" + file.SourceId;
                nodes.Add(id, new(id, HarnessNodeKind.SourceFile, file.RelativePath, graph.WorkspaceId, Location(file.SourceId)));
            }
        }
        var selected = names.SelectMany(key => cache.Names[key]).Distinct();
        foreach (var group in selected.GroupBy(b => (b.Symbol.NodeId, b.Symbol.VariantId)))
        {
            token.ThrowIfCancellationRequested();
            var (id, variant) = group.Key;
            var first = group.First();
            var locations = group.Select(b => b.Symbol.SourceId).OfType<string>().Distinct().Select(Location).ToArray();
            var primary = locations.FirstOrDefault();
            nodes.TryAdd(id, new(id, first.Kind, first.Symbol.FullName, variant == null ? null : projects[variant], primary));
            if (first.Sid > 0) ids[id] = first.Sid;
            if (variant != null)
                occurrences.Add(new(HarnessIdentity.SymbolOccurrenceId(workspace, id, variant), id, variant, primary, locations));
            catalog.AddRange(group.Select(b => b.Symbol));
        }
        return ids;

        HarnessLocation Location(string source) => new(source, null, sources[source].ContentHash, null);
    }
}

public sealed partial class IndexReader
{
    internal IndexSnapshot ForMarkdown(HashSet<string> names, HashSet<string> links,
        IReadOnlySet<string> changed, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (IndexDatabase.Scalar(connection, transaction, """
            SELECT 1 FROM meta WHERE key='markdown_group_mask' OR key='markdown_unscoped' AND value='0'
            """) != null)
            return ForUpdate(true, token);
        try
        {
            if (ReferenceChanges.RequiresCatalog(IndexDatabase.Scalar(connection, transaction, ReferenceChanges.NameChanges), names))
                return ForUpdate(true, token);
            var header = ReadSourceHeader(token, false);
            var docs = DocumentPartition.Decode((byte[])Meta("markdown"), key => (byte[])Meta(key), token, changed: changed);
            if (docs.Partition == null && docs.Documents.Count > 0) return ForUpdate(true, token);
            if (docs.Graph.WorkspaceId != header.Graph.WorkspaceId ||
                docs.Graph.SnapshotId != (string)Meta("markdown_snapshot_id") ||
                docs.Graph.Generation > Generation || docs.Graph.Generation < Generation && ReadMap("rebound_sources") == null ||
                !int.TryParse((string)Meta("code_edge_count"), out var edges) || edges + docs.TotalEdges != EdgeCount)
                throw Invalid();

            var nodes = header.Graph.Nodes.Concat(docs.Graph.Nodes).ToDictionary(n => n.Id);
            var catalog = new List<IndexReuseSymbol>();
            var occurrences = new List<HarnessSymbolOccurrence>();
            if (!int.TryParse((string)Meta("markdown_group_count"), out var count) || count + docs.Graph.Nodes.Count + (docs.Partition?.Nodes ?? 0) != NodeCount)
                throw Invalid();
            var all = MarkdownBindings.Select(header.Graph, names, nodes, catalog, occurrences, Files(token), links, Meta, token);
            var documentIds = IndexDatabase.DocumentIds(connection, transaction, changed);
            foreach (var pair in documentIds) all.Add(pair.Key,pair.Value);
            if (nodes.Count > NodeCount) throw Invalid();
            var selected = docs with
            {
                Graph = header.Graph with
                {
                    Nodes = nodes.Values.ToArray(), Markdown = docs.Graph.Markdown, Edges = docs.Graph.Edges,
                    SymbolOccurrences = occurrences
                },
                Partition = (docs.Partition ?? new([], 0, 0, 0)) with { Revision = (byte[])Meta("markdown_revision") },
                Catalog = catalog, OptionsHash = header.OptionsHash, MarkdownIds = (all, documentIds),
                OmittedCodeNodes = NodeCount - nodes.Count, DeferredCodeEdges = edges,
                DeferredSearchLength = long.Parse((string)Meta("code_search_length")) + (docs.Partition?.Search ?? 0)
            };
            return ReadSnapshot(true, true, token, selected: selected);
        }
        catch (Exception error) when (error is ArgumentException or InvalidDataException or IOException
            or KeyNotFoundException or OverflowException or FormatException or InvalidOperationException or InvalidCastException or System.Text.Json.JsonException)
        {
            throw Invalid();
        }
    }
}
