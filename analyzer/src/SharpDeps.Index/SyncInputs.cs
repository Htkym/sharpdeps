namespace SharpDeps.Index;

using System.Globalization;

internal sealed record SyncInputs(string WorkspaceId, string SnapshotId, long Generation, HarnessCoverage Coverage,
    int NodeCount, int EdgeCount, string OptionsHash, IReadOnlyList<IndexFile> Files,
    IReadOnlyDictionary<string,long> ExternalInputs, string? TrackedKey)
{
    internal static string ComputeManifestHash(IReadOnlyList<IndexFile> files)
    {
        using var hash = SHA256.Create();
        using var stream = new CryptoStream(Stream.Null, hash, CryptoStreamMode.Write);
        using (var json = new Utf8JsonWriter(stream))
        {
            json.WriteStartArray();
            var ordered = files.ToArray();
            Array.Sort(ordered, static (a,b) => string.CompareOrdinal(a.SourceId, b.SourceId));
            foreach (var file in ordered)
            {
                json.WriteStartObject();
                json.WriteString("sourceId"u8, file.SourceId);
                json.WriteString("relativePath"u8, file.RelativePath);
                json.WriteString("kind"u8, file.Kind);
                json.WriteString("contentHash"u8, file.ContentHash);
                json.WriteNumber("byteLength"u8, file.ByteLength);
                if (file.Utf16Length is int length) json.WriteNumber("utf16Length"u8, length);
                else json.WriteNull("utf16Length"u8);
                json.WriteBoolean("deleted"u8, file.Deleted);
                json.WriteNumber("mtimeNs"u8, 0);
                json.WriteEndObject();
                if (json.BytesPending >= 4096) json.Flush();
            }
            json.WriteEndArray();
        }
        stream.FlushFinalBlock();
        return Convert.ToHexStringLower(hash.Hash!);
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
            if (!row.Read() || SQLitePCL.raw.sqlite3_column_type(row.Handle, 0) != SQLitePCL.raw.SQLITE_BLOB)
                throw InvalidSnapshot($"Invalid {key}.");
            var data = SQLitePCL.raw.sqlite3_column_blob(row.Handle, 0);
            if (recent is { } hit && data.SequenceEqual(hit.Source)) return hit.Value;
            var source = data.ToArray();
            var value = decode(source);
            recent = new(source, value);
            return value;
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
