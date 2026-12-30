namespace SharpDeps.Index;

using System.Diagnostics;
using SQLitePCL;

/// <summary>Acquire before extraction. One lease covers analysis, staging and commit; never delete its lock file.</summary>
public sealed partial class IndexWriter : IDisposable
{
    private readonly FileStream lease;
    private readonly SqliteConnection connection;
    private readonly int schemaVersion;
    private readonly object gate = new();
    private bool disposed;
    private bool published;
    private string? Archive { get; init; }
    private SqliteConnection? checkpointConnection;
    private Task checkpoint = Task.CompletedTask;
    private bool Created { get; init; }
    internal bool CanReadSnapshot => !Created || published;
    private IndexWriter(string root, string path, Guid workspace, FileStream lease, SqliteConnection connection, int schemaVersion)
    { CanonicalRoot=root;IndexPath=path;WorkspaceUuid=workspace;this.lease=lease;this.connection=connection;this.schemaVersion=schemaVersion; }
    public string CanonicalRoot { get; }
    public string IndexPath { get; }
    public Guid WorkspaceUuid { get; }
    public int SchemaVersion => schemaVersion;
    internal string LeaseStartUtc { get; private init; } = "";
    internal Action? BeforePublish { get; set; }

    internal IndexReader ReadCurrent(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var transaction = connection.BeginTransaction(deferred: true);
        try { return new IndexReader(connection, transaction, IndexPath, leaveOpen: true); }
        catch { transaction.Dispose(); throw; }
    }

    [DllImport("kernel32", ExactSpelling = true)]
    private static extern nint GetCurrentProcess();

    [DllImport("kernel32", ExactSpelling = true)]
    private static extern bool GetProcessTimes(nint process, out long creation, out long exit, out long kernel, out long user);

    private static DateTime ProcessStartUtc()
    {
        if (OperatingSystem.IsWindows() && GetProcessTimes(GetCurrentProcess(), out var creation, out _, out _, out _))
            return DateTime.FromFileTimeUtc(creation);
        using var process = Process.GetCurrentProcess();
        return process.StartTime.ToUniversalTime();
    }

    public static IndexWriter Open(string canonicalRoot, string indexPath, Guid workspaceUuid, bool isTrusted)
        => Open(canonicalRoot, indexPath, workspaceUuid, isTrusted, null);

