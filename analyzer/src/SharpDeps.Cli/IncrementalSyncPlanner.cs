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

    internal static CoordinatorUpdate Plan(CoordinatorUpdate update, CancellationToken token, Task<(string[] Paths, bool Git)>? discovery = null)
    {
        var options = update.Options;
        try
        {
            token.ThrowIfCancellationRequested();
            discovery ??= CliIndexer.DiscoverInputs(options.Root, options.IndexPath, token);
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
        string? optionsHash, IReadOnlyDictionary<string, long> external, CancellationToken token)
    {
        var discovery = CliIndexer.DiscoverInputs(options.Root, options.IndexPath, token);
        try { return Scan(options, files, generation, optionsHash, external, token, discovery); }
        finally { discovery.GetAwaiter().GetResult(); }
    }

    private static SyncPlan Scan(CliIndexOptions options, IReadOnlyList<IndexFile> files, long generation,
        string? optionsHash, IReadOnlyDictionary<string, long> external, CancellationToken token, Task<(string[] Paths, bool Git)> discovery)
    {
        var root = options.Root;
        var rebuild = OptionsHash(options, root, options.Target) != optionsHash;
        var previous = rebuild ? [] : files.Where(f => !f.Deleted && !SharpDeps.Query.QueryWorkspace.IsStored(f)).ToArray();
        var stats = new FileInfo[previous.Length];
        var changed = new ConcurrentBag<string>();
        const int batch = 128;
        var settings = new ParallelOptions { CancellationToken = token };
        if (!rebuild)
        {
            try
            {
                Parallel.Invoke(settings,
                    () => rebuild = !ExternalUnchanged(external),
                    () => Parallel.For(0, (previous.Length + batch - 1) / batch, settings, CheckBatch));
            }
            catch (AggregateException error)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(error.Flatten().InnerExceptions[0]);
            }
        }
        var prior = new Dictionary<string, (IndexFile File, FileInfo Info)>(previous.Length, StringComparer.Ordinal);
        for (var i = 0; i < previous.Length; i++) prior.Add(previous[i].RelativePath, (previous[i], stats[i]));
        var (pathsFound, git) = discovery.GetAwaiter().GetResult();
        if (!rebuild && git && changed.IsEmpty)
        {
            var documents = 0;
            var unchanged = true;
            foreach (var name in pathsFound)
            {
                token.ThrowIfCancellationRequested();
                if (!prior.TryGetValue(name, out var known) || CliIndexer.IsIndexOutput(known.Info.FullName, options.IndexPath))
                {
                    unchanged = false;
                    break;
                }
                if (known.File.Kind == "markdown") documents++;
            }
            if (unchanged && documents == previous.Count(f => f.Kind == "markdown"))
                return new(generation, [], [], false);
        }
        var inputs = git ? CliIndexer.ResolveGit(root, options.IndexPath, pathsFound, token, prior).ToArray() : pathsFound;
        if (rebuild)
            return new(generation, inputs, [], true);
        var discovered = inputs.Select(path => Path.GetRelativePath(root, path).Replace('\\', '/')).ToHashSet(StringComparer.Ordinal);
        var paths = changed.Concat(discovered.Except(prior.Keys))
            .Concat(previous.Where(f => f.Kind == "markdown" && !discovered.Contains(f.RelativePath)).Select(f => f.RelativePath))
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        rebuild = files.Any(file => file.Kind == IndexFileKinds.PackageSource)
            && !external.Keys.Any(path => path.EndsWith(".nupkg", StringComparison.OrdinalIgnoreCase)) || paths.Any(path => !CliIndexer.IsMarkdown(path)
            && (!prior.TryGetValue(path, out var saved) || saved.File.Kind is not ("source" or "razor")
                || !saved.Info.Exists));
        return new(generation, inputs, paths, rebuild);

        void CheckBatch(int part)
        {
            var directories = new HashSet<string>(StringComparer.Ordinal);
            for (var i = part * batch; i < Math.Min(previous.Length, (part + 1) * batch); i++)
            {
                token.ThrowIfCancellationRequested();
                var file = previous[i];
                var info = stats[i] = CliPaths.Input(root, file.RelativePath, directories);
                if (!info.Exists || file.ByteLength != info.Length)
                {
                    changed.Add(file.RelativePath);
                    continue;
                }
                if (file.MtimeNs == (info.LastWriteTimeUtc.Ticks - DateTime.UnixEpoch.Ticks) * 100)
                    continue;
                using var stream = info.OpenRead();
                if (!Convert.ToHexString(SHA256.HashData(stream)).Equals(file.ContentHash, StringComparison.OrdinalIgnoreCase))
                    changed.Add(file.RelativePath);
            }
        }
    }

    internal static async Task<bool> SyncMarkdownAsync(string root, string indexPath, CancellationToken token)
    {
        var state = CliWorkspaceState.Open(root, create: false);
        using var reader = IndexReader.Open(indexPath, state.WorkspaceUuid, token);
        var files = reader.Files(token);
        var (found, git) = await CliIndexer.DiscoverInputs(root, indexPath, token);
        var documentsFound = found.Where(CliIndexer.IsMarkdown).ToArray();
        var paths = git ? CliIndexer.ResolveGit(root, indexPath, documentsFound, token).ToArray() : documentsFound;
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
        var target = files.FirstOrDefault(f => f.Kind == "project");
        if (target is null)
            return false;
        var options = new CliIndexOptions(root, CliPaths.InRoot(root, target.RelativePath), indexPath,
            state.WorkspaceUuid, AllowSemanticReuse: true)
        {
            Plan = new(latest.Generation, paths, changed.ToArray(), false)
        };
        var built = await CliIndexer.BuildForPublicationAsync(options, null, token, null, markdownReader: latest);
        built.Publish(writer, token);
        return true;
    }
}
