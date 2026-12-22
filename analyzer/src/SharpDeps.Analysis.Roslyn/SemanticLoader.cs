using SharpDeps.Analysis.Contracts;
using SharpDeps.Analysis.Core.Diagnostics;
using System.Collections.Concurrent;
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
        ProjectBuildRecipeCache? compiler = null)
    {
        using var loadMetrics = PhaseMetrics.Measure("semantic.load");
        if (!Microsoft.Build.Locator.MSBuildLocator.IsRegistered)
            throw new InvalidOperationException("MSBuild is not registered. Call SemanticEnvironment.TryRegister before loading.");

        var targetPath = Path.GetFullPath(options.TargetPath);
        if (!File.Exists(targetPath))
            throw new FileNotFoundException($"Analysis target was not found: {targetPath}", targetPath);

        if (SolutionFilterTarget.IsFilter(targetPath))
        {
            var filter = SolutionFilterTarget.Read(targetPath);
            targetPath = filter.ParentPath;
            var selected = filter.Projects.Where(ProjectPaths.LooksLikeProjectPath).ToHashSet(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            if (selected.Count == 0)
                throw new InvalidDataException("The .slnf filter must select at least one supported project.");
            options = options with { TargetPath = targetPath, SelectedProjectPaths = selected };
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
                var loading = SemanticEnvironment.SupportsThreadedBuild && options.SelectedProjectPaths is not { Count: > 0 }
                    ? Task.Run(() => DesignTimeSolution.TryBuildAsync(properties, targetPath, progress, cancellationToken, prepared), cancellationToken)
                    : null;
                try
                {
                    if (loading is null || compiler is null || options.ProjectVariants is { Count: > 0 })
                        workspace = CreateWorkspace();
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
                workspace ??= CreateWorkspace();
                var inProcess = commands is null ? null : DesignTimeSolution.TryOpen(commands, workspace, cancellationToken);
                solution = inProcess ?? await OpenAsync(workspace, targetPath, options.SelectedProjectPaths, progress, cancellationToken);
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
            return new(workspace, selected, result);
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
            var csharp = solution.Projects.Where(p => p.Language == LanguageNames.CSharp && p.FilePath != null).ToArray();
            var found = new HashSet<string>(StringComparer.Ordinal);
            var omitted = new HashSet<ProjectId>();
            foreach (var project in csharp)
            {
                var id = Identity.ProjectLogicalId(rootId, Path.GetRelativePath(root, project.FilePath!));
                if (!requested.TryGetValue(id, out var framework)) continue;
                if (TryGetTargetFramework(project) == framework) found.Add(id);
                else omitted.Add(project.Id);
            }
            foreach (var (id, framework) in requested)
                if (!found.Contains(id))
                    throw new InvalidOperationException($"The requested project/TFM is not available: {id} / {framework}.");
            foreach (var project in csharp)
                if (!omitted.Contains(project.Id) && project.ProjectReferences.Any(r => omitted.Contains(r.ProjectId)))
                    throw new InvalidOperationException($"The selected TFMs conflict with evaluated ProjectReferences in '{project.Name}'. Choose compatible TFMs or Automatic.");
            foreach (var id in omitted) solution = solution.RemoveProject(id);
        }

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
            referenceMap = Symbols.SemanticReferenceMap.Build(solution, KeyOf, out dependencies);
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
            string? generatedError = null;
            try
            {
                using var metrics = PhaseMetrics.Measure("semantic.generated-documents");
                var generated = await project.GetSourceGeneratedDocumentsAsync(cancellationToken);
                foreach (var document in generated.OrderBy(d => d.FilePath, StringComparer.Ordinal))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    generatedDocuments.Add(await DescribeGeneratedDocumentAsync(document, variantKey, project.Name, limitations, cancellationToken));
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
            var build = builds.GetValueOrDefault(variantKey);
            if (build?.Errors is { Length: > 0 } errors)
                projectErrors.Add((project.Name, targetFramework, errors));

            var kind = ReadProjectKind(project.FilePath, project.Name, project.CompilationOptions?.OutputKind, limitations);
            variants.Add(new(project.Name, project.FilePath ?? string.Empty, targetFramework, options.Configuration,
                variantKey, "loaded", generatedCount, generatedError, build?.Added ?? 0, build != null,
                build?.Errors.Length ?? 0, null, kind) { FirstCompilerErrorCode = build?.Errors.FirstOrDefault()?.Id });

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
            return DescribeGeneratedDocument(text.ToString(), hintName, document.FilePath, variantKey, projectName, limitations);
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
        string? path, string variantKey, string projectName, List<ProbeLimitation> limitations)
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes(content);
        var hash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes));
        var truncated = content.Length > MaxGeneratedDocumentChars;
        if (truncated)
        {
            limitations.Add(new ProbeLimitation(
                "semantic.generatedDocumentTooLarge",
                $"The generated document '{hintName}' in '{projectName}' exceeds the retained-content budget; "
                + "the analysis keeps its hash only.",
                1));
        }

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

    private sealed record Build(Compilation Compilation, Diagnostic[] Errors, int Added);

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
                    diagnostics.Add(DiagnoseAsync(variantKey(project), build, indirect));
                }
                foreach (var project in wave) pending.Remove(project.Id);
            }
        }
        finally { await Task.WhenAll(diagnostics); }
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

        async Task DiagnoseAsync(string key, Task<Compilation?> build, Task<Compilation?>[] indirect)
        {
            if (await build is not { } compilation) return;
            await Task.Run(() =>
            {
                using var metrics = PhaseMetrics.Measure("semantic.diagnostics");
                compilation = WithSemanticModelCache(compilation);
                var errors = compilation.GetDiagnostics(token).Where(d => d.Severity == DiagnosticSeverity.Error).ToArray();
                result[key] = new(compilation, errors, indirect.Count(t => t.Result is not null));
            }, token);
        }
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
        if (framework != null || project.ParseOptions is not Microsoft.CodeAnalysis.CSharp.CSharpParseOptions options)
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
