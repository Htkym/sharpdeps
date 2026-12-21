namespace SharpDeps.Cli;

using System.Diagnostics;
using System.Text.Json;
using SharpDeps.Index;
using SharpDeps.Analysis.Contracts.Harness;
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
    internal static async Task<int> McpAsync(string[] args, TextWriter error, CancellationToken token,
        string? expectedIndex = null, bool modern = false, int parent = 0)
    {
        try
        {
            var host = CliArguments.Parse(args);
            var workspace = CliWorkspace.Resolve(host);
            if (expectedIndex == null)
            {
                var direct = OperatingSystem.IsLinux() && Console.IsInputRedirected;
                ProcessStartInfo Launch(bool mode) => QueryProcess(host, workspace, mode, direct ? Environment.ProcessId : 0);
                return direct ? LinuxMcpSession.Run(Launch, token) : await McpHost.RunAsync(null, token, Launch);
            }
            if (!CliPaths.SamePath(workspace.IndexPath, expectedIndex) || workspace.WorktreeReadonly == host.Has("index"))
                throw new CliFailure("WORKSPACE_STATE_INVALID", 6);
            return await RunQueriesAsync(host, workspace, modern, parent, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return 130; }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            var failure = GraphFailure(ex);
            await error.WriteLineAsync(failure.Code);
            return failure.ExitCode;
        }
    }

    private static async Task<int> RunQueriesAsync(CliArguments host, CliWorkspace workspace, bool modern, int parent, CancellationToken token)
    {
        using var session = new IndexToolSession(workspace.IndexPath);
        await using var adapter = new McpQueryAdapter((tool, input, ct) => CallAsync(host, workspace, tool, input, ct, session));
        return await McpHost.RunAsync(adapter, token, null, workerMode: modern, parent: parent);
    }

    private static ProcessStartInfo QueryProcess(CliArguments host, CliWorkspace workspace, bool modern, int parent)
    {
        var start = CreateChild(workspace);
        if (OperatingSystem.IsWindows() && Console.IsOutputRedirected && !host.Has("allow-mutations"))
        {
            start.RedirectStandardOutput = false;
            start.KillOnParentExit = true;
        }
        if (OperatingSystem.IsLinux() && parent > 0) start.KillOnParentExit = true;
        start.ArgumentList.Add("--mcp-query-helper");
        start.ArgumentList.Add(workspace.IndexPath);
        start.ArgumentList.Add(modern ? "modern" : "legacy");
        start.ArgumentList.Add(parent.ToString(System.Globalization.CultureInfo.InvariantCulture));
        start.ArgumentList.Add("mcp");
        start.ArgumentList.Add("--root");
        start.ArgumentList.Add(workspace.Root);
        if (!workspace.WorktreeReadonly)
        {
            start.ArgumentList.Add("--index");
            start.ArgumentList.Add(workspace.IndexPath);
        }
        if (host.Has("trusted")) start.ArgumentList.Add("--trusted");
        if (host.Has("allow-mutations")) start.ArgumentList.Add("--allow-mutations");
        return start;
    }

    internal static async Task<(string Text, bool Error)> CallAsync(CliArguments host, CliWorkspace workspace,
        string tool, JsonElement input, CancellationToken token, IndexToolSession? session = null)
    {
        try
        {
            token.ThrowIfCancellationRequested();
            if (tool == "sync")
            {
                if (input.TryGetProperty("checkOnly", out var check) && check.GetBoolean()) tool = "status";
                else
                {
                    if (workspace.WorktreeReadonly) throw new CliFailure("WORKTREE_READONLY", 5);
                    if (!host.Has("trusted") || !host.Has("allow-mutations"))
                        throw new CliFailure("MCP_MUTATIONS_DISABLED", 5);
                    return await SyncChildAsync(workspace, input.TryGetProperty("full", out var full) && full.GetBoolean(), token);
                }
            }
            return (await QueryAsync(host, workspace, tool, input, token, session), false);
        }
        catch (Exception error) when (error is not OutOfMemoryException and not OperationCanceledException)
        {
            return (Message(GraphFailure(error).Code, error), true);
        }
    }

    private static async Task<string> QueryAsync(CliArguments options, CliWorkspace workspace, string tool,
        JsonElement input, CancellationToken token, IndexToolSession? session = null)
    {
        var trusted = options.Has("trusted");
        if (tool == "read" && !trusted) throw new CliFailure("WORKSPACE_UNTRUSTED", 5);
        if (!File.Exists(workspace.IndexPath)) throw new CliFailure("INDEX_MISSING", 3);
        if (trusted && !workspace.WorktreeReadonly && (tool == "check_docs"
            || tool == "locate" && input.TryGetProperty("scope", out var scope) && scope.GetString() == "docs"))
            await IncrementalSyncPlanner.SyncMarkdownAsync(workspace.Root, workspace.IndexPath, token);
        var indexRoot = workspace.WorktreeReadonly ? Path.GetDirectoryName(Path.GetDirectoryName(workspace.IndexPath)!)! : workspace.Root;
        var uuid = CliWorkspaceState.Open(indexRoot, false).WorkspaceUuid;
        if (options.Has("map"))
        {
            using var reader = IndexReader.Open(workspace.IndexPath, uuid, token);
            return Map(reader.Snapshot(token));
        }
        var arguments = input.EnumerateObject().ToDictionary(item => item.Name, item => item.Value);
        arguments["workspaceUuid"] = JsonSerializer.SerializeToElement(uuid);
        arguments["trusted"] = JsonSerializer.SerializeToElement(trusted);
        arguments["worktreeReadonly"] = JsonSerializer.SerializeToElement(workspace.WorktreeReadonly);
        var request = JsonSerializer.SerializeToElement(arguments);
        return session is null
            ? IndexTools.Query(workspace.Root, workspace.IndexPath, tool, request, options.Has("json"), token)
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

    private static ProcessStartInfo CreateChild(CliWorkspace workspace)
    {
        var start = new ProcessStartInfo(Environment.ProcessPath ?? throw new CliFailure("SYNC_START_FAILED", 6))
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true,
            RedirectStandardError = true, RedirectStandardInput = true, WorkingDirectory = workspace.Root
        };
        if (Path.GetFileNameWithoutExtension(start.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, Path.GetFileName(typeof(CliApplication).Assembly.Location)));
        return start;
    }

    private static async Task<(string, bool)> SyncChildAsync(CliWorkspace workspace, bool full, CancellationToken token)
    {
        var start = CreateChild(workspace);
        foreach (var argument in new[] { "sync", "--root", workspace.Root, "--index", workspace.IndexPath, "--trusted", "--quiet" })
            start.ArgumentList.Add(argument);
        if (full) start.ArgumentList.Add("--full");
        using var process = Process.Start(start) ?? throw new CliFailure("SYNC_START_FAILED", 6);
        process.StandardInput.Close();
        var stdout = ReadReplyAsync();
        var stderr = process.StandardError.BaseStream.CopyToAsync(Stream.Null, token);
        try
        {
            await Task.WhenAll(stdout, stderr, process.WaitForExitAsync(token));
            var reply = await stdout;
            if (reply.Length is 0 or > 8192 || string.IsNullOrWhiteSpace(reply)) throw new CliFailure("SYNC_OUTPUT_INVALID", 6);
            return (reply.Trim(), process.ExitCode != 0);
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync(CancellationToken.None);
            }
        }

        async Task<string> ReadReplyAsync()
        {
            var buffer = new char[8193];
            var count = await process.StandardOutput.ReadBlockAsync(buffer.AsMemory(), token);
            if (count == buffer.Length)
                await process.StandardOutput.BaseStream.CopyToAsync(Stream.Null, token);
            return new string(buffer, 0, count);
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
        "SYMBOL_NOT_FOUND" or "SYMBOL_AMBIGUOUS" or "QUERY_ARGUMENT_INVALID" or "HTTP_GET_DECLARATION_NOT_FOUND" => 2,
        "QUERY_TIMEOUT" or "PREPARATION_TIMEOUT" or "REQUEST_TIMEOUT" or "INDEX_PREPARATION_BUSY" or "INCOMPLETE_RESULT" or "OUTPUT_BUDGET_TOO_SMALL" => 4,
        "COORDINATOR_SUPERSEDED" => 3,
        _ when code.StartsWith("COORDINATOR_", StringComparison.Ordinal) => 6,
        _ when code.Contains("CURSOR", StringComparison.Ordinal) || code.StartsWith("INDEX_", StringComparison.Ordinal) => 6,
        _ => 4
    };

}
