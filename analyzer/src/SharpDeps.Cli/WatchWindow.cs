namespace SharpDeps.Cli;

using System.Diagnostics;
using System.Globalization;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;
using SharpDeps.Index;

internal sealed class WatchWindow(CoordinatorOwner owner, long revision, EventWaitHandle? wake, SafeFileHandle? changes, bool poll)
{
    private long deadline = poll ? 0 : Environment.TickCount64 + Idle;
    private static long Idle => (long)CliSemanticSession.Idle.TotalMilliseconds;
    internal CoordinatorOwner Owner => owner;
    internal long Revision => revision;
    internal CoordinatorResult? Resumed { get; set; }
    private readonly LinuxWatch? monitor = changes == null ? null : new(changes);
    internal void CancelRetirement() => monitor?.Disarm();

    internal bool PrepareRetirement(CancellationToken token)
    {
        if (wake != null) return wake.Reset();
        try
        {
            if (monitor?.Arm(owner, token) == true) return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        Used();
        return false;
    }

    internal bool Expired => Environment.TickCount64 >= Volatile.Read(ref deadline);
    internal TimeSpan Next(TimeSpan period)
        => TimeSpan.FromMilliseconds(Math.Clamp(Volatile.Read(ref deadline) - Environment.TickCount64, 0, period.TotalMilliseconds));
    internal void Used() => Volatile.Write(ref deadline, Environment.TickCount64 + Idle);
    internal TaskCompletionSource Retire { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
}

public static partial class CliApplication
{
    private static readonly TimeSpan WatchResync = TimeSpan.FromSeconds(30);

    [SupportedOSPlatform("windows")]
    private static async Task<Guid> WatchWindowsAsync(CoordinatorUpdate selection, TextWriter error, CancellationToken token)
    {
        var options = selection.Options;
        var instance = Guid.NewGuid();
        var key = Guid.NewGuid();
        using var reservation = IndexWriter.OpenWatch(options.Root, options.IndexPath, options.WorkspaceUuid, key, worker: false);
        using var wake = new EventWaitHandle(false, EventResetMode.ManualReset, "sharpdeps-" + instance.ToString("N") + "-wake",
            new NamedWaitHandleOptions { CurrentUserOnly = true });
        using var watcher = new FileSystemWatcher(options.Root)
        {
            IncludeSubdirectories = true,
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size
        };
        void Changed(object sender, FileSystemEventArgs e)
        {
            if (CoordinatorWatch.Relevant(options, e)) Signal();
        }
        void Signal()
        {
            try { wake.Set(); }
            catch (ObjectDisposedException) { }
        }
        watcher.Changed += Changed;
        watcher.Created += Changed;
        watcher.Deleted += Changed;
        watcher.Renamed += Changed;
        watcher.Error += (_, _) => Signal();
        try { watcher.EnableRaisingEvents = true; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { }
        return await SuperviseAsync(selection, error, instance, key, wake, null, token);
    }

    private static async Task<Guid> SuperviseAsync(CoordinatorUpdate selection, TextWriter error,
        Guid instance, Guid key, EventWaitHandle? wake, SafeFileHandle? lease, CancellationToken token)
    {
        var options = selection.Options;
        var expected = options.WorkspaceUuid;
        var start = CreateChild(new(options.Root, options.IndexPath, false));
        if (OperatingSystem.IsLinux()) start.KillOnParentExit = true;
        start.RedirectStandardError = OperatingSystem.IsWindows();
        start.StandardInputEncoding = new System.Text.UTF8Encoding(false);
        start.ArgumentList.Add("--watch-helper");
        start.ArgumentList.Add("watch");
        var arguments = selection.Arguments();
        for (var i = 1; i < arguments.Length; i++) start.ArgumentList.Add(arguments[i]);
        var revision = 0L;
        var poll = false;
        while (!token.IsCancellationRequested)
        {
            using var changes = lease != null ? LinuxWatch.CreateMonitor() : null;
            if (lease != null)
                start.InheritedHandles = changes is { IsInvalid: false } ? [lease, changes] : [lease];
            using (var child = Process.Start(start) ?? throw new CliFailure("COORDINATOR_UNAVAILABLE", 6))
            {
                try
                {
                    using (var control = new BinaryWriter(child.StandardInput.BaseStream, System.Text.Encoding.UTF8, true))
                    {
                        control.Write(key.ToByteArray());
                        control.Write(instance.ToByteArray());
                        control.Write(expected.ToByteArray());
                        control.Write(Environment.ProcessId);
                        control.Write(revision);
                        control.Write(poll);
                        if (lease != null)
                        {
                            control.Write(lease.DangerousGetHandle().ToInt32());
                            control.Write(changes!.DangerousGetHandle().ToInt32());
                        }
                    }
                    var diagnostics = start.RedirectStandardError ? child.StandardError.BaseStream.CopyToAsync(Stream.Null) : Task.CompletedTask;
                    using var stop = token.Register(() => child.StandardInput.Close());
                    var startup = child.StandardOutput.ReadLine();
                    if (!Guid.TryParseExact(startup, "N", out var id) || id == Guid.Empty || expected != Guid.Empty && id != expected)
                    {
                        if (token.IsCancellationRequested) break;
                        if (startup?.Split(' ') is ["error", var status, var code] && int.TryParse(status, out var exit))
                            throw new CliFailure(code, exit);
                        throw new CliFailure("COORDINATOR_UNAVAILABLE", 6);
                    }
                    expected = id;
                    if (revision == 0) await error.WriteLineAsync("sharpdeps: watching workspace changes");
                    string? last = null;
                    while (child.StandardOutput.ReadLine() is { } line) last = line;
                    child.WaitForExit();
                    await diagnostics;
                    if (token.IsCancellationRequested) break;
                    if (child.ExitCode != 0 || !long.TryParse(last, CultureInfo.InvariantCulture, out revision))
                        throw new CliFailure("COORDINATOR_UNAVAILABLE", 6);
                }
                finally
                {
                    if (!child.HasExited)
                    {
                        child.Kill(entireProcessTree: true);
                        await child.WaitForExitAsync(CancellationToken.None);
                    }
                }
            }
            if (OperatingSystem.IsWindows())
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            poll = wake != null
                ? WaitHandle.WaitAny([token.WaitHandle, wake], WatchResync) == WaitHandle.WaitTimeout
                : !LinuxWatch.Wait(changes!, WatchResync, token);
        }
        return instance;
    }

    internal static async Task<int> WatchWorkerAsync(string[] args, CancellationToken token)
    {
        try { return await RunWatchWorkerAsync(args, token); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            var (code, exit) = GraphFailure(ex);
            await Console.Out.WriteLineAsync($"error {exit} {code}");
            return exit;
        }
    }

    private static async Task<CoordinatorResult?> ResumeDocumentAsync(IndexWriter writer,
        CoordinatorUpdate selection, CancellationToken token)
    {
        Task? preparation = null;
        try
        {
            var update = IncrementalSyncPlanner.Plan(selection, token, Task.FromResult(writer.WorkspaceUuid));
            preparation = PendingReads(update.Options.Plan);
            if (update.Options.Plan is not { MarkdownOnly: true, Changed.Length: 1 }) return null;
            preparation = PrepareDocument(ref update, preparation, token);
            return TryCommitDocument(writer, ref update, token);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or IndexStoreException
            or CliIndexException or CliFailure)
        {
            return null;
        }
        finally
        {
            if (preparation != null) await preparation.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    private static async Task<int> RunWatchWorkerAsync(string[] args, CancellationToken token)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var input = new BinaryReader(Console.OpenStandardInput());
        var key = new Guid(input.ReadBytes(16));
        var instance = new Guid(input.ReadBytes(16));
        var expected = new Guid(input.ReadBytes(16));
        var parent = input.ReadInt32();
        var revision = input.ReadInt64();
        var poll = input.ReadBoolean();
        var descriptor = OperatingSystem.IsLinux() ? input.ReadInt32() : -1;
        var monitor = OperatingSystem.IsLinux() ? input.ReadInt32() : -1;
        var arguments = CliArguments.Parse(args);
        if (!arguments.Has("trusted")) throw new CliFailure("WORKSPACE_UNTRUSTED", 5);
        if (parent <= 0 || key == Guid.Empty || instance == Guid.Empty || revision < 0 ||
            expected == Guid.Empty && (!OperatingSystem.IsLinux() || revision != 0 || poll))
            throw new CliFailure("COORDINATOR_UNAVAILABLE", 6);
        var workspace = CliWorkspace.Resolve(arguments);
        if (workspace.WorktreeReadonly) throw new CliFailure("WORKTREE_READONLY", 5);
        var selection = CoordinatorUpdate.Parse(arguments, workspace.Root, workspace.IndexPath, expected);
        using var inherited = OperatingSystem.IsLinux() ? LinuxWatch.InheritLease(descriptor, workspace.IndexPath, parent) : null;
        using var changes = monitor == -1 ? null : LinuxWatch.InheritMonitor(monitor);
        var id = CliWorkspaceState.Open(workspace.Root, expected == Guid.Empty && !File.Exists(workspace.IndexPath)).WorkspaceUuid;
        if (expected != Guid.Empty && id != expected) throw new CliFailure("WORKSPACE_STATE_INVALID", 6);
        selection = selection with { Options = selection.Options with { WorkspaceUuid = id } };
        using var writer = inherited == null ? IndexWriter.OpenWatch(workspace.Root, workspace.IndexPath, id, key, worker: true, resume: revision > 0)
            : IndexWriter.OpenInheritedWatch(workspace.Root, workspace.IndexPath, id, key, inherited, parent, expected != Guid.Empty);
        var identity = new CoordinatorOwner(CoordinatorProtocol.Version, instance, id, workspace.Root, workspace.IndexPath,
            "sharpdeps-" + instance.ToString("N"), parent, writer.LeaseStartUtc);
        using var wake = OperatingSystem.IsWindows()
            ? EventWaitHandle.OpenExisting(identity.Endpoint + "-wake", new NamedWaitHandleOptions { CurrentUserOnly = true }) : null;
        _ = Task.Factory.StartNew(() =>
        {
            try { input.BaseStream.ReadByte(); }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException) { }
            try { lifetime.Cancel(); }
            catch (ObjectDisposedException) { }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        var window = new WatchWindow(identity, revision, wake, changes, poll)
        {
            Resumed = revision > 0 && !poll && !selection.Full && writer.CanReadSnapshot
                ? await ResumeDocumentAsync(writer, selection, lifetime.Token) : null
        };
        await using var owner = new CliCoordinator(writer, window: window);
        owner.StartWatch(selection, WatchResync);
        await Console.Out.WriteLineAsync(id.ToString("N"));
        var stopped = owner.Stopped;
        var ended = await Task.WhenAny(window.Retire.Task, Task.Delay(Timeout.InfiniteTimeSpan, lifetime.Token), stopped);
        if (ended == stopped) return 6;
        if (ended == window.Retire.Task)
        {
            await owner.DrainAsync();
            await Console.Out.WriteLineAsync(owner.Status("watch").DesiredRevision.ToString(CultureInfo.InvariantCulture));
        }
        return 0;
    }
}
