namespace SharpDeps.Mcp;

using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;

public sealed partial class McpQueryAdapter(
    Func<string, JsonElement, CancellationToken, Task<(string Text, bool Error)>> execute) : IAsyncDisposable
{
    private readonly SemaphoreSlim slots = new(16, 16);
    private readonly SemaphoreSlim writer = new(1, 1);
    private readonly CancellationTokenSource stop = new();
    private readonly Dictionary<bool, Task<(string, bool)>> pending = [];

    public IList<Tool> ListTools() => [.. Tools.Values];

    public async ValueTask<CallToolResult> CallAsync(CallToolRequestParams request, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var input = JsonSerializer.SerializeToElement(request.Arguments ?? new Dictionary<string, JsonElement>());
        ValidateArguments(request.Name, input);
        (string text, bool error) = request.Name == "sync" && !Flag("checkOnly")
            ? await SyncAsync(Flag("full"), input).WaitAsync(token)
            : await QueryAsync(request.Name, input, token);
        return new() { Content = [new TextContentBlock { Text = text }], IsError = error };

        bool Flag(string name) => input.TryGetProperty(name, out var flag) && flag.GetBoolean();
    }

    private async Task<(string, bool)> QueryAsync(string name, JsonElement input, CancellationToken token)
    {
        if (!await slots.WaitAsync(TimeSpan.FromSeconds(10), token))
            throw new McpProtocolException("Query queue timed out. Retry with a smaller batch.", McpErrorCode.InternalError);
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
