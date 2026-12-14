using SharpDeps.Analysis.Contracts;
using SharpDeps.Analysis.Core.Diagnostics;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.MSBuild;
using SharpDeps.Analysis.Core.Identity;
using SharpDeps.Analysis.Core.Xml;
using SharpDeps.Analysis.Core.Paths;

namespace SharpDeps.Analysis.Roslyn;

public sealed record SemanticLoadOptions(
    string TargetPath,
    string Configuration = "Debug",
    string? Platform = null,
    int TimeoutSeconds = 180,
    IReadOnlyList<ProjectVariantSelection>? ProjectVariants = null)
{
    internal IReadOnlySet<string>? SelectedProjectPaths { get; init; }
    internal string? SelectedTargetFramework { get; init; }
}

public sealed record ProjectVariantSelection(string ProjectLogicalId, string TargetFramework);

/// <summary>
/// Result of a semantic load: the probe report, the per-variant compilations the
/// collectors analyze, and the "assembly name → defining variant"
/// map the symbol resolver needs. Compilations are keyed by variant key.
/// </summary>
public sealed record SemanticLoadResult(
    SemanticProbeReport Report,
    IReadOnlyDictionary<string, Compilation> Compilations,
    IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> DefiningVariantByAssembly,
    IReadOnlyList<GeneratedSourceDocumentInfo> GeneratedDocuments);

/// <summary>
/// Loads a solution or project with MSBuildWorkspace and reports what was actually
/// read: per-variant TFM, documents, generated documents, compilation state, and how
/// each ProjectReference resolved to a target variant.
/// </summary>
/// <remarks>
/// Requires <see cref="SemanticEnvironment.TryRegister"/> to have succeeded first.
/// Loading evaluates MSBuild project files and runs design-time builds, so it writes
/// to the projects' obj directories and may run build logic; the caller is
/// responsible for the workspace-trust decision.
///
/// The load never writes to project files: transitive project references are added to
/// the in-memory compilations only. (MSBuildWorkspace.TryApplyChanges persists project
/// changes to disk, so it is not used.)
/// </remarks>
public static class SemanticLoader
{
    /// <summary>Document paths are evidence, but a report must stay small.</summary>
    internal const int MaxDocumentPaths = 100;

    /// <summary>
    /// Generated content is retained with the analysis result; one document above this
    /// stays in the report as a hash only, and the limitation says so.
    /// </summary>
    private const int MaxGeneratedDocumentChars = 1 << 20;

    /// <summary>
    /// Compiler errors the user can act on. Restore and language-version problems are
    /// turned into named limitations instead of a bare error count.
    /// </summary>
    private static readonly Dictionary<string, string> ErrorHints = new(StringComparer.OrdinalIgnoreCase)
    {
        ["CS0246"] = "resolve",
        ["CS0234"] = "resolve",
        ["CS1069"] = "resolve",
        ["CS1705"] = "resolve",
        ["CS8630"] = "language",
        ["CS8400"] = "language",
        ["CS9058"] = "language"
    };

    public static async Task<SemanticLoadResult> LoadAsync(
        SemanticLoadOptions options,
        CancellationToken cancellationToken = default)
    {
        using var loaded = await LoadCandidateAsync(options, cancellationToken);
        return loaded.Result;
    }

