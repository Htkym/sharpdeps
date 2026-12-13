namespace SharpDeps.Analysis.Roslyn;

using System.Reflection;
using System.Runtime.Loader;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Text;
using SharpDeps.Analysis.Roslyn.Symbols;

internal sealed record ReferenceRecipe(string Path, string[] Aliases, bool EmbedInteropTypes);

internal sealed record ProjectBuildRecipe(ProjectVariantInfo Variant, string AssemblyName, string? Output,
    LanguageVersion LanguageVersion, DocumentationMode DocumentationMode, string[] Defines,
    OutputKind OutputKind, NullableContextOptions Nullable, bool Unsafe, bool Checked, OptimizationLevel Optimization,
    Platform Platform, string? Main, string[] Usings, string[] Sources, string[] Additional, string[] Configs,
    string[] Analyzers, ReferenceRecipe[] References, ReferenceRecipe[] ProjectReferences)
{
    public static ProjectBuildRecipe Capture(Project project, ProjectVariantInfo variant, SemanticLoadOptions options)
    {
        var parse = (CSharpParseOptions)project.ParseOptions!;
        var compile = (CSharpCompilationOptions)project.CompilationOptions!;
        return new(variant, project.AssemblyName!, project.OutputFilePath, parse.SpecifiedLanguageVersion,
            parse.DocumentationMode, parse.PreprocessorSymbolNames.ToArray(), compile.OutputKind,
            compile.NullableContextOptions, compile.AllowUnsafe, compile.CheckOverflow, compile.OptimizationLevel,
            compile.Platform, compile.MainTypeName, compile.Usings.ToArray(),
            project.Documents.Select(d => d.FilePath!).ToArray(),
            project.AdditionalDocuments.Select(d => d.FilePath!).ToArray(),
            project.AnalyzerConfigDocuments.Select(d => d.FilePath!).ToArray(),
            project.AnalyzerReferences.Select(r => r.FullPath!).Where(File.Exists).Distinct().ToArray(),
            project.MetadataReferences.OfType<PortableExecutableReference>().Select(r =>
                new ReferenceRecipe(r.FilePath!, r.Properties.Aliases.ToArray(), r.Properties.EmbedInteropTypes)).ToArray(),
            project.ProjectReferences.Select(r => new ReferenceRecipe(SemanticLoader.VariantKeyFor(
                project.Solution.GetProject(r.ProjectId)!, options), r.Aliases.ToArray(), r.EmbedInteropTypes)).ToArray());
    }

    public IEnumerable<string> Dependencies => References.Select(r => r.Path).Concat(Analyzers).Concat(Configs)
        .Append(Path.Combine(Path.GetDirectoryName(Variant.ProjectPath)!, "obj", "project.assets.json"));

    internal ProjectInfo Create(IReadOnlyDictionary<string, ProjectId> ids, IAnalyzerAssemblyLoader loader,
        Dictionary<string, PortableExecutableReference> metadata)
    {
        var id = ids[Variant.VariantKey];
        DocumentInfo Document(string path) => DocumentInfo.Create(DocumentId.CreateNewId(id), Path.GetFileName(path),
            loader: new FileTextLoader(path, defaultEncoding: null), filePath: path);
        MetadataReference Reference(ReferenceRecipe reference)
        {
            if (!metadata.TryGetValue(reference.Path, out var file))
                metadata[reference.Path] = file = MetadataReference.CreateFromFile(reference.Path);
            return file.WithAliases(reference.Aliases).WithEmbedInteropTypes(reference.EmbedInteropTypes);
        }
        return ProjectInfo.Create(id, VersionStamp.Create(), Variant.ProjectName, AssemblyName, LanguageNames.CSharp,
            filePath: Variant.ProjectPath, outputFilePath: Output,
            compilationOptions: new CSharpCompilationOptions(OutputKind, mainTypeName: Main, usings: Usings,
                optimizationLevel: Optimization, checkOverflow: Checked, allowUnsafe: Unsafe,
                platform: Platform, nullableContextOptions: Nullable),
            parseOptions: new CSharpParseOptions(LanguageVersion, DocumentationMode, preprocessorSymbols: Defines),
            documents: Sources.Select(Document), additionalDocuments: Additional.Select(Document),
            projectReferences: ProjectReferences.Select(r => new ProjectReference(ids[r.Path], [.. r.Aliases], r.EmbedInteropTypes)),
            metadataReferences: References.Select(Reference),
            analyzerReferences: Analyzers.Select(path => new AnalyzerFileReference(path, loader)))
            .WithAnalyzerConfigDocuments(Configs.Select(Document));
    }
}

