namespace SharpDeps.Cli;

using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using SharpDeps.Analysis.Contracts;
using SharpDeps.Analysis.Markdown;
using SharpDeps.Analysis.Roslyn;
using SharpDeps.Index;

internal sealed record CoordinatorUpdate(CliIndexOptions Options, bool Full)
{
    internal CoordinatorResult? Noop { get; init; }

    internal CoordinatorUpdate RecheckInputs()
        => this with { Options = Options with { Plan = null, RecheckContentHashes = true }, Noop = null };

    private static string Discover(string root)
    {
        foreach (var pattern in new[] { "*.slnx", "*.sln", "*.csproj" })
        {
            var files = Directory.EnumerateFiles(root, pattern).Take(2).ToArray();
            if (files.Length == 1) return files[0];
            if (files.Length > 1) throw new CliFailure("TARGET_AMBIGUOUS", 2);
        }
        var candidates = Directory.EnumerateDirectories(root)
            .Where(path => !Path.GetFileName(path).StartsWith('.') && Path.GetFileName(path) is not ("node_modules" or "bin" or "obj"))
            .Where(path => (File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0)
            .SelectMany(path => Directory.EnumerateFiles(path, "*.slnx").Concat(Directory.EnumerateFiles(path, "*.sln")))
            .Take(2).ToArray();
        if (candidates.Length != 1)
            throw new CliFailure(candidates.Length == 0 ? "TARGET_INVALID" : "TARGET_AMBIGUOUS", 2);
        return candidates[0];
    }

    internal static CoordinatorUpdate Parse(CliArguments arguments, string root, string indexPath, Guid uuid)
    {
        if (arguments.Command is not ("sync" or "watch")
            || !arguments.Has("trusted"))
            throw new CliFailure("WORKSPACE_UNTRUSTED", 5);
        var target = CliPaths.InRoot(root, arguments.Get("target") ?? Discover(root));
        if (!File.Exists(target) || Path.GetExtension(target).ToLowerInvariant() is not (".sln" or ".slnx" or ".slnf" or ".csproj"))
            throw new CliFailure("TARGET_INVALID", 2);
        var projects = arguments.Many("project")?.Select(path => CliPaths.InRoot(root, path))
            .Order(StringComparer.Ordinal).ToArray();
        if (projects is not null && (projects.Length > 64 || projects.Distinct(StringComparer.OrdinalIgnoreCase).Count() != projects.Length
            || projects.Any(path => !File.Exists(path) || !path.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))))
            throw new CliFailure("PROJECT_SELECTION_INVALID", 2);
        var timeout = arguments.Number("timeout-seconds", CliIndexOptions.DefaultTimeoutSeconds, 0,
            CliIndexOptions.MaximumTimeoutSeconds);
        if (timeout == 0 && arguments.Command == "watch") throw new CliFailure("ARGUMENT_UNSUPPORTED", 2);
        return new(new(root, target, indexPath, uuid, arguments.Get("configuration") ?? "Debug", arguments.Get("platform"),
            projects, arguments.Get("tfm"), timeout,
            AllowSemanticReuse: !arguments.Has("full")) { MetricsDirectory = arguments.Get("metrics-directory") }, arguments.Has("full"));
    }

    // Client timeout/request ID/quiet do not affect the requested extraction. The owner imposes its own deadline.
    internal string Key => System.Text.Json.JsonSerializer.Serialize(new { Target = KeyPath(Options.Target), Options.Configuration,
        Options.Platform, Projects = Options.ProjectPaths?.Select(KeyPath).Order(StringComparer.Ordinal).ToArray(), Options.TargetFramework, Full, Options.MetricsDirectory });

    private static string KeyPath(string path) => OperatingSystem.IsWindows() ? path.ToUpperInvariant() : path;

    internal string[] Arguments()
    {
        var args = new List<string> { "sync", "--root", Options.Root, "--index", Options.IndexPath,
            "--trusted", "--target", Options.Target, "--configuration", Options.Configuration };
        if (Full) args.Add("--full");
        if (Options.Platform is { } platform) args.AddRange(["--platform", platform]);
        foreach (var project in Options.ProjectPaths ?? []) args.AddRange(["--project", project]);
        if (Options.TargetFramework is { } framework) args.AddRange(["--tfm", framework]);
        if (Options.MetricsDirectory is { } metrics)
            args.AddRange(["--metrics-directory", metrics]);
        return args.ToArray();
    }
}

