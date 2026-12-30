namespace SharpDeps.Cli;

using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;
using SharpDeps.Mcp;

public static partial class CliApplication
{
    private sealed record CliIssue(string Code, string Message, JsonElement? Choices = null);
    private sealed record CliReport(string ApiVersion, string? Command, string RequestId,
        CliIndexDiagnostic? IndexDiagnostic, CliIssue[] Errors);

    [JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, GenerationMode = JsonSourceGenerationMode.Serialization)]
    [JsonSerializable(typeof(CliReport))]
    [JsonSerializable(typeof(CliIndexDiagnostic))]
    private partial class ReportJson : JsonSerializerContext;

    private static async Task<int> ReportErrorAsync(Exception error, TextWriter stdout, string[] args,
        CliArguments? options)
    {
        var (code, exit) = error is CliIndexException failure ? (failure.Code, failure.ExitCode) : GraphFailure(error);
        var message = Message(code, error, includeChoices: !args.Contains("--json"));
        var diagnostic = options?.Command == "sync" ? CliIndexDiagnostics.Get(error) : null;
        if (args.Contains("--json"))
            await stdout.WriteLineAsync(JsonSerializer.Serialize(new CliReport("1", options?.Command,
                options?.RequestId ?? "cli", diagnostic, [new(code, message, (error as CliFailure)?.Choices)]), ReportJson.Default.CliReport));
        else await stdout.WriteLineAsync(message + Describe(diagnostic));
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

    internal static string Message(string code, Exception error, bool includeChoices = true) => code + (code switch
    {
        "CLI_RESTORE_REQUIRED" => ": run dotnet restore for the selected target and retry sync.",
        "CLI_SEMANTIC_LOAD_INCOMPLETE" => ": " + Guidance(CliIndexDiagnostics.Get(error)),
        "CLI_MEMBER_ID_COLLISION" => ": two declarations have the same member identity.",
        "SYMBOL_AMBIGUOUS" when error is CliFailure { Choices: { } choices } =>
            ": select a canonicalKey or docId." + (includeChoices ? " " + choices.GetRawText() : ""),
        "SYMBOL_NOT_FOUND" when error is CliFailure => ": use locate to check the symbol, project and target framework.",
        "SNAPSHOT_NAME_INVALID" => ": use 1-64 ASCII letters, numbers, dots, hyphens or underscores. Start with a letter or number.",
        "SNAPSHOT_ALREADY_EXISTS" => ": use a new label to preserve the saved generation.",
        "SNAPSHOT_NOT_FOUND" => ": save a generation with sharpdeps snapshot <label> --trusted.",
        "TFM_PAIR_REQUIRED" => ": use --tfm net10.0..net11.0 to compare two frameworks.",
        "ANALYSIS_GENERATION_CHANGED" => ": an index changed during the query. Retry the request.",
        "REPOSITORY_REQUIRED" or "REPOSITORY_REGISTRATION_INVALID" => ": register a consumer with --repo alias=absolute-directory.",
        "TRACE_BUILD_MISMATCH" => ": the trace does not match the indexed commit, assembly and target framework.",
        "HISTORY_RANGE_REQUIRED" => ": specify --history base..head and --scope directory in a Git checkout.",
        "POLICY_INVALID" => ": check examples.project, examples.tfm, forbid rules and baseline keys in the policy JSON.",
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

    private static string Guidance(CliIndexDiagnostic? diagnostic) => diagnostic?.Reason switch
    {
        "generator-errors" => "Check source generator diagnostics for the reported project and target framework.",
        "compilation-errors" => "Compare the reported compiler diagnostic with a build of the same project and target framework.",
        "project-references-unresolved" => "Check project references and their target frameworks.",
        "graph-incomplete" when diagnostic.Causes?.Any(c => c.Code == "roslyn.dynamicReferences") == true
            => "Dynamic calls bind at runtime. Verify their targets in source or tests.",
        "graph-incomplete" => "Some relationships could not be resolved. Verify missing edges in source.",
        "markdown-incomplete" => "Check Markdown references with sharpdeps check-docs.",
        _ => "Check project loading for the selected SDK and target framework."
    };

    private static string Describe(CliIndexDiagnostic? diagnostic)
    {
        if (diagnostic == null) return "";
        if (diagnostic.Declarations is { } declarations)
            return $" {diagnostic.Project} {diagnostic.TargetFramework}: {string.Join(" / ", declarations)}";
        if (diagnostic.Causes is not { Length: > 0 } causes)
            return diagnostic.Project == null ? "" : $" {diagnostic.Project} {diagnostic.TargetFramework}";
        return string.Concat(causes.Select(c => $"{Environment.NewLine}  {c.Code} × {c.Count}" +
            (c.Project == null ? "" : $"  {c.Project} {c.TargetFramework}") + (c.Diagnostic == null ? "" : $"  {c.Diagnostic}") +
            (c.File == null ? "" : $"  {c.File}:{c.Line}")));
    }

    private static string SyncText(CoordinatorResult result)
        => $"{result.UpdateMode} (epoch: {result.Generation}) {result.Files} files, {result.Nodes} symbols, {result.Edges} edges" +
            (result.SyntaxOnly ? " (Partial, cli.fallbackSyntaxOnly, run dotnet restore and sharpdeps sync --trusted)" :
                result.IndexDiagnostic is { } diagnostic ? $" (Partial) {Guidance(diagnostic)}" + Describe(diagnostic) :
                result.Coverage == "Partial" ? " (Partial, run sharpdeps sync --trusted --full for details)" : "");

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
            if (result.IndexDiagnostic is { } diagnostic)
            {
                json.WritePropertyName("indexDiagnostic");
                JsonSerializer.Serialize(json, diagnostic, ReportJson.Default.CliIndexDiagnostic);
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
