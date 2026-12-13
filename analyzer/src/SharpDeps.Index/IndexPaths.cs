namespace SharpDeps.Index;

using System.Security.Cryptography;
using System.Text;
using SharpDeps.Analysis.Core.Text;

internal static class IndexPaths
{
    public static string Absolute(string path)
    {
        if (!Path.IsPathFullyQualified(path) || path.Contains('|') || path.Contains('?'))
            throw new IndexStoreException("INDEX_INVALID_PATH", "An absolute local filesystem path is required.");
        var full = Path.GetFullPath(path);
        RejectLinks(full);
        return full;
    }
    public static void RejectLinks(string path)
    {
        for (var entry = path; !string.IsNullOrEmpty(entry); entry = Path.GetDirectoryName(entry))
        {
            ExistingAttributes(entry);
        }
    }
    internal static FileAttributes? ExistingAttributes(string path)
    {
        try
        {
            var attributes = File.GetAttributes(path);
            if ((attributes & FileAttributes.ReparsePoint) != 0)
                throw new IndexStoreException("INDEX_INVALID_PATH", "Symbolic links and reparse points are not accepted by this storage owner.");
            return attributes;
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }
    public static void VerifyInputs(string root, IReadOnlyList<IndexFile> files, CancellationToken token,
        IReadOnlyDictionary<string, string>? storedBodies = null, Action<string,string>? recordText = null)
    {
        var rootPrefix = Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar;
        if (files.Count < 128)
        {
            foreach (var input in files) Verify(input);
        }
        else
        {
            try
            {
                Parallel.ForEach(files, new ParallelOptions { CancellationToken = token }, Verify);
            }
            catch (AggregateException error)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(error.Flatten().InnerExceptions[0]);
            }
        }

        void Verify(IndexFile input)
        {
            token.ThrowIfCancellationRequested();
            if (input.Kind is IndexFileKinds.GeneratedSource or IndexFileKinds.PackageSource)
            {
                // A retained input has a virtual path: only its stored body can be
                // verified, and it must never be resolved against the filesystem.
                if (input.Deleted) return;
                if (storedBodies is not null && storedBodies.TryGetValue(input.SourceId, out var body))
                {
                    var bytes = new UTF8Encoding(false, true).GetBytes(body);
                    if (bytes.LongLength != input.ByteLength) Changed();
                    if (Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant() != input.ContentHash) Changed();
                    if (input.Utf16Length is { } length && body.Length != length) Changed();
                    recordText?.Invoke(input.SourceId,body);
                }
                else Changed();
                return;
            }
            IndexSnapshotValidator.ValidateRelativePath(input.RelativePath);
            var path = Path.GetFullPath(Path.Combine(root, input.RelativePath));
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (!path.StartsWith(rootPrefix, comparison))
                throw new IndexStoreException("INDEX_INVALID_PATH", "Input is outside the declared workspace.");
            RejectLinks(path);
            if (input.Deleted)
            {
                if (File.Exists(path) || Directory.Exists(path)) Changed();
                return;
            }
            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                if (stream.Length != input.ByteLength) Changed();
                var bytes = new byte[checked((int)stream.Length)];
                stream.ReadExactly(bytes);
                if (stream.ReadByte() != -1 || stream.Length != input.ByteLength)
                    Changed();
                var hash = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
                if (hash != input.ContentHash) Changed();
                if (input.Utf16Length is { } length)
                {
                    var text = SourceTextEncoding.Decode(bytes);
                    if (text.Length != length) Changed();
                    recordText?.Invoke(input.SourceId,text);
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or DecoderFallbackException)
            { throw new IndexStoreException("SOURCE_CHANGED_SINCE_STAGING", "An input cannot be verified against the staged manifest.", error); }
        }
        token.ThrowIfCancellationRequested();
        static void Changed() => throw new IndexStoreException("SOURCE_CHANGED_SINCE_STAGING", "An input changed after staging.");
    }
}
