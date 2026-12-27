namespace SharpDeps.Index;

internal sealed record WorktreeDelta(string Snapshot, Dictionary<string,int> Ids, string[] Masked);

public sealed partial class IndexReader
{
    internal bool HasOverlay { get; private set; }
    internal WorktreeDelta Delta(string[] masked)
        => new((string)Meta("snapshot_id"), IndexDatabase.SymbolIds(connection,transaction), masked);

    private int Count(string key, string table) => HasOverlay
        ? Convert.ToInt32(Scalar("SELECT count(*) FROM " + table))
        : Convert.ToInt32(Meta(key));

    private IndexFile[] MergedFiles(CancellationToken token)
    {
        var files = SyncInputs.Manifest(this, (byte[])Meta("manifest_documents"));
        if (!HasOverlay) return files;
        var masked = Masked("delta", token);
        byte[] Bytes(string key) => (byte[])Scalar(
            "SELECT value FROM delta.meta WHERE key=$key", ("$key",key))!;
        return files.Where(f => !masked.Contains(f.RelativePath))
            .Concat(SyncInputs.Manifest(this, Bytes("manifest_documents"), overlay: true)).ToArray();
    }

    private HashSet<string> Masked(string schema, CancellationToken token)
    {
        using var cmd = Command("SELECT path FROM " + schema + ".tombstones");
        using var rows = cmd.ExecuteReader();
        var result = new HashSet<string>(StringComparer.Ordinal);
        while (ReadRow(rows, token)) result.Add(rows.GetString(0));
        return result;
    }

    private static void RequireOwner(string path, object? root)
    {
        if (root is not string saved || !string.Equals(saved, Path.GetDirectoryName(Path.GetDirectoryName(path)),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)) throw Invalid();
    }

    internal string OverlayBase()
    {
        RequireOwner(IndexPath, Meta("workspace_root"));
        return Meta("overlay_base") as string ?? throw Invalid();
    }

