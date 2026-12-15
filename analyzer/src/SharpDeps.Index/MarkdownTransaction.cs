namespace SharpDeps.Index;

using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using SharpDeps.Analysis.Contracts.Harness;
using SQLitePCL;

internal sealed class MarkdownTransaction : IDisposable
{
    private readonly sqlite3 db;
    private readonly CancellationToken token;
    private readonly bool writable;

    private bool pending;

    internal static sqlite3 Open(string indexPath, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var path = IndexPaths.Absolute(indexPath);
        IndexDatabase.InspectHeader(path);
        IndexPaths.RejectLinks(path + "-wal");
        IndexPaths.RejectLinks(path + "-shm");
        var rc = raw.sqlite3_open_v2(path, out var db, raw.SQLITE_OPEN_READWRITE, null);
        try
        {
            if (rc != raw.SQLITE_OK || raw.sqlite3_busy_timeout(db, 5000) != raw.SQLITE_OK ||
                raw.sqlite3_exec(db, "PRAGMA trusted_schema=OFF; PRAGMA synchronous=NORMAL; PRAGMA journal_size_limit=0") != raw.SQLITE_OK)
                throw new IndexStoreException("INDEX_OPEN_FAILED", "Cannot open the saved index.");
            if (!OperatingSystem.IsWindows())
                foreach (var name in new[] { path, path + "-wal", path + "-shm", path + ".writer.lock" })
                    if (File.Exists(name)) File.SetUnixFileMode(name, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            return db;
        }
        catch { db.Dispose(); throw; }
    }

    private MarkdownTransaction(sqlite3 db, bool write, CancellationToken token)
    {
        this.db = db;
        this.token = token;
        writable = write;
        token.ThrowIfCancellationRequested();
        var rc = raw.sqlite3_exec(db, write ? "BEGIN IMMEDIATE" : "BEGIN");
        pending = rc == raw.SQLITE_OK;
        try
        {
            Check(rc);
            if (Value("PRAGMA journal_mode") is not "wal")
                throw new IndexStoreException("INDEX_WAL_UNAVAILABLE", "The index requires WAL mode.");
            if (Value("PRAGMA user_version") is not (long)IndexDatabase.CurrentSchemaVersion ||
                Value("PRAGMA application_id") is not (long)IndexDatabase.ApplicationId || Meta("schema_version") is not "5")
                throw new IndexStoreException("INDEX_SCHEMA_UNSUPPORTED", "The saved schema has changed.");
        }
        catch { Dispose(); throw; }
    }

    public void Dispose()
    {
        if (!pending) return;
        pending = false;
        _ = raw.sqlite3_exec(db, "ROLLBACK");
    }

    private void Check(int rc)
    {
        token.ThrowIfCancellationRequested();
        if (rc != raw.SQLITE_OK)
            throw new IndexStoreException(rc is raw.SQLITE_BUSY or raw.SQLITE_LOCKED ? "INDEX_BUSY"
                : writable ? "INDEX_WRITE_FAILED" : "INDEX_INVALID_SNAPSHOT", "Markdown transaction failed.");
    }

    private object? Value(string sql, params ReadOnlySpan<object> values)
    {
        token.ThrowIfCancellationRequested();
        var rc = raw.sqlite3_prepare_v2(db, sql, out var statement);
        using var command = statement;
        Check(rc);
        if (raw.sqlite3_bind_parameter_count(statement) != values.Length) throw new InvalidDataException();
        for (var i = 0; i < values.Length; i++)
        {
            Check(values[i] switch
            {
                int n => raw.sqlite3_bind_int(statement, i + 1, n),
                long n => raw.sqlite3_bind_int64(statement, i + 1, n),
                string text => raw.sqlite3_bind_text(statement, i + 1, text),
                byte[] blob => raw.sqlite3_bind_blob(statement, i + 1, blob),
                _ => throw new InvalidDataException()
            });
        }
        var result = raw.sqlite3_step(statement);
        if (result == raw.SQLITE_DONE) return null;
        if (result != raw.SQLITE_ROW) Check(result);
        return raw.sqlite3_column_type(statement, 0) switch
        {
            raw.SQLITE_TEXT => raw.sqlite3_column_text(statement, 0).utf8_to_string(),
            raw.SQLITE_INTEGER => raw.sqlite3_column_int64(statement, 0),
            raw.SQLITE_BLOB => raw.sqlite3_column_blob(statement, 0).ToArray(),
            _ => null
        };
    }

    private object Meta(string key) => Value("SELECT value FROM meta WHERE key=?", key) ?? throw Invalid();

    private sqlite3_blob OpenSymbols()
    {
        if (Value("SELECT rowid FROM meta WHERE key='symbol_ids'") is not long row ||
            raw.sqlite3_blob_open(db, "main", "meta", "value", row, 0, out var blob) != raw.SQLITE_OK)
            throw Invalid();
        return blob;
    }

    private void Set(string key, object value)
    {
        Value("UPDATE meta SET value=? WHERE key=?", value, key);
        if (raw.sqlite3_changes(db) != 1) throw Invalid();
    }
    private static IndexStoreException Invalid() => new("INDEX_INVALID_SNAPSHOT", "Markdown evidence is incomplete.");

    internal static byte[] Fingerprint(sqlite3 db, CancellationToken token, IReadOnlyList<IndexFile>? files = null)
    {
        Dictionary<string, long>? bodies = null;
        if (files != null)
        {
            bodies = new(StringComparer.Ordinal);
            foreach (var file in files)
                if (!file.Deleted && file.Kind is IndexFileKinds.GeneratedSource or IndexFileKinds.PackageSource)
                    bodies[file.ContentHash] = file.ByteLength;
        }
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        AppendRows(db, hash, """
            SELECT key, value FROM meta WHERE key IN ('workspace_id','options_hash','inputs','variant_ids',
                'code_edge_count','code_search_length','markdown_unscoped','symbol_ids','member_insertion','member_replacement',
                'fts_storage','body_names')
            UNION ALL
            SELECT key, value FROM meta WHERE key GLOB 'markdown_group_*'
            ORDER BY key
            """, token);
        AppendRows(db, hash, "SELECT content_hash, body_compressed FROM generated_bodies ORDER BY content_hash", token, bodies);
        if (bodies?.Count > 0) throw Invalid();
        var stable = hash.GetHashAndReset();
        return [.. stable, .. DocumentFingerprint(db, stable, token)];
    }

    private static byte[] DocumentFingerprint(sqlite3 db, ReadOnlySpan<byte> stable, CancellationToken token)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(stable);
        AppendRows(db, hash, """
            SELECT key, value FROM meta WHERE key IN ('state_epoch','snapshot_id','manifest','manifest_files','manifest_documents',
                'source_header','node_count','edge_count','coverage','markdown','markdown_snapshot_id','document_ids','document_names','markdown_targets')
            ORDER BY key
            """, token);
        return hash.GetHashAndReset();
    }

