namespace SharpDeps.Mcp;

using System.Text.Unicode;

internal sealed class BoundedMcpInput(Stream input, ReadOnlyMemory<byte> prefix)
{
    internal const int MaximumMessageBytes = 64 * 1024;
    private readonly byte[] buffer = Allocate(prefix);
    private int start, next, end = prefix.Length;
    private bool first = true;

    internal ReadOnlyMemory<byte> Pending => buffer.AsMemory(start, end - start);

    internal void ConsumeLine() => start = next;

    internal Task<int>? ReadAhead(CancellationToken token)
    {
        if (next != end || end - start == buffer.Length) return null;
        if (start > 0)
        {
            buffer.AsSpan(start, end - start).CopyTo(buffer);
            next = end -= start;
            start = 0;
        }
        return AppendAsync(token);
    }

    private async Task<int> AppendAsync(CancellationToken token)
    {
        var read = await input.ReadAsync(buffer.AsMemory(end), token).AsTask().WaitAsync(token);
        end += read;
        return read;
    }

    private static byte[] Allocate(ReadOnlyMemory<byte> prefix)
    {
        var bytes = new byte[MaximumMessageBytes + 1];
        prefix.CopyTo(bytes);
        return bytes;
    }

    internal async ValueTask<ReadOnlyMemory<byte>?> ReadLineAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        start = next;
        var scan = start;
        while (true)
        {
            var i = buffer.AsSpan(scan, end - scan).IndexOf((byte)'\n');
            if (i >= 0)
            {
                next = scan + i + 1;
                return Line(next - 1);
            }
            if (end - start > MaximumMessageBytes) throw new IOException("MCP_INPUT_BUDGET_EXCEEDED");
            if (start > 0)
            {
                buffer.AsSpan(start, end - start).CopyTo(buffer);
                end -= start;
                start = 0;
            }
            scan = end;
            var read = await input.ReadAsync(buffer.AsMemory(end), token).AsTask().WaitAsync(token);
            if (read == 0)
            {
                next = end;
                if (end == 0) return null;
                return Line(end);
            }
            end += read;
        }
    }

    private ReadOnlyMemory<byte> Line(int stop)
    {
        var line = buffer.AsMemory(start, stop - start);
        if (first && line.Span.StartsWith("\uFEFF"u8)) line = line[3..];
        first = false;
        if (!Utf8.IsValid(line.Span)) throw new IOException("MCP_INPUT_ENCODING_INVALID");
        return line;
    }
}
