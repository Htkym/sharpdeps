namespace SharpDeps.Index;

using System.Globalization;
using SharpDeps.Analysis.Contracts.Harness;

internal sealed record SyncInputs(string WorkspaceId, string SnapshotId, long Generation, HarnessCoverage Coverage,
    int NodeCount, int EdgeCount, string OptionsHash, IReadOnlyList<IndexFile> Files,
    IReadOnlyDictionary<string,long> ExternalInputs, string? TrackedKey)
{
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
            nodes is < 0 or > IndexSnapshotValidator.MaximumCollectionItems ||
            edges is < 0 or > IndexSnapshotValidator.MaximumCollectionItems ||
            reader.Meta("snapshot_id") is not string snapshot || string.IsNullOrWhiteSpace(snapshot) ||
            reader.Meta("options_hash") is not string options)
            throw Invalid();
        return new((string)reader.Meta("workspace_id"), snapshot, reader.Generation, (HarnessCoverage)coverage,
            nodes, edges, options, reader.Files(token), reader.ExternalInputs, reader.TrackedKey);

        int Count(string key) => reader.Meta(key) is string value && int.TryParse(value, CultureInfo.InvariantCulture, out var number)
            ? number : throw Invalid();
        static IndexStoreException Invalid() => new("INDEX_INVALID_SNAPSHOT", "Invalid sync metadata.");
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
                throw new IndexStoreException("INDEX_INVALID_SNAPSHOT", $"Invalid {key}.");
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

    private static IReadOnlyDictionary<string,long> DecodeExternal(byte[] bytes)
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
            return paths.AsReadOnly();
        }
        catch (Exception error) when (error is ArgumentException or InvalidDataException or IOException or FormatException
            or InvalidOperationException or OverflowException)
        {
            throw new IndexStoreException("INDEX_INVALID_SNAPSHOT", "Invalid external inputs.", error);
        }
    }
}
