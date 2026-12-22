namespace SharpDeps.Cli;

using System.Text.Json;
using SharpDeps.Index;
using SharpDeps.Analysis.Contracts.Harness;
using SharpDeps.Analysis.Core.Diagnostics;
using SharpDeps.Mcp;
using Microsoft.Data.Sqlite;

internal sealed partial class CliArguments
{
    internal JsonElement GraphRequest()
    {
        var input = new Dictionary<string, object>();
        if (Has("impact"))
        {
            input["mode"] = "impact";
            if (Many("symbol") is { } symbols) input["symbols"] = symbols;
        }
        else if (Get("symbol") is { } symbol) input["symbol"] = symbol;
        foreach (var (option, property) in new[] { ("scope", "scope"),
            ("path-prefix", "pathPrefix"), ("direction", "direction"), ("to", "to") })
            if (Get(option) is { } value) input[property] = value;
        foreach (var (option, property) in new[] { ("query", "queries"), ("target", "targets"), ("edge-kind", "edgeKinds") })
            if (Many(option) is { } items) input[property] = items;
        foreach (var (option, property) in new[] { ("limit", "limit"), ("depth", "depth"), ("max-chars", "maxChars"),
            ("start-line", "startLine"), ("end-line", "endLine") })
            if (Has(option)) input[property] = Number(option, 0, 1, int.MaxValue);
        foreach (var (option, property) in new[] { ("include-tests", "includeTests"), ("include-body", "includeBody"),
            ("include-generated", "includeGenerated"), ("check-unlinked-public-types", "checkUnlinkedPublicTypes") })
            if (Has(option)) input[property] = true;
        var result = JsonSerializer.SerializeToElement(input);
        if (Command != "sync" && !Has("map"))
            McpQueryAdapter.ValidateArguments(Command.Replace('-', '_'), result);
        return result;
    }
}

public static partial class CliApplication
{
    internal static async Task<int> McpAsync(string[] args, TextWriter error, CancellationToken token)
    {
        try
        {
            var host = CliArguments.Parse(args);
            var workspace = CliWorkspace.Resolve(host);
            using var session = new IndexToolSession(workspace.IndexPath);
            var pending = new Lazy<Task<CliCoordinator?>>(() => Task.Run(() => StartMcpOwner(host, workspace, session), token));
            try
            {
                if (host.Has("trusted") && !workspace.WorktreeReadonly && File.Exists(workspace.IndexPath))
                {
                    try { session.Prepare(CliWorkspaceState.Open(workspace.Root,false).WorkspaceUuid,token); }
                    catch (Exception ex) when (ex is not OutOfMemoryException and not OperationCanceledException)
                    { PhaseMetrics.Decision("query.prepare","deferred"); }
                    _ = pending.Value;
                }
                await using var adapter = new McpQueryAdapter((tool, input, ct) =>
                    CallAsync(host, workspace, tool, input, ct, session, pending));
                return await McpHost.RunAsync(adapter, token);
            }
            finally
            {
                if (pending.IsValueCreated && await pending.Value is { } owner) await owner.DisposeAsync();
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return 130; }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            var failure = GraphFailure(ex);
            await error.WriteLineAsync(failure.Code);
            return failure.ExitCode;
        }
    }