    internal static async Task<SemanticColdLoad> LoadCandidateAsync(
        SemanticLoadOptions options,
        CancellationToken cancellationToken = default, DesignTimeSolution.Evaluation? prepared = null,
        ProjectBuildRecipeCache? compiler = null)
    {
        using var loadMetrics = PhaseMetrics.Measure("semantic.load");
        if (!Microsoft.Build.Locator.MSBuildLocator.IsRegistered)
        {
            throw new InvalidOperationException(
                "MSBuild is not registered. Call SemanticEnvironment.TryRegister before loading.");
        }

        var targetPath = Path.GetFullPath(options.TargetPath);
        if (!File.Exists(targetPath))
        {
            throw new FileNotFoundException($"Analysis target was not found: {targetPath}", targetPath);
        }

        if (SolutionFilterTarget.IsFilter(targetPath))
        {
            var filter = SolutionFilterTarget.Read(targetPath);
            targetPath = filter.ParentPath;
            var selected = filter.Projects.Where(ProjectPaths.LooksLikeProjectPath).ToHashSet(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            if (selected.Count == 0)
                throw new InvalidDataException("The .slnf filter must select at least one supported project.");
            options = options with { TargetPath = targetPath, SelectedProjectPaths = selected };
        }

        var properties = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Configuration"] = options.Configuration
        };
        if (!string.IsNullOrWhiteSpace(options.Platform))
        {
            properties["Platform"] = options.Platform;
        }

        var diagnostics = new ConcurrentQueue<WorkspaceDiagnostic>();
        static ProbeDiagnostic Describe(WorkspaceDiagnostic diagnostic) => new(diagnostic.Kind.ToString(), diagnostic.Message);
        var limitations = new List<ProbeLimitation>();

        var owner = new Lazy<MSBuildWorkspace>(() =>
        {
            var created = MSBuildWorkspace.Create(properties);
            created.RegisterWorkspaceFailedHandler(args => diagnostics.Enqueue(args.Diagnostic));
            return created;
        });

        MSBuildWorkspace? workspace = null;
        Solution solution;
        try
        {
            using var progress = SemanticLoadMetrics.TryCreate();
            DesignTimeSolution.Command[]? commands = null;
            using (PhaseMetrics.Measure("semantic.msbuild-open"))
            {
                var loading = SemanticEnvironment.SupportsThreadedBuild && options.SelectedProjectPaths is not { Count: > 0 }
                    ? Task.Run(() => DesignTimeSolution.TryBuild(properties, targetPath, progress, cancellationToken, prepared), cancellationToken)
                    : null;
                try
                {
                    if (loading is null || compiler is null || options.ProjectVariants is { Count: > 0 })
                        workspace = owner.Value;
                }
                finally
                {
                    if (loading is not null) commands = await loading;
                }
            }
            if (workspace is null && commands is not null && compiler is not null)
            {
                using var compileMetrics = PhaseMetrics.Measure("semantic.compiler");
                if (await compiler.TryLoadAsync(commands, options, cancellationToken) is { } direct)
                    return direct;
            }
            using (PhaseMetrics.Measure("semantic.workspace-open"))
            {
                workspace ??= owner.Value;
                var inProcess = commands is null ? null : DesignTimeSolution.TryOpen(commands, workspace, cancellationToken);
                solution = inProcess ?? await OpenAsync(workspace, targetPath, options.SelectedProjectPaths, progress, cancellationToken);
            }
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            limitations.Add(new ProbeLimitation("semantic.loadFailed", error.Message, null));
            workspace?.Dispose();
            var failures = diagnostics.Select(Describe).ToArray();
            return new SemanticColdLoad(null, null, options, failures, new SemanticLoadResult(
                new SemanticProbeReport(
                    SchemaVersion: "semantic-probe-1",
                    CreatedAt: DateTimeOffset.UtcNow.ToString("O"),
                    Environment: SemanticEnvironment.Describe(Path.GetDirectoryName(targetPath) ?? targetPath),
                    TargetPath: targetPath,
                    Configuration: options.Configuration,
                    Profile: new SemanticProfileInfo(options.Configuration, options.Platform, string.Empty, []),
                    Variants: [],
                    References: [],
                    Diagnostics: failures,
                    Limitations: limitations,
                    Coverage: new ProbeCoverage(0, 0, 0, 0, 0, 0)),
                new Dictionary<string, Compilation>(),
                new Dictionary<string, IReadOnlyDictionary<string, string>>(),
                []));
        }
        catch
        {
            workspace?.Dispose();
            throw;
        }

        try
        {
            var selected = SelectVariants(solution, options);
            var omitted = options.SelectedProjectPaths is { Count: > 0 }
                ? solution.ProjectIds.Except(selected.ProjectIds).ToHashSet() : [];
            // An unattributed MSBuild failure can belong to a required dependency. Keep it.
            var relevant = diagnostics.Where(diagnostic => diagnostic switch
            {
                DocumentDiagnostic document => !omitted.Contains(document.DocumentId.ProjectId),
                ProjectDiagnostic project => !omitted.Contains(project.ProjectId),
                _ => true
            }).Select(Describe);
            var result = await EvaluateAsync(selected, options, relevant, cancellationToken);
            return new SemanticColdLoad(workspace, selected, options, result.Report.Diagnostics, result);
        }
        catch
        {
            workspace.Dispose();
            throw;
        }
    }

    private static Solution SelectVariants(Solution solution, SemanticLoadOptions options)
    {
        var targetPath = Path.GetFullPath(options.TargetPath);
        if (options.SelectedProjectPaths is { Count: > 0 } paths)
        {
            // Keep each selected compilation's actual reference variants, which can target a different TFM.
            var graph = solution.GetProjectDependencyGraph();
            var closure = new HashSet<ProjectId>();
            foreach (var project in solution.Projects.Where(p => p.FilePath is not null && paths.Contains(p.FilePath)
                         && (options.SelectedTargetFramework is null || TryGetTargetFramework(p) == options.SelectedTargetFramework)))
            {
                closure.Add(project.Id);
                closure.UnionWith(graph.GetProjectsThatThisProjectTransitivelyDependsOn(project.Id));
            }
            foreach (var id in solution.ProjectIds.Where(id => !closure.Contains(id)).ToArray())
                solution = solution.RemoveProject(id);
        }
        if (options.ProjectVariants is { Count: > 0 })
        {
            var root = Path.GetDirectoryName(targetPath)!;
            var rootId = Identity.WorkspaceRootId(root);
            var requested = options.ProjectVariants.ToDictionary(item => item.ProjectLogicalId, item => item.TargetFramework);
            string LogicalId(Project project) => Identity.ProjectLogicalId(rootId, Path.GetRelativePath(root, project.FilePath!));
            var csharp = solution.Projects.Where(project => project.Language == LanguageNames.CSharp && project.FilePath is not null).ToArray();
            foreach (var request in requested)
            {
                if (!csharp.Any(project => LogicalId(project) == request.Key && TryGetTargetFramework(project) == request.Value))
                    throw new InvalidOperationException($"The requested project/TFM is not available: {request.Key} / {request.Value}.");
            }
            var selected = csharp.Where(project => !requested.TryGetValue(LogicalId(project), out var tfm)
                || TryGetTargetFramework(project) == tfm).Select(project => project.Id).ToHashSet();
            foreach (var project in csharp.Where(project => selected.Contains(project.Id)))
            {
                if (project.ProjectReferences.Any(reference => !selected.Contains(reference.ProjectId)
                    && csharp.Any(candidate => candidate.Id == reference.ProjectId)))
                    throw new InvalidOperationException($"The selected TFMs conflict with evaluated ProjectReferences in '{project.Name}'. Choose compatible TFMs or Automatic.");
            }
            foreach (var project in csharp.Where(project => !selected.Contains(project.Id))) solution = solution.RemoveProject(project.Id);
        }

        return solution;
    }

