using SharpDeps.Cli;
using SharpDeps.Mcp;

return await Program.RunAsync(args);

internal partial class Program
{
    private delegate int Receive(nint state, nint bytes, int capacity);

    [UnmanagedCallersOnly]
    public static int ResumeMcp(nint argv, int count, nint state, nint receive)
    {
        try
        {
            var args = new string[count];
            for (var i = 0; i < count; i++)
                args[i] = Marshal.PtrToStringAuto(Marshal.ReadIntPtr(argv, i * IntPtr.Size))!;
            return RunAsync(args, state, receive).GetAwaiter().GetResult();
        }
        catch (Exception) { return 7; }
    }

    private static (ReadOnlyMemory<byte>, bool) TakeInput(nint state, nint receive, CancellationTokenSource cancellation)
    {
        var buffer = new byte[BoundedMcpInput.MaximumMessageBytes + 2];
        var pin = GCHandle.Alloc(buffer, GCHandleType.Pinned);
        try
        {
            var transfer = Marshal.GetDelegateForFunctionPointer<Receive>(receive);
            using var signal = cancellation.Token.Register(() => transfer(state, 0, 0));
            var size = transfer(state, pin.AddrOfPinnedObject(), buffer.Length);
            if (size == -2) cancellation.Cancel();
            cancellation.Token.ThrowIfCancellationRequested();
            if (size < 0 || size >= buffer.Length) throw new IOException("MCP_INPUT_HANDOFF_FAILED");
            return (buffer.AsMemory(1, size), buffer[0] != 0);
        }
        finally { pin.Free(); }
    }

    internal static async Task<int> RunAsync(string[] args, nint state = 0, nint receive = 0)
    {
        if (OperatingSystem.IsLinux() && (args is ["mcp", ..] || args is [var cmd, ..] && cmd.Equals("watch", StringComparison.OrdinalIgnoreCase)))
            AppContext.SetSwitch("System.Globalization.Invariant", true);
        using var cancellation = new CancellationTokenSource();
        Console.CancelKeyPress += (_, eventArgs) => { eventArgs.Cancel = true; cancellation.Cancel(); };
        if (args is ["mcp", ..])
        {
            Console.SetOut(TextWriter.Null);
            return await CliApplication.McpAsync(args, Console.Error, cancellation.Token,
                receive == 0 ? null : () => TakeInput(state, receive, cancellation));
        }
        return await CliApplication.RunAsync(args, Console.Out, Console.Error, cancellation.Token);
    }
}
