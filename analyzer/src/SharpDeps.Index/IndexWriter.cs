namespace SharpDeps.Index;

using SharpDeps.Analysis.Core.Diagnostics;

using System.Diagnostics;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using SharpDeps.Analysis.Contracts.Harness;
using SharpDeps.Analysis.Core.Identity;

/// <summary>Acquire before extraction. One lease covers analysis, staging and commit; never delete its lock file.</summary>
public sealed class IndexWriter : IDisposable
{
    private readonly FileStream lease;
    private readonly SqliteConnection connection;
    private readonly int schemaVersion;
    private readonly object gate = new();
    private bool disposed;
    private bool published;
    private IndexWriter(string root, string path, Guid workspace, FileStream lease, SqliteConnection connection, int schemaVersion)
    { CanonicalRoot=root;IndexPath=path;WorkspaceUuid=workspace;this.lease=lease;this.connection=connection;this.schemaVersion=schemaVersion; }
    public string CanonicalRoot { get; }
    public string IndexPath { get; }
    public Guid WorkspaceUuid { get; }
    public int SchemaVersion => schemaVersion;
    internal Action? BeforePublish { get; set; }

    public static IndexWriter Open(string canonicalRoot, string indexPath, Guid workspaceUuid, bool isTrusted)
    {
        RequireTrust(isTrusted);
        var workspace=HarnessIdentity.WorkspaceId(workspaceUuid);
        var root=Path.TrimEndingDirectorySeparator(IndexPaths.Absolute(canonicalRoot));
        if (!Directory.Exists(root)) throw new IndexStoreException("INDEX_INVALID_PATH", "The workspace directory must exist.");
        var path=IndexPaths.Absolute(indexPath); var directory=Path.GetDirectoryName(path)!;
        if (!Directory.Exists(directory))
        { Directory.CreateDirectory(directory); if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(directory,UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute); }
        IndexPaths.RejectLinks(path + ".writer.lock");
        FileStream lease;
        try { lease=new FileStream(path+".writer.lock",FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None); }
        catch (IOException error) { throw new IndexStoreException("INDEX_BUSY", "Another storage owner holds this index lease.",error); }
        SqliteConnection? connection=null;
        try
        {
            using var process=Process.GetCurrentProcess();
            var existing=File.Exists(path);
            var schemaVersion=existing ? IndexDatabase.InspectHeader(path) : IndexDatabase.CurrentSchemaVersion;
            var owner=new IndexWriterOwner(Environment.ProcessId,process.StartTime.ToUniversalTime().ToString("o"),root,path,schemaVersion);
            lease.SetLength(0); JsonSerializer.Serialize(lease,owner,IndexStage.Json);lease.Flush(true);
            if (existing)
            {
                using var probe=IndexDatabase.Open(path,readOnly:true);
                schemaVersion=IndexDatabase.CheckMetadata(probe,null,workspace);
            }
            connection=IndexDatabase.Open(path,readOnly:false);
            if (existing) schemaVersion=IndexDatabase.CheckMetadata(connection,null,workspace);
            if (!string.Equals((string?)IndexDatabase.Scalar(connection,null,"PRAGMA journal_mode=WAL;"),"wal",StringComparison.OrdinalIgnoreCase))
                throw new IndexStoreException("INDEX_WAL_UNAVAILABLE", "This index requires WAL mode on a local filesystem.");
            IndexDatabase.Execute(connection,null,"PRAGMA synchronous=NORMAL; PRAGMA busy_timeout=5000; PRAGMA journal_size_limit=0; PRAGMA cache_size=-65536;");
            if (!existing) IndexDatabase.Create(connection,workspace,schemaVersion);
            if (!OperatingSystem.IsWindows())
                foreach (var file in new[]{path,path+"-wal",path+"-shm",path+".writer.lock"})
                    if (File.Exists(file)) File.SetUnixFileMode(file,UnixFileMode.UserRead|UnixFileMode.UserWrite);
            return new IndexWriter(root,path,workspaceUuid,lease,connection,schemaVersion);
        }
        catch { connection?.Dispose();lease.Dispose();throw; }
    }

    public void Commit(IndexStage stage, CancellationToken cancellationToken=default, Action? verifySelection=null)
    {
        ArgumentNullException.ThrowIfNull(stage);
        WriteFull(stage.Materialize(), cancellationToken, verifySelection);
    }

    public void WriteFull(IndexSnapshot snapshot, CancellationToken token = default, Action? verifySelection = null)
        => Publish(snapshot, null, token, verifySelection);

