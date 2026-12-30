namespace SharpDeps.Cli;

using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;

[JsonSerializable(typeof(CoordinatorRequest))]
[JsonSerializable(typeof(CoordinatorReply))]
internal partial class CoordinatorJson;

internal sealed partial record CoordinatorUpdate
{

    // Client timeout/request ID/quiet do not affect the requested extraction. The owner imposes its own deadline.
    internal string Key => System.Text.Json.JsonSerializer.Serialize(new { Target = KeyPath(Options.Target), Options.Configuration,
        Options.Platform, Projects = Options.ProjectPaths?.Select(KeyPath).Order(StringComparer.Ordinal).ToArray(), Options.TargetFramework, Full, Options.RequireComplete, Options.MetricsDirectory });

    private static string KeyPath(string path) => OperatingSystem.IsWindows() ? path.ToUpperInvariant() : path;

    internal string[] Arguments()
    {
        var args = new List<string> { "sync", "--root", Options.Root, "--index", Options.IndexPath,
            "--trusted", "--target", Options.Target, "--configuration", Options.Configuration };
        if (Full) args.Add("--full");
        if (Options.RequireComplete) args.Add("--require-complete");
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
    internal CliSemanticSession SemanticSession => semanticSession;

    internal async Task PrepareDocumentsAsync(CliIndexOptions options, CancellationToken token)
    {
        try
        {
            using var reader = IndexReader.Open(options.IndexPath, options.WorkspaceUuid, token);
            if (reader.RequiresMarkdownUpgrade || reader.Files(token).FirstOrDefault(f =>
                f is { Kind: "markdown", Deleted: false, ByteLength: > 0 and <= 65536 }) is not { } file) return;
            var path = CliPaths.InRoot(options.Root, file.RelativePath);
            var plan = new SyncPlan(reader.Generation, [path], [file.RelativePath], false);
            using var candidate = preparedCache.BeginUpdate();
            var build = await CliIndexer.BuildDocumentsAsync(options with { Plan = plan, AllowSemanticReuse = true }, reader, token, candidate);
            if (build.Snapshot.Files.Any(f => f.RelativePath == file.RelativePath && f.ContentHash == file.ContentHash))
                candidate.Adopt();
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            PhaseMetrics.Decision("markdown.preparation", "deferred");
        }
    }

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
                    && await CliIndexer.TryReuseSourceAsync(options, reader, sourcePlan, token) is { } reused)
                {
                    semanticSession.Clear();
                    return reused;
                }
                if (!full && options.AllowSemanticReuse && options.Plan is { Rebuild: false, Changed.Length: 1 } bodyPlan
                    && bodyPlan.Generation == reader.Generation &&
                    await CliIndexer.TryRefreshBody(options, reader, bodyPlan, semanticSession, token) is { } body)
                    return body;
                previous = !full && options.AllowSemanticReuse && options.Plan is { Rebuild: false, Changed.Length: > 0 } codePlan
                    && codePlan.Generation == reader.Generation ? reader.ForCodeUpdate(token) : reader.ForUpdate(false, token);
            }
            catch (IndexStoreException error) when (error.Code == "INDEX_NO_SNAPSHOT") { }
        }
        if (full)
            options = options with { AllowSemanticReuse = false, Plan = null };
        else if (previous is not null && options.Plan?.Generation != previous.Graph.Generation)
            options = options with { AllowSemanticReuse = true, Plan = IncrementalSyncPlanner.Scan(options,
                previous.Files, previous.Graph.Generation, previous.OptionsHash, previous.ExternalInputs, token) };
        try
        {
            return await AnalyzeAsync(options,previous,full,directory,token);
        }
        catch (Exception error) when (options.AllowSyntaxFallback &&
            (error is CliFailure { Code:"CLI_SDK_UNAVAILABLE" } or CliIndexException { Code:"CLI_TARGET_SDK_UNAVAILABLE" or "CLI_RESTORE_REQUIRED" }))
        {
            semanticSession.Clear();
            return await CliIndexer.BuildSyntaxOnlyAsync(options,previous,token);
        }
    }

    private async Task<CliIndexBuild> AnalyzeAsync(CliIndexOptions options, IndexSnapshot? previous, bool full,
        string directory, CancellationToken token)
    {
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
                : await CliIndexer.BuildDocumentsAsync(options, markdownReader, token, candidate);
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
        var hasGlobal = false;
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
            if (!hasGlobal)
            {
                hasGlobal = true;
                CheckSdkPin(directory, bytes);
            }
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

    private static void CheckSdkPin(string directory, byte[] settings)
    {
        try
        {
            using var doc = JsonDocument.Parse(settings, new() { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
            if (!doc.RootElement.TryGetProperty("sdk", out var sdk) || !sdk.TryGetProperty("version", out var version) ||
                SdkRoslyn.InstalledSdks().Any(path => Path.GetFileName(path) == version.GetString())) return;
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException) { }
        var host = Path.GetFullPath(Path.Combine("../../..", OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet"),
            RuntimeEnvironment.GetRuntimeDirectory());
        using var discard = File.OpenNullHandle();
        var status = Process.Run(new ProcessStartInfo(host, ["--version"])
        {
            WorkingDirectory = directory, InheritedHandles = [], CreateNoWindow = true,
            StandardInputHandle = discard, StandardOutputHandle = discard, StandardErrorHandle = discard
        }, TimeSpan.FromSeconds(15));
        if (status.Canceled) throw new CliFailure("TIMEOUT", 4);
        if (status.ExitCode != 0) throw new CliFailure("CLI_SDK_UNAVAILABLE", 4);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal void VerifyRegistered(string directory)
    {
        if (!SemanticEnvironment.TryRegister(directory, out _)) throw new CliFailure("CLI_SDK_UNAVAILABLE", 4);
        if (!CliPaths.SamePath(SemanticEnvironment.RegisteredSdkPath, SdkPath) || SemanticEnvironment.RegisteredSdkVersion != Version)
            throw new CliFailure("COORDINATOR_SDK_RESTART_REQUIRED", 6);
    }
}
