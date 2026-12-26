namespace SharpDeps.Cli;

using Microsoft.CodeAnalysis.CSharp;
using System.Buffers;
using System.IO.Compression;

internal sealed class CliSemanticSession : IDisposable
{
    private readonly Lock gate = new();
    private ProjectBuildRecipeCache? cache;
    private long generation;
    private Dictionary<string,(IndexProject Index, CliProjectReuse.Cached Project)>? projects;
    private sealed record CachedHeaders(byte[] PackedHash, byte[] PrefixHash, int Length, ProjectCache.Header[] Items);
    private readonly Dictionary<string, CachedHeaders> headers = [];
    private Dictionary<string, CSharpCompilation>? declarations;
    private Timer? expiry;
    private long lastUse;
    private TimeSpan retention;
    private bool updating;
    private bool disposed;
    internal static readonly TimeSpan Idle = TimeSpan.FromSeconds(120);
    private static readonly TimeSpan PreparationIdle = TimeSpan.FromMilliseconds(500);

    internal void Prepare(CliIndexOptions options, CancellationToken token)
    {
        if (!SdkRoslyn.Available) return;
        Task? binding = null;
        ProjectBuildRecipeCache? compiler;
        try { compiler = PrepareHeaders(options, token, out binding); }
        finally { binding?.GetAwaiter().GetResult(); }
        lock (gate)
            if (compiler != null && compiler == cache && binding != null && !disposed && !updating && expiry == null)
                Touch(PreparationIdle);
    }

