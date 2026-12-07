namespace SharpDeps.Cli;

using System.Text.Json;
using System.Text.Json.Nodes;
using SharpDeps.Index;

internal sealed partial class CliArguments
{
    internal JsonElement GraphRequest()
    {
        var input = new JsonObject();
        foreach (var (option, property) in new[] {
            ("term", "query"), ("path-prefix", "pathPrefix"), ("project-id", "projectId"),
            ("variant", "variantId"), ("direction", "direction") })
            if (Get(option) is { } value)
                input[property] = value;
        foreach (var (option, property) in new[] { ("ids", "ids"), ("query-term", "queries"),
            ("node-kind", "kinds"), ("edge-kind", "edgeKinds") })
            if (Many(option) is { } values)
                input[property] = JsonSerializer.SerializeToNode(option == "ids" ? values.SelectMany(id => id.Split(',')) : values);
        foreach (var (option, property) in new[] { ("max-results", "maxResults"), ("max-chars", "maxChars"),
            ("max-results-per-query", "maxResultsPerQuery"), ("max-milliseconds", "maxMilliseconds") })
            if (Has(option))
                input[property] = Number(option, 0, 1, int.MaxValue);
        foreach (var (option, property) in new[] { ("include-tests", "includeTests"), ("include-candidates", "includeCandidates"),
            ("check-unlinked-public-types", "checkUnlinkedPublicTypes") })
            if (Get(option) is { } raw)
                input[property] = bool.TryParse(raw, out var flag) ? flag : throw new CliFailure("ARGUMENT_INVALID", 2);
        return JsonSerializer.SerializeToElement(input);
    }
}

public static partial class CliApplication
{
    private const string RebuildIndexMessage = "Rebuild with sharpdeps index and a new --index path to retain the old index.";

    internal static (JsonElement Json, int ExitCode) GraphQuery(string operation, JsonElement input,
        string root, string index, bool trusted, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        try
        {
            var milliseconds = 2000;
            if (input.TryGetProperty("maxMilliseconds", out var duration) &&
                (duration.ValueKind != JsonValueKind.Number || !duration.TryGetInt32(out milliseconds) || milliseconds is < 1 or > 30000))
                throw new CliFailure("ARGUMENT_INVALID", 2);
            deadline.CancelAfter(milliseconds);
            root = CliPaths.Root(root);
            var path = CliPaths.InRoot(root, index);
            var state = CliWorkspaceState.Open(root, create: false);
            using var reader = IndexReader.Open(path, state.WorkspaceUuid, deadline.Token);
            var result = reader.QueryGraph(operation, input, root, trusted, deadline.Token);
            deadline.Token.ThrowIfCancellationRequested();
            var issues = operation == "check_docs" && new[] { "unresolvedSymbols", "brokenLinks", "unlinkedPublicTypes" }
                .Any(field => result.TryGetProperty(field, out var entries) && entries.GetArrayLength() != 0);
            return (result, issues ? 1 : 0);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            var (code, exit) = error is OperationCanceledException && !token.IsCancellationRequested
                ? ("QUERY_TIMEOUT", 4) : Failure(error);
            var result = code == "INDEX_SCHEMA_UPGRADE_REQUIRED"
                ? JsonSerializer.SerializeToElement(new { errors = new[] { new { code, message = RebuildIndexMessage } } })
                : JsonSerializer.SerializeToElement(new { errors = new[] { new { code } } });
            return (result, exit);
        }
    }
}
