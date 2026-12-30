namespace SharpDeps.Cli;

using System.Buffers;
using System.Buffers.Binary;
using System.IO.Enumeration;

public static partial class CliIndexer
{
    internal readonly record struct ScannedEntry(string FullName, FileAttributes Attributes, long Length, long MtimeNs)
    {
        internal bool Exists => Attributes != (FileAttributes)(-1) && (Attributes & FileAttributes.Directory) == 0;

        internal static ScannedEntry From(FileInfo file) => file.Exists
            ? new(file.FullName, file.Attributes, file.Length, (file.LastWriteTimeUtc.Ticks - DateTime.UnixEpoch.Ticks) * 100)
            : new(file.FullName, (FileAttributes)(-1), 0, 0);
    }

    private static readonly EnumerationOptions ScanOptions = new()
    {
        AttributesToSkip = 0, IgnoreInaccessible = false, BufferSize = 64 * 1024
    };

    private static FileSystemEnumerable<ScannedEntry> ScanDirectory(string path) =>
        new(path, static (ref FileSystemEntry entry) => new(entry.ToFullPath(), entry.Attributes,
            entry.Length, (entry.LastWriteTimeUtc.UtcTicks - DateTime.UnixEpoch.Ticks) * 100), ScanOptions);

    internal readonly record struct GitIndexStamp(long ByteLength, long MtimeNs, string Digest);
    internal readonly record struct GitInputsStamp(GitIndexStamp Index, GitIndexStamp Config)
    {
        internal string Digest => Index.Digest + Config.Digest;
    }

    internal sealed record Inventory(string[] Paths, bool Git, string? TrackedKey = null,
        Dictionary<string, ScannedEntry>? Entries = null, Dictionary<string, long>? DirectoryTimes = null,
        GitInputsStamp? Stamp = null)
    {
        internal Inventory Confirm(string root, string? expected, CancellationToken token)
            => !Git || Entries == null || TrackedKey == expected ? this : GitInventory(root, token, Stamp);

        internal Inventory? Refresh(string root, string[] changes, CancellationToken token)
        {
            if (Entries == null || DirectoryTimes == null || !IncrementalSyncPlanner.ExternalUnchanged(DirectoryTimes)
                || Git && (Stamp == null || GitStamp(root, Stamp) != Stamp))
                return null;
            if (changes.Length == 0) return this;
            var entries = new Dictionary<string, ScannedEntry>(Entries, Entries.Comparer);
            var directories = new HashSet<string>(StringComparer.Ordinal);
            foreach (var path in changes)
            {
                token.ThrowIfCancellationRequested();
                if (!entries.ContainsKey(path)) return null;
                var entry = ScannedEntry.From(CliPaths.Input(root, path, directories));
                if (!entry.Exists) return null;
                entries[path] = entry;
            }
            return this with { Entries = entries };
        }

        internal string[] MarkdownPaths(string root, string indexPath, string? expected, CancellationToken token)
        {
            var names = Paths.Where(IsMarkdown).ToArray();
            if (!Git || names.Length == 0) return names;
            if (Entries != null && TrackedKey != expected)
            {
                var selected = names.Sum(name => (long)name.Length + 3) <= 8192 ? names : null;
                names = GitPaths(root, token, selected: selected).Where(path => IsMarkdown(path) && Included(path)).ToArray();
            }
            return ResolveGit(root, indexPath, names, token).ToArray();
        }
    }

