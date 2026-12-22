namespace SharpDeps.Cli;

using SharpDeps.Index;

public static partial class CliApplication
{
    internal const int ManagedCommand = -1;

    internal static async Task<int> TryStandaloneAsync(string[] args, TextWriter stdout, TextWriter stderr, CancellationToken token)
    {
        CliArguments? options = null;
        Task<CliIndexer.Inventory>? discovery = null;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        try
        {
            options = CliArguments.Parse(args);
            if (options.Command != "sync" || !options.Has("trusted") || options.Has("full") || options.Has("check")
                || options.Has("metrics-directory") || options.Has("timeout-seconds")) return ManagedCommand;
            var workspace = CliWorkspace.Resolve(options);
            var root = workspace.Root;
            var path = workspace.IndexPath;
            if (workspace.WorktreeReadonly || !File.Exists(path)) return ManagedCommand;
            var selection = CoordinatorUpdate.Parse(options, root, path, Guid.Empty);
            deadline.CancelAfter(TimeSpan.FromSeconds(selection.Options.TimeoutSeconds));
            var uuid = CliWorkspaceState.Open(root, false).WorkspaceUuid;
            var update = WithWorkspace(selection, uuid);
            _ = CoordinatorProtocol.Discover(root, path, uuid);
            IndexWriter lease;
            try
            {
                lease = IndexWriter.Open(root, path, uuid, true,
                    () => discovery = CliIndexer.DiscoverInputs(root, path, deadline.Token));
            }
            catch (IndexStoreException error) when (error.Code == "INDEX_BUSY") { return ManagedCommand; }
            CoordinatorResult result;
            using (lease)
            {
                for (var attempt = 0; ; attempt++)
                {
                    try
                    {
                        CliIndexBuild built;
                        using (var reader = lease.ReadCurrent(deadline.Token))
                        {
                            var inputs = SyncInputs.Read(reader, deadline.Token);
                            update = IncrementalSyncPlanner.Plan(update, inputs, deadline.Token, discovery);
                            if (update.Noop is { } noop)
                            {
                                if (!IncrementalSyncPlanner.Current(lease, noop, deadline.Token)) return ManagedCommand;
                                result = noop;
                                break;
                            }
                            if (update.Options.Plan is not { MarkdownOnly: true }) return ManagedCommand;
                            if (!options.Has("quiet") && attempt == 0)
                                await stderr.WriteLineAsync("sharpdeps: extraction started (no automatic restore)");
                            built = await CliIndexer.BuildDocumentsAsync(update.Options, reader, deadline.Token);
                        }
                        result = built.Result();
                        built.Publish(lease, deadline.Token);
                        break;
                    }
                    catch (IndexStoreException error) when (error.Code == "INDEX_NO_SNAPSHOT") { return ManagedCommand; }
                    catch (Exception ex) when (attempt == 0 && ex is CliIndexException { Code: "SOURCE_CHANGED_SINCE_STAGING" }
                        or IndexStoreException { Code: "SOURCE_CHANGED_SINCE_STAGING" })
                    {
                        discovery = null;
                        update = update.RecheckInputs();
                    }
                }
            }
            if (!options.Has("quiet")) await stderr.WriteLineAsync($"sharpdeps: {result.UpdateMode} committed");
            return await SyncReply(stdout, options, result);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return await ReportErrorAsync(ex is OperationCanceledException && !token.IsCancellationRequested
                ? new CliFailure("TIMEOUT", 4) : ex, stdout, args, options);
        }
        finally
        {
            if (discovery is { IsCompletedSuccessfully: false })
            {
                await deadline.CancelAsync();
                await ((Task)discovery).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
        }
    }
}
