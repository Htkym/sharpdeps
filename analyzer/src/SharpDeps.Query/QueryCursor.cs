namespace SharpDeps.Query;

using System.Buffers;
using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

internal sealed class QueryCursor
{
    private sealed record State(string Workspace, string Snapshot, long Generation, string Filter, int Offset);
    private const int MaxCursorLength = 4096;
    private static readonly byte[] ProcessKey = RandomNumberGenerator.GetBytes(32);
    private readonly byte[] key;
    public QueryCursor(byte[]? key)
    {
        if (key is not null && key.Length != 32) throw new ArgumentException("Cursor keys must contain 32 bytes.");
        this.key = (key ?? ProcessKey).ToArray();
    }
    public string Encode(QuerySnapshot snapshot, string filter, int offset)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new State(snapshot.WorkspaceId, SnapshotKey(snapshot.Id),
            snapshot.Generation, filter, offset));
        return Convert.ToBase64String(bytes) + "." + Convert.ToBase64String(HMACSHA256.HashData(key, bytes));
    }
    public (int Offset, string? Error) Decode(string cursor, QuerySnapshot snapshot, string filter)
    {
        if (cursor.Length > MaxCursorLength) return (0, "INVALID_CURSOR");
        var separator = cursor.IndexOf('.');
        if (separator < 0) return (0, "INVALID_CURSOR");
        Span<byte> signature = stackalloc byte[HMACSHA256.HashSizeInBytes];
        if (Base64.DecodeFromChars(cursor.AsSpan(separator + 1), signature, out _, out var signatureLength) != OperationStatus.Done
            || signatureLength != signature.Length)
            return (0, "INVALID_CURSOR");
        Span<byte> payload = stackalloc byte[MaxCursorLength / 4 * 3];
        if (Base64.DecodeFromChars(cursor.AsSpan(0, separator), payload, out _, out var payloadLength) != OperationStatus.Done)
            return (0, "INVALID_CURSOR");
        var bytes = payload[..payloadLength];
        if (!HMACSHA256.Verify(key, bytes, signature)) return (0, "INVALID_CURSOR");
        try
        {
            var state = JsonSerializer.Deserialize<State>(bytes);
            if (state is null || state.Offset < 0) return (0, "INVALID_CURSOR");
            if (state.Workspace != snapshot.WorkspaceId || state.Snapshot != SnapshotKey(snapshot.Id) || state.Generation != snapshot.Generation)
                return (0, "CURSOR_SNAPSHOT_EXPIRED");
            return state.Filter != filter ? (0, "CURSOR_FILTER_CHANGED") : (state.Offset, null);
        }
        catch (JsonException) { return (0, "INVALID_CURSOR"); }
    }
    private static string SnapshotKey(string id) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(id)));
    public static string Fingerprint(QueryRequest request) => Convert.ToHexString(SHA256.HashData(
        Encoding.UTF8.GetBytes(JsonSerializer.Serialize(request with { RequestId = "", Cursor = null }, QueryJson.Options))));
}
