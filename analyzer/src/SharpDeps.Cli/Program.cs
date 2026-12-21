using SharpDeps.Cli;

if (OperatingSystem.IsLinux() && (args is ["mcp", ..] || args is [var cmd, ..] && cmd.Equals("watch", StringComparison.OrdinalIgnoreCase)))
    AppContext.SetSwitch("System.Globalization.Invariant", true);
using var cancellation = new CancellationTokenSource();
Console.CancelKeyPress += (_, eventArgs) => { eventArgs.Cancel = true; cancellation.Cancel(); };
if (args is ["mcp", ..])
{
    Console.SetOut(TextWriter.Null);
    return await CliApplication.McpAsync(args, Console.Error, cancellation.Token);
}
return await CliApplication.RunAsync(args, Console.Out, Console.Error, cancellation.Token);
