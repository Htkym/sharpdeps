namespace SharpDeps.Mcp;

using System.Reflection;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using SharpDeps.Cli;

internal static class Program
{
    public static async Task<int> Main(string[] args)
    {
#if !SHARPDEPS_NATIVE_MCP
        if (args is ["--cli-mutation-helper", "index" or "update", ..])
            return await CliMutationEntry.RunAsync(args[1..], Console.OpenStandardInput(), Console.Out, Console.Error);
#endif
        using var stop = new CancellationTokenSource();
        ConsoleCancelEventHandler cancelled = (_, eventArgs) => { eventArgs.Cancel = true; stop.Cancel(); };
        Console.CancelKeyPress += cancelled;
        try
        {
            await using var adapter = new McpQueryAdapter(McpHostOptions.Parse(args));
            var options = new McpServerOptions
            {
                ServerInfo = new() { Name = "sharpdeps", Version = typeof(Program).Assembly
                    .GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion.Split('+')[0] },
                Capabilities = new() { Tools = new() { ListChanged = false } },
                ServerInstructions = "Read known files directly. Use lookup for exact declaration locations and Markdown bindings. Use find_symbols and relations to trace C# implementations, callers and documentation across projects. Use read_symbols for saved declaration ranges and check_docs after renames or documentation edits.",
                Handlers = new()
                {
                    ListToolsHandler = (_, token) =>
                    {
                        token.ThrowIfCancellationRequested();
                        return ValueTask.FromResult(new ListToolsResult { Tools = adapter.ListTools() });
                    },
                    CallToolHandler = (request, token) => adapter.CallAsync(request.Params, token)
                }
            };
            using var input = new BoundedMcpInput(Console.OpenStandardInput());
            await using var transport = new StreamServerTransport(input, Console.OpenStandardOutput(), "sharpdeps");
            await using var server = McpServer.Create(transport, options);
            await server.RunAsync(stop.Token);
            return 0;
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { return 130; }
        catch (ArgumentException) { await Console.Error.WriteLineAsync("MCP_HOST_ARGUMENT_INVALID"); return 2; }
        catch (Exception error) when (error is not OutOfMemoryException)
        { await Console.Error.WriteLineAsync("MCP_HOST_FAILED"); return 6; }
        finally { Console.CancelKeyPress -= cancelled; }
    }
}
