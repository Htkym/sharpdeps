namespace SharpDeps.Index;

using SQLitePCL;

internal static class MarkdownBindings
{
    private sealed record Binding(IndexReuseSymbol Symbol, HarnessNodeKind Kind, int Sid);
    private sealed record Catalog(string Workspace, byte[] Revision, Lazy<Dictionary<string,int>> Paths, Group[] Groups);
    private static volatile Catalog? recent;
    private const int GroupSize = 128;
    private const int FilterSize = 2048;

    private sealed record Group(ArraySegment<byte> Filter, int Length, ArraySegment<byte> Data)
    {
        private volatile Binding[]? decoded;

        internal Binding[] Candidates(HashSet<string> names, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (names.Count <= GroupSize && !names.Any(key => SymbolNameFilter.Check(Filter, key))) return [];
            if (decoded is { } cached) return cached;
            using var reader = new SnapshotDecoder(IndexDatabase.Expand(Data, Length), token);
            var bindings = reader.RequiredItems(() =>
            {
                var node = reader.Required();
                var sid = reader.Read7BitEncodedInt();
                var kind = (HarnessNodeKind)reader.Read7BitEncodedInt();
                return new Binding(new(node, reader.Required(), reader.Required(), reader.Text(),
                    reader.Text(), reader.Text(), reader.Text(), reader.Text()), kind, sid);
            });
            if (bindings.Length is 0 or > GroupSize || reader.BaseStream.Position != Length) throw new InvalidDataException();
            return decoded = bindings;
        }
    }

    private static IEnumerable<string> Keys(IndexReuseSymbol symbol)
    {
        yield return symbol.NodeId;
        yield return symbol.FullName;
        if (symbol.ShortName != symbol.FullName) yield return symbol.ShortName;
        if (symbol.DocumentationId != null) yield return symbol.DocumentationId;
        if (symbol.SourceId != null) yield return symbol.SourceId;
    }

    private static byte[] Digest(byte[] ids, byte[] data) => [.. SHA256.HashData(ids), .. SHA256.HashData(data)];

    internal static void Write(IndexSnapshot snapshot, Dictionary<string,int> ids,
        Dictionary<string,HarnessNode> nodes,
        GraphProjection.Insert insert, CancellationToken token)
    {
        var documents = snapshot.Files.Where(f => f.Kind == "markdown").Select(f => f.SourceId).ToHashSet();
        var count = snapshot.Graph.Nodes.Count(n => !EvidenceParts.IsDocumentNode(n, documents));
        using var stream = new MemoryStream();
        using var writer = new SnapshotEncoder(stream);
        writer.Text(snapshot.Graph.WorkspaceId);
        var grouped = snapshot.Catalog.GroupBy(s => nodes[s.NodeId].Kind == HarnessNodeKind.Type)
            .SelectMany(group => group.Key ? group.OrderBy(s => s.ShortName.Length).ThenBy(s => s.ShortName, StringComparer.Ordinal)
                : group.AsEnumerable());
        writer.Items(grouped.Chunk(GroupSize).ToArray(), group =>
        {
            var filter = new byte[FilterSize];
            using var block = new MemoryStream();
            using var part = new SnapshotEncoder(block);
            part.Items(group, symbol =>
            {
                token.ThrowIfCancellationRequested();
                foreach (var key in Keys(symbol)) SymbolNameFilter.Check(filter, key, add: true);
                part.Text(symbol.NodeId);
                part.Write7BitEncodedInt(ids.GetValueOrDefault(symbol.NodeId));
                part.Write7BitEncodedInt((int)nodes[symbol.NodeId].Kind);
                part.Text(symbol.FullName); part.Text(symbol.ShortName); part.Text(symbol.DocumentationId);
                part.Text(symbol.Project); part.Text(symbol.Namespace); part.Text(symbol.VariantId); part.Text(symbol.SourceId);
            });
            var compressed = IndexDatabase.CompressCache(block.GetBuffer().AsSpan(0, (int)block.Length));
            writer.Write(filter);
            writer.Write7BitEncodedInt((int)block.Length);
            writer.Write7BitEncodedInt(compressed.Length);
            writer.Write(compressed);
        });
        var paths = ids.Where(p => !p.Key.StartsWith("hsym_", StringComparison.Ordinal)).ToDictionary();
        var packed = IndexDatabase.CompressCache(IndexJson.Bytes(paths), quality: 4);
        var data = stream.ToArray();
        var revision = Guid.NewGuid().ToByteArray();
        const string keys = "('symbol_ids','markdown_bindings','markdown_hash')";
        foreach (var (operation, when) in new[] { ("INSERT", $"NEW.key IN {keys}"), ("DELETE", $"OLD.key IN {keys}"),
            ("UPDATE", $"OLD.key IN {keys} OR NEW.key IN {keys}") })
            insert($"""
                CREATE TRIGGER IF NOT EXISTS bindings_{operation} AFTER {operation} ON meta WHEN {when}
                BEGIN UPDATE meta SET value=randomblob(16) WHERE key='markdown_revision'; END;
                """);
        insert("""
            INSERT OR REPLACE INTO meta VALUES('symbol_ids',$paths),('markdown_bindings',$data),('markdown_hash',$hash),
                ('markdown_group_count',$count),('markdown_revision',$revision)
            """, ("$paths", packed), ("$data", data), ("$hash", Digest(packed, data)), ("$count", count), ("$revision", revision));
    }

