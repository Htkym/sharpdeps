namespace SharpDeps.Analysis.Roslyn;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using SharpDeps.Analysis.Core.Diagnostics;
using SharpDeps.Analysis.Roslyn.Symbols;

internal sealed partial class ProjectBuildRecipeCache
{
    private sealed record Invocation(ProjectBuildRecipe Recipe, CSharpParseOptions Parse, CSharpCompilationOptions Options);

    private Dictionary<string, Invocation>? invocations;

    private readonly TaskCompletionSource compilationReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal Task CompilationReady => compilationReady.Task;

    internal async Task<SemanticColdLoad?> TryLoadAsync(DesignTimeSolution.Command[] commands, SemanticLoadOptions options,
        CancellationToken token)
    {
        if (!states.IsEmpty) ClearProjects();
        var loaded = false;
        try
        {
            var inputs = new Invocation[commands.Length];
            Parallel.For(0, inputs.Length, new ParallelOptions { CancellationToken = token },
                i => inputs[i] = Parse(commands[i], options));
            var recipes = new ProjectBuildRecipe[commands.Length];
            for (var i = 0; i < inputs.Length; i++)
            {
                var links = commands[i].References.Select(index =>
                    new ReferenceRecipe(inputs[index].Recipe.Variant.VariantKey, [], false)).ToArray();
                recipes[i] = inputs[i].Recipe with { ProjectReferences = links };
            }
            invocations = inputs.ToDictionary(input => input.Recipe.Variant.VariantKey, StringComparer.Ordinal);
            await FinishPreparation();
            compilationReady.TrySetResult();
            var batch = await CompileAsync(recipes, options, token);
            var captured = recipes.ToDictionary(r => r.Variant.VariantKey, r =>
                r with { SupportsLiteralReuse = states[r.Variant.VariantKey].SupportsLiteralReuse }, StringComparer.Ordinal);
            PhaseMetrics.Decision("semantic.design-time", "compiler");
            loaded = true;
            return new(null, null, options, [], batch.Loaded) { Recipes = captured };
        }
        catch (Exception error) when (error is not (OperationCanceledException or OutOfMemoryException))
        {
            token.ThrowIfCancellationRequested();
            PhaseMetrics.Decision("semantic.compiler", "workspace");
            return null;
        }
        finally
        {
            invocations = null;
            if (!loaded) ClearProjects();
        }

        void ClearProjects()
        {
            states.Clear();
            references.Clear();
            metadata.Clear();
        }
    }

    private static Invocation Parse(DesignTimeSolution.Command command, SemanticLoadOptions options)
    {
        var root = command.Directory;
        var args = CSharpCommandLineParser.Default.Parse(command.Arguments, root, null, null);
        if (args.Errors.Any(error => error.Severity == DiagnosticSeverity.Error) || args.AppConfigPath != null ||
            args.RuleSetPath != null || args.Encoding != null || args.OutputFileName == null ||
            args.SourceFiles.Any(file => file.IsScript) ||
            args.MetadataReferences.Any(r => r.Properties.Kind != MetadataImageKind.Assembly))
            throw new InvalidDataException();

        var assembly = Path.GetFileNameWithoutExtension(args.OutputFileName);
        var sources = args.SourceFiles.Select(f => Resolve(f.Path)).ToArray();
        var additional = args.AdditionalFiles.Select(f => Resolve(f.Path)).ToArray();
        var configs = args.AnalyzerConfigPaths.Select(Resolve).ToArray();
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var seen = new HashSet<string>(comparer);
        if (sources.Concat(additional).Concat(configs).Any(path => !seen.Add(path)))
            throw new InvalidDataException();
        var analyzers = args.AnalyzerReferences.Select(a => Resolve(a.FilePath)).Distinct(comparer).ToArray();
        var references = args.MetadataReferences.Select(r => new ReferenceRecipe(Resolve(r.Reference),
            r.Properties.Aliases.ToArray(), r.Properties.EmbedInteropTypes)).ToArray();
        if (references.Select(r => r.Path).Distinct(comparer).Count() != references.Length)
            throw new InvalidDataException();
        var parse = args.ParseOptions.DocumentationMode == DocumentationMode.None
            ? args.ParseOptions.WithDocumentationMode(DocumentationMode.Parse) : args.ParseOptions;
        var compile = args.CompilationOptions.WithSourceReferenceResolver(new SourceFileResolver([], root))
            .WithXmlReferenceResolver(new XmlFileResolver(root))
            .WithAssemblyIdentityComparer(DesktopAssemblyIdentityComparer.Default)
            .WithStrongNameProvider(new DesktopStrongNameProvider(args.KeyFileSearchPaths, Path.GetTempPath()));

        var framework = SemanticLoader.TargetFrameworkFromPath(command.Target) ?? throw new InvalidDataException();
        var key = ProjectVariantResolver.VariantKey(command.Project, framework, options.Configuration, options.Platform);
        var documents = sources.Order(StringComparer.Ordinal).Take(SemanticLoader.MaxDocumentPaths)
            .Select(file => Path.GetRelativePath(root, file).Replace('\\', '/')).ToArray();
        var limitations = new List<ProbeLimitation>();
        var kind = SemanticLoader.ReadProjectKind(command.Project, command.Name, compile.OutputKind, limitations);
        if (limitations.Count != 0) throw new InvalidDataException();
        var variant = new ProjectVariantInfo(command.Name, command.Project, framework, options.Configuration, key, "loaded",
            sources.Length, documents, sources.Length > documents.Length, 0, null, references.Length, 0, true, 0, null, kind);
        var recipe = new ProjectBuildRecipe(variant, assembly, command.Target, parse.SpecifiedLanguageVersion,
            parse.DocumentationMode, parse.PreprocessorSymbolNames.ToArray(), compile.OutputKind,
            compile.NullableContextOptions, compile.AllowUnsafe, compile.CheckOverflow, compile.OptimizationLevel,
            compile.Platform, compile.MainTypeName, compile.Usings.ToArray(), sources, additional, configs,
            analyzers, references, [])
        {
            Settings = CompilerSettings.Capture(parse, compile),
            ChecksumAlgorithm = args.ChecksumAlgorithm,
            GeneratorBaseDirectory = args.GeneratedFilesOutputDirectory ?? args.OutputDirectory
        };
        return new(recipe, parse, compile);

        string Resolve(string name)
        {
            var path = Path.GetFullPath(name, root);
            return File.Exists(path) ? path : throw new InvalidDataException();
        }
    }
}
