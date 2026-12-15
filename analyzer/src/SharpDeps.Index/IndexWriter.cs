namespace SharpDeps.Index;

using SharpDeps.Analysis.Core.Diagnostics;

using System.Diagnostics;
using Microsoft.Win32.SafeHandles;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using SQLitePCL;
using SharpDeps.Analysis.Contracts.Harness;
using SharpDeps.Analysis.Core.Identity;

/// <summary>Acquire before extraction. One lease covers analysis, staging and commit; never delete its lock file.</summary>
public sealed partial class IndexWriter : IDisposable
{
    private readonly FileStream lease;
    private SqliteConnection? opened;
    private SqliteConnection connection => opened ??= Connect(IndexPath, HarnessIdentity.WorkspaceId(WorkspaceUuid), true, schemaVersion);
    private readonly int schemaVersion;
    private readonly object gate = new();
    private bool disposed;
    private bool published;
    private bool Created { get; init; }
    internal bool CanReadSnapshot => !Created || published;
    private IndexWriter(string root, string path, Guid workspace, FileStream lease, SqliteConnection? connection, int schemaVersion)
    { CanonicalRoot=root;IndexPath=path;WorkspaceUuid=workspace;this.lease=lease;opened=connection;this.schemaVersion=schemaVersion; }
    public string CanonicalRoot { get; }
    public string IndexPath { get; }
    public Guid WorkspaceUuid { get; }
    public int SchemaVersion => schemaVersion;
    internal string LeaseStartUtc { get; private init; } = "";
    internal Action? BeforePublish { get; set; }

    public static IndexWriter Open(string canonicalRoot, string indexPath, Guid workspaceUuid, bool isTrusted)
        => OpenCore(canonicalRoot, indexPath, workspaceUuid, isTrusted, false);

    internal static IndexWriter OpenForMarkdown(string canonicalRoot, string indexPath, Guid workspaceUuid, bool isTrusted)
        => OpenCore(canonicalRoot, indexPath, workspaceUuid, isTrusted, true);

    internal static IndexWriter OpenWatch(string root, string indexPath, Guid workspaceUuid, Guid key, bool worker, bool resume = false)
    {
        if (!OperatingSystem.IsWindows() || key == Guid.Empty) throw new InvalidOperationException();
        var proof = System.Security.Cryptography.SHA256.HashData(key.ToByteArray());
        return OpenCore(root, indexPath, workspaceUuid, true, !worker || resume, proof, worker);
    }

    internal static IndexWriter OpenInheritedWatch(string root, string path, Guid workspaceUuid, Guid key,
        SafeFileHandle inherited, int parent, bool resume)
    {
        if (!OperatingSystem.IsLinux() || key == Guid.Empty) throw new InvalidOperationException();
        var proof = System.Security.Cryptography.SHA256.HashData(key.ToByteArray());
        return OpenCore(root, path, workspaceUuid, true, resume, proof, resume, inherited, parent);
    }

