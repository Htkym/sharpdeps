namespace SharpDeps.Cli;

using System.Buffers.Binary;
using System.IO.Pipes;
using System.Globalization;
using System.Text.Json.Serialization;

// Dedicated local IPC. No stdio, shell command, source text, or cursor key crosses this boundary.
internal sealed record CoordinatorOwner(int Protocol, Guid Instance, Guid WorkspaceUuid,
    string Root, string IndexPath, string Endpoint, int ProcessId, string ProcessStartUtc);
internal sealed record CoordinatorRequest(int Protocol, Guid Instance, Guid WorkspaceUuid,
    string RequestId, string Operation, string Root, string IndexPath, bool Trusted, string[] Arguments);
internal sealed record CoordinatorResult(string WorkspaceId, string SnapshotId, long Generation,
    string Coverage, string UpdateMode, int Files, int Nodes, int Edges)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool SyntaxOnly { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CliIndexDiagnostic? IndexDiagnostic { get; init; }
}
internal sealed record CoordinatorReply(int Protocol, Guid Instance, string RequestId, long Revision,
    long DesiredRevision, string State, CoordinatorResult? Result, string? ErrorCode)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CliIndexDiagnostic? IndexDiagnostic { get; init; }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, AllowDuplicateProperties = false, MaxDepth = 8)]
[JsonSerializable(typeof(CoordinatorOwner))]
internal partial class CoordinatorJson : JsonSerializerContext;

internal static class CoordinatorProtocol
{
    internal const int Version = 1;
    internal const int MaximumFrameBytes = 64 * 1024;

    private static System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> Message<T>()
        => (System.Text.Json.Serialization.Metadata.JsonTypeInfo<T>)CoordinatorJson.Default.GetTypeInfo(typeof(T))!;

    internal static async Task WriteAsync<T>(Stream stream, T value, CancellationToken token)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value, Message<T>());
        if (bytes.Length > MaximumFrameBytes) throw new CliFailure("COORDINATOR_FRAME_INVALID", 6);
        var header = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(header, bytes.Length);
        await stream.WriteAsync(header, token);
        await stream.WriteAsync(bytes, token);
        await stream.FlushAsync(token);
    }

    internal static async Task<T> ReadAsync<T>(Stream stream, CancellationToken token)
    {
        var header = new byte[4];
        await stream.ReadExactlyAsync(header, token);
        var size = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (size is < 2 or > MaximumFrameBytes) throw new CliFailure("COORDINATOR_FRAME_INVALID", 6);
        var bytes = new byte[size];
        await stream.ReadExactlyAsync(bytes, token);
        return Decode<T>(bytes);
    }

    internal static T Decode<T>(byte[] bytes)
    {
        try
        {
            if (!System.Text.Unicode.Utf8.IsValid(bytes)) throw new CliFailure("COORDINATOR_FRAME_INVALID", 6);
            return JsonSerializer.Deserialize(bytes, Message<T>())
                ?? throw new CliFailure("COORDINATOR_FRAME_INVALID", 6);
        }
        catch (JsonException) { throw new CliFailure("COORDINATOR_FRAME_INVALID", 6); }
    }

    internal static CoordinatorOwner? Discover(string root, string indexPath, Guid uuid)
        => ReadOwner(MetadataPath(indexPath), root, indexPath, uuid);

    internal static bool Released(string root, string indexPath, Guid uuid)
        => ReadOwner(MetadataPath(indexPath) + ".released", root, indexPath, uuid) != null;

    private static CoordinatorOwner? ReadOwner(string path, string root, string indexPath, Guid uuid)
    {
        CliPaths.RejectLinks(Path.GetDirectoryName(path)!);
        var attributes = new FileInfo(path).Attributes;
        if (attributes == (FileAttributes)(-1)) return null;
        if ((attributes & FileAttributes.ReparsePoint) != 0) throw new CliFailure("PATH_LINK_FORBIDDEN", 5);
        byte[] bytes;
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (stream.Length is < 2 or > 8192) throw new CliFailure("COORDINATOR_OWNER_INVALID", 6);
            bytes = new byte[checked((int)stream.Length)];
            stream.ReadExactly(bytes);
        }
        catch (FileNotFoundException) { return null; }
        var owner = Decode<CoordinatorOwner>(bytes);
        if (owner.Protocol != Version) throw new CliFailure("COORDINATOR_PROTOCOL_MISMATCH", 6);
        if (owner.Instance == Guid.Empty || owner.WorkspaceUuid != uuid || !CliPaths.SamePath(owner.Root, root) || !CliPaths.SamePath(owner.IndexPath, indexPath)
            || owner.Endpoint != "sharpdeps-" + owner.Instance.ToString("N") || owner.ProcessId < 1
            || !DateTimeOffset.TryParseExact(owner.ProcessStartUtc, "O", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
            throw new CliFailure("COORDINATOR_OWNER_INVALID", 6);
        return owner;
    }

    internal static string MetadataPath(string indexPath) => indexPath + ".owner.json";

    internal static void Retire(CoordinatorOwner owner)
    {
        var path = MetadataPath(owner.IndexPath);
        var history = path + ".released";
        try
        {
            if (Discover(owner.Root, owner.IndexPath, owner.WorkspaceUuid) != owner) return;
            var previous = ReadOwner(history, owner.Root, owner.IndexPath, owner.WorkspaceUuid);
            File.Move(path, history, overwrite: previous != null);
        }
        catch (Exception error) when (error is CliFailure or IOException or UnauthorizedAccessException) { }
    }

    internal static void Publish(CoordinatorOwner owner)
    {
        var path = MetadataPath(owner.IndexPath);
        CliPaths.RejectLinks(path);
        var temporary = path + "." + owner.Instance.ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, owner, CoordinatorJson.Default.CoordinatorOwner);
            }
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(temporary, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            CliPaths.RejectLinks(path);
            File.Move(temporary, path, overwrite: true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    internal static async Task<CoordinatorReply?> TrySendAsync(CoordinatorOwner owner,
        CoordinatorRequest request, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (owner.ProcessId != Environment.ProcessId)
        {
            try
            {
                using var process = System.Diagnostics.Process.GetProcessById(owner.ProcessId);
                if (process.HasExited) return null;
            }
            catch (ArgumentException) { return null; }
            catch (InvalidOperationException) { return null; }
            catch (System.ComponentModel.Win32Exception) { }
        }
        using var pipe = new NamedPipeClientStream(".", owner.Endpoint, PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        try { await pipe.ConnectAsync(750, token); }
        catch (TimeoutException) { return null; } // Metadata alone does not prove whether the lease is free.
        try
        {
            await WriteAsync(pipe, request, token);
            var reply = await ReadAsync<CoordinatorReply>(pipe, token);
            if (reply.Protocol != Version || reply.Instance != owner.Instance || reply.RequestId != request.RequestId
                || reply.Revision < 0 || reply.DesiredRevision < reply.Revision
                || reply.State is not ("idle" or "updating" or "dirty" or "degraded" or "stopping")
                || (reply.Result is null && reply.ErrorCode is null && request.Operation != "status"))
                throw new CliFailure("COORDINATOR_REPLY_INVALID", 6);
            return reply;
        }
        catch (IOException) when (!token.IsCancellationRequested)
        { throw new CliFailure("COORDINATOR_RESULT_UNKNOWN", 6); }
    }
}
