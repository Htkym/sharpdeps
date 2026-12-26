namespace SharpDeps.Index;

using System.Buffers.Binary;
using System.IO.Compression;

internal static class IndexDatabase
{
    public const int CurrentSchemaVersion = 6;
    internal const int ApplicationId = 0x53444831;

    public static int InspectHeader(string path, bool allowLegacy = false)
    {
        const string unsupported = "This index schema is not supported; retain it and rebuild into a separate index.";
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        Span<byte> header = stackalloc byte[100];
        if (file.Read(header) != 100 || !header[..16].SequenceEqual("SQLite format 3\0"u8))
            throw new IndexStoreException("INDEX_SCHEMA_UNSUPPORTED", unsupported);
        var version = BinaryPrimitives.ReadInt32BigEndian(header[60..]);
        var application = BinaryPrimitives.ReadInt32BigEndian(header[68..]);
        return allowLegacy && application == ApplicationId && version is >= 1 and < CurrentSchemaVersion
            ? version : CheckVersion(version, application, unsupported);
    }

    private static int CheckVersion(int version, int application, string unsupported)
    {
        if (application == ApplicationId && version is >= 1 and < CurrentSchemaVersion)
            throw new IndexStoreException("INDEX_SCHEMA_UPGRADE_REQUIRED",
                $"Index schema v{version} requires 'sharpdeps sync --trusted --upgrade' to archive and rebuild, or use '--index <new-path>'.");
        if (version != CurrentSchemaVersion || application != ApplicationId)
            throw new IndexStoreException("INDEX_SCHEMA_UNSUPPORTED", unsupported);
        return version;
    }

