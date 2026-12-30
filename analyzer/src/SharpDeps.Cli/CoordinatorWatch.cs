namespace SharpDeps.Cli;

/// <summary>Input hints and periodic reconciliation owned by the existing OS writer lease.</summary>
internal sealed class CoordinatorWatch(CliCoordinator owner, CoordinatorUpdate selection, TimeSpan resyncPeriod) : IAsyncDisposable
{
    private readonly CancellationTokenSource stopped = new();
    private readonly SemaphoreSlim wake = new(0, 1);
    private readonly object nativeGate = new();
    private FileSystemWatcher? native;
    private Task? worker;
    private long revision;
    private long reconciled = -1;
    private readonly HashSet<string> modified = new(StringComparer.Ordinal);
    private long? rescanRevision = 0;
    private const int QuietMilliseconds = 12;
    private const int SourceQuietMilliseconds = 75;
    private long lastNotification;
    private int sourceChanges;
    private int nativeAvailable;
    private int ending;
    private bool notificationsEnabled = true;
    internal CoordinatorUpdate Selection => selection;
    internal bool NativeAvailable => Volatile.Read(ref nativeAvailable) != 0;

    internal void Start(Task? idle)
    {
        EnsureNative();
        if (idle != null) worker = Task.Run(() => RunAsync(idle));
    }

    private void Changed(object sender, FileSystemEventArgs change)
    {
        if (!Relevant(selection.Options, change)) return;
        var code = IsSource(change.FullPath) || change is RenamedEventArgs moved && IsSource(moved.OldFullPath);
        if (code)
            Interlocked.Or(ref sourceChanges, (int)change.ChangeType);
        Invalidate(change, code);

        static bool IsSource(string path) => CliIndexer.IsInput(path) && !CliIndexer.IsMarkdown(path);
    }

    internal static bool Relevant(CliIndexOptions options, FileSystemEventArgs change)
        => (change.ChangeType != WatcherChangeTypes.Changed || CliIndexer.IsInput(change.FullPath)) &&
            (!CliIndexer.IsWatchExcluded(options.Root, change.FullPath, options.IndexPath) ||
             change is RenamedEventArgs rename && !CliIndexer.IsWatchExcluded(options.Root, rename.OldFullPath, options.IndexPath));

    private void Failed(object sender, ErrorEventArgs error)
    {
        Volatile.Write(ref nativeAvailable, 0);
        Invalidate(); // overflow and root loss have the same bounded resync path
    }

    private void Invalidate(FileSystemEventArgs? change = null, bool code = false)
    {
        // Advance before taking the owner gate: transaction guards can see an event while admission is locked.
        if (Volatile.Read(ref ending) != 0) return;
        lock (modified)
        {
            if (change != null) Volatile.Write(ref lastNotification, Environment.TickCount64);
            Interlocked.Increment(ref revision);
            if (change is { ChangeType: WatcherChangeTypes.Changed } && modified.Count < 256)
                modified.Add(Path.GetRelativePath(selection.Options.Root, change.FullPath).Replace('\\', '/'));
            else rescanRevision = revision;
        }
        owner.WatchDirty(this, code);
        lock (nativeGate)
        {
            if (Volatile.Read(ref ending) == 0 && wake.CurrentCount == 0) wake.Release();
        }
    }

    internal long Revision => Volatile.Read(ref revision);
    internal bool NeedsReconciliation { get { lock (modified) return rescanRevision.HasValue || !NativeAvailable; } }

    internal string[]? ChangesSince(long start, long captured)
    {
        lock (modified)
            return NativeAvailable && revision == captured && !(rescanRevision > start) ? modified.ToArray() : null;
    }

