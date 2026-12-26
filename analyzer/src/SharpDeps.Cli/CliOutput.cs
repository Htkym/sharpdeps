namespace SharpDeps.Cli;

using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;
using SharpDeps.Mcp;

public static partial class CliApplication
{
    private sealed record CliIssue(string Code, string Message);
    private sealed record CliReport(string ApiVersion, string? Command, string RequestId,
        CliIndexDiagnostic? IndexDiagnostic, CliIssue[] Errors);

    [JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonSerializable(typeof(CliReport))]
    private partial class ReportJson : JsonSerializerContext;

    private static async Task<int> ReportErrorAsync(Exception error, TextWriter stdout, string[] args,
        CliArguments? options)
    {
        var (code, exit) = error is CliIndexException failure ? (failure.Code, failure.ExitCode) : GraphFailure(error);
        var message = Message(code, error);
        var diagnostic = options?.Command == "sync" ? CliIndexDiagnostics.Get(error) : null;
        if (args.Contains("--json"))
            await stdout.WriteLineAsync(JsonSerializer.Serialize(new CliReport("1", options?.Command,
                options?.RequestId ?? "cli", diagnostic, [new(code, message)]), ReportJson.Default.CliReport));
        else await stdout.WriteLineAsync(message);
        return exit;
    }

    internal static CliFailure? ToolError(CliArguments host, CliWorkspace workspace, string tool, JsonElement input)
    {
        if (tool == "sync" && !(input.TryGetProperty("checkOnly", out var check) && check.GetBoolean()))
            return host.Has("trusted") && host.Has("allow-mutations") ? null : new("MCP_MUTATIONS_DISABLED", 5);
        if (!host.Has("trusted") && (tool == "read" ||
            tool == "inspect" && input.TryGetProperty("includeDiagnostics", out var include) && include.GetBoolean()))
            return new("WORKSPACE_UNTRUSTED", 5);
        return File.Exists(workspace.IndexPath) ? null : new("INDEX_MISSING", 3);
    }

    internal static string Message(string code, Exception error) => code + (code switch
    {
        "CLI_RESTORE_REQUIRED" or "CLI_SEMANTIC_LOAD_INCOMPLETE" => ": run dotnet restore, resolve build errors and run sharpdeps sync --trusted.",
        "WORKTREE_REQUIRES_LOCAL_INDEX" => ": use --local-index for an independent worktree index.",
        "INDEX_MISSING" => ": run sharpdeps sync --trusted in the workspace.",
        "WORKSPACE_UNTRUSTED" => ": use --trusted only for a trusted workspace.",
        "MCP_MUTATIONS_DISABLED" => ": authorized builds require sharpdeps mcp --trusted --allow-mutations.",
        "WORKTREE_WATCH_REQUIRES_LOCAL_INDEX" => ": use sync --trusted here or watch --trusted --local-index.",
        "WORKTREE_BASE_CHANGED" => ": run sharpdeps sync --trusted in this worktree.",
        "INDEX_OPEN_FAILED" => ": check the saved index and directory permissions.",
        "TIMEOUT" => ": run 'sharpdeps sync --check' before retrying.",
        "SYMBOL_AMBIGUOUS" or "SYMBOL_NOT_FOUND" or "QUERY_ARGUMENT_INVALID" when error is IndexStoreException => ": " + error.Message,
        "SOURCE_CHANGED_SINCE_STAGING" => ": source changed. Run sharpdeps sync --trusted to refresh.",
        _ when error is McpArgumentException => ": " + error.Message,
        _ when error is IndexStoreException && code.Contains("SCHEMA", StringComparison.Ordinal) => ": " + error.Message,
        _ => ""
    });

    internal static (string Code, int ExitCode) GraphFailure(Exception error) => error switch
    {
        CliFailure failure => (failure.Code, failure.ExitCode),
        IndexStoreException failure => (failure.Code, ExitFor(failure.Code)),
        OperationCanceledException => ("CANCELLED", 130),
        ArgumentException => ("ARGUMENT_INVALID", 2),
        SqliteException { SqliteErrorCode: SQLitePCL.raw.SQLITE_CANTOPEN } => ("INDEX_OPEN_FAILED", 5),
        IOException or UnauthorizedAccessException => ("ROOT_ACCESS_DENIED", 5),
        _ => ("INTERNAL_ERROR", 7)
    };

    internal static int ExitFor(string code) => code switch
    {
        "CANCELLED" => 130,
        "WORKSPACE_UNTRUSTED" or "INDEX_UNTRUSTED" or "ROOT_ACCESS_DENIED" or "INDEX_OPEN_FAILED" or "INVALID_SOURCE_ENCODING" => 5,
        "UPDATE_REQUIRED" or "FRESHNESS_UNVERIFIED" or "FRESHNESS_REQUIREMENT_NOT_MET" or "SOURCE_CHANGED_SINCE_SNAPSHOT"
            or "INDEX_NO_SNAPSHOT" or "INDEX_NOT_FOUND" => 3,
        "SYMBOL_NOT_FOUND" or "SYMBOL_AMBIGUOUS" or "QUERY_ARGUMENT_INVALID" or "HTTP_GET_DECLARATION_NOT_FOUND" => 2,
        "QUERY_TIMEOUT" or "PREPARATION_TIMEOUT" or "REQUEST_TIMEOUT" or "INDEX_PREPARATION_BUSY" or "INCOMPLETE_RESULT" or "OUTPUT_BUDGET_TOO_SMALL" => 4,
        "COORDINATOR_SUPERSEDED" => 3,
        _ when code.StartsWith("COORDINATOR_", StringComparison.Ordinal) => 6,
        _ when code.Contains("CURSOR", StringComparison.Ordinal) || code.StartsWith("INDEX_", StringComparison.Ordinal) => 6,
        _ => 4
    };

    private static async Task<int> SyncReply(TextWriter output, CliArguments options, CoordinatorResult result)
    {
        await output.WriteLineAsync(options.Has("json") ? SyncJson(result, options.RequestId) : SyncText(result));
        return 0;
    }

    private static string SyncText(CoordinatorResult result)
        => $"{result.UpdateMode} (epoch: {result.Generation}) {result.Files} files, {result.Nodes} symbols, {result.Edges} edges" +
            (result.SyntaxOnly ? " (Partial, cli.fallbackSyntaxOnly, run dotnet restore and sharpdeps sync --trusted)" : "");

    private static string SyncJson(CoordinatorResult result, string requestId)
    {
        using var stream = new MemoryStream();
        using (var json = new Utf8JsonWriter(stream))
        {
            json.WriteStartObject();
            json.WriteString("requestId", requestId);
            json.WriteString("syncMode", result.UpdateMode);
            json.WriteString("coverage",result.Coverage);
            if (result.SyntaxOnly)
            {
                json.WriteStartArray("diagnostics");
                json.WriteStringValue("cli.fallbackSyntaxOnly");
                json.WriteEndArray();
            }
            json.WriteString("workspaceId", result.WorkspaceId);
            json.WriteString("snapshotId", result.SnapshotId);
            json.WriteNumber("epoch", result.Generation);
            json.WriteNumber("files", result.Files);
            json.WriteNumber("nodes", result.Nodes);
            json.WriteNumber("edges", result.Edges);
            json.WriteEndObject();
        }
        return System.Text.Encoding.UTF8.GetString(stream.GetBuffer(), 0, (int)stream.Length);
    }

    private static CoordinatorUpdate WithWorkspace(CoordinatorUpdate update, Guid uuid)
        => update with { Options = update.Options with { WorkspaceUuid = uuid } };
}
