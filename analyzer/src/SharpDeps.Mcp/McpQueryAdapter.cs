namespace SharpDeps.Mcp;

using System.Text.Json;

public sealed partial class McpQueryAdapter(
    Func<string, JsonElement, CancellationToken, Task<(string Text, bool Error)>> execute) : IAsyncDisposable
{
    private readonly SemaphoreSlim slots = new(16, 16);
    private readonly SemaphoreSlim writer = new(1, 1);
    private readonly CancellationTokenSource stop = new();
    private readonly Dictionary<bool, Task<(string, bool)>> pending = [];

    public async ValueTask<(string Text, bool Error)> CallAsync(string name, JsonElement input, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        ValidateArguments(name, input);
        return name == "sync" && !Flag("checkOnly")
            ? await SyncAsync(Flag("full"), input).WaitAsync(token)
            : await QueryAsync(name, input, token);

        bool Flag(string name) => input.TryGetProperty(name, out var flag) && flag.GetBoolean();
    }

    private async Task<(string, bool)> QueryAsync(string name, JsonElement input, CancellationToken token)
    {
        if (!await slots.WaitAsync(TimeSpan.FromSeconds(10), token))
            throw new TimeoutException("Query queue timed out. Retry with a smaller batch.");
        try { return await execute(name, input, token); }
        finally { slots.Release(); }
    }

    private Task<(string, bool)> SyncAsync(bool full, JsonElement input)
    {
        lock (pending)
        {
            if (pending.TryGetValue(full, out var active) && !active.IsCompleted) return active;
            return pending[full] = WriteAsync();
        }

        async Task<(string, bool)> WriteAsync()
        {
            await writer.WaitAsync(stop.Token);
            try { return await execute("sync", input, stop.Token); }
            finally { writer.Release(); }
        }
    }

    internal bool Idle
    {
        get { lock (pending) return pending.Values.All(job => job.IsCompleted); }
    }

    public async ValueTask DisposeAsync()
    {
        await stop.CancelAsync();
        try { await Task.WhenAll(pending.Values); }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        finally
        {
            writer.Dispose();
            slots.Dispose();
            stop.Dispose();
        }
    }
}
