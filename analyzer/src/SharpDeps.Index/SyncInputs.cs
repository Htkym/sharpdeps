namespace SharpDeps.Index;

using System.Globalization;
using System.Buffers;
using SQLitePCL;

internal sealed record SyncInputs(string WorkspaceId, string SnapshotId, long Generation, HarnessCoverage Coverage,
    int NodeCount, int EdgeCount, string OptionsHash, IReadOnlyList<IndexFile> Files,
    IReadOnlyDictionary<string,long> ExternalInputs, string? TrackedKey)
{
    internal static string ComputeManifestHash(IReadOnlyList<IndexFile> files)
    {
        for (var i = 1; i < files.Count; i++)
        {
            if (string.CompareOrdinal(files[i - 1].SourceId, files[i].SourceId) < 0) continue;
            var ordered = files.ToArray();
            Array.Sort(ordered, static (a,b) => string.CompareOrdinal(a.SourceId, b.SourceId));
            files = ordered;
            break;
        }
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var json = new ManifestWriter(hash, stackalloc byte[512]);
        json.Write("["u8);
        for (var i = 0; i < files.Count; i++)
        {
            var file = files[i];
            if (i != 0) json.Write(","u8);
            json.Write("{\"sourceId\":\""u8);
            json.Text(file.SourceId);
            json.Write("\",\"relativePath\":\""u8);
            json.Text(file.RelativePath);
            json.Write("\",\"kind\":\""u8);
            json.Text(file.Kind);
            json.Write("\",\"contentHash\":\""u8);
            json.Text(file.ContentHash);
            json.Write("\",\"byteLength\":"u8);
            json.Number(file.ByteLength);
            json.Write(",\"utf16Length\":"u8);
            if (file.Utf16Length is int length) json.Number(length);
            else json.Write("null"u8);
            json.Write(file.Deleted ? ",\"deleted\":true,\"mtimeNs\":0}"u8 : ",\"deleted\":false,\"mtimeNs\":0}"u8);
        }
        json.Write("]"u8);
        json.Flush();
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    private ref struct ManifestWriter(IncrementalHash hash, Span<byte> storage)
    {
        private readonly Span<byte> buffer = storage;
        private static readonly SearchValues<char> Plain = SearchValues.Create(
            "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789 -_./:()[]{}@#,!");
        private int used;

        internal void Flush()
        {
            hash.AppendData(buffer[..used]);
            used = 0;
        }

        internal void Write(scoped ReadOnlySpan<byte> bytes)
        {
            if (bytes.Length > buffer.Length - used) Flush();
            if (bytes.Length > buffer.Length) hash.AppendData(bytes);
            else
            {
                bytes.CopyTo(buffer[used..]);
                used += bytes.Length;
            }
        }

        internal void Text(string value)
        {
            if (value.Length > buffer.Length || value.AsSpan().ContainsAnyExcept(Plain))
                Write(JsonEncodedText.Encode(value).EncodedUtf8Bytes);
            else
            {
                if (value.Length > buffer.Length - used) Flush();
                used += Encoding.UTF8.GetBytes(value, buffer[used..]);
            }
        }

        internal void Number(long value)
        {
            if (buffer.Length - used < 20) Flush();
            if (!value.TryFormat(buffer[used..], out var written, provider: CultureInfo.InvariantCulture))
                throw new InvalidDataException();
            used += written;
        }
    }

    internal static SyncInputs Load(string indexPath, Guid workspace, CancellationToken token = default)
    {
        using var reader = IndexReader.Open(indexPath, workspace, token);
        return Read(reader, token);
    }

    internal static SyncInputs Read(IndexReader reader, CancellationToken token)
    {
        var coverage = Count("coverage");
        var nodes = Count("node_count");
        var edges = Count("edge_count");
        if (!Enum.IsDefined((HarnessCoverage)coverage) ||
            nodes is < 0 or > MaximumCollectionItems ||
            edges is < 0 or > MaximumCollectionItems ||
            reader.Meta("snapshot_id") is not string snapshot || string.IsNullOrWhiteSpace(snapshot) ||
            reader.Meta("options_hash") is not string options)
            throw Invalid();
        return new((string)reader.Meta("workspace_id"), snapshot, reader.Generation, (HarnessCoverage)coverage,
            nodes, edges, options, reader.Files(token), reader.ExternalInputs, reader.TrackedKey);

        int Count(string key) => reader.Meta(key) is string value && int.TryParse(value, CultureInfo.InvariantCulture, out var number)
            ? number : throw Invalid();
        static IndexStoreException Invalid() => InvalidSnapshot("Invalid sync metadata.");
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

    private sealed class Cached<T>(string key, Func<byte[],T> decode)
    {
        private sealed record Entry(byte[] Source, T Value);
        private volatile Entry? recent;

        internal T Read(IndexReader database, bool overlay = false)
        {
            var table = overlay ? "delta.meta" : "main.meta";
            using var command = database.Command($"SELECT value FROM {table} WHERE key=$key", ("$key", key));
            using var row = command.ExecuteReader();
            if (!row.Read() || raw.sqlite3_column_type(row.Handle, 0) != raw.SQLITE_BLOB)
                throw InvalidSnapshot($"Invalid {key}.");
            return Read(raw.sqlite3_column_blob(row.Handle, 0));
        }

        internal T Read(ReadOnlySpan<byte> data)
        {
            if (recent is { } hit && data.SequenceEqual(hit.Source)) return hit.Value;
            var source = data.ToArray();
            var value = decode(source);
            recent = new(source, value);
            return value;
        }
    }

    internal sealed record SourceManifest(long Generation, string SnapshotId, IndexFile[] Sources);

    internal static void ReadAhead(string path, Guid workspace, Func<IndexFile,bool> changed,
        Action<SourceManifest> verify, CancellationToken token)
    {
        IndexPaths.RejectLinks(path + "-wal");
        IndexPaths.RejectLinks(path + "-shm");
        IndexDatabase.InspectHeader(path);
        using var provider = new SqliteConnection();
        var status = raw.sqlite3_open_v2(path, out var database, raw.SQLITE_OPEN_READONLY | raw.SQLITE_OPEN_PRIVATECACHE, null);
        using (database)
        {
            if (status != raw.SQLITE_OK || raw.sqlite3_busy_timeout(database, 10) != raw.SQLITE_OK ||
                raw.sqlite3_exec(database, "PRAGMA trusted_schema=OFF") != raw.SQLITE_OK) return;
            var prepared = raw.sqlite3_prepare_v2(database, """
                SELECT CAST(e.value AS INTEGER),s.value,m.value,d.value FROM main.meta e,main.meta s,main.meta m,main.meta d
                WHERE e.key='state_epoch' AND s.key='snapshot_id' AND m.key='manifest_files' AND d.key='manifest_documents'
                    AND typeof(s.value)='text' AND length(s.value) BETWEEN 1 AND 256
                    AND typeof(m.value)='blob' AND length(m.value) BETWEEN 2 AND 67108864
                    AND typeof(d.value)='blob' AND length(d.value) BETWEEN 2 AND 67108864
                    AND (SELECT value FROM main.meta WHERE key='schema_version')='6'
                    AND (SELECT value FROM main.meta WHERE key='workspace_id')=?1
                """, out var row);
            using (row)
            {
                if (prepared != raw.SQLITE_OK || raw.sqlite3_bind_text(row, 1, HarnessIdentity.WorkspaceId(workspace)) != raw.SQLITE_OK ||
                    raw.sqlite3_step(row) != raw.SQLITE_ROW) return;
                var files = manifest.Read(raw.sqlite3_column_blob(row, 2));
                var docs = DecodeManifest(raw.sqlite3_column_blob(row, 3).ToArray(), false);
                if (!docs.Any(file => file is { Kind: "markdown" } && changed(file))) return;
                var saved = new SourceManifest(raw.sqlite3_column_int64(row, 0), raw.sqlite3_column_text(row, 1).utf8_to_string(),
                    files.OfType<IndexFile>().Where(file => !file.IsStored && file.Kind != "markdown").ToArray());
                var preparation = Task.Run(() => MarkdownBindings.Prepare(database, token), token);
                try { verify(saved); }
                finally
                {
                    try { preparation.GetAwaiter().GetResult(); }
                    catch (Exception error) when (SnapshotDecoder.Malformed(error)) { }
                }
            }
        }
    }

    private static readonly Cached<IndexFile?[]> manifest = new("manifest_files", data => DecodeManifest(data, true));
    private static readonly Cached<IReadOnlyDictionary<string,long>> external = new("inputs", DecodeExternal);

    internal static IReadOnlyDictionary<string,long> External(IndexReader reader) => external.Read(reader);

    internal static IndexFile[] Manifest(IndexReader reader, byte[] documents, bool overlay = false)
    {
        var entries = manifest.Read(reader, overlay);
        var docs = DecodeManifest(documents, false);
        var files = new IndexFile[entries.Length];
        var index = 0;
        for (var i = 0; i < files.Length; ++i)
        {
            if (entries[i] is { } file) files[i] = file;
            else if (index < docs.Length && docs[index++] is { Kind: "markdown" } doc) files[i] = doc;
            else throw InvalidSnapshot("Missing document.");
        }
        if (index != docs.Length) throw InvalidSnapshot("Unexpected document.");
        return files;
    }

    private static T Decode<T>(byte[] bytes, int version, string message, Func<SnapshotDecoder,T> decode)
    {
        try
        {
            using var reader = new SnapshotDecoder(IndexDatabase.Expand(bytes));
            if (reader.ReadByte() != version) throw new InvalidDataException();
            var result = decode(reader);
            if (!reader.AtEnd) throw new InvalidDataException();
            return result;
        }
        catch (Exception error) when (SnapshotDecoder.Malformed(error) || error is InvalidOperationException)
        {
            throw InvalidSnapshot(message, error);
        }
    }

    private static IndexFile?[] DecodeManifest(byte[] bytes, bool split)
        => Decode(bytes, split ? 4 : 2, "Invalid input manifest.", reader => reader.RequiredItems<IndexFile?>(() =>
        {
            var key = split ? reader.ReadByte() : 0;
            if (key > 2) throw new InvalidDataException();
            if (key == 1) return null;
            var sourceId = key == 2 ? null : reader.ReadString();
            var path = reader.ReadString();
            var kind = reader.Required();
            var hash = Convert.ToHexStringLower(reader.Slice(32).AsSpan());
            var length = reader.ReadInt64();
            var utf16 = reader.ReadInt32();
            if (utf16 < -1 || split == (kind == "markdown")) throw new InvalidDataException();
            return new IndexFile(sourceId ?? SourcePrefix + path, path, kind, hash, length,
                utf16 == -1 ? null : utf16, reader.ReadBoolean()) { MtimeNs = reader.ReadInt64() };
        }));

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

    private static IReadOnlyDictionary<string,long> DecodeExternal(byte[] bytes)
        => Decode(bytes, 1, "Invalid external inputs.", reader =>
        {
            var count = reader.Read7BitEncodedInt();
            if (count is < 0 or > MaximumCollectionItems) throw new InvalidDataException();
            var paths = new Dictionary<string,long>();
            for (var i = 0; i < count; i++) paths.Add(reader.ReadString(), reader.ReadInt64());
            return paths.AsReadOnly();
        });
}