    private static IndexWriter OpenCore(string canonicalRoot, string indexPath, Guid workspaceUuid, bool isTrusted, bool defer,
        byte[]? proof = null, bool worker = false, SafeFileHandle? inherited = null, int parent = 0)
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
        try
        {
            var file = path + ".writer.lock";
            lease = inherited != null ? new FileStream(inherited, FileAccess.ReadWrite) { Position = 0 }
                : proof == null ? new(file, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None)
                : worker ? new(file, FileMode.Open, FileAccess.Read, FileShare.Write)
                : new(file, FileMode.OpenOrCreate, FileAccess.Write, FileShare.Read);
        }
        catch (IOException error) { throw new IndexStoreException("INDEX_BUSY", "Another storage owner holds this index lease.",error); }
        try
        {
            string started;
            var existing=File.Exists(path);
            var schemaVersion=existing ? IndexDatabase.InspectHeader(path) : IndexDatabase.CurrentSchemaVersion;
            if (worker)
            {
                if (lease.Length is < 2 or > 8192) throw new IndexStoreException("INDEX_BUSY", "Invalid reservation.");
                using var record = JsonDocument.Parse(lease);
                if (!record.RootElement.TryGetProperty("watch", out var claim) ||
                    !claim.GetBytesFromBase64().AsSpan().SequenceEqual(proof) ||
                    !record.RootElement.TryGetProperty("processStartUtc", out var stamp) || !stamp.TryGetDateTime(out var utc) ||
                    parent != 0 && (!record.RootElement.TryGetProperty("processId", out var owner) || owner.GetInt32() != parent))
                    throw new IndexStoreException("INDEX_BUSY", "Watch ownership changed.");
                started = utc.ToUniversalTime().ToString("o");
            }
            else
            {
                using var process = parent == 0 ? Process.GetCurrentProcess() : Process.GetProcessById(parent);
                started = process.StartTime.ToUniversalTime().ToString("o");
                lease.SetLength(0);
                using (var json = new Utf8JsonWriter(lease))
                {
                    json.WriteStartObject();
                    json.WriteNumber("processId", process.Id);
                    json.WriteString("processStartUtc", started);
                    json.WriteString("canonicalRoot", root);
                    json.WriteString("indexPath", path);
                    json.WriteNumber("schemaVersion", schemaVersion);
                    if (proof != null) json.WriteBase64String("watch", proof);
                    json.WriteEndObject();
                }
                lease.Flush();
            }
            var connection = defer && (existing || proof != null && !worker) ? null : Connect(path, workspace, existing, schemaVersion);
            return new IndexWriter(root,path,workspaceUuid,lease,connection,schemaVersion) { Created = !existing, LeaseStartUtc = started };
        }
        catch { lease.Dispose();throw; }
    }

    private static SqliteConnection Connect(string path, string workspace, bool existing, int schemaVersion)
    {
        SqliteConnection? connection = null;
        try
        {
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
            if (!existing)
            {
                IndexDatabase.Execute(connection, null, "PRAGMA wal_autocheckpoint=8192;");
                IndexDatabase.Create(connection,workspace,schemaVersion);
            }
            if (!OperatingSystem.IsWindows())
                foreach (var file in new[]{path,path+"-wal",path+"-shm",path+".writer.lock"})
                    if (File.Exists(file)) File.SetUnixFileMode(file,UnixFileMode.UserRead|UnixFileMode.UserWrite);
            return connection;
        }
        catch { connection?.Dispose();throw; }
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
            if (snapshot.Partition != null)
                throw new IndexStoreException("INDEX_INVALID_SNAPSHOT", "A single document requires a document update.");
            var graph = snapshot.Graph;
            IndexValidationLookups lookups;
            using (PhaseMetrics.Measure("writer.validate"))
                lookups = IndexSnapshotValidator.ValidateWithLookups(snapshot, cancellationToken);
            var storedBodies=snapshot.StoredGeneratedBodies.Select(body=>(body.SourceId,body.Body))
                .Concat(snapshot.StoredPackageBodies.Select(body=>(body.SourceId,body.Body)))
                .ToDictionary(body=>body.SourceId,body=>body.Body,StringComparer.Ordinal);
            if (graph.WorkspaceId!=HarnessIdentity.WorkspaceId(WorkspaceUuid))
                throw new IndexStoreException("INDEX_WORKSPACE_MISMATCH", "Staging belongs to a different workspace.");
            var markdownOnly = snapshot.DeferredCodeEdges.HasValue && !snapshot.ContentOnly;
            if (markdownOnly && (changed == null || previous == null || previous.DeferredCodeEdges != snapshot.DeferredCodeEdges ||
                previous.OmittedCodeNodes != snapshot.OmittedCodeNodes || previous.DeferredSearchLength != snapshot.DeferredSearchLength || !ReferenceEquals(previous.Projects, snapshot.Projects)))
                throw new IndexStoreException("INDEX_INVALID_SNAPSHOT", "A partial update requires the same semantic snapshot.");
            if (snapshot.ContentOnly && (changed == null || previous == null || previous.SourceLayouts == null ||
                previous.DeferredCodeEdges + (snapshot.SourceDelta?.EdgeChange ?? 0) != snapshot.DeferredCodeEdges || !previous.Projects.Select(p => p.Path)
                    .SequenceEqual(snapshot.Projects.Select(p => p.Path))))
                throw new IndexStoreException("INDEX_INVALID_SNAPSHOT", "A content update requires matching project identities.");
            var addedNodes = snapshot.Insertion?.NodeChange ?? snapshot.SourceDelta?.NodeChange ?? 0;
            if (snapshot.DeferredNodeCount.HasValue && (!snapshot.ContentOnly ||
                previous!.DeferredNodeCount + addedNodes != snapshot.DeferredNodeCount || snapshot.TotalNodes < graph.Nodes.Count))
                throw new IndexStoreException("INDEX_INVALID_SNAPSHOT", "A source edit must retain the existing graph.");
            var verified = snapshot.ContentOnly ? snapshot.Files.Where(f => changed!.Contains(f.RelativePath)).ToArray()
                : markdownOnly ? snapshot.Files.Where(f => f.Kind == "markdown").ToArray() : snapshot.Files;
            var sourceLines = new System.Collections.Concurrent.ConcurrentDictionary<string, int[]>(StringComparer.Ordinal);
            var unicodeLines = new System.Collections.Concurrent.ConcurrentBag<string>();
            using (PhaseMetrics.Measure("writer.verify-before-transaction"))
                IndexPaths.VerifyInputs(CanonicalRoot,verified,cancellationToken,storedBodies,
                    (id,text) =>
                    {
                        if (text.AsSpan().ContainsAny('\u0085', '\u2028', '\u2029')) unicodeLines.Add(id);
                        sourceLines[id] = GraphProjection.LineStarts(text);
                    });
            using var transaction=connection.BeginTransaction();
            var existing = new Dictionary<string, byte[]>(StringComparer.Ordinal);
            if (!snapshot.DeferredCodeEdges.HasValue)
            {
                using var keys = IndexDatabase.Command(connection, transaction, "SELECT key,value FROM meta WHERE key GLOB 'rel:*'");
                using var rows = keys.ExecuteReader();
                while (rows.Read()) existing.Add(rows.GetString(0), rows[1] as byte[] ?? []);
            }
            if (markdownOnly) BeforePublish?.Invoke();
            var verifyCode = markdownOnly ? Task.Run(() => IndexPaths.VerifyInputs(CanonicalRoot,
                snapshot.Files.Where(f => f.Kind != "markdown").ToArray(), cancellationToken, storedBodies), cancellationToken)
                : Task.CompletedTask;
            var encoding = Task.Run(() => EvidenceParts.Encode(snapshot, sourceLines, existing, cancellationToken, unicodeLines), cancellationToken);
            var manifest = Task.Run(() => (Hash: IndexStage.ComputeManifestHash(snapshot.Files),
                Files: IndexDatabase.CompressCache(SyncInputs.EncodeManifest(snapshot.Files), quality: 4),
                Documents: SyncInputs.DocumentManifest(snapshot.Files)), cancellationToken);
            var statements = new Dictionary<string, sqlite3_stmt>(StringComparer.Ordinal);
            try
            {
                var prior = Convert.ToInt64(Scalar("SELECT value FROM meta WHERE key='state_epoch'"));
                if (graph.Generation <= prior || changed != null && graph.Generation != prior + 1)
                    throw new IndexStoreException("INDEX_GENERATION_CONFLICT", "The new snapshot must advance the current epoch.");
                if (previous != null && (previous.Graph.Generation != prior || previous.Graph.SnapshotId != (string?)Scalar("SELECT value FROM meta WHERE key='snapshot_id'")))
                    throw new IndexStoreException("INDEX_GENERATION_CONFLICT", "The previous snapshot no longer matches the index.");
                var keepMarkdown = snapshot.ContentOnly &&
                    Scalar("SELECT value FROM meta WHERE key='markdown_validated'") is byte[] { Length: 64 } proof &&
                    proof.AsSpan().SequenceEqual(MarkdownTransaction.Fingerprint(connection.Handle!, cancellationToken, previous!.Files));
                using (PhaseMetrics.Measure("writer.project"))
                {
                    if (snapshot.ContentOnly) UpdateContent();
                    else ProjectGraph();
                }

                void UpdateContent()
                {
                    var rebound = Scalar("SELECT value FROM meta WHERE key='rebound_sources'") is byte[] data
                        ? JsonSerializer.Deserialize<Dictionary<string,string>>(IndexDatabase.Expand(data))! : new Dictionary<string,string>();
                    foreach (var file in verified)
                    {
                        if (file.Kind != "source" || !previous!.SourceLayouts!.TryGetValue(file.SourceId, out var shape)
                            || snapshot.Insertion == null && snapshot.SourceDelta == null && !EvidenceParts.Matches(shape, sourceLines[file.SourceId]))
                            throw new IndexStoreException("INDEX_INVALID_SNAPSHOT", "Source layout changed.");
                        rebound[file.SourceId] = file.ContentHash;
                        Execute("UPDATE files SET sha256=$hash,size=$size,mtime_ns=$mtime WHERE path=$path",
                            ("$hash",Convert.FromHexString(file.ContentHash)), ("$size",file.ByteLength),
                            ("$mtime",file.MtimeNs), ("$path",file.RelativePath));
                    }
                    for (var i = 0; i < snapshot.Files.Count; i++)
                    {
                        var file = snapshot.Files[i];
                        if (file.MtimeNs != previous!.Files[i].MtimeNs && !changed!.Contains(file.RelativePath))
                            Execute("UPDATE files SET mtime_ns=$time WHERE path=$path AND sha256=$hash",
                                ("$time",file.MtimeNs), ("$path",file.RelativePath), ("$hash",Convert.FromHexString(file.ContentHash)));
                    }
                    Meta("rebound_sources", IndexDatabase.Compress(JsonSerializer.SerializeToUtf8Bytes(rebound)));
                    if (snapshot.Insertion is { } added)
                    {
                        if (verified.Count != 1 || verified[0].SourceId != added.SourceId || snapshot.SourceLayouts == null)
                            throw new IndexStoreException("INDEX_INVALID_SNAPSHOT", "A declaration must belong to the edited source.");
                        added.Write(sourceLines[added.SourceId], Execute, Scalar,
                            keepMarkdown ? graph.WorkspaceId : null, cancellationToken);
                    }
                    if (snapshot.SourceDelta is { } delta)
                    {
                        if (snapshot.Insertion != null || verified.Count != 1 || verified[0].SourceId != delta.SourceId ||
                            verified[0].Utf16Length != delta.Length || snapshot.SourceLayouts?[delta.SourceId] != EvidenceParts.Layout(sourceLines[delta.SourceId]))
                            throw new IndexStoreException("INDEX_INVALID_SNAPSHOT", "The delta does not match the edited source.");
                        var length = checked(Convert.ToInt64(Scalar("SELECT value FROM meta WHERE key='code_search_length'")) + delta.SearchChange);
                        if (!delta.Fits || length < 0 || length + EvidenceParts.SearchLength(snapshot.SearchText) > IndexSnapshotValidator.MaximumSearchTextUtf16 ||
                            snapshot.TotalEdges is < 0 or > IndexSnapshotValidator.MaximumCollectionItems ||
                            snapshot.TotalNodes is < 0 or > IndexSnapshotValidator.MaximumCollectionItems)
                            throw new IndexStoreException("INDEX_INVALID_SNAPSHOT", "The source update exceeds the index limit.");
                        Meta("code_search_length", length);
                        var names = Scalar(SourceDelta.NameChanges) is byte[] priorNames
                            ? JsonSerializer.Deserialize<HashSet<string>>(IndexDatabase.Expand(priorNames))! : new HashSet<string>();
                        names.UnionWith(delta.ReferenceNames());
                        Meta("body_names", IndexDatabase.Compress(JsonSerializer.SerializeToUtf8Bytes(names)));
                        var key = $"body:{graph.Generation:D20}";
                        if (previous!.HasSourceDeltas && Scalar("SELECT max(key) FROM meta WHERE key GLOB 'body:*'") is string last &&
                            last.Length == key.Length && last.AsSpan(5).IndexOfAnyExceptInRange('0', '9') < 0 &&
                            SourceDelta.Decode((byte[])IndexDatabase.Scalar(connection, transaction,
                                "SELECT value FROM meta WHERE key=$key", ("$key",last))!).Then(delta) is { } merged)
                            Meta(last, merged.Encode());
                        else Meta(key, delta.Encode());
                        Execute("UPDATE meta SET value=value+$d WHERE key='code_edge_count'", ("$d",delta.EdgeChange));
                        Execute("UPDATE meta SET value=value+$d WHERE key='markdown_group_count'", ("$d",delta.NodeChange));
                    }
                    if (snapshot.SourceDelta != null || snapshot.Insertion != null)
                    {
                        Meta("source_layouts", IndexDatabase.CompressCache(JsonSerializer.SerializeToUtf8Bytes(snapshot.SourceLayouts)));
                    }
                    for (var i = 0; i < snapshot.Projects.Count; i++)
                    {
                        var project = snapshot.Projects[i];
                        if (ReferenceEquals(previous!.Projects[i], project)) continue;
                        Execute("UPDATE projects SET api_hash=$api,build_cache_blob=$cache WHERE path=$path",
                            ("$api",project.ApiHash), ("$cache",project.EncodeCache()), ("$path",project.Path));
                    }
                }

                void ProjectGraph()
                {
                    var loaded = markdownOnly ? previous!.MarkdownIds : null;
                    var priorDocuments = loaded?.Documents;
                    var previousIds = changed is null ? null : loaded?.All ?? IndexDatabase.SymbolIds(connection, transaction, out priorDocuments);
                    var contentless = Scalar("SELECT value FROM meta WHERE key='fts_storage'") is "contentless";
                    var previousSearch = previous?.SearchText;
                    if (changed != null && contentless && previousSearch == null)
                    {
                        var evidence = (byte[])Scalar("SELECT value FROM meta WHERE key='evidence'")!;
                        var saved = Scalar("SELECT value FROM meta WHERE key='markdown_inputs'") is byte[] inputs
                            ? EvidenceParts.Merge(SavedEvidence.Decode(inputs, cancellationToken), evidence, cancellationToken)
                            : SavedEvidence.Decode(evidence, cancellationToken);
                        previousSearch = saved.SearchText;
                        if (Scalar("SELECT value FROM meta WHERE key='markdown'") is byte[] docs)
                        {
                            byte[] Part(string key) => IndexDatabase.Scalar(connection, transaction,
                                "SELECT value FROM meta WHERE key=$key", ("$key", key)) as byte[] ??
                                throw new IndexStoreException("INDEX_INVALID_SNAPSHOT", "Missing document partition.");
                            var priorDocs = DocumentPartition.Decode(docs, Part, cancellationToken, saved.Graph.SymbolOccurrences);
                            previousSearch = previousSearch.Concat(priorDocs.SearchText).ToArray();
                        }
                    }
                    var oldTerms = contentless ? previousSearch?.ToDictionary(t => t.NodeId) : null;
                    SortedDictionary<string,List<int>>? retainedNames = null;
                    if (markdownOnly && priorDocuments == null)
                    {
                        var oldCatalog = JsonSerializer.Deserialize<Dictionary<string,List<int>>>(
                            IndexDatabase.Expand((byte[])Scalar("SELECT blob FROM exact_catalog WHERE id=1")!))!;
                        var docIds = new HashSet<int>();
                        using var query = IndexDatabase.Command(connection, transaction,
                            "SELECT sid FROM symbols JOIN files USING(file_id) WHERE files.kind=3");
                        using var rows = query.ExecuteReader();
                        while (rows.Read()) docIds.Add(rows.GetInt32(0));
                        retainedNames = new(StringComparer.Ordinal);
                        foreach (var (name, ids) in oldCatalog)
                        {
                            ids.RemoveAll(docIds.Contains);
                            if (ids.Count != 0) retainedNames.Add(name, ids);
                        }
                    }
                    GraphProjection.Write(snapshot, lookups, CanonicalRoot, sourceLines, Execute, changed, previousIds, cancellationToken,
                        contentless, RemoveTerms, previous?.Projects, retainedNames, markdownOnly ? priorDocuments : null,
                        loaded == null ? 0 : Convert.ToInt32(Scalar("SELECT coalesce(max(sid),0) FROM symbols")),
                        () => IndexDatabase.Command(connection, transaction,
                            "SELECT src_sid,dst_sid,kind_id,site_file_id,first_line,hit_count,certainty FROM edges"));

                    bool RemoveTerms(string nodeId, int sid, (string Title, string Body)? nextTerms)
                    {
                        if (!contentless)
                        {
                            Execute("DELETE FROM search_fts WHERE rowid=$sid", ("$sid", sid));
                            return true;
                        }
                        using var command = IndexDatabase.Command(connection, transaction,
                            "SELECT name, full_name, path, symbols.kind, signature FROM symbols JOIN files USING(file_id) WHERE sid=$sid", ("$sid", sid));
                        using var row = command.ExecuteReader();
                        if (!row.Read()) throw new IndexStoreException("INDEX_INVALID_SNAPSHOT", "Missing prior symbol.");
                        var metadata = oldTerms!.GetValueOrDefault(nodeId);
                        if (metadata == null && previous?.DeferredNodeCount != null)
                            metadata = new(nodeId, row.GetString(row.GetInt32(3) <= 5 ? 1 : 0), row.GetString(4), "", "", row.GetString(2));
                        var terms = GraphProjection.Terms(row.GetString(0), row.GetString(1), row.GetString(2), metadata);
                        if (nextTerms == terms) return false;
                        row.Close();
                        Execute("INSERT INTO search_fts(search_fts,rowid,title_tokens,body_tokens) VALUES('delete',$sid,$title,$body)",
                            ("$sid", sid), ("$title", terms.Title), ("$body", terms.Body));
                        return true;
                    }
                }
                var variants = graph.Variants.Select(v => v.Id).Order(StringComparer.Ordinal).ToArray();
                Meta("workspace_root", CanonicalRoot);
                Meta("updated_utc", DateTimeOffset.UtcNow.ToString("o"));
                Meta("state_epoch", graph.Generation);
                Meta("snapshot_id", graph.SnapshotId);
                Meta("manifest", manifest.GetAwaiter().GetResult().Hash);
                Meta("coverage", (int)graph.Coverage);
                Meta("variant_ids", JsonSerializer.Serialize(variants));
                Meta("node_count", snapshot.TotalNodes);
                Meta("edge_count", snapshot.TotalEdges);
                Meta("options_hash", snapshot.OptionsHash ?? "");
                if (snapshot.TrackedKey is { } inputKey) Meta("tracked_inputs", inputKey);
                else if (changed == null) Execute("DELETE FROM meta WHERE key='tracked_inputs'");
                Meta("inputs", SyncInputs.EncodeExternal(snapshot.ExternalInputs));
                Meta("manifest_files", manifest.GetAwaiter().GetResult().Files);
                Meta("manifest_documents", manifest.GetAwaiter().GetResult().Documents);
                EvidenceParts parts;
                using (PhaseMetrics.Measure("writer.await-encoding"))
                    parts = encoding.GetAwaiter().GetResult();

                if (snapshot.DeferredNodeCount.HasValue || parts.Markdown != null &&
                    (parts.MarkdownInputs != null || Scalar("SELECT 1 FROM meta WHERE key='markdown_inputs'") != null))
                    Meta("source_header", EvidenceParts.Header(snapshot, cancellationToken));
                if (parts.Code != null || snapshot.ContentOnly && previous!.EditProofs != snapshot.EditProofs)
                {
                    if (snapshot.EditProofs is { } proofs && (proofs.Files.Count > 0 || proofs.Calls != null))
                        Meta("edit_proofs", IndexDatabase.CompressCache(JsonSerializer.SerializeToUtf8Bytes(proofs)));
                    else Execute("DELETE FROM meta WHERE key='edit_proofs'");
                }
                if (parts.Code != null)
                {
                    foreach (var part in parts.Chunks ?? [])
                    {
                        existing.Remove(part.Key);
                        if (part.Data != null) Meta(part.Key, part.Data);
                    }
                    foreach (var key in existing.Keys) Execute("DELETE FROM meta WHERE key=$key", ("$key", key));
                    Meta("evidence", parts.Code);
                    if (parts.MarkdownInputs != null)
                    {
                        Meta("markdown_inputs", parts.MarkdownInputs);
                        Meta("code_search_length", parts.CodeSearchLength);
                    }
                    else Execute("DELETE FROM meta WHERE key IN ('markdown_inputs','code_search_length')");
                    Execute("DELETE FROM meta WHERE key IN ('source_layouts','rebound_sources','member_insertion','member_replacement','body_names') OR key GLOB 'body:*'");
                    if (parts.Layouts != null) Meta("source_layouts", parts.Layouts);
                }
                if (!snapshot.DeferredNodeCount.HasValue) Execute("DELETE FROM meta WHERE key GLOB 'md:*'");
                if (parts.Markdown != null)
                {
                    if (parts.DocumentParts != null)
                        foreach (var item in parts.DocumentParts) Meta(item.Key, item.Value);
                    Meta("markdown", parts.Markdown);
                    Meta("markdown_snapshot_id", graph.SnapshotId);
                    Meta("markdown_unscoped", parts.Unscoped ? 1 : 0);
                    if (parts.Relations != null)
                    {
                        Meta("relations", parts.Relations);
                        Meta("code_edge_count", parts.CodeEdges);
                    }
                }
                else if (!snapshot.DeferredNodeCount.HasValue)
                    Execute("DELETE FROM meta WHERE key IN ('relations','markdown','code_edge_count','source_header','markdown_snapshot_id')");
                if (keepMarkdown || parts.Markdown != null && parts.Unscoped && snapshot.OptionsHash != null &&
                    snapshot.Documents.Any(d => d.TailStart.HasValue))
                    Meta("markdown_validated", MarkdownTransaction.Fingerprint(connection.Handle!, cancellationToken, snapshot.Files));
                else Execute("DELETE FROM meta WHERE key='markdown_validated'");
                verifyCode.GetAwaiter().GetResult();
                if (!markdownOnly) BeforePublish?.Invoke();
                using (PhaseMetrics.Measure("writer.verify-selection"))
                    verifySelection?.Invoke();
                using (PhaseMetrics.Measure("writer.verify-final"))
                    IndexPaths.VerifyInputs(CanonicalRoot, markdownOnly ? verified : snapshot.Files, cancellationToken, storedBodies);
                cancellationToken.ThrowIfCancellationRequested();
                using (PhaseMetrics.Measure("writer.commit"))
                {
                    if (Convert.ToInt64(Scalar("PRAGMA freelist_count")) > 32)
                        Execute("PRAGMA incremental_vacuum");
                    transaction.Commit();
                }
                published = true;

                object? Scalar(string sql) => IndexDatabase.Scalar(connection, transaction, sql);
                void Meta(string key, object value) => Execute("INSERT OR REPLACE INTO meta VALUES($key,$value)", ("$key",key), ("$value",value));
                void Execute(string sql, params ReadOnlySpan<(string Name, object? Value)> values)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (values.Length == 0 || sql.Contains(';'))
                    {
                        IndexDatabase.Execute(connection, transaction, sql, values.ToArray());
                        return;
                    }
                    var handle = connection.Handle!;
                    if (!statements.TryGetValue(sql, out var command))
                    {
                        SqliteException.ThrowExceptionForRC(raw.sqlite3_prepare_v2(handle, sql, out command), handle);
                        statements.Add(sql, command);
                        if (raw.sqlite3_bind_parameter_count(command) != values.Length)
                            throw new InvalidDataException("Projection parameter count mismatch.");
                        for (var i = 0; i < values.Length; i++)
                            if (raw.sqlite3_bind_parameter_index(command, values[i].Name) != i + 1)
                                throw new InvalidDataException("Projection parameter order mismatch.");
                    }
                    for (var i = 0; i < values.Length; i++)
                    {
                        var index = i + 1;
                        var rc = values[i].Value switch
                        {
                            null => raw.sqlite3_bind_null(command, index),
                            int n => raw.sqlite3_bind_int(command, index, n),
                            long n => raw.sqlite3_bind_int64(command, index, n),
                            bool b => raw.sqlite3_bind_int(command, index, b ? 1 : 0),
                            string text => raw.sqlite3_bind_text(command, index, text),
                            byte[] blob => raw.sqlite3_bind_blob(command, index, blob),
                            _ => throw new InvalidDataException("Unknown projection field.")
                        };
                        SqliteException.ThrowExceptionForRC(rc, handle);
                    }
                    SqliteException.ThrowExceptionForRC(raw.sqlite3_step(command), handle);
                    SqliteException.ThrowExceptionForRC(raw.sqlite3_reset(command), handle);
                }
            }
            finally
            {
                foreach (var command in statements.Values) command.Dispose();
                Task.WhenAll(manifest, encoding, verifyCode).GetAwaiter().GetResult();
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
                if (published && (opened?.Handle ?? markdownConnection) is { } database &&
                    SQLitePCL.raw.sqlite3_busy_timeout(database, 0) == SQLitePCL.raw.SQLITE_OK)
                {
                    // A pinned reader retains its WAL. The committed generation is already durable.
                    _ = SQLitePCL.raw.sqlite3_wal_checkpoint_v2(database, "main", SQLitePCL.raw.SQLITE_CHECKPOINT_TRUNCATE, out _, out _);
                }
            }
            finally
            {
                try { opened?.Dispose(); }
                finally { try { markdownConnection?.Dispose(); } finally { lease.Dispose(); } }
            }
        }
    }
}