    public static SqliteConnection Open(string path, SqliteOpenMode mode)
    {
        IndexPaths.RejectLinks(path + "-wal");
        IndexPaths.RejectLinks(path + "-shm");
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        { DataSource=path, Mode=mode,
            Cache=SqliteCacheMode.Private, Pooling=false, ForeignKeys=false, DefaultTimeout=5 }.ToString());
        try
        {
            connection.Open();
            Execute(connection, null, "PRAGMA busy_timeout=5000; PRAGMA trusted_schema=OFF;");
            if (mode == SqliteOpenMode.ReadOnly) Execute(connection, null, "PRAGMA query_only=ON;");
            if (mode == SqliteOpenMode.ReadWriteCreate) Execute(connection, null, "PRAGMA auto_vacuum=INCREMENTAL;");
            return connection;
        }
        catch { connection.Dispose(); throw; }
    }

    public static SqliteCommand Command(SqliteConnection connection, SqliteTransaction? transaction, string sql,
        params (string Name, object? Value)[] values)
    {
        var command=connection.CreateCommand(); command.Transaction=transaction; command.CommandText=sql;
        foreach (var (name,value) in values) command.Parameters.AddWithValue(name,value ?? DBNull.Value);
        return command;
    }
    public static void Execute(SqliteConnection connection, SqliteTransaction? transaction, string sql,
        params (string Name, object? Value)[] values)
    { using var command=Command(connection,transaction,sql,values);command.ExecuteNonQuery(); }
    public static object? Scalar(SqliteConnection connection, SqliteTransaction? transaction, string sql,
        params (string Name, object? Value)[] values)
    { using var command=Command(connection,transaction,sql,values);return command.ExecuteScalar(); }
    public static int CheckMetadata(SqliteConnection connection, SqliteTransaction? transaction, string? workspace)
    {
        var version = CheckIdentity(connection, transaction, workspace);
        CheckCatalog(connection, transaction);
        return version;
    }

    internal static int CheckIdentity(SqliteConnection connection, SqliteTransaction? transaction, string? workspace)
    {
        var version = CheckVersion(Convert.ToInt32(Scalar(connection,transaction,"PRAGMA user_version;")),
            Convert.ToInt32(Scalar(connection,transaction,"PRAGMA application_id;")), "The index schema is unsupported.");
        if ((string?)Scalar(connection,transaction,"SELECT value FROM main.meta WHERE key='schema_version'") != "6")
            throw new IndexStoreException("INDEX_SCHEMA_UNSUPPORTED", "The schema version does not match the index header.");
        if (workspace != null && (string?)Scalar(connection,transaction,"SELECT value FROM main.meta WHERE key='workspace_id'") != workspace)
            throw new IndexStoreException("INDEX_WORKSPACE_MISMATCH", "The persisted workspace UUID differs.");
        return version;
    }

    internal static void CheckCatalog(SqliteConnection connection, SqliteTransaction? transaction)
    {
        const string complete = """
            SELECT CASE WHEN EXISTS (
                SELECT 1 FROM meta c JOIN meta e ON e.key='state_epoch'
                WHERE c.key='catalog_verified_epoch' AND c.value=e.value || ':' ||
                    CAST(substr(c.value,length(e.value)+2) AS INTEGER))
            THEN 1 ELSE (SELECT count(*) FROM exact_catalog) = (SELECT count(*) FROM symbols) END
            """;
        if (Scalar(connection, transaction, complete) is not 1L)
            throw InvalidSnapshot("Document lookup data is incomplete.");
    }

    public static void Create(SqliteConnection c, string workspace, int schemaVersion)
    {
        using var transaction = c.BeginTransaction();
        Execute(c, transaction, Schema);
        Execute(c, transaction, "INSERT INTO meta VALUES('schema_version','6'),('tool_version','2.1.0'),('state_epoch','0'),('workspace_id',$workspace),('created_utc',$utc)",
            ("$workspace", workspace), ("$utc", DateTimeOffset.UtcNow.ToString("o")));
        Execute(c, transaction, $"PRAGMA user_version={schemaVersion}; PRAGMA application_id={ApplicationId};");
        transaction.Commit();
        Execute(c, null, "PRAGMA wal_checkpoint(FULL);");
    }

    internal static byte[] VerifiedBody(SqliteConnection connection, SqliteTransaction transaction, byte[] hash, long size)
    {
        if (size is < 0 or > MaximumInputFileBytes ||
            Scalar(connection, transaction, "SELECT body_compressed FROM generated_bodies WHERE content_hash=$hash",
                ("$hash",hash)) is not byte[] compressed) throw InvalidSnapshot("Missing stored source.");
        var body = Expand(compressed, size);
        if (body.Length != size || !SHA256.HashData(body).AsSpan().SequenceEqual(hash))
            throw InvalidSnapshot("Stored source changed.");
        return body;
    }

    internal static Dictionary<string,int> SymbolIds(SqliteConnection connection, SqliteTransaction transaction)
        => Ids(connection, transaction, """
            SELECT ':' || path, file_id FROM all_files UNION ALL SELECT node_id,sid FROM exact_catalog
            """);

    internal static Dictionary<string,int> SourceIds(SqliteConnection connection, SqliteTransaction transaction,
        SourcePartition delta)
    {
        var keys = delta.Rewritten.Concat(delta.Edges.Where(e => delta.Rewritten.Contains(e.SourceNodeId))
            .Select(e => e.TargetNodeId)).Concat(delta.Declarations.Select(d => d.LogicalSymbolId)).ToHashSet();
        return Ids(connection, transaction,
            "SELECT node_id,sid FROM exact_catalog WHERE node_id IN (SELECT value FROM json_each($keys))", keys);
    }

    internal static Dictionary<string,int> DocumentIds(SqliteConnection connection, SqliteTransaction transaction,
        IReadOnlySet<string>? paths = null)
        => Ids(connection, transaction, """
            SELECT ':' || path, file_id FROM files WHERE kind=3
            UNION ALL
            SELECT c.node_id, c.sid FROM files f JOIN symbols s USING(file_id) JOIN exact_catalog c USING(sid)
            WHERE f.kind=3
            """ + (paths == null ? "" : " AND f.path IN (SELECT value FROM json_each($keys))"), paths);

    private static Dictionary<string,int> Ids(SqliteConnection connection, SqliteTransaction transaction,
        string sql, IReadOnlySet<string>? keys = null)
    {
        using var command = Command(connection, transaction, sql);
        if (keys != null) command.Parameters.AddWithValue("$keys", IndexJson.Text(keys));
        using var rows = command.ExecuteReader();
        var ids = new Dictionary<string,int>();
        while (rows.Read()) ids.Add(rows.GetString(0), rows.GetInt32(1));
        return ids;
    }

    internal static byte[] CompressCache(ReadOnlySpan<byte> bytes, int quality = 5)
    {
        var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(BrotliEncoder.GetMaxCompressedLength(bytes.Length));
        try
        {
            if (!BrotliEncoder.TryCompress(bytes, buffer, out var length, quality, window: 24))
                throw new InvalidDataException("Cannot compress the index cache.");
            return buffer.AsSpan(0, length).ToArray();
        }
        finally { System.Buffers.ArrayPool<byte>.Shared.Return(buffer); }
    }

    internal static byte[] Compress(ReadOnlySpan<byte> bytes)
    {
        using var result = new MemoryStream();
        using (var stream = new BrotliStream(result, CompressionLevel.Fastest, true))
            stream.Write(bytes);
        return result.ToArray();
    }

    internal static byte[] Expand(ArraySegment<byte> bytes, long limit = MaximumInputTotalBytes)
    {
        using var input = new MemoryStream(bytes.Array!, bytes.Offset, bytes.Count, writable: false);
        using var stream = new BrotliStream(input, CompressionMode.Decompress);
        using var result = new MemoryStream();
        Span<byte> buffer = stackalloc byte[8192];
        try
        {
            int count;
            while ((count = stream.Read(buffer)) > 0)
            {
                if (result.Length + count > limit)
                    throw InvalidSnapshot("Compressed input exceeds its size limit.");
                result.Write(buffer[..count]);
            }
        }
        catch (Exception error) when (error is InvalidOperationException or InvalidDataException)
        {
            throw InvalidSnapshot("Invalid compressed data.", error);
        }
        return result.ToArray();
    }

    private const string Schema = """
        CREATE TABLE meta (
            key   TEXT PRIMARY KEY,
            value TEXT NOT NULL
        );
        CREATE TABLE projects (
            project_id       INTEGER PRIMARY KEY,
            name             TEXT NOT NULL,
            path             TEXT NOT NULL UNIQUE,
            tfm              TEXT NOT NULL,
            csproj_hash      BLOB NOT NULL,
            assets_hash      BLOB NOT NULL,
            api_hash         BLOB NOT NULL,
            build_cache_blob BLOB NOT NULL,
            pe_references    BLOB NOT NULL
        );
        CREATE TABLE files (
            file_id    INTEGER PRIMARY KEY,
            project_id INTEGER,
            path       TEXT NOT NULL UNIQUE,
            kind       INTEGER NOT NULL,
            size       INTEGER NOT NULL,
            mtime_ns   INTEGER NOT NULL,
            sha256     BLOB NOT NULL,
            is_test    INTEGER NOT NULL DEFAULT 0
        );
        CREATE TABLE stored_files AS SELECT * FROM files WHERE 0;
        CREATE UNIQUE INDEX idx_stored_id ON stored_files(file_id);
        CREATE UNIQUE INDEX idx_stored_path ON stored_files(path);
        CREATE VIEW all_files AS SELECT * FROM files UNION ALL SELECT * FROM stored_files;
        CREATE TABLE symbols (
            sid          INTEGER PRIMARY KEY,
            project_id   INTEGER,
            file_id      INTEGER NOT NULL,
            kind         INTEGER NOT NULL,
            name         TEXT NOT NULL,
            full_name    TEXT NOT NULL,
            signature    TEXT,
            route        TEXT,
            start_line   INTEGER NOT NULL,
            end_line     INTEGER NOT NULL,
            in_degree    INTEGER NOT NULL DEFAULT 0,
            is_test      INTEGER NOT NULL DEFAULT 0,
            is_generated INTEGER NOT NULL DEFAULT 0,
            outline_blob BLOB
        );
        CREATE INDEX idx_symbols_file ON symbols(file_id);
        CREATE TABLE symbol_partials (
            sid        INTEGER NOT NULL,
            file_id    INTEGER NOT NULL,
            file_role  INTEGER NOT NULL,
            start_line INTEGER NOT NULL,
            end_line   INTEGER NOT NULL,
            PRIMARY KEY (sid, file_id, start_line)
        ) WITHOUT ROWID;
        CREATE INDEX idx_partials_file ON symbol_partials(file_id);
        CREATE TABLE edges (
            src_sid      INTEGER NOT NULL,
            dst_sid      INTEGER NOT NULL,
            kind_id      INTEGER NOT NULL,
            site_file_id INTEGER NOT NULL,
            first_line   INTEGER NOT NULL,
            hit_count    INTEGER NOT NULL DEFAULT 1,
            certainty    INTEGER NOT NULL DEFAULT 1,
            PRIMARY KEY (src_sid, dst_sid, kind_id)
        ) WITHOUT ROWID;
        CREATE INDEX idx_edges_file ON edges(site_file_id);
        CREATE TABLE source_partitions (
            file_id INTEGER PRIMARY KEY,
            evidence BLOB NOT NULL
        );
        CREATE TABLE csr_overrides (
            src_sid    INTEGER NOT NULL,
            dst_sid    INTEGER NOT NULL,
            kind_id    INTEGER NOT NULL,
            hit_count  INTEGER NOT NULL,
            certainty  INTEGER NOT NULL,
            PRIMARY KEY (src_sid, dst_sid, kind_id)
        ) WITHOUT ROWID;
        CREATE TABLE doc_links (
            doc_file_id      INTEGER NOT NULL,
            line             INTEGER NOT NULL,
            raw_target       TEXT NOT NULL,
            link_kind        INTEGER NOT NULL,
            resolved_file_id INTEGER,
            resolved_sid     INTEGER,
            status           INTEGER NOT NULL
        );
        CREATE INDEX idx_doc_links_file   ON doc_links(doc_file_id);
        CREATE INDEX idx_doc_links_status ON doc_links(status);
        CREATE TABLE generated_bodies (
            content_hash    BLOB PRIMARY KEY,
            body_compressed BLOB NOT NULL
        );
        CREATE TABLE exact_catalog (
            sid          INTEGER PRIMARY KEY,
            name         TEXT NOT NULL,
            full_name    TEXT,
            node_id      TEXT NOT NULL UNIQUE
        );
        CREATE INDEX idx_exact_name ON exact_catalog(name);
        CREATE INDEX idx_exact_full ON exact_catalog(full_name);
        CREATE VIRTUAL TABLE search_fts USING fts5(
            sid UNINDEXED,
            file_id UNINDEXED,
            scope UNINDEXED,
            title_tokens,
            body_tokens,
            tokenize='unicode61 remove_diacritics 2 tokenchars '':'''
        );
        """;
}
