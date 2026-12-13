namespace SharpDeps.Cli;

using System.Collections.Concurrent;
using System.Security.Cryptography;
using SharpDeps.Index;

internal sealed record SyncPlan(long Generation, string[] Inputs, string[] Changed, bool Rebuild)
{
    internal bool MarkdownOnly => !Rebuild && Changed.Length != 0 && Changed.All(CliIndexer.IsMarkdown);
}

internal static class IncrementalSyncPlanner
{
    internal static string OptionsHash(CliIndexOptions options, string root, string target)
    {
        var projects = (options.ProjectPaths ?? []).Select(path => CliPaths.InRoot(root, path)).Order(StringComparer.Ordinal);
        string[] values = [root, target, options.WorkspaceUuid.ToString("N"), Environment.GetEnvironmentVariable("NUGET_PACKAGES") ?? "",
            options.Configuration, options.Platform ?? "", options.TargetFramework ?? "", .. projects];
        return Convert.ToHexStringLower(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(string.Join('\0', values))));
    }

    internal static long Timestamp(string path)
        => (File.GetLastWriteTimeUtc(path).Ticks - DateTime.UnixEpoch.Ticks) * 100;

    internal static bool ExternalUnchanged(IReadOnlyDictionary<string, long> files)
    {
        var valid = true;
        Parallel.ForEach(files, (entry, loop) =>
        {
            var path = entry.Key;
            if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\", StringComparison.Ordinal)
                || path.StartsWith("//", StringComparison.Ordinal) || Timestamp(path) != entry.Value)
            {
                Volatile.Write(ref valid, false);
                loop.Stop();
            }
        });
        return valid;
    }

    internal static CoordinatorUpdate Plan(CoordinatorUpdate update, CancellationToken token, Task<string[]>? discovery = null)
    {
        var options = update.Options;
        try
        {
            token.ThrowIfCancellationRequested();
            discovery ??= Task.Run(() => CliIndexer.WalkInputs(options.Root, options.IndexPath, token, null).ToArray(), token);
            SyncInputs reader;
            SyncPlan plan;
            try
            {
                reader = SyncInputs.Load(options.IndexPath, options.WorkspaceUuid);
                plan = Scan(options, reader.Files, reader.Generation, reader.OptionsHash, reader.ExternalInputs, token, discovery);
            }
            finally { discovery.GetAwaiter().GetResult(); }
            return update with
            {
                Options = options with { Plan = plan },
                Noop = !plan.Rebuild && plan.Changed.Length == 0
                    ? new(reader.WorkspaceId, reader.SnapshotId, reader.Generation, reader.Coverage.ToString(),
                        "noop", reader.Files.Count, reader.NodeCount, reader.EdgeCount) : null
            };
        }
        catch (IndexStoreException error) when (error.Code == "INDEX_NO_SNAPSHOT") { return update; }
    }

    internal static SyncPlan Scan(CliIndexOptions options, IReadOnlyList<IndexFile> files, long generation,
        string? optionsHash, IReadOnlyDictionary<string, long> external, CancellationToken token, Task<string[]>? discovery = null)
    {
        var root = options.Root;
        var rebuild = OptionsHash(options, root, options.Target) != optionsHash || !ExternalUnchanged(external);
        var inputs = discovery?.GetAwaiter().GetResult() ?? CliIndexer.WalkInputs(root, options.IndexPath, token, null).ToArray();
        if (rebuild)
            return new(generation, inputs, [], true);
        var previous = files.Where(f => !f.Deleted && !SharpDeps.Query.QueryWorkspace.IsStored(f))
            .ToDictionary(f => f.RelativePath, StringComparer.Ordinal);
        var discovered = inputs.Select(path => Path.GetRelativePath(root, path).Replace('\\', '/')).ToHashSet(StringComparer.Ordinal);
        var changed = new ConcurrentBag<string>();
        Parallel.ForEach(previous.Values, new ParallelOptions { CancellationToken = token }, file =>
        {
            var path = discovered.Contains(file.RelativePath) ? Path.Combine(root, file.RelativePath)
                : CliPaths.InRoot(root, file.RelativePath);
            var info = new FileInfo(path);
            if (!info.Exists || file.ByteLength != info.Length || file.Kind == "markdown" && !discovered.Contains(file.RelativePath))
            {
                changed.Add(file.RelativePath);
                return;
            }
            if (file.MtimeNs == (info.LastWriteTimeUtc.Ticks - DateTime.UnixEpoch.Ticks) * 100)
                return;
            using var stream = File.OpenRead(path);
            if (!Convert.ToHexString(SHA256.HashData(stream)).Equals(file.ContentHash, StringComparison.OrdinalIgnoreCase))
                changed.Add(file.RelativePath);
        });
        var paths = changed.Concat(discovered.Except(previous.Keys)).Order(StringComparer.Ordinal).ToArray();
        rebuild = files.Any(file => file.Kind == IndexFileKinds.PackageSource)
            && !external.Keys.Any(path => path.EndsWith(".nupkg", StringComparison.OrdinalIgnoreCase)) || paths.Any(path => !CliIndexer.IsMarkdown(path)
            && (!previous.TryGetValue(path, out var file) || file.Kind is not ("source" or "razor")
                || !File.Exists(Path.Combine(root, path))));
        return new(generation, inputs, paths, rebuild);
    }

    internal static async Task<bool> SyncMarkdownAsync(string root, string indexPath, CancellationToken token)
    {
        var state = CliWorkspaceState.Open(root, create: false);
        using var reader = IndexReader.Open(indexPath, state.WorkspaceUuid, token);
        var files = reader.Files(token);
        var paths = CliIndexer.WalkInputs(root, indexPath, token, null).Where(CliIndexer.IsMarkdown).ToArray();
        var documents = files.Where(f => f.Kind == "markdown" && !f.Deleted).ToDictionary(f => f.RelativePath);
        var changed = new List<string>();
        foreach (var path in paths)
        {
            var relative = Path.GetRelativePath(root, path).Replace('\\', '/');
            if (!documents.Remove(relative, out var file) || Timestamp(path) != file.MtimeNs || new FileInfo(path).Length != file.ByteLength)
                changed.Add(relative);
        }
        changed.AddRange(documents.Keys);
        if (changed.Count == 0)
            return false;
        using var writer = IndexWriter.Open(root, indexPath, state.WorkspaceUuid, true);
        using var latest = IndexReader.Open(indexPath, state.WorkspaceUuid, token);
        if (latest.Generation != reader.Generation)
            return false;
        var previous = latest.Snapshot(token);
        var target = files.FirstOrDefault(f => f.Kind == "project");
        if (target is null)
            return false;
        var options = new CliIndexOptions(root, CliPaths.InRoot(root, target.RelativePath), indexPath,
            state.WorkspaceUuid, AllowSemanticReuse: true)
        {
            Plan = new(previous.Graph.Generation, paths, changed.ToArray(), false)
        };
        var built = await CliIndexer.BuildForPublicationAsync(options, previous, token);
        built.Publish(writer, token);
        return true;
    }
}
