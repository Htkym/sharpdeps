namespace SharpDeps.Cli;

using System.Diagnostics;
using System.Globalization;
using System.Runtime.Versioning;
using SharpDeps.Index;

internal sealed class WatchWindow(CoordinatorOwner owner, long revision, EventWaitHandle wake, bool poll)
{
    private long deadline = poll ? 0 : Environment.TickCount64 + Idle;
    private static long Idle => (long)CliSemanticSession.Idle.TotalMilliseconds;
    internal CoordinatorOwner Owner => owner;
    internal long Revision => revision;
    internal EventWaitHandle Wake => wake;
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
        var start = CreateChild(new(options.Root, options.IndexPath, false));
        start.StandardInputEncoding = new System.Text.UTF8Encoding(false);
        start.ArgumentList.Add("--watch-helper");
        start.ArgumentList.Add("watch");
        foreach (var arg in selection.Arguments().Skip(1)) start.ArgumentList.Add(arg);
        var revision = 0L;
        var poll = false;
        while (!token.IsCancellationRequested)
        {
            using (var child = Process.Start(start) ?? throw new CliFailure("COORDINATOR_UNAVAILABLE", 6))
            {
                try
                {
                    using (var control = new BinaryWriter(child.StandardInput.BaseStream, System.Text.Encoding.UTF8, true))
                    {
                        control.Write(key.ToByteArray());
                        control.Write(instance.ToByteArray());
                        control.Write(options.WorkspaceUuid.ToByteArray());
                        control.Write(Environment.ProcessId);
                        control.Write(revision);
                        control.Write(poll);
                    }
                    var diagnostics = child.StandardError.BaseStream.CopyToAsync(Stream.Null);
                    using var stop = token.Register(() => child.StandardInput.Close());
                    var startup = await child.StandardOutput.ReadLineAsync();
                    if (startup != "ready")
                    {
                        if (token.IsCancellationRequested) break;
                        if (startup != null && startup.StartsWith("INDEX_", StringComparison.Ordinal))
                            throw new CliFailure(startup, ExitFor(startup));
                        throw new CliFailure("COORDINATOR_UNAVAILABLE", 6);
                    }
                    if (revision == 0) await error.WriteLineAsync("sharpdeps: watching workspace changes");
                    string? last = null;
                    while (await child.StandardOutput.ReadLineAsync() is { } line) last = line;
                    await Task.WhenAll(child.WaitForExitAsync(), diagnostics);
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
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            poll = WaitHandle.WaitAny([token.WaitHandle, wake], WatchResync) == WaitHandle.WaitTimeout;
        }
        return instance;
    }

    [SupportedOSPlatform("windows")]
    internal static async Task<int> WatchWorkerAsync(string[] args, CancellationToken token)
    {
        try { return await RunWatchWorkerAsync(args, token); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            var code = CliCoordinator.ErrorCode(ex);
            await Console.Out.WriteLineAsync(code);
            return ExitFor(code);
        }
    }

    [SupportedOSPlatform("windows")]
    private static async Task<int> RunWatchWorkerAsync(string[] args, CancellationToken token)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var input = new BinaryReader(Console.OpenStandardInput());
        var key = new Guid(input.ReadBytes(16));
        var instance = new Guid(input.ReadBytes(16));
        var expected = new Guid(input.ReadBytes(16));
        using var parent = Process.GetProcessById(input.ReadInt32());
        var revision = input.ReadInt64();
        var poll = input.ReadBoolean();
        var arguments = CliArguments.Parse(args);
        var workspace = CliWorkspace.Resolve(arguments);
        if (!arguments.Has("trusted") || workspace.WorktreeReadonly) return 5;
        var id = CliWorkspaceState.Open(workspace.Root, false).WorkspaceUuid;
        if (id != expected) return 6;
        var selection = CoordinatorUpdate.Parse(arguments, workspace.Root, workspace.IndexPath, id);
        var identity = new CoordinatorOwner(CoordinatorProtocol.Version, instance, id, workspace.Root, workspace.IndexPath,
            "sharpdeps-" + instance.ToString("N"), parent.Id, parent.StartTime.ToUniversalTime().ToString("o"));
        using var wake = EventWaitHandle.OpenExisting(identity.Endpoint + "-wake", new NamedWaitHandleOptions { CurrentUserOnly = true });
        var window = new WatchWindow(identity, revision, wake, poll);
        using var writer = IndexWriter.OpenWatch(workspace.Root, workspace.IndexPath, id, key, worker: true);
        await using var owner = new CliCoordinator(writer, window: window);
        _ = Task.Run(() =>
        {
            try { input.BaseStream.ReadByte(); }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException) { }
            try { lifetime.Cancel(); }
            catch (ObjectDisposedException) { }
        });
        owner.StartWatch(selection, WatchResync);
        await Console.Out.WriteLineAsync("ready");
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
