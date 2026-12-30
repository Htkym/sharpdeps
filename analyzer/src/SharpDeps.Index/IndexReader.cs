namespace SharpDeps.Index;

public sealed partial class IndexReader : IDisposable
{
    private readonly SqliteConnection connection;
    private readonly SqliteTransaction transaction;
    private IndexSnapshot? snapshot;
    private IReadOnlyList<IndexFile>? manifest;
    private bool disposed;
    private readonly bool leaveOpen;
    internal IndexReader(SqliteConnection connection, SqliteTransaction transaction, string path, bool leaveOpen = false, bool attached = false)
    {
        this.connection = connection;
        this.transaction = transaction;
        this.leaveOpen = leaveOpen;
        IndexPath = path;
        HasOverlay = attached;
        var state = attached ? Scalar("SELECT value FROM delta.meta WHERE key='state_epoch'") : Meta("state_epoch");
        if (state is not string epoch || !long.TryParse(epoch, System.Globalization.CultureInfo.InvariantCulture, out var generation)
            || generation < 0) throw Invalid();
        Generation = generation;
        if (Generation == 0) throw new IndexStoreException("INDEX_NO_SNAPSHOT", "No committed snapshot. Run 'sharpdeps sync'.");
    }

    public string IndexPath { get; }
    public int SchemaVersion => IndexDatabase.CurrentSchemaVersion;
    public long Generation { get; private set; }
    public string ManifestHash => (string)Meta("manifest");
    public string? OptionsHash => (string)Meta("options_hash") is { Length: > 0 } hash ? hash : null;
    internal bool RequiresMarkdownUpgrade => Scalar("""
        SELECT 1 WHERE (SELECT count(*) FROM meta WHERE key IN ('markdown_contract','okf_roots'))<>2
        AND EXISTS (SELECT 1 FROM files WHERE kind=3)
        """) != null;
    internal string[] BundleRoots => OptionalMeta("okf_roots") is string data
        ? JsonSerializer.Deserialize(data, IndexJson.Default.StringArray) ?? throw Invalid() : [];
    internal string? TrackedKey => OptionalMeta("tracked_inputs") as string;
    public int NodeCount => Count("node_count", "symbols");
    public int EdgeCount => Count("edge_count", "edges");
    public IReadOnlyDictionary<string,long> ExternalInputs => SyncInputs.External(this);
    internal SqliteCommand Command(string sql, params (string Name, object? Value)[] args)
        => IndexDatabase.Command(connection, transaction, sql, args);
    private object? Scalar(string sql, params (string Name,object? Value)[] args)
        => IndexDatabase.Scalar(connection, transaction, sql, args);
    internal string? CatalogNode(int sid) => Scalar("SELECT node_id FROM exact_catalog WHERE sid=$sid", ("$sid",sid)) as string;

    private object? OptionalMeta(string key) => Scalar("SELECT value FROM meta WHERE key=$key", ("$key",key));
    internal object Meta(string key) => OptionalMeta(key) ?? throw InvalidSnapshot($"Missing {key}.");
    public (string Workspace, string Snapshot, long Generation, HarnessCoverage Coverage, string[] Variants, int Count) ReadSummary()
    {
        var variants = JsonSerializer.Deserialize((string)Meta("variant_ids"), IndexJson.Default.StringArray)!;
        return ((string)Meta("workspace_id"), (string)Meta("snapshot_id"), Generation, (HarnessCoverage)Convert.ToInt32(Meta("coverage")), variants.Take(64).ToArray(), variants.Length);
    }

    public static IndexReader Open(string indexPath, Guid workspaceUuid, CancellationToken token = default)
        => OpenSaved(indexPath, HarnessIdentity.WorkspaceId(workspaceUuid), token);