    private static void AppendRows(sqlite3 db, IncrementalHash hash, string sql, CancellationToken token,
        Dictionary<string, long>? bodies = null)
    {
        var rc = raw.sqlite3_prepare_v2(db, sql, out var statement);
        using var command = statement;
        if (rc != raw.SQLITE_OK) throw Invalid();
        Span<byte> prefix = stackalloc byte[5];
        while ((rc = raw.sqlite3_step(statement)) == raw.SQLITE_ROW)
        {
            token.ThrowIfCancellationRequested();
            for (var column = 0; column < 2; column++)
            {
                prefix[0] = (byte)raw.sqlite3_column_type(statement, column);
                var value = raw.sqlite3_column_blob(statement, column);
                System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(prefix[1..], value.Length);
                hash.AppendData(prefix);
                hash.AppendData(value);
            }
            if (bodies == null) continue;
            var expected = raw.sqlite3_column_blob(statement, 0);
            if (!bodies.Remove(Convert.ToHexStringLower(expected), out var size)) continue;
            if (prefix[0] != raw.SQLITE_BLOB || size < 0 || size > IndexSnapshotValidator.MaximumInputFileBytes)
                throw Invalid();
            var bytes = IndexDatabase.Expand(raw.sqlite3_column_blob(statement, 1).ToArray(), size);
            if (bytes.LongLength != size || !SHA256.HashData(bytes).AsSpan().SequenceEqual(expected)) throw Invalid();
        }
        if (rc != raw.SQLITE_DONE) throw Invalid();
    }

