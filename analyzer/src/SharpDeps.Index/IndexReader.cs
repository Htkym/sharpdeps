namespace SharpDeps.Index;

using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using SharpDeps.Analysis.Contracts.Harness;
using SharpDeps.Analysis.Core.Identity;

public sealed partial class IndexReader : IDisposable
{
    private readonly SqliteConnection connection;
    private readonly SqliteTransaction transaction;
    private IndexSnapshot? snapshot;
    private IReadOnlyList<IndexFile>? manifest;
    private bool disposed;
    private IndexReader(SqliteConnection connection, SqliteTransaction transaction, string path)
    {
        this.connection = connection;
        this.transaction = transaction;
        IndexPath = path;
        Generation = Convert.ToInt64(Meta("state_epoch"));
        if (Generation == 0) throw new IndexStoreException("INDEX_NO_SNAPSHOT", "No committed snapshot. Run 'sharpdeps sync'.");
    }

    public string IndexPath { get; }
    public int SchemaVersion => IndexDatabase.CurrentSchemaVersion;
    public long Generation { get; }
    public string ManifestHash => (string)Meta("manifest");
    public string? OptionsHash => (string)Meta("options_hash") is { Length: > 0 } hash ? hash : null;
    public int NodeCount => Convert.ToInt32(Meta("node_count"));
    public int EdgeCount => Convert.ToInt32(Meta("edge_count"));
    public IReadOnlyDictionary<string,long> ExternalInputs => SyncInputs.External((byte[])Meta("inputs"));
    internal IReadOnlyList<HarnessGraphDiagnostic> Diagnostics => Snapshot().Graph.Diagnostics ?? [];
    internal SQLitePCL.sqlite3 Handle => connection.Handle ?? throw new ObjectDisposedException(nameof(IndexReader));
    internal SqliteCommand Command(string sql, params (string Name, object? Value)[] args)
        => IndexDatabase.Command(connection, transaction, sql, args);
    internal object Meta(string key) => IndexDatabase.Scalar(connection, transaction, "SELECT value FROM meta WHERE key=$key", ("$key",key))
        ?? throw new IndexStoreException("INDEX_INVALID_SNAPSHOT", $"Missing {key}.");
    private T Unpack<T>(string key) => JsonSerializer.Deserialize<T>(IndexDatabase.Expand((byte[])Meta(key)))!;
    public (string Workspace, string Snapshot, long Generation, HarnessCoverage Coverage, string[] Variants, int Count) ReadSummary()
    {
        var variants = JsonSerializer.Deserialize<string[]>((string)Meta("variant_ids"))!;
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
        var connection = IndexDatabase.Open(path, true);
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
        return manifest ??= Array.AsReadOnly(SyncInputs.Manifest((byte[])Meta("manifest_files"), () => (byte[])Meta("manifest_documents")).ToArray());
    }

    public IndexSnapshot Snapshot(CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(disposed, this);
        return snapshot ??= ReadSnapshot(false, false, token);
    }

    internal IndexSnapshot ForCodeUpdate(CancellationToken token, string? project = null)
    {
        if (IndexDatabase.Scalar(connection, transaction, $"""
            SELECT count(*) FROM meta WHERE key IN ('markdown_unscoped','code_terms_recoverable') AND value='1'
                AND NOT EXISTS(SELECT 1 FROM meta WHERE key IN ('member_insertion','member_replacement'))
                AND (SELECT count(*) FROM meta WHERE key GLOB 'body:*') < {SourceDelta.MaxChanges}
                AND (SELECT coalesce(sum(length(value)),0) FROM meta WHERE key GLOB 'body:*') < 131072
            """) is not 2L)
            return ForUpdate(false, token);

        var header = ReadSourceHeader(token);
        var docs = DocumentPartition.Decode((byte[])Meta("markdown"), key => (byte[])Meta(key), token);
        if (docs.Graph.WorkspaceId != header.Graph.WorkspaceId || docs.Graph.SnapshotId != (string)Meta("markdown_snapshot_id")
            || docs.Graph.Generation > Generation || docs.Graph.Generation != Generation && ReadMap("rebound_sources") == null)
            throw Invalid();
        var prior = header with
        {
            Graph = header.Graph with
            {
                Nodes = header.Graph.Nodes.Concat(docs.Graph.Nodes).ToArray(), Markdown = docs.Graph.Markdown
            },
            DocumentGraph = docs.Graph, Documents = docs.Documents, SearchText = docs.SearchText,
            HasSourceDeltas = IndexDatabase.Scalar(connection, transaction, "SELECT 1 FROM meta WHERE key GLOB 'body:*'") != null,
            ReboundSources = ReadMap("rebound_sources")
        };
        return ReadSnapshot(true, false, token, selected: prior, project: project);
    }