    internal static async Task<SemanticLoadResult> EvaluateAsync(Solution solution,
        SemanticLoadOptions options, IEnumerable<ProbeDiagnostic> loadDiagnostics,
        CancellationToken cancellationToken)
    {
        var targetPath = Path.GetFullPath(options.TargetPath);
        var limitations = new List<ProbeLimitation>();
        var addedReferences = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var errors = new ConcurrentDictionary<string, Diagnostic[]>(StringComparer.OrdinalIgnoreCase);
        var compilations = await BuildCompilationsAsync(
            solution,
            options,
            addedReferences,
            errors,
            limitations,
            cancellationToken);

        var variants = new List<ProjectVariantInfo>();
        var references = new List<ReferenceEdgeInfo>();
        var unresolvedReferences = 0;
        var errorHints = new List<(string Project, string Hint, string Id, string Message)>();
        var loadedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var generatedDocuments = new List<GeneratedSourceDocumentInfo>();

        foreach (var project in solution.Projects.OrderBy(entry => entry.Name, StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();

            var targetFramework = TryGetTargetFramework(project);
            var variantKey = VariantKeyFor(project, options);

            if (project.FilePath is not null)
            {
                loadedPaths.Add(Path.GetFullPath(project.FilePath));
            }

            if (targetFramework is not null
                && TryReadNameSuffix(project.Name, out var nameTargetFramework)
                && !string.Equals(nameTargetFramework, targetFramework, StringComparison.OrdinalIgnoreCase))
            {
                limitations.Add(
                    new ProbeLimitation(
                        "semantic.variantNameMismatch",
                        $"The workspace name '{project.Name}' suggests TFM {nameTargetFramework}, "
                        + $"but the evaluated symbols say {targetFramework}. The variant is reported as unresolved data.",
                        1));
            }

            var generatedCount = 0;
            string? generatedError = null;
            try
            {
                using var generatedMetrics = PhaseMetrics.Measure("semantic.generated-documents");
                var projectDocuments = await project.GetSourceGeneratedDocumentsAsync(cancellationToken);
                foreach (var generated in projectDocuments.OrderBy(
                             entry => entry.FilePath,
                             StringComparer.Ordinal))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    generatedDocuments.Add(
                        await DescribeGeneratedDocumentAsync(
                            generated,
                            variantKey,
                            project.Name,
                            limitations,
                            cancellationToken));
                    generatedCount++;
                }
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                generatedError = error.Message;
                limitations.Add(
                    new ProbeLimitation(
                        "semantic.generatedDocumentsUnavailable",
                        $"Source-generated documents could not be read for '{project.Name}': {error.Message}",
                        1));
            }

            PhaseMetrics.Count("generated.documents", generatedCount);
            var documentPaths = new List<string>();
            foreach (var document in project.Documents.OrderBy(entry => entry.FilePath, StringComparer.Ordinal))
            {
                if (documentPaths.Count >= MaxDocumentPaths)
                {
                    break;
                }

                documentPaths.Add(ToProjectRelativePath(project, document.FilePath));
            }

            var compilationObtained = errors.TryGetValue(variantKey, out var diagnosticsForProject);
            var errorDiagnostics = diagnosticsForProject?.Length ?? 0;
            string? firstCompilerErrorCode = diagnosticsForProject?.FirstOrDefault()?.Id;
            if (diagnosticsForProject is { Length: > 0 })
            {
                foreach (var diagnostic in diagnosticsForProject)
                    if (ErrorHints.TryGetValue(diagnostic.Id, out var hint))
                        errorHints.Add((project.Name, hint, diagnostic.Id, diagnostic.GetMessage()));

                var sampleErrors = diagnosticsForProject.Take(3).Select(d => d.Id + ": " + d.GetMessage());
                limitations.Add(
                    new ProbeLimitation(
                        "semantic.compilationErrors",
                        $"'{project.Name}' ({targetFramework ?? "unknown TFM"}) has {errorDiagnostics} error diagnostic(s): "
                        + string.Join(" | ", sampleErrors),
                        errorDiagnostics));
            }

            variants.Add(
                new ProjectVariantInfo(
                    ProjectName: project.Name,
                    ProjectPath: project.FilePath ?? string.Empty,
                    TargetFramework: targetFramework,
                    Configuration: options.Configuration,
                    VariantKey: variantKey,
                    LoadState: "loaded",
                    DocumentCount: project.DocumentIds.Count,
                    Documents: documentPaths,
                    DocumentsTruncated: project.DocumentIds.Count > documentPaths.Count,
                    GeneratedDocumentCount: generatedCount,
                    GeneratedDocumentError: generatedError,
                    MetadataReferenceCount: project.MetadataReferences.Count,
                    AddedTransitiveReferences: addedReferences.GetValueOrDefault(variantKey),
                    CompilationObtained: compilationObtained,
                    ErrorDiagnosticCount: errorDiagnostics,
                    FailureReason: null,
                    Kind: ReadProjectKind(project.FilePath, project.Name, project.CompilationOptions?.OutputKind, limitations)) { FirstCompilerErrorCode = firstCompilerErrorCode });

            foreach (var reference in project.ProjectReferences)
            {
                var target = solution.GetProject(reference.ProjectId);
                if (target is null)
                {
                    unresolvedReferences++;
                    continue;
                }

                var targetFrameworkValue = TryGetTargetFramework(target);
                string resolution;
                string? note;
                if (targetFramework is null || targetFrameworkValue is null)
                {
                    resolution = "unresolved";
                    note = "A TFM is missing on the source or target project.";
                    unresolvedReferences++;
                }
                else
                {
                    ProjectVariantResolver.ResolveReferenceTarget(
                        targetFramework,
                        [targetFrameworkValue],
                        out resolution,
                        out note);
                    if (resolution == "unresolved")
                    {
                        unresolvedReferences++;
                    }
                }

                references.Add(
                    new ReferenceEdgeInfo(
                        SourceVariantKey: variantKey,
                        SourceProjectName: project.Name,
                        SourceTargetFramework: targetFramework ?? "(not specified)",
                        TargetProjectName: target.Name,
                        TargetProjectPath: target.FilePath ?? string.Empty,
                        TargetVariantKey: ProjectVariantResolver.VariantKey(
                            target.FilePath ?? target.Name,
                            targetFrameworkValue,
                            options.Configuration,
                            options.Platform),
                        TargetTargetFramework: targetFrameworkValue,
                        Resolution: resolution,
                        Note: note));
            }
        }

        // Transitive references live only in the compilations: report them as edges so
        // the model can distinguish them from declared ProjectReference items.
        foreach (var (variantKey, count) in addedReferences)
        {
            if (count > 0)
            {
                limitations.Add(new ProbeLimitation(
                    "semantic.transitiveReferencesAdded",
                    "MSBuildWorkspace exposes direct ProjectReferences only; the transitively referenced projects the "
                    + "compiler would see were added to the in-memory compilations (project files are not modified).",
                    count));
            }
        }

        // Projects the workspace could not load at all are reported as failed instead of
        // silently disappearing from the model.
        var diagnostics = loadDiagnostics.ToArray();
        foreach (var (path, message) in CollectFailedProjects(diagnostics))
        {
            if (loadedPaths.Contains(path))
            {
                for (var i = 0; i < variants.Count; i++)
                    if (string.Equals(Path.GetFullPath(variants[i].ProjectPath), path, StringComparison.OrdinalIgnoreCase))
                        variants[i] = variants[i] with { LoadState = "failed", FailureReason = message };
                continue;
            }

            variants.Add(
                new ProjectVariantInfo(
                    ProjectName: Path.GetFileNameWithoutExtension(path),
                    ProjectPath: path,
                    TargetFramework: null,
                    Configuration: options.Configuration,
                    VariantKey: ProjectVariantResolver.VariantKey(path, null, options.Configuration, options.Platform),
                    LoadState: "failed",
                    DocumentCount: 0,
                    Documents: [],
                    DocumentsTruncated: false,
                    GeneratedDocumentCount: 0,
                    GeneratedDocumentError: null,
                    MetadataReferenceCount: 0,
                    AddedTransitiveReferences: 0,
                    CompilationObtained: false,
                    ErrorDiagnosticCount: 0,
                    FailureReason: message));
        }

        AddActionableDiagnostics(errorHints, limitations);

        if (solution.Projects.Any(project => project.Language != LanguageNames.CSharp))
        {
            var otherLanguages = solution.Projects
                .Where(project => project.Language != LanguageNames.CSharp)
                .Select(project => project.Language)
                .Distinct()
                .OrderBy(language => language, StringComparer.Ordinal)
                .ToArray();
            limitations.Add(
                new ProbeLimitation(
                    "semantic.nonCSharpProjects",
                    $"Non-C# projects are out of the semantic scope: {string.Join(", ", otherLanguages)}.",
                    solution.Projects.Count(project => project.Language != LanguageNames.CSharp)));
        }

        if (diagnostics.Length > 0)
        {
            limitations.Add(
                new ProbeLimitation(
                    "semantic.workspaceDiagnostics",
                    "The workspace reported failures while loading; see diagnostics for details.",
                    diagnostics.Length));
        }

        var loaded = variants.Count(variant => variant.LoadState == "loaded");
        var failed = variants.Count(variant => variant.LoadState == "failed");

        var report = new SemanticProbeReport(
            SchemaVersion: "semantic-probe-1",
            CreatedAt: DateTimeOffset.UtcNow.ToString("O"),
            Environment: SemanticEnvironment.Describe(Path.GetDirectoryName(targetPath) ?? targetPath),
            TargetPath: targetPath,
            Configuration: options.Configuration,
            Profile: BuildProfile(solution, options),
            Variants: variants,
            References: references,
            Diagnostics: diagnostics,
            Limitations: limitations,
            Coverage: new ProbeCoverage(
                Discovered: loaded + failed,
                Loaded: loaded,
                Analyzed: loaded,
                Failed: failed,
                Skipped: 0,
                Unresolved: unresolvedReferences));

        using var referenceMetrics = PhaseMetrics.Measure("semantic.reference-map");
        var referenceMap = Symbols.SemanticReferenceMap.Build(
            solution,
            project => VariantKeyFor(project, options));

        return new SemanticLoadResult(report, compilations, referenceMap, generatedDocuments);
    }

