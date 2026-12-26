namespace SharpDeps.Cli;

internal sealed record SyncPlan(long Generation, string[] Inputs, string[] Changed, bool Rebuild, string? TrackedKey = null)
{
    internal Action? VerifyChanges { get; init; }
    internal IReadOnlyDictionary<string, long>? DirectoryTimes { get; init; }
    internal CliIndexer.GitInputsStamp? Stamp { get; init; }
    internal bool DocumentsOnly { get; init; }
    internal bool MarkdownOnly => !Rebuild && Changed.Length != 0 && Changed.All(CliIndexer.IsMarkdown);
}

internal static class IncrementalSyncPlanner
{
    internal static string OptionsHash(CliIndexOptions options, string root, string target)
    {
        var projects = (options.ProjectPaths ?? []).Select(path => CliPaths.InRoot(root, path)).Order(StringComparer.Ordinal);
        string[] values = ["sharpdeps.sync/2", MarkdownRuntimePin.ParserVersion, MarkdownRuntimePin.ContractVersion,
            MarkdownRuntimePin.ProfileId, MarkdownRuntimePin.Options.Hash, root, target, options.WorkspaceUuid.ToString("N"), Environment.GetEnvironmentVariable("NUGET_PACKAGES") ?? "",
            options.Configuration, options.Platform ?? "", options.TargetFramework ?? "", .. projects];
        return Convert.ToHexStringLower(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(string.Join('\0', values))));
    }

    internal static long Timestamp(string path)
        => (File.GetLastWriteTimeUtc(path).Ticks - DateTime.UnixEpoch.Ticks) * 100;

    internal static bool ExternalUnchanged(IReadOnlyDictionary<string, long> files, string? markdownRoot = null)
    {
        var prefix = markdownRoot == null || Path.EndsInDirectorySeparator(markdownRoot)
            ? markdownRoot : markdownRoot + Path.DirectorySeparatorChar;
        if (prefix != null)
            return files.All(Current);
        var entries = files.ToArray();
        return Parallel.For(0, entries.Length, (i, loop) =>
        {
            if (!Current(entries[i])) loop.Stop();
        }).IsCompleted;

        bool Current(KeyValuePair<string,long> entry)
        {
            var path = entry.Key;
            if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\", StringComparison.Ordinal)
                || path.StartsWith("//", StringComparison.Ordinal)) return false;
            return prefix != null && path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
                && !path.StartsWith(prefix, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)
                || Timestamp(path) == entry.Value;
        }
    }

    internal static bool Current(IndexWriter writer, CoordinatorResult previous, CancellationToken token)
    {
        using var reader = IndexReader.Open(writer.IndexPath, writer.WorkspaceUuid, token);
        return reader.Generation == previous.Generation && reader.ReadSummary().Snapshot == previous.SnapshotId;
    }

    internal static CoordinatorUpdate Plan(CoordinatorUpdate update, CancellationToken token,
        Task<CliIndexer.Inventory>? discovery = null)
    {
        var options = update.Options;
        SyncInputs reader;
        try { reader = SyncInputs.Load(options.IndexPath, options.WorkspaceUuid, token); }
        catch (IndexStoreException error) when (error.Code == "INDEX_NO_SNAPSHOT") { return update; }
        return Plan(update, reader, token, discovery);
    }

    internal static CoordinatorUpdate Plan(CoordinatorUpdate update, SyncInputs reader, CancellationToken token,
        Task<CliIndexer.Inventory>? discovery = null)
    {
        var options = update.Options;
        var plan = Scan(options, reader.Files, reader.Generation, reader.OptionsHash, reader.ExternalInputs, token,
            reader.TrackedKey, discovery);
        return update with
        {
            Options = options with { Plan = plan },
            Noop = !plan.Rebuild && plan.Changed.Length == 0
                ? new(reader.WorkspaceId, reader.SnapshotId, reader.Generation, reader.Coverage.ToString(),
                    "noop", IndexFileKinds.TrackedCount(reader.Files), reader.NodeCount, reader.EdgeCount) : null
        };
    }

    internal static SyncPlan Scan(CliIndexOptions options, IReadOnlyList<IndexFile> files, long generation,
        string? optionsHash, IReadOnlyDictionary<string, long> external, CancellationToken token, string? trackedKey = null,
        Task<CliIndexer.Inventory>? discovery = null)
    {
        var root = options.Root;
        var rebuild = OptionsHash(options, root, options.Target) != optionsHash;
        var previous = rebuild ? [] : files.Where(f => !f.Deleted && f.Kind is not (IndexFileKinds.GeneratedSource or IndexFileKinds.PackageSource)).ToArray();
        CliIndexer.Inventory inventory;
        var stats = new CliIndexer.ScannedEntry[previous.Length];
        var changed = new List<string>();
        const int batch = 128;
        var settings = new ParallelOptions { CancellationToken = token };
        try
        {
            inventory = (discovery ?? CliIndexer.DiscoverInputs(root, options.IndexPath, token))
                .GetAwaiter().GetResult().Confirm(root, trackedKey, token);
            if (!rebuild && inventory.Entries != null)
            {
                for (var part = 0; part * batch < previous.Length; part++) CheckBatch(part);
            }
            else if (!rebuild) Parallel.For(0, (previous.Length + batch - 1) / batch, settings, CheckBatch);
        }
        catch (AggregateException error)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(error.Flatten().InnerExceptions[0]);
            throw;
        }
        if (!rebuild && changed.Count == 0)
            changed.AddRange(IndexPaths.DirtyInputs(root, previous, token));
        var prior = new Dictionary<string, (IndexFile File, CliIndexer.ScannedEntry Info)>(previous.Length, StringComparer.Ordinal);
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
                if (changed.Count == 0)
                {
                    if (ExternalUnchanged(external)) return new(generation, [], [], false);
                    rebuild = true;
                }
                if (!missingPackages && changed is [var doc] && CliIndexer.IsMarkdown(doc))
                    return Complete(Array.ConvertAll(pathsFound, p => prior[p].Info.FullName), [doc]);
            }
        }
        var inputs = git ? CliIndexer.ResolveGit(root, options.IndexPath, pathsFound, token, prior).ToArray() : pathsFound;
        if (rebuild)
            return new(generation, inputs, [], true, inventory.TrackedKey);
        var discovered = !git && inventory.Entries != null ? inventory.Entries.Keys.ToHashSet(StringComparer.Ordinal)
            : inputs.Select(path => Path.GetRelativePath(root, path).Replace('\\', '/')).ToHashSet(StringComparer.Ordinal);
        var paths = changed.Concat(discovered.Except(prior.Keys))
            .Concat(previous.Where(f => f.Kind == "markdown" && !discovered.Contains(f.RelativePath)).Select(f => f.RelativePath))
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        rebuild = missingPackages || paths.Any(path => !CliIndexer.IsMarkdown(path) && !CliIndexer.IsJavaScript(path)
            && (!prior.TryGetValue(path, out var saved) || saved.File.Kind is not ("source" or "razor")
                || !saved.Info.Exists));
        return Complete(inputs, paths);

        SyncPlan Complete(string[] selected, string[] modified)
        {
            var plan = new SyncPlan(generation, selected, modified, rebuild, inventory.TrackedKey)
                { DirectoryTimes = inventory.DirectoryTimes, Stamp = inventory.Stamp };
            return !plan.Rebuild && !ExternalUnchanged(external, plan.MarkdownOnly ? root : null)
                ? plan with { Rebuild = true, Changed = [] } : plan;
        }

        void CheckBatch(int part)
        {
            var directories = new HashSet<string>(StringComparer.Ordinal);
            for (var i = part * batch; i < Math.Min(previous.Length, (part + 1) * batch); i++)
            {
                token.ThrowIfCancellationRequested();
                var file = previous[i];
                var info = stats[i] = inventory.Entries != null && inventory.Entries.TryGetValue(file.RelativePath, out var entry)
                    ? entry : CliIndexer.ScannedEntry.From(CliPaths.Input(root, file.RelativePath, directories));
                if (!options.RecheckContentHashes && !HasSameStamp(file, info) && !Matches(file, info))
                    lock (changed) changed.Add(file.RelativePath);
            }
        }
    }

    internal static bool HasSameStamp(IndexFile file, CliIndexer.ScannedEntry info) =>
        info.Exists && file.ByteLength == info.Length && file.MtimeNs == info.MtimeNs;

    private static bool Matches(IndexFile file, CliIndexer.ScannedEntry info)
    {
        if (!info.Exists || file.ByteLength != info.Length) return false;
        CliPaths.RejectLinks(info.FullName);
        using var stream = WorkspaceFile.OpenRead(info.FullName);
        return Convert.ToHexString(SHA256.HashData(stream)).Equals(file.ContentHash, StringComparison.OrdinalIgnoreCase);
    }

    internal static async Task SyncMarkdownAsync(string root, string indexPath, CancellationToken token)
    {
        var state = CliWorkspaceState.Open(root, create: false);
        token.ThrowIfCancellationRequested();
        var previous = SyncInputs.Load(indexPath, state.WorkspaceUuid, token);
        var files = previous.Files;
        var inventory = await CliIndexer.DiscoverInputs(root, indexPath, token);
        var paths = inventory.MarkdownPaths(root, indexPath, previous.TrackedKey, token);
        var documents = files.Where(f => f.Kind == "markdown" && !f.Deleted).ToDictionary(f => f.RelativePath);
        var changed = new List<string>();
        foreach (var path in paths)
        {
            var relative = Path.GetRelativePath(root, path).Replace('\\', '/');
            if (!documents.Remove(relative, out var file) || !Matches(file, CliIndexer.ScannedEntry.From(new FileInfo(path))))
                changed.Add(relative);
        }
        changed.AddRange(documents.Keys);
        if (changed.Count == 0)
            return;
        var target = files.FirstOrDefault(f => f.Kind == "project");
        if (target is null)
            return;
        var options = new CliIndexOptions(root, CliPaths.InRoot(root, target.RelativePath), indexPath,
            state.WorkspaceUuid, AllowSemanticReuse: true)
        {
            Plan = new(previous.Generation, paths, changed.ToArray(), false, inventory.TrackedKey)
            {
                DocumentsOnly = true,
                Stamp = inventory.Stamp,
                DirectoryTimes = inventory.TrackedKey == previous.TrackedKey ? inventory.DirectoryTimes : null
            }
        };
        IndexWriter lease;
        try { lease = IndexWriter.Open(root, indexPath, state.WorkspaceUuid, true); }
        catch (IndexStoreException error) when (error.Code == "INDEX_BUSY")
        {
            if (CoordinatorProtocol.Discover(root, indexPath, state.WorkspaceUuid) is not { } owner) throw;
            var reply = await CoordinatorProtocol.TrySendAsync(owner, new(CoordinatorProtocol.Version, owner.Instance,
                state.WorkspaceUuid, "docs", "refresh", root, indexPath, true, []), token);
            if (reply == null) throw;
            if (reply.ErrorCode is { } code) throw new CliFailure(code, CliApplication.ExitFor(code));
            return;
        }
        using var writer = lease;
        using var latest = IndexReader.Open(indexPath, state.WorkspaceUuid, token);
        if (latest.Generation != previous.Generation)
            return;
        var built = await CliIndexer.BuildDocumentsAsync(options, latest, token);
        built.Publish(writer, token);
    }
}