    internal static IndexSnapshot? Read(sqlite3 connection, SyncInputs previous, string relative, HashSet<string> names, CancellationToken token)
    {
        using var db = new MarkdownTransaction(connection, false, token);
        var hashing = previous.DocumentState is null && previous.Files.Count >= 128
            ? Task.Run(() => IndexStage.ComputeManifestHash(previous.Files), token) : null;
        try
        {
            if (db.Value("SELECT value FROM meta WHERE key='markdown_validated'") is not byte[] { Length: 64 } proof ||
                SourceDelta.RequiresCatalog(db.Value(SourceDelta.NameChanges), names) ||
                db.Meta("workspace_id") as string != previous.WorkspaceId || db.Meta("snapshot_id") as string != previous.SnapshotId ||
                Convert.ToInt64(db.Meta("state_epoch"), CultureInfo.InvariantCulture) != previous.Generation || db.Meta("options_hash") as string != previous.OptionsHash ||
                db.Value("""
                    SELECT count(*) FROM meta WHERE key IN ('markdown','markdown_inputs','relations','evidence',
                        'source_header','document_ids','document_names','markdown_targets','symbol_ids','manifest_documents')
                        AND typeof(value)='blob' AND length(value)>0
                    """) is not 10L || db.Meta("fts_storage") is not "contentless" || db.Meta("markdown_unscoped") is not "1" ||
                db.Value("SELECT value FROM meta WHERE key='markdown_group_mask'") is not string mask ||
                !int.TryParse(mask, CultureInfo.InvariantCulture, out var bits) || bits is < 0 or > MarkdownBindings.AllGroups ||
                (db.Value("SELECT 1 FROM meta WHERE key='member_insertion'") != null) != ((bits & MarkdownBindings.InsertionBit) != 0) ||
                db.Value(MarkdownBindings.StoredMask) is not long storedMask || storedMask != bits ||
                names.Any(name => name.StartsWith("hsym_", StringComparison.Ordinal)) ||
                db.Value("""
                    SELECT 1 FROM doc_links WHERE link_kind=1 AND (status<>1 OR
                        resolved_file_id IS NULL AND raw_target NOT LIKE 'https://%' AND raw_target NOT LIKE 'http://%')
                    """) is not null)
                return null;
            if (previous.DocumentState is { MarkdownProof: { } stored } prepared &&
                previous.PreparedPath == relative && proof.AsSpan().SequenceEqual(stored))
                return WithVersion(prepared);
            if (!proof.AsSpan(32).SequenceEqual(DocumentFingerprint(db.db, proof.AsSpan(0, 32), token))) return null;
            var header = SavedEvidence.Decode((byte[])db.Meta("source_header"), token);
            var docs = DocumentPartition.Decode((byte[])db.Meta("markdown"), key => (byte[])db.Meta(key), token, relative: relative);
            var rest = docs.Partition;
            var edges = Convert.ToInt32(db.Meta("code_edge_count"), CultureInfo.InvariantCulture);
            var search = Convert.ToInt64(db.Meta("code_search_length"), CultureInfo.InvariantCulture);
            if (header.Graph.WorkspaceId != previous.WorkspaceId || header.Graph.SnapshotId != previous.SnapshotId ||
                header.Graph.Generation != previous.Generation || header.Graph.Coverage != previous.Coverage ||
                header.OptionsHash != previous.OptionsHash || docs.Graph.WorkspaceId != previous.WorkspaceId ||
                (docs.Graph.Generation == previous.Generation ? docs.Graph.SnapshotId != previous.SnapshotId :
                    docs.Graph.Generation > previous.Generation || db.Value("SELECT 1 FROM meta WHERE key='rebound_sources'") == null) ||
                docs.Graph.SnapshotId != (string)db.Meta("markdown_snapshot_id") ||
                edges < 0 || edges + (rest?.Edges ?? 0) + docs.Graph.Edges.Count != previous.EdgeCount ||
                Convert.ToInt32(db.Meta("markdown_group_count"), CultureInfo.InvariantCulture) + (rest?.Nodes ?? 0) + docs.Graph.Nodes.Count != previous.NodeCount ||
                search is < 0 or > IndexSnapshotValidator.MaximumSearchTextUtf16)
                return null;
            var nodes = new List<HarnessNode>(header.Graph.Nodes);
            nodes.AddRange(docs.Graph.Nodes);
            if (nodes.Count >= previous.NodeCount) return null;
            var snapshot = docs with
            {
                Graph = header.Graph with { Nodes = nodes, Markdown = docs.Graph.Markdown, Edges = docs.Graph.Edges },
                Files = previous.Files, MarkdownProof = proof,
                OptionsHash = previous.OptionsHash, ExternalInputs = previous.ExternalInputs,
                OmittedCodeNodes = previous.NodeCount - nodes.Count, DeferredCodeEdges = edges + (rest?.Edges ?? 0),
                DeferredSearchLength = search + (rest?.Search ?? 0)
            };
            var manifest = hashing?.GetAwaiter().GetResult() ?? IndexStage.ComputeManifestHash(snapshot.Files);
            if (manifest != (string)db.Meta("manifest")) throw Invalid();
            return WithVersion(snapshot);

            IndexSnapshot WithVersion(IndexSnapshot state)
            {
                if (state.Partition is { } partition)
                    state = state with { Partition = partition with { DataVersion = (long)db.Value("PRAGMA data_version")! } };
                return names.Count == 0 ? state : state with
                {
                    LiteralBindings = MarkdownBindings.ForLiteral(bits, previous.WorkspaceId, names, db.Meta, db.OpenSymbols, token)
                };
            }
        }
        catch (Exception error) when (error is InvalidCastException or InvalidDataException or ArgumentException or IOException
            or JsonException or FormatException or OverflowException or InvalidOperationException)
        {
            throw Invalid();
        }
        finally { hashing?.GetAwaiter().GetResult(); }
    }

