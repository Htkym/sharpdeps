using SharpDeps.Cli;

return await Program.RunAsync(args, default);

internal partial class Program
{
    [UnmanagedCallersOnly]
    public static int ResumeMcp(nint argv, int count, nint data, int size, int modern)
    {
        try
        {
            var args = new string[count];
            for (var i = 0; i < count; i++)
                args[i] = Marshal.PtrToStringAuto(Marshal.ReadIntPtr(argv, i * IntPtr.Size))!;
            var prefix = new byte[size];
            if (size != 0) Marshal.Copy(data, prefix, 0, size);
            return RunAsync(args, prefix, modern != 0).GetAwaiter().GetResult();
        }
        catch (Exception) { return 7; }
    }

    internal static async Task<int> RunAsync(string[] args, ReadOnlyMemory<byte> prefix, bool modern = false)
    {
        if (OperatingSystem.IsLinux() && (args is ["mcp", ..] || args is [var cmd, ..] && cmd.Equals("watch", StringComparison.OrdinalIgnoreCase)))
            AppContext.SetSwitch("System.Globalization.Invariant", true);
        using var cancellation = new CancellationTokenSource();
        Console.CancelKeyPress += (_, eventArgs) => { eventArgs.Cancel = true; cancellation.Cancel(); };
        if (args is ["mcp", ..])
        {
            Console.SetOut(TextWriter.Null);
            return await CliApplication.McpAsync(args, Console.Error, cancellation.Token, prefix, modern);
        }
        return await CliApplication.RunAsync(args, Console.Out, Console.Error, cancellation.Token);
    }
}