internal sealed class ProjectBuildRecipeCache : IDisposable
{
    private readonly AdhocWorkspace workspace = new();
    private readonly GeneratorLoader loader = new();
    private Solution? solution;

    internal async Task<(SemanticLoadResult Loaded, bool Cascade)> CompileAsync(ProjectBuildRecipe[] recipes,
        IReadOnlySet<string> paths, IReadOnlyDictionary<string, byte[]> previousApi, SemanticLoadOptions options,
        CancellationToken token)
    {
        var ids = recipes.ToDictionary(recipe => recipe.Variant.VariantKey, _ => ProjectId.CreateNewId());
        if (solution is null)
        {
            var metadata = new Dictionary<string, PortableExecutableReference>(StringComparer.Ordinal);
            solution = workspace.AddSolution(SolutionInfo.Create(SolutionId.CreateNewId(), VersionStamp.Create(),
                projects: recipes.Select(r => r.Create(ids, loader, metadata))));
        }
        else
        {
            foreach (var path in paths)
            {
                token.ThrowIfCancellationRequested();
                using var stream = File.OpenRead(path);
                var text = SourceText.From(stream);
                foreach (var id in solution.GetDocumentIdsWithFilePath(path))
                    solution = solution.GetDocument(id) is not null ? solution.WithDocumentText(id, text)
                        : solution.WithAdditionalDocumentText(id, text);
            }
            ids = solution.Projects.ToDictionary(p => SemanticLoader.VariantKeyFor(p, options), p => p.Id);
        }
        var graph = solution.GetProjectDependencyGraph();
        var direct = recipes.Where(r => r.Sources.Concat(r.Additional).Any(paths.Contains))
            .Select(r => ids[r.Variant.VariantKey]).ToHashSet();
        if (direct.Count == 0 || paths.Any(path => !recipes.Any(r => r.Sources.Contains(path) || r.Additional.Contains(path))))
            throw new InvalidDataException("A changed source is outside the compiler recipe.");

        var changed = new HashSet<ProjectId>();
        var loaded = await Compile(direct);
        foreach (var (key, compilation) in loaded.Compilations)
            if (direct.Contains(ids[key]) && !PublicApiHashBuilder.Compute(compilation, token).AsSpan().SequenceEqual(previousApi[key]))
                changed.Add(ids[key]);
        if (changed.Count != 0)
        {
            var downstream = changed.SelectMany(graph.GetProjectsThatTransitivelyDependOnThisProject).ToHashSet();
            downstream.ExceptWith(direct);
            if (downstream.Count != 0)
            {
                direct.UnionWith(downstream);
                loaded = await Compile(direct);
            }
        }
        return (loaded, changed.Count != 0);

        async Task<SemanticLoadResult> Compile(HashSet<ProjectId> selected)
        {
            var required = selected.Concat(selected.SelectMany(graph.GetProjectsThatThisProjectTransitivelyDependsOn)).ToHashSet();
            var slice = solution.ProjectIds.Where(id => !required.Contains(id)).Aggregate(solution, (s, id) => s.RemoveProject(id));
            var evaluated = await SemanticLoader.EvaluateAsync(slice, options, [], token);
            return evaluated with { Report = evaluated.Report with { Profile = SemanticLoader.BuildProfile(solution, options) } };
        }
    }

    public void Dispose()
    {
        workspace.Dispose();
        loader.Unload();
    }

    private sealed class GeneratorLoader() : AssemblyLoadContext(isCollectible: true), IAnalyzerAssemblyLoader
    {
        private readonly Dictionary<string, string> paths = new(StringComparer.OrdinalIgnoreCase);

        public void AddDependencyLocation(string path) => paths[Path.GetFileNameWithoutExtension(path)] = path;
        public Assembly LoadFromPath(string path) => LoadFromAssemblyPath(path);
        protected override Assembly? Load(AssemblyName name)
            => name.Name is { } key && !key.StartsWith("Microsoft.CodeAnalysis", StringComparison.Ordinal)
                && paths.TryGetValue(key, out var path) ? LoadFromAssemblyPath(path) : null;
    }
}
