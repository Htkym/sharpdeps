namespace SharpDeps.Cli;

using SharpDeps.Analysis.Roslyn;

internal sealed class CliSemanticSession : IDisposable
{
    private readonly Lock gate = new();
    private ProjectBuildRecipeCache? cache;
    private long generation;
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

    internal void Adopt(long epoch, string mode)
    {
        lock (gate)
        {
            generation = epoch;
            if (cache is null || mode is "noop" or "markdown-delta")
                return;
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
            lastUse = 0;
        }
    }

    public void Dispose() => Clear();
}
