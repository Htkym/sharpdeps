namespace SharpDeps.Cli;

public static partial class CliApplication
{
    internal const int ManagedCommand = -1;

    private sealed class SourceVerification(string root, string path, Guid workspace, CancellationToken token) : IDisposable
    {
        private FileSystemWatcher? watcher;
        private Task verification = Task.CompletedTask;
        private volatile SyncInputs.SourceManifest? manifest;
        private volatile bool invalid;

        internal void Start(Task<CliIndexer.Inventory> discovery)
        {
            try
            {
                watcher = new(root)
                {
                    IncludeSubdirectories = true,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite |
                        NotifyFilters.Size | NotifyFilters.Attributes
                };
                watcher.Changed += Changed;
                watcher.Created += Changed;
                watcher.Deleted += Changed;
                watcher.Renamed += Changed;
                watcher.Error += (_, _) => invalid = true;
                watcher.EnableRaisingEvents = true;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
            {
                return;
            }
            verification = Task.Factory.StartNew(() =>
            {
                token.ThrowIfCancellationRequested();
                SyncInputs.ReadAhead(path, workspace, file =>
                    !discovery.IsCompletedSuccessfully || discovery.Result.Entries is not { } entries ||
                    !entries.TryGetValue(file.RelativePath, out var current) || !IncrementalSyncPlanner.HasSameStamp(file, current),
                    saved =>
                    {
                        if (invalid) return;
                        manifest = saved;
                        IndexPaths.VerifyInputs(root, saved.Sources, token);
                    }, token);
            }, token, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }

        private void Changed(object sender, FileSystemEventArgs change)
        {
            if (!CliIndexer.IsWatchExcluded(root, change.FullPath, path) ||
                change is RenamedEventArgs moved && !CliIndexer.IsWatchExcluded(root, moved.OldFullPath, path))
                invalid = true;
        }

        internal CliIndexBuild Attach(CliIndexBuild built)
        {
            var snapshot = built.Snapshot;
            if (manifest is not { } saved || invalid || snapshot.WatchGuard != null ||
                built.PreviousSnapshot is not { } prior || prior.Graph.Generation != saved.Generation ||
                prior.Graph.SnapshotId != saved.SnapshotId ||
                !snapshot.Files.Where(f => !f.IsStored && f.Kind != "markdown").SequenceEqual(saved.Sources)) return built;
            return built with { Snapshot = snapshot with { WatchGuard = Verify } };

            void Verify()
            {
                verification.GetAwaiter().GetResult();
                if (snapshot.Partition != null)
                    IndexPaths.VerifyInputs(root, snapshot.Files.Where(f => f.Kind == "markdown")
                        .ExceptBy(built.ChangedPaths, f => f.RelativePath).ToArray(), token);
                if (invalid) throw new CliIndexException("SOURCE_CHANGED_SINCE_STAGING");
            }
        }

        public void Dispose()
        {
            watcher?.Dispose();
            verification.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing).GetAwaiter().GetResult();
        }
    }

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
            using var check = OperatingSystem.IsWindows() ? new SourceVerification(root, path, uuid, deadline.Token) : null;
            IndexWriter lease;
            try
            {
                lease = IndexWriter.Open(root, path, uuid, true, () =>
                {
                    discovery = CliIndexer.DiscoverInputs(root, path, deadline.Token);
                    check?.Start(discovery);
                    _ = CoordinatorProtocol.Discover(root, path, uuid);
                });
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
                        if (attempt == 0 && check != null) built = check.Attach(built);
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
