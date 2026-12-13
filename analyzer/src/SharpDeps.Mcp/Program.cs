namespace SharpDeps.Mcp;

using System.Reflection;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

public static class McpHost
{
    internal const string Instructions = """
        SharpDeps indexes C#, Razor, interfaces, DI, HTTP/SignalR routes and Markdown in this .NET workspace.
        Use locate for names, routes or Japanese/English concepts.
        Use inspect for declarations, implementation bridges, callers, callees and docs in one call.
        Use relations with to for shortest paths or edgeKinds to expand a facet.
        Use read for implementation lines. Use check_docs for links and symbols.
        Use sync with checkOnly for freshness. Building requires explicit permission.
        """;

    public static async Task<int> RunAsync(McpQueryAdapter adapter, CancellationToken token)
    {
        var options = new McpServerOptions
        {
            ServerInfo = new() { Name = "sharpdeps", Version = Assembly.GetEntryAssembly()!
                .GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion.Split('+')[0] },
            Capabilities = new() { Tools = new() { ListChanged = false } },
            ServerInstructions = Instructions,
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
        await server.RunAsync(token);
        return 0;
    }
}