    internal CoordinatorUpdate? Plan(CoordinatorUpdate update, long captured, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        string[] paths;
        lock (modified)
        {
            if (rescanRevision.HasValue || !NativeAvailable || captured != revision || modified.Count == 0 ||
                update.Options.RecheckContentHashes || !modified.All(CliIndexer.IsMarkdown) ||
                update.Options.Plan is { } prior && !prior.Changed.All(modified.Contains)) return null;
            paths = modified.Order(StringComparer.Ordinal).ToArray();
        }
        var options = update.Options;
        using var saved = IndexReader.Open(options.IndexPath, options.WorkspaceUuid, token);
        if (saved.OptionsHash != IncrementalSyncPlanner.OptionsHash(options, options.Root, options.Target)) return null;
        foreach (var path in paths)
        {
            using var query = saved.Command("SELECT 1 FROM files WHERE path=$path AND kind=3", ("$path",path));
            if (query.ExecuteScalar() == null) return null;
        }
        var inputs = paths.Select(p => CliPaths.InRoot(options.Root, p)).ToArray();
        if (inputs.Any(path => !File.Exists(path))) return null;
        var plan = new SyncPlan(saved.Generation, inputs, paths, false, saved.TrackedKey)
            { VerifyChanges = () => VerifyRevision(captured) };
        return update with { Options = options with { Plan = plan } };
    }

    internal void Committed(long captured, bool checkedInputs)
    {
        lock (modified)
        {
            if (worker == null && !NativeAvailable) rescanRevision = revision;
            else if ((checkedInputs || worker == null) && rescanRevision <= captured) rescanRevision = null;
            if (revision == captured && !rescanRevision.HasValue)
            {
                modified.Clear();
                if (!NativeAvailable) rescanRevision = captured;
                reconciled = captured;
            }
        }
        worker ??= Task.Run(() => RunAsync(Task.CompletedTask, first: false));
    }