    internal IndexSnapshot ForUpdate(bool markdownOnly, CancellationToken token)
        => ReadSnapshot(true, markdownOnly, token);

    private IndexSnapshot ReadSnapshot(bool forUpdate, bool markdownOnly, CancellationToken token, bool sourceOnly = false,
        IndexSnapshot? selected = null, string? project = null)
    {
        token.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(disposed,this);
        var saved = selected ?? (sourceOnly ? ReadSourceHeader(token) : ReadEvidence(forUpdate, markdownOnly, token));
        var projects = new List<IndexProject>();
        var remaining = IndexSnapshotValidator.MaximumInputTotalBytes;
        if (!markdownOnly || saved.DeferredCodeEdges is null)
        {
            const string fields = "SELECT name,path,tfm,csproj_hash,assets_hash,api_hash,build_cache_blob,pe_references FROM projects";
            using var command = Command(fields + (project == null ? " ORDER BY project_id" : " WHERE path=$path"));
            if (project != null) command.Parameters.AddWithValue("$path", project);
            using (var rows = command.ExecuteReader())
                while (ReadRow(rows,token))
                {
                    var bytes = IndexDatabase.Expand((byte[])rows[6],remaining);
                    remaining -= bytes.Length;
                    var references = IndexDatabase.Expand((byte[])rows[7], remaining);
                    remaining -= references.Length;
                    projects.Add(new(rows.GetString(0),rows.GetString(1),rows.GetString(2),(byte[])rows[3],(byte[])rows[4],
                        (byte[])rows[5],bytes) { References = JsonSerializer.Deserialize<IndexReference[]>(references) ?? throw Invalid() });
                }
        }
        var files = Files(token);
        var generated = new List<IndexGeneratedBody>();
        var packages = new List<IndexPackageBody>();
        foreach (var file in files.Where(f => !f.Deleted && f.Kind is IndexFileKinds.GeneratedSource or IndexFileKinds.PackageSource))
        {
            token.ThrowIfCancellationRequested();
            var body = StoredBody(Convert.FromHexString(file.ContentHash),file.ByteLength);
            if (file.Kind == IndexFileKinds.GeneratedSource) generated.Add(new(file.SourceId,body));
            else packages.Add(new(file.SourceId,body));
        }
        var graph = saved.Graph;
        saved = saved with { Files = files, Projects = projects, ExternalInputs = ExternalInputs,
            GeneratedBodies = generated.Count == 0 ? null : generated, PackageBodies = packages.Count == 0 ? null : packages };
        if (saved.Partition == null) IndexSnapshotValidator.Validate(saved,token);
        if (graph.Generation != Generation || graph.WorkspaceId != (string)Meta("workspace_id") ||
            graph.SnapshotId != (string)Meta("snapshot_id") || IndexStage.ComputeManifestHash(files) != ManifestHash) throw Invalid();
        if (forUpdate) return saved;
        return saved with
        {
            Graph = graph with
            {
                Nodes = graph.Nodes.ToList().AsReadOnly(), Edges = graph.Edges.ToList().AsReadOnly(),
                Variants = graph.Variants.ToList().AsReadOnly(), LegacyReferences = graph.LegacyReferences.ToList().AsReadOnly(),
                SymbolOccurrences = graph.SymbolOccurrences.Select(o => o with { Declarations = o.Declarations?.ToList().AsReadOnly() }).ToList().AsReadOnly(),
                Diagnostics = graph.Diagnostics?.ToList().AsReadOnly()
            },
            Files = files.ToList().AsReadOnly(), Aliases = saved.Aliases.ToList().AsReadOnly(),
            SearchText = saved.SearchText.ToList().AsReadOnly(),
            Documents = saved.Documents.Select(d => d with { Sections = d.Sections.ToList().AsReadOnly() }).ToList().AsReadOnly(),
            GeneratedBodies = saved.GeneratedBodies?.ToList().AsReadOnly(), PackageBodies = saved.PackageBodies?.ToList().AsReadOnly()
        };
    }

