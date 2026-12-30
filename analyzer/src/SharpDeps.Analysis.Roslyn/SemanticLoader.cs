using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.MSBuild;
using SharpDeps.Analysis.Core.Xml;
using SharpDeps.Analysis.Core.Paths;

namespace SharpDeps.Analysis.Roslyn;

public sealed record SemanticLoadOptions(
    string TargetPath,
    string Configuration = "Debug",
    string? Platform = null,
    int TimeoutSeconds = 180,
    IReadOnlyDictionary<string, string>? TargetFrameworks = null)
{
    internal IReadOnlySet<string>? SelectedProjectPaths { get; init; }
}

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
    private const int MaxGeneratedDocumentChars = 1 << 20;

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
        ProjectBuildRecipeCache? compiler = null, IReadOnlyDictionary<string, byte[]>? capturedSources = null,
        Task? inputsReady = null)
    {
        using var loadMetrics = PhaseMetrics.Measure("semantic.load");
        if (!Microsoft.Build.Locator.MSBuildLocator.IsRegistered)
            throw new InvalidOperationException("MSBuild is not registered. Call SemanticEnvironment.TryRegister before loading.");

        var targetPath = Path.GetFullPath(options.TargetPath);
        if (!File.Exists(targetPath))
            throw new FileNotFoundException($"Analysis target was not found: {targetPath}", targetPath);

        var paths = options.SelectedProjectPaths;
        if (SolutionFilterTarget.IsFilter(targetPath))
        {
            var filter = SolutionFilterTarget.Read(targetPath);
            targetPath = filter.ParentPath;
            var selected = filter.Projects.Where(ProjectPaths.LooksLikeProjectPath).ToHashSet(DesignTimeSolution.PathComparer);
            if (selected.Count == 0)
                throw new InvalidDataException("The .slnf filter must select at least one supported project.");
            paths = selected;
            options = options with { TargetPath = targetPath };
        }

        var properties = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["Configuration"] = options.Configuration };
        if (!string.IsNullOrWhiteSpace(options.Platform)) properties["Platform"] = options.Platform;
        var diagnostics = new ConcurrentQueue<WorkspaceDiagnostic>();
        static ProbeDiagnostic Describe(WorkspaceDiagnostic diagnostic) => new(diagnostic.Kind.ToString(), diagnostic.Message);

        MSBuildWorkspace CreateWorkspace()
        {
            var created = MSBuildWorkspace.Create(properties);
            created.RegisterWorkspaceFailedHandler(args => diagnostics.Enqueue(args.Diagnostic));
            return created;
        }

        MSBuildWorkspace? workspace = null;

        Solution solution;
        try
        {
            using var progress = SemanticLoadMetrics.TryCreate();
            DesignTimeSolution.Command[]? commands = null;
            using (PhaseMetrics.Measure("semantic.msbuild-open"))
            {
                var loading = SemanticEnvironment.SupportsThreadedBuild && paths is not { Count: > 0 }
                    ? Task.Run(() => DesignTimeSolution.TryBuildAsync(properties, targetPath, progress, cancellationToken, prepared), cancellationToken)
                    : null;
                try
                {
                    if (loading is null || compiler is null || options.TargetFrameworks is { Count: > 0 })
                        workspace = CreateWorkspace();
                }
                finally
                {
                    if (loading is not null) commands = await loading;
                }
            }
            if (inputsReady != null) await inputsReady;
            if (workspace is null && commands is not null && compiler is not null)
            {
                using var compileMetrics = PhaseMetrics.Measure("semantic.compiler");
                if (await compiler.TryLoadAsync(commands, options, cancellationToken, capturedSources) is { } direct)
                    return direct;
            }
            using (PhaseMetrics.Measure("semantic.workspace-open"))
            {
                workspace ??= CreateWorkspace();
                var inProcess = commands is null ? null : DesignTimeSolution.TryOpen(commands, workspace, cancellationToken);
                solution = inProcess ?? await OpenAsync(workspace, targetPath, paths, progress, cancellationToken);
            }
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            workspace?.Dispose();
            var report = new SemanticProbeReport(
                new SemanticProfileInfo(options.Configuration, options.Platform, string.Empty, []),
                [], [], diagnostics.Select(Describe).ToArray(),
                [new ProbeLimitation("semantic.loadFailed", error.Message, null)],
                0);
            return new(null, null, new(report,
                new Dictionary<string, Compilation>(),
                new Dictionary<string, IReadOnlyDictionary<string, string>>(), []));
        }
        catch
        {
            workspace?.Dispose();
            throw;
        }

        try
        {
            var selected = SelectVariants(solution, options, paths);
            var omitted = paths is { Count: > 0 }
                ? solution.ProjectIds.Except(selected.ProjectIds).ToHashSet() : [];
            // An unattributed MSBuild failure can belong to a required dependency. Keep it.
            var relevant = diagnostics.Where(diagnostic => diagnostic switch
            {
                DocumentDiagnostic document => !omitted.Contains(document.DocumentId.ProjectId),
                ProjectDiagnostic project => !omitted.Contains(project.ProjectId),
                _ => true
            }).Select(Describe);
            var result = await EvaluateAsync(selected, options, relevant, cancellationToken);
            return new(workspace, selected, result);
        }
        catch
        {
            workspace.Dispose();
            throw;
        }
    }

    private static Solution SelectVariants(Solution solution, SemanticLoadOptions options, IReadOnlySet<string>? paths)
    {
        if (paths is not { Count: > 0 } && options.TargetFrameworks is not { Count: > 0 }) return solution;
        var root = Path.GetDirectoryName(Path.GetFullPath(options.TargetPath))!;
        var targets = options.TargetFrameworks?.ToDictionary(t => Path.GetFullPath(t.Key, root),
            t => t.Value, DesignTimeSolution.PathComparer);
        bool Matches(Project p) => p.FilePath == null || targets == null ||
            !targets.TryGetValue(p.FilePath, out var tfm) || TryGetTargetFramework(p) == tfm;

        if (paths is { Count: > 0 })
        {
            var graph = solution.GetProjectDependencyGraph();
            var closure = new HashSet<ProjectId>();
            foreach (var project in solution.Projects.Where(p => p.FilePath != null && paths.Contains(p.FilePath) &&
                         (options.SelectedProjectPaths == null || Matches(p))))
            {
                closure.Add(project.Id);
                closure.UnionWith(graph.GetProjectsThatThisProjectTransitivelyDependsOn(project.Id));
            }
            foreach (var id in solution.ProjectIds.Where(id => !closure.Contains(id)).ToArray())
                solution = solution.RemoveProject(id);
        }
        if (options.SelectedProjectPaths is { Count: > 0 } || targets is not { Count: > 0 }) return solution;

        var projects = solution.Projects.Where(p => p.Language == LanguageNames.CSharp && p.FilePath != null).ToArray();
        var omitted = projects.Where(p => !Matches(p)).Select(p => p.Id).ToHashSet();
        var retained = projects.Where(p => !omitted.Contains(p.Id)).ToArray();
        var found = retained.Select(p => p.FilePath!).ToHashSet(DesignTimeSolution.PathComparer);
        foreach (var (path, framework) in targets)
            if (!found.Contains(path))
                throw new InvalidOperationException($"The requested project/TFM is not available: {path} / {framework}.");
        foreach (var project in retained)
            if (project.ProjectReferences.Any(r => omitted.Contains(r.ProjectId)))
                throw new InvalidOperationException($"The selected TFMs conflict with evaluated ProjectReferences in '{project.Name}'. Choose compatible TFMs or Automatic.");
        foreach (var id in omitted) solution = solution.RemoveProject(id);
        return solution;
    }

    internal static async Task<SemanticLoadResult> EvaluateAsync(Solution solution,
        SemanticLoadOptions options, IEnumerable<ProbeDiagnostic> loadDiagnostics,
        CancellationToken cancellationToken)
    {
        var projects = solution.Projects.OrderBy(project => project.Name, StringComparer.Ordinal).ToArray();
        var identities = projects.ToDictionary(project => project.Id, project => ResolveVariant(project, options));
        string KeyOf(Project project) => identities[project.Id].Key;
        var limitations = new List<ProbeLimitation>();
        Dictionary<ProjectId, HashSet<ProjectId>> dependencies;
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> referenceMap;
        using (PhaseMetrics.Measure("semantic.reference-map"))
            referenceMap = SemanticReferenceMap.Build(solution, KeyOf, out dependencies);
        var builds = await BuildCompilationsAsync(solution, KeyOf, dependencies, limitations, cancellationToken);

        var variants = new List<ProjectVariantInfo>();
        var references = new List<ReferenceEdgeInfo>();
        var unresolvedReferences = 0;
        var projectErrors = new List<(string Project, string? Framework, Diagnostic[] Errors)>();
        var generatedDocuments = new List<GeneratedSourceDocumentInfo>();

        var profile = new List<SemanticVariantInfo>();
        foreach (var project in projects)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var (targetFramework, variantKey) = identities[project.Id];
            if (project.Language == LanguageNames.CSharp)
                profile.Add(new(project.Name, project.FilePath ?? string.Empty, targetFramework));

            if (targetFramework != null && FrameworkFromName(project.Name) is { } named
                && !string.Equals(named, targetFramework, StringComparison.OrdinalIgnoreCase))
                limitations.Add(new("semantic.variantNameMismatch",
                    $"The workspace name '{project.Name}' suggests TFM {named}, "
                    + $"but the evaluated symbols say {targetFramework}. The variant is reported as unresolved data.", 1));

            var first = generatedDocuments.Count;
            var build = builds.GetValueOrDefault(variantKey);
            string? generatedError = null;
            try
            {
                using var metrics = PhaseMetrics.Measure("semantic.generated-documents");
                if (build?.Regenerated is { } outputs)
                {
                    foreach (var output in outputs.OrderBy(o => o.SyntaxTree.FilePath, StringComparer.Ordinal))
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        generatedDocuments.Add(DescribeGeneratedDocument(output.SourceText.ToString(), output.HintName,
                            output.SyntaxTree.FilePath, variantKey, project.Name, limitations.Add));
                    }
                }
                else
                {
                    var generated = await (build?.Project ?? project).GetSourceGeneratedDocumentsAsync(cancellationToken);
                    foreach (var document in generated.OrderBy(d => d.FilePath, StringComparer.Ordinal))
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        generatedDocuments.Add(await DescribeGeneratedDocumentAsync(document, variantKey, project.Name, limitations, cancellationToken));
                    }
                }
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                generatedError = error.Message;
                limitations.Add(new("semantic.generatedDocumentsUnavailable",
                    $"Source-generated documents could not be read for '{project.Name}': {error.Message}", 1));
            }

            var generatedCount = generatedDocuments.Count - first;
            PhaseMetrics.Count("generated.documents", generatedCount);
            if (build?.Errors is { Length: > 0 } errors)
                projectErrors.Add((project.Name, targetFramework, errors));

            var kind = ReadProjectKind(project.FilePath, project.Name, project.CompilationOptions?.OutputKind, limitations);
            variants.Add(new(project.Name, project.FilePath ?? string.Empty, targetFramework, options.Configuration,
                variantKey, "loaded", generatedCount, generatedError, build?.Added ?? 0, build != null,
                build?.Errors.Length ?? 0, null, kind)
            {
                FirstCompilerErrorCode = build?.Errors.FirstOrDefault()?.Id,
                CompilerSite = DiagnosticSite.From(build?.Errors.FirstOrDefault()?.Location)
            });

            foreach (var reference in project.ProjectReferences)
            {
                var target = solution.GetProject(reference.ProjectId);
                if (target is null)
                {
                    unresolvedReferences++;
                    continue;
                }

                var (targetFrameworkValue, targetKey) = identities[target.Id];
                var resolution = "unresolved";
                string? note = "A TFM is missing on the source or target project.";
                if (targetFramework is not null && targetFrameworkValue is not null)
                    ProjectVariantResolver.ResolveReferenceTarget(targetFramework, [targetFrameworkValue], out resolution, out note);
                if (resolution == "unresolved") unresolvedReferences++;

                references.Add(new(variantKey, project.Name, targetFramework ?? "(not specified)",
                    target.Name, target.FilePath ?? string.Empty, targetKey, targetFrameworkValue, resolution, note));
            }
        }

        foreach (var pair in builds.OrderBy(p => p.Key, StringComparer.Ordinal))
            if (pair.Value.Added > 0)
                limitations.Add(new("semantic.transitiveReferencesAdded",
                    "MSBuildWorkspace exposes direct ProjectReferences only; the transitively referenced projects the "
                    + "compiler would see were added to the in-memory compilations (project files are not modified).",
                    pair.Value.Added));

        var diagnostics = loadDiagnostics.ToArray();
        foreach (var (path, message) in CollectFailedProjects(diagnostics))
        {
            var matched = false;
            for (var i = 0; i < variants.Count; i++)
            {
                var variant = variants[i];
                if (variant.ProjectPath.Length == 0 ||
                    !string.Equals(Path.GetFullPath(variant.ProjectPath), path, StringComparison.OrdinalIgnoreCase)) continue;
                variants[i] = variant with { LoadState = "failed", FailureReason = message };
                matched = true;
            }
            if (matched) continue;
            var key = ProjectVariantResolver.VariantKey(path, null, options.Configuration, options.Platform);
            variants.Add(new(Path.GetFileNameWithoutExtension(path), path, null, options.Configuration, key,
                "failed", 0, null, 0, false, 0, message));
        }

        AddCompilationErrors(projectErrors, limitations.Add);

        var otherLanguages = projects.Select(p => p.Language).Where(language => language != LanguageNames.CSharp).ToArray();
        if (otherLanguages.Length > 0)
            limitations.Add(new("semantic.nonCSharpProjects",
                $"Non-C# projects are out of the semantic scope: {Names(otherLanguages)}.", otherLanguages.Length));
        if (diagnostics.Length > 0)
            limitations.Add(new("semantic.workspaceDiagnostics",
                "The workspace reported failures while loading; see diagnostics for details.", diagnostics.Length));

        var report = new SemanticProbeReport(BuildProfile(profile.ToArray(), options),
            variants, references, diagnostics, limitations, unresolvedReferences);
        var compilations = builds.ToDictionary(pair => pair.Key, pair => pair.Value.Compilation, StringComparer.OrdinalIgnoreCase);
        return new SemanticLoadResult(report, compilations, referenceMap, generatedDocuments);
    }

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
            return DescribeGeneratedDocument(text.ToString(), hintName, document.FilePath, variantKey, projectName, limitations.Add);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            limitations.Add(new ProbeLimitation(
                "semantic.generatedDocumentContentUnavailable",
                $"The content of the generated document '{hintName}' in '{projectName}' could not be read: "
                + error.Message,
                1));
            return new(variantKey, projectName, hintName, document.FilePath, "unavailable", 0, null, false,
                GeneratorIdentityOf(document.FilePath, hintName));
        }
    }

    internal static GeneratedSourceDocumentInfo DescribeGeneratedDocument(string content, string hintName,
        string? path, string variantKey, string projectName, Action<ProbeLimitation> reportIssue)
    {
        var bytes = Encoding.UTF8.GetBytes(content);
        var hash = Convert.ToHexStringLower(SHA256.HashData(bytes));
        var truncated = content.Length > MaxGeneratedDocumentChars;
        if (truncated)
            reportIssue(new("semantic.generatedDocumentTooLarge",
                $"The generated document '{hintName}' in '{projectName}' exceeds the retained-content budget; "
                + "the analysis keeps its hash only.", 1));

        return new(variantKey, projectName, hintName, path, hash, bytes.Length, truncated ? null : content,
            truncated, GeneratorIdentityOf(path, hintName));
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
        var offset = segments.Length - hintSegments.Length;
        return hintSegments.Length > 0 && offset >= 2 &&
            segments.AsSpan(offset).SequenceEqual(hintSegments, StringComparer.OrdinalIgnoreCase)
                ? segments[offset - 2] + "/" + segments[offset - 1] : string.Empty;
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

    private sealed record Build(Project Project, Compilation Compilation, Diagnostic[] Errors, int Added, GeneratedSourceResult[]? Regenerated);

    private static async Task<IReadOnlyDictionary<string, Build>> BuildCompilationsAsync(
        Solution solution, Func<Project, string> variantKey, Dictionary<ProjectId, HashSet<ProjectId>> dependencies,
        List<ProbeLimitation> limitations, CancellationToken token)
    {
        var pending = solution.Projects.Where(p => p.Language == LanguageNames.CSharp).ToDictionary(p => p.Id);
        var builds = new Dictionary<ProjectId, Task<Compilation?>>(pending.Count);
        var result = new ConcurrentDictionary<string, Build>(StringComparer.OrdinalIgnoreCase);
        var diagnostics = new List<Task>(pending.Count);
        using var slots = new SemaphoreSlim(Environment.ProcessorCount);
        try
        {
            while (pending.Count > 0)
            {
                token.ThrowIfCancellationRequested();
                var wave = pending.Values.Where(p => p.ProjectReferences.All(r => !pending.ContainsKey(r.ProjectId))).ToArray();
                if (wave.Length == 0)
                {
                    limitations.Add(new("semantic.projectReferenceCycle", "Project reference cycle detected.", pending.Count));
                    wave = pending.Values.ToArray();
                }
                foreach (var project in wave)
                {
                    var direct = project.ProjectReferences.Select(r => r.ProjectId).ToHashSet();
                    var parents = direct.Where(Scheduled).Select(id => builds[id]).ToArray();
                    var indirect = dependencies[project.Id].Where(id => !direct.Contains(id) && Scheduled(id)).Select(id => builds[id]).ToArray();
                    var build = CompileAsync(project, parents, indirect);
                    builds.Add(project.Id, build);
                    diagnostics.Add(DiagnoseAsync(project, build, indirect));
                }
                foreach (var project in wave) pending.Remove(project.Id);
            }
        }
        finally { await Task.WhenAll(diagnostics); }
        if (result.Values.Any(b => b.Regenerated != null))
        {
            var graph = solution.GetProjectDependencyGraph();
            var affected = new HashSet<ProjectId>();
            foreach (var id in graph.GetTopologicallySortedProjects(token))
            {
                if (!builds.ContainsKey(id)) continue;
                var project = solution.GetProject(id)!;
                if (affected.Contains(id))
                {
                    var direct = project.ProjectReferences.Select(r => r.ProjectId);
                    var indirect = dependencies[id].Except(direct).Where(Scheduled).Select(i => builds[i]).ToArray();
                    var refreshed = builds[id] = CompileAsync(project, [], indirect);
                    await DiagnoseAsync(project, refreshed, indirect);
                }
                if (result.GetValueOrDefault(variantKey(project)) is not { Regenerated: { } outputs } replacement ||
                    !graph.GetProjectsThatDirectlyDependOnThisProject(id).Any()) continue;
                builds[id] = Task.FromResult<Compilation?>(replacement.Compilation);
                affected.UnionWith(graph.GetProjectsThatTransitivelyDependOnThisProject(id));
                project = project.WithAnalyzerReferences([]);
                foreach (var output in outputs)
                    project = project.AddDocument(output.HintName, output.SourceText, filePath: output.SyntaxTree.FilePath).Project;
                solution = project.Solution;
            }
        }
        return result;

        bool Scheduled(ProjectId id) => !pending.ContainsKey(id) && builds.ContainsKey(id);

        async Task<Compilation?> CompileAsync(Project project, Task<Compilation?>[] parents, Task<Compilation?>[] indirect)
        {
            await Task.WhenAll(parents);
            var references = await Task.WhenAll(indirect);
            await slots.WaitAsync(token);
            try
            {
                return await Task.Run(async () =>
                {
                    using var metrics = PhaseMetrics.Measure("semantic.compilation-get");
                    var compilation = await project.GetCompilationAsync(token);
                    if (compilation is null || references.Length == 0) return compilation;
                    return compilation.AddReferences(references.OfType<Compilation>().Select(c => c.ToMetadataReference()));
                }, token);
            }
            finally { slots.Release(); }
        }

        async Task DiagnoseAsync(Project project, Task<Compilation?> build, Task<Compilation?>[] indirect)
        {
            if (await build is not { } compilation) return;
            await Task.Run(async () =>
            {
                using var metrics = PhaseMetrics.Measure("semantic.diagnostics");
                compilation = WithSemanticModelCache(compilation);
                var errors = compilation.GetDiagnostics(token).Where(d => d.Severity == DiagnosticSeverity.Error).ToArray();
                GeneratedSourceResult[]? outputs = null;
                if (errors.Any(MissingMember) && project.ProjectReferences.Any() &&
                    await RegenerateAsync(project, compilation, token) is { } regenerated)
                {
                    compilation = WithSemanticModelCache(regenerated.Compilation);
                    outputs = regenerated.Driver.GetRunResult().Results.SelectMany(r => r.GeneratedSources).ToArray();
                    errors = [];
                }
                result[variantKey(project)] = new(project, compilation, errors, indirect.Count(t => t.Result is not null), outputs);
            }, token);
        }
    }

    internal static bool MissingMember(Diagnostic error) => error.Id is "CS0246" or "CS0103" or "CS0117" or "CS1061" or "CS0234";

    private static async Task<(Compilation Compilation, GeneratorDriver Driver)?> RegenerateAsync(Project project,
        Compilation compilation, CancellationToken token)
    {
        var generators = project.AnalyzerReferences.SelectMany(r => r.GetGenerators(LanguageNames.CSharp)).ToArray();
        if (generators.Length == 0) return null;
        var options = project.AnalyzerOptions;
        var driver = CSharpGeneratorDriver.Create(generators, options.AdditionalFiles, (CSharpParseOptions)project.ParseOptions!,
            options.AnalyzerConfigOptionsProvider, new GeneratorDriverOptions(IncrementalGeneratorOutputKind.None, false,
                project.CompilationOutputInfo.GeneratedFilesOutputDirectory ?? Path.GetDirectoryName(project.CompilationOutputInfo.AssemblyPath)));
        var previous = new List<SyntaxTree>();
        foreach (var document in await project.GetSourceGeneratedDocumentsAsync(token))
            if (await document.GetSyntaxTreeAsync(token) is { } tree) previous.Add(tree);
        return GenerateWithMetadata(compilation.RemoveSyntaxTrees(previous), driver, token);
    }

    internal static (Compilation Compilation, GeneratorDriver Driver)? GenerateWithMetadata(
        Compilation input, GeneratorDriver driver, CancellationToken token)
    {
        var references = input.References.ToArray();
        if (!references.Any(r => r is CompilationReference)) return null;
        for (var i = 0; i < references.Length; i++)
        {
            if (references[i] is not CompilationReference project) continue;
            using var image = new MemoryStream();
            try
            {
                if (!project.Compilation.Emit(image, options: new(metadataOnly: true, includePrivateMembers: false),
                    cancellationToken: token).Success) return null;
                image.Position = 0;
                references[i] = MetadataReference.CreateFromStream(image, project.Properties);
            }
            catch (Exception error) when (error is ArgumentException or InvalidOperationException or IOException or BadImageFormatException)
            {
                return null;
            }
        }
        var candidate = driver.RunGeneratorsAndUpdateCompilation(input.WithReferences(references),
            out var generated, out var diagnostics, token);
        if (diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error) ||
            candidate.GetRunResult().Results.Any(r => r.Exception != null)) return null;
        var rebound = generated.WithReferences(input.References);
        if (rebound.GetDiagnostics(token).Any(d => d.Severity == DiagnosticSeverity.Error)) return null;
        PhaseMetrics.Decision("semantic.generator-references", "metadata");
        return (rebound, candidate);
    }

    internal static Compilation WithSemanticModelCache(Compilation compilation)
        => compilation.WithAnalyzers([], new CompilationWithAnalyzersOptions(
            new AnalyzerOptions([]), null, compilation.Options.ConcurrentBuild, false, compilation.Options.ReportSuppressedDiagnostics)).Compilation;

    private static IEnumerable<KeyValuePair<string, string>> CollectFailedProjects(ProbeDiagnostic[] diagnostics)
    {
        var failures = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        const string pattern = "(?:[A-Za-z]:[\\\\/]|/)[^\\r\\n\"']+?\\.(?:csproj|vbproj|fsproj|vcxproj)";
        foreach (var diagnostic in diagnostics)
            if (diagnostic.Kind == "Failure")
                foreach (Match match in Regex.Matches(diagnostic.Message, pattern, RegexOptions.CultureInvariant))
                    failures.TryAdd(match.Value, diagnostic.Message);
        return failures.OrderBy(entry => entry.Key, StringComparer.OrdinalIgnoreCase);
    }

    private static string Names(IEnumerable<string> names) => string.Join(", ", names.Distinct().Order(StringComparer.Ordinal));

    internal static void AddCompilationErrors(
        IEnumerable<(string Project, string? Framework, Diagnostic[] Errors)> projectErrors, Action<ProbeLimitation> add)
    {
        var hints = new List<(string Project, bool Resolve, Diagnostic Error)>();
        foreach (var (project, framework, errors) in projectErrors.OrderBy(e => e.Project, StringComparer.Ordinal))
        {
            foreach (var error in errors)
                switch (error.Id.ToUpperInvariant())
                {
                    case "CS0246" or "CS0234" or "CS1069" or "CS1705": hints.Add((project, true, error)); break;
                    case "CS8630" or "CS8400" or "CS9058": hints.Add((project, false, error)); break;
                }
            var sample = errors.Take(3).Select(d => d.Id + ": " + d.GetMessage());
            add(new("semantic.compilationErrors",
                $"'{project}' ({framework ?? "unknown TFM"}) has {errors.Length} error diagnostic(s): "
                + string.Join(" | ", sample), errors.Length));
        }

        foreach (var group in hints.GroupBy(hint => hint.Resolve))
        {
            var ids = Names(group.Select(e => e.Error.Id));
            var projects = Names(group.Select(e => e.Project));
            var sample = group.First().Error.GetMessage();
            add(group.Key
                ? new("semantic.referencesUnresolved",
                    $"Referenced packages or projects could not be resolved ({ids}) for "
                    + $"{projects}. Run `dotnet restore` for the target and analyze again; "
                    + "SharpDeps never restores automatically. Example: " + sample, group.Count())
                : new("semantic.languageVersionUnsupported",
                    $"The projects use a C# feature the loaded compiler options reject ({ids}) for "
                    + $"{projects}. Check LangVersion and the SDK used for the analysis. Example: " + sample, group.Count()));
        }
    }

    internal static SemanticProfileInfo BuildProfile(SemanticVariantInfo[] variants, SemanticLoadOptions options)
    {
        var inputs = variants.Select(v => (ProjectVariantResolver.VariantKey(v.ProjectPath, v.TargetFramework,
            options.Configuration, options.Platform), v.TargetFramework ?? string.Empty));
        var hash = Identity.ProfileHash(options.Configuration, options.Platform, inputs);
        return new(options.Configuration, options.Platform, hash, variants);
    }

    /// <summary>Variant key of a loaded project: path + TFM + configuration + platform.</summary>
    internal static string VariantKeyFor(Project project, SemanticLoadOptions options)
        => ResolveVariant(project, options).Key;

    private static (string? Framework, string Key) ResolveVariant(Project project, SemanticLoadOptions options)
    {
        var framework = TryGetTargetFramework(project);
        return (framework, ProjectVariantResolver.VariantKey(project.FilePath ?? project.Name, framework,
            options.Configuration, options.Platform));
    }

    private static string? TryGetTargetFramework(Project project)
    {
        var framework = TargetFrameworkFromPath(project.OutputFilePath) ?? FrameworkFromName(project.Name);
        if (framework != null || project.ParseOptions is not CSharpParseOptions options)
            return framework;
        return options.PreprocessorSymbolNames.Where(name => name.StartsWith("NET", StringComparison.Ordinal))
            .Order(StringComparer.Ordinal).Select(name => name.ToLowerInvariant().Replace('_','.')).FirstOrDefault(IsFramework);
    }

    private static bool IsFramework(string text) =>
        Regex.IsMatch(text, @"^net(?:(?:standard|coreapp)?\d+\.\d+|[1-4]\d{1,2})(?:-[a-zA-Z0-9.]+)?$", RegexOptions.CultureInvariant);

    private static string? FrameworkFromName(string name)
    {
        var open = name.LastIndexOf('(');
        if (open < 0 || !name.EndsWith(')')) return null;
        var suffix = name[(open + 1)..^1];
        return IsFramework(suffix) ? suffix : null;
    }

    internal static string? TargetFrameworkFromPath(string? path) =>
        path?.Replace('\\', '/').Split('/').LastOrDefault(IsFramework);

    private static async Task<Solution> OpenAsync(
        MSBuildWorkspace workspace,
        string targetPath,
        IReadOnlySet<string>? selectedPaths,
        IProgress<ProjectLoadProgress>? progress,
        CancellationToken cancellationToken)
    {
        if (Path.GetExtension(targetPath).ToLowerInvariant() is ".csproj" or ".vbproj" or ".fsproj")
            return (await workspace.OpenProjectAsync(targetPath, progress: progress, cancellationToken: cancellationToken)).Solution;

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