    /// <summary>
    /// Reads one generated document while the workspace is alive. The content is kept
    /// with the analysis result; a document above the retention budget is reported by
    /// hash only, so the caller can still show that it existed.
    /// </summary>
    private static async Task<GeneratedSourceDocumentInfo> DescribeGeneratedDocumentAsync(
        Document document,
        string variantKey,
        string projectName,
        List<ProbeLimitation> limitations,
        CancellationToken cancellationToken)
    {
        var hintName = string.IsNullOrWhiteSpace(document.Name)
            ? Path.GetFileName(document.FilePath ?? string.Empty)
            : document.Name;

        try
        {
            var text = await document.GetTextAsync(cancellationToken);
            return DescribeGeneratedDocument(text.ToString(), hintName, document.FilePath, variantKey, projectName, limitations);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            limitations.Add(new ProbeLimitation(
                "semantic.generatedDocumentContentUnavailable",
                $"The content of the generated document '{hintName}' in '{projectName}' could not be read: "
                + error.Message,
                1));
            return new GeneratedSourceDocumentInfo(
                variantKey,
                projectName,
                hintName,
                document.FilePath,
                "unavailable",
                0,
                null,
                false,
                GeneratorIdentityOf(document.FilePath, hintName));
        }
    }

    internal static GeneratedSourceDocumentInfo DescribeGeneratedDocument(string content, string hintName,
        string? path, string variantKey, string projectName, List<ProbeLimitation> limitations)
    {
        var byteLength = System.Text.Encoding.UTF8.GetByteCount(content);
        var hash = Convert.ToHexString(
            System.Security.Cryptography.SHA256.HashData(
                System.Text.Encoding.UTF8.GetBytes(content))).ToLowerInvariant();
        var truncated = content.Length > MaxGeneratedDocumentChars;
        if (truncated)
        {
            limitations.Add(new ProbeLimitation(
                "semantic.generatedDocumentTooLarge",
                $"The generated document '{hintName}' in '{projectName}' exceeds the retained-content budget; "
                + "the analysis keeps its hash only.",
                1));
        }

        return new GeneratedSourceDocumentInfo(
            variantKey,
            projectName,
            hintName,
            path,
            hash,
            byteLength,
            truncated ? null : content,
            truncated,
            GeneratorIdentityOf(path, hintName));
    }

