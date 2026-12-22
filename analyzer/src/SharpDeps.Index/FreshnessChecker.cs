namespace SharpDeps.Index;

using System.Security.Cryptography;
using SharpDeps.Analysis.Core.Text;

internal sealed class FreshnessChecker
{
    private sealed record Input(string Path, FileInfo File, string Directory, long Size, long Time, byte[] Hash);
    private readonly List<Input> inputs = [];

    internal string Root { get; }

    internal FreshnessChecker(IndexReader reader, string root, CancellationToken token)
    {
        Root = root;
        using var command = reader.Command("SELECT path,size,mtime_ns,sha256 FROM files WHERE kind<>4");
        using var rows = command.ExecuteReader();
        while (rows.Read())
        {
            token.ThrowIfCancellationRequested();
            var path = rows.GetString(0);
            IndexSnapshotValidator.ValidateRelativePath(path);
            var file = new FileInfo(Path.Combine(root, path));
            inputs.Add(new(path, file, file.DirectoryName!, rows.GetInt64(1), rows.GetInt64(2), (byte[])rows[3]));
        }
    }

    internal string[] Dirty(bool worktree, CancellationToken token)
    {
        var changed = new List<string>();
        const int batch = 64;
        Parallel.For(0, (inputs.Count + batch - 1) / batch, new ParallelOptions { CancellationToken = token }, part =>
        {
            var directories = new HashSet<string>(StringComparer.Ordinal);
            for (var i = part * batch; i < Math.Min((part + 1) * batch, inputs.Count); i++)
            {
                token.ThrowIfCancellationRequested();
                var input = inputs[i];
                if (Unchanged(input, directories)) continue;
                lock (changed) changed.Add(input.Path);
            }
        });
        changed.Sort(StringComparer.Ordinal);
        return changed.ToArray();

        bool Unchanged(Input input, HashSet<string> directories)
        {
            try
            {
                var file = input.File;
                file.Refresh();
                if (!file.Exists || file.Length != input.Size || (file.Attributes & FileAttributes.ReparsePoint) != 0)
                    return false;
                if (!worktree && (file.LastWriteTimeUtc.Ticks - DateTime.UnixEpoch.Ticks) * 100 == input.Time)
                {
                    for (var dir = input.Directory; dir != null && directories.Add(dir); dir = Path.GetDirectoryName(dir))
                    {
                        if (IndexPaths.ExistingAttributes(dir) is { } attributes && (attributes & FileAttributes.Directory) != 0)
                            continue;
                        directories.Clear();
                        return false;
                    }
                    return true;
                }
                if (file.Length > IndexSnapshotValidator.MaximumInputFileBytes) return false;
                IndexPaths.RejectLinks(file.FullName);
                using var stream = WorkspaceFile.OpenRead(file.FullName);
                return SHA256.HashData(stream).AsSpan().SequenceEqual(input.Hash);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or IndexStoreException)
            {
                directories.Clear();
                return false;
            }
        }
    }
}