    internal void AttachOverlay(string? path)
    {
        if (path == null || !File.Exists(path)) return;
        path = IndexPaths.Absolute(path);
        IndexDatabase.InspectHeader(path);
        IndexPaths.RejectLinks(path + "-shm");
        IndexPaths.RejectLinks(path + "-wal");
        IndexDatabase.Execute(connection, transaction, "PRAGMA query_only=OFF; ATTACH DATABASE $path AS delta", ("$path",path));
        RequireOwner(path, Scalar("SELECT value FROM delta.meta WHERE key='workspace_root'"));
        if (Scalar("""
            SELECT 1 WHERE (SELECT value FROM delta.meta WHERE key='workspace_id')=(SELECT value FROM main.meta WHERE key='workspace_id')
            AND (SELECT value FROM delta.meta WHERE key='schema_version')=(SELECT value FROM main.meta WHERE key='schema_version')
            AND (SELECT value FROM delta.meta WHERE key='overlay_base')=(SELECT value FROM main.meta WHERE key='snapshot_id')
            """) == null) throw BaseChanged();
        IndexDatabase.Execute(connection,transaction,"""
            CREATE TEMP VIEW files AS SELECT * FROM main.files WHERE file_id NOT IN (SELECT file_id FROM delta.tombstones)
                UNION ALL SELECT * FROM delta.files;
            CREATE TEMP VIEW all_files AS SELECT * FROM files UNION ALL SELECT * FROM main.stored_files
                WHERE file_id NOT IN (SELECT file_id FROM delta.tombstones) UNION ALL SELECT * FROM delta.stored_files;
            CREATE TEMP TABLE promoted AS SELECT * FROM (
                SELECT p.*,row_number() OVER (PARTITION BY p.sid ORDER BY p.file_role,p.file_id,p.start_line) AS priority
                FROM main.symbol_partials p JOIN main.symbols s USING(sid)
                WHERE s.file_id IN (SELECT file_id FROM delta.tombstones) AND p.file_id NOT IN (SELECT file_id FROM delta.tombstones)
                    AND p.sid NOT IN (SELECT sid FROM delta.symbols)) WHERE priority=1;
            CREATE TEMP VIEW masked_symbols AS SELECT sid FROM main.symbols WHERE file_id IN (SELECT file_id FROM delta.tombstones)
                AND sid NOT IN (SELECT sid FROM delta.symbols UNION ALL SELECT sid FROM promoted);
            CREATE TEMP VIEW exact_catalog AS SELECT * FROM main.exact_catalog WHERE sid NOT IN (SELECT sid FROM masked_symbols)
                AND sid NOT IN (SELECT sid FROM delta.symbols) UNION ALL SELECT * FROM delta.exact_catalog;
            CREATE TEMP VIEW symbols AS SELECT * FROM main.symbols WHERE file_id NOT IN (SELECT file_id FROM delta.tombstones)
                AND sid NOT IN (SELECT sid FROM delta.symbols) UNION ALL SELECT * FROM delta.symbols
                UNION ALL SELECT s.sid,s.project_id,p.file_id,s.kind,s.name,s.full_name,s.signature,s.route,
                    p.start_line,p.end_line,s.in_degree,s.is_test,p.file_role=4,NULL FROM promoted p JOIN main.symbols s USING(sid);
            CREATE TEMP VIEW symbol_partials AS SELECT * FROM main.symbol_partials WHERE file_id NOT IN (SELECT file_id FROM delta.tombstones)
                AND (sid,file_id,start_line) NOT IN (SELECT sid,file_id,start_line FROM promoted) UNION ALL SELECT * FROM delta.symbol_partials
                UNION ALL SELECT sid,file_id,CASE WHEN is_generated THEN 4 ELSE 3 END,start_line,end_line FROM main.symbols
                    WHERE sid IN (SELECT sid FROM delta.symbols) AND file_id NOT IN (SELECT file_id FROM delta.tombstones);
            CREATE TEMP VIEW hidden_edges AS SELECT e.* FROM main.edges e WHERE EXISTS (SELECT 1 FROM delta.tombstones)
                AND (site_file_id IN (SELECT file_id FROM delta.tombstones)
                OR src_sid IN (SELECT sid FROM masked_symbols) OR dst_sid IN (SELECT sid FROM masked_symbols));
            CREATE TEMP VIEW edges AS SELECT e.* FROM main.edges e WHERE site_file_id NOT IN (SELECT file_id FROM delta.tombstones)
                AND src_sid NOT IN (SELECT sid FROM masked_symbols) AND dst_sid NOT IN (SELECT sid FROM masked_symbols)
                AND (src_sid,dst_sid,kind_id) NOT IN (SELECT src_sid,dst_sid,kind_id FROM delta.edges)
                UNION ALL SELECT * FROM delta.edges;
            CREATE TEMP VIEW csr_overrides AS
                SELECT * FROM main.csr_overrides WHERE (src_sid,dst_sid,kind_id) NOT IN
                    (SELECT src_sid,dst_sid,kind_id FROM hidden_edges UNION ALL SELECT src_sid,dst_sid,kind_id FROM delta.edges)
                UNION ALL SELECT src_sid,dst_sid,kind_id,0,certainty FROM hidden_edges
                    WHERE (src_sid,dst_sid,kind_id) NOT IN (SELECT src_sid,dst_sid,kind_id FROM delta.edges)
                UNION ALL SELECT src_sid,dst_sid,kind_id,hit_count,certainty FROM delta.edges;
            CREATE TEMP VIEW doc_links AS SELECT doc_file_id,line,raw_target,link_kind,resolved_file_id,resolved_sid,
                CASE WHEN resolved_sid IN (SELECT sid FROM masked_symbols) THEN 3
                    WHEN resolved_file_id IN (SELECT file_id FROM delta.tombstones) AND resolved_file_id NOT IN (SELECT file_id FROM delta.files)
                    THEN 2 ELSE status END AS status FROM main.doc_links WHERE doc_file_id NOT IN (SELECT file_id FROM delta.tombstones)
                UNION ALL SELECT * FROM delta.doc_links;
            CREATE TEMP VIEW generated_bodies AS SELECT * FROM main.generated_bodies UNION ALL SELECT * FROM delta.generated_bodies;
            CREATE TEMP VIEW meta AS SELECT * FROM main.meta WHERE key NOT IN ('snapshot_id','state_epoch','csr_tests','public_types','okf_roots')
                UNION ALL SELECT * FROM delta.meta WHERE key IN ('snapshot_id','state_epoch','okf_roots')
                UNION ALL SELECT 'public_types', json_group_array(value) FROM (
                    SELECT value FROM json_each((SELECT value FROM main.meta WHERE key='public_types'))
                    WHERE value NOT IN (SELECT sid FROM masked_symbols) AND value NOT IN (SELECT sid FROM delta.symbols)
                    UNION ALL SELECT value FROM json_each((SELECT value FROM delta.meta WHERE key='public_types')));
            PRAGMA query_only=ON;
            """);
        manifest = null;
        HasOverlay = true;
        Generation = Convert.ToInt64(Meta("state_epoch"));
    }

    internal static IndexStoreException BaseChanged() => new("WORKTREE_BASE_CHANGED", "The main snapshot changed. Sync this worktree.");

