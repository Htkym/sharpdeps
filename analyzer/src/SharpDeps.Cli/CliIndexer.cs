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

    internal static Task<CliIndexBuild> BuildForPublicationAsync(CliIndexOptions options, IndexSnapshot? previous,
        CancellationToken token, Action<int, int>? afterPartialExtraction, Func<Guid>? allocateIdentity = null,
        MarkdownPreparedCache.Candidate? preparedCache = null, CliSemanticSession? session = null)
        => BuildAsync(options, previous, token, allocateIdentity, preparedCache, null,
            extraction => extraction.AnalyzeCodeAsync(afterPartialExtraction, session));

    internal static Task<CliIndexBuild> BuildDocumentsAsync(CliIndexOptions options, IndexReader reader,
        CancellationToken token, MarkdownPreparedCache.Candidate? preparedCache = null)
        => BuildAsync(options, null, token, null, preparedCache, reader, null);

    private sealed record Analysis(Dictionary<string, SearchSymbol> Classification, HarnessGraphEnvelope Graph,
        IReadOnlyList<MarkdownSymbolCandidate> Symbols, Dictionary<string, int> Diagnostics);

    private static async Task<CliIndexBuild> BuildAsync(CliIndexOptions options, IndexSnapshot? previous,
        CancellationToken token, Func<Guid>? allocateIdentity, MarkdownPreparedCache.Candidate? preparedCache,
        IndexReader? markdownReader, Func<Extraction, Task<Analysis>>? analyze)
    {
        var stage = "selection";
        string? completed = null;
        try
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
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            if (options.TimeoutSeconds != 0)
                timeout.CancelAfter(TimeSpan.FromSeconds(options.TimeoutSeconds));
            var extraction = new Extraction(options, root, target, workspaceId, selectedPaths, token, timeout.Token,
                allocateIdentity, preparedCache, next => { completed = stage; stage = next; });
            return await extraction.RunAsync(previous, markdownReader, analyze);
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

    private sealed partial class Extraction(CliIndexOptions options, string root, string target, string workspaceId,
        HashSet<string> selectedPaths, CancellationToken publicationToken, CancellationToken token,
        Func<Guid>? allocateIdentity, MarkdownPreparedCache.Candidate? preparedCache, Action<string> enterStage)
    {
        private readonly string snapshotId = (allocateIdentity?.Invoke() ?? Guid.NewGuid()).ToString("N");
        private readonly Dictionary<string, InputText> manifest = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, (IndexFile File, Guid ModuleVersion)> referenceFiles = new(PathComparer);
        private readonly LithoSharpMarkdownAdapter adapter = new();
        private readonly Dictionary<string, MarkdownPreparedInput> coldDocuments = new(StringComparer.Ordinal);
        private Dictionary<string, (IndexDocumentIdentity Identity, MarkdownGraphProjection Projection, MarkdownPreparedInput Prepared)>? projected;
        private System.Runtime.ExceptionServices.ExceptionDispatchInfo? markdownFailure;
        private IndexSnapshot? previous;
        private long generation;
        private SyncPlan? plan;
        private string? trackedKey;
        private string syncMode = "tier2-full";
        private HashSet<string> deltaPaths = [];
        private IReadOnlyList<IndexProject> recipes = [];
        private IReadOnlyDictionary<string, long> external = new Dictionary<string, long>();
        private IndexSnapshot? contentUpdate;
        private SourceEdits? editProofs;
        private long inputBytes;
        private int prepareCalls, preparedCacheHits;
        private Action<CancellationToken>? verifyPackages;
        private bool stagedPackages;

        internal async Task<CliIndexBuild> RunAsync(IndexSnapshot? savedSnapshot, IndexReader? markdownReader,
            Func<Extraction, Task<Analysis>>? analyze)
        {
            previous = savedSnapshot;
            enterStage("input-scan");
            var lookups = new Dictionary<string, HashSet<string>>();
            var linked = new HashSet<string>(StringComparer.Ordinal);
            HashSet<string> Lookup(MarkdownPreparedInput prepared)
            {
                if (lookups.TryGetValue(prepared.Facts.SourceId, out var keys)) return keys;
                foreach (var link in prepared.Facts.Links)
                    if (link.Target is { } target)
                        linked.Add(Path.GetFileName(MarkdownSymbolResolver.Unqualify(target)));
                return lookups[prepared.Facts.SourceId] = MarkdownSymbolResolver.LookupNames(prepared, token);
            }
            if (markdownReader is not null)
            {
                var offeredPlan = options.Plan!;
                var changed = offeredPlan.Changed.ToHashSet(StringComparer.Ordinal);
                var queries = new HashSet<string>(StringComparer.Ordinal);
                foreach (var path in offeredPlan.Inputs)
                {
                    if (!IsMarkdown(path) || !changed.Contains(Path.GetRelativePath(root, path).Replace('\\', '/')))
                        continue;
                    var input = await Capture(path, "markdown");
                    enterStage("markdown-extraction");
                    var prepared = PrepareInput(input, checked(offeredPlan.Generation + 1));
                    coldDocuments.Add(input.File.SourceId, prepared);
                    queries.UnionWith(Lookup(prepared));
                }
                previous = markdownReader.ForMarkdown(queries, linked, changed, token);
                if (previous.Graph.Generation != offeredPlan.Generation)
                    throw new CliIndexException("SOURCE_CHANGED_SINCE_STAGING");
            }
            if (previous is not null)
            {
                if (previous.DeferredCodeEdges is null) IndexSnapshotValidator.Validate(previous, token);
                if (previous.Graph.WorkspaceId != workspaceId)
                    throw new CliIndexException("CLI_WORKSPACE_MISMATCH");
            }
            generation = previous is null ? 1 : checked(previous.Graph.Generation + 1);
            plan = !options.AllowSemanticReuse || previous is null ? null
                : options.Plan is { } offered && offered.Generation == previous.Graph.Generation ? offered
                : IncrementalSyncPlanner.Scan(options, previous.Files, previous.Graph.Generation,
                    previous.OptionsHash, previous.ExternalInputs, token);
            if (plan is { Rebuild: false, Changed.Length: 0 })
                return new(previous!, () => { }) { SyncMode = "noop" };
            var markdownOnly = plan?.MarkdownOnly == true;
            if (markdownOnly && previous!.Documents.Count > 0 && previous.Graph.Markdown != MarkdownRuntimePin.Identity)
                throw new CliIndexException("INDEX_REBUILD_REQUIRED", "Run sharpdeps sync to update the Markdown index.");
            if (markdownOnly) syncMode = "markdown-delta";
            deltaPaths = (plan?.Changed ?? []).ToHashSet(StringComparer.Ordinal);
            var optionsHash = markdownOnly ? previous!.OptionsHash : IncrementalSyncPlanner.OptionsHash(options, root, target);
            Dictionary<string, SearchSymbol> classification;
            HarnessGraphEnvelope graph;
            IReadOnlyList<MarkdownSymbolCandidate> catalogSymbols;
            Dictionary<string, int> diagnostics;
            var savedSearch = new Dictionary<string, IndexSearchText>();
            var retainedDocuments = new List<IndexDocumentIdentity>();
            IndexFile[] retainedFiles = [];
            var directories = new Dictionary<string, long>(PathComparer);
            if (markdownOnly)
            {
                var saved = previous!;
                recipes = saved.Projects;
                external = saved.ExternalInputs;
                retainedFiles = saved.Files.Where(f => !f.Deleted && !deltaPaths.Contains(f.RelativePath)).ToArray();
                ReserveBytes(retainedFiles.Sum(f => f.ByteLength));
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
            {
                if (analyze == null) throw new CliIndexException("SOURCE_CHANGED_SINCE_STAGING");
                (classification, graph, catalogSymbols, diagnostics) = await analyze(this);
            }

            if (contentUpdate != null)
                return PreparePublication(contentUpdate);

            var sourceNodes = manifest.Values.Where(input => input.File.Kind != "javascript" &&
                (!markdownOnly || deltaPaths.Contains(input.File.RelativePath))).Select(input => new HarnessNode("cli-file:" + input.File.SourceId,
                HarnessNodeKind.SourceFile, input.File.RelativePath,
                input.File.Kind == "project" ? input.File.SourceId : workspaceId,
                new(input.File.SourceId, null, input.File.ContentHash, new(0, input.Text.Length)))).ToArray();
            graph = graph with { Nodes = Array.AsReadOnly(graph.Nodes.Concat(sourceNodes).ToArray()) };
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
                if (ids.Length > 1 || (ids.Length == 1 && string.IsNullOrWhiteSpace(ids[0].Source.Value)))
                    throw new CliIndexException("CLI_MARKDOWN_ID_INVALID");
                markdown.Add((input, prepared, ids.FirstOrDefault()?.Source.Value));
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
            var lookup = projections.Select(p => Lookup(p.Prepared)).ToArray();
            var indexedFiles = retainedFiles.Concat(manifest.Values.Select(i => i.File))
                .OrderBy(f => f.RelativePath, StringComparer.Ordinal).ToArray();
            var sources = linked.Count == 0 ? Array.Empty<IndexFile>()
                : indexedFiles.Where(f => f.Kind == "source" && linked.Contains(Path.GetFileName(f.RelativePath))).ToArray();
            if (projections.Count != 0 && names == null)
            {
                var needed = lookup.SelectMany(keys => keys).Concat(sources.Select(source => source.SourceId)).ToHashSet(StringComparer.Ordinal);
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
                    aliases = CodeAliases(root, directory, sources);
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
                    BindingHash = BindingHash(names!, keys, codeCatalog.Coverage, token),
                    Diagnostics = projection.ProjectionReasons.Concat(resolution.Reasons).Distinct(StringComparer.Ordinal).ToArray()
                };
            }
            if (resolutions.Length != 0) graph = MarkdownSymbolResolver.ProjectGraphs(graph, resolutions);
            if (markdownOnly && previous!.Partition != null)
            {
                var selected = graph.Edges.Select(e => e.TargetOccurrenceId).OfType<string>().ToHashSet();
                graph = graph with { SymbolOccurrences = graph.SymbolOccurrences.Where(o => selected.Contains(o.Id)).ToArray() };
                catalogSymbols = [];
            }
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
                search = MakeSearch(graph, indexedFiles, projections.Select(p => p.Projection), classification, savedSearch,
                    markdownOnly ? previous!.DeferredSearchLength : null);
            var generatedBodies = markdownOnly ? previous!.StoredGeneratedBodies
                : manifest.Values.Where(i => i.File.Kind == IndexFileKinds.GeneratedSource)
                    .Select(i => new IndexGeneratedBody(i.File.SourceId, i.Text))
                    .OrderBy(b => b.SourceId, StringComparer.Ordinal).ToArray();
            var packageBodies = markdownOnly ? previous!.StoredPackageBodies
                : manifest.Values.Where(i => i.File.Kind == IndexFileKinds.PackageSource)
                    .Select(i => new IndexPackageBody(i.File.SourceId, i.Text))
                    .OrderBy(b => b.SourceId, StringComparer.Ordinal).ToArray();
            var snapshot = new IndexSnapshot(graph, indexedFiles,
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

            CliIndexBuild PreparePublication(IndexSnapshot snapshot)
            {
                if (!stagedPackages && verifyPackages != null)
                    using (PhaseMetrics.Measure("package.verify-staging"))
                        verifyPackages(token);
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
                        verifyPackages?.Invoke(publicationToken);
                })
                {
                    SyncMode = syncMode,
                    ChangedPaths = deltaPaths.ToArray(),
                    PreviousSnapshot = previous,
                    MarkdownPrepareCalls = prepareCalls,
                    MarkdownPreparedCacheHits = preparedCacheHits
                };
            }
        }

        private (IndexDocumentIdentity Identity, MarkdownGraphProjection Projection, MarkdownPreparedInput Prepared)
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

        private MarkdownPreparedInput PrepareInput(InputText input, long epoch)
            => PrepareMarkdown(new(input.Text, options.WorkspaceUuid, Guid.NewGuid(), workspaceId,
                input.File.SourceId, input.File.ContentHash, snapshotId, epoch));

        private MarkdownPreparedInput PrepareMarkdown(MarkdownGraphRequest request)
        {
            using var prepareMetrics = PhaseMetrics.Measure("markdown.prepare");
            if (preparedCache is null)
            {
                prepareCalls++;
                return adapter.Prepare(request, true, token);
            }
            var prepared = preparedCache.Prepare(request, true, out var hit, token);
            if (hit)
                preparedCacheHits++;
            else
                prepareCalls++;
            return prepared;
        }

        private void ReserveBytes(long bytes)
        {
            var total = Interlocked.Add(ref inputBytes, bytes);
            if (total > IndexSnapshotValidator.MaximumInputTotalBytes)
                throw CliIndexDiagnostics.Budget("total-bytes", IndexSnapshotValidator.MaximumInputTotalBytes, total);
        }

        private Task<InputText> Capture(string path, string kind)
            => CaptureInput(InsideRoot(root, path), kind);

        private async Task<InputText> CaptureInput(string path, string kind)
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

        private async Task<InputText> CaptureNew(string path, string relative, string kind, CancellationToken cancellation)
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

    internal static Task<Inventory> DiscoverInputs(string root, string indexPath, CancellationToken token)
        => Task.Run(() => IsGitWorkspace(root)
            ? TrackedInventory(root, token) ?? GitInventory(root, token)
            : LocalInventory(root, indexPath, token), token);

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
        var files = new Dictionary<string, FileInfo>(StringComparer.Ordinal);
        var paths = WalkDirectories(root, indexPath, token, null, times, files).ToArray();
        return new(paths, false, Entries: files, DirectoryTimes: times);
    }

    private static IEnumerable<string> WalkDirectories(string root, string indexPath, CancellationToken token,
        IReadOnlySet<string>? outputs, Dictionary<string, long>? times = null, Dictionary<string, FileInfo>? files = null)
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
                else if (entry is FileInfo file && IsInput(path))
                {
                    files?.Add(Path.GetRelativePath(root, path).Replace(Path.DirectorySeparatorChar, '/'), file);
                    yield return path;
                }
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
        using var stream = WorkspaceFile.OpenRead(path, useAsync: true);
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
                $"Markdown input '{relativePath}' has {facts.Status} facts, {facts.Coverage.RawPositions} raw positions and {facts.Coverage.DecodedMapping} decoded mapping. " +
                string.Join(", ", facts.Diagnostics.Select(d => $"{d.Id} {d.Reason} {d.RawSpan}").Concat(
                    facts.Coverage.UnprojectedRegions.Select(r => $"missing {r.RawSpan}"))));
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
        if (previous.Documents.Count == 0 || previous.DocumentGraph?.Markdown != MarkdownRuntimePin.Identity ||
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
                foreach (var symbol in catalog.Names[key].OrderBy(s => s.FullName, StringComparer.Ordinal)
                    .ThenBy(s => s.NodeId, StringComparer.Ordinal).ThenBy(s => s.VariantId, StringComparer.Ordinal)
                    .ThenBy(s => s.SourceId, StringComparer.Ordinal))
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

    private static IReadOnlyDictionary<string, string> CodeAliases(string root, string documentDirectory, IEnumerable<IndexFile> sources)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var input in sources)
        {
            // The shared link target is relative to this document, not implicitly to workspace root.
            var local = Path.GetRelativePath(documentDirectory, Path.Combine(root, input.RelativePath)).Replace('\\', '/');
            Add(local);
            if (!local.StartsWith("../", StringComparison.Ordinal))
                Add("./" + local);
            void Add(string alias)
            {
                if (result.TryGetValue(alias, out var old) && old != input.SourceId)
                    throw new CliIndexException("CLI_CODE_ALIAS_AMBIGUOUS");
                result[alias] = input.SourceId;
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
        IReadOnlyList<IndexFile> files, IEnumerable<MarkdownGraphProjection> markdown,
        IReadOnlyDictionary<string, SearchSymbol> classification, IReadOnlyDictionary<string, IndexSearchText> saved,
        long? deferredLength)
    {
        var bySource = files.ToDictionary(f => f.SourceId);
        var locations = new Dictionary<string,string>(StringComparer.Ordinal);
        if (!deferredLength.HasValue)
        {
            foreach (var occurrence in graph.SymbolOccurrences)
                foreach (var site in occurrence.Declarations ?? (occurrence.Location is { } location ? [location] : []))
                {
                    var path = bySource[site.SourceId].RelativePath;
                    if (!locations.TryGetValue(occurrence.LogicalSymbolId, out var first) || string.CompareOrdinal(path, first) < 0)
                        locations[occurrence.LogicalSymbolId] = path;
                }
        }
        var fields = markdown.SelectMany(m => m.SearchFields).GroupBy(s => s.NodeId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.ToArray(), StringComparer.Ordinal);
        var result = new List<IndexSearchText>(graph.Nodes.Count);
        foreach (var node in graph.Nodes)
        {
            if (deferredLength.HasValue && (node.Location == null || bySource[node.Location.SourceId].Kind != "markdown"))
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
            var path = node.Location is { } location ? bySource[location.SourceId].RelativePath : locations.GetValueOrDefault(node.Id) ?? "";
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
