namespace SharpDeps.Index;

using System.Text.Json;
using SharpDeps.Analysis.Contracts.Harness;
using SharpDeps.Analysis.Core.Identity;
using SQLitePCL;

internal sealed record SyncInputs(string WorkspaceId, string SnapshotId, long Generation, HarnessCoverage Coverage,
    int NodeCount, int EdgeCount, string OptionsHash, IReadOnlyList<IndexFile> Files,
    IReadOnlyDictionary<string,long> ExternalInputs)
{
    static SyncInputs() => Batteries_V2.Init();

    internal static SyncInputs Load(string indexPath, Guid workspace)
    {
        var path = IndexPaths.Absolute(indexPath);
        IndexDatabase.InspectHeader(path);
        IndexPaths.RejectLinks(path + "-wal");
        IndexPaths.RejectLinks(path + "-shm");
        var result = raw.sqlite3_open_v2(path, out var db, raw.SQLITE_OPEN_READONLY, null);
        using var connection = db;
        if (result != raw.SQLITE_OK) throw new IndexStoreException("INDEX_OPEN_FAILED","Cannot open the saved index.");
        raw.sqlite3_busy_timeout(db,5000);
        raw.sqlite3_exec(db, "PRAGMA trusted_schema=OFF; PRAGMA query_only=ON;");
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
                ({IndexDatabase.DocumentCatalogValid})
            """;
        result = raw.sqlite3_prepare_v2(db,query,out var statement);
        using var command = statement;
        if (result != raw.SQLITE_OK || raw.sqlite3_step(statement) != raw.SQLITE_ROW)
            throw new IndexStoreException("INDEX_INVALID_SNAPSHOT","Cannot read sync inputs.");
        int Number(int column) => raw.sqlite3_column_int(statement,column);
        string Text(int column) => raw.sqlite3_column_type(statement, column) == raw.SQLITE_TEXT
            ? raw.sqlite3_column_text(statement,column).utf8_to_string()
            : throw new IndexStoreException("INDEX_INVALID_SNAPSHOT","Missing sync metadata.");
        if (Number(0) != IndexDatabase.CurrentSchemaVersion || Number(1) != IndexDatabase.ApplicationId || Text(2) != "5")
            throw new IndexStoreException("INDEX_SCHEMA_UNSUPPORTED","Unsupported index schema.");
        var uuid = HarnessIdentity.WorkspaceId(workspace);
        if (Text(3) != uuid) throw new IndexStoreException("INDEX_WORKSPACE_MISMATCH","The persisted workspace UUID differs.");
        if (!long.TryParse(Text(4), out var generation) || generation < 0)
            throw new IndexStoreException("INDEX_INVALID_SNAPSHOT","Invalid generation.");
        if (generation == 0) throw new IndexStoreException("INDEX_NO_SNAPSHOT","No committed snapshot.");
        if (Number(12) != 1 || !int.TryParse(Text(6), out var coverage) || !Enum.IsDefined((HarnessCoverage)coverage) ||
            !int.TryParse(Text(7), out var nodes) || nodes is < 0 or > IndexSnapshotValidator.MaximumCollectionItems ||
            !int.TryParse(Text(8), out var edges) || edges is < 0 or > IndexSnapshotValidator.MaximumCollectionItems ||
            string.IsNullOrWhiteSpace(Text(5)))
            throw new IndexStoreException("INDEX_INVALID_SNAPSHOT","Invalid sync metadata.");
        return new(uuid,Text(5),generation,(HarnessCoverage)coverage,nodes,edges,Text(9),
            Manifest(raw.sqlite3_column_blob(statement,10).ToArray()),External(raw.sqlite3_column_blob(statement,11).ToArray()));
    }

    internal static byte[] EncodeManifest(IReadOnlyList<IndexFile> files)
    {
        using var output = new MemoryStream();
        using var writer = new SnapshotEncoder(output);
        writer.Write((byte)1);
        writer.Items(files, file =>
        {
            writer.Write(file.SourceId);
            writer.Write(file.RelativePath);
            writer.Text(file.Kind);
            writer.Write(file.ContentHash);
            writer.Write(file.ByteLength);
            writer.Write(file.Utf16Length ?? -1);
            writer.Write(file.Deleted);
            writer.Write(file.MtimeNs);
        });
        return output.ToArray();
    }

    internal static IReadOnlyList<IndexFile> Manifest(byte[] bytes)
    {
        var data = IndexDatabase.Expand(bytes);
        if (data.Length == 0 || data[0] != 1) return LegacyManifest(data);
        try
        {
            using var stream = new MemoryStream(data);
            using var reader = new SnapshotDecoder(stream, CancellationToken.None);
            reader.ReadByte();
            var files = reader.RequiredItems(() =>
            {
                var sourceId = reader.ReadString();
                var path = reader.ReadString();
                var kind = reader.Required();
                var hash = reader.ReadString();
                var length = reader.ReadInt64();
                var utf16 = reader.ReadInt32();
                if (utf16 < -1) throw new InvalidDataException();
                return new IndexFile(sourceId, path, kind, hash, length, utf16 == -1 ? null : utf16, reader.ReadBoolean())
                    { MtimeNs = reader.ReadInt64() };
            });
            if (stream.Position != stream.Length) throw new InvalidDataException();
            return files;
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

    internal static IReadOnlyDictionary<string,long> External(byte[] bytes)
    {
        using var doc = JsonDocument.Parse(IndexDatabase.Expand(bytes));
        var paths = new Dictionary<string,long>();
        foreach (var pair in doc.RootElement.EnumerateObject()) paths.Add(pair.Name,pair.Value.GetInt64());
        return paths;
    }
}