    internal static IndexReader OpenSaved(string indexPath, string? workspace, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var path = IndexPaths.Absolute(indexPath);
        if (!File.Exists(path)) throw new IndexStoreException("INDEX_NOT_FOUND", "No local index. Run 'sharpdeps sync'.");
        IndexDatabase.InspectHeader(path);
        var connection = IndexDatabase.Open(path, SqliteOpenMode.ReadOnly);
        try
        {
            var transaction = connection.BeginTransaction(deferred:true);
            IndexDatabase.CheckMetadata(connection, transaction, workspace);
            return new(connection, transaction, path);
        }
        catch { connection.Dispose(); throw; }
    }

    public IReadOnlyList<IndexFile> Files(CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(disposed, this);
        return manifest ??= Array.AsReadOnly(MergedFiles(token));
    }

    public IndexSnapshot Snapshot(CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(disposed, this);
        return snapshot ??= ReadSnapshot(false, false, token);
    }

    internal IndexSnapshot ForCodeUpdate(CancellationToken token)
    {
        if (Scalar("""
            SELECT count(*) FROM meta WHERE key IN ('markdown_unscoped','code_terms_recoverable') AND value='1'
            """) is not 2L)
            return ForUpdate(false, token);

        var (header, docs) = ReadPartitions(token);
        var prior = header with
        {
            Graph = header.Graph with
            {
                Nodes = header.Graph.Nodes.Concat(docs.Graph.Nodes).ToArray(), Markdown = docs.Graph.Markdown
            },
            DocumentGraph = docs.Graph, Documents = docs.Documents, SearchText = docs.SearchText
        };
        return ReadSnapshot(true, false, token, selected: prior);
    }

    internal IndexSnapshot ForUpdate(bool markdownOnly, CancellationToken token)
        => ReadSnapshot(true, markdownOnly, token);

    private IndexSnapshot ReadSnapshot(bool forUpdate, bool markdownOnly, CancellationToken token, bool sourceOnly = false,
        IndexSnapshot? selected = null, bool queryOnly = false)
    {
        token.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(disposed,this);
        var saved = selected ?? (sourceOnly ? ReadSourceHeader(token) : ReadEvidence(forUpdate, markdownOnly || queryOnly, token));
        var loadCode = !queryOnly && (!markdownOnly || saved.DeferredCodeEdges is null);
        var projects = loadCode ? ReadProjects(token) : [];
        var files = Files(token);
        var generated = new List<IndexGeneratedBody>();
        var packages = new List<IndexPackageBody>();
        foreach (var file in files.Where(f => !f.Deleted && f.IsStored))
        {
            token.ThrowIfCancellationRequested();
            var body = StoredBody(Convert.FromHexString(file.ContentHash),file.ByteLength);
            if (file.Kind == IndexFileKinds.GeneratedSource) generated.Add(new(file.SourceId,body));
            else packages.Add(new(file.SourceId,body));
        }
        var graph = saved.Graph;
        saved = saved with { Files = files, Projects = projects, ExternalInputs = queryOnly ? saved.ExternalInputs : ExternalInputs,
            BundleRoots = BundleRoots,
            CallerHints = loadCode && !HasOverlay ? OptionalMeta("caller_hints") as byte[] : null,
            GeneratedBodies = generated.Count == 0 ? null : generated.AsReadOnly(),
            PackageBodies = packages.Count == 0 ? null : packages.AsReadOnly() };
        if (saved.Partition == null) IndexSnapshotValidator.Validate(saved,token);
        if (graph.Generation != Generation || graph.WorkspaceId != (string)Meta("workspace_id") ||
            graph.SnapshotId != (string)Meta("snapshot_id") || SyncInputs.ComputeManifestHash(files) != ManifestHash) throw Invalid();
        if (forUpdate || queryOnly) return saved;
        return saved with
        {
            Graph = graph with
            {
                Nodes = Freeze(graph.Nodes), Edges = Freeze(graph.Edges),
                Variants = Freeze(graph.Variants),
                SymbolOccurrences = Freeze(graph.SymbolOccurrences.Select(o => o with { Declarations = o.Declarations?.ToList().AsReadOnly() })),
                Diagnostics = graph.Diagnostics?.ToList().AsReadOnly()
            },
            SearchText = Freeze(saved.SearchText),
            Documents = Freeze(saved.Documents.Select(d => d with { Sections = Freeze(d.Sections) }))
        };

        static IReadOnlyList<T> Freeze<T>(IEnumerable<T> items) => Array.AsReadOnly(items as T[] ?? items.ToArray());
    }

