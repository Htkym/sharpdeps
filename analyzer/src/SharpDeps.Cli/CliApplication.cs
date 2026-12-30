namespace SharpDeps.Cli;

using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;
using SharpDeps.Mcp;

public static partial class CliApplication
{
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
                if (workspace.WorktreeReadonly)
                {
                    if (options.Has("upgrade") || options.Has("require-complete"))
                        throw new CliFailure("WORKTREE_REQUIRES_LOCAL_INDEX", 5);
                    if (options.Command == "watch") throw new CliFailure("WORKTREE_WATCH_REQUIRES_LOCAL_INDEX", 5);
                    return await SyncReply(stdout, options, await CliIndexer.SyncWorktree(workspace, options, token));
                }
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
                sharpdeps sync [--trusted] [--target project|solution] [--full | --check] [--local-index] [--upgrade] [--require-complete]
                sharpdeps locate <queries...> [--scope code|docs|all] [--limit N]
                sharpdeps inspect <queries...> [--include-body] [--include-diagnostics --trusted] [--max-chars N]
                sharpdeps relations <symbol> [--direction both|incoming|outgoing] [--edge-kind K] [--depth 1|2] [--to symbol]
                sharpdeps relations --map --json
                sharpdeps relations --serve-query --root <directory> [--index <file>] [--trusted]
                sharpdeps relations --impact <symbols or paths...> [--limit N]
                sharpdeps relations --impact --git-diff [ref] [--limit N]
                sharpdeps read <targets...> --trusted [--start-line N] [--end-line N] [--include-generated]
                sharpdeps check [--checks docs,cycles,di,routes] [--path-prefix path] [--exclude-prefix path]... [--check-unlinked-public-types]
                sharpdeps check-docs [--checks docs] [--path-prefix path] [--exclude-prefix path]... [--check-unlinked-public-types]
                sharpdeps check --trusted --policy <workspace-relative.json> [--json]
                sharpdeps snapshot <label> --trusted
                sharpdeps diff --trusted [--from label [--to label] | --tfm net10.0..net11.0 | --package id [--candidate path.nupkg] [--repo alias=absolute-directory]]
                sharpdeps impact <symbol or documentation ID> --trusted [--tfm TFM] [--repo alias=absolute-directory] [--package id]
                sharpdeps context-pack <symbol> --trusted [--from label] [--max-chars N] [--offset N] [--history base..head --scope path] [--trace file]
                sharpdeps doctor [--json]
                sharpdeps watch --trusted [--target project|solution]
                sharpdeps mcp [--trusted [--allow-mutations] [--repo alias=absolute-directory]]
                Options: --root absolute-directory, --index root-contained.sqlite, --json (CLI)
                Use --trusted for source access, Markdown refresh and builds. Builds can execute project code.
                """;
            await stdout.WriteLineAsync(options.Has("json") ? JsonSerializer.Serialize(new { usage }) : usage);
            return 0;
        }
        if (options.Command is "snapshot" or "diff" or "impact" or "context-pack" or "context_pack")
        {
            using var analysis = new AnalysisSession(options, CliWorkspace.Resolve(options));
            var response = analysis.Run(options, token);
            await stdout.WriteLineAsync(response);
            return 0;
        }
        if (options.Command == "doctor")
            return await Reply(stdout, options, Doctor(options, token));
        if (options.Has("serve-query"))
        {
            using var stdin = Console.OpenStandardInput();
            return await ServeQueryAsync(options, stdin, stdout, token);
        }
        var input = options.GraphRequest();
        var workspace = CliWorkspace.Resolve(options);
        if (options.Get("policy") is { } path)
        {
            var report = PolicyChecks.Run(workspace, path, options.Has("trusted"), token);
            await stdout.WriteLineAsync(report.Render(options.Has("json")));
            return report.ExitCode;
        }
        var (result, _) = await CallAsync(options, workspace, options.GraphTool, input, token);
        await stdout.WriteLineAsync(result);
        return 0;
    }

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
            update = WithWorkspace(update, CliWorkspaceState.Open(root, create: !existed).WorkspaceUuid);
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
            try { writer = IndexWriter.Open(root, indexPath, workspaceUuid, true, null, options.Has("upgrade")); }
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

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<int> IndexExclusiveAsync(CliArguments options, CoordinatorUpdate update,
        TextWriter stdout, TextWriter stderr, CancellationToken token)
    {
        var selection = update.Options;
        using var metrics = PhaseMetrics.TryStart(selection.MetricsDirectory, "index.exclusive", selection.Root);
        using var writer = IndexWriter.Open(selection.Root, selection.IndexPath, selection.WorkspaceUuid, true, null, options.Has("upgrade"));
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
        var target = selection.Options;
        using var writer = OpenWriter(target);
        await using var owner = new CliCoordinator(writer);
        owner.StartWatch(WithWorkspace(selection, writer.WorkspaceUuid), WatchResync);
        await error.WriteLineAsync("sharpdeps: watching workspace changes");
        var stopped = owner.Stopped;
        if (await Task.WhenAny(Task.Delay(Timeout.InfiniteTimeSpan, token), stopped) == stopped && !token.IsCancellationRequested)
            throw new CliFailure("COORDINATOR_UNAVAILABLE", 6);
        return await Reply(stdout, options, new { coordinatorState = "stopped", ownerInstance = owner.Owner.Instance });
    }

    private static readonly TimeSpan WatchResync = TimeSpan.FromSeconds(30);

    private static IndexWriter OpenWriter(CliIndexOptions target)
        => IndexWriter.Open(target.Root, target.IndexPath,
            CliWorkspaceState.Open(target.Root, create: !File.Exists(target.IndexPath)).WorkspaceUuid, isTrusted: true);

    private static async Task<int> Reply(TextWriter output, CliArguments options, object result)
    {
        await output.WriteLineAsync(JsonSerializer.Serialize(new { apiVersion = "1", command = options.Command,
            requestId = options.RequestId, result, errors = Array.Empty<CliIssue>() }, Json));
        return 0;
    }
}