    private JsonDocument Map(string key) => JsonDocument.Parse(IndexDatabase.Expand((byte[])Meta(key)));

    private void Add(string key, JsonElement map, string field, int value, bool array)
    {
        using var stream = new MemoryStream();
        using (var json = new Utf8JsonWriter(stream))
        {
            json.WriteStartObject();
            foreach (var item in map.EnumerateObject())
                if (!item.NameEquals(field)) item.WriteTo(json);

            if (!array) json.WriteNumber(field, value);
            else
            {
                json.WriteStartArray(field);
                if (map.TryGetProperty(field, out var prior))
                    foreach (var element in prior.EnumerateArray()) element.WriteTo(json);
                json.WriteNumberValue(value);
                json.WriteEndArray();
            }
            json.WriteEndObject();
        }
        Set(key, IndexDatabase.Compress(stream.ToArray()));
    }

    internal static void Publish(sqlite3 connection, IndexWriter writer, IndexSnapshot previous, IndexSnapshot current,
        string relative, string text, CancellationToken token, Action verify, IndexWriter.MarkdownInputCheck? pending)
    {
        var file = current.Files.Single(f => f.RelativePath == relative);
        var graph = current.Graph;
        if (file.Kind != "markdown" || graph.WorkspaceId != previous.Graph.WorkspaceId ||
            graph.Generation != previous.Graph.Generation + 1 || current.DeferredCodeEdges != previous.DeferredCodeEdges ||
            current.OmittedCodeNodes != previous.OmittedCodeNodes || current.DeferredSearchLength != previous.DeferredSearchLength ||
            !ReferenceEquals(current.Projects, previous.Projects) || previous.MarkdownProof is not { Length: 64 } proof ||
            !ReferenceEquals(current.MarkdownProof, proof) || current.Files.Count != previous.Files.Count)
            throw Invalid();
        if (current.TotalNodes > IndexSnapshotValidator.MaximumCollectionItems ||
            current.TotalEdges > IndexSnapshotValidator.MaximumCollectionItems ||
            current.SearchText.Count > IndexSnapshotValidator.MaximumCollectionItems ||
            current.SearchText.Any(t => t.Body.Length > IndexSnapshotValidator.MaximumSearchFieldUtf16))
            throw Invalid();
        for (var i = 0; i < current.Files.Count; i++)
        {
            var input = current.Files[i];
            if (input.RelativePath != relative && !ReferenceEquals(input, previous.Files[i])) throw Invalid();
        }
        using var db = new MarkdownTransaction(connection, true, token);
        if (db.Meta("workspace_id") as string != graph.WorkspaceId ||
            db.Meta("snapshot_id") as string != previous.Graph.SnapshotId ||
            Convert.ToInt64(db.Meta("state_epoch"), CultureInfo.InvariantCulture) != previous.Graph.Generation)
            throw new IndexStoreException("INDEX_GENERATION_CONFLICT", "The previous snapshot no longer matches the index.");
        if (db.Meta("markdown_validated") is not byte[] marker || !marker.AsSpan().SequenceEqual(proof) ||
            !proof.AsSpan(32).SequenceEqual(DocumentFingerprint(connection, proof.AsSpan(0, 32), token)))
            throw Invalid();
        if (previous.Partition is { } partition)
        {
            if (current.Partition != partition || previous.Documents[partition.Selected].RelativePath != relative ||
                db.Value("SELECT count(*) FROM meta WHERE key GLOB 'md:*'") is not long documentCount || documentCount != current.Documents.Count)
                throw Invalid();
            partition.Verify(previous.Documents, key => (byte[])db.Meta(key), (long)db.Value("PRAGMA data_version")!, token);
        }
        using var lateCheck = pending == null ? new IndexWriter.MarkdownInputCheck(writer, previous.Files, relative, token) : null;
        var validation = (pending ?? lateCheck!).ValidationFor(writer, previous.Files, relative);
        var evidence = Task.Run(() => EvidenceParts.Encode(current, new Dictionary<string, int[]>(),
            new Dictionary<string, byte[]>(), token), token);
        var manifest = Task.Run(() => (Hash: IndexStage.ComputeManifestHash(current.Files),
            Files: SyncInputs.DocumentManifest(current.Files)), token);
        try
        {
            db.Project(file, text, previous, current);
            db.Set("source_header", EvidenceParts.Header(current, token));
            db.Set("updated_utc", DateTimeOffset.UtcNow.ToString("o", CultureInfo.InvariantCulture));
            db.Set("state_epoch", graph.Generation);
            db.Set("snapshot_id", graph.SnapshotId);
            if (graph.Coverage != previous.Graph.Coverage) db.Set("coverage", (int)graph.Coverage);
            db.Set("node_count", current.TotalNodes);
            db.Set("edge_count", current.TotalEdges);
            db.Set("markdown_snapshot_id", graph.SnapshotId);
            var parts = evidence.GetAwaiter().GetResult();
            if (parts.DocumentParts != null)
                foreach (var item in parts.DocumentParts) db.Set(item.Key, item.Value);
            db.Set("markdown", parts.Markdown ?? throw Invalid());
            db.Set("manifest", manifest.GetAwaiter().GetResult().Hash);
            db.Set("manifest_documents", manifest.GetAwaiter().GetResult().Files);
            var next = Fingerprint(connection, token);
            if (!next.AsSpan(0, 32).SequenceEqual(proof.AsSpan(0, 32))) throw Invalid();
            db.Set("markdown_validated", next);
            validation.GetAwaiter().GetResult();
            verify();
            IndexPaths.VerifyInputs(writer.CanonicalRoot, [file], token);
            if (db.Value("PRAGMA freelist_count") is long count && count > 32)
                db.Check(raw.sqlite3_exec(connection, "PRAGMA incremental_vacuum(64)"));
            token.ThrowIfCancellationRequested();
            var result = raw.sqlite3_exec(connection, "COMMIT");
            if (result != raw.SQLITE_OK) db.Check(result);
            db.pending = false;
        }
        catch
        {
            try { Task.WhenAll(validation, manifest, evidence).GetAwaiter().GetResult(); }
            catch (Exception) { }
            throw;
        }
    }

