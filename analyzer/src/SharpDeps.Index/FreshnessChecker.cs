namespace SharpDeps.Index;

using System.Security.Cryptography;

internal static class FreshnessChecker
{
    internal static string[] Dirty(IndexReader reader, string root, bool worktree, CancellationToken token)
    {
        var inputs = new List<(string Path,long Size,long Time,byte[] Hash)>();
        using var command = reader.Command("SELECT path,size,mtime_ns,sha256 FROM files WHERE kind<>4");
        using var rows = command.ExecuteReader();
        while (rows.Read())
        {
            var path = rows.GetString(0);
            IndexSnapshotValidator.ValidateRelativePath(path);
            inputs.Add((path,rows.GetInt64(1),rows.GetInt64(2),(byte[])rows[3]));
        }
        return inputs.AsParallel().WithCancellation(token).Where(input =>
        {
            try
            {
                var path = Path.Combine(root,input.Path);
                IndexPaths.RejectLinks(path);
                var file = new FileInfo(path);
                if (!file.Exists || file.Length != input.Size) return true;
                if (!worktree && (file.LastWriteTimeUtc.Ticks - DateTime.UnixEpoch.Ticks)*100 == input.Time) return false;
                if (file.Length > IndexSnapshotValidator.MaximumInputFileBytes) return true;
                using var stream = file.OpenRead();
                return !SHA256.HashData(stream).AsSpan().SequenceEqual(input.Hash);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or IndexStoreException) { return true; }
        }).Select(f => f.Path).OrderBy(p => p,StringComparer.Ordinal).ToArray();
    }
}
