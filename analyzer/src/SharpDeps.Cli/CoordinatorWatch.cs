namespace SharpDeps.Cli;

using SharpDeps.Analysis.Core.Diagnostics;

/// <summary>Input hints and periodic reconciliation owned by the existing OS writer lease.</summary>
internal sealed class CoordinatorWatch(CliCoordinator owner, CoordinatorUpdate selection, TimeSpan resyncPeriod) : IAsyncDisposable
{
    private readonly CancellationTokenSource stopped = new();
    private readonly SemaphoreSlim wake = new(0, 1);
    private readonly object nativeGate = new();
    private FileSystemWatcher? native;
    private Task worker = Task.CompletedTask;
    private long revision;
    private int sourceChanged;
    private int nativeAvailable;
    private int ending;
    private bool notificationsEnabled = true;
    internal bool NativeAvailable => Volatile.Read(ref nativeAvailable) != 0;

    internal void Start() => worker = Task.Run(RunAsync);

    private void Changed(object sender, FileSystemEventArgs change)
    {
        if (!Relevant(selection.Options, change)) return;
        if (IsSource(change.FullPath) || change is RenamedEventArgs moved && IsSource(moved.OldFullPath))
            Interlocked.Exchange(ref sourceChanged, 1);
        Invalidate();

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

    private void Invalidate()
    {
        // Advance before taking the owner gate: transaction guards can see an event while admission is locked.
        if (Volatile.Read(ref ending) != 0) return;
        Interlocked.Increment(ref revision);
        owner.WatchDirty(this);
        lock (nativeGate)
        {
            if (Volatile.Read(ref ending) == 0 && wake.CurrentCount == 0) wake.Release();
        }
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

    private async Task SettleAsync()
    {
        using var metrics = PhaseMetrics.Measure("watch.settle");
        var delay = 12;
        do
        {
            if (Interlocked.Exchange(ref sourceChanged, 0) != 0) delay = 250;
        } while (await wake.WaitAsync(TimeSpan.FromMilliseconds(delay), stopped.Token));
    }

    private async Task RunAsync()
    {
        var periodic = true;
        var first = true;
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
                    var retiring = owner.Window is { Expired: true } windowToClose && windowToClose.PrepareRetirement(stopped.Token);
                    var captured = Volatile.Read(ref revision);
                    var update = selection with
                    {
                        Full = false,
                        Options = selection.Options with { AllowSemanticReuse = true, RecheckContentHashes = first && !retiring }
                    };
                    CoordinatorReply reply;
                    using (PhaseMetrics.Measure("watch.update-wait"))
                    {
                        reply = await owner.UpdateAsync(update, "watch", stopped.Token, _ => VerifyRevision(captured));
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
                    else if (retiring && reply.Result?.UpdateMode == "noop" && owner.Window!.Expired)
                    {
                        metrics?.Complete();
                        owner.Window.Retire.TrySetResult();
                        return;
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
                finally
                {
                    if (owner.Window is { } window && !window.Retire.Task.IsCompleted) window.CancelRetirement();
                }

                try
                {
                    var delay = succeeded && owner.Window is { } window ? window.Next(resyncPeriod) : resyncPeriod;
                    using (PhaseMetrics.Measure("watch.idle-wait"))
                        periodic = !await wake.WaitAsync(delay, stopped.Token);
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
                if (periodic) owner.WatchDirty(this);
            }
        }
        catch (OperationCanceledException) when (stopped.IsCancellationRequested) { }
    }

    private void VerifyRevision(long captured)
    {
        if (Volatile.Read(ref ending) != 0 || captured != Volatile.Read(ref revision))
            throw new CliFailure("WATCH_INPUT_CHANGED", 3);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref ending, 1) != 0) { await worker; return; }
        lock (nativeGate)
        {
            stopped.Cancel();
            Interlocked.Increment(ref revision);
            native?.Dispose();
            native = null;
            Volatile.Write(ref nativeAvailable, 0);
        }
        await worker;
        lock (nativeGate)
        {
            // Delayed callbacks check ending before touching the disposed semaphore/token.
            wake.Dispose();
            stopped.Dispose();
        }
    }
}