internal sealed class CoordinatorExecutor(IndexWriter writer) : IDisposable
{
    private CliSdkSelection? selection;
    private readonly MarkdownPreparedCache preparedCache = new();
    private readonly CliSemanticSession semanticSession = new();
    public void Dispose()
    {
        try
        {
            semanticSession.Dispose();
        }
        finally
        {
            preparedCache.Clear();
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal Task<CliIndexBuild> BuildAsync(CoordinatorUpdate update, CancellationToken token)
        => BuildCoreAsync(update.Options with { TimeoutSeconds = CliIndexOptions.MaximumTimeoutSeconds }, update.Full, token);

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal Task<CliIndexBuild> BuildExclusiveAsync(CoordinatorUpdate update, CancellationToken token)
    {
        if (update.Options.TimeoutSeconds != 0) throw new CliFailure("ARGUMENT_INVALID", 2);
        return BuildCoreAsync(update.Options, update.Full, token);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private async Task<CliIndexBuild> BuildCoreAsync(CliIndexOptions options, bool full, CancellationToken token)
    {
        if (options.Plan is { Confirmation: { } checking } candidate)
        {
            if (candidate.Previous?.PendingDocument is { } reading) await Task.WhenAll(checking, reading);
            options = options with
            {
                Plan = (await checking) with { Previous = candidate.Previous, PreparedDocument = candidate.PreparedDocument }
            };
        }
        token.ThrowIfCancellationRequested();
        var directory = Path.GetDirectoryName(options.Target)!;
        if (SolutionFilterTarget.IsFilter(options.Target))
        {
            try
            {
                var filter = SolutionFilterTarget.Read(CliPaths.InRoot(options.Root, options.Target));
                directory = Path.GetDirectoryName(CliPaths.InRoot(options.Root, filter.ParentPath))!;
            }
            catch (InvalidDataException)
            {
                throw new CliFailure("CLI_FILTER_INVALID", 2);
            }
            options = options with { FilterSdkDirectory = directory };
        }

        if (!full && options.AllowSemanticReuse && CliIndexer.TryBuildAppend(options, writer, token) is { } fast)
            return fast with
            {
                AdoptCommittedState = () => semanticSession.Adopt(fast.Snapshot.Graph.Generation, fast.SyncMode),
                DiscardPreparedState = () => { }
            };
        IndexSnapshot? previous = null;
        if (writer.CanReadSnapshot)
        {
            try
            {
                using var reader = IndexReader.Open(writer.IndexPath, writer.WorkspaceUuid, token);
                if (!full && options.AllowSemanticReuse && options.Plan is { MarkdownOnly: true } plan
                    && plan.Generation == reader.Generation)
                    return await BuildCandidateAsync(options, null, null, directory, token, reader);
                if (!full && options.AllowSemanticReuse && options.Plan is { Rebuild: false, Changed.Length: > 0 } sourcePlan
                    && sourcePlan.Generation == reader.Generation
                    && (await CliIndexer.TryReuseSourceAsync(options, reader, sourcePlan, token)
                        ?? await CliIndexer.TryApplyCallAsync(options, reader, sourcePlan, token)) is { } reused)
                {
                    semanticSession.Clear();
                    return reused;
                }
                previous = !full && options.AllowSemanticReuse && options.Plan is { Rebuild: false, Changed.Length: > 0 } codePlan
                    && codePlan.Generation == reader.Generation ? reader.ForCodeUpdate(token) : reader.ForUpdate(false, token);
                if (!full && options.AllowSemanticReuse && options.Plan is { Rebuild: false } edit &&
                    edit.Generation == reader.Generation && await CliIndexer.TryInsertMemberAsync(options, edit, previous, token) is { } added)
                {
                    semanticSession.Clear();
                    return added;
                }
            }
            catch (IndexStoreException error) when (error.Code == "INDEX_NO_SNAPSHOT") { }
        }
        if (full)
            options = options with { AllowSemanticReuse = false, Plan = null };
        else if (previous is not null && options.Plan?.Generation != previous.Graph.Generation)
            options = options with { AllowSemanticReuse = true, Plan = IncrementalSyncPlanner.Scan(options,
                previous.Files, previous.Graph.Generation, previous.OptionsHash, previous.ExternalInputs, token) };
        CliSdkSelection? current = null;
        if (full || previous is null || options.Plan?.Rebuild == true)
        {
            CliSdkSelection selected;
            try { selected = CliSdkSelection.Capture(directory); }
            catch (CliFailure failure) when (selection is not null && failure.Code == "CLI_SDK_UNAVAILABLE")
            { throw new CliFailure("COORDINATOR_SDK_RESTART_REQUIRED", 6); }
            if (selection is not null && !selection.SameSdk(selected))
                throw new CliFailure("COORDINATOR_SDK_RESTART_REQUIRED", 6);
            selected.VerifyRegistered(directory);
            current = CliSdkSelection.Capture(directory);
            if (!selected.SameSdk(current)) throw new CliFailure("COORDINATOR_SDK_RESTART_REQUIRED", 6);
            selection ??= current;
        }

        return await BuildCandidateAsync(options, previous, current, directory, token);
    }

    private async Task<CliIndexBuild> BuildCandidateAsync(CliIndexOptions options, IndexSnapshot? previous,
        CliSdkSelection? current, string directory, CancellationToken token, IndexReader? markdownReader = null)
    {
        var candidate = preparedCache.BeginUpdate();
        try
        {
            var build = markdownReader is null
                ? await CliIndexer.BuildForPublicationAsync(options, previous, token, null, null, candidate, semanticSession)
                : await CliIndexer.BuildForPublicationAsync(options, null, token, null, preparedCache: candidate, markdownReader: markdownReader);
            var adopted = false;
            return build with
            {
                VerifySelection = current is null ? build.VerifySelection : PublicationGuard(current, directory, build.VerifySelection),
                AdoptCommittedState = () =>
                {
                    semanticSession.Adopt(build.Snapshot.Graph.Generation, build.SyncMode);
                    candidate.Adopt();
                    adopted = true;
                },
                DiscardPreparedState = () =>
                {
                    if (!adopted) semanticSession.Clear();
                    candidate.Dispose();
                }
            };
        }
        catch
        {
            semanticSession.Clear();
            candidate.Dispose();
            throw;
        }
    }

    internal static Action PublicationGuard(CliSdkSelection current, string directory, Action verifyBuildSelection)
        => () =>
        {
            CliSdkSelection selected;
            try { selected = CliSdkSelection.Capture(directory); }
            catch (CliFailure failure) when (failure.Code == "CLI_SDK_UNAVAILABLE")
            { throw new CliFailure("COORDINATOR_SDK_RESTART_REQUIRED", 6); }
            if (current != selected)
                throw new CliFailure("COORDINATOR_SDK_RESTART_REQUIRED", 6);
            current.VerifyRegistered(directory);
            verifyBuildSelection();
        };
}

// MSBuildLocator is process-global. Never label a changed global.json with the old registered SDK.
internal sealed record CliSdkSelection(string SdkPath, string Version, string Inputs)
{
    internal bool SameSdk(CliSdkSelection other) => CliPaths.SamePath(SdkPath, other.SdkPath) && Version == other.Version;

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static CliSdkSelection Capture(string directory)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        for (string? ancestor = directory; ancestor is not null; ancestor = Path.GetDirectoryName(ancestor))
        {
            var path = Path.Combine(ancestor, "global.json");
            CliPaths.RejectLinks(path);
            // Include absence: a newly nearer global.json changes the selection proof.
            var identity = OperatingSystem.IsWindows() ? path.ToUpperInvariant() : path;
            hash.AppendData(Encoding.UTF8.GetBytes(identity + "\0"));
            if (!File.Exists(path)) { hash.AppendData([0]); continue; }
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.Length > 1024 * 1024) throw new CliFailure("COORDINATOR_SDK_RESTART_REQUIRED", 6);
            var bytes = new byte[checked((int)stream.Length)];
            stream.ReadExactly(bytes);
            hash.AppendData([1]);
            hash.AppendData(bytes);
        }
        foreach (var key in new[] { "PATH", "DOTNET_ROOT", "DOTNET_ROOT_X64", "DOTNET_MSBUILD_SDK_RESOLVER_CLI_DIR",
            "MSBuildSDKsPath", "MSBUILD_EXE_PATH", "MSBuildEnableWorkloadResolver" })
            hash.AppendData(Encoding.UTF8.GetBytes(key + "\0" + Environment.GetEnvironmentVariable(key) + "\0"));
        try
        {
            var sdk = Microsoft.Build.Locator.MSBuildLocator.QueryVisualStudioInstances(
                new Microsoft.Build.Locator.VisualStudioInstanceQueryOptions { WorkingDirectory = directory,
                    DiscoveryTypes = Microsoft.Build.Locator.DiscoveryType.DotNetSdk,
                    // A global.json SDK may live in a different installation from the registered one.
                    // Discover it for the guard; actual registration must still match before publication.
                    AllowAllDotnetLocations = true }).FirstOrDefault();
            if (sdk is null) throw new CliFailure("CLI_SDK_UNAVAILABLE", 4);
            return new(sdk.MSBuildPath, sdk.Version.ToString(), Convert.ToHexString(hash.GetHashAndReset()));
        }
        catch (InvalidOperationException) { throw new CliFailure("CLI_SDK_UNAVAILABLE", 4); }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal void VerifyRegistered(string directory)
    {
        if (!SemanticEnvironment.TryRegister(directory, out _)) throw new CliFailure("CLI_SDK_UNAVAILABLE", 4);
        if (!CliPaths.SamePath(SemanticEnvironment.RegisteredSdkPath, SdkPath) || SemanticEnvironment.RegisteredSdkVersion != Version)
            throw new CliFailure("COORDINATOR_SDK_RESTART_REQUIRED", 6);
    }
}
