namespace SharpDeps.Cli;

using SharpDeps.Analysis.Core.Diagnostics;

using System.Security.Cryptography;
using System.Collections.Concurrent;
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

public sealed record CliIndexOptions(string Root, string Target, string IndexPath, Guid WorkspaceUuid,
    string Configuration = "Debug", string? Platform = null, IReadOnlyList<string>? ProjectPaths = null,
    string? TargetFramework = null, int TimeoutSeconds = CliIndexOptions.DefaultTimeoutSeconds, bool AllowSemanticReuse = false)
{
    internal SyncPlan? Plan { get; init; }
    internal bool RecheckContentHashes { get; init; }
    internal string? MetricsDirectory { get; init; }
    internal string? FilterSdkDirectory { get; init; }
    internal const int DefaultTimeoutSeconds = 1800;
    internal const int MaximumTimeoutSeconds = 3600;
}
public sealed record CliIndexBuild(IndexSnapshot Snapshot, Action VerifySelection)
{
    internal CoordinatorResult Result() => new(Snapshot.Graph.WorkspaceId, Snapshot.Graph.SnapshotId,
        Snapshot.Graph.Generation, Snapshot.Graph.Coverage.ToString(), SyncMode, IndexFileKinds.TrackedCount(Snapshot.Files),
        Snapshot.TotalNodes, Snapshot.TotalEdges);

    internal string SyncMode { get; init; } = "tier2-full";
    internal string[] ChangedPaths { get; init; } = [];
    internal void Publish(IndexWriter writer, CancellationToken token, Action? guard = null)
    {
        void Verify()
        {
            guard?.Invoke();
            VerifySelection();
            guard?.Invoke();
        }
        if (SyncMode == "noop")
            Verify();
        else if (SyncMode == "tier2-full")
            writer.WriteFull(Snapshot, token, Verify);
        else
            writer.ApplyDelta(new(Snapshot, ChangedPaths) { Previous = PreviousSnapshot }, token, Verify);
    }
    internal Action? AdoptCommittedState { get; init; }
    internal Action? DiscardPreparedState { get; init; }
    internal IndexSnapshot? PreviousSnapshot { get; init; }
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

public static partial class CliIndexer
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