    private static void VerifyMembership(CliIndexOptions options, SyncPlan plan,
        IReadOnlyDictionary<string, long> external, CancellationToken token)
    {
        if (!IncrementalSyncPlanner.ExternalUnchanged(external, plan.MarkdownOnly ? options.Root : null))
            throw new CliIndexException("SOURCE_CHANGED_SINCE_STAGING");
        if (plan.VerifyChanges != null)
        {
            plan.VerifyChanges();
            return;
        }
        if (plan.DirectoryTimes is { } times &&
            (plan.TrackedKey == null || GitStamp(options.Root, plan.Stamp) is { } stamp && plan.TrackedKey.StartsWith(stamp.Digest, StringComparison.Ordinal)) &&
            IncrementalSyncPlanner.ExternalUnchanged(times))
            return;
        var paths = WalkInputs(options.Root, options.IndexPath, token, null);
        if (plan.DocumentsOnly) paths = paths.Where(IsMarkdown);
        if (!paths.ToHashSet(PathComparer).SetEquals(plan.Inputs))
            throw new CliIndexException("SOURCE_CHANGED_SINCE_STAGING");
    }

    private static Inventory GitInventory(string root, CancellationToken token, GitInputsStamp? prior = null)
    {
        var stamp = GitStamp(root, prior);
        var paths = GitPaths(root, token, stamp == null ? null : () => stamp = null)
            .Where(Included).Distinct(StringComparer.Ordinal).ToArray();
        if (stamp is { } before && GitStamp(root, before) is { } after && before.Digest == after.Digest)
            return new(paths, true, Fingerprint(after.Digest, paths.Order(StringComparer.Ordinal)), Stamp: after);
        return new(paths, true);
    }

    private static bool Included(string path) => IsInput(path) &&
        !path.Split('/').SkipLast(1).Any(ExcludedDirectories.Contains);

    private static string Fingerprint(string stamp, IEnumerable<string> sortedPaths)
        => stamp + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\0', sortedPaths))));

    private static GitInputsStamp? GitStamp(string root, GitInputsStamp? prior = null)
    {
        try
        {
            var git = Path.Combine(root, ".git");
            if (!Directory.Exists(git) || Path.EndsInDirectorySeparator(root)
                || Environment.GetEnvironmentVariable("GIT_DIR") != null || Environment.GetEnvironmentVariable("GIT_INDEX_FILE") != null
                || Environment.GetEnvironmentVariable("GIT_GLOB_PATHSPECS") != null || Environment.GetEnvironmentVariable("GIT_ICASE_PATHSPECS") != null
                || Environment.GetEnvironmentVariable("GIT_COMMON_DIR") != null || Environment.GetEnvironmentVariable("GIT_WORK_TREE") != null
                || Environment.GetEnvironmentVariable("GIT_CONFIG_COUNT") != null || Environment.GetEnvironmentVariable("GIT_CONFIG_PARAMETERS") != null)
                return null;
            var index = CliPaths.InRoot(root, ".git/index");
            var config = CliPaths.InRoot(root, ".git/config");
            if (Path.Exists(Path.Combine(git, "index.lock"))
                || File.Exists(Path.Combine(root, ".gitmodules")) || File.Exists(Path.Combine(git, "commondir"))
                || Directory.EnumerateFiles(git, "sharedindex.*").Any()) return null;
            var current = new GitInputsStamp(Capture(index, 64 * 1024 * 1024, prior?.Index, true),
                Capture(config, 65536, prior?.Config, false));
            return Path.Exists(Path.Combine(git, "index.lock")) ? null : current;
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or CliFailure) { return null; }

        static GitIndexStamp Capture(string path, int limit, GitIndexStamp? prior, bool indexFile)
        {
            var info = ScannedEntry.From(new FileInfo(path));
            if (!info.Exists || info.Length > limit) throw new IOException();
            if (prior is { } cached && cached.ByteLength == info.Length && cached.MtimeNs == info.MtimeNs) return cached;
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (file.Length != info.Length) throw new IOException();
            var digest = Digest(file, (int)info.Length, indexFile);
            if (info != ScannedEntry.From(new FileInfo(path))) throw new IOException();
            return new(info.Length, info.MtimeNs, digest);
        }

        static string Digest(FileStream file, int length, bool indexFile)
        {
            if (!indexFile) return Convert.ToHexStringLower(SHA256.HashData(file));
            var buffer = ArrayPool<byte>.Shared.Rent(length);
            try
            {
                var bytes = buffer.AsSpan(0, length);
                file.ReadExactly(bytes);
                if (length < 32 || !bytes[..4].SequenceEqual("DIRC"u8) ||
                    BinaryPrimitives.ReadInt32BigEndian(bytes[4..]) != 2 ||
                    !SHA1.HashData(bytes[..^20]).AsSpan().SequenceEqual(bytes[^20..]))
                    return Convert.ToHexStringLower(SHA256.HashData(bytes));
                return GitEntries(bytes[..^20]);
            }
            finally { ArrayPool<byte>.Shared.Return(buffer); }
        }
    }