    internal IndexSnapshot MapSnapshot(string? path, CancellationToken token, bool queryOnly = false)
    {
        if (HasOverlay)
        {
            using var main = OpenSaved(IndexPath, (string)Meta("workspace_id"), token);
            var merged = main.MapSnapshot(path, token, queryOnly);
            if (merged.Graph.Generation != Generation || merged.Graph.SnapshotId != (string)Meta("snapshot_id"))
                throw BaseChanged();
            return merged;
        }
        var saved = ReadMap(queryOnly, token);
        if (path == null || !File.Exists(path)) return saved;
        using var reader = OpenSaved(path, saved.Graph.WorkspaceId, token);
        if (reader.OverlayBase() != saved.Graph.SnapshotId) throw BaseChanged();
        var added = reader.ReadMap(queryOnly, token);
        var masked = reader.Masked("main", token);
        var hidden = saved.Files.Where(f => masked.Contains(f.RelativePath)).Select(f => f.SourceId).ToHashSet();
        bool Live(HarnessLocation? location) => location == null || !hidden.Contains(location.SourceId);
        var retained = saved.Graph.SymbolOccurrences.Select(o =>
        {
            var parts = o.Declarations?.Where(Live).ToArray();
            return o with { Location = Live(o.Location) ? o.Location : parts?.FirstOrDefault(), Declarations = parts };
        }).ToDictionary(o => o.Id);
        var removed = saved.Graph.SymbolOccurrences.Where(o => (o.Location != null || o.Declarations?.Count > 0)
            && retained[o.Id] is { Location: null, Declarations: null or { Count: 0 } }).Select(o => o.Id).ToHashSet();
        var missing = saved.Graph.SymbolOccurrences.GroupBy(o => o.LogicalSymbolId).Where(g => g.All(o => removed.Contains(o.Id)))
            .Select(g => g.Key).ToHashSet();
        var nodes = added.Graph.Nodes.Where(n => n.Location != null)
            .Concat(saved.Graph.Nodes.Where(n => Live(n.Location) && !missing.Contains(n.Id)))
            .Concat(added.Graph.Nodes).DistinctBy(n => n.Id).ToDictionary(n => n.Id);
        var occurrences = retained.Values.Where(o => !removed.Contains(o.Id) && nodes.ContainsKey(o.LogicalSymbolId))
            .ToDictionary(o => o.Id);
        foreach (var current in added.Graph.SymbolOccurrences)
        {
            if (occurrences.TryGetValue(current.Id, out var prior))
            {
                if (current.Location == null) continue;
                occurrences[current.Id] = current with
                { Declarations = (current.Declarations ?? []).Concat(prior.Declarations ?? []).Distinct().ToArray() };
            }
            else occurrences.Add(current.Id,current);
        }
        return saved with
        {
            Graph = added.Graph with
            {
                Nodes = nodes.Values.ToArray(), SymbolOccurrences = occurrences.Values.ToArray(),
                Variants = added.Graph.Variants.Concat(saved.Graph.Variants).DistinctBy(v => v.Id).ToArray(),
                Edges = added.Graph.Edges.Concat(saved.Graph.Edges.Where(e => Live(e.Evidence)))
                    .Where(e => nodes.ContainsKey(e.SourceNodeId) && nodes.ContainsKey(e.TargetNodeId)
                        && (e.SourceOccurrenceId == null || occurrences.ContainsKey(e.SourceOccurrenceId))
                        && (e.TargetOccurrenceId == null || occurrences.ContainsKey(e.TargetOccurrenceId)))
                    .DistinctBy(e => e.Id).ToArray()
            },
            Files = saved.Files.Where(f => !masked.Contains(f.RelativePath)).Concat(added.Files).ToArray()
        };
    }

    private IndexSnapshot ReadMap(bool queryOnly, CancellationToken token)
    {
        var saved = queryOnly ? ReadSnapshot(false, false, token, queryOnly: true) : Snapshot(token);
        if (saved.Documents.Count == 0) return saved;
        using var command = Command("""
            SELECT src.node_id,dst.node_id FROM edges e
            JOIN exact_catalog src ON src.sid=e.src_sid JOIN exact_catalog dst ON dst.sid=e.dst_sid
            WHERE e.kind_id=27 AND e.site_file_id IN (SELECT file_id FROM files WHERE kind=3)
            """);
        using var rows = command.ExecuteReader();
        var documents = saved.Graph.Nodes.Where(n => n.Kind is HarnessNodeKind.Document or HarnessNodeKind.Section)
            .ToDictionary(n => n.Id);
        var links = new List<HarnessEdge>();
        while (ReadRow(rows, token))
        {
            var from = rows.GetString(0);
            var to = rows.GetString(1);
            if (!documents.TryGetValue(from, out var owner) || !documents.ContainsKey(to)) throw Invalid();
            links.Add(new($"links_doc:{from}:{to}", from, to, null, null, null, "links_doc",
                HarnessCertainty.Resolved, "SharpDeps.Index", owner.Location));
        }
        return links.Count == 0 ? saved : saved with { Graph = saved.Graph with { Edges = [.. saved.Graph.Edges, .. links] } };
    }
}