    private void AddTargets(Dictionary<string,MarkdownBindings.Target> targets)
    {
        using var document = Map("markdown_targets");
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartArray();
            foreach (var item in document.RootElement.EnumerateArray())
            {
                targets.Remove(item.GetProperty("Id").GetString()!);
                item.WriteTo(writer);
            }
            if (targets.Count == 0) return;
            foreach (var target in targets.Values)
            {
                writer.WriteStartObject();
                writer.WriteString("Id", target.Id);
                writer.WriteString("Name", target.Name);
                writer.WriteNumber("Kind", (int)target.Kind);
                writer.WriteNumber("Sid", target.Sid);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
        }
        Set("markdown_targets", IndexDatabase.Compress(stream.ToArray()));
    }

    internal static bool PreservesAnchors(sqlite3 connection, IndexFile file, IndexSnapshot current, CancellationToken token)
    {
        using var read = new MarkdownTransaction(connection, false, token);
        return read.PreservesAnchors(file, current);
    }

    private bool PreservesAnchors(IndexFile file, IndexSnapshot current)
    {
        const string sql = """
            SELECT raw_target FROM doc_links WHERE link_kind=1 AND instr(raw_target,'#')>0
                AND resolved_file_id=(SELECT file_id FROM files WHERE path=?)
            """;
        var status = raw.sqlite3_prepare_v2(db, sql, out var statement);
        using var command = statement;
        Check(status);
        Check(raw.sqlite3_bind_text(statement, 1, file.RelativePath));
        HashSet<string>? anchors = null;
        while ((status = raw.sqlite3_step(statement)) == raw.SQLITE_ROW)
        {
            token.ThrowIfCancellationRequested();
            var link = raw.sqlite3_column_text(statement, 0).utf8_to_string();
            var anchor = link[(link.IndexOf('#') + 1)..];
            if (anchor.Length == 0) continue;
            anchors ??= GraphProjection.Anchors(current.Graph.Nodes.Where(n => n.Kind == HarnessNodeKind.Section &&
                n.Location?.SourceId == file.SourceId && n.Location.RawSpan != null));
            if (!anchors.Contains(Uri.UnescapeDataString(anchor))) return false;
        }
        if (status != raw.SQLITE_DONE) Check(status);
        return true;
    }

