namespace SharpDeps.Index;

using System.Globalization;
using System.Text.Json;
using SharpDeps.Analysis.Contracts.Harness;
using SharpDeps.Analysis.Core.Identity;
using SQLitePCL;

internal sealed record SyncInputs(string WorkspaceId, string SnapshotId, long Generation, HarnessCoverage Coverage,
    int NodeCount, int EdgeCount, string OptionsHash, IReadOnlyList<IndexFile> Files,
    IReadOnlyDictionary<string,long> ExternalInputs, string? TrackedKey)
{
    internal string? PreparedPath { get; init; }
    internal Task<IndexSnapshot?>? PendingDocument { get; init; }
    internal IndexSnapshot? DocumentState => PendingDocument?.GetAwaiter().GetResult();

    static SyncInputs() => Batteries_V2.Init();

    internal static SyncInputs Load(string indexPath, Guid workspace) => Load(indexPath, Task.FromResult(workspace));

    internal static SyncInputs Load(string indexPath, Task<Guid> workspace,
        Func<SyncInputs, string?>? loadDocuments = null, CancellationToken token = default)
    {
        var path = IndexPaths.Absolute(indexPath);
        IndexDatabase.InspectHeader(path);
        IndexPaths.RejectLinks(path + "-wal");
        IndexPaths.RejectLinks(path + "-shm");
        var result = raw.sqlite3_open_v2(path, out var db, raw.SQLITE_OPEN_READONLY, null);
        var transferred = false;
        try
        {
            if (result != raw.SQLITE_OK) throw new IndexStoreException("INDEX_OPEN_FAILED","Cannot open the saved index.");
            var saved = ReadInputs(db, workspace);
            if (loadDocuments?.Invoke(saved) is not { } relative) return saved;
            var pending = Task.Run(() =>
            {
                using var connection = db;
                try { return MarkdownTransaction.Read(connection, saved, relative, [], token); }
                catch (IndexStoreException) { return null; }
            });
            transferred = true;
            return saved with { PreparedPath = relative, PendingDocument = pending };
        }
        finally { if (!transferred) db.Dispose(); }
    }

    private static SyncInputs ReadInputs(sqlite3 db, Task<Guid> workspace)
    {
        if (raw.sqlite3_busy_timeout(db, 5000) != raw.SQLITE_OK ||
            raw.sqlite3_exec(db, "PRAGMA trusted_schema=OFF; PRAGMA query_only=ON;") != raw.SQLITE_OK)
            throw new IndexStoreException("INDEX_OPEN_FAILED", "Cannot configure the saved index.");
        const string query = $"""
            SELECT (SELECT user_version FROM pragma_user_version),
                (SELECT application_id FROM pragma_application_id),
                (SELECT value FROM meta WHERE key='schema_version'),
                (SELECT value FROM meta WHERE key='workspace_id'),
                (SELECT value FROM meta WHERE key='state_epoch'),
                (SELECT value FROM meta WHERE key='snapshot_id'),
                (SELECT value FROM meta WHERE key='coverage'),
                (SELECT value FROM meta WHERE key='node_count'),
                (SELECT value FROM meta WHERE key='edge_count'),
                (SELECT value FROM meta WHERE key='options_hash'),
                (SELECT value FROM meta WHERE key='manifest_files'),
                (SELECT value FROM meta WHERE key='inputs'),
                ({IndexDatabase.DocumentCatalogValid}),
                (SELECT value FROM meta WHERE key='tracked_inputs'),
                (SELECT value FROM meta WHERE key='manifest_documents')
            """;
        var result = raw.sqlite3_prepare_v2(db,query,out var statement);
        using var command = statement;
        if (result != raw.SQLITE_OK || raw.sqlite3_step(statement) != raw.SQLITE_ROW)
            throw new IndexStoreException("INDEX_INVALID_SNAPSHOT","Cannot read sync inputs.");
        int Number(int column) => raw.sqlite3_column_int(statement,column);
        string Text(int column) => raw.sqlite3_column_type(statement, column) == raw.SQLITE_TEXT
            ? raw.sqlite3_column_text(statement,column).utf8_to_string()
            : throw new IndexStoreException("INDEX_INVALID_SNAPSHOT","Missing sync metadata.");
        if (Number(0) != IndexDatabase.CurrentSchemaVersion || Number(1) != IndexDatabase.ApplicationId || Text(2) != "6")
            throw new IndexStoreException("INDEX_SCHEMA_UNSUPPORTED","Unsupported index schema.");
        var uuid = HarnessIdentity.WorkspaceId(workspace.GetAwaiter().GetResult());
        if (Text(3) != uuid) throw new IndexStoreException("INDEX_WORKSPACE_MISMATCH","The persisted workspace UUID differs.");
        if (!long.TryParse(Text(4), CultureInfo.InvariantCulture, out var generation) || generation < 0)
            throw new IndexStoreException("INDEX_INVALID_SNAPSHOT","Invalid generation.");
        if (generation == 0) throw new IndexStoreException("INDEX_NO_SNAPSHOT","No committed snapshot.");
        if (Number(12) != 1 || !int.TryParse(Text(6), CultureInfo.InvariantCulture, out var coverage) || !Enum.IsDefined((HarnessCoverage)coverage) ||
            !int.TryParse(Text(7), CultureInfo.InvariantCulture, out var nodes) || nodes is < 0 or > IndexSnapshotValidator.MaximumCollectionItems ||
            !int.TryParse(Text(8), CultureInfo.InvariantCulture, out var edges) || edges is < 0 or > IndexSnapshotValidator.MaximumCollectionItems ||
            string.IsNullOrWhiteSpace(Text(5)))
            throw new IndexStoreException("INDEX_INVALID_SNAPSHOT","Invalid sync metadata.");
        return new SyncInputs(uuid,Text(5),generation,(HarnessCoverage)coverage,nodes,edges,Text(9),
            Manifest(raw.sqlite3_column_blob(statement,10).ToArray(), () => raw.sqlite3_column_blob(statement,14).ToArray()),External(raw.sqlite3_column_blob(statement,11).ToArray()),
            raw.sqlite3_column_type(statement, 13) == raw.SQLITE_TEXT ? Text(13) : null);
    }

    internal static byte[] DocumentManifest(IReadOnlyList<IndexFile> files)
        => IndexDatabase.Compress(EncodeManifest(files.Where(f => f.Kind == "markdown").ToArray(), false));

    private const string SourcePrefix = "cli-input:";

    internal static byte[] EncodeManifest(IReadOnlyList<IndexFile> files, bool split = true)
    {
        using var output = new MemoryStream();
        using var writer = new SnapshotEncoder(output);
        writer.Write(split ? (byte)4 : (byte)2);
        writer.Items(files, file =>
        {
            if (split && file.Kind == "markdown") { writer.Write((byte)1); return; }
            var pathKey = split && file.SourceId.StartsWith(SourcePrefix, StringComparison.Ordinal)
                && file.SourceId.AsSpan(SourcePrefix.Length).SequenceEqual(file.RelativePath);
            if (split) writer.Write(pathKey ? (byte)2 : (byte)0);
            if (!pathKey) writer.Write(file.SourceId);
            writer.Write(file.RelativePath);
            writer.Text(file.Kind);
            Span<byte> hash = stackalloc byte[32];
            if (Convert.FromHexString(file.ContentHash, hash, out _, out var written) != System.Buffers.OperationStatus.Done ||
                written != hash.Length) throw new InvalidDataException();
            writer.Write(hash);
            writer.Write(file.ByteLength);
            writer.Write(file.Utf16Length ?? -1);
            writer.Write(file.Deleted);
            writer.Write(file.MtimeNs);
        });
        return output.ToArray();
    }

    internal static IReadOnlyList<IndexFile> Manifest(byte[] bytes, Func<byte[]>? documents = null)
    {
        var data = IndexDatabase.Expand(bytes);
        if (data.Length == 0 || data[0] is not (1 or 2 or 3 or 4)) return LegacyManifest(data);
        try
        {
            using var stream = new MemoryStream(data);
            using var reader = new SnapshotDecoder(stream, CancellationToken.None);
            var version = reader.ReadByte();
            var docs = version >= 3 ? Manifest(documents?.Invoke() ?? throw new InvalidDataException()) : [];
            var doc = 0;
            var files = reader.RequiredItems(() =>
            {
                var key = version >= 3 ? reader.ReadByte() : 0;
                if (key > 2 || key == 2 && version < 4) throw new InvalidDataException();
                if (key == 1)
                {
                    if (doc >= docs.Count || docs[doc].Kind != "markdown") throw new InvalidDataException();
                    return docs[doc++];
                }
                var sourceId = key == 2 ? null : reader.ReadString();
                var path = reader.ReadString();
                sourceId ??= SourcePrefix + path;
                var kind = reader.Required();
                var hash = version == 1 ? reader.ReadString() : ReadHash();
                var length = reader.ReadInt64();
                var utf16 = reader.ReadInt32();
                if (utf16 < -1) throw new InvalidDataException();
                return new IndexFile(sourceId, path, kind, hash, length, utf16 == -1 ? null : utf16, reader.ReadBoolean())
                    { MtimeNs = reader.ReadInt64() };
            });
            if (stream.Position != stream.Length || doc != docs.Count) throw new InvalidDataException();
            return files;

            string ReadHash()
            {
                Span<byte> buffer = stackalloc byte[32];
                stream.ReadExactly(buffer);
                return Convert.ToHexStringLower(buffer);
            }
        }
        catch (Exception error) when (error is ArgumentException or InvalidDataException or IOException or OverflowException or FormatException)
        {
            throw new IndexStoreException("INDEX_INVALID_SNAPSHOT", "Invalid input manifest.", error);
        }
    }

    private static IReadOnlyList<IndexFile> LegacyManifest(byte[] data)
    {
        using var doc = JsonDocument.Parse(data);
        var files = new List<IndexFile>(doc.RootElement.GetArrayLength());
        foreach (var file in doc.RootElement.EnumerateArray())
        {
            var length = file.GetProperty("Utf16Length");
            files.Add(new(file.GetProperty("SourceId").GetString()!, file.GetProperty("RelativePath").GetString()!,
                file.GetProperty("Kind").GetString()!,file.GetProperty("ContentHash").GetString()!,
                file.GetProperty("ByteLength").GetInt64(),length.ValueKind == JsonValueKind.Null ? null : length.GetInt32(),
                file.GetProperty("Deleted").GetBoolean()) { MtimeNs = file.GetProperty("MtimeNs").GetInt64() });
        }
        return files;
    }

    internal static byte[] EncodeExternal(IReadOnlyDictionary<string,long> paths)
    {
        using var output = new MemoryStream();
        using var writer = new BinaryWriter(output);
        writer.Write((byte)1);
        writer.Write7BitEncodedInt(paths.Count);
        foreach (var pair in paths)
        {
            writer.Write(pair.Key);
            writer.Write(pair.Value);
        }
        return IndexDatabase.Compress(output.GetBuffer().AsSpan(0, (int)output.Length));
    }

    internal static IReadOnlyDictionary<string,long> External(byte[] bytes)
    {
        try
        {
            var data = IndexDatabase.Expand(bytes);
            var paths = new Dictionary<string,long>();
            if (data.Length > 0 && data[0] == 1)
            {
                using var stream = new MemoryStream(data);
                using var reader = new SnapshotDecoder(stream, CancellationToken.None);
                reader.ReadByte();
                var count = reader.Read7BitEncodedInt();
                if (count is < 0 or > IndexSnapshotValidator.MaximumCollectionItems) throw new InvalidDataException();
                for (var i = 0; i < count; i++) paths.Add(reader.ReadString(), reader.ReadInt64());
                if (stream.Position != stream.Length) throw new InvalidDataException();
            }
            else
            {
                using var doc = JsonDocument.Parse(data);
                foreach (var pair in doc.RootElement.EnumerateObject()) paths.Add(pair.Name,pair.Value.GetInt64());
            }
            return paths;
        }
        catch (Exception error) when (error is ArgumentException or InvalidDataException or IOException or FormatException
            or JsonException or InvalidOperationException or OverflowException)
        {
            throw new IndexStoreException("INDEX_INVALID_SNAPSHOT", "Invalid external inputs.", error);
        }
    }
}
