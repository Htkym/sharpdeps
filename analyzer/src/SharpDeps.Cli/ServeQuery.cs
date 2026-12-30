namespace SharpDeps.Cli;

using System.Text.Json.Serialization;
using SharpDeps.Mcp;

public static partial class CliApplication
{
    internal static async Task<int> ServeQueryAsync(CliArguments host, Stream input, TextWriter output,
        CancellationToken token)
    {
        var options = new JsonSerializerOptions(Json)
        {
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
            AllowDuplicateProperties = false, MaxDepth = 8
        };
        var lines = new BoundedMcpInput(input, default);
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(token);
        CliWorkspace? workspace = null;
        IndexToolSession? session = null;
        try
        {
            while (true)
            {
                idle.CancelAfter(TimeSpan.FromSeconds(300));
                ReadOnlyMemory<byte>? line;
                try { line = await lines.ReadLineAsync(idle.Token); }
                catch (OperationCanceledException) when (!token.IsCancellationRequested) { return 0; }
                catch (IOException error)
                {
                    await Failure("invalid", error.Message == "MCP_INPUT_BUDGET_EXCEEDED"
                        ? "QUERY_INPUT_LIMIT" : "QUERY_INPUT_INVALID");
                    return 2;
                }
                idle.CancelAfter(Timeout.InfiniteTimeSpan);
                if (line == null) return 0;
                var id = "invalid";
                try
                {
                    var request = JsonSerializer.Deserialize<QuerySelection>(line.Value.Span, options)
                        ?? throw new JsonException();
                    if (request.RequestId is not { Length: > 0 and <= 128 } || request.RequestId.Any(char.IsControl))
                        throw new JsonException();
                    id = request.RequestId;
                    request.Validate();
                    var trusted = host.Has("trusted");
                    if (!trusted && (request.GitDiff != null || request.Text != null || request.Kind == "GeneratedSource"))
                        throw new CliFailure("WORKSPACE_UNTRUSTED", 5);
                    workspace ??= CliWorkspace.Resolve(host);
                    if (!File.Exists(workspace.IndexPath)) throw new CliFailure("INDEX_MISSING", 3);
                    var uuid = CliWorkspaceState.Open(workspace.BaseRoot, false).WorkspaceUuid;
                    session ??= new(workspace.IndexPath, workspace.OverlayPath);
                    var result = session.Access(uuid, token, (reader, cache) =>
                    {
                        var changes = request.GitDiff is { } reference
                            ? GitDiffSeedExtractor.Extract(reader, workspace.Root, reference, token) : null;
                        var reply = request.Run(reader, cache, workspace.OverlayPath, changes?.Sids, token);
                        if (changes?.Incomplete == true) reply.TruncationReasons.Add("PARTIAL_GIT_DIFF");
                        return reply;
                    });
                    await output.WriteLineAsync(JsonSerializer.Serialize(result, Json));
                }
                catch (Exception error) when (error is not OutOfMemoryException and not OperationCanceledException)
                {
                    await Failure(id, error is JsonException ? "QUERY_ARGUMENT_INVALID" : GraphFailure(error).Code);
                }
            }
        }
        finally { session?.Dispose(); }

        Task Failure(string id, string code) => output.WriteLineAsync(JsonSerializer.Serialize(
            new CliReport("1", "relations", id, null, [new(code, code)]), ReportJson.Default.CliReport));
    }
}