    private void RemoveHeadings(IndexSnapshot previous, JsonElement ids, int fileId,
        Dictionary<string,IndexSearchText> prior, Dictionary<string,IndexSearchText> fields, IndexFile file)
    {
        var cached = Value("SELECT value FROM meta WHERE key='csr_children'") as byte[];
        var removed = new HashSet<int>();
        foreach (var node in previous.Graph.Nodes)
        {
            if (node.Kind != HarnessNodeKind.Section || node.Location?.SourceId != file.SourceId || fields.ContainsKey(node.Id)) continue;
            var sid = ids.GetProperty(node.Id).GetInt32();
            if (node.ParentId == null || !removed.Add(sid)) throw Invalid();
            var terms = GraphProjection.Terms(node.Name, node.Name, file.RelativePath, prior[node.Id]);
            Value("INSERT INTO search_fts(search_fts,rowid,title_tokens,body_tokens) VALUES('delete',?,?,?)",
                sid, terms.Title, terms.Body);
            Value("DELETE FROM edges WHERE src_sid=? AND dst_sid=? AND kind_id=20 AND site_file_id=?",
                ids.GetProperty(node.ParentId).GetInt32(), sid, fileId);
            if (raw.sqlite3_changes(db) != 1) throw Invalid();
            Value("DELETE FROM symbols WHERE sid=? AND file_id=? AND kind=11", sid, fileId);
            if (raw.sqlite3_changes(db) != 1) throw Invalid();
        }
        if (removed.Count != prior.Count - fields.Count) throw Invalid();
        WriteMap("document_ids", ids, false);
        using var names = Map("document_names");
        WriteMap("document_names", names.RootElement, true);
        if (cached != null)
        {
            Value("INSERT OR REPLACE INTO meta VALUES('csr_children',?)", CsrGraphCache.RemoveSections(cached, removed));
            if (removed.Count > 0) Set("csr_rows", CsrGraphCache.RemoveSections((byte[])Meta("csr_rows"), removed));
            if (removed.Count != 0) throw Invalid();
        }

        void WriteMap(string key, JsonElement map, bool grouped)
        {
            using var stream = new MemoryStream();
            using (var json = new Utf8JsonWriter(stream))
            {
                json.WriteStartObject();
                foreach (var field in map.EnumerateObject())
                {
                    if (!grouped)
                    {
                        if (!removed.Contains(field.Value.GetInt32())) field.WriteTo(json);
                        continue;
                    }
                    var started = false;
                    foreach (var value in field.Value.EnumerateArray())
                    {
                        if (removed.Contains(value.GetInt32())) continue;
                        if (!started) json.WriteStartArray(field.Name);
                        started = true;
                        value.WriteTo(json);
                    }
                    if (started) json.WriteEndArray();
                }
                json.WriteEndObject();
            }
            Set(key, IndexDatabase.Compress(stream.ToArray()));
        }
    }

