namespace SharpDeps.Cli;

using System.IO.Pipes;

/// <summary>One OS writer lease from before analysis until all admitted work drains.</summary>
internal sealed class CliCoordinator : IAsyncDisposable
{
    private readonly IndexWriter writer;
    private readonly CoordinatorExecutor? executor;
    private readonly IndexToolSession? queries;
    private readonly Func<CoordinatorUpdate, CancellationToken, Task<CliIndexBuild>> build;
    private readonly CancellationTokenSource lifetime = new();
    private readonly CancellationTokenSource admission = new();
    private readonly SemaphoreSlim signal = new(0);
    private readonly SemaphoreSlim slots = new(32);
    private readonly object gate = new();
    private readonly List<Batch> pending = [];
    private readonly HashSet<Task> sessions = [];
    private readonly Task runner;
    private readonly Task listener;
    private long desiredRevision;
    private Action? interruptScan;
    private long committedRevision;
    private CoordinatorResult? committed;
    private string state = "idle";
    private bool stopping;
    private bool accepting = true;
    private bool disposed;
    private CoordinatorWatch? watch;
    private (long Revision, Task<CliIndexer.Inventory> Discovery)? startup;
    private Task? preparation;
    private Task? documents;
    private TaskCompletionSource? startRequested;
    private string? watchError;
    internal CliSemanticSession? SemanticSession => executor?.SemanticSession;
    internal CoordinatorOwner Owner { get; }
    internal Task Stopped => Task.WhenAll(listener, runner);
    // A test observer controls admission interleavings while exercising the actual IPC and writer.
    internal Action<string>? RequestAccepted { get; set; }

    private sealed class Waiter(string requestId, CancellationToken token)
    {
        internal string RequestId { get; } = requestId;
        internal CancellationToken Token { get; } = token;
        internal TaskCompletionSource<CoordinatorReply> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
    private sealed class Batch(CoordinatorUpdate update, Action<CancellationToken>? verifyWatchInputs)
    {
        internal CoordinatorUpdate Update { get; set; } = update;
        internal Action<CancellationToken>? VerifyWatchInputs { get; } = verifyWatchInputs;
        internal List<Waiter> Waiters { get; } = [];
        internal int Attempts { get; set; }
    }

    internal CliCoordinator(IndexWriter writer,
        Func<CoordinatorUpdate, CancellationToken, Task<CliIndexBuild>>? build = null,
        IndexToolSession? queries = null)
    {
        this.writer = writer;
        this.queries = queries;
        executor = build is null ? new CoordinatorExecutor(writer) : null;
        this.build = build ?? executor!.BuildAsync;
        var instance = Guid.NewGuid();
        Owner = new(CoordinatorProtocol.Version, instance, writer.WorkspaceUuid, writer.CanonicalRoot,
            writer.IndexPath, "sharpdeps-" + instance.ToString("N"), Environment.ProcessId, writer.LeaseStartUtc);
        // Prepare the actual listener before publishing its endpoint. Ownership still comes only from writer.
        var first = NewPipe();
        try { CoordinatorProtocol.Publish(Owner); }
        catch { first.Dispose(); throw; }
        runner = RunBatchesAsync();
        listener = ListenAsync(first);
    }

    internal CoordinatorReply Status(string requestId)
    {
        lock (gate) return new(CoordinatorProtocol.Version, Owner.Instance, requestId, committedRevision,
            desiredRevision, state == "idle" && watch is { NativeAvailable: false } ? "degraded" : state,
            committed, watchError);
    }

    private void AdvanceRevision()
    {
        desiredRevision = checked(desiredRevision + 1);
        startRequested?.TrySetResult();
        interruptScan?.Invoke();
    }

    internal async Task WaitForReadPauseAsync(CancellationToken token, Task? interrupt = null)
    {
        if (queries == null) return;
        const int quietMilliseconds = 75, maxDelayMilliseconds = 1000;
        var limit = Environment.TickCount64 + maxDelayMilliseconds;
        while (!token.IsCancellationRequested && interrupt?.IsCompleted != true)
        {
            var lastRead = queries.LastReadTick;
            if (lastRead == 0) return;
            var remaining = Math.Min(lastRead + quietMilliseconds, limit) - Environment.TickCount64;
            if (remaining <= 0) break;
            var pause = Task.Delay((int)remaining, token);
            if (interrupt == null) await pause.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            else await Task.WhenAny(interrupt, pause);
        }
    }

