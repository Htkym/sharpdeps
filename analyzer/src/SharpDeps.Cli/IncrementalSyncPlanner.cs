namespace SharpDeps.Cli;

using System.Security.Cryptography;
using SharpDeps.Index;

internal sealed record SyncPlan(long Generation, string[] Inputs, string[] Changed, bool Rebuild, string? TrackedKey = null)
{
    internal SyncInputs? Previous { get; init; }
    internal Task<SyncPlan>? Confirmation { get; init; }
    internal Task<CliIndexer.PreparedAppend?>? PreparedDocument { get; init; }
    internal IReadOnlyDictionary<string, long>? DirectoryTimes { get; init; }
    internal bool DocumentsOnly { get; init; }
    internal bool MarkdownOnly => !Rebuild && Changed.Length != 0 && Changed.All(CliIndexer.IsMarkdown);
}

internal static class IncrementalSyncPlanner
{
    internal static string OptionsHash(CliIndexOptions options, string root, string target)
    {
        var projects = (options.ProjectPaths ?? []).Select(path => CliPaths.InRoot(root, path)).Order(StringComparer.Ordinal);
        string[] values = ["sharpdeps.sync/2", root, target, options.WorkspaceUuid.ToString("N"), Environment.GetEnvironmentVariable("NUGET_PACKAGES") ?? "",
            options.Configuration, options.Platform ?? "", options.TargetFramework ?? "", .. projects];
        return Convert.ToHexStringLower(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(string.Join('\0', values))));
    }

    internal static long Timestamp(string path)
        => (File.GetLastWriteTimeUtc(path).Ticks - DateTime.UnixEpoch.Ticks) * 100;

    internal static bool ExternalUnchanged(IReadOnlyDictionary<string, long> files)
    {
        var valid = true;
        var entries = files.ToArray();
        Parallel.For(0, entries.Length, (i, loop) =>
        {
            var entry = entries[i];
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

    internal static CoordinatorUpdate Plan(CoordinatorUpdate update, CancellationToken token, Task<Guid>? identity = null)
    {
        token.ThrowIfCancellationRequested();
        var discovery = CliIndexer.DiscoverInputs(update.Options.Root, update.Options.IndexPath, token, dedicated: identity != null);
        var workspace = identity ?? Task.FromResult(update.Options.WorkspaceUuid);
        Task<SyncPlan>? checking = null;
        SyncPlan? plan = null;
        string? LoadDocuments(SyncInputs saved)
        {
            var selection = ResolveWorkspace();
            if (saved.OptionsHash != OptionsHash(selection, selection.Root, selection.Target)) return null;
            var directories = new HashSet<string>(StringComparer.Ordinal);
            foreach (var file in saved.Files)
            {
                if (file.Kind != "markdown" || file.Deleted || !CliIndexer.IsMarkdown(file.RelativePath)) continue;
                if (discovery.IsCompleted)
                {
                    plan = Inspect(selection, saved);
                    return plan is { MarkdownOnly: true, Changed: [var relative] } ? relative : null;
                }
                var info = CliPaths.Input(selection.Root, file.RelativePath, directories);
                if (!info.Exists || Matches(file, info)) continue;
                checking = Task.Run(() => Inspect(selection, saved), token);
                if (selection.MetricsDirectory == null && selection.TimeoutSeconds != 0 &&
                    saved.TrackedKey != null && saved.Files.Count >= 128)
                    plan = new(saved.Generation, [info.FullName], [file.RelativePath], false, saved.TrackedKey)
                        { Confirmation = checking };
                return file.RelativePath;
            }
            return null;
        }
        SyncPlan Inspect(CliIndexOptions options, SyncInputs saved) => Scan(options, saved.Files, saved.Generation,
            saved.OptionsHash, saved.ExternalInputs, token, discovery, saved.TrackedKey);
        var transferred = false;
        SyncInputs? reader = null;
        try
        {
            try
            {
                reader = SyncInputs.Load(update.Options.IndexPath, workspace, identity == null ? null : LoadDocuments, token);
            }
            catch (IndexStoreException error) when (error.Code == "INDEX_NO_SNAPSHOT")
            {
                return update with { Options = ResolveWorkspace() };
            }
            var options = ResolveWorkspace();
            plan ??= checking?.GetAwaiter().GetResult() ?? Inspect(options, reader);
            var result = update with
            {
                Options = options with { Plan = plan with { Previous = reader } },
                Noop = !plan.Rebuild && plan.Changed.Length == 0
                    ? new(reader.WorkspaceId, reader.SnapshotId, reader.Generation, reader.Coverage.ToString(),
                        "noop", reader.Files.Count, reader.NodeCount, reader.EdgeCount) : null
            };
            transferred = plan.Confirmation != null;
            return result;
        }
        finally
        {
            if (!transferred)
            {
                Task ready = discovery;
                if (checking != null) ready = Task.WhenAll(ready, checking);
                if (reader?.PendingDocument is { } reading) ready = Task.WhenAll(ready, reading);
                ready.GetAwaiter().GetResult();
            }
        }

        CliIndexOptions ResolveWorkspace() => identity == null ? update.Options
            : update.Options with { WorkspaceUuid = identity.GetAwaiter().GetResult() };
    }

    internal static SyncPlan Scan(CliIndexOptions options, IReadOnlyList<IndexFile> files, long generation,
        string? optionsHash, IReadOnlyDictionary<string, long> external, CancellationToken token)
    {
        var discovery = CliIndexer.DiscoverInputs(options.Root, options.IndexPath, token);
        try { return Scan(options, files, generation, optionsHash, external, token, discovery); }
        finally { discovery.GetAwaiter().GetResult(); }
    }

    private static SyncPlan Scan(CliIndexOptions options, IReadOnlyList<IndexFile> files, long generation,
        string? optionsHash, IReadOnlyDictionary<string, long> external, CancellationToken token, Task<CliIndexer.Inventory> discovery, string? trackedKey = null)
    {
        var root = options.Root;
        var rebuild = OptionsHash(options, root, options.Target) != optionsHash;
        var previous = rebuild ? [] : files.Where(f => !f.Deleted && f.Kind is not (IndexFileKinds.GeneratedSource or IndexFileKinds.PackageSource)).ToArray();
        CliIndexer.Inventory inventory;
        var stats = new FileInfo[previous.Length];
        var changed = new List<string>();
        const int batch = 128;
        var settings = new ParallelOptions { CancellationToken = token };
        var checkExternal = rebuild ? null : Task.Run(() => ExternalUnchanged(external), token);
        try
        {
            inventory = discovery.GetAwaiter().GetResult().Confirm(root, trackedKey, token);
            if (!rebuild) Parallel.For(0, (previous.Length + batch - 1) / batch, settings, CheckBatch);
        }
        catch (AggregateException error)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(error.Flatten().InnerExceptions[0]);
            throw;
        }
        finally
        {
            if (checkExternal != null) rebuild = !checkExternal.GetAwaiter().GetResult();
        }
        var prior = new Dictionary<string, (IndexFile File, FileInfo Info)>(previous.Length, StringComparer.Ordinal);
        for (var i = 0; i < previous.Length; i++) prior.Add(previous[i].RelativePath, (previous[i], stats[i]));
        var pathsFound = inventory.Paths;
        var git = inventory.Git;
        var missingPackages = files.Any(file => file.Kind == IndexFileKinds.PackageSource)
            && !external.Keys.Any(path => path.EndsWith(".nupkg", StringComparison.OrdinalIgnoreCase));
        if (!rebuild && git)
        {
            var documents = 0;
            var unchanged = true;
            foreach (var name in pathsFound)
            {
                token.ThrowIfCancellationRequested();
                if (!prior.TryGetValue(name, out var known) || !known.Info.Exists || CliIndexer.IsIndexOutput(known.Info.FullName, options.IndexPath))
                {
                    unchanged = false;
                    break;
                }
                if (known.File.Kind == "markdown") documents++;
            }
            if (unchanged && documents == previous.Count(f => f.Kind == "markdown"))
            {
                if (changed.Count == 0) return new(generation, [], [], false);
                if (!missingPackages && changed is [var doc] && CliIndexer.IsMarkdown(doc))
                    return new(generation, Array.ConvertAll(pathsFound, p => prior[p].Info.FullName), [doc], false, inventory.TrackedKey)
                        { DirectoryTimes = inventory.DirectoryTimes };
            }
        }
        var inputs = git ? CliIndexer.ResolveGit(root, options.IndexPath, pathsFound, token, prior).ToArray() : pathsFound;
        if (rebuild)
            return new(generation, inputs, [], true, inventory.TrackedKey);
        var discovered = inputs.Select(path => Path.GetRelativePath(root, path).Replace('\\', '/')).ToHashSet(StringComparer.Ordinal);
        var paths = changed.Concat(discovered.Except(prior.Keys))
            .Concat(previous.Where(f => f.Kind == "markdown" && !discovered.Contains(f.RelativePath)).Select(f => f.RelativePath))
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        rebuild = missingPackages || paths.Any(path => !CliIndexer.IsMarkdown(path)
            && (!prior.TryGetValue(path, out var saved) || saved.File.Kind is not ("source" or "razor")
                || !saved.Info.Exists));
        return new(generation, inputs, paths, rebuild, inventory.TrackedKey) { DirectoryTimes = inventory.DirectoryTimes };

        void CheckBatch(int part)
        {
            var directories = new HashSet<string>(StringComparer.Ordinal);
            for (var i = part * batch; i < Math.Min(previous.Length, (part + 1) * batch); i++)
            {
                token.ThrowIfCancellationRequested();
                var file = previous[i];
                var info = stats[i] = inventory.Entries?.GetValueOrDefault(file.RelativePath) ??
                    CliPaths.Input(root, file.RelativePath, directories);
                if (!Matches(file, info, options.RecheckContentHashes))
                    lock (changed) changed.Add(file.RelativePath);
            }
        }
    }

    internal static bool HasSameStamp(IndexFile file, FileInfo info) =>
        info.Exists && file.ByteLength == info.Length && file.MtimeNs == (info.LastWriteTimeUtc.Ticks - DateTime.UnixEpoch.Ticks) * 100;

    private static bool Matches(IndexFile file, FileInfo info, bool recheckContent = false)
    {
        if (!recheckContent && HasSameStamp(file, info)) return true;
        if (!info.Exists || file.ByteLength != info.Length) return false;
        CliPaths.RejectLinks(info.FullName);
        using var stream = info.OpenRead();
        return Convert.ToHexString(SHA256.HashData(stream)).Equals(file.ContentHash, StringComparison.OrdinalIgnoreCase);
    }

    internal static async Task<bool> SyncMarkdownAsync(string root, string indexPath, CancellationToken token)
    {
        var state = CliWorkspaceState.Open(root, create: false);
        token.ThrowIfCancellationRequested();
        var previous = SyncInputs.Load(indexPath, state.WorkspaceUuid);
        var files = previous.Files;
        var inventory = await CliIndexer.DiscoverInputs(root, indexPath, token);
        var paths = inventory.MarkdownPaths(root, indexPath, previous.TrackedKey, token);
        var documents = files.Where(f => f.Kind == "markdown" && !f.Deleted).ToDictionary(f => f.RelativePath);
        var changed = new List<string>();
        foreach (var path in paths)
        {
            var relative = Path.GetRelativePath(root, path).Replace('\\', '/');
            if (!documents.Remove(relative, out var file) || !Matches(file, new FileInfo(path)))
                changed.Add(relative);
        }
        changed.AddRange(documents.Keys);
        if (changed.Count == 0)
            return false;
        var target = files.FirstOrDefault(f => f.Kind == "project");
        if (target is null)
            return false;
        var options = new CliIndexOptions(root, CliPaths.InRoot(root, target.RelativePath), indexPath,
            state.WorkspaceUuid, AllowSemanticReuse: true)
        {
            Plan = new(previous.Generation, paths, changed.ToArray(), false, inventory.TrackedKey)
            {
                Previous = previous, DocumentsOnly = true,
                DirectoryTimes = inventory.TrackedKey == previous.TrackedKey ? inventory.DirectoryTimes : null
            }
        };
        using var writer = IndexWriter.OpenForMarkdown(root, indexPath, state.WorkspaceUuid, true);
        if (CliIndexer.TryBuildAppend(options, writer, token) is { } fast)
        {
            fast.Publish(writer, token);
            return true;
        }
        using var latest = IndexReader.Open(indexPath, state.WorkspaceUuid, token);
        if (latest.Generation != previous.Generation)
            return false;
        var built = await CliIndexer.BuildForPublicationAsync(options, null, token, null, markdownReader: latest);
        built.Publish(writer, token);
        return true;
    }
}
