namespace SharpDeps.Mcp;

using System.Diagnostics;
using System.Globalization;
using System.Text;

internal static class McpRelay
{
    internal static async Task RunAsync(Func<bool, ProcessStartInfo> launch, bool modern, string first,
        StreamReader input, Stream output, CancellationToken token)
    {
        Task<string?> next = Task.FromResult<string?>(first);
        while (await next.WaitAsync(token) != null)
        {
            var start = launch(modern);
            start.StandardInputEncoding = new UTF8Encoding(false);
            using var worker = Process.Start(start) ?? throw new InvalidOperationException("MCP worker stopped unexpectedly.");
            try
            {
                worker.StandardInput.NewLine = "\n";
                var exit = worker.WaitForExitAsync(token);
                var response = start.RedirectStandardOutput ? worker.StandardOutput.BaseStream.CopyToAsync(output, token) : exit;
                var idle = worker.StandardError.ReadLineAsync(token).AsTask();
                long sent = 0;
                while (true)
                {
                    var ready = await Task.WhenAny(next, idle, response).WaitAsync(token);
                    if (ready == response) throw new InvalidOperationException("MCP worker stopped unexpectedly.");
                    if (ready == idle)
                    {
                        var status = await idle ?? throw new InvalidOperationException("MCP worker stopped unexpectedly.");
                        var count = sent.ToString(CultureInfo.InvariantCulture);
                        if (status == "modern " + count || status == "legacy " + count)
                        {
                            modern = status.StartsWith("modern ", StringComparison.Ordinal);
                            break;
                        }
                        idle = worker.StandardError.ReadLineAsync(token).AsTask();
                        continue;
                    }
                    if (await next is not { } line) break;
                    await worker.StandardInput.WriteLineAsync(line.AsMemory(), token);
                    sent++;
                    next = input.ReadLineAsync(token).AsTask();
                }
                worker.StandardInput.Close();
                await Task.WhenAll(response, exit).WaitAsync(TimeSpan.FromSeconds(5), token);
                if (worker.ExitCode != 0) throw new InvalidOperationException("MCP worker stopped unexpectedly.");
            }
            finally
            {
                if (!worker.HasExited)
                {
                    worker.Kill(entireProcessTree: true);
                    await worker.WaitForExitAsync(CancellationToken.None);
                }
            }
            if (!next.IsCompleted && OperatingSystem.IsWindows())
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        }
    }
}
