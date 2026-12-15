using SharpDeps.Cli;

if (OperatingSystem.IsLinux() && (args is ["mcp", ..] || args is [var cmd, ..] && cmd.Equals("watch", StringComparison.OrdinalIgnoreCase)))
    AppContext.SetSwitch("System.Globalization.Invariant", true);
using var cancellation = new CancellationTokenSource();
Console.CancelKeyPress += (_, eventArgs) => { eventArgs.Cancel = true; cancellation.Cancel(); };
if ((OperatingSystem.IsWindows() || OperatingSystem.IsLinux()) && args is ["--watch-helper", "watch", ..])
    return await CliApplication.WatchWorkerAsync(args[1..], cancellation.Token);
if (args is ["--mcp-query-helper", var expected, "modern" or "legacy", var pid, "mcp", ..]
    && int.TryParse(pid, out var parent) && (parent == 0 || parent > 0 && OperatingSystem.IsLinux()))
    return await CliApplication.McpAsync(args[4..], Console.Error, cancellation.Token, expected, args[2] == "modern", parent);
if (args is ["mcp", ..])
    return await CliApplication.McpAsync(args, Console.Error, cancellation.Token);
if (args is ["--vscode-mutation-helper", ..])
    return await CliMutationEntry.RunAsync(args[1..], Console.OpenStandardInput(), Console.Out,
        Console.Error, cancellation.Token);
if (args is ["prompt-context", ..])
    return await CliPromptContext.RunAsync(args[1..], Console.OpenStandardInput(), Console.Out,
        Console.Error, cancellation.Token);
return await CliApplication.RunAsync(args, Console.Out, Console.Error, cancellation.Token);
