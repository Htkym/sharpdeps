namespace SharpDeps.Index;

using System.Globalization;
using SharpDeps.Analysis.Contracts.Harness;
using SharpDeps.Analysis.Core.Identity;
using SQLitePCL;

internal sealed record SyncInputs(string WorkspaceId, string SnapshotId, long Generation, HarnessCoverage Coverage,
    int NodeCount, int EdgeCount, string OptionsHash, IReadOnlyList<IndexFile> Files,
    IReadOnlyDictionary<string,long> ExternalInputs, string? TrackedKey)
{
    static SyncInputs() => Batteries_V2.Init();

    internal static SyncInputs Load(string indexPath, Guid workspace) => Load(indexPath, Task.FromResult(workspace));

    internal static SyncInputs Load(string indexPath, Task<Guid> workspace, CancellationToken token = default)
    {
        var path = IndexPaths.Absolute(indexPath);
        IndexDatabase.InspectHeader(path);
        IndexPaths.RejectLinks(path + "-wal");
        IndexPaths.RejectLinks(path + "-shm");
        var result = raw.sqlite3_open_v2(path, out var db, raw.SQLITE_OPEN_READONLY, null);
        using (db)
        {
            if (result != raw.SQLITE_OK) throw new IndexStoreException("INDEX_OPEN_FAILED","Cannot open the saved index.");
            token.ThrowIfCancellationRequested();
            return ReadInputs(db, workspace);
        }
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

    private sealed record ManifestCache(byte[] Data, IndexFile?[] Entries);
    private static volatile ManifestCache? recent;

    internal static IReadOnlyList<IndexFile> Manifest(byte[] bytes, Func<byte[]> documents)
    {
        var stored = recent;
        if (stored == null || !stored.Data.AsSpan().SequenceEqual(bytes))
            recent = stored = new(bytes, DecodeManifest(bytes, true));
        var docs = DecodeManifest(documents(), false);
        var files = new IndexFile[stored.Entries.Length];
        var index = 0;
        for (var i = 0; i < files.Length; ++i)
        {
            if (stored.Entries[i] is { } file) files[i] = file;
            else if (index < docs.Length && docs[index++] is { Kind: "markdown" } doc) files[i] = doc;
            else throw new IndexStoreException("INDEX_INVALID_SNAPSHOT", "Missing document.");
        }
        if (index != docs.Length) throw new IndexStoreException("INDEX_INVALID_SNAPSHOT", "Unexpected document.");
        return files;
    }

    private static IndexFile?[] DecodeManifest(byte[] bytes, bool split)
    {
        try
        {
            using var stream = new MemoryStream(IndexDatabase.Expand(bytes));
            using var reader = new SnapshotDecoder(stream, CancellationToken.None);
            if (reader.ReadByte() != (split ? 4 : 2)) throw new InvalidDataException();
            var files = reader.RequiredItems<IndexFile?>(() =>
            {
                var key = split ? reader.ReadByte() : 0;
                if (key > 2) throw new InvalidDataException();
                if (key == 1) return null;
                var sourceId = key == 2 ? null : reader.ReadString();
                var path = reader.ReadString();
                var kind = reader.Required();
                var hash = ReadHash();
                var length = reader.ReadInt64();
                var utf16 = reader.ReadInt32();
                if (utf16 < -1 || split == (kind == "markdown")) throw new InvalidDataException();
                return new IndexFile(sourceId ?? SourcePrefix + path, path, kind, hash, length,
                    utf16 == -1 ? null : utf16, reader.ReadBoolean()) { MtimeNs = reader.ReadInt64() };
            });
            if (stream.Position != stream.Length) throw new InvalidDataException();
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
            using var stream = new MemoryStream(IndexDatabase.Expand(bytes));
            using var reader = new SnapshotDecoder(stream, CancellationToken.None);
            if (reader.ReadByte() != 1) throw new InvalidDataException();
            var count = reader.Read7BitEncodedInt();
            if (count is < 0 or > IndexSnapshotValidator.MaximumCollectionItems) throw new InvalidDataException();
            var paths = new Dictionary<string,long>();
            for (var i = 0; i < count; i++) paths.Add(reader.ReadString(), reader.ReadInt64());
            if (stream.Position != stream.Length) throw new InvalidDataException();
            return paths;
        }
        catch (Exception error) when (error is ArgumentException or InvalidDataException or IOException or FormatException
            or InvalidOperationException or OverflowException)
        {
            throw new IndexStoreException("INDEX_INVALID_SNAPSHOT", "Invalid external inputs.", error);
        }
    }
}
