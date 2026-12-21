namespace SharpDeps.Index;

using SharpDeps.Analysis.Core.Diagnostics;

using System.Security.Cryptography;
using System.Text.Json;

/// <summary>Serialized outside the write transaction so caller mutations cannot change staged facts.</summary>
public sealed class IndexStage
{
    internal static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    private readonly byte[] serialized;
    private IndexStage(byte[] serialized, string manifestHash) { this.serialized = serialized; ManifestHash = manifestHash; }
    public string ManifestHash { get; }
    public static IndexStage Create(IndexSnapshot snapshot)
    {
        using var metrics = PhaseMetrics.Measure("stage.create");
        byte[] serialized;
        using (PhaseMetrics.Measure("stage.serialize"))
            serialized = JsonSerializer.SerializeToUtf8Bytes(snapshot, Json);
        if (PhaseMetrics.Enabled)
            PhaseMetrics.Count("serialized.utf8-bytes", serialized.Length);
        return new IndexStage(serialized, ComputeManifestHash(snapshot.Files));
    }
    internal IndexSnapshot Materialize() => JsonSerializer.Deserialize<IndexSnapshot>(serialized, Json)!;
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
                if (json.BytesPending >= 32768) json.Flush();
            }
            json.WriteEndArray();
        }
        stream.FlushFinalBlock();
        return Convert.ToHexStringLower(hash.Hash!);
    }
}
