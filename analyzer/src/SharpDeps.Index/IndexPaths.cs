namespace SharpDeps.Index;

using System.Buffers;
using System.Security.Cryptography;
using System.Text;
using SharpDeps.Analysis.Core.Text;

internal static class IndexPaths
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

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
            foreach (var input in files) Verify(input, null);
        }
        else
        {
            try
            {
                const int batch = 64;
                Parallel.For(0, (files.Count + batch - 1) / batch, new ParallelOptions { CancellationToken = token }, part =>
                {
                    var directories = new HashSet<string>(StringComparer.Ordinal);
                    for (int i = part * batch; i < Math.Min((part + 1) * batch, files.Count); i++)
                        Verify(files[i], directories);
                    foreach (var directory in directories) ExistingAttributes(directory);
                });
            }
            catch (AggregateException error)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(error.Flatten().InnerExceptions[0]);
            }
        }

        void Verify(IndexFile input, HashSet<string>? directories)
        {
            token.ThrowIfCancellationRequested();
            if (input.Kind is IndexFileKinds.GeneratedSource or IndexFileKinds.PackageSource)
            {
                // A retained input has a virtual path: only its stored body can be
                // verified, and it must never be resolved against the filesystem.
                if (input.Deleted) return;
                if (storedBodies is not null && storedBodies.TryGetValue(input.SourceId, out var body))
                {
                    var bytes = StrictUtf8.GetBytes(body);
                    if (bytes.LongLength != input.ByteLength) Changed();
                    if (Convert.ToHexStringLower(SHA256.HashData(bytes)) != input.ContentHash) Changed();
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
            ExistingAttributes(path);
            for (var dir = Path.GetDirectoryName(path); !string.IsNullOrEmpty(dir) && directories?.Add(dir) != false; dir = Path.GetDirectoryName(dir))
                ExistingAttributes(dir);
            if (input.Deleted)
            {
                if (File.Exists(path) || Directory.Exists(path)) Changed();
                return;
            }
            try
            {
                if (input.ByteLength is < 0 or > IndexSnapshotValidator.MaximumInputFileBytes) Changed();
                var size = checked((int)input.ByteLength);
                using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, WorkspaceFile.Sharing);
                var buffer = ArrayPool<byte>.Shared.Rent(size + 1);
                try
                {
                    var count = 0;
                    while (count <= size)
                    {
                        var read = RandomAccess.Read(handle, buffer.AsSpan(count, size + 1 - count), count);
                        if (read == 0) break;
                        count += read;
                    }
                    if (count != size) Changed();
                    var bytes = buffer.AsSpan(0, size);
                    Span<byte> actual = stackalloc byte[32];
                    Span<char> expected = stackalloc char[64];
                    SHA256.HashData(bytes, actual);
                    if (!Convert.TryToHexStringLower(actual, expected, out _) ||
                        !expected.SequenceEqual(input.ContentHash.AsSpan())) Changed();
                    if (input.Utf16Length is not { } length) return;
                    if (recordText == null && !bytes.Contains((byte)0) &&
                        !bytes.StartsWith(Encoding.Unicode.Preamble) && !bytes.StartsWith(Encoding.BigEndianUnicode.Preamble))
                    {
                        if ((size != length || !Ascii.IsValid(bytes)) && StrictUtf8.GetCharCount(bytes) != length) Changed();
                        return;
                    }
                    var text = SourceTextEncoding.Decode(bytes);
                    if (text.Length != length) Changed();
                    recordText?.Invoke(input.SourceId, text);
                }
                finally { ArrayPool<byte>.Shared.Return(buffer); }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or DecoderFallbackException)
            { throw new IndexStoreException("SOURCE_CHANGED_SINCE_STAGING", "An input cannot be verified against the staged manifest.", error); }
        }
        token.ThrowIfCancellationRequested();
        static void Changed() => throw new IndexStoreException("SOURCE_CHANGED_SINCE_STAGING", "An input changed after staging.");
    }
}
