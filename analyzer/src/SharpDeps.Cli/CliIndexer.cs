namespace SharpDeps.Cli;

using SharpDeps.Analysis.Core.Diagnostics;

using System.Security.Cryptography;
using System.Text;
using Microsoft.CodeAnalysis;
using Syntamark;
using SharpDeps.Analysis.Contracts;
using SharpDeps.Analysis.Contracts.Harness;
using SharpDeps.Analysis.Core.Identity;
using SharpDeps.Analysis.Core.Text;
using SharpDeps.Analysis.Core.Paths;
using SharpDeps.Analysis.Markdown;
using SharpDeps.Analysis.Roslyn;
using SharpDeps.Analysis.Roslyn.Evidence;
using SharpDeps.Analysis.Roslyn.Symbols;
using SharpDeps.Index;
using SharpDeps.Query;

public sealed record CliIndexOptions(string Root, string Target, string IndexPath, Guid WorkspaceUuid,
    string Configuration = "Debug", string? Platform = null, IReadOnlyList<string>? ProjectPaths = null,
    string? TargetFramework = null, int TimeoutSeconds = CliIndexOptions.DefaultTimeoutSeconds, bool AllowSemanticReuse = false)
{
    internal string? MetricsDirectory { get; init; }
    internal string? FilterSdkDirectory { get; init; }
    internal const int DefaultTimeoutSeconds = 1800;
    internal const int MaximumTimeoutSeconds = 3600;
}
public sealed record CliIndexBuild(IndexSnapshot Snapshot, Action VerifySelection)
{
    internal Func<CancellationToken, QueryInputInventory>? VerifyQueryInputs { get; init; }
    internal Action? AdoptCommittedState { get; init; }
    internal Action? DiscardPreparedState { get; init; }
    internal int MarkdownPrepareCalls { get; init; }
    internal int MarkdownPreparedCacheHits { get; init; }
}

public sealed class CliIndexException : Exception
{
    public CliIndexException(string code, int exitCode = 4) : this(code, code, exitCode) { }
    public CliIndexException(string code, string message, int exitCode = 4, Exception? inner = null)
        : base(message, inner)
    {
        Code = code;
        ExitCode = exitCode;
    }
    public string Code { get; }
    public int ExitCode { get; }
}

internal sealed record CliProofAdmission(bool NoGenerated, bool NoPackage, bool ClosedReferences,
    bool FullFingerprint, bool AfterFingerprint, bool FingerprintEqual, bool StableInputs, bool InputHash);