    private void EnsureNative()
    {
        lock (nativeGate)
        {
            if (Volatile.Read(ref ending) != 0 || NativeAvailable || !notificationsEnabled) return;
            native?.Dispose();
            native = null;
            try
            {
                native = new FileSystemWatcher(selection.Options.Root)
                {
                    IncludeSubdirectories = true,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size
                };
                native.Changed += Changed;
                native.Created += Changed;
                native.Deleted += Changed;
                native.Renamed += Changed;
                native.Error += Failed;
                native.EnableRaisingEvents = notificationsEnabled;
                Volatile.Write(ref nativeAvailable, notificationsEnabled ? 1 : 0);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
            {
                native?.Dispose();
                native = null;
                Volatile.Write(ref nativeAvailable, 0);
            }
        }
    }

    // A fault hook disables the real OS notification source; the production periodic path stays unchanged.
    internal void SetNotificationsEnabled(bool enabled)
    {
        lock (nativeGate)
        {
            notificationsEnabled = enabled;
            if (native is not null) native.EnableRaisingEvents = enabled;
            Volatile.Write(ref nativeAvailable, native is not null && enabled ? 1 : 0);
        }
    }

    internal async Task SettleRetryAsync(CancellationToken token)
    {
        var limit = Environment.TickCount64 + SourceQuietMilliseconds;
        while (NativeAvailable)
        {
            var remaining = Math.Min(limit, Volatile.Read(ref lastNotification) + QuietMilliseconds) - Environment.TickCount64;
            if (remaining <= 0) return;
            await Task.Delay((int)remaining, token);
        }
    }

    private async Task SettleAsync()
    {
        using var metrics = PhaseMetrics.Measure("watch.settle");
        var delay = QuietMilliseconds;
        WatcherChangeTypes changes = 0;
        do
        {
            changes |= (WatcherChangeTypes)Interlocked.Exchange(ref sourceChanges, 0);
            if ((changes & ~WatcherChangeTypes.Changed) != 0) delay = SourceQuietMilliseconds;
        } while (await wake.WaitAsync(TimeSpan.FromMilliseconds(delay), stopped.Token));
        if (changes != 0)
            await owner.WaitForReadPauseAsync(stopped.Token);
    }

    private async Task<bool> WaitForChangeAsync()
    {
        if (await wake.WaitAsync(resyncPeriod, stopped.Token)) return false;
        Invalidate();
        return true;
    }

    private async Task RunAsync(Task idle, bool first = true)
    {
        await idle;
        var periodic = first;
        try
        {
            while (!stopped.IsCancellationRequested)
            {
                using var metrics = PhaseMetrics.TryStart(selection.Options.MetricsDirectory, "watch-cycle", selection.Options.Root);
                EnsureNative();
                PhaseMetrics.Decision("watch.reconciliation", periodic ? "periodic" : "notification");
                PhaseMetrics.Decision("watch.notifications", NativeAvailable ? "available" : "unavailable");
                var succeeded = false;
                try
                {
                    if (!first || wake.CurrentCount != 0)
                        await SettleAsync();
                    var captured = Revision;
                    if (captured == Volatile.Read(ref reconciled))
                    {
                        periodic = await WaitForChangeAsync();
                        continue;
                    }
                    var update = selection with
                    {
                        Full = false,
                        Options = selection.Options with { AllowSemanticReuse = true, RecheckContentHashes = periodic }
                    };
                    CoordinatorReply reply;
                    using (PhaseMetrics.Measure("watch.update-wait"))
                    {
                        reply = await owner.UpdateAsync(update, "watch", stopped.Token, _ =>
                        {
                            VerifyRevision(captured);
                            if (captured == Volatile.Read(ref reconciled))
                                throw new CliFailure("COORDINATOR_SUPERSEDED", 3);
                        });
                    }
                    if (reply.ErrorCode == "COORDINATOR_SUPERSEDED")
                    {
                        metrics?.Fail(cancelled: false);
                        continue;
                    }
                    if (reply.ErrorCode is { } code)
                    {
                        metrics?.Fail(code == "CANCELLED");
                        owner.WatchFailed(this, code);
                    }
                    else
                    {
                        first = false;
                        succeeded = true;
                    }
                }
                catch (OperationCanceledException) when (stopped.IsCancellationRequested)
                {
                    metrics?.Fail(cancelled: true);
                    throw;
                }
                catch (Exception error) when (error is not OutOfMemoryException
                    && !(error is OperationCanceledException && stopped.IsCancellationRequested))
                {
                    metrics?.Fail(error is OperationCanceledException);
                    owner.WatchFailed(this, CliCoordinator.ErrorCode(error));
                }
                try
                {
                    using (PhaseMetrics.Measure("watch.idle-wait"))
                        periodic = await WaitForChangeAsync();
                    PhaseMetrics.Decision("watch.wakeup", periodic ? "periodic-resync" : "notification");
                    if (succeeded)
                        metrics?.Complete();
                }
                catch (OperationCanceledException) when (stopped.IsCancellationRequested)
                {
                    if (succeeded)
                        metrics?.Fail(cancelled: true);
                    throw;
                }
            }
        }
        catch (OperationCanceledException) when (stopped.IsCancellationRequested) { }
    }

    internal Action? PublicationGuard(long captured)
    {
        lock (modified)
        {
            if (rescanRevision.HasValue || !NativeAvailable || captured != revision) return null;
        }
        return () =>
        {
            if (!NativeAvailable) throw new CliFailure("COORDINATOR_SUPERSEDED", 3);
            VerifyRevision(captured);
        };
    }

    private void VerifyRevision(long captured)
    {
        if (Volatile.Read(ref ending) != 0 || captured != Volatile.Read(ref revision))
            throw new CliFailure("COORDINATOR_SUPERSEDED", 3);
    }

    public async ValueTask DisposeAsync()
    {
        var current = worker ?? Task.CompletedTask;
        if (Interlocked.Exchange(ref ending, 1) != 0) { await current; return; }
        lock (nativeGate)
        {
            stopped.Cancel();
            Interlocked.Increment(ref revision);
            native?.Dispose();
            native = null;
            Volatile.Write(ref nativeAvailable, 0);
        }
        await current;
        lock (nativeGate)
        {
            // Delayed callbacks check ending before touching the disposed semaphore/token.
            wake.Dispose();
            stopped.Dispose();
        }
    }
}