    internal static async Task<CliIndexBuild> BuildForPublicationAsync(CliIndexOptions options, IndexSnapshot? previous,
        CancellationToken token, Action<int, int>? afterPartialExtraction, Func<Guid>? allocateIdentity = null,
        MarkdownPreparedCache.Candidate? preparedCache = null, CliSemanticSession? session = null,
        IndexReader? markdownReader = null)
    {
        var stage = "selection";
        string? completed = null;
        try
        {
            return await BuildCoreAsync(options, previous, token, afterPartialExtraction, allocateIdentity,
                preparedCache, session, markdownReader, next => { completed = stage; stage = next; });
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
        MarkdownPreparedCache.Candidate? preparedCache,
        CliSemanticSession? session, IndexReader? markdownReader, Action<string> enterStage)
    {
        using var buildMetrics = PhaseMetrics.Measure("index.build");
        ArgumentNullException.ThrowIfNull(options);
        var root = CliPaths.Root(options.Root);
        if (options.TimeoutSeconds is < 0 or > CliIndexOptions.MaximumTimeoutSeconds
            || string.IsNullOrWhiteSpace(options.Configuration))
            throw new CliIndexException("CLI_INVALID_INDEX_OPTIONS");
        var workspaceId = HarnessIdentity.WorkspaceId(options.WorkspaceUuid);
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
        enterStage("input-scan");
        var manifest = new Dictionary<string, InputText>(StringComparer.OrdinalIgnoreCase);
        var referenceFiles = new Dictionary<string, (IndexFile File, Guid ModuleVersion)>(PathComparer);
        var packageInputs = new HashSet<string>(PathComparer);
        string? trackedKey = null;
        var packageBatches = new List<CliPackageSource.ProjectBatch>();
        var stagedPackages = false;
        long inputBytes = 0;

        var adapter = new LithoSharpMarkdownAdapter();
        var coldDocuments = new Dictionary<string, MarkdownPreparedInput>(StringComparer.Ordinal);
        Dictionary<string, (IndexDocumentIdentity Identity, MarkdownGraphProjection Projection, MarkdownPreparedInput Prepared)>? projected = null;
        System.Runtime.ExceptionServices.ExceptionDispatchInfo? markdownFailure = null;
        var prepareCalls = 0;
        var preparedCacheHits = 0;
        if (markdownReader is not null)
        {
            var offeredPlan = options.Plan!;
            var changed = offeredPlan.Changed.ToHashSet(StringComparer.Ordinal);
            var queries = new HashSet<string>(StringComparer.Ordinal);
            var links = new List<string>();
            var explicitSymbols = false;
            foreach (var path in offeredPlan.Inputs)
            {
                if (!IsMarkdown(path) || !changed.Contains(Path.GetRelativePath(root, path).Replace('\\', '/')))
                    continue;
                var input = await Capture(path, "markdown");
                enterStage("markdown-extraction");
                var prepared = PrepareInput(input, checked(offeredPlan.Generation + 1));
                coldDocuments.Add(input.File.SourceId, prepared);
                explicitSymbols |= prepared.Attributes.Any(a => a.Key == "sharpdeps.symbols");
                queries.UnionWith(MarkdownSymbolResolver.LookupNames(prepared, token));
                links.AddRange(prepared.Facts.Links.Select(l => l.Target).OfType<string>());
            }
            previous = explicitSymbols ? markdownReader.ForUpdate(true, token)
                : markdownReader.ForMarkdown(queries, links, changed, token);
            if (previous.Graph.Generation != offeredPlan.Generation)
                throw new CliIndexException("SOURCE_CHANGED_SINCE_STAGING");
        }
        if (previous is not null)
        {
            if (previous.DeferredCodeEdges is null) IndexSnapshotValidator.Validate(previous, token);
            if (previous.Graph.WorkspaceId != workspaceId)
                throw new CliIndexException("CLI_WORKSPACE_MISMATCH");
        }
        var generation = previous is null ? 1 : checked(previous.Graph.Generation + 1);
        var plan = !options.AllowSemanticReuse || previous is null ? null
            : options.Plan is { } offered && offered.Generation == previous.Graph.Generation ? offered
            : IncrementalSyncPlanner.Scan(options, previous.Files, previous.Graph.Generation,
                previous.OptionsHash, previous.ExternalInputs, token);
        if (plan is { Rebuild: false, Changed.Length: 0 })
            return new(previous!, () => { }) { SyncMode = "noop" };
        var markdownOnly = plan?.MarkdownOnly == true;
        var syncMode = markdownOnly ? "markdown-delta" : "tier2-full";
        var deltaPaths = (plan?.Changed ?? []).ToHashSet(StringComparer.Ordinal);
        var optionsHash = markdownOnly ? previous!.OptionsHash : IncrementalSyncPlanner.OptionsHash(options, root, target);
        IReadOnlyList<IndexProject> recipes = markdownOnly ? previous!.Projects : [];
        IReadOnlyDictionary<string, long> external = markdownOnly ? previous!.ExternalInputs : new Dictionary<string, long>();
        var semanticTarget = target;
        var isFilter = SolutionFilterTarget.IsFilter(target);
        if (isFilter && !markdownOnly)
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
        var scoped = selectedPaths.Count != 0;
        Dictionary<string, SearchSymbol> classification;
        HarnessGraphEnvelope graph;
        IReadOnlyList<MarkdownSymbolCandidate> catalogSymbols;
        Dictionary<string, int> diagnostics;
        IndexSnapshot? contentUpdate = null;
        SourceEdits? editProofs = null;
        var savedSearch = new Dictionary<string, IndexSearchText>();
        var retainedDocuments = new List<IndexDocumentIdentity>();
        var directories = new Dictionary<string, long>(PathComparer);
        if (markdownOnly)
        {
            var saved = previous!;
            foreach (var file in saved.Files.Where(f => !f.Deleted && !deltaPaths.Contains(f.RelativePath)))
            {
                var path = file.IsStored ? file.RelativePath : Path.Combine(root, file.RelativePath);
                manifest.Add(file.RelativePath, new(path, file, "", false));
                ReserveBytes(file.ByteLength);
            }
            foreach (var path in plan!.Inputs.Where(CliIndexer.IsMarkdown))
                if (deltaPaths.Contains(Path.GetRelativePath(root, path).Replace('\\', '/')))
                    await Capture(path, "markdown");
            var removedSources = saved.Files.Where(f => deltaPaths.Contains(f.RelativePath)).Select(f => f.SourceId).ToHashSet();
            graph = SemanticGraph(saved.Graph, snapshotId, generation, removedSources);
            if (saved.Partition?.Retained.Count > 0) graph = graph with { Markdown = saved.Graph.Markdown };
            retainedDocuments.AddRange(saved.Documents.Where(d => !deltaPaths.Contains(d.RelativePath)));
            savedSearch = saved.SearchText.Where(s => !deltaPaths.Contains(s.Path)).ToDictionary(s => s.NodeId);
            classification = [];
            catalogSymbols = saved.Catalog.Select(s => new MarkdownSymbolCandidate(s.NodeId, s.FullName,
                s.ShortName, s.DocumentationId, s.Project, s.Namespace, s.VariantId, s.SourceId)).ToArray();
            diagnostics = (graph.Diagnostics ?? []).ToDictionary(d => d.Code, d => d.Count, StringComparer.Ordinal);
            diagnostics["cli.semanticGraphReused"] = 1;
        }
        else
            (classification, graph, catalogSymbols, diagnostics) = await AnalyzeCodeAsync();

        if (contentUpdate != null)
            return PreparePublication(contentUpdate);

        async Task<(Dictionary<string, SearchSymbol>, HarnessGraphEnvelope,
            IReadOnlyList<MarkdownSymbolCandidate>, Dictionary<string, int>)> AnalyzeCodeAsync()
        {
            Dictionary<string, SearchSymbol> classification;
            HarnessGraphEnvelope graph;
            IReadOnlyList<MarkdownSymbolCandidate> catalogSymbols;
            Dictionary<string, int> diagnostics;
            IReadOnlyList<ProjectVariantSelection>? selections = null;
            if (selectedPaths.Count == 0 && !string.IsNullOrWhiteSpace(options.TargetFramework))
            {
                string[] requested = target.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase) ? [target] : [];
                var loaderRoot = Path.GetDirectoryName(target)!;
                selections = requested.Select(path => new ProjectVariantSelection(
                    Identity.ProjectLogicalId(Identity.WorkspaceRootId(loaderRoot), Path.GetRelativePath(loaderRoot, path)),
                    options.TargetFramework!)).ToArray();
            }
            var loadOptions = new SemanticLoadOptions(semanticTarget, options.Configuration, options.Platform,
                options.TimeoutSeconds, selections)
            {
                SelectedProjectPaths = selectedPaths,
                SelectedTargetFramework = options.TargetFramework
            };
            var cached = new Dictionary<string, CliProjectReuse.Cached>();
            var savedGeneratedBodies = new Lazy<Dictionary<string, string>>(() =>
            {
                var generated = previous!.StoredGeneratedBodies.ToDictionary(body => body.SourceId);
                return previous.Files.Where(f => f.Kind == IndexFileKinds.GeneratedSource)
                    .GroupBy(f => f.ContentHash).ToDictionary(g => g.Key, g => generated[g.First().SourceId].Body);
            });
            GeneratedSourceDocumentInfo RestoreGenerated(GeneratedSourceDocumentInfo document)
                => document with { Text = savedGeneratedBodies.Value[document.ContentHash] };
            SemanticLoadResult? warmed = null;
            Dictionary<string,byte[]>? apiHashes = null;
            if (plan is { Rebuild: false } && previous is { Projects.Count: > 0 }
                && !scoped)
            {
                using var local = session is null ? new ProjectBuildRecipeCache() : null;
                var cache = session?.Acquire(previous.Graph.Generation) ?? local!;
                try
                {
                    var headers = CliProjectReuse.ReadHeaders(previous, root, token).ToDictionary(c => c.Recipe.Variant.VariantKey);
                    var changed = plan.Changed.Where(p => !IsMarkdown(p) && !IsJavaScript(p)).Select(p => InsideRoot(root, p)).ToHashSet(PathComparer);
                    var extraction = Task.Run(() => CliProjectReuse.Read(previous, token), token);
                    if (plan.Changed is [var path] && IsRazor(path) &&
                        TryReuseRazorMarkup(previous, await Capture(InsideRoot(root, path), "razor"), await extraction,
                            savedGeneratedBodies.Value))
                        changed.Clear();
                    var original = plan.Changed is [var touched] ? previous.Files.FirstOrDefault(f => f.RelativePath == touched) : null;
                    var changes = new ProjectBuildRecipeCache.Changes(changed,
                        headers.ToDictionary(entry => entry.Key, entry => entry.Value.ApiHash), SavedGenerated, EvidenceOwners,
                        async key => (await extraction)[key].Extraction.Symbols.Members.Select(m => m.Name).ToHashSet(StringComparer.Ordinal),
                        key => headers[key].Operations,
                        original is { Kind: "source", Deleted: false, Utf16Length: { } length } ? (length, original.ContentHash) : null);
                    var compilation = cache.CompileAsync(headers.Values.Select(c => c.Recipe).ToArray(), loadOptions, token, changes);
                    await Task.WhenAll(extraction, compilation);
                    cached = await extraction;
                    var compiled = await compilation;
                    async Task<string[]> EvidenceOwners(IReadOnlySet<string> refreshed)
                    {
                        if (changed.Count == 0) return [];
                        var saved = await extraction;
                        var sources = previous.Files.Where(f => plan.Changed.Contains(f.RelativePath, StringComparer.Ordinal))
                            .Select(f => f.SourceId).ToHashSet(StringComparer.Ordinal);
                        return saved.Where(pair => !refreshed.Contains(pair.Key) &&
                            pair.Value.Extraction.Evidence.Any(e => sources.Contains(e.Evidence.DocumentId) ||
                                e.Evidence.Origin == "generatedSource" && refreshed.Contains(e.SourceVariantId)))
                            .Select(pair => pair.Key).ToArray();
                    }
                    GeneratedSourceDocumentInfo[] SavedGenerated(string key)
                    {
                        return headers[key].Generated.Select(RestoreGenerated).ToArray();
                    }
                    if (changed.Count == 0) session?.Clear();
                    warmed = compiled.Loaded;
                    apiHashes = compiled.ApiHashes;
                    syncMode = compiled.Cascade ? "tier1b-cascade" : "tier1a-local";
                }
                catch (Exception error) when (error is not (OperationCanceledException or OutOfMemoryException or CliFailure))
                {
                    cached.Clear();
                    session?.Clear();
                    PhaseMetrics.Decision("sync.recipe", "unusable");
                }
            }
            if (warmed is null)
            {
                session?.Clear();
                if (!SemanticEnvironment.TryRegister(Path.GetDirectoryName(semanticTarget)!, out var registrationFailure))
                    throw new CliIndexException("CLI_TARGET_SDK_UNAVAILABLE", registrationFailure ?? "No target MSBuild SDK is available.");
            }
            var canCompile = warmed is null && !scoped && options.TargetFramework is null && SemanticEnvironment.SupportsThreadedBuild;
            using var localCompiler = canCompile && session == null ? new ProjectBuildRecipeCache() : null;
            var compiler = canCompile ? session?.Acquire(previous?.Graph.Generation ?? 0) ?? localCompiler : null;
            compiler?.PrepareSdk(token);
            var gitWorkspace = warmed == null && IsGitWorkspace(root);
            using var prepared = warmed is null && !gitWorkspace && !scoped
                ? CliOutputDirectories.TryPrepare(root, semanticTarget, options, token) : null;
            HashSet<string>? outputs = null;
            if (warmed is null && (!gitWorkspace || scoped))
            {
                var evaluation = CliOutputDirectories.Evaluate(root, semanticTarget, selectedPaths, options, token, prepared);
                outputs = evaluation.Paths;
                foreach (var import in evaluation.Imports)
                    await Capture(import, "configuration");
            }
            trackedKey = plan?.TrackedKey;
            string[] paths;
            if (plan == null && gitWorkspace && !scoped)
            {
                var inventory = GitInventory(root, token);
                paths = ResolveGit(root, options.IndexPath, inventory.Paths, token).ToArray();
                trackedKey = inventory.TrackedKey;
            }
            else paths = plan?.Inputs ?? WalkInputs(root, options.IndexPath, token, outputs,
                warmed is null ? gitWorkspace : null).ToArray();
            var selected = paths.Where(path => (!scoped || IsMarkdown(path) || IsJavaScript(path)) &&
                (outputs == null || !outputs.Any(output => path.StartsWith(output + Path.DirectorySeparatorChar,
                    OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))));
            if (warmed != null)
                selected = selected.Concat(previous!.Files.Where(f => f.Kind == "configuration" && !f.Deleted)
                    .Select(f => Path.Combine(root, f.RelativePath)));
            var pending = selected.Select(Path.GetFullPath).Distinct(PathComparer).ToArray();
            var capturedFiles = new InputText?[pending.Length];
            var readOptions = new ParallelOptions { MaxDegreeOfParallelism = Math.Min(Environment.ProcessorCount, 4), CancellationToken = token };
            await Parallel.ForEachAsync(Enumerable.Range(0, pending.Length), readOptions, async (index, cancellation) =>
            {
                var path = InsideRoot(root, pending[index]);
                var relative = Path.GetRelativePath(root, path).Replace('\\', '/');
                if (manifest.TryGetValue(relative, out var existing))
                {
                    if (!PathComparer.Equals(path, existing.AbsolutePath)) throw new CliIndexException("CLI_PATH_ALIAS");
                    return;
                }
                var kind = IsMarkdown(path) ? "markdown" : IsRazor(path) ? "razor" : IsJavaScript(relative) ? "javascript" : "configuration";
                capturedFiles[index] = await CaptureNew(path, relative, kind, cancellation);
            });
            foreach (var captured in capturedFiles)
                if (captured != null && !manifest.TryAdd(captured.File.RelativePath, captured))
                    throw new CliIndexException("CLI_PATH_ALIAS");
            await Capture(target, "configuration");
            foreach (var path in selectedPaths)
                await Capture(path, "configuration");
            enterStage("semantic-load");
            var loading = warmed is null ? SemanticLoader.LoadCandidateAsync(loadOptions, token, prepared, compiler) : null;
            if (loading is not null)
            {
                try
                {
                    var markdownInputs = manifest.Values.Where(i => i.File.Kind == "markdown")
                        .OrderBy(i => i.File.RelativePath, StringComparer.Ordinal).ToArray();
                    foreach (var input in markdownInputs)
                        coldDocuments.Add(input.File.SourceId, PrepareInput(input, generation));
                    if (compiler != null && previous is null && allocateIdentity is null && markdownInputs.Length > 0)
                    {
                        await Task.WhenAny(loading, compiler.CompilationReady);
                        projected = new(StringComparer.Ordinal);
                        foreach (var input in markdownInputs)
                        {
                            var parsed = coldDocuments[input.File.SourceId];
                            if (MarkdownIdentityMatcher.HasCompleteSectionStructure(parsed.Facts))
                                projected.Add(input.File.SourceId, ProjectDocument(input, parsed, Guid.NewGuid(), null));
                        }
                    }
                }
                catch (Exception error) when (error is not OutOfMemoryException)
                {
                    markdownFailure = System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error);
                }
            }
            using var coldLoad = loading is null ? null : await loading;
            var loaded = warmed ?? coldLoad!.Result;
            var reused = cached.Keys.Except(loaded.Compilations.Keys).ToHashSet(StringComparer.Ordinal);
            if (reused.Count != 0)
            {
                loaded = loaded with
                {
                    Report = loaded.Report with
                    {
                        Variants = loaded.Report.Variants.Concat(reused.Select(k => cached[k].Recipe.Variant))
                            .OrderBy(v => v.ProjectName, StringComparer.Ordinal).ToArray()
                    },
                    GeneratedDocuments = loaded.GeneratedDocuments.Concat(reused.SelectMany(k => cached[k].Generated)
                        .Select(RestoreGenerated)).ToArray()
                };
            }
            var selectedVariants = loaded.Report.Variants.Where(v => selectedPaths.Count == 0
                    || selectedPaths.Contains(Path.GetFullPath(v.ProjectPath)))
                .Where(v => options.TargetFramework is null || v.TargetFramework == options.TargetFramework).ToArray();
            var required = selectedPaths.Count == 0 ? selectedVariants : loaded.Report.Variants;
            var variants = isFilter && options.ProjectPaths is not { Count: > 0 } ? required : selectedVariants;
            var failed = required.FirstOrDefault(v => v.LoadState != "loaded" || !v.CompilationObtained
                || !loaded.Compilations.ContainsKey(v.VariantKey) && !reused.Contains(v.VariantKey) || string.IsNullOrWhiteSpace(v.TargetFramework)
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
            foreach (var variant in variants)
            {
                var variantDocuments = generatedByVariant.GetValueOrDefault(variant.VariantKey) ?? [];
                if (variantDocuments.Length != variant.GeneratedDocumentCount)
                    throw new CliIndexException("CLI_GENERATED_CONTENT_UNAVAILABLE",
                        $"The generated documents of '{variant.ProjectName}' could not all be retained.");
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
            var inputs = variants.Where(v => !reused.Contains(v.VariantKey)).Select(v => new SymbolIndexInput(v.VariantKey, v.ProjectName,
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
                        || part.Equals(".sharpdeps", StringComparison.OrdinalIgnoreCase)))
                    throw new CliIndexException("CLI_REFERENCE_INPUT_UNSUPPORTED",
                        "A workspace PE reference inside an excluded output or private subtree cannot be verified before evaluation.");
                await CaptureReference(reference, full);
            }
            var documents = new SourceDocumentRegistry(Identity.WorkspaceRootId(root), root, workspaceId);
            foreach (var input in manifest.Values.Where(i => i.File.Kind == "razor").ToArray())
            {
                var razor = documents.Register(input.AbsolutePath);
                manifest[input.File.RelativePath] = input with { File = input.File with { SourceId = razor.Id } };
            }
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
            var packagePaths = new Dictionary<string, CliPackageSource.RestorePaths>();
            var packageSources = new Dictionary<string, List<CliProjectReuse.PackageInput>>();
            var packageInfoByDocumentId = new Dictionary<string, CliPackageSource.Binding>(StringComparer.Ordinal);
            try
            {
                foreach (var variant in variants)
                {
                    var project = projects.Single(p => p.Key == variant.VariantKey);
                    var stableVariant = HarnessIdentity.VariantId(options.WorkspaceUuid, project.ProjectId,
                        project.TargetFramework, project.Configuration, project.Platform, project.RuntimeIdentifier);
                    var key = variant.VariantKey;
                    var batch = new CliPackageSource.ProjectBatch(variant.ProjectPath, variant.TargetFramework!,
                        options.Configuration, options.Platform, cached.GetValueOrDefault(key)?.RestorePaths);
                    var sources = packageSources[key] = [];
                    if (reused.Contains(key))
                    {
                        foreach (var source in cached[key].Packages)
                        {
                            var body = previous!.StoredPackageBodies.Single(b => b.SourceId == source.SourceId);
                            batch.Add(source.Path, body.Body[source.Offset..], source, Register);
                        }
                    }
                    else
                    {
                        foreach (var tree in loaded.Compilations[key].SyntaxTrees)
                        {
                            if (documents.IsGeneratedTree(key, tree) || string.IsNullOrWhiteSpace(tree.FilePath))
                                continue;
                            var relative = Path.GetRelativePath(root, tree.FilePath);
                            if (relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
                                || Path.IsPathRooted(relative))
                                batch.Add(tree.FilePath, tree.GetText(token).ToString(), null, Register);
                        }
                    }

                    if (batch.HasFiles)
                        packageBatches.Add(batch);

                    void Register(string path, CliPackageSource.Binding info, CliProjectReuse.PackageInput? saved)
                    {
                        var document = documents.RegisterPackage(variant.VariantKey, project.Name, stableVariant,
                            info.PackageId, info.Version, info.RelativePath, path, info.ContentHash, info.ByteLength);
                        packageInfoByDocumentId[document.Id] = info;
                        packagePaths[key] = batch.Paths!;
                        var currentSource = new CliProjectReuse.PackageInput(path, document.Id, info.EvidenceHash, info.CompilationOffset);
                        sources.Add(currentSource);
                        if (saved is not null)
                        {
                            var file = previous!.Files.Single(f => f.SourceId == saved.SourceId);
                            if (saved != currentSource || file.RelativePath != document.RelativePath || file.ContentHash != info.ContentHash)
                                throw new CliIndexException("SOURCE_CHANGED_SINCE_STAGING");
                            manifest.Add(file.RelativePath, new(file.RelativePath, file, info.Text, false));
                            ReserveBytes(file.ByteLength);
                        }
                    }
                }
                using (PhaseMetrics.Measure("package.bind"))
                    CliPackageSource.Run(packageBatches, token, verify: false);
                foreach (var batch in packageBatches)
                {
                    packageInputs.UnionWith(batch.Inputs);
                    batch.Register();
                }
            }
            catch (PackageDocumentRegistrationException error)
            {
                throw new CliIndexException(error.Code, error.Message);
            }
            var sourceOffsets = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var key in reused)
            {
                foreach (var path in cached[key].Recipe.Sources)
                {
                    if (packageSources[key].Any(p => PathComparer.Equals(p.Path, path))) continue;
                    var captured = await Capture(path, "source");
                    var registered = documents.RegisterCaptured(captured.AbsolutePath, captured.File.ContentHash, captured.File.ByteLength);
                    sourceOffsets[registered.Id] = captured.HasBom ? 1 : 0;
                    manifest[captured.File.RelativePath] = captured with
                    { File = captured.File with { SourceId = registered.Id, Kind = "source" } };
                }
                foreach (var pair in generatedInfoByDocumentId.Where(p => p.Value.VariantKey == key))
                {
                    var file = previous!.Files.First(f => f.SourceId == pair.Key);
                    if (file.ContentHash != pair.Value.ContentHash)
                        file = file with { ContentHash = pair.Value.ContentHash, ByteLength = pair.Value.ByteLength,
                            Utf16Length = pair.Value.Text!.Length };
                    manifest[file.RelativePath] = new(file.RelativePath, file, pair.Value.Text!, false);
                    ReserveBytes(file.ByteLength);
                }
            }
            var sourceDirectories = new HashSet<string>(StringComparer.Ordinal);
            foreach (var input in inputs)
            {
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
                            ReserveBytes(info.ByteLength);
                        }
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
                            ReserveBytes(info.ByteLength);
                        }
                        continue;
                    }
                    if (string.IsNullOrWhiteSpace(tree.FilePath))
                        throw new CliIndexException("CLI_GENERATED_INPUT_UNSUPPORTED");
                    var source = CliPaths.Input(root, tree.FilePath, sourceDirectories);
                    if (!source.Exists)
                        throw new CliIndexException("CLI_GENERATED_INPUT_UNSUPPORTED",
                        "Every syntax input must be a verifiable physical file inside the selected root.");
                    var captured = await CaptureInput(source.FullName, "source");
                    var compilationText = tree.GetText(token).ToString();
                    var offset = compilationText == captured.Text ? 0
                        : captured.HasBom && compilationText == captured.Text[1..] ? 1 : -1;
                    if (offset < 0)
                        throw new CliIndexException("SOURCE_CHANGED_SINCE_STAGING", "Compilation text differs from the selected live input.");
                    var registered = documents.RegisterCaptured(captured.AbsolutePath, captured.File.ContentHash, captured.File.ByteLength);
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
                }
            }
            foreach (var directory in sourceDirectories) CliPaths.RejectLink(directory);
            var symbolParts = new ConcurrentDictionary<string, CliProjectReuse.Symbols>(StringComparer.Ordinal);
            var extractions = new ConcurrentDictionary<string, CliProjectReuse.Extraction>(StringComparer.Ordinal);
            foreach (var key in reused)
            {
                symbolParts[key] = cached[key].Extraction.Symbols;
                extractions[key] = cached[key].Extraction;
            }
            var rebind = new HashSet<string>();
            if (syncMode == "tier1b-cascade" && plan?.Changed is [var modified] && previous != null
                && previous.Files.SingleOrDefault(f => f.RelativePath == modified) is { Kind: "source", Utf16Length: { } size } priorSource
                && inputs.Where(i => cached[i.VariantId].Recipe.Sources.Contains(manifest[modified].AbsolutePath, PathComparer)).ToArray() is [var owner]
                && owner.Compilation.SyntaxTrees.SingleOrDefault(t => PathComparer.Equals(t.FilePath, manifest[modified].AbsolutePath)) is { } memberTree
                && OptionalParameterEdit.Find(memberTree, size, priorSource.ContentHash, token, constructors: true) is { } parameter
                && parameter.Verify(owner.Compilation.GetSemanticModel(memberTree), cached[owner.VariantId].ApiHash, token) is { } method
                && parameter.CanReuseCalls(owner.Compilation.GetSemanticModel(memberTree), method, token))
            {
                foreach (var input in inputs.Where(i => i != owner))
                {
                    var saved = cached[input.VariantId];
                    if (saved.Recipe.Variant.ErrorDiagnosticCount == 0 && saved.Generated.Length == 0 && saved.Extraction.Operations != null
                        && saved.Packages.Length == 0 && variants.Any(v => v.VariantKey == input.VariantId &&
                            v.ErrorDiagnosticCount == 0 && v.GeneratedDocumentCount == 0))
                        rebind.Add(input.VariantId);
                }
            }
            var work = inputs.OrderByDescending(input => input.Compilation.SyntaxTrees.Sum(t => (long)t.Length)).ToArray();
            await Parallel.ForEachAsync(work, token, (input, cancellation) =>
            {
                using var symbolMetrics = PhaseMetrics.Measure("collector.symbol-index");
                symbolParts[input.VariantId] = rebind.Contains(input.VariantId) ? cached[input.VariantId].Extraction.Symbols
                    : CliProjectReuse.CaptureSymbols(SymbolIndexBuilder.Build(documents, [input], cancellation));
                return ValueTask.CompletedTask;
            });
            var symbols = CliProjectReuse.CombineSymbols(symbolParts.Values, documents, variants.Count);
            var resolver = new SymbolResolver(loaded.DefiningVariantByAssembly)
            {
                ErrorFreeVariants = variants.Where(v => v.ErrorDiagnosticCount == 0).Select(v => v.VariantKey).ToHashSet(StringComparer.Ordinal),
                IndexedVariants = variants.Select(v => v.VariantKey).ToHashSet(StringComparer.Ordinal)
            };
            var localSourceEdit = syncMode == "tier1a-local" && plan != null &&
                plan.Changed.All(path => manifest.TryGetValue(path, out var current) && current.File.Kind == "source");
            var savedOperations = localSourceEdit && inputs.Length == 1
                ? cached[inputs[0].VariantId].Extraction : null;
            var priorHashes = savedOperations?.Operations == null && rebind.Count == 0 ? null :
                previous!.Files.Where(f => !f.Deleted).ToDictionary(f => f.SourceId, f => f.ContentHash);
            await Parallel.ForEachAsync(work, token, (input, cancellation) =>
            {
                using var collectorMetrics = PhaseMetrics.Measure("collector.declaration-operation");
                var collector = new OperationDependencyCollector(resolver, documents, symbols, loaded.Report.Profile.ProfileHash);
                var consumer = rebind.Contains(input.VariantId);
                var priorFacts = consumer ? cached[input.VariantId].Extraction : savedOperations;
                var collected = collector.CollectProject(input, cancellation, priorFacts?.Operations,
                    priorFacts?.Evidence, priorHashes, rebindOperations: consumer);
                PhaseMetrics.Count("operations.trees-reused", collected.ReusedTrees);
                var ownEvidence = collected.Declarations.Concat(collected.HarnessEvidence ?? collected.Evidence).ToArray();
                extractions[input.VariantId] = new(symbolParts[input.VariantId], ownEvidence, collected.Stats, collected.Partition);
                return ValueTask.CompletedTask;
            });
            if (reused.Count > 0)
                afterPartialExtraction?.Invoke(inputs.Length, reused.Count);
            var projectMap = coldLoad?.Solution?.Projects.Where(p => p.Language == LanguageNames.CSharp).ToDictionary(p => SemanticLoader.VariantKeyFor(p, loadOptions));
            var canRefresh = localSourceEdit && previous?.SourceLayouts != null;
            CollectedEvidence[] evidence = [];
            if (coldLoad is not null && !canRefresh)
            {
                var projection = Task.Run(ProjectGraph, token);
                var verification = packageBatches.Count == 0 ? Task.CompletedTask : Task.Run(VerifyPackages, token);
                await Task.WhenAll(projection, SaveRecipes(), verification);
                stagedPackages = true;
                graph = await projection;
            }
            else
            {
                await SaveRecipes();
                if (contentUpdate != null) return ([], contentUpdate.Graph, [], []);
                graph = ProjectGraph();
            }

            if (editProofs?.Calls is { } calls)
                foreach (var occurrence in graph.SymbolOccurrences)
                    if (calls.References.ContainsKey(occurrence.LogicalSymbolId)) calls.References[occurrence.LogicalSymbolId]++;

            HarnessGraphEnvelope ProjectGraph()
            {
                evidence = variants.SelectMany(v => extractions[v.VariantKey].Evidence).ToArray();
                var stats = extractions.Values.Aggregate(new OperationCollectionStats(0, 0, 0, 0), (sum, part) =>
                    new(checked(sum.BodiesScanned + part.Stats.BodiesScanned), checked(sum.UnresolvedOperations + part.Stats.UnresolvedOperations),
                        checked(sum.DynamicReferences + part.Stats.DynamicReferences), checked(sum.CandidateOnlySymbols + part.Stats.CandidateOnlySymbols)));
                using (PhaseMetrics.Measure("graph.project"))
                    return HarnessGraphProjector.Project(options.WorkspaceUuid, snapshotId, generation,
                        HarnessCoverage.Partial, projects, symbols, evidence, stats, token,
                        sourceOffsets.Where(p => p.Value == 1).Select(p => p.Key).ToHashSet(StringComparer.Ordinal),
                        manifest.Values.Where(i => i.File.Kind == "javascript")
                            .Select(i => new JavaScriptSource(i.File.SourceId, i.File.RelativePath, i.File.ContentHash, i.Text)));
            }

            async Task SaveRecipes()
            {
                if (projectMap is null && coldLoad?.Recipes is null && cached.Count == 0) return;
                using var metrics = PhaseMetrics.Measure("collector.recipes");
                var built = new ConcurrentDictionary<string, CliProjectReuse.Cached>(StringComparer.Ordinal);
                await Parallel.ForEachAsync(work, token, (input, cancellation) =>
                {
                    var key = input.VariantId;
                    var variant = variants.First(v => v.VariantKey == key);
                    var recipe = projectMap is null
                        ? (coldLoad?.Recipes?[key] ?? cached[key].Recipe) with { Variant = variant }
                        : ProjectBuildRecipe.Capture(projectMap[key], variant, loadOptions);
                    recipe = recipe.WithSyntaxInputs(input.Compilation, generatedByVariant.GetValueOrDefault(key) ?? [], cancellation);
                    var apiHash = apiHashes?.GetValueOrDefault(key) ?? PublicApiHashBuilder.Compute(input.Compilation, cancellation);
                    built[key] = new(recipe, apiHash,
                        (generatedByVariant.GetValueOrDefault(key) ?? []).Select(d => d with { Text = null }).ToArray(),
                        extractions[key], packagePaths.GetValueOrDefault(key), packageSources[key].ToArray());
                    return ValueTask.CompletedTask;
                });
                var builds = variants.Select(v => reused.Contains(v.VariantKey) ? cached[v.VariantKey] : built[v.VariantKey]).ToList();
                var references = new ConcurrentDictionary<string, IndexReference>(PathComparer);
                if (warmed != null)
                    foreach (var reference in previous!.Projects.SelectMany(p => p.References))
                        references.TryAdd(Path.GetFullPath(reference.Path, root), reference);
                foreach (var (path, item) in referenceFiles)
                    references[path] = new(item.File.RelativePath, item.File.MtimeNs, item.File.ContentHash, item.File.ByteLength);
                recipes = CliProjectReuse.Store(builds, root, previous?.Projects, reused, path => references.GetOrAdd(path, p =>
                {
                    using var file = File.OpenRead(p);
                    return new(p, IncrementalSyncPlanner.Timestamp(p), Convert.ToHexStringLower(SHA256.HashData(file)), file.Length);
                }));
                external = builds.SelectMany(p => p.Recipe.Dependencies.Concat(p.Recipe.Additional.Where(a => !IsRazor(a))))
                    .Concat(packageInputs).Distinct(PathComparer).ToDictionary(p => p, IncrementalSyncPlanner.Timestamp, PathComparer);
                if (canRefresh)
                {
                    contentUpdate = TryRefreshContent(previous!, manifest,
                        recipes, external, plan!.Changed, builds, cached, reused, snapshotId, generation, projects, symbols,
                        sourceOffsets, token);
                    if (contentUpdate != null)
                    {
                        deltaPaths = plan.Changed.ToHashSet(StringComparer.Ordinal);
                        return;
                    }
                }
                if (!scoped)
                    editProofs = CollectEditProofs(builds, loaded.Compilations, manifest, previous, reused,
                        loaded.Report.Profile.ProfileHash, options.WorkspaceUuid, token);
                if (warmed is not null)
                    foreach (var build in builds.Where(b => !reused.Contains(b.Recipe.Variant.VariantKey)))
                        deltaPaths.UnionWith(build.Recipe.Sources.Concat(build.Recipe.Additional)
                            .Select(p => Path.GetRelativePath(root, p).Replace('\\', '/')));
            }

            diagnostics = (graph.Diagnostics ?? []).ToDictionary(d => d.Code, d => d.Count, StringComparer.Ordinal);
            diagnostics["cli.configurationInventoryUnverified"] = 1;
            diagnostics["cli.semanticVariantsLoaded"] = inputs.Length;
            if (warmed is not null)
                diagnostics["cli.semanticWorkspaceReused"] = 1;
            diagnostics["cli.projectCollectorsExtracted"] = inputs.Length - rebind.Count;
            if (reused.Count + rebind.Count > 0)
                diagnostics["cli.projectCollectorsReused"] = reused.Count + rebind.Count;
            foreach (var project in projects)
            {
                var variant = HarnessIdentity.VariantId(options.WorkspaceUuid, project.ProjectId, project.TargetFramework,
                    project.Configuration, project.Platform, project.RuntimeIdentifier);
                diagnostics[(reused.Contains(project.Key) || rebind.Contains(project.Key) ? "cli.projectReused." : "cli.projectExtracted.") + variant] = 1;
            }
            if (loaded.Report.Diagnostics.Count != 0)
                diagnostics["cli.loaderDiagnostics"] = loaded.Report.Diagnostics.Count;
            if (scoped)
                diagnostics["cli.explicitlySelectedProjects"] = selectedPaths.Count;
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

            PhaseMetrics.Count("projects.extracted", inputs.Length - rebind.Count);
            PhaseMetrics.Count("projects.reused", reused.Count + rebind.Count);
            PhaseMetrics.Count("projects.operations-rebound", rebind.Count);
            using (PhaseMetrics.Measure("catalog.build"))
                catalogSymbols = MakeCatalog(graph, symbols, evidence, manifest.Values.Where(i => i.File.Kind == "project")
                    .ToDictionary(i => i.File.SourceId, i => i.File.RelativePath, StringComparer.Ordinal));
            classification = Classify(graph, symbols, variants);
            if (warmed is not null)
            {
                deltaPaths.UnionWith(previous!.Files.Where(f => f.Kind == IndexFileKinds.GeneratedSource).Select(f => f.RelativePath));
                deltaPaths.UnionWith(manifest.Values.Where(i => i.File.Kind is IndexFileKinds.GeneratedSource or "markdown")
                    .Select(i => i.File.RelativePath));
            }
            return (classification, graph, catalogSymbols, diagnostics);
        }

        // SourceFile nodes expose actual manifest metadata and retain project-path to persisted-ID binding.
        var sourceNodes = manifest.Values.Where(input => input.File.Kind != "javascript" &&
            (!markdownOnly || deltaPaths.Contains(input.File.RelativePath))).Select(input => new HarnessNode("cli-file:" + input.File.SourceId,
            HarnessNodeKind.SourceFile, input.File.RelativePath,
            input.File.Kind == "project" ? input.File.SourceId : workspaceId,
            new(input.File.SourceId, null, input.File.ContentHash, new(0, input.Text.Length)))).ToArray();
        graph = graph with { Nodes = Array.AsReadOnly(graph.Nodes.Concat(sourceNodes).ToArray()) };
        // Document projection coverage must not change the completeness of the supplied code catalog.
        var semanticEdges = markdownOnly ? [] : graph.Edges;
        if (!markdownOnly) graph = graph with { Edges = [] };
        var codeCatalog = graph;
        enterStage("markdown-extraction");
        markdownFailure?.Throw();
        MarkdownSymbolResolver.CatalogIndex? names = null;
        var reuseDocuments = syncMode == "tier1a-local" && previous?.DocumentGraph != null &&
            CanKeepDocuments(previous, manifest, codeCatalog, catalogSymbols, token, ref names);
        if (reuseDocuments)
        {
            var documents = previous!.DocumentGraph!;
            retainedDocuments.AddRange(previous.Documents);
            savedSearch = previous.SearchText.ToDictionary(t => t.NodeId, StringComparer.Ordinal);
            graph = graph with
            {
                Nodes = graph.Nodes.Concat(documents.Nodes.Where(n => n.Kind != HarnessNodeKind.SourceFile)).ToArray(),
                Edges = documents.Edges, Coverage = documents.Coverage, Markdown = documents.Markdown
            };
        }
        var markdown = new List<(InputText Input, MarkdownPreparedInput Prepared, string? ExplicitId)>();
        foreach (var input in manifest.Values.Where(i => !reuseDocuments && i.File.Kind == "markdown" && (!markdownOnly || deltaPaths.Contains(i.File.RelativePath))).OrderBy(i => i.File.RelativePath, StringComparer.Ordinal))
        {
            var prepared = coldDocuments.GetValueOrDefault(input.File.SourceId) ?? PrepareInput(input, generation);
            RequireIndexableMarkdownFacts(prepared.Facts, input.File.RelativePath);
            var ids = prepared.Attributes.Where(a => a.Key == "sharpdeps.id").ToArray();
            if (ids.Length > 1 || (ids.Length == 1 && string.IsNullOrWhiteSpace(ids[0].Source.Scalar.Text)))
                throw new CliIndexException("CLI_MARKDOWN_ID_INVALID");
            markdown.Add((input, prepared, ids.FirstOrDefault()?.Source.Scalar.Text));
        }
        var oldDocuments = (previous?.Documents ?? []).Select(d => new MarkdownDocumentIdentity(d.DocumentUuid,
            d.RelativePath, d.ExplicitId, d.ContentHash)).ToArray();
        var matches = MarkdownIdentityMatcher.MatchDocuments(oldDocuments, markdown.Select(m =>
            new MarkdownDocumentMatchInput(m.Input.File.RelativePath, m.ExplicitId, m.Input.File.ContentHash))
            .Concat(retainedDocuments.Select(d => new MarkdownDocumentMatchInput(d.RelativePath, d.ExplicitId, d.ContentHash))).ToArray(), token);
        var matchesByPath = matches.ToDictionary(m => m.RelativePath, StringComparer.Ordinal);
        var previousByUuid = (previous?.Documents ?? []).ToDictionary(d => d.DocumentUuid);
        CliGraphAccumulator? accumulator = null;
        var identities = retainedDocuments;
        var projections = new List<(InputText Input, MarkdownGraphProjection Projection, MarkdownPreparedInput Prepared)>();
        foreach (var item in markdown)
        {
            using var markdownMetrics = PhaseMetrics.Measure("markdown.identity-project-merge");
            token.ThrowIfCancellationRequested();
            var match = matchesByPath[item.Input.File.RelativePath];
            if (match.Reason == "duplicate-explicit-id")
                throw new CliIndexException("CLI_MARKDOWN_ID_AMBIGUOUS");
            if (projected == null || !projected.TryGetValue(item.Input.File.SourceId, out var document))
            {
                var uuid = match.DocumentUuid ?? (allocateIdentity?.Invoke() ?? Guid.NewGuid());
                document = ProjectDocument(item.Input, item.Prepared, uuid, previousByUuid.GetValueOrDefault(uuid));
            }
            identities.Add(document.Identity with { ExplicitId = item.ExplicitId });
            accumulator ??= new CliGraphAccumulator(graph);
            accumulator.Add(document.Projection.Graph);
            projections.Add((item.Input, document.Projection, document.Prepared));
            if (match.DocumentUuid is null && match.Candidates.Count != 0)
                diagnostics["cli.documentIdentityAmbiguous"] = diagnostics.GetValueOrDefault("cli.documentIdentityAmbiguous") + 1;
        }
        using (PhaseMetrics.Measure("markdown.graph-freeze"))
            graph = accumulator?.Freeze() ?? graph;
        var linked = new HashSet<string>(StringComparer.Ordinal);
        var lookup = new HashSet<string>[projections.Count];
        for (var i = 0; i < projections.Count; i++)
        {
            var (_, projection, prepared) = projections[i];
            lookup[i] = MarkdownSymbolResolver.LookupNames(prepared, token);
            foreach (var link in projection.Links)
                if (link.Source.Target is { } linkTarget)
                {
                    if (linkTarget.StartsWith("global::", StringComparison.Ordinal)) linkTarget = linkTarget[8..];
                    linked.Add(linkTarget[(linkTarget.LastIndexOf('/') + 1)..]);
                }
        }
        var sources = linked.Count == 0 || markdownOnly && previous!.OmittedCodeNodes > 0 ? Array.Empty<InputText>()
            : manifest.Values.Where(i => i.File.Kind == "source" && linked.Contains(Path.GetFileName(i.AbsolutePath))).ToArray();
        if (projections.Count != 0 && names == null)
        {
            var needed = projections.Any(p => p.Projection.Attributes.Any(a => a.Key == "sharpdeps.symbols"))
                ? null : lookup.SelectMany(keys => keys).Concat(sources.Select(source => source.File.SourceId)).ToHashSet(StringComparer.Ordinal);
            names = new MarkdownSymbolResolver.CatalogIndex(codeCatalog, catalogSymbols, token, needed);
        }
        var resolutions = new MarkdownSymbolResolution[projections.Count];
        var aliasesByDirectory = new Dictionary<string, IReadOnlyDictionary<string, string>>(PathComparer);
        var firstChanged = identities.Count - projections.Count;
        for (var i = 0; i < projections.Count; i++)
        {
            var (input, projection, prepared) = projections[i];
            using var mentionMetrics = PhaseMetrics.Measure("markdown.mentions");
            var directory = Path.GetDirectoryName(input.AbsolutePath)!;
            if (!aliasesByDirectory.TryGetValue(directory, out var aliases))
            {
                aliases = CodeAliases(directory, sources);
                aliasesByDirectory.Add(directory, aliases);
            }
            var resolution = MarkdownSymbolResolver.ResolvePrepared(projection, prepared, new(codeCatalog, catalogSymbols, aliases),
                names, scope: null, token);
            resolutions[i] = resolution;
            var keys = resolution.Mentions.Select(m => MarkdownSymbolResolver.LookupKey(m, aliases))
                .OfType<string>().Union(lookup[i], StringComparer.Ordinal)
                .Order(StringComparer.Ordinal).ToArray();
            identities[firstChanged + i] = identities[firstChanged + i] with
            {
                BindingNames = keys,
                BindingHash = markdownOnly ? null : BindingHash(names!, keys, codeCatalog.Coverage, token),
                Diagnostics = projection.ProjectionReasons.Concat(resolution.Reasons).Distinct(StringComparer.Ordinal).ToArray()
            };
        }
        if (resolutions.Length != 0) graph = MarkdownSymbolResolver.ProjectGraphs(graph, resolutions);
        if (semanticEdges.Count != 0) graph = graph with { Edges = semanticEdges.Concat(graph.Edges).ToArray() };
        foreach (var reason in identities.SelectMany(document => document.Diagnostics))
            diagnostics["markdown." + reason] = diagnostics.GetValueOrDefault("markdown." + reason) + 1;
        graph = graph with
        {
            Diagnostics = Array.AsReadOnly(diagnostics.OrderBy(d => d.Key, StringComparer.Ordinal)
            .Select(d => new HarnessGraphDiagnostic(d.Key, d.Value)).ToArray())
        };
        IReadOnlyList<IndexSearchText> search;
        enterStage("snapshot-build");
        using (PhaseMetrics.Measure("search-text.build"))
            search = MakeSearch(graph, manifest, projections.Select(p => p.Projection), classification, savedSearch,
                markdownOnly ? previous!.DeferredSearchLength : null);
        var generatedBodies = markdownOnly ? previous!.StoredGeneratedBodies
            : manifest.Values.Where(i => i.File.Kind == IndexFileKinds.GeneratedSource)
                .Select(i => new IndexGeneratedBody(i.File.SourceId, i.Text))
                .OrderBy(b => b.SourceId, StringComparer.Ordinal).ToArray();
        var packageBodies = markdownOnly ? previous!.StoredPackageBodies
            : manifest.Values.Where(i => i.File.Kind == IndexFileKinds.PackageSource)
                .Select(i => new IndexPackageBody(i.File.SourceId, i.Text))
                .OrderBy(b => b.SourceId, StringComparer.Ordinal).ToArray();
        var snapshot = new IndexSnapshot(graph, manifest.Values.Select(i => i.File)
            .OrderBy(f => f.RelativePath, StringComparer.Ordinal).ToArray(),
            identities.OrderBy(d => d.RelativePath, StringComparer.Ordinal).ToArray(), [], search, generatedBodies, packageBodies)
        {
            EditProofs = editProofs,
            ProjectedRelations = semanticEdges,
            TrackedKey = trackedKey,
            WatchGuard = markdownOnly ? plan!.VerifyChanges : null,
            Partition = markdownOnly ? previous!.Partition : null,
            OmittedCodeNodes = markdownOnly ? previous!.OmittedCodeNodes : 0,
            DeferredSearchLength = markdownOnly ? previous!.DeferredSearchLength : null,
            DeferredCodeEdges = markdownOnly ? previous!.DeferredCodeEdges : null,
            OptionsHash = optionsHash,
            Projects = recipes,
            ExternalInputs = external,
            Catalog = IndexReuseSymbol.Ordered(catalogSymbols.Select(s => new IndexReuseSymbol(s.NodeId, s.FullName,
                s.ShortName, s.DocumentationId, s.Project, s.Namespace, s.VariantId, s.SourceId)))
        };
        return PreparePublication(snapshot);

        void VerifyPackages()
        {
            using (PhaseMetrics.Measure("package.verify-staging"))
                CliPackageSource.Run(packageBatches, token, verify: true);
        }

        CliIndexBuild PreparePublication(IndexSnapshot snapshot)
        {
            if (!stagedPackages) VerifyPackages();
            CountPublication(snapshot, inputBytes, prepareCalls, preparedCacheHits);
            token.ThrowIfCancellationRequested();
            if (!markdownOnly)
                foreach (var directory in snapshot.Files.Where(file => !file.IsStored)
                    .Select(file => Path.GetDirectoryName(Path.Combine(root, file.RelativePath))!).Append(root).Distinct(PathComparer))
                    directories[directory] = IncrementalSyncPlanner.Timestamp(directory);
            return new(snapshot, () =>
            {
                var checkedDirectories = new HashSet<string>(StringComparer.Ordinal);
                foreach (var file in snapshot.Files)
                {
                    publicationToken.ThrowIfCancellationRequested();
                    if (file.IsStored || markdownOnly && !deltaPaths.Contains(file.RelativePath))
                        continue;
                    var info = CliPaths.Input(root, file.RelativePath, checkedDirectories);
                    if (!IncrementalSyncPlanner.HasSameStamp(file, info))
                        throw new CliIndexException("SOURCE_CHANGED_SINCE_STAGING");
                }
                if (markdownOnly) VerifyMembership(options, plan!, external, publicationToken);
                else
                {
                    var references = snapshot.Projects.SelectMany(p => p.References).Where(r => !Path.IsPathFullyQualified(r.Path))
                        .Select(r => new IndexFile("cli-reference:" + r.Path, r.Path, "reference", r.ContentHash, r.ByteLength, null))
                        .Concat(referenceFiles.Values.Select(r => r.File)).DistinctBy(f => f.RelativePath, PathComparer).ToArray();
                    IndexPaths.VerifyInputs(root, references, publicationToken);
                    VerifyInventory(root, options.IndexPath, directories, snapshot.Documents, external, publicationToken);
                }
                using (PhaseMetrics.Measure("package.verify-publication"))
                    CliPackageSource.Run(packageBatches, publicationToken, verify: true);
            })
            {
                SyncMode = syncMode,
                ChangedPaths = deltaPaths.ToArray(),
                PreviousSnapshot = previous,
                MarkdownPrepareCalls = prepareCalls,
                MarkdownPreparedCacheHits = preparedCacheHits
            };
        }

        (IndexDocumentIdentity Identity, MarkdownGraphProjection Projection, MarkdownPreparedInput Prepared)
            ProjectDocument(InputText input, MarkdownPreparedInput initial, Guid uuid, IndexDocumentIdentity? old)
        {
            var scope = old?.ScopeId ?? workspaceId;
            var request = new MarkdownGraphRequest(input.Text, options.WorkspaceUuid, uuid, scope,
                input.File.SourceId, input.File.ContentHash, snapshotId, generation);
            var prepared = scope == workspaceId ? initial : PrepareMarkdown(request);
            var facts = prepared.Facts;
            var oldSections = old is null ? null : new MarkdownSectionIdentitySnapshot(
                HarnessIdentity.DocumentId(options.WorkspaceUuid, uuid), old.ScopeId, old.ContentHash,
                old.ParserVersion, old.ContractVersion, old.ProfileId, old.OptionsHash,
                old.Sections.Select(s => new MarkdownSectionIdentity(s.LocalKey, s.Token, s.HeadingKey, s.BodyHash)).ToArray());
            var sections = MarkdownIdentityMatcher.MatchSections(options.WorkspaceUuid, uuid, input.Text,
                facts, oldSections, () => (allocateIdentity?.Invoke() ?? Guid.NewGuid()).ToString("N"), token);
            var projection = adapter.Project(request with
            {
                SectionTokens = sections.SectionTokens,
                SectionIdentityTextHash = sections.TextHash
            }, prepared, true, token);
            var identity = new IndexDocumentIdentity(uuid, input.File.RelativePath, null, input.File.ContentHash,
                scope, sections.Snapshot.ParserVersion, sections.Snapshot.ContractVersion, sections.Snapshot.ProfileId,
                sections.Snapshot.OptionsHash, sections.Snapshot.Sections.Select(s =>
                    new IndexSectionIdentity(s.LocalKey, s.Token, s.HeadingKey, s.BodyHash)).ToArray());
            return (identity, projection, prepared);
        }

        MarkdownPreparedInput PrepareInput(InputText input, long epoch)
            => PrepareMarkdown(new(input.Text, options.WorkspaceUuid, Guid.NewGuid(), workspaceId,
                input.File.SourceId, input.File.ContentHash, snapshotId, epoch));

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
            ReserveBytes(bytes);
            var content = new byte[checked((int)bytes)];
            await stream.ReadExactlyAsync(content, token);
            if (stream.ReadByte() != -1 || stream.Length != bytes)
                throw new CliIndexException("SOURCE_CHANGED_SINCE_STAGING");
            using var diskModule = ModuleMetadata.CreateFromStream(new MemoryStream(content, writable: false));
            if (diskModule.GetModuleVersionId() != moduleVersion)
                throw new CliIndexException("SOURCE_CHANGED_SINCE_STAGING");
            var hash = Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant();
            RejectLinks(path);
            referenceFiles.Add(path, (new("cli-reference:" + relative, relative, "reference", hash, bytes, null) { MtimeNs = IncrementalSyncPlanner.Timestamp(path) }, moduleVersion));
        }

        void ReserveBytes(long bytes)
        {
            var total = Interlocked.Add(ref inputBytes, bytes);
            if (total > IndexSnapshotValidator.MaximumInputTotalBytes)
                throw CliIndexDiagnostics.Budget("total-bytes", IndexSnapshotValidator.MaximumInputTotalBytes, total);
        }

        Task<InputText> Capture(string path, string kind)
            => CaptureInput(InsideRoot(root, path), kind);

        async Task<InputText> CaptureInput(string path, string kind)
        {
            var relative = Path.GetRelativePath(root, path).Replace('\\', '/');
            if (manifest.TryGetValue(relative, out var old))
            {
                if (!PathComparer.Equals(old.AbsolutePath, path))
                    throw new CliIndexException("CLI_PATH_ALIAS");
                return old;
            }
            var input = await CaptureNew(path, relative, kind, token);
            manifest.Add(relative, input);
            return input;
        }

        async Task<InputText> CaptureNew(string path, string relative, string kind, CancellationToken cancellation)
        {
            IndexSnapshotValidator.ValidateRelativePath(relative);
            using var inputMetrics = PhaseMetrics.Measure("input.capture-read-hash");
            var timestamp = IncrementalSyncPlanner.Timestamp(path);
            var text = await ReadInput(path, cancellation, ReserveBytes);
            return new InputText(path, new("cli-input:" + relative, relative, kind, text.Hash,
                text.Bytes, text.Text.Length) { MtimeNs = timestamp }, text.Text, text.HasBom, text.EncodingName);
        }
    }

    private static void CountPublication(IndexSnapshot snapshot, long inputBytes, int prepareCalls = 0,
        int preparedCacheHits = 0)
    {
        PhaseMetrics.Count("markdown.prepare.calls", prepareCalls);
        PhaseMetrics.Count("markdown.prepared-cache.hits", preparedCacheHits);
        PhaseMetrics.Count("files", IndexFileKinds.TrackedCount(snapshot.Files));
        PhaseMetrics.Count("input.bytes", inputBytes);
        PhaseMetrics.Count("graph.nodes", snapshot.TotalNodes);
        PhaseMetrics.Count("graph.edges", snapshot.TotalEdges);
    }

    private static void VerifyInventory(string root, string indexPath, Dictionary<string, long> directories,
        IReadOnlyList<IndexDocumentIdentity> documents, IReadOnlyDictionary<string, long> external, CancellationToken publicationToken)
    {
        if (directories.Any(pair => IncrementalSyncPlanner.Timestamp(pair.Key) != pair.Value)
            && !WalkInputs(root, indexPath, publicationToken, null).Where(IsMarkdown)
                .Select(path => Path.GetRelativePath(root, path).Replace('\\', '/')).ToHashSet(PathComparer)
                .SetEquals(documents.Select(document => document.RelativePath))
            || !IncrementalSyncPlanner.ExternalUnchanged(external))
            throw new CliIndexException("SOURCE_CHANGED_SINCE_STAGING");
    }

    private static HarnessGraphEnvelope SemanticGraph(HarnessGraphEnvelope saved, string snapshotId, long generation,
        HashSet<string> removedSources)
    {
        var removed = saved.Nodes.Where(n => n.Location is { } location && removedSources.Contains(location.SourceId))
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
            Markdown = saved.Nodes.Any(n => n.Kind == HarnessNodeKind.Document && !removed.Contains(n.Id)) ? saved.Markdown : null,
            Diagnostics = (saved.Diagnostics ?? []).Where(d => !d.Code.StartsWith("markdown.", StringComparison.Ordinal)
                && !d.Code.StartsWith("cli.documentIdentity", StringComparison.Ordinal)
                && d.Code != "cli.semanticGraphReused" && !CliProjectReuse.IsExecutionDiagnostic(d.Code)).ToArray()
        };
    }

    internal static bool IsIndexOutput(string path, string indexPath)
        => path.StartsWith(indexPath, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)
            && (PathComparer.Equals(path, indexPath)
            || new[] { "-wal", "-shm", "-journal", ".writer.lock", ".owner.json" }
                .Any(suffix => PathComparer.Equals(path, indexPath + suffix))
            || IsOwnerTemporary(path, indexPath));

    private static bool IsOwnerTemporary(string path, string indexPath)
    {
        var prefix = indexPath + ".owner.json.";
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return path.Length == prefix.Length + 36 && path.StartsWith(prefix, comparison) && path.EndsWith(".tmp", comparison)
            && Guid.TryParseExact(path.Substring(prefix.Length, 32), "N", out _);
    }

    internal static bool IsWatchDirectory(string name)
        => !ExcludedDirectories.Contains(name) || name.Equals("obj", StringComparison.OrdinalIgnoreCase);

    internal static bool IsWatchExcluded(string root, string path, string indexPath)
        => IsIndexOutput(path, indexPath)
            || !IsInput(path) && !string.IsNullOrEmpty(Path.GetExtension(path))
            || Path.GetRelativePath(root, path).Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                .Any(name => ExcludedDirectories.Contains(name)
                    && !(name.Equals("obj", StringComparison.OrdinalIgnoreCase)
                        && Path.GetFileName(path).Equals("project.assets.json", StringComparison.OrdinalIgnoreCase)));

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
        var start = new System.Diagnostics.ProcessStartInfo(GitExecutable(), ["check-ignore", "-q", "--", "."])
        {
            WorkingDirectory = root,
            StartDetached = true
        };
        try
        {
            using var git = System.Diagnostics.Process.Start(start)!;
            if (git.WaitForExit(5000)) return git.ExitCode != 1;
            git.Kill(entireProcessTree: true);
            git.WaitForExit();
            return true;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return true;
        }
    }

    private static string GitExecutable()
    {
        if (!OperatingSystem.IsWindows()) return "git";
        var install = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Git");
        var shim = Path.Combine(install, "cmd");
        foreach (var directory in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';'))
        {
            if (!Path.IsPathFullyQualified(directory) || !File.Exists(Path.Combine(directory, "git.exe"))) continue;
            if (!CliPaths.SamePath(directory, shim)) break;
            foreach (var runtime in new[] { "ucrt64", "mingw64" })
            {
                var git = Path.Combine(install, runtime, "bin", "git.exe");
                if (File.Exists(git)) return git;
            }
            break;
        }
        return "git";
    }

    private static IEnumerable<string> GitPaths(string root, CancellationToken token, Action? untracked = null, string[]? selected = null)
    {
        var start = new System.Diagnostics.ProcessStartInfo(GitExecutable())
        {
            WorkingDirectory = root,
            StartDetached = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = StrictUtf8
        };
        if (selected != null) start.ArgumentList.Add("--literal-pathspecs");
        start.ArgumentList.Add("-c");
        start.ArgumentList.Add("core.fsmonitor=false");
        start.ArgumentList.Add("ls-files");
        start.ArgumentList.Add("--cached");
        if (untracked != null) start.ArgumentList.Add("-t");
        foreach (var argument in new[] { "--others", "--exclude-standard", "--deduplicate", "-z", "--" })
            start.ArgumentList.Add(argument);
        foreach (var path in selected ?? ["."]) start.ArgumentList.Add(path);
        using var git = System.Diagnostics.Process.Start(start)!;
        using var cancellation = token.Register(() => { if (!git.HasExited) git.Kill(entireProcessTree: true); });
        var errors = git.StandardError.ReadToEndAsync();
        var name = new StringBuilder();
        var count = 0;
        try
        {
            var buffer = new char[16384];
            int length;
            while ((length = git.StandardOutput.Read(buffer, 0, buffer.Length)) > 0)
            {
                for (var offset = 0; offset < length;)
                {
                    token.ThrowIfCancellationRequested();
                    var end = Array.IndexOf(buffer, '\0', offset, length - offset);
                    var size = (end < 0 ? length : end) - offset;
                    if (name.Length + size > (untracked == null ? 32768 : 32770)) throw new CliIndexException("CLI_GIT_INPUT_SCAN_FAILED");
                    name.Append(buffer, offset, size);
                    if (end < 0) break;
                    if (++count > MaximumWalkEntries)
                        throw CliIndexDiagnostics.Budget("walk-entries", MaximumWalkEntries, count);
                    var path = name.ToString();
                    if (untracked != null)
                    {
                        if (path.Length < 3 || path[1] != ' ') throw new CliIndexException("CLI_GIT_INPUT_SCAN_FAILED");
                        if (path[0] != 'H' && Included(path[2..])) untracked();
                        path = path[2..];
                    }
                    yield return path;
                    name.Clear();
                    offset = end + 1;
                }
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

    internal static Task<Inventory> DiscoverInputs(string root, string indexPath, CancellationToken token, bool dedicated = false)
        => Task.Factory.StartNew(() => IsGitWorkspace(root)
            ? TrackedInventory(root, token) ?? GitInventory(root, token)
            : LocalInventory(root, indexPath, token),
            token, dedicated ? TaskCreationOptions.LongRunning : TaskCreationOptions.DenyChildAttach, TaskScheduler.Default);

    private static string[] GitInputs(string root, CancellationToken token)
        => GitPaths(root, token).Where(Included).ToArray();

    internal static IEnumerable<string> ResolveGit(string root, string indexPath, string[] names,
        CancellationToken token, IReadOnlyDictionary<string, (IndexFile File, FileInfo Info)>? inspected = null)
    {
        var directories = new HashSet<string>(StringComparer.Ordinal);
        foreach (var relative in names)
        {
            token.ThrowIfCancellationRequested();
            var info = inspected != null && inspected.TryGetValue(relative, out var existing)
                ? existing.Info : CliPaths.Input(root, relative, directories);
            if (info.Exists && !IsIndexOutput(info.FullName, indexPath)) yield return info.FullName;
        }
    }

    internal static IEnumerable<string> WalkInputs(string root, string indexPath, CancellationToken token,
        IReadOnlySet<string>? outputs, bool? git = null)
        => (git ?? IsGitWorkspace(root)) ? ResolveGit(root, indexPath, GitInputs(root, token), token)
            : WalkDirectories(root, indexPath, token, outputs);

    private static Inventory LocalInventory(string root, string indexPath, CancellationToken token)
    {
        var times = new Dictionary<string, long>(PathComparer);
        return new(WalkDirectories(root, indexPath, token, null, times).ToArray(), false, DirectoryTimes: times);
    }

    private static IEnumerable<string> WalkDirectories(string root, string indexPath, CancellationToken token,
        IReadOnlySet<string>? outputs, Dictionary<string, long>? times = null)
    {
        var directories = new Stack<string>();
        directories.Push(root);
        var count = 0;
        while (directories.TryPop(out var directory))
        {
            RejectLinks(directory);
            if (times != null) times[directory] = IncrementalSyncPlanner.Timestamp(directory);
            foreach (var entry in new DirectoryInfo(directory).EnumerateFileSystemInfos())
            {
                token.ThrowIfCancellationRequested();
                var path = entry.FullName;
                if (++count > MaximumWalkEntries)
                    throw CliIndexDiagnostics.Budget("walk-entries", MaximumWalkEntries, count);
                if (IsIndexOutput(path, indexPath) || outputs?.Contains(path) == true)
                    continue;
                var attributes = entry.Attributes;
                if ((attributes & FileAttributes.Directory) != 0 && (entry.Name.StartsWith('.') || ExcludedDirectories.Contains(entry.Name)))
                    continue;
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                    throw new CliIndexException("CLI_LINK_INPUT_REJECTED");
                if ((attributes & FileAttributes.Directory) != 0)
                    directories.Push(path);
                else if (IsInput(path))
                    yield return path;
            }
        }
    }

    internal static bool IsInput(string path) => path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)
        || IsMarkdown(path) || IsRazor(path) || IsJavaScript(path) || IsConfiguration(path)
        || Path.GetFileName(path).Equals("project.assets.json", StringComparison.OrdinalIgnoreCase);
    internal static bool IsJavaScript(string path) => path.EndsWith(".js", StringComparison.OrdinalIgnoreCase)
        && ("/" + path.Replace('\\', '/')).Contains("/wwwroot/", StringComparison.OrdinalIgnoreCase);

    private static bool IsRazor(string path) => path.EndsWith(".razor", StringComparison.OrdinalIgnoreCase);
    internal static bool IsMarkdown(string path)
    {
        var extension = Path.GetExtension(path.AsSpan());
        return extension.Equals(".md", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".markdown", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".mdx", StringComparison.OrdinalIgnoreCase);
    }
    private static bool IsConfiguration(string path) => Path.GetExtension(path).ToLowerInvariant() is
        ".csproj" or ".fsproj" or ".vbproj" or ".sln" or ".slnx" or ".slnf" or ".props" or ".targets" or ".editorconfig"
        || Path.GetFileName(path).ToLowerInvariant() is "global.json" or "nuget.config" or "packages.lock.json" or ".editorconfig";

    private static async Task<(string Text, string Hash, long Bytes, bool HasBom, string EncodingName)> ReadInput(
        string path, CancellationToken token, Action<long>? reserve = null)
    {
        RejectLinks(path);
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1, useAsync: true);
        using var readMetrics = PhaseMetrics.ObserveRead(PhaseMetrics.ReadCategory.Workspace, stream);
        var length = stream.Length;
        if (length > IndexSnapshotValidator.MaximumInputFileBytes)
            throw CliIndexDiagnostics.Budget("file-bytes", IndexSnapshotValidator.MaximumInputFileBytes, length);
        reserve?.Invoke(length);
        var bytes = new byte[checked((int)length)];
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

    internal static void RequireIndexableMarkdownFacts(MarkdownDocument facts, string relativePath)
    {
        if (!MarkdownIdentityMatcher.HasCompleteSectionStructure(facts))
            throw new CliIndexException("CLI_MARKDOWN_FACTS_INCOMPLETE",
                $"Markdown input '{relativePath}' has {facts.Status} facts, {facts.Coverage.RawPositions} raw positions and {facts.Coverage.DecodedMapping} decoded mapping.");
    }

    private static string InsideRoot(string root, string path) => CliPaths.InRoot(root, path);
    private static void RejectLinks(string path) => CliPaths.RejectLinks(path);

    private static IReadOnlyList<MarkdownSymbolCandidate> MakeCatalog(HarnessGraphEnvelope graph, SymbolIndex index,
        IReadOnlyList<CollectedEvidence> evidence, IReadOnlyDictionary<string, string> projectPaths)
    {
        var legacy = graph.LegacyReferences.ToLookup(l => l.LegacyId, StringComparer.Ordinal);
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

        (string Legacy, string Assembly, string Signature, string Name)? previous = null;
        var external = evidence.Where(e => e.TargetIsExternal && e.TargetSymbol is not null)
            .Select(e => e.TargetSymbol!)
            .Distinct<HarnessTargetSymbol>(ReferenceEqualityComparer.Instance)
            .Distinct();
        foreach (var symbol in external.OrderBy(s => s.LegacyTypeId, StringComparer.Ordinal).ThenBy(s => s.LegacyMemberId, StringComparer.Ordinal))
        {
            var typeName = symbol.TypeName.StartsWith("global::", StringComparison.Ordinal) ? symbol.TypeName[8..] : symbol.TypeName;
            var identity = (symbol.LegacyTypeId, symbol.AssemblyIdentity, symbol.TypeCanonicalSignature, typeName);
            if (previous != identity)
            {
                previous = identity;
                var shortName = typeName.Split('.').Last().Split('<')[0];
                var docId = symbol.TypeCanonicalSignature.StartsWith("doc:", StringComparison.Ordinal)
                    ? symbol.TypeCanonicalSignature[4..] : null;
                if (legacy.Contains(symbol.LegacyTypeId))
                    Add(symbol.LegacyTypeId, typeName, shortName, docId, null);
                else
                {
                    var typeId = HarnessIdentity.ExternalSymbolId(workspaceUuid,
                        symbol.AssemblyIdentity, "type", symbol.TypeCanonicalSignature);
                    if (externalIds.Contains(typeId))
                        result.Add(new(typeId, typeName, shortName, docId));
                }
            }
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
            foreach (var reference in legacy[oldId])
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

    private static bool CanKeepDocuments(IndexSnapshot previous, Dictionary<string, InputText> manifest,
        HarnessGraphEnvelope graph, IReadOnlyList<MarkdownSymbolCandidate> catalog, CancellationToken token,
        ref MarkdownSymbolResolver.CatalogIndex? names)
    {
        if (previous.Documents.Count == 0 || previous.DocumentGraph?.Markdown is not
            { ComponentVersion: MarkdownRuntimePin.ComponentVersion, CanonicalSourceHash: MarkdownRuntimePin.CanonicalSourceHash,
                ParserVersion: MarkdownRuntimePin.ParserVersion, ProfileId: MarkdownRuntimePin.ProfileId,
                ContractVersion: MarkdownRuntimePin.ContractVersion } ||
            previous.Graph.WorkspaceId != graph.WorkspaceId ||
            previous.Documents.Count != manifest.Values.Count(input => input.File.Kind == "markdown") ||
            previous.Files.Count(f => !f.Deleted && f.Kind == "source") != manifest.Values.Count(input => input.File.Kind == "source") ||
            previous.Files.Any(f => !f.Deleted && f.Kind == "source" &&
                (!manifest.TryGetValue(f.RelativePath, out var source) || source.File.Kind != "source" || source.File.SourceId != f.SourceId)))
            return false;
        foreach (var doc in previous.Documents)
        {
            if (doc.BindingNames == null || doc.BindingHash == null || !manifest.TryGetValue(doc.RelativePath, out var input)
                || input.File.RelativePath != doc.RelativePath || input.File.Kind != "markdown" || input.File.ContentHash != doc.ContentHash)
                return false;
            names ??= new MarkdownSymbolResolver.CatalogIndex(graph, catalog, token);
            if (BindingHash(names, doc.BindingNames, graph.Coverage, token) != doc.BindingHash) return false;
        }
        MarkdownRuntimePin.RequireLoaded(MarkdownRuntimePin.ParserVersion);
        return true;
    }

    private static string BindingHash(MarkdownSymbolResolver.CatalogIndex catalog, string[] keys,
        HarnessCoverage coverage, CancellationToken token)
    {
        using var stream = new MemoryStream();
        using (var writer = new SnapshotEncoder(stream))
        {
            writer.Write((byte)2);
            writer.Write((int)coverage);
            foreach (var key in keys)
            {
                token.ThrowIfCancellationRequested();
                writer.Text(key);
                foreach (var symbol in catalog.Names[key])
                {
                    writer.Text(symbol.NodeId); writer.Text(symbol.FullName); writer.Text(symbol.ShortName);
                    writer.Text(symbol.DocumentationId); writer.Text(symbol.Project); writer.Text(symbol.Namespace);
                    writer.Text(symbol.VariantId); writer.Text(symbol.SourceId);
                }
                writer.Text(null);
            }
        }
        return Convert.ToHexStringLower(SHA256.HashData(stream.GetBuffer().AsSpan(0, (int)stream.Length)));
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

    private static Dictionary<string, SearchSymbol> Classify(HarnessGraphEnvelope graph, SymbolIndex symbols,
        IEnumerable<ProjectVariantInfo> variants)
    {
        var testVariants = variants.Where(v => v.Kind == "test").Select(v => v.VariantKey).ToHashSet();
        var typeById = symbols.Types.ToDictionary(t => t.Id);
        var attributes = symbols.Types.ToDictionary(t => t.Id, t => new SearchSymbol(testVariants.Contains(t.ProjectVariantId),
            t.Kind == "interface", t.Accessibility == "public", t.FullName));
        foreach (var member in symbols.Members)
            attributes[member.Id] = new(testVariants.Contains(member.ProjectVariantId),
                typeById.TryGetValue(member.TypeId, out var parent) && parent.Kind == "interface", false, member.Signature);
        return graph.LegacyReferences.Where(r => attributes.ContainsKey(r.LegacyId)).GroupBy(r => r.NodeId)
            .ToDictionary(g => g.Key, g =>
            {
                if (g.Count() == 1) return attributes[g.First().LegacyId];
                var group = g.Select(r => attributes[r.LegacyId]).ToArray();
                return new SearchSymbol(group.All(s => s.Test), group.All(s => s.Contract), group.Any(s => s.Public),
                    string.Join(" ", group.Select(s => s.Signature).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)));
            });
    }

    private static IReadOnlyList<IndexSearchText> MakeSearch(HarnessGraphEnvelope graph,
        IReadOnlyDictionary<string, InputText> manifest, IEnumerable<MarkdownGraphProjection> markdown,
        IReadOnlyDictionary<string, SearchSymbol> classification, IReadOnlyDictionary<string, IndexSearchText> saved,
        long? deferredLength)
    {
        var filePaths = manifest.Values.ToDictionary(i => i.File.SourceId, i => i.File.RelativePath, StringComparer.Ordinal);
        var locations = new Dictionary<string,string>(StringComparer.Ordinal);
        if (!deferredLength.HasValue)
        {
            foreach (var occurrence in graph.SymbolOccurrences)
                foreach (var site in occurrence.Declarations ?? (occurrence.Location is { } location ? [location] : []))
                {
                    var path = filePaths[site.SourceId];
                    if (!locations.TryGetValue(occurrence.LogicalSymbolId, out var first) || string.CompareOrdinal(path, first) < 0)
                        locations[occurrence.LogicalSymbolId] = path;
                }
        }
        var fields = markdown.SelectMany(m => m.SearchFields).GroupBy(s => s.NodeId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.ToArray(), StringComparer.Ordinal);
        var result = new List<IndexSearchText>(graph.Nodes.Count);
        foreach (var node in graph.Nodes)
        {
            if (deferredLength.HasValue && (node.Location == null || manifest[filePaths[node.Location.SourceId]].File.Kind != "markdown"))
                continue;
            var heading = "";
            var body = "";
            if (fields.TryGetValue(node.Id, out var selected))
            {
                heading = string.Join("\n", selected.Where(f => f.Kind == "heading").Select(f => f.Content.Text ?? "").Distinct());
                body = string.Join("\n", selected.Where(f => f.Kind != "heading").Select(f => f.Content.Text ?? "").Distinct());
            }
            else if (saved.TryGetValue(node.Id, out var old))
            {
                result.Add(old);
                continue;
            }
            var path = node.Location is { } location ? filePaths[location.SourceId] : locations.GetValueOrDefault(node.Id) ?? "";
            var flags = classification.GetValueOrDefault(node.Id);
            result.Add(new(node.Id, node.Name, flags.Signature ?? node.Signature ?? "", heading, body, path)
            { IsTest = flags.Test, IsInterface = flags.Contract, IsPublic = flags.Public });
        }
        // Reject over-large selected text instead of silently truncating a searchable document.
        const int max = IndexSnapshotValidator.MaximumSearchFieldUtf16;
        if (result.Any(r => r.Name.Length > max || r.Signature.Length > max || r.Heading.Length > max ||
            r.Body.Length > max || r.Path.Length > max)
            || EvidenceParts.SearchLength(result) + deferredLength.GetValueOrDefault()
                > IndexSnapshotValidator.MaximumSearchTextUtf16)
            throw new CliIndexException("CLI_SEARCH_BUDGET_EXCEEDED");
        return Array.AsReadOnly(result.ToArray());
    }
}