    /// <summary>
    /// The identity of the generator that produced a document, read from the
    /// workspace's generated file path: .../&lt;generator assembly&gt;/&lt;generator
    /// type&gt;/&lt;hint&gt;. The hint may itself contain '/', so the whole hint tail
    /// of the path is matched, not only its last segment. A path in any other shape
    /// stays unidentified (empty) rather than guessed; the document registry refuses
    /// such a document instead of merging it with another one.
    /// </summary>
    internal static string GeneratorIdentityOf(string? filePath, string hintName)
    {
        var path = filePath?.Replace('\\', '/');
        if (path is null) return string.Empty;
        var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var hintSegments = hintName.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (hintSegments.Length == 0 || segments.Length < hintSegments.Length + 2)
        {
            return string.Empty;
        }

        var offset = segments.Length - hintSegments.Length;
        for (var index = 0; index < hintSegments.Length; index++)
        {
            if (!string.Equals(segments[offset + index], hintSegments[index], StringComparison.OrdinalIgnoreCase))
            {
                return string.Empty;
            }
        }

        return segments[offset - 2] + "/" + segments[offset - 1];
    }

    internal static string ReadProjectKind(string? path, string name, OutputKind? output, List<ProbeLimitation> limitations)
    {
        if (path is null) return "unknown";
        try
        {
            var root = XDocument.Load(path).Root;
            if (root is null) return "unknown";
            var outputType = output switch
            {
                OutputKind.ConsoleApplication => "Exe",
                OutputKind.WindowsApplication => "WinExe",
                _ => null
            };
            return ProjectKindDetection.FromProjectXml(
                Path.GetFileNameWithoutExtension(path), root, outputType);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Xml.XmlException)
        {
            limitations.Add(new ProbeLimitation("semantic.projectKindUnavailable",
                $"Project kind could not be read for '{name}': {error.Message}", 1));
            return "unknown";
        }
    }

