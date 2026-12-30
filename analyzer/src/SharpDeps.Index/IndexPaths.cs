namespace SharpDeps.Index;

using System.Buffers;
using Microsoft.Win32.SafeHandles;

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
            CheckAttributes(attributes);
            return attributes;
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    private static void CheckAttributes(FileAttributes attributes)
    {
        if ((attributes & FileAttributes.ReparsePoint) != 0)
            throw new IndexStoreException("INDEX_INVALID_PATH", "Symbolic links and reparse points are not accepted by this storage owner.");
    }

    [DllImport("kernel32", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, FileShare sharing, nint security,
        FileMode mode, uint flags, nint template);

    private static SafeFileHandle OpenFile(string path)
    {
        if (!OperatingSystem.IsWindows())
            return File.OpenHandle(path, FileMode.Open, FileAccess.Read, WorkspaceFile.Sharing);
        const uint read = 0x80000000, openReparsePoint = 0x00200000;
        if (path.Length >= 260)
            path = path.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + path[2..] : @"\\?\" + path;
        var handle = CreateFileW(path, read, WorkspaceFile.Sharing, 0, FileMode.Open, openReparsePoint, 0);
        if (!handle.IsInvalid) return handle;
        var error = Marshal.GetLastPInvokeError();
        handle.Dispose();
        ExistingAttributes(path);
        throw new IOException("Cannot open source input.", new System.ComponentModel.Win32Exception(error));
    }

    [DllImport("kernel32", ExactSpelling = true, SetLastError = true)]
    private static extern bool ReadFile(SafeFileHandle file, ref byte buffer, int count, out int read, nint overlapped);

    internal static string[] DirtyInputs(string root, IReadOnlyList<IndexFile> files, CancellationToken token,
        Action<string, string>? recordText = null)
    {
        var dirty = new List<string>();
        CheckInputs(root, files, token, null, recordText, dirty);
        dirty.Sort(StringComparer.Ordinal);
        return dirty.ToArray();
    }

    public static void VerifyInputs(string root, IReadOnlyList<IndexFile> files, CancellationToken token,
        IReadOnlyDictionary<string, string>? storedBodies = null, Action<string,string>? recordText = null)
        => CheckInputs(root, files, token, storedBodies, recordText, null);

    internal static Task VerifyRetainedAsync(string root, IndexFile[] files, CancellationToken token)
        => Task.Run(() => VerifyInputs(root, files, token), token);

    private static void CheckInputs(string root, IReadOnlyList<IndexFile> files, CancellationToken token,
        IReadOnlyDictionary<string, string>? storedBodies, Action<string,string>? recordText, List<string>? dirty)
    {
        var rootPrefix = Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar;
        if (files.Count < (OperatingSystem.IsWindows() ? 16 : 128))
        {
            foreach (var input in files) Verify(input, null);
        }
        else
        {
            try
            {
                Parallel.For(0, files.Count,
                    new ParallelOptions { CancellationToken = token },
                    () => new HashSet<string>(StringComparer.Ordinal),
                    (i, _, directories) =>
                    {
                        Verify(files[i], directories);
                        return directories;
                    }, directories =>
                    {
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
            if (dirty is null) VerifyFile(input, directories);
            else if (!input.IsStored && !input.Deleted)
            {
                try { VerifyFile(input, directories); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or
                    IndexStoreException { Code: "SOURCE_CHANGED_SINCE_STAGING" or "INDEX_INVALID_PATH" })
                {
                    directories?.Clear();
                    lock (dirty) dirty.Add(input.RelativePath);
                }
            }
        }

        void VerifyFile(IndexFile input, HashSet<string>? directories)
        {
            if (input.IsStored)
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
            ValidateRelativePath(input.RelativePath);
            var path = Path.GetFullPath(Path.Combine(root, input.RelativePath));
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (!path.StartsWith(rootPrefix, comparison))
                throw new IndexStoreException("INDEX_INVALID_PATH", "Input is outside the declared workspace.");
            if (!OperatingSystem.IsWindows() || input.Deleted) ExistingAttributes(path);
            for (var dir = Path.GetDirectoryName(path.AsSpan()); !dir.IsEmpty; dir = Path.GetDirectoryName(dir))
            {
                if (directories != null && directories.GetAlternateLookup<ReadOnlySpan<char>>().Contains(dir)) break;
                var parent = dir.ToString();
                ExistingAttributes(parent);
                directories?.Add(parent);
            }
            if (input.Deleted)
            {
                if (File.Exists(path) || Directory.Exists(path)) Changed();
                return;
            }
            try
            {
                if (input.ByteLength is < 0 or > MaximumInputFileBytes) Changed();
                var size = checked((int)input.ByteLength);
                using var handle = OpenFile(path);
                if (OperatingSystem.IsWindows()) CheckAttributes(File.GetAttributes(handle));
                var buffer = ArrayPool<byte>.Shared.Rent(size + 1);
                try
                {
                    var count = 0;
                    while (count <= size)
                    {
                        int read;
                        if (!OperatingSystem.IsWindows())
                            read = RandomAccess.Read(handle, buffer.AsSpan(count, size + 1 - count), count);
                        else if (!ReadFile(handle, ref buffer[count], size + 1 - count, out read, 0))
                            throw new IOException("Cannot read source input.", new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError()));
                        count += read;
                        if (OperatingSystem.IsWindows() || read == 0) break;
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
