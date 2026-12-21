namespace SharpDeps.Cli;

using SharpDeps.Analysis.Core.Diagnostics;

using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using SharpDeps.Mcp;
using SharpDeps.Index;

public static partial class CliApplication
{
    private sealed record CliIssue(string Code, string Message);
    internal static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() }
    };

    public static async Task<int> RunAsync(string[] args, TextWriter stdout, TextWriter stderr, CancellationToken token = default)
    {
        CliArguments? options = null;
        try
        {
            options = CliArguments.Parse(args);
            token.ThrowIfCancellationRequested();
            if (options.Command is "sync" or "watch" && !options.Has("check"))
            {
                if (!options.Has("trusted"))
                    throw new CliFailure("WORKSPACE_UNTRUSTED", 5);
                var workspace = CliWorkspace.Resolve(options);
                if (workspace.WorktreeReadonly) throw new CliFailure("WORKTREE_READONLY", 5);
                if (options.Command == "sync")
                    return await IndexAsync(options, workspace.Root, workspace.IndexPath, stdout, stderr, token);
                var update = CoordinatorUpdate.Parse(options, workspace.Root, workspace.IndexPath, Guid.Empty);
                return await WatchAsync(options, update, stdout, stderr, token);
            }
            return await RunCommandAsync(options, stdout, token);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            return await ReportErrorAsync(error, stdout, args, options);
        }
    }

    private static async Task<int> RunCommandAsync(CliArguments options, TextWriter stdout, CancellationToken token)
    {
        if (options.Command == "help")
        {
            const string usage = """
                sharpdeps sync [--trusted] [--target project|solution] [--full | --check] [--local-index]
                sharpdeps locate <queries...> [--scope code|docs|all] [--limit N]
                sharpdeps inspect <queries...> [--include-body] [--max-chars N]
                sharpdeps relations <symbol> [--direction both|incoming|outgoing] [--edge-kind K] [--depth 1|2] [--to symbol]
                sharpdeps relations --map --json
                sharpdeps relations --impact <symbols or paths...> [--limit N]
                sharpdeps read <targets...> --trusted [--start-line N] [--end-line N] [--include-generated]
                sharpdeps check-docs [--path-prefix path] [--check-unlinked-public-types]
                sharpdeps watch --trusted [--target project|solution]
                sharpdeps mcp [--trusted [--allow-mutations]]
                Options: --root absolute-directory, --index root-contained.sqlite, --json (CLI)
                Use --trusted for source access, Markdown refresh and builds. Builds can execute project code.
                """;
            await stdout.WriteLineAsync(options.Has("json") ? JsonSerializer.Serialize(new { usage }) : usage);
            return 0;
        }
        if (options.Command == "doctor")
            return await Reply(stdout, options, new { runtime = RuntimeInformation.FrameworkDescription,
                sdkProbe = "not-run", toolTargetFramework = "net11.0", indexing = "trusted target SDK/MSBuild required" });
        var input = options.GraphRequest();
        var tool = options.Command == "sync" ? "status" : options.Command.Replace('-', '_');
        var result = await QueryAsync(options, CliWorkspace.Resolve(options), tool, input, token);
        await stdout.WriteLineAsync(result);
        return 0;
    }

    private static async Task<int> ReportErrorAsync(Exception error, TextWriter stdout, string[] args,
        CliArguments? options)
    {
        var (code, exit) = error is CliIndexException failure ? (failure.Code, failure.ExitCode) : GraphFailure(error);
        var message = Message(code, error);
        var diagnostic = options?.Command == "sync" ? CliIndexDiagnostics.Get(error) : null;
        if (args.Contains("--json"))
            await stdout.WriteLineAsync(JsonSerializer.Serialize(new { apiVersion = "1",
                command = options?.Command, requestId = options?.RequestId ?? "cli",
                indexDiagnostic = diagnostic, errors = new[] { new CliIssue(code, message) } }, Json));
        else await stdout.WriteLineAsync(message);
        return exit;
    }

    private static string Message(string code, Exception error) => code + (code switch
    {
        "INDEX_MISSING" => ": run sharpdeps sync --trusted in the workspace.",
        "WORKSPACE_UNTRUSTED" => ": use --trusted only for a trusted workspace.",
        "MCP_MUTATIONS_DISABLED" => ": authorized builds require sharpdeps mcp --trusted --allow-mutations.",
        "WORKTREE_READONLY" => ": main checkout index is read-only. Run sharpdeps sync --trusted --local-index here.",
        "INDEX_OPEN_FAILED" => ": check the saved index and directory permissions.",
        "TIMEOUT" => ": run 'sharpdeps sync --check' before retrying.",
        "SYMBOL_AMBIGUOUS" or "SYMBOL_NOT_FOUND" or "QUERY_ARGUMENT_INVALID" when error is IndexStoreException => ": " + error.Message,
        "SOURCE_CHANGED_SINCE_STAGING" => ": source changed. Run sharpdeps sync --trusted to refresh.",
        _ when error is McpArgumentException => ": " + error.Message,
        _ when error is IndexStoreException && code.Contains("SCHEMA", StringComparison.Ordinal) => ": " + error.Message,
        _ => ""
    });

    private static async Task<int> IndexAsync(CliArguments options, string root, string indexPath,
        TextWriter stdout, TextWriter stderr, CancellationToken token)
    {
        // Validate the entire selection before creating workspace identity or trying IPC.
        var update = CoordinatorUpdate.Parse(options, root, indexPath, Guid.Empty);
        var timeout = update.Options.TimeoutSeconds;
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(token);
        if (timeout != 0) operation.CancelAfter(TimeSpan.FromSeconds(timeout));
        try
        {
            var existed = File.Exists(indexPath);
            update = update with
            {
                Options = update.Options with { WorkspaceUuid = CliWorkspaceState.Open(root, create: !existed).WorkspaceUuid }
            };
            if (timeout == 0) return await IndexExclusiveAsync(options, update, stdout, stderr, token);
            return await PublishSyncAsync(options, update, stdout, stderr, operation.Token);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        { throw new CliFailure("TIMEOUT", 4); }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<int> PublishSyncAsync(CliArguments options, CoordinatorUpdate update,
        TextWriter stdout, TextWriter stderr, CancellationToken token)
    {
        var root = update.Options.Root;
        var indexPath = update.Options.IndexPath;
        var workspaceUuid = update.Options.WorkspaceUuid;
        CoordinatorReply? reply;
        for (var attempt = 0; ; attempt++)
        {
            token.ThrowIfCancellationRequested();
            var discovered = CoordinatorProtocol.Discover(root, indexPath, workspaceUuid);
            IndexWriter writer;
            try { writer = IndexWriter.Open(root, indexPath, workspaceUuid, isTrusted: true); }
            catch (IndexStoreException error) when (error.Code == "INDEX_BUSY")
            {
                if (discovered is not null)
                {
                    reply = await CoordinatorProtocol.TrySendAsync(discovered, new(CoordinatorProtocol.Version, discovered.Instance,
                        workspaceUuid, options.RequestId, "update", root, indexPath, true, update.Arguments()), token);
                    if (reply != null) break;
                }
                if (attempt >= 6) throw;
                await Task.Delay(5 << attempt, token);
                continue;
            }
            using (writer)
            {
                await using var owner = new CliCoordinator(writer);
                if (!options.Has("quiet")) await stderr.WriteLineAsync("sharpdeps: extraction started (no automatic restore)");
                try { reply = await owner.UpdateAsync(update, options.RequestId, token); }
                finally { await owner.DrainAsync(); }
            }
            break;
        }
        if (reply.ErrorCode is { } code)
            throw CliIndexDiagnostics.Attach(new CliFailure(code, ExitFor(code)), reply.IndexDiagnostic ?? new("unknown"));
        var result = reply.Result ?? throw new CliFailure("COORDINATOR_REPLY_INVALID", 6);
        if (!options.Has("quiet")) await stderr.WriteLineAsync($"sharpdeps: {result.UpdateMode} committed");
        return await SyncReply(stdout, options, result);
    }

    private static async Task<int> SyncReply(TextWriter output, CliArguments options, CoordinatorResult result)
    {
        var syncMode = result.UpdateMode;
        var epoch = result.Generation;
        await output.WriteLineAsync(options.Has("json") ? SyncJson(result, options.RequestId)
            : $"{syncMode} (epoch: {epoch}) {result.Files} files, {result.Nodes} symbols, {result.Edges} edges");
        return 0;
    }

    private static string SyncJson(CoordinatorResult result, string requestId)
    {
        using var stream = new MemoryStream();
        using (var json = new Utf8JsonWriter(stream))
        {
            json.WriteStartObject();
            json.WriteString("requestId", requestId);
            json.WriteString("syncMode", result.UpdateMode);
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

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<int> IndexExclusiveAsync(CliArguments options, CoordinatorUpdate update,
        TextWriter stdout, TextWriter stderr, CancellationToken token)
    {
        var selection = update.Options;
        using var metrics = PhaseMetrics.TryStart(selection.MetricsDirectory, "index.exclusive", selection.Root);
        using var writer = IndexWriter.Open(selection.Root, selection.IndexPath, selection.WorkspaceUuid, isTrusted: true);
        if (!options.Has("quiet")) await stderr.WriteLineAsync("sharpdeps: exclusive extraction started (no deadline; no automatic restore)");
        using var executor = new CoordinatorExecutor(writer);
        var built = await executor.BuildExclusiveAsync(update, token);
        token.ThrowIfCancellationRequested();
        try
        {
            built.Publish(writer, token);
        }
        catch (Exception error)
        {
            CliIndexDiagnostics.Attach(error, CliIndexDiagnostics.Get(error) ?? new("publication", "snapshot-validation"));
            throw;
        }
        metrics?.Complete();
        return await SyncReply(stdout, options, built.Result());
    }

    private static async Task<int> WatchAsync(CliArguments options, CoordinatorUpdate selection,
        TextWriter stdout, TextWriter stderr, CancellationToken token)
    {
        var error = options.Has("quiet") ? TextWriter.Null : stderr;
        var tool = System.Reflection.Assembly.GetEntryAssembly() == typeof(CliApplication).Assembly;
        Guid instance;
        if (tool && OperatingSystem.IsLinux())
        {
            using var lease = LinuxWatch.Reserve(selection.Options);
            instance = await SuperviseAsync(selection, error, Guid.NewGuid(), Guid.NewGuid(), null, lease, token);
        }
        else instance = await WatchLocalAsync(selection, error, tool, token);
        return await StoppedAsync(stdout, options, instance);
    }

    private static async Task<Guid> WatchLocalAsync(CoordinatorUpdate update, TextWriter error, bool tool,
        CancellationToken token)
    {
        var options = update.Options;
        var state = CliWorkspaceState.Open(options.Root, create: !File.Exists(options.IndexPath));
        var selection = update with { Options = options with { WorkspaceUuid = state.WorkspaceUuid } };
        if (tool && OperatingSystem.IsWindows()) return await WatchWindowsAsync(selection, error, token);
        using var writer = IndexWriter.Open(options.Root, options.IndexPath, state.WorkspaceUuid, isTrusted: true);
        await using var owner = new CliCoordinator(writer);
        owner.StartWatch(selection, WatchResync);
        await error.WriteLineAsync("sharpdeps: watching workspace changes");
        var stopped = owner.Stopped;
        if (await Task.WhenAny(Task.Delay(Timeout.InfiniteTimeSpan, token), stopped) == stopped && !token.IsCancellationRequested)
            throw new CliFailure("COORDINATOR_UNAVAILABLE", 6);
        return owner.Owner.Instance;
    }

    private static Task<int> StoppedAsync(TextWriter stdout, CliArguments options, Guid instance)
        => Reply(stdout, options, new { coordinatorState = "stopped", ownerInstance = instance });

    private static async Task<int> Reply(TextWriter output, CliArguments options, object result)
    {
        await output.WriteLineAsync(JsonSerializer.Serialize(new { apiVersion = "1", command = options.Command,
            requestId = options.RequestId, result, errors = Array.Empty<CliIssue>() }, Json));
        return 0;
    }
}