    private static async Task<IReadOnlyDictionary<string, Compilation>> BuildCompilationsAsync(
        Solution solution,
        SemanticLoadOptions options,
        Dictionary<string, int> addedReferences,
        ConcurrentDictionary<string, Diagnostic[]> errors,
        List<ProbeLimitation> limitations,
        CancellationToken cancellationToken)
    {
        var pending = solution.Projects.Where(p => p.Language == LanguageNames.CSharp).ToDictionary(p => p.Id);
        var builds = new Dictionary<ProjectId, Task<Compilation?>>(pending.Count);
        var result = new ConcurrentDictionary<string, Compilation>(StringComparer.OrdinalIgnoreCase);
        var transitive = new ConcurrentDictionary<string, int>();
        var diagnostics = new List<Task>(pending.Count);
        using var slots = new SemaphoreSlim(Environment.ProcessorCount);
        try
        {
            while (pending.Count > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var wave = pending.Values.Where(p => p.ProjectReferences.All(r => !pending.ContainsKey(r.ProjectId))).ToArray();
                if (wave.Length == 0)
                {
                    limitations.Add(new("semantic.projectReferenceCycle", "Project reference cycle detected.", pending.Count));
                    wave = pending.Values.ToArray();
                }
                foreach (var project in wave)
                {
                    var key = VariantKeyFor(project, options);
                    var direct = project.ProjectReferences.Select(r => r.ProjectId).ToHashSet();
                    var parents = direct.Where(Scheduled).Select(id => builds[id]).ToArray();
                    var indirect = TransitiveClosure(solution, direct).Where(Scheduled).Select(id => builds[id]).ToArray();
                    var build = CompileAsync(project, key, parents, indirect);
                    builds.Add(project.Id, build);
                    diagnostics.Add(DiagnoseAsync(key, build));
                }
                foreach (var project in wave) pending.Remove(project.Id);
            }
        }
        finally
        {
            await Task.WhenAll(diagnostics);
        }
        foreach (var (key, count) in transitive.OrderBy(k => k.Key, StringComparer.Ordinal))
            addedReferences[key] = count;

        return result;

        bool Scheduled(ProjectId id) => !pending.ContainsKey(id) && builds.ContainsKey(id);

        async Task<Compilation?> CompileAsync(Project project, string key, Task<Compilation?>[] parents,
            Task<Compilation?>[] indirect)
        {
            await Task.WhenAll(parents);
            var dependencies = await Task.WhenAll(indirect);
            await slots.WaitAsync(cancellationToken);
            try
            {
                return await Task.Run(async () =>
                {
                    using var metrics = PhaseMetrics.Measure("semantic.compilation-get");
                    var compilation = await project.GetCompilationAsync(cancellationToken);
                    if (compilation is null) return null;
                    var additions = dependencies.OfType<Compilation>().Select(c => c.ToMetadataReference()).ToArray();
                    if (additions.Length != 0)
                    {
                        compilation = compilation.AddReferences(additions);
                        transitive[key] = additions.Length;
                    }
                    return compilation;
                }, cancellationToken);
            }
            finally
            {
                slots.Release();
            }
        }

        async Task DiagnoseAsync(string key, Task<Compilation?> build)
        {
            if (await build is not { } compilation) return;
            await Task.Run(() =>
            {
                using var metrics = PhaseMetrics.Measure("semantic.diagnostics");
                compilation = WithSemanticModelCache(compilation);
                result[key] = compilation;
                errors[key] = compilation.GetDiagnostics(cancellationToken)
                    .Where(d => d.Severity == DiagnosticSeverity.Error).ToArray();
            }, cancellationToken);
        }
    }

    internal static Compilation WithSemanticModelCache(Compilation compilation)
        => compilation.WithAnalyzers([], new CompilationWithAnalyzersOptions(
            new AnalyzerOptions([]), null, compilation.Options.ConcurrentBuild, false, compilation.Options.ReportSuppressedDiagnostics)).Compilation;

    private static IEnumerable<ProjectId> TransitiveClosure(Solution solution, IReadOnlySet<ProjectId> roots)
    {
        var queue = new Queue<ProjectId>(roots);
        var seen = new HashSet<ProjectId>(roots);
        while (queue.Count > 0)
        {
            var current = solution.GetProject(queue.Dequeue());
            if (current is null)
            {
                continue;
            }

            foreach (var reference in current.ProjectReferences)
            {
                if (!seen.Add(reference.ProjectId))
                {
                    continue;
                }

                queue.Enqueue(reference.ProjectId);
                yield return reference.ProjectId;
            }
        }
    }