    internal void StartWatch(CoordinatorUpdate selection, TimeSpan resyncPeriod, bool nativeNotifications = true)
    {
        lock (gate)
        {
            if (!accepting || stopping || watch is not null) throw new CliFailure("COORDINATOR_BUSY", 6);
            watch = new(this, selection, resyncPeriod);
            if (!nativeNotifications)
                watch.SetNotificationsEnabled(false);
            AdvanceRevision();
            state = "dirty";
            var ready = writer.CanReadSnapshot;
            startRequested = queries != null && ready ? new(TaskCreationOptions.RunContinuationsAsynchronously) : null;
            var idle = queries != null && !ready ? null : WaitForReadPauseAsync(lifetime.Token, startRequested?.Task);
            watch.Start(idle);
            if (executor == null || !ready || idle == null) return;
            var options = selection.Options;
            if (watch.NativeAvailable)
                startup = (watch.Revision, DiscoverAsync());
            if (queries == null) PrepareSemantics(idle, options);

            async Task<CliIndexer.Inventory> DiscoverAsync()
            {
                await idle;
                return await CliIndexer.DiscoverInputs(options.Root, options.IndexPath, lifetime.Token);
            }
        }
    }

    private void PrepareResident(CoordinatorWatch monitor)
    {
        if (queries == null || executor == null || preparation != null || monitor != watch) return;
        var options = monitor.Selection.Options;
        var idle = WaitForReadPauseAsync(lifetime.Token);
        PrepareSemantics(idle, options);
        documents ??= idle.ContinueWith(_ => lifetime.IsCancellationRequested
            ? Task.CompletedTask : executor.PrepareDocumentsAsync(options, lifetime.Token),
            CancellationToken.None, TaskContinuationOptions.LongRunning, TaskScheduler.Default).Unwrap();
    }

    private void PrepareSemantics(Task idle, CliIndexOptions options)
    {
        if (executor == null || !writer.CanReadSnapshot) return;
        preparation ??= idle.ContinueWith(_ =>
        {
            if (lifetime.IsCancellationRequested) return;
            try
            {
                Thread.CurrentThread.Priority = ThreadPriority.BelowNormal;
                executor.SemanticSession.Prepare(options, lifetime.Token);
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                PhaseMetrics.Decision("semantic.preparation", "deferred");
            }
        }, CancellationToken.None, TaskContinuationOptions.LongRunning, TaskScheduler.Default);
    }

    private Task<CliIndexer.Inventory>? Discovery(CoordinatorWatch? monitor, long captured, bool watchBatch, CancellationToken token)
    {
        (long Revision, Task<CliIndexer.Inventory> Discovery)? snapshot;
        lock (gate)
        {
            if (monitor == null || monitor != watch) return null;
            snapshot = startup;
        }
        if (snapshot is not { } scan) return null;
        if (watchBatch && captured == scan.Revision) return scan.Discovery;
        return JoinAsync();

        async Task<CliIndexer.Inventory> JoinAsync()
        {
            var inventory = await scan.Discovery.WaitAsync(token);
            token.ThrowIfCancellationRequested();
            var options = monitor.Selection.Options;
            if (monitor.ChangesSince(scan.Revision, captured) is { } changes &&
                inventory.Refresh(options.Root, changes, token) is { } shared)
                return shared;
            return await CliIndexer.DiscoverInputs(options.Root, options.IndexPath, token);
        }
    }

    internal CoordinatorWatch? Watch { get { lock (gate) return watch; } }

    internal void WatchDirty(CoordinatorWatch source, bool code = false)
    {
        lock (gate)
        {
            if (stopping || !ReferenceEquals(watch, source)) return;
            AdvanceRevision();
            if (code && queries == null) PrepareSemantics(Task.CompletedTask, source.Selection.Options);
            if (state != "updating") state = "dirty";
        }
    }

    internal void WatchFailed(CoordinatorWatch source, string code)
    {
        lock (gate)
        {
            if (stopping || !ReferenceEquals(watch, source)) return;
            watchError = code;
            if (state != "updating") state = "degraded";
        }
    }

