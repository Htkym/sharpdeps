using SharpDeps.Cli;
using SharpDeps.Mcp;

internal sealed class StartupInput : IDisposable
{
    private readonly CancellationTokenSource stop = new();
    private readonly Lock gate = new();
    private readonly Task<(ReadOnlyMemory<byte> Pending, bool Modern)> pending;
    private IndexToolSession? saved;
    private volatile bool ready;

    internal StartupInput(CliWorkspace workspace, CliArguments host, ReadOnlyMemory<byte> prefix, bool modern, bool readImpact)
    {
        Console.CancelKeyPress += Cancel;
        pending = readImpact ? Task.Run(ServeAsync) : Task.FromResult((prefix, modern));

        async Task<(ReadOnlyMemory<byte>, bool)> ServeAsync()
        {
            using var input = Console.OpenStandardInput();
            using var output = Console.OpenStandardOutput();
            var transport = new McpHost(output, modernSession: modern);
            var remaining = await transport.ServeStartupAsync(input, prefix, () => ready, Impact, stop.Token);
            return (remaining, transport.ModernSession);
        }

        (string Text, bool Error) Impact(JsonElement arguments, CancellationToken token)
        {
            try
            {
                if (CliApplication.ToolError(host, workspace, "relations", arguments) is { } error)
                    return (CliApplication.Message(error.Code, error), true);
                var uuid = CliWorkspaceState.Open(workspace.BaseRoot, false).WorkspaceUuid;
                var request = new QueryRequest(uuid, arguments, true, workspace.WorktreeReadonly);
                lock (gate)
                {
                    using var transient = ready ? new IndexToolSession(workspace.IndexPath, workspace.OverlayPath) : null;
                    var session = transient ?? (saved ??= new IndexToolSession(workspace.IndexPath, workspace.OverlayPath));
                    var text = session.Access(uuid, token, (reader, cache) =>
                        new GraphQuery(reader, IndexPaths.Absolute(workspace.Root), request, token, cache).Impact());
                    return (text, false);
                }
            }
            catch (Exception error) when (error is not OutOfMemoryException and not OperationCanceledException)
            {
                return (CliApplication.Message(CliApplication.GraphFailure(error).Code, error), true);
            }
        }
    }

    private void Cancel(object? sender, ConsoleCancelEventArgs args)
    {
        args.Cancel = true;
        stop.Cancel();
    }

    [UnmanagedCallersOnly]
    internal static unsafe int Receive(nint state, nint target, int capacity)
    {
        try
        {
            var self = (StartupInput)GCHandle.FromIntPtr(state).Target!;
            if (target == 0)
            {
                self.stop.Cancel();
                return 0;
            }
            self.Release();
            var (bytes, modern) = self.pending.GetAwaiter().GetResult();
            self.stop.Token.ThrowIfCancellationRequested();
            var buffer = new Span<byte>((void*)target, capacity);
            buffer[0] = modern ? (byte)1 : (byte)0;
            bytes.Span.CopyTo(buffer[1..]);
            return bytes.Length;
        }
        catch (OperationCanceledException) { return -2; }
        catch (Exception) { return -1; }
    }

    private void Release()
    {
        Console.CancelKeyPress -= Cancel;
        lock (gate)
        {
            ready = true;
            saved?.Dispose();
            saved = null;
        }
    }

    public void Dispose()
    {
        stop.Cancel();
        ((Task)pending).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing).GetAwaiter().GetResult();
        Release();
        stop.Dispose();
    }
}