    /// <summary>Maps diagnostic messages back to the project files they mention.</summary>
    private static IReadOnlyList<(string Path, string Message)> CollectFailedProjects(
        IReadOnlyList<ProbeDiagnostic> diagnostics)
    {
        var failures = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var pattern = new Regex(
            "(?:[A-Za-z]:[\\\\/]|/)[^\\r\\n\"']+?\\.(?:csproj|vbproj|fsproj|vcxproj)",
            RegexOptions.CultureInvariant);

        foreach (var diagnostic in diagnostics)
        {
            if (diagnostic.Kind != "Failure") continue;
            foreach (Match match in pattern.Matches(diagnostic.Message))
            {
                if (!failures.ContainsKey(match.Value))
                {
                    failures[match.Value] = diagnostic.Message;
                }
            }
        }

        return failures
            .OrderBy(entry => entry.Key, StringComparer.OrdinalIgnoreCase)
            .Select(entry => (entry.Key, entry.Value))
            .ToArray();
    }

    /// <summary>Turns raw compiler errors into named, actionable limitations.</summary>
    private static void AddActionableDiagnostics(
        IReadOnlyList<(string Project, string Hint, string Id, string Message)> hints,
        List<ProbeLimitation> limitations)
    {
        foreach (var group in hints.GroupBy(hint => hint.Hint, StringComparer.Ordinal))
        {
            var projects = group
                .Select(entry => entry.Project)
                .Distinct(StringComparer.Ordinal)
                .OrderBy(name => name, StringComparer.Ordinal)
                .ToArray();
            var ids = group
                .Select(entry => entry.Id)
                .Distinct(StringComparer.Ordinal)
                .OrderBy(id => id, StringComparer.Ordinal)
                .ToArray();
            var sample = group.First().Message;

            var (code, message) = group.Key switch
            {
                "resolve" => (
                    "semantic.referencesUnresolved",
                    $"Referenced packages or projects could not be resolved ({string.Join(", ", ids)}) for "
                    + $"{string.Join(", ", projects)}. Run `dotnet restore` for the target and analyze again; "
                    + "SharpDeps never restores automatically. Example: " + sample),
                "language" => (
                    "semantic.languageVersionUnsupported",
                    $"The projects use a C# feature the loaded compiler options reject ({string.Join(", ", ids)}) for "
                    + $"{string.Join(", ", projects)}. Check LangVersion and the SDK used for the analysis. Example: " + sample),
                _ => ("semantic.compilationHint", "Compilation diagnostics require attention. Example: " + sample)
            };

            limitations.Add(new ProbeLimitation(code, message, group.Count()));
        }
    }

    internal static SemanticProfileInfo BuildProfile(Solution solution, SemanticLoadOptions options)
    {
        var variants = solution.Projects
            .Where(project => project.Language == LanguageNames.CSharp)
            .OrderBy(project => project.Name, StringComparer.Ordinal)
            .Select(project => new SemanticVariantInfo(
                project.Name,
                project.FilePath ?? string.Empty,
                TryGetTargetFramework(project)))
            .ToArray();

        return BuildProfile(variants, options);
    }

    internal static SemanticProfileInfo BuildProfile(SemanticVariantInfo[] variants, SemanticLoadOptions options)
    {
        var profileHash = Identity.ProfileHash(
            options.Configuration,
            options.Platform,
            variants.Select(variant => (
                ProjectLogicalId: ProjectVariantResolver.VariantKey(
                    variant.ProjectPath,
                    variant.TargetFramework,
                    options.Configuration,
                    options.Platform),
                TargetFramework: variant.TargetFramework ?? string.Empty)));

        return new SemanticProfileInfo(options.Configuration, options.Platform, profileHash, variants);
    }

    /// <summary>Variant key of a loaded project: path + TFM + configuration + platform.</summary>
    internal static string VariantKeyFor(Project project, SemanticLoadOptions options)
        => ProjectVariantResolver.VariantKey(
            project.FilePath ?? project.Name,
            TryGetTargetFramework(project),
            options.Configuration,
            options.Platform);

    private static string ToProjectRelativePath(Project project, string? documentPath)
    {
        if (string.IsNullOrEmpty(documentPath))
        {
            return string.Empty;
        }

        var projectDirectory = Path.GetDirectoryName(project.FilePath ?? string.Empty);
        if (string.IsNullOrEmpty(projectDirectory))
        {
            return documentPath;
        }

        var relative = Path.GetRelativePath(projectDirectory, documentPath);
        return relative.Replace('\\', '/');
    }

