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
        var buffer = new System.Buffers.ArrayBufferWriter<byte>(Math.Clamp(files.Count, 1, 8192) * 320);
        using (var json = new Utf8JsonWriter(buffer))
        {
            json.WriteStartArray();
            foreach (var file in files.OrderBy(f => f.SourceId, StringComparer.Ordinal))
            {
                json.WriteStartObject();
                json.WriteString("sourceId", file.SourceId);
                json.WriteString("relativePath", file.RelativePath);
                json.WriteString("kind", file.Kind);
                json.WriteString("contentHash", file.ContentHash);
                json.WriteNumber("byteLength", file.ByteLength);
                if (file.Utf16Length is int length) json.WriteNumber("utf16Length", length);
                else json.WriteNull("utf16Length");
                json.WriteBoolean("deleted", file.Deleted);
                json.WriteNumber("mtimeNs", 0);
                json.WriteEndObject();
            }
            json.WriteEndArray();
        }
        return Convert.ToHexStringLower(SHA256.HashData(buffer.WrittenSpan));
    }
}