    public void ApplyDelta(DeltaPatch patch, CancellationToken token = default, Action? verifySelection = null)
        => Publish(patch.Snapshot, patch.ChangedPaths.ToHashSet(StringComparer.Ordinal), token, verifySelection, patch.Previous);

    private void Publish(IndexSnapshot snapshot, HashSet<string>? changed, CancellationToken cancellationToken, Action? verifySelection,
        IndexSnapshot? previous = null)
    {
        if (!Monitor.TryEnter(gate)) throw new IndexStoreException("INDEX_BUSY", "This writer already has an operation in progress.");
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            var graph = snapshot.Graph;
            IndexSnapshotValidator.Validate(snapshot, cancellationToken);
            var storedBodies=snapshot.StoredGeneratedBodies.Select(body=>(body.SourceId,body.Body))
                .Concat(snapshot.StoredPackageBodies.Select(body=>(body.SourceId,body.Body)))
                .ToDictionary(body=>body.SourceId,body=>body.Body,StringComparer.Ordinal);
            if (graph.WorkspaceId!=HarnessIdentity.WorkspaceId(WorkspaceUuid))
                throw new IndexStoreException("INDEX_WORKSPACE_MISMATCH", "Staging belongs to a different workspace.");
            var sourceLines = new Dictionary<string, int[]>(StringComparer.Ordinal);
            using (PhaseMetrics.Measure("writer.verify-before-transaction"))
                IndexPaths.VerifyInputs(CanonicalRoot,snapshot.Files,cancellationToken,storedBodies,
                    (id,text) => sourceLines[id] = GraphProjection.LineStarts(text));
            using var transaction=connection.BeginTransaction();
            var encoding = Task.Run(() => SavedEvidence.Encode(snapshot, cancellationToken), cancellationToken);
            var statements = new Dictionary<string, SqliteCommand>(StringComparer.Ordinal);
            try
            {
                var prior = Convert.ToInt64(Scalar("SELECT value FROM meta WHERE key='state_epoch'"));
                if (graph.Generation <= prior || changed != null && graph.Generation != prior + 1)
                    throw new IndexStoreException("INDEX_GENERATION_CONFLICT", "The new snapshot must advance the current epoch.");
                var previousIds = changed is null ? null : JsonSerializer.Deserialize<Dictionary<string,int>>(
                    IndexDatabase.Expand((byte[])Scalar("SELECT value FROM meta WHERE key='symbol_ids'")!));
                var contentless = Scalar("SELECT value FROM meta WHERE key='fts_storage'") is "contentless";
                if (previous != null && (previous.Graph.Generation != prior || previous.Graph.SnapshotId != (string?)Scalar("SELECT value FROM meta WHERE key='snapshot_id'")))
                    throw new IndexStoreException("INDEX_GENERATION_CONFLICT", "The previous snapshot no longer matches the index.");
                var previousSearch = previous?.SearchText;
                if (changed != null && contentless && previousSearch == null)
                    previousSearch = SavedEvidence.Decode((byte[])Scalar("SELECT value FROM meta WHERE key='evidence'")!, cancellationToken).SearchText;
                var oldTerms = contentless ? previousSearch?.ToDictionary(t => t.NodeId) : null;
                GraphProjection.Write(snapshot, CanonicalRoot, sourceLines, Execute, changed, previousIds, cancellationToken,
                    contentless, RemoveTerms, ReferenceEquals(previous?.Projects, snapshot.Projects));

                bool RemoveTerms(string nodeId, int sid, (string Title, string Body)? nextTerms)
                {
                    if (!contentless)
                    {
                        Execute("DELETE FROM search_fts WHERE rowid=$sid", ("$sid", sid));
                        return true;
                    }
                    using var command = IndexDatabase.Command(connection, transaction,
                        "SELECT name, full_name, path FROM symbols JOIN files USING(file_id) WHERE sid=$sid", ("$sid", sid));
                    using var row = command.ExecuteReader();
                    if (!row.Read()) throw new IndexStoreException("INDEX_INVALID_SNAPSHOT", "Missing prior symbol.");
                    var terms = GraphProjection.Terms(row.GetString(0), row.GetString(1), row.GetString(2), oldTerms!.GetValueOrDefault(nodeId));
                    if (nextTerms == terms) return false;
                    row.Close();
                    Execute("INSERT INTO search_fts(search_fts,rowid,title_tokens,body_tokens) VALUES('delete',$sid,$title,$body)",
                        ("$sid", sid), ("$title", terms.Title), ("$body", terms.Body));
                    return true;
                }
                var variants = graph.Variants.Select(v => v.Id).Order(StringComparer.Ordinal).ToArray();
                Meta("workspace_root", CanonicalRoot);
                Meta("updated_utc", DateTimeOffset.UtcNow.ToString("o"));
                Meta("state_epoch", graph.Generation);
                Meta("snapshot_id", graph.SnapshotId);
                Meta("manifest", IndexStage.ComputeManifestHash(snapshot.Files));
                Meta("coverage", (int)graph.Coverage);
                Meta("variant_ids", JsonSerializer.Serialize(variants));
                Meta("node_count", graph.Nodes.Count);
                Meta("edge_count", graph.Edges.Count);
                Meta("options_hash", snapshot.OptionsHash ?? "");
                Meta("inputs", IndexDatabase.Compress(JsonSerializer.SerializeToUtf8Bytes(snapshot.ExternalInputs)));
                Meta("manifest_files", IndexDatabase.Compress(JsonSerializer.SerializeToUtf8Bytes(snapshot.Files)));
                Meta("evidence", encoding.GetAwaiter().GetResult());
                BeforePublish?.Invoke();
                verifySelection?.Invoke();
                IndexPaths.VerifyInputs(CanonicalRoot, snapshot.Files, cancellationToken, storedBodies);
                cancellationToken.ThrowIfCancellationRequested();
                if (Convert.ToInt64(Scalar("PRAGMA freelist_count")) * 20 > Convert.ToInt64(Scalar("PRAGMA page_count")))
                    Execute("PRAGMA incremental_vacuum");
                transaction.Commit();
                published = true;

                object? Scalar(string sql) => IndexDatabase.Scalar(connection, transaction, sql);
                void Meta(string key, object value) => Execute("INSERT OR REPLACE INTO meta VALUES($key,$value)", ("$key",key), ("$value",value));
                void Execute(string sql, params (string Name, object? Value)[] values)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!statements.TryGetValue(sql, out var command))
                    {
                        command = IndexDatabase.Command(connection, transaction, sql, values);
                        statements.Add(sql, command);
                    }
                    else
                        for (var i = 0; i < values.Length; i++) command.Parameters[i].Value = values[i].Value ?? DBNull.Value;
                    command.ExecuteNonQuery();
                }
            }
            finally
            {
                foreach (var command in statements.Values) command.Dispose();
                encoding.GetAwaiter().GetResult();
            }
        }
        catch (SqliteException error) { throw new IndexStoreException(error.SqliteErrorCode is 5 or 6 ? "INDEX_BUSY" : "INDEX_WRITE_FAILED", "The staged index transaction was not published.",error); }
        finally { Monitor.Exit(gate); }
    }

    public void BackupTo(string destination, bool isTrusted)
    {
        RequireTrust(isTrusted);
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed,this);
            var path=IndexPaths.Absolute(destination);
            IndexPaths.RejectLinks(path+".writer.lock");
            if (File.Exists(path)) throw new IndexStoreException("INDEX_BACKUP_EXISTS", "Backups never overwrite an existing index.");
            using var targetLease=new FileStream(path+".writer.lock",FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None);
            if (File.Exists(path)) throw new IndexStoreException("INDEX_BACKUP_EXISTS", "The backup destination now exists.");
            using var target=IndexDatabase.Open(path,readOnly:false);
            connection.BackupDatabase(target);
            IndexDatabase.Execute(target,null,"PRAGMA journal_mode=WAL;");
            if (!OperatingSystem.IsWindows())
                foreach(var file in new[]{path,path+"-wal",path+"-shm",path+".writer.lock"})
                    if(File.Exists(file)) File.SetUnixFileMode(file,UnixFileMode.UserRead|UnixFileMode.UserWrite);
        }
    }
    private static void RequireTrust(bool trusted)
    { if(!HarnessTrustPolicy.Allows(HarnessOperation.WriteStore,trusted)) throw new IndexStoreException("INDEX_UNTRUSTED", "Storage writes require workspace trust."); }
    public void Dispose()
    {
        lock(gate)
        {
            if(disposed)return;disposed=true;
            try
            {
                if (published && connection.Handle is { } database &&
                    SQLitePCL.raw.sqlite3_busy_timeout(database, 0) == SQLitePCL.raw.SQLITE_OK)
                {
                    // A pinned reader retains its WAL. The committed generation is already durable.
                    _ = SQLitePCL.raw.sqlite3_wal_checkpoint_v2(database, "main", SQLitePCL.raw.SQLITE_CHECKPOINT_TRUNCATE, out _, out _);
                }
            }
            finally { try { connection.Dispose(); } finally { lease.Dispose(); } }
        }
    }
}