    // https://git-scm.com/docs/gitformat-index#_index_entry
    private static string GitEntries(Span<byte> index)
    {
        var count = BinaryPrimitives.ReadUInt32BigEndian(index[8..]);
        var entries = index[12..];
        for (var i = 0u; i < count; i++)
        {
            if (entries.Length < 64) throw new InvalidDataException();
            var flags = BinaryPrimitives.ReadUInt16BigEndian(entries[60..]);
            var length = (flags & 0xfff) == 0xfff ? entries[62..].IndexOf((byte)0) : flags & 0xfff;
            var size = (62 + length + 8) & ~7;
            if (length <= 0 || size > entries.Length || entries[62 + length] != 0) throw new InvalidDataException();
            entries[..24].Clear();
            entries[28..40].Clear();
            entries = entries[size..];
        }
        return Convert.ToHexStringLower(SHA256.HashData(index));
    }

    private static Inventory? TrackedInventory(string root, CancellationToken token)
    {
        if (GitStamp(root) is not { } stamp) return null;
        var files = new Dictionary<string, ScannedEntry>(StringComparer.Ordinal);
        var times = new Dictionary<string, long>(PathComparer);
        var options = new ParallelOptions { CancellationToken = token };
        var dirs = new List<(string Path, long Mtime)> { (root, IncrementalSyncPlanner.Timestamp(root)) };
        var remaining = MaximumWalkEntries;
        try
        {
            while (dirs.Count != 0)
            {
                var pending = new List<(string Path, long Mtime)>();
                Parallel.ForEach(dirs, options, dir =>
                {
                    var names = new List<ScannedEntry>();
                    var subdirs = new List<(string, long)>();
                    foreach (var entry in ScanDirectory(dir.Path))
                    {
                        token.ThrowIfCancellationRequested();
                        var name = Path.GetFileName(entry.FullName.AsSpan());
                        if (Interlocked.Decrement(ref remaining) < 0 || !OperatingSystem.IsWindows() && name.Contains('\\') ||
                            name.Equals(".git", StringComparison.OrdinalIgnoreCase) && dir.Path != root ||
                            (entry.Attributes & FileAttributes.ReparsePoint) != 0)
                            throw new IOException();
                        if ((entry.Attributes & FileAttributes.Directory) != 0)
                        {
                            if (!ExcludedDirectories.GetAlternateLookup<ReadOnlySpan<char>>().Contains(name))
                                subdirs.Add((entry.FullName, entry.MtimeNs));
                        }
                        else if (IsInput(entry.FullName)) names.Add(entry);
                    }
                    lock (pending)
                    {
                        times.Add(dir.Path, dir.Mtime);
                        pending.AddRange(subdirs);
                        foreach (var file in names)
                            files.Add(string.Create(file.FullName.Length - root.Length - 1, file.FullName, static (destination, name) =>
                            {
                                name.AsSpan(name.Length - destination.Length).CopyTo(destination);
                                destination.Replace('\\', '/');
                            }), file);
                    }
                });
                dirs = pending;
            }
        }
        catch (AggregateException error) when (error.Flatten().InnerExceptions.All(e => e is IOException or UnauthorizedAccessException))
        { return null; }
        if (GitStamp(root, stamp) is not { } after || after.Digest != stamp.Digest) return null;
        var paths = files.Keys.Order(StringComparer.Ordinal).ToArray();
        return new(paths, true, Fingerprint(after.Digest, paths), files, times, after);
    }
}