    internal static IndexWriter Open(string canonicalRoot, string indexPath, Guid workspaceUuid, bool isTrusted, Action? acquired, bool upgrade = false)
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
            lease = new(file, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException error) { throw new IndexStoreException("INDEX_BUSY", "Another storage owner holds this index lease.",error); }
        string? archive = null;
        try
        {
            acquired?.Invoke();
            var existing=File.Exists(path);
            var schemaVersion=existing ? IndexDatabase.InspectHeader(path, upgrade) : IndexDatabase.CurrentSchemaVersion;
            if (schemaVersion != IndexDatabase.CurrentSchemaVersion)
            {
                var destination = IndexPaths.Absolute(Path.Combine(root,".sharpdeps","archive",
                    $"schema-{schemaVersion}-{DateTime.UtcNow:yyyyMMddTHHmmssZ}"));
                if (Directory.Exists(destination)) throw new IndexStoreException("INDEX_ARCHIVE_EXISTS","Archive already exists.");
                Directory.CreateDirectory(destination);
                if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(destination,UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute);
                MoveDatabase(path,Path.Combine(destination,Path.GetFileName(path)));
                archive = destination;
                existing = false;
                schemaVersion = IndexDatabase.CurrentSchemaVersion;
            }
            var started = ProcessStartUtc().ToString("o");
            lease.SetLength(0);
            lease.Write(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(
                new IndexWriterOwner(Environment.ProcessId, started, root, path, schemaVersion), LeaseJson.Default.IndexWriterOwner));
            lease.Flush();
            var connection = Connect(path, workspace, existing, schemaVersion);
            return new IndexWriter(root,path,workspaceUuid,lease,connection,schemaVersion) { Created = !existing, LeaseStartUtc = started, Archive = archive };
        }
        catch
        {
            try { if (archive != null) RestoreArchive(path,archive); }
            finally { lease.Dispose(); }
            throw;
        }
    }

    private static void MoveDatabase(string source, string destination)
    {
        var moved = new Stack<string>();
        try
        {
            foreach (var suffix in new[] { "-wal", "-shm", "" })
            {
                IndexPaths.RejectLinks(source + suffix);
                IndexPaths.RejectLinks(destination + suffix);
                if (suffix != "" && !File.Exists(source + suffix)) continue;
                File.Move(source + suffix,destination + suffix);
                moved.Push(suffix);
            }
        }
        catch
        {
            foreach (var suffix in moved) File.Move(destination + suffix,source + suffix);
            throw;
        }
    }

    private static void RestoreArchive(string path, string archive)
    {
        if (File.Exists(path)) MoveDatabase(path,Path.Combine(archive,"failed-" + Path.GetFileName(path)));
        MoveDatabase(Path.Combine(archive,Path.GetFileName(path)),path);
    }

    private static SqliteConnection Connect(string path, string workspace, bool existing, int schemaVersion)
    {
        SqliteConnection? connection = null;
        try
        {
            using var probe = existing ? IndexDatabase.Open(path, SqliteOpenMode.ReadOnly) : null;
            if (probe != null) IndexDatabase.CheckIdentity(probe,null,workspace);
            connection=IndexDatabase.Open(path, existing ? SqliteOpenMode.ReadWrite : SqliteOpenMode.ReadWriteCreate);
            if (existing) schemaVersion=IndexDatabase.CheckMetadata(connection,null,workspace);
            if (!string.Equals((string?)IndexDatabase.Scalar(connection,null,"PRAGMA journal_mode=WAL;"),"wal",StringComparison.OrdinalIgnoreCase))
                throw new IndexStoreException("INDEX_WAL_UNAVAILABLE", "This index requires WAL mode on a local filesystem.");
            IndexDatabase.Execute(connection, null, """
                PRAGMA synchronous=NORMAL; PRAGMA cache_size=-65536;
                PRAGMA wal_autocheckpoint=8192; PRAGMA journal_size_limit=8388608;
                """);
            if (!existing) IndexDatabase.Create(connection,workspace,schemaVersion);
            if (!OperatingSystem.IsWindows())
                foreach (var file in new[]{path,path+"-wal",path+"-shm",path+".writer.lock"})
                    if (File.Exists(file)) File.SetUnixFileMode(file,UnixFileMode.UserRead|UnixFileMode.UserWrite);
            return connection;
        }
        catch { connection?.Dispose();throw; }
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
            IndexValidationLookups lookups;
            using (PhaseMetrics.Measure("writer.validate"))
                lookups = ValidateWithLookups(snapshot, cancellationToken);
            if (changed == null) snapshot = snapshot with { Files = snapshot.Files.ToArray() };
            var storedBodies = lookups.StoredBodies;
            if (graph.WorkspaceId!=HarnessIdentity.WorkspaceId(WorkspaceUuid))
                throw new IndexStoreException("INDEX_WORKSPACE_MISMATCH", "Staging belongs to a different workspace.");
            var markdownOnly = snapshot.DeferredCodeEdges.HasValue && !snapshot.ContentOnly;
            if (markdownOnly && (changed == null || previous == null || previous.DeferredCodeEdges != snapshot.DeferredCodeEdges ||
                previous.Partition != snapshot.Partition || previous.OmittedCodeNodes != snapshot.OmittedCodeNodes || previous.DeferredSearchLength != snapshot.DeferredSearchLength || !ReferenceEquals(previous.Projects, snapshot.Projects)))
                throw InvalidSnapshot("A partial update requires the same semantic snapshot.");
            if (snapshot.ContentOnly && (changed == null || previous == null || previous.SourceLayouts == null ||
                previous.DeferredCodeEdges + (snapshot.SourcePartition?.EdgeChange ?? 0) != snapshot.DeferredCodeEdges || !previous.Projects.Select(p => p.Path)
                    .SequenceEqual(snapshot.Projects.Select(p => p.Path))))
                throw InvalidSnapshot("A content update requires matching project identities.");
            var addedNodes = snapshot.SourcePartition?.NodeChange ?? 0;
            if (snapshot.DeferredNodeCount.HasValue && (!snapshot.ContentOnly ||
                previous!.DeferredNodeCount + addedNodes != snapshot.DeferredNodeCount || snapshot.TotalNodes < graph.Nodes.Count))
                throw InvalidSnapshot("A source edit must retain the existing graph.");
            bool Selected(IndexFile file) => snapshot.ContentOnly || snapshot.Partition != null
                ? changed!.Contains(file.RelativePath) : file.Kind == "markdown";
            var verified = markdownOnly || snapshot.ContentOnly || snapshot.Partition != null ? snapshot.Files.Where(Selected).ToArray() : snapshot.Files;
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
            var watchedEdit = snapshot.ContentOnly && snapshot.WatchGuard != null;
            if (markdownOnly || watchedEdit) BeforePublish?.Invoke();
            if (markdownOnly)
            {
                foreach (var file in snapshot.Files.Where(f => !f.Deleted && f.IsStored))
                    IndexDatabase.VerifiedBody(connection, transaction, Convert.FromHexString(file.ContentHash), file.ByteLength);
            }
            var verifyCode = watchedEdit || markdownOnly && snapshot.WatchGuard == null ? Task.Run(() => IndexPaths.VerifyInputs(CanonicalRoot,
                snapshot.Files.Where(file => !Selected(file)).ToArray(), cancellationToken, storedBodies), cancellationToken)
                : Task.CompletedTask;
            Task<T> Prepare<T>(Func<T> work) => markdownOnly && snapshot.WatchGuard != null
                ? Task.FromResult(work()) : Task.Run(work, cancellationToken);
            var encoding = Prepare(() => EvidenceParts.Encode(snapshot, sourceLines, existing, cancellationToken, unicodeLines));
            var sameInputs = markdownOnly && previous!.Files.Count == snapshot.Files.Count &&
                previous.Files.Zip(snapshot.Files).All(p => p.First.Kind == "markdown"
                    ? p.Second.Kind == "markdown" : p.First == p.Second);
            var manifest = Prepare(() => (Hash: SyncInputs.ComputeManifestHash(snapshot.Files),
                Files: sameInputs ? null : IndexDatabase.CompressCache(SyncInputs.EncodeManifest(snapshot.Files), quality: 4),
                Documents: SyncInputs.DocumentManifest(snapshot.Files)));
            var statements = new Dictionary<string, sqlite3_stmt>(StringComparer.Ordinal);
            try
            {
                var prior = Convert.ToInt64(ReadMeta("state_epoch"));
                if (graph.Generation <= prior || changed != null && graph.Generation != prior + 1)
                    throw new IndexStoreException("INDEX_GENERATION_CONFLICT", "The new snapshot must advance the current epoch.");
                if (previous != null && (previous.Graph.Generation != prior || previous.Graph.SnapshotId != (string?)ReadMeta("snapshot_id")))
                    throw new IndexStoreException("INDEX_GENERATION_CONFLICT", "The previous snapshot no longer matches the index.");
                using (PhaseMetrics.Measure("writer.project"))
                {
                    if (snapshot.ContentOnly) UpdateContent();
                    else ProjectGraph();
                    if (snapshot.SourcePartition is { Rewritten.Count: > 0, SameExternalEdges: false })
                    {
                        var cycles = ArchitectureCycles.Recompute(sql => IndexDatabase.Command(connection, transaction, sql),
                            false, cancellationToken);
                        Meta(ArchitectureCycles.Key, ArchitectureCycles.Encode(cycles, graph.Generation));
                    }
                    else if ((markdownOnly || snapshot.ContentOnly) && ReadMeta(ArchitectureCycles.Key) is byte[] summary
                        && ArchitectureCycles.Current(summary, prior))
                    {
                        System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(summary, graph.Generation);
                        Meta(ArchitectureCycles.Key, summary);
                    }
                }

                void UpdateContent()
                {
                    var rebound = ReadMeta("rebound_sources") is byte[] data
                        ? IndexJson.Expand<Dictionary<string,string>>(data)! : new Dictionary<string,string>();
                    foreach (var file in verified)
                    {
                        if (file.Kind != "source" || !previous!.SourceLayouts!.TryGetValue(file.SourceId, out var shape)
                            || snapshot.SourcePartition == null && shape != EvidenceParts.Layout(sourceLines[file.SourceId]))
                            throw InvalidSnapshot("Source layout changed.");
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
                    Meta("rebound_sources", IndexDatabase.Compress(IndexJson.Bytes(rebound)));
                    if (snapshot.SourcePartition is { } delta)
                    {
                        if (verified.Count != 1 || verified[0].SourceId != delta.SourceId ||
                            verified[0].Utf16Length != delta.Length || snapshot.SourceLayouts?[delta.SourceId] != EvidenceParts.Layout(sourceLines[delta.SourceId]))
                            throw InvalidSnapshot("The delta does not match the edited source.");
                        var length = checked(Convert.ToInt64(ReadMeta("code_search_length")) + delta.SearchChange);
                        if (!delta.Fits || length < 0 || length + EvidenceParts.SearchLength(snapshot.SearchText) > MaximumSearchTextUtf16 ||
                            snapshot.TotalEdges is < 0 or > MaximumCollectionItems ||
                            snapshot.TotalNodes is < 0 or > MaximumCollectionItems)
                            throw InvalidSnapshot("The source update exceeds the index limit.");
                        Meta("code_search_length", length);
                        if (delta.References is not { Added.Length: 0, Removed.Length: 0 })
                        {
                            var bindings = ReadMeta("source_bindings") is byte[] priorBindings
                                ? ReferenceChanges.Decode(priorBindings).Merge(delta.References) : delta.References;
                            Meta("source_bindings", IndexDatabase.Compress(IndexJson.Bytes(bindings)));
                            Meta("body_names", IndexDatabase.Compress(IndexJson.Bytes(bindings.ReferenceNames().Distinct())));
                        }
                        var path = verified[0].RelativePath;
                        var file = Convert.ToInt32(IndexDatabase.Scalar(connection, transaction,
                            "SELECT file_id FROM files WHERE path=$path", ("$path",path)));
                        var stored = IndexDatabase.Scalar(connection, transaction,
                            "SELECT evidence FROM source_partitions WHERE file_id=$file", ("$file",file));
                        var original = delta.PreviousEdges;
                        if (stored is byte[] bytes)
                        {
                            var priorPartition = SourcePartition.Decode(bytes);
                            if (priorPartition.SourceId != delta.SourceId || priorPartition.Edges.Length != original)
                                throw InvalidSnapshot("Source edge count mismatch.");
                            original = priorPartition.PreviousEdges;
                        }
                        if (delta.Rewritten.Count > 0 || delta.MovedLines)
                            GraphProjection.WriteSource(delta,IndexDatabase.SourceIds(connection,transaction,delta),file,
                                sourceLines[delta.SourceId],Execute,cancellationToken);
                        Execute("INSERT OR REPLACE INTO source_partitions VALUES($file,$data)",
                            ("$file",file), ("$data",(delta with { PreviousEdges = original }).Encode()));
                        Execute("UPDATE meta SET value=value+$d WHERE key='code_edge_count'", ("$d",delta.EdgeChange));
                        Execute("UPDATE meta SET value=value+$d WHERE key='markdown_group_count'", ("$d",delta.NodeChange));
                    }
                    if (snapshot.SourcePartition != null)
                    {
                        Meta("source_layouts", IndexDatabase.CompressCache(IndexJson.Bytes(snapshot.SourceLayouts)));
                    }
                    for (var i = 0; i < snapshot.Projects.Count; i++)
                    {
                        var project = snapshot.Projects[i];
                        if (ReferenceEquals(previous!.Projects[i], project)) continue;
                        Execute("UPDATE projects SET api_hash=$api,build_cache_blob=$cache,pe_references=$refs WHERE path=$path",
                            ("$api",project.ApiHash), ("$cache",project.EncodeCache()), ("$refs",project.EncodeReferences()), ("$path",project.Path));
                    }
                }

                void ProjectGraph()
                {
                    var loaded = markdownOnly ? previous!.MarkdownIds : null;
                    var previousIds = changed is null ? snapshot.Overlay?.Ids : loaded?.All ?? IndexDatabase.SymbolIds(connection, transaction);
                    var priorDocuments = loaded?.Documents.Where(p => !p.Key.StartsWith(':') || changed!.Contains(p.Key[1..])).ToDictionary()
                        ?? (markdownOnly ? IndexDatabase.DocumentIds(connection, transaction) : null);
                    GraphProjection.Write(snapshot, lookups, CanonicalRoot, sourceLines, Execute, ExecutePrepared<int>, changed, previousIds, cancellationToken,
                        previous, priorDocuments,
                        loaded == null ? 0 : Convert.ToInt32(Scalar("SELECT coalesce(max(sid),0) FROM symbols")),
                        sql => IndexDatabase.Command(connection, transaction, sql));

                }
                var variants = graph.Variants.Select(v => v.Id).Order(StringComparer.Ordinal).ToArray();
                if (snapshot.Overlay is { } overlay)
                {
                    Meta("overlay_base", overlay.Snapshot);
                    Execute("CREATE TABLE IF NOT EXISTS tombstones(file_id INTEGER PRIMARY KEY, path TEXT NOT NULL); DELETE FROM tombstones");
                    foreach (var path in overlay.Masked)
                        Execute("INSERT INTO tombstones VALUES($id,$path)", ("$id", overlay.Ids[":" + path]), ("$path", path));
                }
                Meta("workspace_root", CanonicalRoot);
                Meta("updated_utc", DateTimeOffset.UtcNow.ToString("o"));
                Meta("state_epoch", graph.Generation);
                if (changed == null || ReadMeta("catalog_verified_epoch") == null)
                {
                    foreach (var table in new[] { "symbols", "exact_catalog" })
                        foreach (var operation in new[] { "INSERT", "DELETE" })
                            Execute($"""
                                CREATE TRIGGER IF NOT EXISTS verify_{table}_{operation} AFTER {operation} ON {table}
                                BEGIN DELETE FROM meta WHERE key IN ('catalog_verified_epoch','impact_targets_v1'); END;
                                """);
                    Execute("""
                        CREATE TRIGGER IF NOT EXISTS impact_path AFTER UPDATE OF path ON files
                        BEGIN DELETE FROM meta WHERE key='impact_targets_v1'; END;
                        CREATE TRIGGER IF NOT EXISTS impact_symbol AFTER UPDATE OF kind,file_id,full_name,sid ON symbols
                        BEGIN DELETE FROM meta WHERE key='impact_targets_v1'; END;
                        """);
                    var count = (long)Scalar("SELECT count(*) FROM symbols")!;
                    if (Scalar("SELECT count(*) FROM exact_catalog") is not long entries || entries != count)
                        throw InvalidSnapshot("Document lookup data is incomplete.");
                    Meta("catalog_verified_epoch", $"{graph.Generation}:{count}");
                }
                else Execute("UPDATE meta SET value=$epoch || substr(value,instr(value,':')) WHERE key='catalog_verified_epoch'",
                    ("$epoch",graph.Generation));
                if (snapshot.Overlay == null && (markdownOnly || snapshot.ContentOnly) &&
                    ImpactTargets.Advance(Scalar("""
                        SELECT value FROM meta WHERE key='impact_targets_v1' AND typeof(value)='blob'
                            AND length(value) BETWEEN 24 AND 67108864
                        """), prior, graph.Generation, cancellationToken) is { } retained)
                    Meta("impact_targets_v1", retained);
                else if (snapshot.Overlay == null)
                {
                    var targets = ImpactTargets.Collect(sql => IndexDatabase.Command(connection, transaction, sql), cancellationToken);
                    Meta("impact_targets_v1", targets.Encode(graph.Generation));
                    if (changed == null && ReadMeta("csr_rows") is byte[] rows && ReadMeta("csr_tests") is byte[] flags)
                        Meta("csr_index_v2", CsrGraphCache.BuildIndex(rows, flags, targets, graph.Generation, cancellationToken));
                }
                Meta("snapshot_id", graph.SnapshotId);
                var inputs = manifest.GetAwaiter().GetResult();
                Meta("manifest", inputs.Hash);
                Meta("coverage", (int)graph.Coverage);
                Meta("variant_ids", IndexJson.Text(variants));
                Meta("node_count", snapshot.TotalNodes);
                Meta("edge_count", snapshot.TotalEdges);
                Meta("options_hash", snapshot.OptionsHash ?? "");
                if (!snapshot.ContentOnly)
                {
                    Meta("markdown_contract", graph.Markdown?.ContractVersion ?? "");
                    Meta("okf_roots", IndexJson.Text(snapshot.BundleRoots));
                }
                if (snapshot.TrackedKey is { } inputKey) Meta("tracked_inputs", inputKey);
                else if (changed == null) Execute("DELETE FROM meta WHERE key='tracked_inputs'");
                if (!markdownOnly || !ReferenceEquals(snapshot.ExternalInputs, previous!.ExternalInputs))
                    Meta("inputs", SyncInputs.EncodeExternal(snapshot.ExternalInputs));
                if (inputs.Files is { } files) Meta("manifest_files", files);
                Meta("manifest_documents", inputs.Documents);
                EvidenceParts parts;
                using (PhaseMetrics.Measure("writer.await-encoding"))
                    parts = encoding.GetAwaiter().GetResult();

                if (snapshot.DeferredNodeCount.HasValue || parts.Markdown != null &&
                    (parts.MarkdownInputs != null || Scalar("SELECT 1 FROM meta WHERE key='markdown_inputs'") != null))
                    Meta("source_header", EvidenceParts.Header(snapshot, sameInputs, cancellationToken));
                if (parts.Code != null || snapshot.ContentOnly && previous!.EditProofs != snapshot.EditProofs)
                {
                    if (snapshot.EditProofs is { } proofs && (proofs.Files.Count > 0 || proofs.Owners.Count > 0))
                        Meta("edit_proofs", IndexDatabase.CompressCache(IndexJson.Bytes(proofs)));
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
                    if (snapshot.CallerHints is { } hints) Meta("caller_hints", hints);
                    else Execute("DELETE FROM meta WHERE key='caller_hints'");
                    if (parts.MarkdownInputs != null)
                    {
                        Meta("markdown_inputs", parts.MarkdownInputs);
                        Meta("code_search_length", parts.CodeSearchLength);
                    }
                    else Execute("DELETE FROM meta WHERE key IN ('markdown_inputs','code_search_length')");
                    Execute("DELETE FROM source_partitions; DELETE FROM meta WHERE key IN ('source_layouts','rebound_sources','body_names','source_bindings')");
                    if (parts.Layouts != null) Meta("source_layouts", parts.Layouts);
                }
                if (snapshot.Partition is { } partition)
                {
                    partition.Verify(key => ReadMeta(key) as byte[] ?? throw InvalidSnapshot("Missing document."), cancellationToken);
                    foreach (var doc in previous!.Documents.Where(d => changed!.Contains(d.RelativePath)))
                    {
                        var key = "md:" + doc.DocumentUuid.ToString("N");
                        if (parts.DocumentParts?.ContainsKey(key) != true)
                            Execute("DELETE FROM meta WHERE key=$key", ("$key", key));
                    }
                }
                else if (!snapshot.DeferredNodeCount.HasValue) Execute("DELETE FROM meta WHERE key GLOB 'md:*'");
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
                verifyCode.GetAwaiter().GetResult();
                if (!markdownOnly && !watchedEdit) BeforePublish?.Invoke();
                using (PhaseMetrics.Measure("writer.verify-selection"))
                    verifySelection?.Invoke();
                using (PhaseMetrics.Measure("writer.verify-final"))
                    IndexPaths.VerifyInputs(CanonicalRoot, markdownOnly || watchedEdit ? verified : snapshot.Files, cancellationToken, storedBodies);
                snapshot.WatchGuard?.Invoke();
                cancellationToken.ThrowIfCancellationRequested();
                using (PhaseMetrics.Measure("writer.commit"))
                {
                    if (Convert.ToInt64(Scalar("PRAGMA freelist_count")) > 32)
                        Execute("PRAGMA incremental_vacuum");
                    transaction.Commit();
                }
                published = true;

                object? ReadMeta(string key) => IndexDatabase.Scalar(connection, transaction, "SELECT value FROM meta WHERE key=$key", ("$key",key));
                object? Scalar(string sql) => IndexDatabase.Scalar(connection, transaction, sql);
                void Meta(string key, object value) => Execute("""
                    INSERT INTO meta(key,value) VALUES($key,$value)
                    ON CONFLICT(key) DO UPDATE SET value=excluded.value WHERE meta.value IS NOT excluded.value
                    """, ("$key",key), ("$value",value));
                void Execute(string sql, params ReadOnlySpan<(string Name, object? Value)> values)
                {
                    if (values.Length == 0 || sql.Contains(';'))
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        IndexDatabase.Execute(connection, transaction, sql, values.ToArray());
                        return;
                    }
                    ExecutePrepared(sql, values);
                }
                void ExecutePrepared<T>(string sql, ReadOnlySpan<(string Name, T Value)> values)
                {
                    cancellationToken.ThrowIfCancellationRequested();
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
            using var target=IndexDatabase.Open(path, SqliteOpenMode.ReadWriteCreate);
            connection.BackupDatabase(target);
            IndexDatabase.Execute(target,null,"PRAGMA journal_mode=WAL;");
            if (!OperatingSystem.IsWindows())
                foreach(var file in new[]{path,path+"-wal",path+"-shm",path+".writer.lock"})
                    if(File.Exists(file)) File.SetUnixFileMode(file,UnixFileMode.UserRead|UnixFileMode.UserWrite);
        }
    }
    private static void RequireTrust(bool trusted)
    { if(!HarnessTrustPolicy.Allows(HarnessOperation.WriteStore,trusted)) throw new IndexStoreException("INDEX_UNTRUSTED", "Storage writes require workspace trust."); }

    internal Task ScheduleCheckpointAsync()
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (!checkpoint.IsCompleted) return checkpoint;
            using var command = IndexDatabase.Command(connection, null, "PRAGMA wal_checkpoint(NOOP)");
            using var status = command.ExecuteReader();
            if (!status.Read() || status.GetInt32(1) - status.GetInt32(2) < 1000) return Task.CompletedTask;
            if (checkpointConnection == null)
            {
                var next = IndexDatabase.Open(IndexPaths.Absolute(IndexPath), SqliteOpenMode.ReadWrite);
                try
                {
                    IndexDatabase.CheckIdentity(next, null, HarnessIdentity.WorkspaceId(WorkspaceUuid));
                    IndexDatabase.Execute(next, null, "PRAGMA synchronous=NORMAL; PRAGMA busy_timeout=0;");
                    checkpointConnection = next;
                }
                catch { next.Dispose(); throw; }
            }
            var handle = checkpointConnection.Handle!;
            return checkpoint = Task.Run(() =>
                raw.sqlite3_wal_checkpoint_v2(handle, "main", raw.SQLITE_CHECKPOINT_PASSIVE, out _, out _));
        }
    }

    public void Dispose()
    {
        lock(gate)
        {
            if(disposed)return;disposed=true;
            try
            {
                try { checkpoint.GetAwaiter().GetResult(); }
                finally { checkpointConnection?.Dispose(); }
                if (published && connection.Handle is { } database &&
                    SQLitePCL.raw.sqlite3_busy_timeout(database, 0) == SQLitePCL.raw.SQLITE_OK)
                {
                    // A pinned reader retains its WAL. The committed generation is already durable.
                    _ = SQLitePCL.raw.sqlite3_wal_checkpoint_v2(database, "main", SQLitePCL.raw.SQLITE_CHECKPOINT_TRUNCATE, out _, out _);
                }
            }
            finally
            {
                try
                {
                    connection.Dispose();
                    if (!published && Archive != null) RestoreArchive(IndexPath,Archive);
                }
                finally { lease.Dispose(); }
            }
        }
    }
}