    private ProjectBuildRecipeCache? PrepareHeaders(CliIndexOptions options, CancellationToken token, out Task? binding)
    {
        binding = null;
        ProjectBuildRecipeCache compiler;
        IReadOnlyDictionary<string, long> external;
        var references = new HashSet<string>(StringComparer.Ordinal);
        var directories = new HashSet<string>(StringComparer.Ordinal);
        string? runtime = null;
        using (var reader = IndexReader.Open(options.IndexPath, options.WorkspaceUuid, token))
        {
            lock (gate)
            {
                if (disposed || cache != null || generation > reader.Generation) return null;
                generation = reader.Generation;
                compiler = cache = new();
            }
            external = reader.ExternalInputs;
            var remaining = IndexSnapshotValidator.MaximumInputTotalBytes;
            var prefix = new byte[128 * 1024];
            using var command = reader.Command("SELECT path,build_cache_blob FROM projects");
            using var rows = command.ExecuteReader();
            while (rows.Read())
            {
                token.ThrowIfCancellationRequested();
                var path = rows.GetString(0);
                var packed = SQLitePCL.raw.sqlite3_column_blob(rows.Handle, 1);
                using var decoder = new BrotliDecoder();
                var status = decoder.Decompress(packed, prefix, out _, out var length);
                if (status is not (OperationStatus.Done or OperationStatus.DestinationTooSmall)) throw new InvalidDataException();
                if (length == 0) continue;
                var bytes = length == prefix.Length ? prefix : prefix[..length];
                ProjectCache.Header[] items;
                try { items = ProjectCache.Headers(bytes, token); }
                catch (Exception error) when (length == prefix.Length && SnapshotDecoder.Malformed(error))
                {
                    bytes = IndexDatabase.Expand(packed.ToArray(), remaining);
                    items = ProjectCache.Headers(bytes, token);
                }
                remaining -= bytes.Length;
                if (remaining < 0 || items.Any(h => !CliPaths.SamePath(h.Recipe.Variant.ProjectPath, CliPaths.InRoot(options.Root, path))))
                    throw new InvalidDataException();
                var saved = new CachedHeaders(SHA256.HashData(packed), SHA256.HashData(bytes), bytes.Length, items);
                lock (gate)
                {
                    if (cache != compiler || updating) return null;
                    headers[path] = saved;
                }
                foreach (var item in items)
                foreach (var reference in item.Recipe.References)
                {
                    if (!references.Add(reference.Path) || runtime != null ||
                        Path.GetFileName(reference.Path) != "System.Runtime.dll" || !Current(reference.Path)) continue;
                    runtime = reference.Path;
                    binding = Task.Factory.StartNew(() =>
                    {
                        Thread.CurrentThread.Priority = ThreadPriority.BelowNormal;
                        compiler.PrepareBinding(runtime, token);
                    }, token, TaskCreationOptions.LongRunning, TaskScheduler.Default);
                }
            }
        }
        foreach (var path in references)
        {
            token.ThrowIfCancellationRequested();
            if (path != runtime && Current(path)) compiler.PrepareReference(path);
        }
        return compiler;

        bool Current(string path)
        {
            if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\", StringComparison.Ordinal)
                || path.StartsWith("//", StringComparison.Ordinal) || !external.TryGetValue(path, out var stamp)) return false;
            CliPaths.RejectLinks(path, directories);
            return IncrementalSyncPlanner.Timestamp(path) == stamp;
        }
    }

    internal ProjectCache.Header[] Headers(IndexReader reader, string path, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        CachedHeaders? saved;
        lock (gate) saved = generation == reader.Generation ? headers.GetValueOrDefault(path) : null;
        if (saved != null)
        {
            using var command = reader.Command("SELECT build_cache_blob FROM projects WHERE path=$path", ("$path", path));
            if (command.ExecuteScalar() is byte[] packed && SHA256.HashData(packed).AsSpan().SequenceEqual(saved.PackedHash))
                return saved.Items;
        }
        return reader.ReadProjects(token, path) is [{ CacheLength: > 0 } project]
            ? Headers(reader.Generation, project, token) : [];
    }

    internal ProjectCache.Header[] Headers(long epoch, IndexProject project, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var bytes = project.BuildCache;
        CachedHeaders? saved;
        lock (gate)
        {
            if (generation == epoch && projects != null && projects.TryGetValue(project.Path, out var entry)
                && bytes.AsSpan().SequenceEqual(entry.Index.BuildCache)) return [ProjectCache.Header.From(entry.Project)];
            saved = generation == epoch ? headers.GetValueOrDefault(project.Path) : null;
        }
        if (saved != null && bytes.Length >= saved.Length
            && SHA256.HashData(bytes.AsSpan(0, saved.Length)).AsSpan().SequenceEqual(saved.PrefixHash))
            return saved.Items;
        return ProjectCache.Headers(bytes, token);
    }

    internal CSharpCompilation CompileDeclarations(long epoch, IReadOnlyDictionary<string, ProjectBuildRecipe> graph,
        string owner, Func<string, GeneratedSourceDocumentInfo[]> savedGenerated, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        ProjectBuildRecipeCache? current;
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (!updating && epoch > generation) Clear();
            if (cache == null && generation <= epoch)
            {
                generation = epoch;
                cache = new();
            }
            current = generation == epoch && !updating ? cache : null;
            if (current != null && declarations != null && declarations.TryGetValue(owner, out var warmed))
            {
                Touch(Idle);
                return warmed;
            }
        }
        using var compiler = current?.ShareMetadata() ?? new ProjectBuildRecipeCache();
        var compilation = compiler.CompileDeclarations(graph, owner, savedGenerated, token);
        lock (gate)
        {
            if (current != null && current == cache && generation == epoch && !updating)
            {
                (declarations ??= [])[owner] = compilation;
                Touch(Idle);
            }
        }
        return compilation;
    }

    internal ProjectBuildRecipeCache Acquire(long expected)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (generation != expected) Clear();
            generation = expected;
            updating = true;
            lastUse = Environment.TickCount64;
            expiry?.Change(Timeout.Infinite, Timeout.Infinite);
            return cache ??= new();
        }
    }

    internal CliProjectReuse.Cached? Read(IndexProject project, CancellationToken token)
    {
        var bytes = project.BuildCache;
        lock (gate)
            if (projects != null && projects.TryGetValue(project.Path, out var entry) && bytes.AsSpan().SequenceEqual(entry.Index.BuildCache))
                return entry.Project;
        return ProjectCache.Decode(bytes, token) is [var item] ? item : null;
    }

    internal void Adopt(long epoch, string mode, Dictionary<string,(IndexProject Index, CliProjectReuse.Cached Project)>? loaded = null)
    {
        lock (gate)
        {
            generation = epoch;
            if (cache is null || mode == "noop") return;
            if (mode == "markdown-delta")
            {
                if (expiry != null && !updating) Touch(retention);
                return;
            }
            projects = loaded;
            declarations = null;
            if (mode == "tier2-full") headers.Clear();
            Touch(Idle);
            updating = false;
        }
    }

    private TimeSpan Remaining => retention - TimeSpan.FromMilliseconds(Environment.TickCount64 - lastUse);

    private void Touch(TimeSpan keepFor)
    {
        retention = keepFor;
        if (!updating) lastUse = Environment.TickCount64;
        Schedule(Remaining);
    }

    private void Schedule(TimeSpan remaining)
    {
        expiry ??= new(_ => Expire());
        if (OperatingSystem.IsLinux() && remaining > Idle / 2) remaining -= Idle / 2;
        expiry.Change(remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero, Timeout.InfiniteTimeSpan);
    }

    private void Expire()
    {
        ProjectBuildRecipeCache? compiler;
        long observed;
        lock (gate)
        {
            if (expiry == null || updating) return;
            compiler = cache;
            observed = lastUse;
            var remaining = Remaining;
            if (remaining <= TimeSpan.Zero) TrimCompilations();
            else
            {
                Schedule(remaining);
                if (!OperatingSystem.IsLinux() || retention != Idle || remaining > Idle / 2) return;
            }
        }
        ReleasePages(compiler, observed);
    }

    private void ReleasePages(ProjectBuildRecipeCache? prepared, long observed)
    {
        lock (gate)
            if (Busy()) return;
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        lock (gate)
        {
            if (Busy()) return;
            if (OperatingSystem.IsWindows()) K32EmptyWorkingSet(-1);
            else if (OperatingSystem.IsLinux()) TrimLinux();
        }

        bool Busy() => disposed || updating || prepared != cache || lastUse != observed;
    }

    private static void TrimLinux()
    {
        try { malloc_trim(0); }
        catch (Exception error) when (error is EntryPointNotFoundException or DllNotFoundException) { }
        try
        {
            const int pageOut = 21;
            const System.Globalization.NumberStyles hex = System.Globalization.NumberStyles.HexNumber;
            foreach (var line in File.ReadLines("/proc/self/maps"))
            {
                var space = line.IndexOf(' ');
                if (space <= 0 || line.Length - space < 5 || line[space + 1] != 'r') continue;
                var anonymous = line[space + 4] == 'p' && !line.Contains('/') && !line.Contains("[stack", StringComparison.Ordinal);
                var image = line[space + 2] == '-' && (line.EndsWith(".dll", StringComparison.Ordinal) || line.Contains(".so", StringComparison.Ordinal));
                if (!anonymous && !image && !line.Contains("/memfd:doublemapper", StringComparison.Ordinal)) continue;
                var dash = line.IndexOf('-');
                if (dash > 0 && dash < space &&
                    nuint.TryParse(line.AsSpan(0,dash), hex, null, out var start) &&
                    nuint.TryParse(line.AsSpan(dash+1,space-dash-1), hex, null, out var end) &&
                    end > start)
                    madvise(start, end-start, pageOut);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or DllNotFoundException or EntryPointNotFoundException) { }
    }

    [DllImport("libc", ExactSpelling = true)]
    private static extern int madvise(nuint start, nuint length, int advice);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern int K32EmptyWorkingSet(nint process);

    [DllImport("libc", ExactSpelling = true)]
    private static extern int malloc_trim(nuint padding);

    internal void TrimCompilations()
    {
        lock (gate)
        {
            if (updating) return;
            expiry?.Dispose();
            expiry = null;
            cache?.TrimCompilations();
            declarations = null;
            projects = null;
        }
    }

    internal void Clear()
    {
        lock (gate)
        {
            updating = false;
            expiry?.Dispose();
            expiry = null;
            cache?.Dispose();
            cache = null;
            headers.Clear();
            declarations = null;
            projects = null;
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            disposed = true;
            Clear();
        }
    }
}