/// <summary>
/// Trusted extraction with closed-input Markdown and project collector reuse. The caller validates trust and holds the writer lease from before
/// this call through commit. No restore, commit, renderer, watch or workspace UUID allocation occurs here.
/// </summary>
public static class CliIndexer
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private static readonly HashSet<string> ExcludedDirectories = new(StringComparer.OrdinalIgnoreCase)
        { ".git", ".sharpdeps", "bin", "obj", "node_modules" };
    private const int MaximumWalkEntries = 100_000;

    public static async Task<IndexSnapshot> BuildAsync(CliIndexOptions options, IndexSnapshot? previous,
        CancellationToken token = default)
        => (await BuildForPublicationAsync(options, previous, token)).Snapshot;

    public static Task<CliIndexBuild> BuildForPublicationAsync(CliIndexOptions options, IndexSnapshot? previous,
        CancellationToken token = default)
        => BuildForPublicationAsync(options, previous, token, null);

    // A scoped test observer changes real dependencies after partial extraction; fingerprints are never substituted.
    internal static Task<CliIndexBuild> BuildForPublicationAsync(CliIndexOptions options, IndexSnapshot? previous,
        CancellationToken token, Action<int, int>? afterPartialExtraction)
        => BuildForPublicationAsync(options, previous, token, afterPartialExtraction, null);

    internal static Task<CliIndexBuild> BuildForPublicationAsync(CliIndexOptions options, IndexSnapshot? previous,
        CancellationToken token, Action<int, int>? afterPartialExtraction, Func<Guid>? allocateIdentity)
        => BuildForPublicationAsync(options, previous, token, afterPartialExtraction, allocateIdentity, null);

    internal static Task<CliIndexBuild> BuildForPublicationAsync(CliIndexOptions options, IndexSnapshot? previous,
        CancellationToken token, Action<int, int>? afterPartialExtraction, Func<Guid>? allocateIdentity,
        Action<CliProofAdmission>? observeProof)
        => BuildForPublicationAsync(options, previous, token, afterPartialExtraction, allocateIdentity, observeProof, null);

    internal static async Task<CliIndexBuild> BuildForPublicationAsync(CliIndexOptions options, IndexSnapshot? previous,
        CancellationToken token, Action<int, int>? afterPartialExtraction, Func<Guid>? allocateIdentity,
        Action<CliProofAdmission>? observeProof, MarkdownPreparedCache.Candidate? preparedCache,
        CliSemanticSession.Update? semanticUpdate = null)
    {
        var stage = "selection";
        string? completed = null;
        try
        {
            return await BuildCoreAsync(options, previous, token, afterPartialExtraction, allocateIdentity,
                observeProof, preparedCache, semanticUpdate, next => { completed = stage; stage = next; });
        }
        catch (Exception error)
        {
            var detail = CliIndexDiagnostics.Get(error);
            var reason = error switch
            {
                IOException or UnauthorizedAccessException => "read-failed",
                CliFailure { Code: "PATH_LINK_FORBIDDEN" } or CliIndexException { Code: "CLI_LINK_INPUT_REJECTED" } => "link-rejected",
                _ => null
            };
            CliIndexDiagnostics.Attach(error, detail is null ? new(stage, completed, Reason: reason)
                : detail with { LastCompletedStage = detail.LastCompletedStage ?? completed });
            throw;
        }
    }

    private static async Task<CliIndexBuild> BuildCoreAsync(CliIndexOptions options, IndexSnapshot? previous,
        CancellationToken token, Action<int, int>? afterPartialExtraction, Func<Guid>? allocateIdentity,
        Action<CliProofAdmission>? observeProof, MarkdownPreparedCache.Candidate? preparedCache,
        CliSemanticSession.Update? semanticUpdate, Action<string> enterStage)
    {
        using var buildMetrics = PhaseMetrics.Measure("index.build");
        ArgumentNullException.ThrowIfNull(options);
        var root = CliPaths.Root(options.Root);
        if (options.TimeoutSeconds is < 0 or > CliIndexOptions.MaximumTimeoutSeconds
            || string.IsNullOrWhiteSpace(options.Configuration))
            throw new CliIndexException("CLI_INVALID_INDEX_OPTIONS");
        var workspaceId = HarnessIdentity.WorkspaceId(options.WorkspaceUuid);
        if (previous is not null)
        {
            IndexSnapshotValidator.Validate(previous);
            if (previous.Graph.WorkspaceId != workspaceId)
                throw new CliIndexException("CLI_WORKSPACE_MISMATCH");
        }
        var target = InsideRoot(root, options.Target);
        if (!File.Exists(target) || !new[] { ".csproj", ".sln", ".slnx", ".slnf" }
                .Contains(Path.GetExtension(target), StringComparer.OrdinalIgnoreCase))
            throw new CliIndexException("CLI_TARGET_NOT_SUPPORTED");
        var selectedPaths = (options.ProjectPaths ?? []).Select(path => InsideRoot(root, path))
            .ToHashSet(PathComparer);
        if (selectedPaths.Any(path => !File.Exists(path)
                || !path.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)))
            throw new CliIndexException("CLI_PROJECT_NOT_FOUND");
        var publicationToken = token;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        if (options.TimeoutSeconds != 0)
            timeout.CancelAfter(TimeSpan.FromSeconds(options.TimeoutSeconds));
        token = timeout.Token;
        var snapshotId = (allocateIdentity?.Invoke() ?? Guid.NewGuid()).ToString("N");
        var generation = previous is null ? 1 : checked(previous.Graph.Generation + 1);
        enterStage("input-scan");
        var manifest = new Dictionary<string, InputText>(StringComparer.OrdinalIgnoreCase);
        var referenceFiles = new Dictionary<string, (IndexFile File, Guid ModuleVersion)>(PathComparer);
        var packageVerifiers = new List<Action<CancellationToken>>();
        long inputBytes = 0;

        var semanticTarget = target;
        var isFilter = SolutionFilterTarget.IsFilter(target);
        if (isFilter)
        {
            var input = await Capture(target, "configuration");
            SolutionFilterTarget filter;
            try
            {
                filter = SolutionFilterTarget.Parse(target, input.Text);
            }
            catch (InvalidDataException error)
            {
                throw new CliIndexException("CLI_FILTER_INVALID", error.Message, inner: error);
            }

            semanticTarget = InsideRoot(root, filter.ParentPath);
            if (options.FilterSdkDirectory is { } sdkDirectory
                && !PathComparer.Equals(sdkDirectory, Path.GetDirectoryName(semanticTarget)))
                throw new CliIndexException("SOURCE_CHANGED_SINCE_STAGING");
            foreach (var project in filter.Projects)
                InsideRoot(root, project);
            if (!selectedPaths.IsSubsetOf(filter.Projects))
                throw new CliIndexException("CLI_PROJECT_OUTSIDE_FILTER");
            if (selectedPaths.Count == 0)
                selectedPaths.UnionWith(filter.Projects.Where(path => path.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)));
            if (selectedPaths.Count == 0)
                throw new CliIndexException("CLI_FILTER_INVALID", "The .slnf filter must select at least one supported project.");
            await Capture(semanticTarget, "configuration");
        }
        // An explicit project selection indexes compilation inputs. Arbitrary MSBuild tasks,
        // imports and globs prevent that selection from proving a closed dependency inventory.
        var scoped = selectedPaths.Count != 0;
        var gitWorkspace = IsGitWorkspace(root);
        if (!SemanticEnvironment.TryRegister(Path.GetDirectoryName(semanticTarget)!, out var registrationFailure))
            throw new CliIndexException("CLI_TARGET_SDK_UNAVAILABLE", registrationFailure ?? "No target MSBuild SDK is available.");
        var (outputs, outputsComplete) = gitWorkspace ? (new HashSet<string>(PathComparer), true)
            : CliOutputDirectories.Evaluate(root, semanticTarget, selectedPaths, options, token);
        foreach (var path in WalkInputs(root, options.IndexPath, token, outputs))
            if (!scoped || IsMarkdown(path))
                await Capture(path, IsMarkdown(path) ? "markdown" : "configuration");
        await Capture(target, "configuration");
        foreach (var path in selectedPaths)
            await Capture(path, "configuration");
        var canFingerprint = !scoped && outputsComplete && outputs.Count == 0 && (!gitWorkspace
            || !GitPaths(root, ignored: true, token).Any(path => !path.Split('/').Contains(".sharpdeps", PathComparer)));
        var initialInputs = canFingerprint ? await FingerprintInputs(root, options.IndexPath, includeOutputs: false, token) : null;
        var closedInventory = initialInputs is not null;

        var optionsHash = OptionsHash(options, root, target);
        Dictionary<string, SearchSymbol> classification;
        HarnessGraphEnvelope graph;
        IReadOnlyList<MarkdownSymbolCandidate> catalogSymbols;
        Dictionary<string, int> diagnostics;
        IndexReuseProof? reuseProof = null;
        var savedProof = !closedInventory ? null : previous?.Files.SingleOrDefault(f => PathComparer.Equals(f.RelativePath,
            Path.GetRelativePath(root, target).Replace('\\', '/')))?.Reuse;
        var currentInputHash = options.AllowSemanticReuse && savedProof is not null
            ? await FingerprintInputs(root, options.IndexPath, includeOutputs: true, token) : null;
        var currentFingerprint = currentInputHash is not null && savedProof is not null && currentInputHash == savedProof.InputHash
            ? CliReuseProof.Capture(root, savedProof.SdkPath, token) : null;
        var excludedTarget = new[] { target }.Concat(selectedPaths).Any(path => Path.GetRelativePath(root, path)
            .Replace('\\', '/').Split('/').Any(part => ExcludedDirectories.Contains(part)));
        var reusableGraph = savedProof is not null && previous is not null &&
            (savedProof.Projects?.Version == CliProjectReuse.Version
                || savedProof.Projects is null && CliReuseProof.CanReuseExactSdkGraph(savedProof, previous.Graph.Variants));
        if (!excludedTarget && options.AllowSemanticReuse && previous is not null && savedProof is not null
            && !previous.Files.Any(QueryWorkspace.IsStored)
            && reusableGraph
            && currentInputHash is not null && currentFingerprint is not null
            && CliReuseProof.Matches(savedProof, currentFingerprint, optionsHash, currentInputHash))
        {
            // Capture the same physical compile inputs (including obj sources) and retain their exact IDs.
            foreach (var old in previous.Files.Where(f => !f.Deleted && f.Kind != "markdown"))
            {
                var captured = await Capture(Path.Combine(root, old.RelativePath), old.Kind);
                if (captured.File.ContentHash != old.ContentHash || captured.File.ByteLength != old.ByteLength
                    || captured.File.Utf16Length != old.Utf16Length)
                    throw new CliIndexException("SOURCE_CHANGED_SINCE_STAGING");
                manifest[old.RelativePath] = captured with { File = old with { Reuse = null } };
            }
            PhaseMetrics.Decision("reuse.semantic", "reused");
            graph = SemanticGraph(previous.Graph, snapshotId, generation);
            classification = previous.SearchText.ToDictionary(s => s.NodeId, s => new SearchSymbol(s.IsTest, s.IsInterface, s.IsPublic, s.Signature));
            catalogSymbols = savedProof.Catalog.Select(s => new MarkdownSymbolCandidate(s.NodeId, s.FullName,
                s.ShortName, s.DocumentationId, s.Project, s.Namespace, s.VariantId, s.SourceId)).ToArray();
            diagnostics = (graph.Diagnostics ?? []).ToDictionary(d => d.Code, d => d.Count, StringComparer.Ordinal);
            diagnostics["cli.semanticGraphReused"] = 1;
            reuseProof = savedProof;
            if (savedProof.Projects is { } projects)
                semanticUpdate?.Retain(new(optionsHash, projects.StructureHash,
                    currentFingerprint.DependencyHash, currentFingerprint.EnvironmentHash, currentFingerprint.SdkPath), previous.Graph.Generation);
        }
        else
        {
            if (PhaseMetrics.Enabled)
                PhaseMetrics.Decision("reuse.semantic", excludedTarget ? "excluded-target"
                : !options.AllowSemanticReuse ? "disabled" : previous is null ? "no-previous-snapshot"
                : previous.Files.Any(QueryWorkspace.IsStored) ? "stored-generated-or-package-input"
                : savedProof is null ? "missing-proof"
                : !reusableGraph ? "missing-or-unsupported-project-proof"
                : currentInputHash is null ? "input-inventory-unavailable" : "proof-mismatch");
            enterStage("semantic-load");
            var fullFingerprint = !closedInventory || excludedTarget ? null
                : CliReuseProof.Capture(root, SemanticEnvironment.Describe(Path.GetDirectoryName(target)!).MsBuildPath, token);
            IReadOnlyList<ProjectVariantSelection>? selections = null;
            if (selectedPaths.Count == 0 && !string.IsNullOrWhiteSpace(options.TargetFramework))
            {
                string[] requested = target.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase) ? [target] : [];
                var loaderRoot = Path.GetDirectoryName(target)!;
                selections = requested.Select(path => new ProjectVariantSelection(
                    Identity.ProjectLogicalId(Identity.WorkspaceRootId(loaderRoot), Path.GetRelativePath(loaderRoot, path)),
                    options.TargetFramework!)).ToArray();
            }
            SemanticLoadResult? warmed = null;
            if (semanticUpdate is { CanUpdate: true } && options.AllowSemanticReuse && previous is not null
                && savedProof?.Projects is { } savedProjects && savedProjects.Version == CliProjectReuse.Version && fullFingerprint is not null
                && !previous.Files.Any(QueryWorkspace.IsStored)
                && CliReuseProof.Matches(savedProof, fullFingerprint, optionsHash, savedProof.InputHash))
            {
                var owned = previous.Files.Where(f => !f.Deleted && f.Kind == "source").ToArray();
                var paths = owned.Select(f => f.RelativePath).ToHashSet(PathComparer);
                var structure = await FingerprintInputs(root, options.IndexPath, true, token,
                    includeMarkdown: true, ownedSourcePaths: paths);
                if (structure is not null && structure == savedProjects.StructureHash)
                {
                    foreach (var file in owned)
                        await Capture(Path.Combine(root, file.RelativePath), "source");
                    warmed = await semanticUpdate.TryUpdateAsync(new(optionsHash, structure, fullFingerprint.DependencyHash,
                        fullFingerprint.EnvironmentHash, fullFingerprint.SdkPath), previous.Graph.Generation, SemanticSources(), token);
                }
            }
            using var coldLoad = warmed is null ? await SemanticLoader.LoadCandidateAsync(new(semanticTarget, options.Configuration,
                options.Platform, options.TimeoutSeconds, selections)
            {
                SelectedProjectPaths = selectedPaths,
                SelectedTargetFramework = options.TargetFramework
            }, token) : null;
            var loaded = warmed ?? coldLoad!.Result;
            var selectedVariants = loaded.Report.Variants.Where(v => selectedPaths.Count == 0
                    || selectedPaths.Contains(Path.GetFullPath(v.ProjectPath)))
                .Where(v => options.TargetFramework is null || v.TargetFramework == options.TargetFramework).ToArray();
            var required = selectedPaths.Count == 0 ? selectedVariants : loaded.Report.Variants;
            var variants = isFilter && options.ProjectPaths is not { Count: > 0 } ? required : selectedVariants;
            var failed = required.FirstOrDefault(v => v.LoadState != "loaded" || !v.CompilationObtained
                || !loaded.Compilations.ContainsKey(v.VariantKey) || string.IsNullOrWhiteSpace(v.TargetFramework)
                || selectedPaths.Count > 0 && v.ErrorDiagnosticCount > 0);
            if (failed is not null || loaded.Report.Limitations.Any(l => l.Code == "semantic.loadFailed")
                || selectedPaths.Count > 0 && (loaded.Report.Coverage.Unresolved > 0
                    || loaded.Report.Diagnostics.Any(d => d.Kind == "Failure")))
                throw CliIndexDiagnostics.Semantic("CLI_SEMANTIC_LOAD_INCOMPLETE", loaded.Report, failed);
            var missing = selectedPaths.FirstOrDefault(path => !selectedVariants.Any(v => PathComparer.Equals(path, Path.GetFullPath(v.ProjectPath))));
            if (missing is not null)
                throw CliIndexDiagnostics.Semantic("CLI_SELECTED_VARIANT_NOT_AVAILABLE", loaded.Report, null, missing, options.TargetFramework);
            if (variants.Count == 0)
                throw CliIndexDiagnostics.Semantic("CLI_SEMANTIC_LOAD_INCOMPLETE", loaded.Report, null, target, options.TargetFramework);
            // A variant whose generated documents could not even be enumerated cannot
            // be indexed honestly: fail with the reason and keep the previous snapshot.
            if (required.FirstOrDefault(v => v.GeneratedDocumentError is not null) is { } failedGenerator)
                throw CliIndexDiagnostics.Semantic("CLI_GENERATED_INPUT_UNSUPPORTED", loaded.Report, failedGenerator);
            enterStage("semantic-extraction");
            var generatedByVariant = loaded.GeneratedDocuments
                .GroupBy(document => document.VariantKey, StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.Ordinal);
            var hasGenerated = false;
            foreach (var variant in variants)
            {
                var variantDocuments = generatedByVariant.GetValueOrDefault(variant.VariantKey) ?? [];
                if (variantDocuments.Length != variant.GeneratedDocumentCount)
                    throw new CliIndexException("CLI_GENERATED_CONTENT_UNAVAILABLE",
                        $"The generated documents of '{variant.ProjectName}' could not all be retained.");
                hasGenerated |= variantDocuments.Length != 0;
                // Generated bodies are stored only with their full text. A hash-only
                // entry must never look like a complete index, so content that is
                // unavailable or over the retention budget fails the build instead.
                foreach (var document in variantDocuments)
                    if (document.Text is null)
                        throw new CliIndexException("CLI_GENERATED_CONTENT_UNAVAILABLE",
                            $"The generated document '{document.HintName}' in '{document.ProjectName}' has no retained body; the index is not created.");
            }
            var projectByPath = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var projects = new List<HarnessProjectVariant>();
            foreach (var variant in variants)
            {
                var path = InsideRoot(root, variant.ProjectPath);
                var input = await Capture(path, "project");
                if (!projectByPath.TryGetValue(path, out var projectId))
                {
                    projectId = previous?.Files.FirstOrDefault(f => f.Kind == "project"
                        && StringComparer.OrdinalIgnoreCase.Equals(f.RelativePath, input.File.RelativePath))?.SourceId
                        ?? HarnessIdentity.ProjectId(options.WorkspaceUuid, input.File.RelativePath);
                    projectByPath.Add(path, projectId);
                    manifest[input.File.RelativePath] = input with { File = input.File with { SourceId = projectId, Kind = "project" } };
                }
                projects.Add(new(variant.VariantKey, projectId, Path.GetFileNameWithoutExtension(path),
                    variant.TargetFramework!, variant.Configuration, options.Platform));
            }
            var inputs = variants.Select(v => new SymbolIndexInput(v.VariantKey, v.ProjectName,
                loaded.Compilations[v.VariantKey])).ToArray();
            foreach (var reference in inputs.SelectMany(i => i.Compilation.References)
                .OfType<PortableExecutableReference>())
            {
                if (reference.FilePath is not { } path || !Path.IsPathFullyQualified(path))
                    continue;
                var full = Path.GetFullPath(path);
                var relative = Path.GetRelativePath(root, full);
                if (relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
                    || Path.IsPathRooted(relative))
                    continue;
                if (relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                    .Any(part => part.Equals(".git", StringComparison.OrdinalIgnoreCase)
                        || part.Equals(".sharpdeps", StringComparison.OrdinalIgnoreCase)
                        || closedInventory && (part.Equals("obj", StringComparison.OrdinalIgnoreCase)
                            || part.Equals("bin", StringComparison.OrdinalIgnoreCase))))
                    throw new CliIndexException("CLI_REFERENCE_INPUT_UNSUPPORTED",
                        "A workspace PE reference inside an excluded output or private subtree cannot be verified before evaluation.");
                if (!closedInventory)
                    await CaptureReference(reference, full);
            }
            var documents = new SourceDocumentRegistry(Identity.WorkspaceRootId(root), root, workspaceId);
            // Generated documents are registered before any tree is visited, so the
            // symbol index and the evidence collectors resolve generated trees to the
            // same stable documents. Registration refuses ambiguous identities.
            var generatedInfoByDocumentId = new Dictionary<string, GeneratedSourceDocumentInfo>(StringComparer.Ordinal);
            try
            {
                foreach (var variant in variants)
                    foreach (var info in generatedByVariant.GetValueOrDefault(variant.VariantKey) ?? [])
                    {
                        var document = documents.RegisterGenerated(info.VariantKey, info.ProjectName,
                            info.GeneratorIdentity, info.HintName, info.FilePath, info.ContentHash, info.ByteLength);
                        generatedInfoByDocumentId[document.Id] = info;
                    }
            }
            catch (InvalidOperationException error)
            {
                throw new CliIndexException("CLI_GENERATED_INPUT_UNSUPPORTED", error.Message, inner: error);
            }
            var packageInfoByDocumentId = new Dictionary<string, CliPackageSource.Binding>(StringComparer.Ordinal);
            try
            {
                foreach (var variant in variants)
                {
                    var project = projects.Single(p => p.Key == variant.VariantKey);
                    var stableVariant = HarnessIdentity.VariantId(options.WorkspaceUuid, project.ProjectId,
                        project.TargetFramework, project.Configuration, project.Platform, project.RuntimeIdentifier);
                    CliPackageSource.RestorePaths? restorePaths = null;
                    foreach (var tree in loaded.Compilations[variant.VariantKey].SyntaxTrees)
                    {
                        if (documents.IsGeneratedTree(variant.VariantKey, tree) || string.IsNullOrWhiteSpace(tree.FilePath))
                            continue;
                        var relative = Path.GetRelativePath(root, tree.FilePath);
                        if (relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
                            && !Path.IsPathRooted(relative))
                            continue;
                        var text = tree.GetText(token).ToString();
                        var path = tree.FilePath;
                        if (restorePaths is null)
                        {
                            CliPackageSource.RestorePaths EvaluatePaths() => CliPackageSource.RestorePaths.Evaluate(
                                variant.ProjectPath, variant.TargetFramework!, options.Configuration, options.Platform);
                            restorePaths = EvaluatePaths();
                            packageVerifiers.Add(verifyToken =>
                            {
                                verifyToken.ThrowIfCancellationRequested();
                                if (restorePaths != EvaluatePaths())
                                    throw new CliIndexException("SOURCE_CHANGED_SINCE_STAGING");
                            });
                        }
                        var info = CliPackageSource.Bind(variant.ProjectPath, variant.TargetFramework!, path, text, restorePaths, token);
                        var document = documents.RegisterPackage(variant.VariantKey, project.Name, stableVariant,
                            info.PackageId, info.Version, info.RelativePath, path, info.ContentHash, info.ByteLength);
                        packageInfoByDocumentId[document.Id] = info;
                        // Rebind all evidence, including assets/lock/independent boundary, at staging and publication.
                        packageVerifiers.Add(verifyToken =>
                        {
                            try
                            {
                                var current = CliPackageSource.Bind(variant.ProjectPath, variant.TargetFramework!, path, text, restorePaths, verifyToken);
                                if (current != info)
                                    throw new CliIndexException("SOURCE_CHANGED_SINCE_STAGING");
                            }
                            catch (PackageDocumentRegistrationException error)
                            {
                                throw new CliIndexException("SOURCE_CHANGED_SINCE_STAGING", error.Message);
                            }
                        });
                    }
                }
            }
            catch (PackageDocumentRegistrationException error)
            {
                throw new CliIndexException(error.Code, error.Message);
            }
            var hasPackage = packageInfoByDocumentId.Count != 0;
            var sourceOffsets = new Dictionary<string, int>(StringComparer.Ordinal);
            var projectSources = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
            foreach (var input in inputs)
            {
                var ownedSources = new List<string>();
                foreach (var tree in input.Compilation.SyntaxTrees)
                {
                    token.ThrowIfCancellationRequested();
                    if (documents.IsGeneratedTree(input.VariantId, tree))
                    {
                        // The retained body is the exact generator output the loader
                        // captured; the manifest entry stores it for the snapshot, and
                        // no filesystem path is ever derived from the virtual path.
                        var generated = documents.ResolveTreeDocument(input.VariantId, tree)!;
                        var info = generatedInfoByDocumentId[generated.Id];
                        if (tree.GetText(token).ToString() != info.Text)
                            throw new CliIndexException("SOURCE_CHANGED_SINCE_STAGING",
                                "Generated compilation text differs from the retained body.");
                        sourceOffsets[generated.Id] = 0;
                        if (manifest.TryGetValue(generated.RelativePath, out var prior))
                        {
                            if (prior.File.SourceId != generated.Id)
                                throw new CliIndexException("CLI_GENERATED_INPUT_UNSUPPORTED",
                                    "A generated virtual path collides with another input.");
                        }
                        else
                        {
                            manifest.Add(generated.RelativePath, new InputText(generated.RelativePath,
                                new(generated.Id, generated.RelativePath, IndexFileKinds.GeneratedSource,
                                    info.ContentHash, info.ByteLength, info.Text!.Length),
                                info.Text!, false));
                            inputBytes = checked(inputBytes + info.ByteLength);
                            if (inputBytes > IndexSnapshotValidator.MaximumInputTotalBytes)
                                throw CliIndexDiagnostics.Budget("total-bytes", IndexSnapshotValidator.MaximumInputTotalBytes, inputBytes);
                        }
                        ownedSources.Add(generated.Id);
                        continue;
                    }
                    if (documents.IsPackageTree(input.VariantId, tree))
                    {
                        var package = documents.ResolveTreeDocument(input.VariantId, tree)!;
                        var info = packageInfoByDocumentId[package.Id];
                        if (tree.GetText(token).ToString() != info.Text[info.CompilationOffset..])
                            throw new CliIndexException("SOURCE_CHANGED_SINCE_STAGING", "Package compilation text differs from its retained body.");
                        sourceOffsets[package.Id] = info.CompilationOffset;
                        if (manifest.TryGetValue(package.RelativePath, out var prior))
                        {
                            if (prior.File.SourceId != package.Id)
                                throw new CliIndexException(PackageDocumentRegistrationException.PathCollision,
                                    $"Package '{info.PackageId}/{info.Version}/{info.RelativePath}' at CliIndexer collides with another input.");
                        }
                        else
                        {
                            manifest.Add(package.RelativePath, new InputText(package.RelativePath,
                                new(package.Id, package.RelativePath, IndexFileKinds.PackageSource,
                                    info.ContentHash, info.ByteLength, info.Text.Length), info.Text, false));
                            inputBytes = checked(inputBytes + info.ByteLength);
                            if (inputBytes > IndexSnapshotValidator.MaximumInputTotalBytes)
                                throw CliIndexDiagnostics.Budget("total-bytes", IndexSnapshotValidator.MaximumInputTotalBytes, inputBytes);
                        }
                        ownedSources.Add(package.Id);
                        continue;
                    }
                    if (string.IsNullOrWhiteSpace(tree.FilePath))
                        throw new CliIndexException("CLI_GENERATED_INPUT_UNSUPPORTED");
                    var sourcePath = InsideRoot(root, tree.FilePath);
                    if (!File.Exists(sourcePath))
                        throw new CliIndexException("CLI_GENERATED_INPUT_UNSUPPORTED",
                        "Every syntax input must be a verifiable physical file inside the selected root.");
                    var captured = await Capture(sourcePath, "source");
                    var compilationText = tree.GetText(token).ToString();
                    var offset = compilationText == captured.Text ? 0
                        : captured.HasBom && compilationText == captured.Text[1..] ? 1 : -1;
                    if (offset < 0)
                        throw new CliIndexException("SOURCE_CHANGED_SINCE_STAGING", "Compilation text differs from the selected live input.");
                    var registered = documents.Register(captured.AbsolutePath);
                    if (sourceOffsets.TryGetValue(registered.Id, out var priorOffset) && priorOffset != offset)
                        throw new CliIndexException("CLI_SOURCE_COORDINATES_INCONSISTENT");
                    sourceOffsets[registered.Id] = offset;
                    // Empty source files carry no declarations/evidence; the registry's historical unavailable
                    // marker is not copied into the new manifest. Any later location using it fails validation.
                    if (registered.ByteLength != captured.File.ByteLength
                        || (registered.ContentHash != captured.File.ContentHash && captured.File.ByteLength != 0))
                        throw new CliIndexException("SOURCE_CHANGED_SINCE_STAGING");
                    manifest[captured.File.RelativePath] = captured with
                    { File = captured.File with { SourceId = registered.Id, Kind = "source" } };
                    ownedSources.Add(registered.Id);
                }
                projectSources.Add(input.VariantId, ownedSources);
            }
            var projectSelections = fullFingerprint is null ? null
                : CliProjectReuse.Selections(options.WorkspaceUuid, projects, inputs, projectSources, loaded);
            var capturedFiles = projectSelections is null ? [] : manifest.Values.ToDictionary(i => i.File.SourceId, i => i.File, StringComparer.Ordinal);
            var structureHash = projectSelections is null ? null
                : await FingerprintInputs(root, options.IndexPath, includeOutputs: true, token,
                    includeMarkdown: true, ownedSourcePaths: capturedFiles.Values.Where(f => f.Kind == "source")
                        .Select(f => f.RelativePath).ToHashSet(PathComparer));
            var projectPlan = options.AllowSemanticReuse && previous is not null && savedProof is not null
                && !hasGenerated && !hasPackage && !previous.Files.Any(QueryWorkspace.IsStored)
                && CliReuseProof.Matches(savedProof, fullFingerprint, optionsHash, savedProof.InputHash)
                && projectSelections is not null
                ? CliProjectReuse.Select(previous, savedProof.Projects, structureHash, projectSelections, capturedFiles, token) : null;
            if (projectPlan is null && PhaseMetrics.Enabled)
                PhaseMetrics.Decision("reuse.project-admission", !options.AllowSemanticReuse ? "disabled"
                    : previous is null ? "no-previous-snapshot" : savedProof is null ? "no-saved-proof"
                    : hasGenerated ? "generated-input" : hasPackage ? "package-input"
                    : previous.Files.Any(QueryWorkspace.IsStored) ? "stored-generated-or-package-input"
                    : projectSelections is null ? "unsupported-selection" : "no-project-plan");
            var extracted = new HashSet<string>(StringComparer.Ordinal);
            var reused = new HashSet<string>(StringComparer.Ordinal);
            var symbolParts = new Dictionary<string, CliProjectReuse.Symbols>(StringComparer.Ordinal);
            foreach (var input in inputs)
            {
                token.ThrowIfCancellationRequested();
                if (projectPlan is not null && !projectPlan.Dirty.Contains(input.VariantId))
                {
                    symbolParts.Add(input.VariantId, projectPlan.Saved[input.VariantId].Symbols);
                    reused.Add(input.VariantId);
                }
                else
                {
                    using var symbolMetrics = PhaseMetrics.Measure("collector.symbol-index");
                    symbolParts.Add(input.VariantId, CliProjectReuse.CaptureSymbols(SymbolIndexBuilder.Build(documents, [input], token)));
                    extracted.Add(input.VariantId);
                }
            }
            // Every target is present while dirty collectors resolve cross-project edges.
            var symbols = CliProjectReuse.CombineSymbols(symbolParts.Values, documents, inputs.Length);
            var resolver = new SymbolResolver(loaded.DefiningVariantByAssembly)
            {
                IndexedVariants = inputs.Select(input => input.VariantId).ToHashSet(StringComparer.Ordinal)
            };
            var extractions = new Dictionary<string, CliProjectReuse.Extraction>(StringComparer.Ordinal);
            foreach (var input in inputs)
            {
                token.ThrowIfCancellationRequested();
                if (reused.Contains(input.VariantId))
                {
                    extractions.Add(input.VariantId, projectPlan!.Saved[input.VariantId]);
                    continue;
                }
                using var collectorMetrics = PhaseMetrics.Measure("collector.declaration-operation");
                var external = new ExternalTypeRegistry();
                var declaration = new DeclarationDependencyCollector(resolver, documents, symbols, loaded.Report.Profile.ProfileHash, external);
                var operation = new OperationDependencyCollector(resolver, documents, symbols, loaded.Report.Profile.ProfileHash, external);
                OperationCollectionResult collected;
                using (PhaseMetrics.Measure("collector.operation"))
                    collected = operation.Collect([input], token);
                DeclarationCollectionResult declared;
                using (PhaseMetrics.Measure("collector.declaration"))
                    declared = declaration.CollectWithHarness([input], token);
                var ownEvidence = (declared.HarnessEvidence ?? declared.Evidence)
                    .Concat(collected.HarnessEvidence ?? collected.Evidence).ToArray();
                extractions.Add(input.VariantId, new(symbolParts[input.VariantId], ownEvidence, collected.Stats));
            }
            var evidence = inputs.SelectMany(i => extractions[i.VariantId].Evidence).ToArray();
            var stats = extractions.Values.Aggregate(new OperationCollectionStats(0, 0, 0, 0), (sum, part) =>
                new(checked(sum.BodiesScanned + part.Stats.BodiesScanned), checked(sum.UnresolvedOperations + part.Stats.UnresolvedOperations),
                    checked(sum.DynamicReferences + part.Stats.DynamicReferences), checked(sum.CandidateOnlySymbols + part.Stats.CandidateOnlySymbols)));
            // Re-project all retained and fresh facts together. Old dirty symbols, external occurrences,
            // edges, legacy mappings and diagnostics cannot survive by incident-edge filtering.
            using (PhaseMetrics.Measure("graph.project"))
                graph = HarnessGraphProjector.Project(options.WorkspaceUuid, snapshotId, generation,
                    HarnessCoverage.Partial, projects, symbols, evidence, stats, token);
            graph = AlignCompilationLocations(graph, sourceOffsets);
            diagnostics = (graph.Diagnostics ?? []).ToDictionary(d => d.Code, d => d.Count, StringComparer.Ordinal);
            diagnostics["cli.configurationInventoryUnverified"] = 1;
            diagnostics["cli.semanticVariantsLoaded"] = inputs.Length;
            if (semanticUpdate?.Warm == true)
                diagnostics["cli.semanticWorkspaceReused"] = 1;
            diagnostics["cli.projectCollectorsExtracted"] = extracted.Count;
            if (reused.Count > 0)
                diagnostics["cli.projectCollectorsReused"] = reused.Count;
            foreach (var project in projects)
            {
                var variant = HarnessIdentity.VariantId(options.WorkspaceUuid, project.ProjectId, project.TargetFramework,
                    project.Configuration, project.Platform, project.RuntimeIdentifier);
                diagnostics[(reused.Contains(project.Key) ? "cli.projectReused." : "cli.projectExtracted.") + variant] = 1;
            }
            if (loaded.Report.Diagnostics.Count != 0)
                diagnostics["cli.loaderDiagnostics"] = loaded.Report.Diagnostics.Count;
            if (scoped)
                diagnostics[QueryWorkspace.SelectedProjectsDiagnostic] = selectedPaths.Count;
            if (loaded.Report.Limitations.Count != 0)
                diagnostics["cli.loaderLimitations"] = loaded.Report.Limitations.Count;
            var compilerErrors = variants.Sum(v => v.ErrorDiagnosticCount);
            if (compilerErrors != 0)
                diagnostics["cli.compilerErrors"] = compilerErrors;
            graph = graph with
            {
                Diagnostics = Array.AsReadOnly(diagnostics.OrderBy(d => d.Key, StringComparer.Ordinal)
                .Select(d => new HarnessGraphDiagnostic(d.Key, d.Value)).ToArray())
            };

            PhaseMetrics.Count("projects.extracted", extracted.Count);
            PhaseMetrics.Count("projects.reused", reused.Count);
            using (PhaseMetrics.Measure("catalog.build"))
                catalogSymbols = MakeCatalog(graph, symbols, evidence, manifest.Values.Where(i => i.File.Kind == "project")
                    .ToDictionary(i => i.File.SourceId, i => i.File.RelativePath, StringComparer.Ordinal));
            var testVariants = variants.Where(v => v.Kind == "test").Select(v => v.VariantKey).ToHashSet();
            var typeById = symbols.Types.ToDictionary(t => t.Id);
            var attributes = symbols.Types.ToDictionary(t => t.Id, t => new SearchSymbol(testVariants.Contains(t.ProjectVariantId),
                t.Kind == "interface", t.Accessibility == "public", t.FullName));
            foreach (var member in symbols.Members)
                attributes[member.Id] = new(testVariants.Contains(member.ProjectVariantId),
                    typeById.TryGetValue(member.TypeId, out var parent) && parent.Kind == "interface", false, member.Signature);
            classification = graph.LegacyReferences.Where(r => attributes.ContainsKey(r.LegacyId)).GroupBy(r => r.NodeId)
                .ToDictionary(g => g.Key, g => new SearchSymbol(g.All(r => attributes[r.LegacyId].Test),
                    g.All(r => attributes[r.LegacyId].Contract), g.Any(r => attributes[r.LegacyId].Public),
                    string.Join(" ", g.Select(r => attributes[r.LegacyId].Signature).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))));
            if (reused.Count > 0)
                afterPartialExtraction?.Invoke(extracted.Count, reused.Count);
            var afterFingerprint = fullFingerprint is null ? null : CliReuseProof.Capture(root, fullFingerprint.SdkPath, token);
            var stableInputsAfter = !closedInventory ? null
                : await FingerprintInputs(root, options.IndexPath, includeOutputs: false, token);
            var inputHash = afterFingerprint is null ? null : await FingerprintInputs(root, options.IndexPath, includeOutputs: true, token);
            var closedReferences = fullFingerprint is not null && inputs.All(i => i.Compilation.References.All(reference =>
                reference is Microsoft.CodeAnalysis.CompilationReference
                || reference is Microsoft.CodeAnalysis.PortableExecutableReference { FilePath: { } path }
                    && ReferenceInsideProof(path, root, fullFingerprint.SdkPath, fullFingerprint.PackageRoot, fullFingerprint.PackageRootSet)));
            observeProof?.Invoke(new(!hasGenerated, !hasPackage, closedReferences, fullFingerprint is not null,
                afterFingerprint is not null, fullFingerprint is not null && fullFingerprint == afterFingerprint,
                closedInventory && initialInputs == stableInputsAfter, inputHash is not null));
            // No reuse proof is issued for a run with generated/package inputs: their currency
            // cannot be proven from fingerprints, so later queries stay unverified.
            if (!hasGenerated && !hasPackage && closedReferences && fullFingerprint is not null && afterFingerprint is not null
                && fullFingerprint == afterFingerprint
                && initialInputs == stableInputsAfter && inputHash is not null)
                reuseProof = new(CliReuseProof.OwnerVersion, optionsHash, inputHash, afterFingerprint.EnvironmentHash,
                    afterFingerprint.DependencyHash, afterFingerprint.SdkPath, catalogSymbols.Select(s => new IndexReuseSymbol(
                        s.NodeId, s.FullName, s.ShortName, s.DocumentationId, s.Project, s.Namespace, s.VariantId, s.SourceId)).ToArray())
                { Projects = CliProjectReuse.Capture(structureHash, projectSelections, extractions, capturedFiles) };
            if (reused.Count > 0 && reuseProof is null)
                throw new CliIndexException("SOURCE_CHANGED_SINCE_STAGING");
            if (semanticUpdate is not null && coldLoad is not null && reuseProof?.Projects is { } closedProjects)
                await semanticUpdate.PrepareColdAsync(coldLoad, new(optionsHash, closedProjects.StructureHash,
                    afterFingerprint!.DependencyHash, afterFingerprint.EnvironmentHash, afterFingerprint.SdkPath), SemanticSources(), token);
        }

        // SourceFile nodes expose actual manifest metadata and retain project-path to persisted-ID binding.
        var sourceNodes = manifest.Values.Select(input => new HarnessNode("cli-file:" + input.File.SourceId,
            HarnessNodeKind.SourceFile, input.File.RelativePath,
            input.File.Kind == "project" ? input.File.SourceId : workspaceId,
            new(input.File.SourceId, null, input.File.ContentHash, new(0, input.Text.Length)))).ToArray();
        graph = graph with { Nodes = Array.AsReadOnly(graph.Nodes.Concat(sourceNodes).ToArray()) };
        // Document projection coverage must not change the completeness of the supplied code catalog.
        var codeCatalog = graph;
        enterStage("markdown-extraction");
        var adapter = new LithoSharpMarkdownAdapter();
        var prepareCalls = 0;
        var preparedCacheHits = 0;
        var markdown = new List<(InputText Input, MarkdownPreparedInput Prepared, string? ExplicitId)>();
        foreach (var input in manifest.Values.Where(i => i.File.Kind == "markdown").OrderBy(i => i.File.RelativePath, StringComparer.Ordinal))
        {
            var request = new MarkdownGraphRequest(input.Text, options.WorkspaceUuid, Guid.NewGuid(), workspaceId,
                input.File.SourceId, input.File.ContentHash, snapshotId, generation);
            var prepared = PrepareMarkdown(request);
            RequireIndexableMarkdownFacts(prepared.Facts, input.File.RelativePath);
            var ids = prepared.Attributes.Where(a => a.Key == "sharpdeps.id").ToArray();
            if (ids.Length > 1 || (ids.Length == 1 && string.IsNullOrWhiteSpace(ids[0].Source.Scalar.Text)))
                throw new CliIndexException("CLI_MARKDOWN_ID_INVALID");
            markdown.Add((input, prepared, ids.FirstOrDefault()?.Source.Scalar.Text));
        }
        var oldDocuments = (previous?.Documents ?? []).Select(d => new MarkdownDocumentIdentity(d.DocumentUuid,
            d.RelativePath, d.ExplicitId, d.ContentHash)).ToArray();
        var matches = MarkdownIdentityMatcher.MatchDocuments(oldDocuments, markdown.Select(m =>
            new MarkdownDocumentMatchInput(m.Input.File.RelativePath, m.ExplicitId, m.Input.File.ContentHash)).ToArray(), token);
        var matchesByPath = matches.ToDictionary(m => m.RelativePath, StringComparer.Ordinal);
        var previousByUuid = (previous?.Documents ?? []).ToDictionary(d => d.DocumentUuid);
        CliGraphAccumulator? accumulator = null;
        var identities = new List<IndexDocumentIdentity>();
        var projections = new List<(InputText Input, MarkdownGraphProjection Projection, MarkdownPreparedInput Prepared)>();
        foreach (var item in markdown)
        {
            using var markdownMetrics = PhaseMetrics.Measure("markdown.identity-project-merge");
            token.ThrowIfCancellationRequested();
            var match = matchesByPath[item.Input.File.RelativePath];
            if (match.Reason == "duplicate-explicit-id")
                throw new CliIndexException("CLI_MARKDOWN_ID_AMBIGUOUS");
            var uuid = match.DocumentUuid ?? (allocateIdentity?.Invoke() ?? Guid.NewGuid());
            var old = previousByUuid.GetValueOrDefault(uuid);
            var scope = old?.ScopeId ?? workspaceId;
            var request = new MarkdownGraphRequest(item.Input.Text, options.WorkspaceUuid, uuid, scope,
                item.Input.File.SourceId, item.Input.File.ContentHash, snapshotId, generation);
            var prepared = scope == workspaceId ? item.Prepared : PrepareMarkdown(request);
            var facts = prepared.Facts;
            var oldSections = old is null ? null : new MarkdownSectionIdentitySnapshot(
                HarnessIdentity.DocumentId(options.WorkspaceUuid, uuid), old.ScopeId, old.ContentHash,
                old.ParserVersion, old.ContractVersion, old.ProfileId, old.OptionsHash,
                old.Sections.Select(s => new MarkdownSectionIdentity(s.LocalKey, s.Token, s.HeadingKey, s.BodyHash)).ToArray());
            var sections = MarkdownIdentityMatcher.MatchSections(options.WorkspaceUuid, uuid, item.Input.Text,
                facts, oldSections, () => (allocateIdentity?.Invoke() ?? Guid.NewGuid()).ToString("N"), token);
            var projection = adapter.Project(request with
            {
                SectionTokens = sections.SectionTokens,
                SectionIdentityTextHash = sections.TextHash
            }, prepared, true, token);
            identities.Add(new(uuid, item.Input.File.RelativePath, item.ExplicitId, item.Input.File.ContentHash,
                scope, sections.Snapshot.ParserVersion, sections.Snapshot.ContractVersion, sections.Snapshot.ProfileId,
                sections.Snapshot.OptionsHash, sections.Snapshot.Sections.Select(s =>
                    new IndexSectionIdentity(s.LocalKey, s.Token, s.HeadingKey, s.BodyHash)).ToArray()));
            accumulator ??= new CliGraphAccumulator(graph);
            accumulator.Add(projection.Graph);
            projections.Add((item.Input, projection, prepared));
            if (match.DocumentUuid is null && match.Candidates.Count != 0)
                diagnostics["cli.documentIdentityAmbiguous"] = diagnostics.GetValueOrDefault("cli.documentIdentityAmbiguous") + 1;
        }
        using (PhaseMetrics.Measure("markdown.graph-freeze"))
            graph = accumulator?.Freeze() ?? graph;
        var sources = projections.Count == 0 ? Array.Empty<InputText>()
            : manifest.Values.Where(i => i.File.Kind == "source").ToArray();
        var names = projections.Count == 0 ? null : MarkdownSymbolResolver.IndexNames(catalogSymbols, token);
        var aliasesByDirectory = new Dictionary<string, IReadOnlyDictionary<string, string>>(PathComparer);
        foreach (var (input, projection, prepared) in projections)
        {
            using var mentionMetrics = PhaseMetrics.Measure("markdown.mentions");
            var directory = Path.GetDirectoryName(input.AbsolutePath)!;
            if (!aliasesByDirectory.TryGetValue(directory, out var aliases))
            {
                aliases = CodeAliases(directory, sources);
                aliasesByDirectory.Add(directory, aliases);
            }
            var resolution = MarkdownSymbolResolver.ResolvePrepared(projection, prepared, new(codeCatalog, catalogSymbols, aliases),
                names, scope: null, token);
            graph = MarkdownSymbolResolver.ProjectGraph(graph, resolution);
            foreach (var reason in projection.ProjectionReasons.Concat(resolution.Reasons).Distinct(StringComparer.Ordinal))
                diagnostics["markdown." + reason] = diagnostics.GetValueOrDefault("markdown." + reason) + 1;
        }
        graph = graph with
        {
            Diagnostics = Array.AsReadOnly(diagnostics.OrderBy(d => d.Key, StringComparer.Ordinal)
            .Select(d => new HarnessGraphDiagnostic(d.Key, d.Value)).ToArray())
        };
        IReadOnlyList<IndexSearchText> search;
        enterStage("snapshot-build");
        using (PhaseMetrics.Measure("search-text.build"))
            search = MakeSearch(graph, manifest, projections.Select(p => p.Projection), classification);
        foreach (var input in manifest.Values)
        {
            if (QueryWorkspace.IsStored(input.File))
                VerifyStored(input);
            else
                await Verify(input, root, token);
        }
        if (reuseProof is not null)
        {
            var relativeTarget = Path.GetRelativePath(root, target).Replace('\\', '/');
            var input = manifest[relativeTarget];
            manifest[relativeTarget] = input with { File = input.File with { Reuse = reuseProof } };
        }
        var generatedBodies = manifest.Values.Where(i => i.File.Kind == IndexFileKinds.GeneratedSource)
            .Select(i => new IndexGeneratedBody(i.File.SourceId, i.Text))
            .OrderBy(b => b.SourceId, StringComparer.Ordinal).ToArray();
        var packageBodies = manifest.Values.Where(i => i.File.Kind == IndexFileKinds.PackageSource)
            .Select(i => new IndexPackageBody(i.File.SourceId, i.Text))
            .OrderBy(b => b.SourceId, StringComparer.Ordinal).ToArray();
        foreach (var verifyPackage in packageVerifiers)
            verifyPackage(token);
        var snapshot = new IndexSnapshot(graph, manifest.Values.Select(i => i.File).Concat(referenceFiles.Values.Select(r => r.File))
            .OrderBy(f => f.RelativePath, StringComparer.Ordinal).ToArray(),
            identities.ToArray(), [], search, generatedBodies, packageBodies);
        PhaseMetrics.Count("markdown.prepare.calls", prepareCalls);
        PhaseMetrics.Count("markdown.prepared-cache.hits", preparedCacheHits);
        PhaseMetrics.Count("files", snapshot.Files.Count);
        PhaseMetrics.Count("input.bytes", inputBytes);
        PhaseMetrics.Count("graph.nodes", snapshot.Graph.Nodes.Count);
        PhaseMetrics.Count("graph.edges", snapshot.Graph.Edges.Count);
        if (closedInventory && initialInputs != await FingerprintInputs(root, options.IndexPath, includeOutputs: false, token))
            throw new CliIndexException("SOURCE_CHANGED_SINCE_STAGING");
        var publicationInputs = !closedInventory ? null : await FingerprintInputs(root, options.IndexPath, includeOutputs: true, token);
        if (reuseProof is not null && publicationInputs != reuseProof.InputHash)
            throw new CliIndexException("SOURCE_CHANGED_SINCE_STAGING");
        token.ThrowIfCancellationRequested();
        var files = snapshot.Files;
        return new(snapshot, () =>
        {
            // The writer rechecks every manifest hash immediately before publication.
            if (!gitWorkspace)
            {
                var currentOutputs = CliOutputDirectories.Evaluate(root, semanticTarget, selectedPaths, options, publicationToken);
                if (outputsComplete != currentOutputs.Complete || !outputs.SetEquals(currentOutputs.Paths))
                    throw new CliIndexException("SOURCE_CHANGED_SINCE_STAGING");
            }
            VerifySelection(options, files, publicationInputs, publicationToken, outputs);
            foreach (var verifyPackage in packageVerifiers)
                verifyPackage(publicationToken);
        })
        {
            // Only a production extraction with a closed dependency/SDK proof may attest freshness.
            // Retain file metadata/options, not the graph or compiler workspace.
            VerifyQueryInputs = reuseProof is null ? null : QueryVerifier(options, files, publicationInputs!),
            MarkdownPrepareCalls = prepareCalls,
            MarkdownPreparedCacheHits = preparedCacheHits
        };

        MarkdownPreparedInput PrepareMarkdown(MarkdownGraphRequest request)
        {
            using var prepareMetrics = PhaseMetrics.Measure("markdown.prepare");
            if (preparedCache is null)
            {
                prepareCalls++;
                return adapter.Prepare(request, true, token);
            }
            var prepared = preparedCache.Prepare(adapter, request, true, out var hit, token);
            if (hit)
                preparedCacheHits++;
            else
                prepareCalls++;
            return prepared;
        }

        IReadOnlyDictionary<string, SemanticSourceInput> SemanticSources()
            => manifest.Values.Where(i => i.File.Kind == "source" && !i.File.Deleted).ToDictionary(i => i.AbsolutePath,
                i => new SemanticSourceInput(i.Text, i.File.ContentHash, i.EncodingName), PathComparer);

        async Task CaptureReference(PortableExecutableReference reference, string path)
        {
            path = InsideRoot(root, path);
            var module = reference.GetMetadata() switch
            {
                AssemblyMetadata assembly when assembly.GetModules() is [var single] => single,
                ModuleMetadata single => single,
                _ => throw new CliIndexException("CLI_REFERENCE_INPUT_UNSUPPORTED",
                    "A selected workspace assembly has multiple modules.")
            };
            var moduleVersion = module.GetModuleVersionId();
            if (referenceFiles.TryGetValue(path, out var existing))
            {
                if (existing.ModuleVersion != moduleVersion)
                    throw new CliIndexException("SOURCE_CHANGED_SINCE_STAGING");
                return;
            }
            var relative = Path.GetRelativePath(root, path).Replace('\\', '/');
            IndexSnapshotValidator.ValidateRelativePath(relative);
            using var stream = File.OpenRead(path);
            using var readMetrics = PhaseMetrics.ObserveRead(PhaseMetrics.ReadCategory.Workspace, stream);
            var bytes = stream.Length;
            if (bytes > IndexSnapshotValidator.MaximumInputFileBytes)
                throw CliIndexDiagnostics.Budget("file-bytes", IndexSnapshotValidator.MaximumInputFileBytes, bytes);
            inputBytes = checked(inputBytes + bytes);
            if (inputBytes > IndexSnapshotValidator.MaximumInputTotalBytes)
                throw CliIndexDiagnostics.Budget("total-bytes", IndexSnapshotValidator.MaximumInputTotalBytes, inputBytes);
            var content = new byte[checked((int)bytes)];
            await stream.ReadExactlyAsync(content, token);
            if (stream.ReadByte() != -1 || stream.Length != bytes)
                throw new CliIndexException("SOURCE_CHANGED_SINCE_STAGING");
            using var diskModule = ModuleMetadata.CreateFromStream(new MemoryStream(content, writable: false));
            if (diskModule.GetModuleVersionId() != moduleVersion)
                throw new CliIndexException("SOURCE_CHANGED_SINCE_STAGING");
            var hash = Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant();
            RejectLinks(path);
            referenceFiles.Add(path, (new("cli-reference:" + relative, relative, "reference", hash, bytes, null), moduleVersion));
        }

        async Task<InputText> Capture(string path, string kind)
        {
            path = InsideRoot(root, path);
            var relative = Path.GetRelativePath(root, path).Replace('\\', '/');
            IndexSnapshotValidator.ValidateRelativePath(relative);
            if (manifest.TryGetValue(relative, out var old))
            {
                if (!PathComparer.Equals(old.AbsolutePath, path))
                    throw new CliIndexException("CLI_PATH_ALIAS");
                return old;
            }
            using var inputMetrics = PhaseMetrics.Measure("input.capture-read-hash");
            var text = await ReadInput(path, token);
            inputBytes = checked(inputBytes + text.Bytes);
            if (inputBytes > IndexSnapshotValidator.MaximumInputTotalBytes)
                throw CliIndexDiagnostics.Budget("total-bytes", IndexSnapshotValidator.MaximumInputTotalBytes, inputBytes);
            var input = new InputText(path, new("cli-input:" + relative, relative, kind, text.Hash,
                text.Bytes, text.Text.Length), text.Text, text.HasBom, text.EncodingName);
            manifest.Add(relative, input);
            return input;
        }
    }

    private static Func<CancellationToken, QueryInputInventory> QueryVerifier(CliIndexOptions options,
        IReadOnlyList<IndexFile> files, string expectedInputs)
    {
        // Query revalidation needs only fingerprints, not the extraction catalog/graph payload.
        var metadata = files.Select(f => f.Reuse is { } proof
            ? f with { Reuse = proof with { Catalog = [], Projects = null } } : f).ToArray();
        return token =>
        {
            VerifySelection(options, metadata, expectedInputs, token);
            return new(metadata.Where(f => !f.Deleted).Select(f => f.RelativePath).ToArray(), true);
        };
    }

    private static void VerifySelection(CliIndexOptions options, IReadOnlyList<IndexFile> files, string? expectedInputs,
        CancellationToken token, IReadOnlySet<string>? outputs = null)
    {
        var root = CliPaths.Root(options.Root);
        var markdownPaths = WalkInputs(root, options.IndexPath, token, outputs).Where(IsMarkdown)
            .Select(p => Path.GetRelativePath(root, p).Replace('\\', '/')).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (!markdownPaths.SetEquals(files.Where(f => !f.Deleted && f.Kind == "markdown").Select(f => f.RelativePath)))
            throw new CliIndexException("SOURCE_CHANGED_SINCE_STAGING");
        if (expectedInputs is null)
            return;
        var hash = FingerprintInputs(root, options.IndexPath, includeOutputs: true, token).GetAwaiter().GetResult();
        if (hash is null || hash != expectedInputs)
            throw new CliIndexException("SOURCE_CHANGED_SINCE_STAGING");
        var proof = files.SingleOrDefault(f => PathComparer.Equals(f.RelativePath,
            Path.GetRelativePath(root, InsideRoot(root, options.Target)).Replace('\\', '/')))?.Reuse;
        if (proof is null)
            return;
        var current = CliReuseProof.Capture(root, proof.SdkPath, token);
        if (hash is null || !CliReuseProof.Matches(proof, current, OptionsHash(options, root, InsideRoot(root, options.Target)), hash))
            throw new CliIndexException("SOURCE_CHANGED_SINCE_STAGING");
    }

    private static string OptionsHash(CliIndexOptions options, string root, string target)
        => Convert.ToHexString(SHA256.HashData(StrictUtf8.GetBytes(System.Text.Json.JsonSerializer.Serialize(new
        {
            root,
            target,
            options.WorkspaceUuid,
            options.Configuration,
            options.Platform,
            options.TargetFramework,
            projects = (options.ProjectPaths ?? []).Select(p => InsideRoot(root, p)).Order(StringComparer.Ordinal).ToArray()
        })))).ToLowerInvariant();

    private static bool ReferenceInsideProof(string path, string root, string sdk, string? packageRoot, string? packageRootSet = null)
    {
        if (!Path.IsPathFullyQualified(path))
            return false;
        var full = Path.GetFullPath(path);
        var dotnet = Directory.GetParent(sdk)?.Parent?.FullName;
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (full.StartsWith(Path.TrimEndingDirectorySeparator(root) + Path.DirectorySeparatorChar, comparison))
            return true;
        if (packageRoot is not null && full.StartsWith(packageRoot + Path.DirectorySeparatorChar, comparison))
            return true;
        if (CliReuseProof.PackageRootSetContains(full, packageRootSet))
            return true;
        if (dotnet is null)
            return false;
        return new[] { sdk, Path.Combine(dotnet, "packs", "Microsoft.NETCore.App.Ref"), Path.Combine(dotnet, "shared"),
            Path.Combine(dotnet, "host"), Path.Combine(dotnet, "sdk-manifests"), Path.Combine(dotnet, "metadata") }
            .Any(directory => full.StartsWith(Path.TrimEndingDirectorySeparator(directory) + Path.DirectorySeparatorChar, comparison));
    }

    private static HarnessGraphEnvelope SemanticGraph(HarnessGraphEnvelope saved, string snapshotId, long generation)
    {
        // LinkTarget nodes may have no parent, so document-descendant removal alone leaves
        // old Markdown locations and incident edges behind when content changes.
        var removed = saved.Nodes.Where(n => n.Kind is HarnessNodeKind.Document or HarnessNodeKind.Section
                or HarnessNodeKind.FrontMatter or HarnessNodeKind.CodeFence or HarnessNodeKind.LinkTarget
                or HarnessNodeKind.SymbolMention or HarnessNodeKind.SourceFile)
            .Select(n => n.Id).ToHashSet(StringComparer.Ordinal);
        var children = saved.Nodes.Where(n => n.ParentId is not null).GroupBy(n => n.ParentId!, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Select(n => n.Id).ToArray(), StringComparer.Ordinal);
        var queue = new Queue<string>(removed);
        while (queue.TryDequeue(out var id))
            foreach (var child in children.GetValueOrDefault(id) ?? [])
                if (removed.Add(child))
                    queue.Enqueue(child);
        return saved with
        {
            SnapshotId = snapshotId,
            Generation = generation,
            Nodes = saved.Nodes.Where(n => !removed.Contains(n.Id)).ToArray(),
            Edges = saved.Edges.Where(e => !removed.Contains(e.SourceNodeId) && !removed.Contains(e.TargetNodeId)).ToArray(),
            Markdown = null,
            Diagnostics = (saved.Diagnostics ?? []).Where(d => !d.Code.StartsWith("markdown.", StringComparison.Ordinal)
                && !d.Code.StartsWith("cli.documentIdentity", StringComparison.Ordinal)
                && d.Code != "cli.semanticGraphReused" && !CliProjectReuse.IsExecutionDiagnostic(d.Code)).ToArray()
        };
    }

    internal static Task<string?> CaptureWatchInputsAsync(string root, string indexPath, CancellationToken token)
        => FingerprintInputs(root, indexPath, includeOutputs: false, token, includeMarkdown: true);

    internal static bool IsIndexOutput(string path, string indexPath)
        => PathComparer.Equals(path, indexPath)
            || new[] { "-wal", "-shm", "-journal", ".writer.lock", ".owner.json" }
                .Any(suffix => PathComparer.Equals(path, indexPath + suffix))
            || IsOwnerTemporary(path, indexPath);

    private static bool IsOwnerTemporary(string path, string indexPath)
    {
        var prefix = indexPath + ".owner.json.";
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return path.Length == prefix.Length + 36 && path.StartsWith(prefix, comparison) && path.EndsWith(".tmp", comparison)
            && Guid.TryParseExact(path.Substring(prefix.Length, 32), "N", out _);
    }

    internal static bool IsWatchExcluded(string root, string path, string indexPath)
        => IsIndexOutput(path, indexPath) || Path.GetRelativePath(root, path).Split(Path.DirectorySeparatorChar,
            Path.AltDirectorySeparatorChar).Any(name => name.Equals(".git", StringComparison.OrdinalIgnoreCase)
                || name.Equals(".sharpdeps", StringComparison.OrdinalIgnoreCase)
                || name.Equals("obj", StringComparison.OrdinalIgnoreCase) || name.Equals("bin", StringComparison.OrdinalIgnoreCase));

    private static async Task<string?> FingerprintInputs(string root, string indexPath, bool includeOutputs, CancellationToken token,
        bool includeMarkdown = false, IReadOnlySet<string>? ownedSourcePaths = null)
    {
        using var fingerprintMetrics = PhaseMetrics.Measure(ownedSourcePaths is not null ? "input.fingerprint-structure"
            : includeOutputs ? "input.fingerprint-with-outputs" : "input.fingerprint-selected");
        try
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var paths = new List<string>();
            var directoryPaths = new List<string>();
            var foundSources = new HashSet<string>(PathComparer);
            var directories = new Stack<string>();
            directories.Push(root);
            var count = 0;
            long total = 0;
            var absoluteIndex = InsideRoot(root, indexPath);
            while (directories.TryPop(out var directory))
            {
                RejectLinks(directory);
                foreach (var path in Directory.EnumerateFileSystemEntries(directory))
                {
                    token.ThrowIfCancellationRequested();
                    if (++count > MaximumWalkEntries)
                        return null;
                    var attributes = File.GetAttributes(path);
                    var name = Path.GetFileName(path);
                    if ((attributes & FileAttributes.Directory) != 0)
                    {
                        if (name.Equals(".git", StringComparison.OrdinalIgnoreCase)
                            || name.Equals(".sharpdeps", StringComparison.OrdinalIgnoreCase)
                            || !includeOutputs && (name.Equals("obj", StringComparison.OrdinalIgnoreCase)
                                || name.Equals("bin", StringComparison.OrdinalIgnoreCase)))
                            continue;
                        if (name.StartsWith('.') || name.Equals("node_modules", StringComparison.OrdinalIgnoreCase))
                            return null;
                        if ((attributes & FileAttributes.ReparsePoint) != 0)
                            return null;
                        directoryPaths.Add(path);
                        directories.Push(path);
                    }
                    else
                    {
                        if (IsIndexOutput(path, absoluteIndex))
                            continue;
                        if ((attributes & FileAttributes.ReparsePoint) != 0)
                            return null;
                        if (includeMarkdown || !IsMarkdown(path))
                            paths.Add(path);
                    }
                }
            }
            foreach (var path in directoryPaths.Order(StringComparer.Ordinal))
            {
                token.ThrowIfCancellationRequested();
                RejectLinks(path);
                var relative = Path.GetRelativePath(root, path).Replace('\\', '/');
                var bytes = StrictUtf8.GetBytes("directory:" + relative);
                var size = new byte[8];
                System.Buffers.Binary.BinaryPrimitives.WriteInt64BigEndian(size, bytes.Length);
                hash.AppendData(size);
                hash.AppendData(bytes);
            }
            foreach (var path in paths.Order(StringComparer.Ordinal))
            {
                token.ThrowIfCancellationRequested();
                RejectLinks(path);
                var relative = Path.GetRelativePath(root, path).Replace('\\', '/');
                if (ownedSourcePaths?.Contains(relative) == true)
                {
                    // Project proof v2 omits only actual compiler files from the inventory hash.
                    // Every other file path/type/byte and every directory must remain identical.
                    foundSources.Add(relative);
                    continue;
                }
                var pathBytes = StrictUtf8.GetBytes("file:" + relative);
                var pathLength = new byte[8];
                System.Buffers.Binary.BinaryPrimitives.WriteInt64BigEndian(pathLength, pathBytes.Length);
                hash.AppendData(pathLength);
                hash.AppendData(pathBytes);
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, useAsync: true);
                using var readMetrics = PhaseMetrics.ObserveRead(PhaseMetrics.ReadCategory.Workspace, stream);
                if (stream.Length > IndexSnapshotValidator.MaximumInputFileBytes)
                    return null;
                total = checked(total + stream.Length);
                if (total > IndexSnapshotValidator.MaximumInputTotalBytes)
                    return null;
                using var content = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                var expectedLength = stream.Length;
                long read = 0;
                var buffer = new byte[65536];
                for (int bytes; (bytes = await stream.ReadAsync(buffer, token)) != 0;)
                {
                    read = checked(read + bytes);
                    if (read > expectedLength)
                        return null;
                    content.AppendData(buffer, 0, bytes);
                }
                if (read != expectedLength || stream.Length != expectedLength)
                    return null;
                hash.AppendData(content.GetHashAndReset());
                RejectLinks(path);
            }
            if (ownedSourcePaths is not null && !foundSources.SetEquals(ownedSourcePaths))
                return null;
            return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or OverflowException or CliFailure)
        {
            return null;
        }
    }

    private sealed record InputText(string AbsolutePath, IndexFile File, string Text, bool HasBom, string EncodingName = "utf8");
    private static StringComparer PathComparer => OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    internal static bool IsGitWorkspace(string root)
    {
        var fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        for (DirectoryInfo? directory = new(fullRoot); directory is not null; directory = directory.Parent)
        {
            if (!Path.Exists(Path.Combine(directory.FullName, ".git")))
                continue;
            if (PathComparer.Equals(Path.TrimEndingDirectorySeparator(directory.FullName), fullRoot))
                return true;
            return !IsGitIgnoredDirectory(fullRoot);
        }
        return false;
    }

    private static bool IsGitIgnoredDirectory(string root)
    {
        var start = new System.Diagnostics.ProcessStartInfo("git")
        {
            WorkingDirectory = root,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        foreach (var argument in new[] { "check-ignore", "-q", "--", "." })
            start.ArgumentList.Add(argument);
        try
        {
            using var git = System.Diagnostics.Process.Start(start);
            if (git is null)
                return true;
            git.StandardInput.Close();
            var output = git.StandardOutput.ReadToEndAsync();
            var error = git.StandardError.ReadToEndAsync();
            if (!git.WaitForExit(5000))
            {
                git.Kill(entireProcessTree: true);
                return true;
            }
            _ = output.Wait(1000);
            _ = error.Wait(1000);
            return git.ExitCode != 1;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return true;
        }
    }

    private static IEnumerable<string> GitPaths(string root, bool ignored, CancellationToken token)
    {
        var start = new System.Diagnostics.ProcessStartInfo("git")
        {
            WorkingDirectory = root,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = StrictUtf8
        };
        start.ArgumentList.Add("ls-files");
        if (ignored)
        {
            start.ArgumentList.Add("--ignored");
            start.ArgumentList.Add("--directory");
        }
        else
            start.ArgumentList.Add("--cached");
        foreach (var argument in new[] { "--others", "--exclude-standard", "--deduplicate", "-z", "--", "." })
            start.ArgumentList.Add(argument);
        using var git = System.Diagnostics.Process.Start(start) ?? throw new CliIndexException("CLI_GIT_INPUT_SCAN_FAILED");
        git.StandardInput.Close();
        using var cancellation = token.Register(() => { if (!git.HasExited) git.Kill(entireProcessTree: true); });
        var errors = git.StandardError.ReadToEndAsync();
        var name = new StringBuilder();
        var count = 0;
        try
        {
            int character;
            while ((character = git.StandardOutput.Read()) >= 0)
            {
                token.ThrowIfCancellationRequested();
                if (character != 0)
                {
                    if (name.Length >= 32768)
                        throw new CliIndexException("CLI_GIT_INPUT_SCAN_FAILED");
                    name.Append((char)character);
                    continue;
                }
                var relative = name.ToString();
                name.Clear();
                if (++count > MaximumWalkEntries)
                    throw CliIndexDiagnostics.Budget("walk-entries", MaximumWalkEntries, count);
                yield return relative;
            }
            git.WaitForExit();
            errors.GetAwaiter().GetResult();
            token.ThrowIfCancellationRequested();
            if (git.ExitCode != 0 || name.Length != 0)
                throw new CliIndexException("CLI_GIT_INPUT_SCAN_FAILED");
        }
        finally
        {
            if (!git.HasExited)
                git.Kill(entireProcessTree: true);
        }
    }

    private static IEnumerable<string> WalkInputs(string root, string indexPath, CancellationToken token, IReadOnlySet<string>? outputs)
    {
        if (IsGitWorkspace(root))
        {
            foreach (var relative in GitPaths(root, ignored: false, token))
            {
                if ((!IsMarkdown(relative) && !IsConfiguration(relative))
                    || relative.Split('/').SkipLast(1).Any(ExcludedDirectories.Contains))
                    continue;
                var path = InsideRoot(root, relative);
                if (File.Exists(path) && !IsIndexOutput(path, indexPath))
                    yield return path;
            }
            yield break;
        }
        var directories = new Stack<string>();
        directories.Push(root);
        var count = 0;
        while (directories.TryPop(out var directory))
        {
            RejectLinks(directory);
            foreach (var path in Directory.EnumerateFileSystemEntries(directory))
            {
                token.ThrowIfCancellationRequested();
                if (++count > MaximumWalkEntries)
                    throw CliIndexDiagnostics.Budget("walk-entries", MaximumWalkEntries, count);
                if (IsIndexOutput(path, indexPath) || outputs?.Contains(path) == true)
                    continue;
                var attributes = File.GetAttributes(path);
                if ((attributes & FileAttributes.Directory) != 0 && (Path.GetFileName(path).StartsWith('.') || ExcludedDirectories.Contains(Path.GetFileName(path))))
                    continue;
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                    throw new CliIndexException("CLI_LINK_INPUT_REJECTED");
                if ((attributes & FileAttributes.Directory) != 0)
                    directories.Push(path);
                else if (IsMarkdown(path) || IsConfiguration(path))
                    yield return path;
            }
        }
    }

    private static bool IsMarkdown(string path) => Path.GetExtension(path).Equals(".md", StringComparison.OrdinalIgnoreCase)
        || Path.GetExtension(path).Equals(".markdown", StringComparison.OrdinalIgnoreCase)
        || Path.GetExtension(path).Equals(".mdx", StringComparison.OrdinalIgnoreCase);
    private static bool IsConfiguration(string path) => Path.GetExtension(path).ToLowerInvariant() is
        ".csproj" or ".fsproj" or ".vbproj" or ".sln" or ".slnx" or ".slnf" or ".props" or ".targets" or ".editorconfig"
        || Path.GetFileName(path).ToLowerInvariant() is "global.json" or "nuget.config" or "packages.lock.json" or ".editorconfig";

    private static async Task<(string Text, string Hash, long Bytes, bool HasBom, string EncodingName)> ReadInput(string path, CancellationToken token)
    {
        RejectLinks(path);
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, useAsync: true);
        using var readMetrics = PhaseMetrics.ObserveRead(PhaseMetrics.ReadCategory.Workspace, stream);
        if (stream.Length > IndexSnapshotValidator.MaximumInputFileBytes)
            throw CliIndexDiagnostics.Budget("file-bytes", IndexSnapshotValidator.MaximumInputFileBytes, stream.Length);
        var bytes = new byte[checked((int)stream.Length)];
        await stream.ReadExactlyAsync(bytes, token);
        if (await stream.ReadAsync(new byte[1], token) != 0)
            throw new CliIndexException("SOURCE_CHANGED_SINCE_STAGING");
        string text;
        try
        {
            text = SourceTextEncoding.Decode(bytes);
        }
        catch (DecoderFallbackException error)
        {
            throw new CliIndexException("CLI_ENCODING_UNSUPPORTED", "Index inputs require UTF-8 or BOM-marked UTF-16 text.", inner: error);
        }
        RejectLinks(path);
        return (text, Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(), bytes.LongLength, text.StartsWith('\uFEFF'),
            bytes.Length >= 2 && bytes[0] == 0xff && bytes[1] == 0xfe ? "utf16le"
                : bytes.Length >= 2 && bytes[0] == 0xfe && bytes[1] == 0xff ? "utf16be" : "utf8");
    }

    private static async Task Verify(InputText input, string root, CancellationToken token)
    {
        var current = await ReadInput(InsideRoot(root, input.AbsolutePath), token);
        if (current.Hash != input.File.ContentHash || current.Bytes != input.File.ByteLength || current.Text != input.Text)
            throw new CliIndexException("SOURCE_CHANGED_SINCE_STAGING");
    }

    private static void VerifyStored(InputText input)
    {
        // A stored body is verified against the retained text itself; its virtual
        // path must never be resolved against the filesystem.
        var bytes = StrictUtf8.GetBytes(input.Text);
        if (Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant() != input.File.ContentHash
            || bytes.LongLength != input.File.ByteLength || input.Text.Length != input.File.Utf16Length)
            throw new CliIndexException("SOURCE_CHANGED_SINCE_STAGING");
    }

    internal static void RequireIndexableMarkdownFacts(MarkdownDocument facts, string relativePath)
    {
        if (!MarkdownIdentityMatcher.HasCompleteSectionStructure(facts))
            throw new CliIndexException("CLI_MARKDOWN_FACTS_INCOMPLETE",
                $"Markdown input '{relativePath}' has {facts.Status} facts, {facts.Coverage.RawPositions} raw positions and {facts.Coverage.DecodedMapping} decoded mapping.");
    }

    private static string InsideRoot(string root, string path) => CliPaths.InRoot(root, path);
    private static void RejectLinks(string path) => CliPaths.RejectLinks(path);

    private static HarnessGraphEnvelope AlignCompilationLocations(HarnessGraphEnvelope graph, IReadOnlyDictionary<string, int> offsets)
    {
        // Roslyn may consume a real UTF-8 BOM, whereas the saved-source reader retains U+FEFF.
        // Only the exact byte-BOM + compilation-text comparison above permits this one-code-unit shift.
        return graph with
        {
            Nodes = Array.AsReadOnly(graph.Nodes.Select(n => n with { Location = Align(n.Location) }).ToArray()),
            SymbolOccurrences = Array.AsReadOnly(graph.SymbolOccurrences.Select(o => o with
            {
                Location = Align(o.Location),
                Declarations = o.Declarations is null ? null
                    : Array.AsReadOnly(o.Declarations.Select(l => Align(l)!).ToArray())
            }).ToArray()),
            Edges = Array.AsReadOnly(graph.Edges.Select(AlignEdge).ToArray())
        };

        HarnessLocation? Align(HarnessLocation? location) => location is { RawSpan: { } span }
            && offsets.TryGetValue(location.SourceId, out var offset) && offset == 1
                ? location with { RawSpan = new(checked(span.Start + 1), span.Length) } : location;
        HarnessEdge AlignEdge(HarnessEdge edge)
        {
            var evidence = Align(edge.Evidence);
            if (evidence == edge.Evidence)
                return edge;
            if (edge.SourceOccurrenceId is null || edge.TargetOccurrenceId is null || evidence?.ContentHash is null)
                throw new CliIndexException("CLI_SOURCE_COORDINATES_INCONSISTENT");
            return edge with
            {
                Evidence = evidence,
                HttpGetDeclaration = edge.HttpGetDeclaration is { TemplateSpan: { } literal } declaration
                    ? declaration with { TemplateSpan = new(checked(literal.Start + 1), literal.Length) } : edge.HttpGetDeclaration,
                Id = HarnessIdentity.EdgeId(Guid.ParseExact(graph.WorkspaceId[3..], "N"),
                edge.SourceOccurrenceId, edge.TargetOccurrenceId, edge.Kind, evidence.SourceId, evidence.ContentHash,
                evidence.RawSpan, edge.Producer)
            };
        }
    }

    private static IReadOnlyList<MarkdownSymbolCandidate> MakeCatalog(HarnessGraphEnvelope graph, SymbolIndex index,
        IReadOnlyList<CollectedEvidence> evidence, IReadOnlyDictionary<string, string> projectPaths)
    {
        var legacy = graph.LegacyReferences.GroupBy(l => l.LegacyId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.ToArray(), StringComparer.Ordinal);
        var occurrences = graph.SymbolOccurrences.ToDictionary(o => o.Id, StringComparer.Ordinal);
        var projects = graph.Variants.ToDictionary(v => v.Id, v => projectPaths[v.ProjectId], StringComparer.Ordinal);
        var types = index.Types.ToDictionary(t => t.Id, StringComparer.Ordinal);
        var namespaces = index.Namespaces.ToDictionary(n => n.Id, n => n.Name, StringComparer.Ordinal);
        var externalIds = graph.Nodes.Where(n => n.Kind == HarnessNodeKind.ExternalSymbol)
            .Select(n => n.Id).ToHashSet(StringComparer.Ordinal);
        var workspaceUuid = Guid.ParseExact(graph.WorkspaceId[3..], "N");
        var result = new List<MarkdownSymbolCandidate>();
        foreach (var type in index.Types)
            Add(type.Id, type.FullName, type.Name, type.DocumentationId, type.NamespaceId is { } ns ? namespaces.GetValueOrDefault(ns) : null);
        foreach (var member in index.Members)
        {
            var type = types[member.TypeId];
            Add(member.Id, type.FullName + "." + member.Name, member.Name, member.DocumentationId,
                type.NamespaceId is { } ns ? namespaces.GetValueOrDefault(ns) : null);
        }
        foreach (var symbol in evidence.Where(e => e.TargetIsExternal && e.TargetSymbol is not null).Select(e => e.TargetSymbol!).Distinct())
        {
            var typeName = symbol.TypeName.StartsWith("global::", StringComparison.Ordinal) ? symbol.TypeName[8..] : symbol.TypeName;
            var shortName = typeName.Split('.').Last().Split('<')[0];
            // A member call also creates a proven type node, even without its own occurrence/legacy row.
            var typeId = HarnessIdentity.ExternalSymbolId(workspaceUuid,
                symbol.AssemblyIdentity, "type", symbol.TypeCanonicalSignature);
            if (externalIds.Contains(typeId)
                && !(legacy.GetValueOrDefault(symbol.LegacyTypeId)?.Length > 0))
                result.Add(new(typeId, typeName, shortName,
                    symbol.TypeCanonicalSignature.StartsWith("doc:", StringComparison.Ordinal) ? symbol.TypeCanonicalSignature[4..] : null));
            Add(symbol.LegacyTypeId, typeName, shortName,
                symbol.TypeCanonicalSignature.StartsWith("doc:", StringComparison.Ordinal) ? symbol.TypeCanonicalSignature[4..] : null, null);
            if (symbol.LegacyMemberId is { } member)
            {
                // HarnessSignatureOf keeps the real documentation ID as its first field.
                var documentationId = symbol.CanonicalSignature.Split('|', 2)[0];
                Add(member, typeName + "." + symbol.Name, symbol.Name,
                    documentationId.Length > 2 && documentationId[1] == ':' ? documentationId : null, null);
            }
        }
        return Array.AsReadOnly(result.Distinct().ToArray());

        void Add(string oldId, string fullName, string shortName, string? documentationId, string? ns)
        {
            foreach (var reference in legacy.GetValueOrDefault(oldId) ?? [])
            {
                if (reference.OccurrenceId is null)
                    continue;
                var occurrence = occurrences[reference.OccurrenceId];
                var locations = occurrence.Declarations ?? (occurrence.Location is { } primary ? [primary] : []);
                if (locations.Count == 0)
                    result.Add(new(reference.NodeId, fullName, shortName, documentationId,
                    projects[occurrence.VariantId], ns, occurrence.VariantId));
                else
                    foreach (var location in locations)
                        result.Add(new(reference.NodeId, fullName, shortName, documentationId,
                            projects[occurrence.VariantId], ns, occurrence.VariantId, location.SourceId));
            }
        }
    }

    private static IReadOnlyDictionary<string, string> CodeAliases(string documentDirectory, IEnumerable<InputText> sources)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var input in sources)
        {
            // The shared link target is relative to this document, not implicitly to workspace root.
            var local = Path.GetRelativePath(documentDirectory, input.AbsolutePath).Replace('\\', '/');
            Add(local);
            if (!local.StartsWith("../", StringComparison.Ordinal))
                Add("./" + local);
            void Add(string alias)
            {
                if (result.TryGetValue(alias, out var old) && old != input.File.SourceId)
                    throw new CliIndexException("CLI_CODE_ALIAS_AMBIGUOUS");
                result[alias] = input.File.SourceId;
            }
        }
        return result;
    }

    private readonly record struct SearchSymbol(bool Test, bool Contract, bool Public, string Signature);

    private static IReadOnlyList<IndexSearchText> MakeSearch(HarnessGraphEnvelope graph,
        IReadOnlyDictionary<string, InputText> manifest, IEnumerable<MarkdownGraphProjection> markdown,
        IReadOnlyDictionary<string, SearchSymbol> classification)
    {
        var filePaths = manifest.Values.ToDictionary(i => i.File.SourceId, i => i.File.RelativePath, StringComparer.Ordinal);
        var locations = graph.SymbolOccurrences.GroupBy(o => o.LogicalSymbolId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.SelectMany(o => o.Declarations ?? (o.Location is { } l ? [l] : []))
                .Select(l => filePaths[l.SourceId]).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).FirstOrDefault(), StringComparer.Ordinal);
        var fields = markdown.SelectMany(m => m.SearchFields).GroupBy(s => s.NodeId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.ToArray(), StringComparer.Ordinal);
        var result = new List<IndexSearchText>();
        foreach (var node in graph.Nodes)
        {
            var selected = fields.GetValueOrDefault(node.Id) ?? [];
            var heading = string.Join("\n", selected.Where(f => f.Kind == "heading").Select(f => f.Content.Text ?? "").Distinct());
            var body = string.Join("\n", selected.Where(f => f.Kind != "heading").Select(f => f.Content.Text ?? "").Distinct());
            var path = node.Location is { } location ? filePaths[location.SourceId] : locations.GetValueOrDefault(node.Id) ?? "";
            var flags = classification.GetValueOrDefault(node.Id);
            result.Add(new(node.Id, node.Name, flags.Signature ?? node.Signature ?? "", heading, body, path)
            { IsTest = flags.Test, IsInterface = flags.Contract, IsPublic = flags.Public });
        }
        // Reject over-large selected text instead of silently truncating a searchable document.
        if (result.Any(r => new[] { r.Name, r.Signature, r.Heading, r.Body, r.Path }.Any(s => s.Length > IndexSnapshotValidator.MaximumSearchFieldUtf16))
            || result.Sum(r => (long)r.Name.Length + r.Signature.Length + r.Heading.Length + r.Body.Length + r.Path.Length)
                > IndexSnapshotValidator.MaximumSearchTextUtf16)
            throw new CliIndexException("CLI_SEARCH_BUDGET_EXCEEDED");
        return Array.AsReadOnly(result.ToArray());
    }
}