    private static CliCoordinator? StartMcpOwner(CliArguments host, CliWorkspace workspace, IndexToolSession session)
    {
        if (!host.Has("trusted") || workspace.WorktreeReadonly ||
            !host.Has("allow-mutations") && !File.Exists(workspace.IndexPath)) return null;
        try
        {
            var update = McpSelection(workspace, false);
            if (File.Exists(workspace.IndexPath))
            {
                var id = CliWorkspaceState.Open(workspace.Root, false).WorkspaceUuid;
                try
                {
                    var saved = SyncInputs.Load(workspace.IndexPath, id);
                    if (saved.OptionsHash != IncrementalSyncPlanner.OptionsHash(update.Options with { WorkspaceUuid = id },
                        workspace.Root, update.Options.Target)) return null;
                }
                catch (IndexStoreException error) when (error.Code == "INDEX_NO_SNAPSHOT" && host.Has("allow-mutations")) { }
            }
            var writer = OpenWriter(update.Options);
            CliCoordinator owner;
            try { owner = new CliCoordinator(writer, queries: session); }
            catch { writer.Dispose(); throw; }
            if (writer.CanReadSnapshot) owner.StartWatch(WithWorkspace(update, writer.WorkspaceUuid), WatchResync);
            return owner;
        }
        catch (CliFailure error) when (error.Code is "TARGET_INVALID" or "TARGET_AMBIGUOUS") { return null; }
        catch (IndexStoreException error) when (error.Code is "INDEX_BUSY" or "INDEX_NO_SNAPSHOT") { return null; }
    }

    private static CoordinatorUpdate McpSelection(CliWorkspace workspace, bool full)
    {
        var update = CoordinatorUpdate.Parse(CliArguments.Parse(["sync", "--trusted"]),
            workspace.Root, workspace.IndexPath, Guid.Empty);
        return update with { Full = full };
    }

    private static async Task<string> UpdateResidentAsync(CliCoordinator owner, CliWorkspace workspace,
        bool full, CancellationToken token)
    {
        var update = WithWorkspace(McpSelection(workspace, full), owner.Owner.WorkspaceUuid);
        var reply = await owner.UpdateAsync(update, "mcp", token);
        if (reply.ErrorCode is { } code) throw new CliFailure(code, ExitFor(code));
        if (owner.Watch == null) owner.StartWatch(update with { Full = false }, WatchResync);
        return SyncText(reply.Result!);
    }

    internal static async Task<(string Text, bool Error)> CallAsync(CliArguments host, CliWorkspace workspace,
        string tool, JsonElement input, CancellationToken token, IndexToolSession? session = null, Lazy<Task<CliCoordinator?>>? pending = null)
    {
        try
        {
            token.ThrowIfCancellationRequested();
            if (tool == "sync")
            {
                if (input.TryGetProperty("checkOnly", out var check) && check.GetBoolean()) tool = "status";
                else
                {
                    if (!host.Has("trusted") || !host.Has("allow-mutations"))
                        throw new CliFailure("MCP_MUTATIONS_DISABLED", 5);
                    var full = input.TryGetProperty("full", out var value) && value.GetBoolean();
                    if (pending != null && await pending.Value is { } writer)
                        return (await UpdateResidentAsync(writer, workspace, full, token), false);
                    using var output = new StringWriter();
                    var exit = await RunAsync(["sync", "--root", workspace.Root,
                        .. workspace.WorktreeReadonly ? Array.Empty<string>() : new[] { "--index", workspace.IndexPath },
                        "--trusted", "--quiet", .. full ? new[] { "--full" } : Array.Empty<string>()], output, TextWriter.Null, token);
                    return (output.ToString().Trim(), exit != 0);
                }
            }
            return (await QueryAsync(host, workspace, tool, input, token, session, pending), false);
        }
        catch (Exception error) when (error is not OutOfMemoryException and not OperationCanceledException)
        {
            return (Message(GraphFailure(error).Code, error), true);
        }
    }