    internal List<IndexProject> ReadProjects(CancellationToken token, string? path = null)
    {
        const string fields = "SELECT name,path,tfm,csproj_hash,assets_hash,api_hash,build_cache_blob,pe_references FROM projects";
        using var command = Command(fields + (path == null ? " ORDER BY project_id" : " WHERE path=$path"));
        if (path != null) command.Parameters.AddWithValue("$path",path);
        using var rows = command.ExecuteReader();
        var projects = new List<IndexProject>();
        var remaining = MaximumInputTotalBytes;
        while (ReadRow(rows,token))
        {
            var bytes = IndexDatabase.Expand((byte[])rows[6],remaining);
            remaining -= bytes.Length;
            var references = IndexDatabase.Expand((byte[])rows[7], remaining);
            remaining -= references.Length;
            projects.Add(new(rows.GetString(0),rows.GetString(1),rows.GetString(2),(byte[])rows[3],(byte[])rows[4],
                (byte[])rows[5],bytes) { References = IndexJson.Read<IndexReference[]>(references) ?? throw Invalid() });
        }
        return projects;
    }

    internal string StoredBody(byte[] hash, long size)
        => Encoding.UTF8.GetString(IndexDatabase.VerifiedBody(connection, transaction, hash, size));

    private static IndexStoreException Invalid() => InvalidSnapshot("Saved evidence does not match the index.");

    public IReadOnlyList<IndexSearchHit> Search(string term, int limit = 100, CancellationToken token = default)
    {
        ObjectDisposedException.ThrowIf(disposed,this);
        token.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(term) || term.Length > 128 || ContainsControlCharacters(term) || limit is < 1 or > 500)
            throw new ArgumentException("Search requires a short literal term and 1..500 results.");
        var query = SearchTokenizer.Match(term);
        if (query.Length == 0) return [];
        var results = new List<IndexSearchHit>();
        using var command = Command("""
            SELECT c.node_id,bm25(search_fts,0,0,0,10,1) FROM search_fts
            JOIN exact_catalog c ON c.sid=search_fts.rowid WHERE search_fts MATCH $query
            ORDER BY 2,search_fts.rowid LIMIT $limit
            """, ("$query",query), ("$limit",limit));
        var handle = token.CanBeCanceled ? connection.Handle : null;
        if (handle != null)
            SQLitePCL.raw.sqlite3_progress_handler(handle,1000,static state => ((CancellationToken)state).IsCancellationRequested ? 1 : 0, token);
        try
        {
            token.ThrowIfCancellationRequested();
            using var rows = command.ExecuteReader();
            while (ReadRow(rows,token)) results.Add(new(rows.GetString(0),rows.GetDouble(1),"fts5-unicode61"));
            return results;
        }
        catch (SqliteException e) when (token.IsCancellationRequested && e.SqliteErrorCode == SQLitePCL.raw.SQLITE_INTERRUPT)
        { throw new OperationCanceledException("Saved index search was cancelled.",e,token); }
        finally { if (handle != null) SQLitePCL.raw.sqlite3_progress_handler(handle,0,null!,null!); }
    }
    private static bool ReadRow(SqliteDataReader rows,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var result=rows.Read();
        token.ThrowIfCancellationRequested();
        return result;
    }
    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        try { transaction.Dispose(); } finally { if (!leaveOpen) connection.Dispose(); }
    }
}