    private void Project(IndexFile file, string text, IndexSnapshot previous, IndexSnapshot current)
    {
        var path = file.RelativePath;
        using var saved = Map("document_ids");
        var ids = saved.RootElement;
        var fileId = ids.GetProperty(":" + path).GetInt32();
        var oldFile = previous.Files.Single(f => f.RelativePath == path);
        Value("UPDATE files SET sha256=?,size=?,mtime_ns=? WHERE file_id=? AND path=? AND kind=3 AND sha256=?",
            Convert.FromHexString(file.ContentHash), file.ByteLength, file.MtimeNs, fileId, path, Convert.FromHexString(oldFile.ContentHash));
        if (raw.sqlite3_changes(db) != 1) throw Invalid();
        var lines = GraphProjection.LineStarts(text);
        int Line(int offset)
        {
            var line = Array.BinarySearch(lines, offset);
            return line < 0 ? ~line : line + 1;
        }
        var prior = previous.SearchText.Where(f => f.Path == path).ToDictionary(f => f.NodeId);
        var fields = current.SearchText.Where(f => f.Path == path).ToDictionary(f => f.NodeId);
        if (fields.Count < prior.Count)
        {
            if (!PreservesAnchors(file, current))
                throw new IndexStoreException("SOURCE_CHANGED_SINCE_STAGING", "Markdown references changed.");
            RemoveHeadings(previous, ids, fileId, prior, fields, file);
        }
        foreach (var node in current.Graph.Nodes)
        {
            if (node.Location?.SourceId != file.SourceId || node.Location.RawSpan is not { } span ||
                node.Kind is not (HarnessNodeKind.SourceFile or HarnessNodeKind.Document or HarnessNodeKind.Section))
                continue;
            var start = Line(span.Start);
            var end = Line(span.Length == 0 ? span.Start : span.End - 1);
            var field = fields[node.Id];
            int sid;
            if (ids.TryGetProperty(node.Id, out var id))
            {
                sid = id.GetInt32();
                if (span.End <= oldFile.Utf16Length && span.End != text.Length && prior[node.Id] == field) continue;
                Value("UPDATE symbols SET end_line=? WHERE sid=? AND file_id=? AND start_line=?", end, sid, fileId, start);
                if (raw.sqlite3_changes(db) != 1) throw Invalid();
                if (prior[node.Id] == field) continue;
                if (node.Kind != HarnessNodeKind.Section) throw Invalid();
                if (current.LiteralBindings != null) UpdateEdges(sid, null, start);
                var old = GraphProjection.Terms(node.Name, node.Name, path, prior[node.Id]);
                Value("INSERT INTO search_fts(search_fts,rowid,title_tokens,body_tokens) VALUES('delete',?,?,?)",
                    sid, old.Title, old.Body);
            }
            else
            {
                if (node.Kind != HarnessNodeKind.Section || span.Start <= oldFile.Utf16Length ||
                    node.ParentId == null || !ids.TryGetProperty(node.ParentId, out var parent)) throw Invalid();
                sid = checked(Convert.ToInt32(Value("SELECT max((SELECT max(sid) FROM symbols),(SELECT max(file_id) FROM files))")) + 1);
                Value("INSERT INTO symbols VALUES(?,NULL,?,11,?,?,?,NULL,?,?,0,0,0,NULL)",
                    sid, fileId, node.Name, node.Name, field.Signature, start, end);
                UpdateEdges(sid, parent.GetInt32(), start);
                using var names = Map("document_names");
                Add("document_names", names.RootElement, node.Name.ToLowerInvariant(), sid, true);
                Add("document_ids", ids, node.Id, sid, false);
            }
            var terms = GraphProjection.Terms(node.Name, node.Name, path, field);
            Value("INSERT INTO search_fts(rowid,sid,file_id,scope,title_tokens,body_tokens) VALUES(?,?,?,'docs',?,?)",
                sid, sid, fileId, terms.Title, terms.Body);
        }

        void UpdateEdges(int sid, int? parent, int start)
        {
            var cached = Value("SELECT value FROM meta WHERE key='csr_children'") as byte[];
            List<CsrGraphCache.Edge>? additions = cached == null ? null : [];
            if (parent.HasValue)
            {
                Value("INSERT INTO edges VALUES(?,?,20,?,?,1,1)", parent.Value, sid, fileId, start);
                additions?.Add(new(parent.Value, sid, 20));
            }
            if (current.LiteralBindings is { } resolved)
            {
                var targets = resolved.Values.SelectMany(t => t).DistinctBy(t => t.Id).ToDictionary(t => t.Id);
                var mentions = current.Graph.Edges.Where(e => e.Kind == "mentions_symbol" &&
                    e.Evidence?.SourceId == file.SourceId && e.Evidence.RawSpan?.Start >= oldFile.Utf16Length);
                foreach (var group in mentions.GroupBy(e => e.TargetNodeId).OrderBy(g => targets[g.Key].Sid))
                {
                    var target = targets[group.Key].Sid;
                    if (target == 0) continue;
                    var hits = group.Count();
                    var line = Line(group.Min(edge => edge.Evidence!.RawSpan!.Value.Start));
                    Value("INSERT INTO edges VALUES(?,?,17,?,?,?,2) ON CONFLICT(src_sid,dst_sid,kind_id) DO NOTHING",
                        sid, target, fileId, line, hits);
                    if (raw.sqlite3_changes(db) == 1)
                        additions?.Add(new(sid, target, 17, hits, 2));
                    else
                    {
                        Value("UPDATE edges SET hit_count=hit_count+? WHERE src_sid=? AND dst_sid=? AND kind_id=17 AND site_file_id=?",
                            hits, sid, target, fileId);
                        if (raw.sqlite3_changes(db) != 1) throw Invalid();
                        additions = null;
                    }
                }
                AddTargets(targets);
            }
            if (additions is { Count: > 0 })
                Value("INSERT OR REPLACE INTO meta VALUES('csr_children', ?)",
                    CsrGraphCache.MergeChildren(cached!, CsrGraphCache.PackOrdered(additions.Count, additions)));
        }
    }
}