    internal async Task StopWatchAsync()
    {
        CoordinatorWatch? stoppedWatch;
        Task? discovery;
        lock (gate)
        {
            stoppedWatch = watch;
            watch = null;
            discovery = startup?.Discovery;
            startup = null;
            if (stoppedWatch is not null)
            {
                AdvanceRevision();
                if (!stopping && state != "updating") state = "dirty";
                watchError = null;
            }
        }
        if (stoppedWatch is not null) await stoppedWatch.DisposeAsync();
        if (discovery != null) await discovery.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }

    internal async Task<CoordinatorReply> UpdateAsync(CoordinatorUpdate update, string requestId, CancellationToken clientToken,
        Action<CancellationToken>? verifyWatchInputs = null)
    {
        if (update.Options.TimeoutSeconds == 0) throw new CliFailure("ARGUMENT_UNSUPPORTED", 2);
        var waiter = new Waiter(requestId, clientToken);
        lock (gate)
        {
            if (!accepting || stopping) throw new CliFailure("COORDINATOR_STOPPING", 6);
            clientToken.ThrowIfCancellationRequested();
            if (pending.Sum(batch => batch.Waiters.Count) >= 64 || pending.Count >= 16)
                throw new CliFailure("COORDINATOR_BUSY", 6);
            // A running build is never joined by a request whose input has not been captured.
            var batch = pending.LastOrDefault();
            if (batch is null || batch.Update.Key != update.Key || !ReferenceEquals(batch.VerifyWatchInputs, verifyWatchInputs))
            {
                batch = new(update, verifyWatchInputs);
                pending.Add(batch);
                if (verifyWatchInputs == null) AdvanceRevision();
                signal.Release();
            }
            batch.Waiters.Add(waiter);
            if (state != "updating") state = "dirty";
            RequestAccepted?.Invoke(requestId);
        }
        // This token belongs solely to this waiter; it never cancels the shared operation.
        return await waiter.Completion.Task.WaitAsync(clientToken);
    }

