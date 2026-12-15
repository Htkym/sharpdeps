namespace SharpDeps.Mcp;

using System.Diagnostics;
using System.Runtime.InteropServices;

internal sealed class LinuxMcpSession(int parent, Func<bool> idle)
{
    private const int Interrupted = 4;
    private const short Readable = 1;
    private const int Legacy = 80;
    private const int Modern = 81;
    private bool paused;

    internal int ExitCode(bool modern) => paused ? (modern ? Modern : Legacy) : 0;

    internal bool WaitForInput(bool complete, CancellationToken token)
    {
        var start = Environment.TickCount64;
        while (GetParent() == parent)
        {
            if (Ready(token)) return GetParent() == parent;
            if (complete && Environment.TickCount64 - start >= McpHost.IdleMilliseconds && idle())
            {
                paused = true;
                break;
            }
        }
        return false;
    }

    internal static int Run(Func<bool, ProcessStartInfo> launch, CancellationToken token)
    {
        var modern = false;
        while (true)
        {
            if (!Ready(token)) continue;
            var start = launch(modern);
            start.RedirectStandardInput = start.RedirectStandardOutput = start.RedirectStandardError = false;
            using var worker = Process.Start(start) ?? throw new InvalidOperationException("MCP worker stopped unexpectedly.");
            try
            {
                while (!worker.WaitForExit(500)) token.ThrowIfCancellationRequested();
                if (worker.ExitCode is not (Modern or Legacy)) return worker.ExitCode;
                modern = worker.ExitCode == Modern;
            }
            finally
            {
                if (!worker.HasExited)
                {
                    worker.Kill(entireProcessTree: true);
                    worker.WaitForExit();
                }
            }
        }
    }

    private static bool Ready(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var input = new PollFd { Events = Readable };
        var count = Poll(ref input, 1, 500);
        if (count == -1 && Marshal.GetLastPInvokeError() != Interrupted) throw new IOException();
        return count > 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PollFd
    {
        public int File;
        public short Events;
        public short Ready;
    }

    [DllImport("libc", EntryPoint = "poll", SetLastError = true)]
    private static extern int Poll(ref PollFd fds, nuint count, int timeout);

    [DllImport("libc", EntryPoint = "getppid")]
    private static extern int GetParent();
}
