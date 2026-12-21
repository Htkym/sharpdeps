namespace SharpDeps.Cli;

using SharpDeps.Analysis.Core.Diagnostics;

using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using SharpDeps.Mcp;
using SharpDeps.Index;
using SharpDeps.Query;

public static partial class CliApplication
{
    public static async Task<int> RunAsync(string[] args, TextWriter stdout, TextWriter stderr, CancellationToken token = default, string? mutation = null)
    {
        CliArguments? options = null;
        try
        {
            options = CliArguments.Parse(args);
            token.ThrowIfCancellationRequested();
            if (options.Command is "sync" or "watch" && !options.Has("check-only") || options.Command == "coordinator-status")
            {
                if (options.Command != "coordinator-status" && !options.Has("trusted"))
                    throw new CliFailure("WORKSPACE_UNTRUSTED", 5);
                var workspace = CliWorkspace.Resolve(options);
                if (workspace.WorktreeReadonly) throw new CliFailure("WORKTREE_READONLY", 5);
                if (options.Command == "coordinator-status")
                    return await CoordinatorStatusAsync(options, workspace.Root, workspace.IndexPath, stdout, token);
                if (options.Command == "sync")
                    return await IndexAsync(options, workspace.Root, workspace.IndexPath, stdout, stderr, token, mutation);
                var update = CoordinatorUpdate.Parse(options, workspace.Root, workspace.IndexPath, Guid.Empty);
                return await WatchAsync(options, update, stdout, stderr, token);
            }
            return await RunCommandAsync(options, stdout, token);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            return await ReportErrorAsync(error, stdout, args, options, mutation);
        }
    }