    private async Task RunBatchesAsync()
    {
        try
        {
            while (true)
            {
                await signal.WaitAsync(lifetime.Token);
                Batch batch;
                long captured;
                lock (gate)
                {
                    if (pending.Count == 0) continue;
                    batch = pending[0];
                    pending.RemoveAt(0);
                    captured = desiredRevision;
                    state = "updating";
                }
                if (batch.Waiters.All(waiter => waiter.Token.IsCancellationRequested))
                {
                    lock (gate)
                    {
                        state = pending.Count == 0 && desiredRevision == committedRevision ? "idle" : "dirty";
                        Complete(batch, captured, null, "CANCELLED");
                    }
                    continue;
                }
                using var operation = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                operation.CancelAfter(TimeSpan.FromSeconds(CliIndexOptions.MaximumTimeoutSeconds));
                using var metrics = PhaseMetrics.TryStart(batch.Update.Options.MetricsDirectory, batch.VerifyWatchInputs is null ? "index.update" : "index.watch-update", batch.Update.Options.Root);
                CliIndexBuild? built = null;
                Task? interrupted = null;
                Task? settle = null;
                var monitor = Watch;
                try
                {
                    var revision = monitor?.Revision ?? 0;
                    if (batch.VerifyWatchInputs != null || executor != null && !batch.Update.Full && writer.CanReadSnapshot)
                    {
                        using var plan = PhaseMetrics.Measure("sync.plan");
                        if (monitor?.NeedsReconciliation == true) batch.Update = batch.Update.RecheckInputs();
                        var periodic = batch.VerifyWatchInputs != null && batch.Update.Options.RecheckContentHashes;
                        if (periodic)
                        {
                            lock (gate)
                            {
                                if (captured != desiredRevision || pending.Any(b => b.VerifyWatchInputs == null))
                                    throw new CliFailure("COORDINATOR_SUPERSEDED", 3);
                                interruptScan = () => interrupted ??= operation.CancelAsync();
                            }
                        }
                        try
                        {
                            batch.VerifyWatchInputs?.Invoke(operation.Token);
                            batch.Update = monitor?.Plan(batch.Update, revision, operation.Token)
                                ?? IncrementalSyncPlanner.Plan(batch.Attempts == 0 ? batch.Update : batch.Update.RecheckInputs(),
                                    operation.Token, batch.Attempts == 0
                                        ? Discovery(monitor, revision, batch.VerifyWatchInputs != null, operation.Token) : null);
                        }
                        finally
                        {
                            if (periodic)
                            {
                                lock (gate) interruptScan = null;
                                if (interrupted != null) await interrupted;
                            }
                        }
                        operation.Token.ThrowIfCancellationRequested();
                    }
                    var unchanged = executor != null && batch.Update.Noop is { } previous
                        && IncrementalSyncPlanner.Current(writer, previous, operation.Token);
                    if (!unchanged)
                    {
                        batch.VerifyWatchInputs?.Invoke(operation.Token);
                        lock (gate)
                            if (captured != desiredRevision)
                                throw new CliFailure("COORDINATOR_SUPERSEDED", 3);
                        built = await build(batch.Update, operation.Token);
                        if (built.Snapshot.ContentOnly && monitor?.PublicationGuard(revision) is { } guard)
                            built = built with { Snapshot = built.Snapshot with { WatchGuard = guard } };
                    }
                    lock (gate)
                    {
                        if (stopping) throw new CliFailure("COORDINATOR_STOPPING", 6);
                        if (captured != desiredRevision) throw new CliFailure("COORDINATOR_SUPERSEDED", 3);
                        operation.Token.ThrowIfCancellationRequested();
                        // Keep revision admission locked through the entire transaction/publication.
                        if (built == null)
                            batch.VerifyWatchInputs?.Invoke(operation.Token);
                        else
                            built.Publish(writer, operation.Token, () => batch.VerifyWatchInputs?.Invoke(operation.Token));
                        // Acceleration-cache failures cannot turn a durable publication into a failed update.
                        try
                        {
                            if (built != null)
                            {
                                built.AdoptCommittedState?.Invoke();
                                queries?.Prepare(writer.WorkspaceUuid, operation.Token);
                                if (monitor != null) _ = writer.ScheduleCheckpointAsync();
                            }
                            if (monitor != null && (batch.Update.Options.RecheckContentHashes || batch.Update.Full))
                                PrepareResident(monitor);
                        }
                        catch (Exception)
                        {
                            PhaseMetrics.Decision("index.prepared-state", "adoption-failed");
                        }
                        var result = built?.Result() ?? batch.Update.Noop!;
                        metrics?.Complete();
                        monitor?.Committed(revision, batch.Update.Options.RecheckContentHashes || batch.Update.Full);
                        if (monitor == watch) startup = null;
                        committed = result;
                        committedRevision = captured;
                        if (batch.VerifyWatchInputs is not null) watchError = null;
                        state = pending.Count == 0 ? "idle" : "dirty";
                        Complete(batch, captured, result, null);
                    }
                }
                catch (Exception error)
                {
                    metrics?.Fail(error is OperationCanceledException);
                    var code = interrupted != null && error is OperationCanceledException && !lifetime.IsCancellationRequested
                        ? "COORDINATOR_SUPERSEDED" : ErrorCode(error, lifetime.IsCancellationRequested);
                    lock (gate)
                    {
                        if (monitor == watch && code != "COORDINATOR_SUPERSEDED") startup = null;
                        // Guard failures and known newer input get one bounded fresh extraction.
                        if (!stopping && batch.VerifyWatchInputs is null
                            && (code is "COORDINATOR_SUPERSEDED" or "SOURCE_CHANGED_SINCE_STAGING")
                            && batch.Attempts++ == 0 && batch.Waiters.Any(waiter => !waiter.Token.IsCancellationRequested)
                            && pending.Count < 16)
                        {
                            var matching = pending.FirstOrDefault(queued => queued.Update.Key == batch.Update.Key
                                && ReferenceEquals(queued.VerifyWatchInputs, batch.VerifyWatchInputs));
                            if (matching is null)
                            {
                                if (code == "COORDINATOR_SUPERSEDED" && watch != null &&
                                    batch.Update.Options.Plan?.MarkdownOnly == true && pending.All(q => q.VerifyWatchInputs != null))
                                    pending.Insert(0, batch);
                                else
                                {
                                    batch.Update = batch.Update.RecheckInputs();
                                    pending.Add(batch);
                                }
                                AdvanceRevision();
                            }
                            else
                            {
                                if (code == "SOURCE_CHANGED_SINCE_STAGING")
                                    matching.Update = matching.Update.RecheckInputs();
                                matching.Waiters.AddRange(batch.Waiters);
                            }
                            state = "dirty";
                            signal.Release();
                        }
                        else
                        {
                            state = stopping ? "stopping" : code != "COORDINATOR_SUPERSEDED" ? "degraded"
                                : pending.Count == 0 && committedRevision == desiredRevision ? "idle" : "dirty";
                            Complete(batch, captured, null, code, CliIndexDiagnostics.Get(error)
                                ?? (built is null ? new("unknown") : new("publication", "snapshot-validation")));
                        }
                        if (monitor == watch && pending is [{ Attempts: > 0 }, ..])
                            settle = monitor?.SettleRetryAsync(lifetime.Token);
                    }
                }
                finally
                {
                    try
                    {
                        built?.DiscardPreparedState?.Invoke();
                    }
                    catch (Exception)
                    {
                        PhaseMetrics.Decision("index.prepared-state", "discard-failed");
                    }
                }
                if (settle != null) await settle;
            }
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        finally
        {
            lock (gate)
            {
                foreach (var batch in pending) Complete(batch, desiredRevision, null, "COORDINATOR_STOPPING");
                pending.Clear();
            }
        }
    }

    private void Complete(Batch batch, long revision, CoordinatorResult? result, string? error,
        CliIndexDiagnostic? diagnostic = null)
    {
        foreach (var waiter in batch.Waiters)
            waiter.Completion.TrySetResult(new(CoordinatorProtocol.Version, Owner.Instance, waiter.RequestId,
                revision, desiredRevision, state, result, error) { IndexDiagnostic = diagnostic });
    }

    internal static string ErrorCode(Exception error, bool stopped = false) => error switch
    {
        CliFailure failure => failure.Code,
        CliIndexException failure => failure.Code,
        IndexStoreException failure => failure.Code,
        OperationCanceledException => stopped ? "COORDINATOR_STOPPING" : "TIMEOUT",
        IOException or UnauthorizedAccessException => "ROOT_ACCESS_DENIED",
        _ => "INTERNAL_ERROR"
    };

    private NamedPipeServerStream NewPipe() => new(Owner.Endpoint, PipeDirection.InOut, 33,
        PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

    private async Task ListenAsync(NamedPipeServerStream first)
    {
        NamedPipeServerStream? pipe = first;
        try
        {
            while (!admission.IsCancellationRequested)
            {
                await slots.WaitAsync(admission.Token);
                try { await pipe!.WaitForConnectionAsync(admission.Token); }
                catch { slots.Release(); throw; }
                var connected = pipe;
                // Keep the Unix listener alive even when the session completes synchronously.
                try
                {
                    pipe = NewPipe();
                }
                catch
                {
                    slots.Release();
                    throw;
                }
                var task = SessionAsync(connected);
                lock (gate) sessions.Add(task);
                _ = task.ContinueWith(completed => { lock (gate) sessions.Remove(completed); },
                    CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
        }
        catch (OperationCanceledException) when (admission.IsCancellationRequested) { }
        catch (IOException) { lock (gate) state = "degraded"; lifetime.Cancel(); }
        finally { pipe?.Dispose(); }
    }

    private async Task SessionAsync(NamedPipeServerStream pipe)
    {
        using (pipe)
        using (var session = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token))
        {
            session.CancelAfter(TimeSpan.FromSeconds(305));
            Task? disconnect = null;
            CoordinatorRequest? request = null;
            try
            {
                using var handshake = CancellationTokenSource.CreateLinkedTokenSource(session.Token);
                handshake.CancelAfter(TimeSpan.FromSeconds(3));
                request = await CoordinatorProtocol.ReadAsync<CoordinatorRequest>(pipe, handshake.Token);
                Validate(request);
                if (request.Operation != "status")
                    session.CancelAfter(TimeSpan.FromSeconds(CliIndexOptions.MaximumTimeoutSeconds + 5));
                CoordinatorReply reply;
                if (request.Operation == "status") reply = Status(request.RequestId);
                else
                {
                    CoordinatorUpdate update;
                    if (request.Operation == "refresh")
                        update = Watch?.Selection ?? throw new CliFailure("INDEX_BUSY", 6);
                    else
                    {
                        var arguments = CliArguments.Parse(request.Arguments);
                        if (!CliPaths.SamePath(arguments.Require("root"), Owner.Root) || (arguments.Get("index") is { } index
                            && !CliPaths.SamePath(CliPaths.InRoot(Owner.Root, index), Owner.IndexPath)))
                            throw new CliFailure("COORDINATOR_REQUEST_INVALID", 6);
                        update = CoordinatorUpdate.Parse(arguments, Owner.Root, Owner.IndexPath, Owner.WorkspaceUuid);
                    }
                    disconnect = WatchDisconnectAsync(pipe, session);
                    reply = await UpdateAsync(update, request.RequestId, session.Token);
                }
                await CoordinatorProtocol.WriteAsync(pipe, reply, session.Token);
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                if (request is not null && !session.IsCancellationRequested)
                {
                    try
                    {
                        var status = Status(request.RequestId);
                        await CoordinatorProtocol.WriteAsync(pipe, status with { Result = null,
                            ErrorCode = ErrorCode(error, lifetime.IsCancellationRequested) }, session.Token);
                    }
                    catch (Exception writeError) when (writeError is IOException or OperationCanceledException or ObjectDisposedException) { }
                }
            }
            finally
            {
                session.Cancel();
                if (disconnect is not null) await disconnect;
                slots.Release();
            }
        }
    }

    private void Validate(CoordinatorRequest request)
    {
        if (request.Protocol != CoordinatorProtocol.Version) throw new CliFailure("COORDINATOR_PROTOCOL_MISMATCH", 6);
        if (request.Instance != Owner.Instance || request.WorkspaceUuid != Owner.WorkspaceUuid
            || !CliPaths.SamePath(request.Root, Owner.Root) || !CliPaths.SamePath(request.IndexPath, Owner.IndexPath)
            || string.IsNullOrWhiteSpace(request.RequestId) || request.RequestId.Length > 64 || request.RequestId.Any(char.IsControl)
            || request.Operation is not ("status" or "update" or "refresh") || request.Arguments is null
            || request.Arguments.Length > 200 || request.Arguments.Any(argument => argument is null || argument.Length > 8192))
            throw new CliFailure("COORDINATOR_REQUEST_INVALID", 6);
        if (request.Operation != "status" && !request.Trusted) throw new CliFailure("WORKSPACE_UNTRUSTED", 5);
        if (request.Operation != "update" && request.Arguments.Length != 0) throw new CliFailure("COORDINATOR_REQUEST_INVALID", 6);
    }

    private static async Task WatchDisconnectAsync(Stream pipe, CancellationTokenSource session)
    {
        try
        {
            // One request per connection. EOF/cancel and unexpected extra bytes cancel only this waiter.
            await pipe.ReadExactlyAsync(new byte[1], session.Token);
            session.Cancel();
        }
        catch (Exception error) when (error is IOException or OperationCanceledException or ObjectDisposedException)
        { if (!session.IsCancellationRequested) session.Cancel(); }
    }

    internal async Task DrainAsync()
    {
        await StopWatchAsync();
        // Close admission while preserving already admitted work, including other clients.
        lock (gate) accepting = false;
        admission.Cancel();
        await listener;
        Task[] admitted;
        lock (gate) admitted = sessions.ToArray();
        await Task.WhenAll(admitted); // response writes complete before the shared lifetime is cancelled
        while (true)
        {
            lock (gate)
            {
                if (pending.Count == 0 && state != "updating") { stopping = true; state = "stopping"; break; }
            }
            await Task.Delay(20, lifetime.Token);
        }
    }

    public async ValueTask DisposeAsync()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            accepting = false;
            stopping = true;
            state = "stopping";
        }
        lifetime.Cancel();
        admission.Cancel();
        await StopWatchAsync();
        if (preparation != null) await preparation;
        if (documents != null) await documents;
        await listener;
        await runner;
        Task[] admitted;
        lock (gate) admitted = sessions.ToArray();
        await Task.WhenAll(admitted);
        try
        {
            executor?.Dispose();
            CoordinatorProtocol.Retire(Owner);
        }
        finally
        {
            writer.Dispose();
            lifetime.Dispose();
            admission.Dispose();
            signal.Dispose();
            slots.Dispose();
        }
    }
}