    internal static void Prepare(sqlite3 database, CancellationToken token)
    {
        var status = raw.sqlite3_prepare_v2(database,
            "SELECT value FROM main.meta WHERE key=?1 AND typeof(value)='blob' AND length(value) BETWEEN 1 AND 67108864", out var row);
        using (row)
        {
            if (status != raw.SQLITE_OK) return;
            _ = Read(key =>
            {
                if (raw.sqlite3_reset(row) != raw.SQLITE_OK || raw.sqlite3_bind_text(row, 1, key) != raw.SQLITE_OK ||
                    raw.sqlite3_step(row) != raw.SQLITE_ROW) throw new InvalidDataException();
                return raw.sqlite3_column_blob(row, 0).ToArray();
            }, token);
        }
    }

    private static Catalog Read(Func<string,object> meta, CancellationToken token)
    {
        var revision = (byte[])meta("markdown_revision");
        if (revision.Length != 16) throw new InvalidDataException();
        if (recent is { } cached && revision.AsSpan().SequenceEqual(cached.Revision)) return cached;
        var packed = (byte[])meta("symbol_ids");
        var data = (byte[])meta("markdown_bindings");
        if (!Digest(packed, data).AsSpan().SequenceEqual((byte[])meta("markdown_hash"))) throw new InvalidDataException();
        var paths = new Lazy<Dictionary<string,int>>(() => IndexJson.Expand<Dictionary<string,int>>(packed)!);
        using var reader = new SnapshotDecoder(data, token);
        var workspace = reader.Required();
        long remaining = MaximumInputTotalBytes;
        var groups = reader.RequiredItems(() =>
        {
            var filter = reader.Slice(FilterSize);
            var length = reader.Read7BitEncodedInt();
            var size = reader.Read7BitEncodedInt();
            if (length <= 0 || (remaining -= length) < 0 || size < 1)
                throw new InvalidDataException();
            return new Group(filter, length, reader.Slice(size));
        });
        if (!reader.AtEnd ||
            groups.Length > (MaximumCollectionItems + GroupSize - 1) / GroupSize) throw new InvalidDataException();
        return recent = new(workspace, revision, paths, groups);
    }

    internal static Dictionary<string,int> Select(HarnessGraphEnvelope graph, HashSet<string> names,
        Dictionary<string,HarnessNode> nodes, List<IndexReuseSymbol> catalog, List<HarnessSymbolOccurrence> occurrences,
        IReadOnlyList<IndexFile> files, HashSet<string> links, bool retainedLinks, Func<string,object> meta, CancellationToken token)
    {
        var cache = Read(meta, token);
        if (cache.Workspace != graph.WorkspaceId) throw new InvalidDataException();
        var workspace = Guid.ParseExact(graph.WorkspaceId[3..], "N");
        Dictionary<string,int> ids = retainedLinks || links.Count != 0 ? new(cache.Paths.Value) : [];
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
        var selected = cache.Groups.SelectMany(group => group.Candidates(names, token))
            .Where(binding => Keys(binding.Symbol).Any(names.Contains)).Distinct();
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
        if (OptionalMeta("markdown_unscoped") is "0") return ForUpdate(true, token);
        try
        {
            if (ReferenceChanges.RequiresCatalog(Scalar(ReferenceChanges.NameChanges), names))
                return ForUpdate(true, token);
            var (header, docs) = ReadPartitions(token, changed);
            if (docs.Partition == null && docs.Documents.Count > 0) return ForUpdate(true, token);
            if (header.DeferredCodeEdges + docs.TotalEdges != EdgeCount) throw Invalid();
            var nodes = header.Graph.Nodes.Concat(docs.Graph.Nodes).ToDictionary(n => n.Id);
            var catalog = new List<IndexReuseSymbol>();
            var occurrences = new List<HarnessSymbolOccurrence>();
            if (!int.TryParse((string)Meta("markdown_group_count"), out var count) || count + docs.Graph.Nodes.Count + (docs.Partition?.Nodes ?? 0) != NodeCount)
                throw Invalid();
            var retainedLinks = docs.Partition?.Retained.Count > 0 && Scalar("SELECT 1 FROM doc_links WHERE link_kind=1 LIMIT 1") != null;
            var all = MarkdownBindings.Select(header.Graph, names, nodes, catalog, occurrences, Files(token), links, retainedLinks, Meta, token);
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
                OmittedCodeNodes = NodeCount - nodes.Count, DeferredCodeEdges = header.DeferredCodeEdges,
                DeferredSearchLength = header.DeferredSearchLength + (docs.Partition?.Search ?? 0)
            };
            return ReadSnapshot(true, true, token, selected: selected);
        }
        catch (Exception error) when (SnapshotDecoder.Malformed(error)
            || error is KeyNotFoundException or InvalidOperationException or InvalidCastException or JsonException)
        {
            throw Invalid();
        }
    }
}