    /// <summary>
    /// Roslyn does not expose the evaluated TFM on Project. Derive it from data
    /// MSBuild gave Roslyn: the TFM-specific preprocessor symbols first, then the
    /// output path segment. Return null when neither is available so the caller
    /// records an unresolved reference instead of guessing.
    /// </summary>
    private static string? TryGetTargetFramework(Project project)
    {
        // Keep platform and platform-version suffixes; NET10_0 alone cannot
        // distinguish net10.0 from net10.0-windows.
        var outputFramework = TargetFrameworkFromPath(project.OutputFilePath);
        if (outputFramework is not null)
        {
            return outputFramework;
        }
        if (TryReadNameSuffix(project.Name, out var namedFramework))
        {
            return namedFramework;
        }
        var symbols = (project.ParseOptions as Microsoft.CodeAnalysis.CSharp.CSharpParseOptions)
            ?.PreprocessorSymbolNames;
        if (symbols is not null)
        {
            foreach (var symbol in symbols.OrderBy(value => value, StringComparer.Ordinal))
            {
                var fromSymbol = TargetFrameworkFromSymbol(symbol);
                if (fromSymbol is not null)
                {
                    return fromSymbol;
                }
            }
        }

        return TargetFrameworkFromPath(project.OutputFilePath);
    }

    private static string? TargetFrameworkFromSymbol(string symbol)
    {
        var match = Regex.Match(
            symbol,
            "^NET(?<major>\\d+)_(?<minor>\\d+)$",
            RegexOptions.CultureInvariant);
        if (match.Success)
        {
            return $"net{match.Groups["major"].Value}.{match.Groups["minor"].Value}";
        }

        var standard = Regex.Match(
            symbol,
            "^NETSTANDARD(?<major>\\d+)_(?<minor>\\d+)$",
            RegexOptions.CultureInvariant);
        if (standard.Success)
        {
            return $"netstandard{standard.Groups["major"].Value}.{standard.Groups["minor"].Value}";
        }

        return null;
    }

    /// <summary>
    /// MSBuildWorkspace disambiguates multi-targeted projects by appending the TFM
    /// to the project name ("Domain(net10.0)"). It is only used as a cross-check
    /// against the evaluated symbols, never as the primary source.
    /// </summary>
    private static bool TryReadNameSuffix(string projectName, out string targetFramework)
    {
        targetFramework = string.Empty;
        var open = projectName.LastIndexOf('(');
        if (open < 0 || !projectName.EndsWith(')'))
        {
            return false;
        }

        var value = projectName[(open + 1)..^1];
        if (!Regex.IsMatch(
                value,
                "^(net\\d+\\.\\d+|netstandard\\d+\\.\\d+|netcoreapp\\d+\\.\\d+)(?:-[a-zA-Z0-9.]+)?$",
                RegexOptions.CultureInvariant))
        {
            return false;
        }

        targetFramework = value;
        return true;
    }

    internal static string? TargetFrameworkFromPath(string? outputFilePath)
    {
        if (string.IsNullOrWhiteSpace(outputFilePath))
        {
            return null;
        }

        var segments = outputFilePath.Replace('\\', '/').Split('/');
        for (var index = segments.Length - 1; index >= 0; index--)
        {
            var segment = segments[index];
            if (Regex.IsMatch(
                    segment,
                    "^(net\\d+\\.\\d+|netstandard\\d+\\.\\d+|netcoreapp\\d+\\.\\d+)(?:-[a-zA-Z0-9.]+)?$",
                    RegexOptions.CultureInvariant))
            {
                return segment;
            }
        }

        return null;
    }

    /// <summary>
    /// Opens the target with the matching workspace entry point. A single project
    /// file is opened as a project; solutions (including .slnx) as a solution.
    /// </summary>
    private static async Task<Solution> OpenAsync(
        MSBuildWorkspace workspace,
        string targetPath,
        IReadOnlySet<string>? selectedPaths,
        IProgress<ProjectLoadProgress>? progress,
        CancellationToken cancellationToken)
    {
        var extension = Path.GetExtension(targetPath);
        if (string.Equals(extension, ".csproj", StringComparison.OrdinalIgnoreCase)
            || string.Equals(extension, ".vbproj", StringComparison.OrdinalIgnoreCase)
            || string.Equals(extension, ".fsproj", StringComparison.OrdinalIgnoreCase))
        {
            var project = await workspace.OpenProjectAsync(targetPath, progress: progress, cancellationToken: cancellationToken);
            return project.Solution;
        }

        if (selectedPaths is not { Count: > 0 })
            return await workspace.OpenSolutionAsync(targetPath, progress: progress, cancellationToken: cancellationToken);

        // Roslyn reads the original solution and resolves its project references, without evaluating unrelated roots.
        var directory = Directory.CreateTempSubdirectory("sharpdeps-slnf-");
        var filter = Path.Combine(directory.FullName, "selected.slnf");
        try
        {
            var projects = selectedPaths.Select(path => Path.GetRelativePath(Path.GetDirectoryName(targetPath)!, path));
            await File.WriteAllTextAsync(filter, JsonSerializer.Serialize(new { solution = new { path = targetPath, projects } }),
                cancellationToken);
            return await workspace.OpenSolutionAsync(filter, progress: progress, cancellationToken: cancellationToken);
        }
        finally
        {
            File.Delete(filter);
            directory.Delete();
        }
    }
}
