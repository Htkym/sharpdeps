namespace SharpDeps.Cli;

using System.Text.Json;
using System.Text.Json.Serialization;
using System.Buffers;
using SharpDeps.Index;
using Microsoft.Data.Sqlite;

internal sealed partial class CliArguments
{
    internal JsonElement GraphRequest()
    {
        var buffer = new ArrayBufferWriter<byte>();
        using var input = new Utf8JsonWriter(buffer);
        input.WriteStartObject();
        foreach (var (option, property) in new[] {
            ("term", "query"), ("kind", "kind"), ("symbol", "symbol"), ("path-prefix", "pathPrefix"), ("project-id", "projectId"),
            ("variant", "variantId"), ("direction", "direction") })
            if (Get(option) is { } value)
                input.WriteString(property, value);
        foreach (var (option, property) in new[] { ("ids", "ids"), ("query-term", "queries"),
            ("node-kind", "kinds"), ("edge-kind", "edgeKinds") })
            if (Many(option) is { } values)
            {
                input.WriteStartArray(property);
                foreach (var item in option == "ids" ? values.SelectMany(id => id.Split(',')) : values)
                    input.WriteStringValue(item);
                input.WriteEndArray();
            }
        foreach (var (option, property) in new[] { ("max-results", "maxResults"), ("max-chars", "maxChars"),
            ("max-results-per-query", "maxResultsPerQuery"), ("max-milliseconds", "maxMilliseconds") })
            if (Has(option))
                input.WriteNumber(property, Number(option, 0, 1, int.MaxValue));
        foreach (var (option, property) in new[] { ("include-tests", "includeTests"), ("include-candidates", "includeCandidates"),
            ("check-unlinked-public-types", "checkUnlinkedPublicTypes") })
            if (Get(option) is { } raw)
                input.WriteBoolean(property, bool.TryParse(raw, out var flag) ? flag : throw new CliFailure("ARGUMENT_INVALID", 2));
        input.WriteEndObject();
        input.Flush();
        return JsonElement.Parse(buffer.WrittenSpan);
    }
}

public static partial class CliApplication
{
    internal static bool IsGraphCommand(string name) =>
        name is "lookup" or "find-symbols" or "read-symbols" or "relations" or "check-docs";

    internal static (JsonElement Json, int ExitCode) GraphCommand(CliArguments options, CancellationToken token) =>
        GraphQuery(options.Command.Replace('-', '_'), options.GraphRequest(), options.Require("root"),
            options.Get("index") ?? ".sharpdeps/index.sqlite", options.Has("trusted"), token);

    internal delegate JsonElement SavedGraphRead(Action<IndexReader>? observe = null);
    internal delegate JsonElement SavedGraphReplay(string path, string root, SavedGraphRead read, CancellationToken token);

    private const string RebuildIndexMessage = "Rebuild with sharpdeps index and a new --index path to retain the old index.";

    internal static (JsonElement Json, int ExitCode) GraphQuery(string operation, JsonElement input,
        string root, string index, bool trusted, CancellationToken token,
        SavedGraphReplay? replay = null)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        try
        {
            var milliseconds = 2000;
            if (input.TryGetProperty("maxMilliseconds", out var duration) &&
                (duration.ValueKind != JsonValueKind.Number || !duration.TryGetInt32(out milliseconds) || milliseconds is < 1 or > 30000))
                throw new CliFailure("ARGUMENT_INVALID", 2);
            deadline.CancelAfter(milliseconds);
            (root, var path) = CliPaths.ResolveIndex(root, index);
            var result = replay is null ? Read() : replay(path, root, Read, deadline.Token);
            JsonElement Read(Action<IndexReader>? observe = null)
            {
                var state = CliWorkspaceState.Open(root, create: false);
                using var reader = IndexReader.Open(path, state.WorkspaceUuid, deadline.Token);
                var json = reader.QueryGraph(operation, input, root, trusted, deadline.Token);
                observe?.Invoke(reader);
                return json;
            }
            deadline.Token.ThrowIfCancellationRequested();
            var issues = operation == "check_docs" && new[] { "unresolvedSymbols", "brokenLinks", "unlinkedPublicTypes" }
                .Any(field => result.TryGetProperty(field, out var entries) && entries.GetArrayLength() != 0);
            return (result, issues ? 1 : 0);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            var (code, exit) = error is OperationCanceledException && !token.IsCancellationRequested
                ? ("QUERY_TIMEOUT", 4) : GraphFailure(error);
            var failure = new GraphErrors([new(code, code == "INDEX_SCHEMA_UPGRADE_REQUIRED" ? RebuildIndexMessage : null)]);
            var result = JsonSerializer.SerializeToElement(failure, ErrorJson.Default.GraphErrors);
            return (result, exit);
        }
    }

    private static (string Code, int ExitCode) GraphFailure(Exception error) => error switch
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
        "SYMBOL_NOT_FOUND" or "HTTP_GET_DECLARATION_NOT_FOUND" => 2,
        "QUERY_TIMEOUT" or "PREPARATION_TIMEOUT" or "REQUEST_TIMEOUT" or "INDEX_PREPARATION_BUSY" or "INCOMPLETE_RESULT" or "OUTPUT_BUDGET_TOO_SMALL" => 4,
        "COORDINATOR_SUPERSEDED" => 3,
        _ when code.StartsWith("COORDINATOR_", StringComparison.Ordinal) => 6,
        _ when code.Contains("CURSOR", StringComparison.Ordinal) || code.StartsWith("INDEX_", StringComparison.Ordinal) => 6,
        _ => 4
    };

    private sealed record GraphError(string Code, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Message);
    private sealed record GraphErrors(GraphError[] Errors);

    [JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
    [JsonSerializable(typeof(GraphErrors))]
    private partial class ErrorJson : JsonSerializerContext;
}
