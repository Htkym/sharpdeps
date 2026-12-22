namespace SharpDeps.Cli;

using SharpDeps.Analysis.Roslyn;
using SharpDeps.Index;

internal sealed class CliSemanticSession : IDisposable
{
    private readonly Lock gate = new();
    private ProjectBuildRecipeCache? cache;
    private long generation;
    private Dictionary<string,(IndexProject Index, CliProjectReuse.Cached Project)>? projects;
    private Timer? expiry;
    private long lastUse;
    internal static readonly TimeSpan Idle = TimeSpan.FromMinutes(10);

    internal ProjectBuildRecipeCache Acquire(long expected)
    {
        lock (gate)
        {
            if (generation != expected)
                Clear();
            expiry?.Change(Timeout.Infinite, Timeout.Infinite);
            lastUse = 0;
            return cache ??= new();
        }
    }

    internal CliProjectReuse.Cached? Read(IndexProject project, CancellationToken token)
    {
        var bytes = project.BuildCache;
        if (projects != null && projects.TryGetValue(project.Path,out var entry) && bytes.AsSpan().SequenceEqual(entry.Index.BuildCache))
            return entry.Project;
        return ProjectCache.Decode(bytes,token) is [var item] ? item : null;
    }

    internal void Adopt(long epoch, string mode, Dictionary<string,(IndexProject Index, CliProjectReuse.Cached Project)>? loaded = null)
    {
        lock (gate)
        {
            generation = epoch;
            if (cache is null || mode is "noop" or "markdown-delta")
                return;
            projects = loaded;
            lastUse = Environment.TickCount64;
            expiry ??= new(_ =>
            {
                lock (gate)
                {
                    if (lastUse == 0) return;
                    var remaining = Idle - TimeSpan.FromMilliseconds(Environment.TickCount64 - lastUse);
                    if (remaining <= TimeSpan.Zero) Clear();
                    else expiry?.Change(remaining, Timeout.InfiniteTimeSpan);
                }
            });
            expiry.Change(Idle, Timeout.InfiniteTimeSpan);
        }
    }

    internal void Clear()
    {
        lock (gate)
        {
            expiry?.Dispose();
            expiry = null;
            cache?.Dispose();
            cache = null;
            projects = null;
            lastUse = 0;
        }
    }

    public void Dispose() => Clear();
}
