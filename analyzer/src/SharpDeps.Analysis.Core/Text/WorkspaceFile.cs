namespace SharpDeps.Analysis.Core.Text;

internal static class WorkspaceFile
{
    internal const FileShare Sharing = FileShare.ReadWrite | FileShare.Delete;

    internal static FileStream OpenRead(string path, bool useAsync = false)
        => new(path, FileMode.Open, FileAccess.Read, Sharing, 1, useAsync);

    internal static (int Start, int End, string Replacement) Change(string previous, string current)
    {
        var start = previous.AsSpan().CommonPrefixLength(current);
        var limit = Math.Min(previous.Length, current.Length) - start;
        var suffix = 0;
        while (suffix < limit && previous[^(suffix + 1)] == current[^(suffix + 1)]) suffix++;
        return (start, previous.Length - suffix, current[start..^suffix]);
    }

    internal static byte[] Read(FileStream stream, long length)
    {
        var bytes = new byte[checked((int)length)];
        stream.ReadExactly(bytes);
        if (stream.Length != length) throw new IOException("Input changed while reading.");
        return bytes;
    }
}