public sealed partial class IndexWriter
{
    private sqlite3? markdownConnection;

    internal sealed class MarkdownInputCheck(IndexWriter owner, IReadOnlyList<IndexFile> sources, string excluded, CancellationToken token) : IDisposable
    {
        private readonly Task verification = Start(owner, sources, excluded, token);

        private static Task Start(IndexWriter writer, IReadOnlyList<IndexFile> files, string path, CancellationToken token)
        {
            writer.MarkdownConnection(token);
            writer.BeforePublish?.Invoke();
            return Task.Run(() => IndexPaths.VerifyInputs(writer.CanonicalRoot, files.Where(file =>
                file.RelativePath != path && file.Kind is not (IndexFileKinds.GeneratedSource or IndexFileKinds.PackageSource)).ToArray(), token), token);
        }

        internal Task ValidationFor(IndexWriter writer, IReadOnlyList<IndexFile> files, string path)
        {
            if (owner != writer || sources != files || excluded != path)
                throw new IndexStoreException("INDEX_INVALID_SNAPSHOT", "Input verification belongs to another snapshot.");
            return verification;
        }

        public void Dispose()
        {
            if (verification.IsCompletedSuccessfully) return;
            try { verification.GetAwaiter().GetResult(); }
            catch (Exception error) when (error is OperationCanceledException or IndexStoreException) { }
        }
    }

    private sqlite3 MarkdownConnection(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return markdownConnection ?? opened?.Handle ?? (markdownConnection = MarkdownTransaction.Open(IndexPath, token));
    }

    internal IndexSnapshot? ReadAppend(SyncInputs previous, string relative, HashSet<string> names, CancellationToken token)
    {
        if (!Monitor.TryEnter(gate)) throw new IndexStoreException("INDEX_BUSY", "This writer already has an operation in progress.");
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (previous.WorkspaceId != SharpDeps.Analysis.Core.Identity.HarnessIdentity.WorkspaceId(WorkspaceUuid))
                throw new IndexStoreException("INDEX_WORKSPACE_MISMATCH", "Staging belongs to a different workspace.");
            return MarkdownTransaction.Read(MarkdownConnection(token), previous, relative, names, token);
        }
        finally { Monitor.Exit(gate); }
    }

    internal bool PreservesAnchors(IndexFile file, IndexSnapshot current, CancellationToken token)
    {
        if (!Monitor.TryEnter(gate)) throw new IndexStoreException("INDEX_BUSY", "This writer already has an operation in progress.");
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            return MarkdownTransaction.PreservesAnchors(MarkdownConnection(token), file, current, token);
        }
        finally { Monitor.Exit(gate); }
    }

    internal void PublishAppend(IndexSnapshot previous, IndexSnapshot current, string relative, string text,
        CancellationToken token, Action verify, MarkdownInputCheck? pending)
    {
        if (!Monitor.TryEnter(gate)) throw new IndexStoreException("INDEX_BUSY", "This writer already has an operation in progress.");
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (current.Graph.WorkspaceId != SharpDeps.Analysis.Core.Identity.HarnessIdentity.WorkspaceId(WorkspaceUuid))
                throw new IndexStoreException("INDEX_WORKSPACE_MISMATCH", "Staging belongs to a different workspace.");
            MarkdownTransaction.Publish(MarkdownConnection(token), this, previous, current, relative, text, token, verify, pending);
            published = true;
        }
        finally { Monitor.Exit(gate); }
    }
}