    internal string StoredBody(byte[] hash, long size)
    {
        var bytes = IndexDatabase.Scalar(connection,transaction,"SELECT body_compressed FROM generated_bodies WHERE content_hash=$hash",("$hash",hash));
        if (bytes is not byte[] compressed || size > IndexSnapshotValidator.MaximumInputFileBytes) throw Invalid();
        var body = IndexDatabase.Expand(compressed,size);
        if (!System.Security.Cryptography.SHA256.HashData(body).AsSpan().SequenceEqual(hash)) throw Invalid();
        return Encoding.UTF8.GetString(body);
    }

    private static IndexStoreException Invalid() => new("INDEX_INVALID_SNAPSHOT","Saved evidence does not match the index.");

    public IReadOnlyList<IndexSearchHit> Search(string term, int limit = 100, CancellationToken token = default)
    {
        ObjectDisposedException.ThrowIf(disposed,this);
        token.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(term) || term.Length > 128 || term.Any(char.IsControl) || limit is < 1 or > 500)
            throw new ArgumentException("Search requires a short literal term and 1..500 results.");
        var query = SearchTokenizer.Match(term);
        if (query.Length == 0) return [];
        using var progress = new ReadCancellation(connection,token);
        var ids = IndexDatabase.SymbolIds(connection,transaction,out _).ToDictionary(k => k.Value, k => k.Key);
        var results = new List<IndexSearchHit>();
        using var command = Command("""
            SELECT rowid,bm25(search_fts,0,0,0,10,1) FROM search_fts WHERE search_fts MATCH $query
            ORDER BY 2,rowid LIMIT $limit
            """, ("$query",query), ("$limit",limit));
        try
        {
            using var rows = command.ExecuteReader();
            while (ReadRow(rows,token)) results.Add(new(ids[rows.GetInt32(0)],rows.GetDouble(1),"fts5-unicode61"));
            return results;
        }
        catch (SqliteException e) when (token.IsCancellationRequested && e.SqliteErrorCode == SQLitePCL.raw.SQLITE_INTERRUPT)
        { throw new OperationCanceledException("Saved index search was cancelled.",e,token); }
    }
    private static bool ReadRow(SqliteDataReader rows,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var result=rows.Read();
        token.ThrowIfCancellationRequested();
        return result;
    }
    private sealed class ReadCancellation : IDisposable
    {
        private readonly SQLitePCL.sqlite3? handle;
        public ReadCancellation(SqliteConnection connection,CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if(!token.CanBeCanceled)return;
            handle=connection.Handle!;
            SQLitePCL.raw.sqlite3_progress_handler(handle,1000,static state=>((CancellationToken)state).IsCancellationRequested?1:0,token);
        }
        public void Dispose()
        {
            if(handle is not null)SQLitePCL.raw.sqlite3_progress_handler(handle,0,null!,null!);
        }
    }
    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        try { transaction.Dispose(); } finally { connection.Dispose(); }
    }
}
