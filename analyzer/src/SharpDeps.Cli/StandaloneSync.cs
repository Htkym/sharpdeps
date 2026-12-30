namespace SharpDeps.Cli;

using System.Globalization;

public static partial class CliApplication
{
    internal const int ManagedCommand = -1;

    private sealed class SourceVerification(string root, string path, CancellationToken token) : IDisposable
    {
        private FileSystemWatcher? watcher;
        private Task verification = Task.CompletedTask;
        private IndexFile[]? retained;
        private volatile bool invalid;

        private void Watch()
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
                invalid = true;
            }
        }

        private static IEnumerable<IndexFile> Retained(IReadOnlyList<IndexFile> files, string[] changed)
        {
            var excluded = changed.ToHashSet(StringComparer.Ordinal);
            return files.Where(f => !f.IsStored && !excluded.Contains(f.RelativePath));
        }

        internal void Begin(SyncInputs inputs)
        {
            var directories = new HashSet<string>(StringComparer.Ordinal);
            var changed = new List<string>();
            foreach (var file in inputs.Files)
            {
                token.ThrowIfCancellationRequested();
                if (file.Deleted || file.Kind != "markdown") continue;
                var info = CliIndexer.ScannedEntry.From(CliPaths.Input(root, file.RelativePath, directories));
                if (!IncrementalSyncPlanner.HasSameStamp(file, info)) changed.Add(file.RelativePath);
            }
            if (changed.Count == 0) return;
            Watch();
            if (invalid) return;
            retained = Retained(inputs.Files, [.. changed]).ToArray();
            verification = IndexPaths.VerifyRetainedAsync(root, retained, token);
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
            if (retained == null || invalid || snapshot.WatchGuard != null ||
                !Retained(snapshot.Files, built.ChangedPaths).SequenceEqual(retained)) return built;
            return built with { Snapshot = snapshot with { WatchGuard = Verify } };

            void Verify()
            {
                verification.GetAwaiter().GetResult();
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
        Task<bool>? git = null;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        try
        {
            options = CliArguments.Parse(args);
            if (options.Command != "sync" || options.Has("upgrade") || options.Has("require-complete") || !options.Has("trusted") || options.Has("full") || options.Has("check")
                || options.Has("metrics-directory") || options.Has("timeout-seconds")) return ManagedCommand;
            CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
            var workspace = CliWorkspace.Resolve(options);
            var root = workspace.Root;
            var path = workspace.IndexPath;
            if (workspace.WorktreeReadonly || !File.Exists(path)) return ManagedCommand;
            var selection = CoordinatorUpdate.Parse(options, root, path, Guid.Empty);
            deadline.CancelAfter(TimeSpan.FromSeconds(selection.Options.TimeoutSeconds));
            var uuid = CliWorkspaceState.Open(root, false).WorkspaceUuid;
            var update = WithWorkspace(selection, uuid);
            using var check = OperatingSystem.IsWindows() ? new SourceVerification(root, path, deadline.Token) : null;
            IndexWriter lease;
            try
            {
                lease = IndexWriter.Open(root, path, uuid, true, () =>
                {
                    if (check is null) discovery = CliIndexer.DiscoverInputs(root, path, deadline.Token);
                    else git = Task.Run(() => CliIndexer.IsGitWorkspace(root), deadline.Token);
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
                            if (attempt == 0 && check != null && git != null)
                            {
                                if (inputs.OptionsHash != IncrementalSyncPlanner.OptionsHash(update.Options, root, update.Options.Target))
                                    return ManagedCommand;
                                check.Begin(inputs);
                                discovery = CliIndexer.DiscoverInputs(root, path, deadline.Token, await git);
                            }
                            update = IncrementalSyncPlanner.Plan(update, inputs, deadline.Token, discovery);
                            if (update.Noop is { } noop)
                            {
                                if (!IncrementalSyncPlanner.Current(lease, noop, deadline.Token)) return ManagedCommand;
                                result = noop;
                                break;
                            }
                            if (update.Options.Plan is not { Rebuild: false, Changed.Length: > 0 } plan) return ManagedCommand;
                            if (plan.MarkdownOnly)
                            {
                                if (!options.Has("quiet") && attempt == 0)
                                    await stderr.WriteLineAsync("sharpdeps: extraction started (no automatic restore)");
                                built = await CliIndexer.BuildDocumentsAsync(update.Options, reader, deadline.Token);
                            }
                            else
                            {
                                if (!plan.Changed.All(p => p.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)) ||
                                    update.Options.Target.EndsWith(".slnf", StringComparison.OrdinalIgnoreCase) ||
                                    await CliIndexer.TryReuseLiteralAsync(update.Options, reader, plan, deadline.Token) is not { } edit)
                                    return ManagedCommand;
                                built = edit;
                            }
                        }
                        if (attempt == 0 && check != null && built.SyncMode == "markdown-delta") built = check.Attach(built);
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
            if (((Task?)discovery ?? git) is { IsCompletedSuccessfully: false } pending)
            {
                await deadline.CancelAsync();
                await pending.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
        }
    }
}