    private static async Task<int> RunCommandAsync(CliArguments options, TextWriter stdout, CancellationToken token)
    {
        if (options.Command == "help")
        {
            const string usage = """
                sharpdeps sync [--trusted] [--target project|solution] [--full | --check-only] [--local-index]
                sharpdeps locate <queries...> [--scope code|docs|all] [--limit N]
                sharpdeps inspect <queries...> [--include-body] [--max-chars N]
                sharpdeps relations <symbol> [--direction both|incoming|outgoing] [--edge-kind K] [--depth 1|2] [--to symbol]
                sharpdeps read <targets...> --trusted [--start-line N] [--end-line N] [--include-generated]
                sharpdeps check-docs [--path-prefix path] [--check-unlinked-public-types]
                sharpdeps watch --trusted [--target project|solution]
                sharpdeps status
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
        if (options.Command is "agent-export" or "agent-remove")
        {
            var package = CliAgentPackage.Run(options, token);
            var issues = package.ErrorCode is { } code
                ? new[] { new QueryIssue(code, "Package operation is incomplete; preserve retained paths. No host configuration was changed.") }
                : Array.Empty<QueryIssue>();
            await Reply(stdout, options, package, issues);
            return package.ErrorCode is null ? 0 : package.ErrorCode == "CANCELLED" ? 130 : 5;
        }
        if (options.Command is "install" or "uninstall")
        {
            var installation = CliAgentInstallation.Run(options, token);
            var issues = installation.ErrorCode is { } code
                ? new[] { new QueryIssue(code, "Setup is incomplete; preserve retained paths and review both destinations before retrying.") }
                : Array.Empty<QueryIssue>();
            await Reply(stdout, options, installation, issues);
            return installation.ErrorCode is null ? 0 : installation.ErrorCode == "CANCELLED" ? 130 : 5;
        }
        var input = options.GraphRequest();
        var tool = options.Command == "sync" ? "status" : options.Command.Replace('-', '_');
        var result = await QueryAsync(options, CliWorkspace.Resolve(options), tool, input, token);
        await stdout.WriteLineAsync(result);
        return 0;
    }

    private static async Task<int> ReportErrorAsync(Exception error, TextWriter stdout, string[] args,
        CliArguments? options, string? mutation)
    {
        var (code, exit) = error is CliIndexException failure ? (failure.Code, failure.ExitCode) : GraphFailure(error);
        var message = Message(code, error);
        var diagnostic = options?.Command == "sync" ? CliIndexDiagnostics.Get(error) : null;
        if (mutation is not null || args.Contains("--json") || options?.Command == "coordinator-status")
            await stdout.WriteLineAsync(JsonSerializer.Serialize(new { apiVersion = "1",
                command = mutation ?? options?.Command, requestId = options?.RequestId ?? "cli",
                indexDiagnostic = diagnostic, errors = new[] { new QueryIssue(code, message) } }, QueryJson.Options));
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
        "TIMEOUT" => ": check sharpdeps status before retrying.",
        "SYMBOL_AMBIGUOUS" or "SYMBOL_NOT_FOUND" or "QUERY_ARGUMENT_INVALID" when error is IndexStoreException => ": " + error.Message,
        "SOURCE_CHANGED_SINCE_STAGING" => ": source changed. Run sharpdeps sync --trusted to refresh.",
        _ when error is McpArgumentException => ": " + error.Message,
        _ when error is IndexStoreException && code.Contains("SCHEMA", StringComparison.Ordinal) => ": " + error.Message,
        _ => ""
    });

    private static async Task<int> IndexAsync(CliArguments options, string root, string indexPath,
        TextWriter stdout, TextWriter stderr, CancellationToken token, string? mutation)
    {
        // Validate the entire selection before creating workspace identity or trying IPC.
        var update = CoordinatorUpdate.Parse(options, root, indexPath, Guid.Empty);
        var timeout = update.Options.TimeoutSeconds;
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(token);
        if (timeout != 0) operation.CancelAfter(TimeSpan.FromSeconds(timeout));
        Task? preparation = null;
        try
        {
            // A missing identity on an existing index is never silently replaced.
            var existed = File.Exists(indexPath);
            if (mutation == "update" && !existed) throw new CliFailure("INDEX_MISSING", 3);
            if ((!existed || update.Full) && OperatingSystem.IsWindows())
                preparation = Task.Run(static () => System.Globalization.CultureInfo.CurrentCulture.TextInfo.ToUpper('a'));
            if (existed && !update.Full)
            {
                var identity = Task.Factory.StartNew(() =>
                {
                    try { return CliWorkspaceState.Open(root, create: false).WorkspaceUuid; }
                    catch { operation.Cancel(); throw; }
                }, operation.Token, TaskCreationOptions.LongRunning, TaskScheduler.Default);
                try { update = IncrementalSyncPlanner.Plan(update, operation.Token, identity); }
                finally { identity.GetAwaiter().GetResult(); }
                preparation = PendingReads(update.Options.Plan);
                if (update.Noop is { } noop) return await SyncReply(stdout, options, noop, mutation);
            }
            else update = update with
            {
                Options = update.Options with { WorkspaceUuid = CliWorkspaceState.Open(root, create: !existed).WorkspaceUuid }
            };
            if (timeout == 0) return await IndexExclusiveAsync(options, update, stdout, stderr, token, mutation);
            preparation = PrepareDocument(ref update, preparation, operation.Token);
            return await PublishSyncAsync(options, update, stdout, stderr, operation.Token, mutation);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        { throw new CliFailure("TIMEOUT", 4); }
        finally
        {
            if (preparation is not null)
                await preparation.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    private static Task? PendingReads(SyncPlan? plan)
        => plan is { Confirmation: { } checking, Previous.PendingDocument: { } reading }
            ? Task.WhenAll(checking, reading) : plan?.Confirmation;

    private static Task? PrepareDocument(ref CoordinatorUpdate update, Task? preparation, CancellationToken token)
    {
        if (update.Options.Plan is not { MarkdownOnly: true } plan ||
            CliIndexer.PrepareAppendAsync(update.Options, token) is not { } pending) return preparation;
        update = update with { Options = update.Options with { Plan = plan with { PreparedDocument = pending } } };
        return preparation == null ? pending : Task.WhenAll(preparation, pending);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<int> PublishSyncAsync(CliArguments options, CoordinatorUpdate update,
        TextWriter stdout, TextWriter stderr, CancellationToken token, string? mutation)
    {
        var root = update.Options.Root;
        var indexPath = update.Options.IndexPath;
        var workspaceUuid = update.Options.WorkspaceUuid;
        CoordinatorReply? reply;
        for (var attempt = 0; ; attempt++)
        {
            token.ThrowIfCancellationRequested();
            var discovered = CoordinatorProtocol.Discover(root, indexPath, workspaceUuid);
            var singleDocument = update.Options.Plan is { MarkdownOnly: true, Changed.Length: 1 };
            IndexWriter writer;
            try
            {
                writer = singleDocument
                    ? IndexWriter.OpenForMarkdown(root, indexPath, workspaceUuid, isTrusted: true)
                    : IndexWriter.Open(root, indexPath, workspaceUuid, isTrusted: true);
            }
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
                if (!update.Full && File.Exists(indexPath))
                {
                    update = IncrementalSyncPlanner.Plan(update, token);
                    if (update.Noop is { } noop) return await SyncReply(stdout, options, noop, mutation);
                }
                continue;
            }
            using (writer)
            {
                if (singleDocument && TryCommitDocument(writer, ref update, token) is { } document)
                {
                    if (!options.Has("quiet")) await stderr.WriteLineAsync($"sharpdeps: {document.UpdateMode} committed");
                    return await SyncReply(stdout, options, document, mutation);
                }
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
        return await SyncReply(stdout, options, result, mutation);
    }

    private static CoordinatorResult? TryCommitDocument(IndexWriter writer, ref CoordinatorUpdate update, CancellationToken token)
    {
        var options = update.Options;
        using var metrics = PhaseMetrics.TryStart(options.MetricsDirectory, "index.update", options.Root);
        try
        {
            var plan = options.Plan!;
            using var pending = plan is { Confirmation: not null, Previous: { } saved, Changed: [var path] }
                ? new IndexWriter.MarkdownInputCheck(writer, saved.Files, path, token) : null;
            if (CliIndexer.TryBuildAppend(options, writer, token) is { } build)
            {
                build.Publish(writer, token, pending: pending);
                metrics?.Complete();
                return build.Result();
            }
            PhaseMetrics.Count("markdown.fallback", 1);
            metrics?.Complete();
            plan = plan.Confirmation?.GetAwaiter().GetResult() ?? plan;
            update = update with { Options = options with { Plan = plan with { Previous = null } } };
            return null;
        }
        catch (Exception error) when (error is IndexStoreException { Code: "SOURCE_CHANGED_SINCE_STAGING" } or
            CliIndexException { Code: "SOURCE_CHANGED_SINCE_STAGING" })
        {
            metrics?.Fail(false);
            token.ThrowIfCancellationRequested();
            update = update.RecheckInputs();
            return null;
        }
        catch (Exception error)
        {
            metrics?.Fail(error is OperationCanceledException);
            CliIndexDiagnostics.Attach(error, CliIndexDiagnostics.Get(error) ?? new("publication", "snapshot-validation"));
            throw;
        }
    }

    private static async Task<int> SyncReply(TextWriter output, CliArguments options, CoordinatorResult result, string? mutation)
    {
        var syncMode = result.UpdateMode;
        var epoch = result.Generation;
        await output.WriteLineAsync(mutation is not null ? JsonSerializer.Serialize(new { apiVersion = "1", command = mutation,
            requestId = options.RequestId, result, errors = Array.Empty<QueryIssue>() }, QueryJson.Options)
            : options.Has("json") ? SyncJson(result)
            : $"{syncMode} (epoch: {epoch}) {result.Files} files, {result.Nodes} symbols, {result.Edges} edges");
        return 0;
    }

    private static string SyncJson(CoordinatorResult result)
    {
        using var stream = new MemoryStream();
        using (var json = new Utf8JsonWriter(stream))
        {
            json.WriteStartObject();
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
        TextWriter stdout, TextWriter stderr, CancellationToken token, string? mutation)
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
        return await SyncReply(stdout, options, built.Result(), mutation);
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

    private static async Task<int> CoordinatorStatusAsync(CliArguments options, string root, string indexPath,
        TextWriter stdout, CancellationToken token)
    {
        var state = CliWorkspaceState.Open(root, create: false);
        var owner = CoordinatorProtocol.Discover(root, indexPath, state.WorkspaceUuid);
        if (owner is null) return await Reply(stdout, options, new { coordinatorState = "absent", configurationProof = "unverified" });
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(3));
        CoordinatorReply? reply;
        try
        {
            reply = await CoordinatorProtocol.TrySendAsync(owner, new(CoordinatorProtocol.Version, owner.Instance,
                state.WorkspaceUuid, options.RequestId, "status", root, indexPath, false, []), timeout.Token);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        { throw new CliFailure("TIMEOUT", 4); }
        if (reply?.ErrorCode is { } code) throw new CliFailure(code, ExitFor(code));
        return await Reply(stdout, options, new { coordinatorState = reply?.State ?? "unreachable", ownerInstance = owner.Instance,
            revision = reply?.Revision, desiredRevision = reply?.DesiredRevision, result = reply?.Result,
            configurationProof = "unverified" });
    }

    private static async Task<int> Reply(TextWriter output, CliArguments options, object result, QueryIssue[]? issues = null)
    {
        await output.WriteLineAsync(JsonSerializer.Serialize(new { apiVersion = "1", command = options.Command,
            requestId = options.RequestId, result, errors = issues ?? Array.Empty<QueryIssue>() }, QueryJson.Options));
        return 0;
    }
}