    private static async Task<string> QueryAsync(CliArguments options, CliWorkspace workspace, string tool,
        JsonElement input, CancellationToken token, IndexToolSession? session = null, Lazy<Task<CliCoordinator?>>? pending = null)
    {
        var trusted = options.Has("trusted");
        if (tool == "read" && !trusted) throw new CliFailure("WORKSPACE_UNTRUSTED", 5);
        if (!File.Exists(workspace.IndexPath)) throw new CliFailure("INDEX_MISSING", 3);
        if (trusted && !workspace.WorktreeReadonly && (tool == "check_docs"
            || tool == "locate" && input.TryGetProperty("scope", out var scope) && scope.GetString() == "docs"))
        {
            if (pending?.IsValueCreated == true && await pending.Value is { } owner)
                await UpdateResidentAsync(owner, workspace, false, token);
            else await IncrementalSyncPlanner.SyncMarkdownAsync(workspace.Root, workspace.IndexPath, token);
        }
        var uuid = CliWorkspaceState.Open(workspace.BaseRoot, false).WorkspaceUuid;
        if (options.Has("map"))
        {
            using var reader = IndexReader.Open(workspace.IndexPath, uuid, token);
            return Map(reader.MapSnapshot(workspace.OverlayPath, token));
        }
        var request = new QueryRequest(uuid,input,trusted,workspace.WorktreeReadonly);
        return session is null || workspace.WorktreeReadonly
            ? IndexTools.Query(workspace.Root, workspace.IndexPath, tool, request, options.Has("json"), token, workspace.OverlayPath)
            : session.Query(workspace.Root, tool, request, options.Has("json"), token);
    }

    private static string Map(IndexSnapshot snapshot)
    {
        var graph = snapshot.Graph;
        var nodes = graph.Nodes.Index().ToDictionary(x => x.Item.Id, x => x.Index);
        var occurrences = graph.SymbolOccurrences.Index().ToDictionary(x => x.Item.Id, x => x.Index);
        var variants = graph.Variants.Index().ToDictionary(x => x.Item.Id, x => x.Index);
        var files = snapshot.Files.Where(f => !f.Deleted).ToArray();
        var paths = files.Index().ToDictionary(x => x.Item.SourceId, x => x.Index);
        object? Location(HarnessLocation? value)
            => value is { RawSpan: { } span } && paths.TryGetValue(value.SourceId, out var file)
                && value.ContentHash == files[file].ContentHash ? new { file, span.Start, span.Length } : null;

        return JsonSerializer.Serialize(new
        {
            graph.WorkspaceId, graph.SnapshotId, graph.Generation, graph.Coverage,
            variants = graph.Variants.Select(v => new { v.Id, v.ProjectId, v.TargetFramework, v.Configuration }),
            files = files.Select(f => new { f.SourceId, relativePath = f.IsStored ? null : f.RelativePath, f.ContentHash }),
            nodes = graph.Nodes.Select(n => new { n.Id, n.Kind, n.Name, n.ParentId, n.Signature, location = Location(n.Location) }),
            occurrences = graph.SymbolOccurrences.Select(o => new
            {
                o.Id, symbol = nodes[o.LogicalSymbolId], variant = variants[o.VariantId],
                declarations = (o.Declarations ?? (o.Location == null ? [] : [o.Location])).Select(Location).OfType<object>()
            }),
            edges = graph.Edges.Select(e => new
            {
                e.Id, source = nodes[e.SourceNodeId], target = nodes[e.TargetNodeId],
                sourceOccurrence = e.SourceOccurrenceId is { } source ? occurrences[source] : (int?)null,
                targetOccurrence = e.TargetOccurrenceId is { } target ? occurrences[target] : (int?)null,
                variant = e.VariantId is { } variant ? variants[variant] : (int?)null,
                e.Kind, e.Certainty, e.Producer, evidence = Location(e.Evidence)
            })
        }, Json);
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
        "SYMBOL_NOT_FOUND" or "SYMBOL_AMBIGUOUS" or "QUERY_ARGUMENT_INVALID" or "HTTP_GET_DECLARATION_NOT_FOUND" => 2,
        "QUERY_TIMEOUT" or "PREPARATION_TIMEOUT" or "REQUEST_TIMEOUT" or "INDEX_PREPARATION_BUSY" or "INCOMPLETE_RESULT" or "OUTPUT_BUDGET_TOO_SMALL" => 4,
        "COORDINATOR_SUPERSEDED" => 3,
        _ when code.StartsWith("COORDINATOR_", StringComparison.Ordinal) => 6,
        _ when code.Contains("CURSOR", StringComparison.Ordinal) || code.StartsWith("INDEX_", StringComparison.Ordinal) => 6,
        _ => 4
    };

}
