namespace SharpDeps.Analysis.Roslyn;

using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Text;
using SharpDeps.Analysis.Core.Diagnostics;
using SharpDeps.Analysis.Roslyn.Symbols;

internal sealed record ReferenceRecipe(string Path, string[] Aliases, bool EmbedInteropTypes);

internal sealed record ProjectBuildRecipe(ProjectVariantInfo Variant, string AssemblyName, string? Output,
    LanguageVersion LanguageVersion, DocumentationMode DocumentationMode, string[] Defines,
    OutputKind OutputKind, NullableContextOptions Nullable, bool Unsafe, bool Checked, OptimizationLevel Optimization,
    Platform Platform, string? Main, string[] Usings, string[] Sources, string[] Additional, string[] Configs,
    string[] Analyzers, ReferenceRecipe[] References, ReferenceRecipe[] ProjectReferences)
{
    internal const string RazorIdentity = "Microsoft.CodeAnalysis.Razor.Compiler/Microsoft.NET.Sdk.Razor.SourceGenerators.RazorSourceGenerator";
    public SourceHashAlgorithm ChecksumAlgorithm { get; init; } = SourceHashAlgorithm.Sha256;
    public string? RazorDeclarations { get; init; }

    internal string? DeclarationHash(Compilation compilation, CancellationToken token)
    {
        if (!Additional.Any(path => path.EndsWith(".razor", StringComparison.OrdinalIgnoreCase))) return null;
        var paths = Sources.ToHashSet(StringComparer.Ordinal);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var tree in compilation.SyntaxTrees.Where(t => paths.Contains(t.FilePath)))
        {
            var root = tree.GetRoot(token);
            if (root.ContainsDiagnostics) return null;
            var text = tree.GetText(token).ToString();
            var start = 0;
            foreach (var method in root.DescendantNodes(n => n is not MethodDeclarationSyntax).OfType<MethodDeclarationSyntax>())
            {
                var body = (SyntaxNode?)method.Body ?? method.ExpressionBody;
                if (body is null || body.ContainsDirectives) continue;
                Append(text[start..body.SpanStart]);
                start = body.Span.End;
            }
            Append(text[start..]);
        }
        return Convert.ToHexString(hash.GetHashAndReset());

        void Append(string part)
        {
            hash.AppendData(BitConverter.GetBytes(part.Length));
            hash.AppendData(Encoding.UTF8.GetBytes(part));
        }
    }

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
}

internal sealed class ProjectBuildRecipeCache : IDisposable
{
    private readonly ConcurrentDictionary<string, Lazy<GeneratorLoader>> loaders = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, PortableExecutableReference> metadata = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, ProjectState> states = new(StringComparer.Ordinal);

    internal async Task<(SemanticLoadResult Loaded, bool Cascade)> CompileAsync(ProjectBuildRecipe[] recipes,
        IReadOnlySet<string> paths, IReadOnlyDictionary<string, byte[]> previousApi, SemanticLoadOptions options,
        CancellationToken token, Func<string, GeneratedSourceDocumentInfo[]> savedRazor)
    {
        var graph = recipes.ToDictionary(recipe => recipe.Variant.VariantKey, StringComparer.Ordinal);
        var direct = recipes.Where(r => r.Sources.Concat(r.Additional).Any(paths.Contains))
            .Select(r => r.Variant.VariantKey).ToHashSet(StringComparer.Ordinal);
        if (direct.Count == 0 || paths.Any(path => !recipes.Any(r => r.Sources.Contains(path) || r.Additional.Contains(path))))
            throw new InvalidDataException("A changed source is outside the compiler recipe.");

        var dependencies = graph.ToDictionary(pair => pair.Key, pair => Closure(pair.Value));
        var assemblies = graph.ToDictionary(pair => pair.Key, pair =>
        {
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [pair.Value.AssemblyName] = pair.Key };
            foreach (var id in dependencies[pair.Key]) map[graph[id].AssemblyName] = id;
            return (IReadOnlyDictionary<string, string>)map;
        });
        var built = new ConcurrentDictionary<string, Compilation>(StringComparer.Ordinal);
        var directCompilations = new ConcurrentDictionary<string, Compilation>(StringComparer.Ordinal);
        var variants = new ConcurrentDictionary<string, ProjectVariantInfo>(StringComparer.Ordinal);
        var generated = new ConcurrentBag<GeneratedSourceDocumentInfo>();
        var limitations = new ConcurrentBag<ProbeLimitation>();
        await Compile(direct);
        var changed = direct.Where(key => !PublicApiHashBuilder.Compute(built[key], token).AsSpan()
            .SequenceEqual(previousApi[key])).ToHashSet(StringComparer.Ordinal);
        if (changed.Count != 0)
            await Compile(graph.Keys.Where(id => dependencies[id].Overlaps(changed)));
        var profile = SemanticLoader.BuildProfile(recipes.OrderBy(r => r.Variant.ProjectName, StringComparer.Ordinal)
            .Select(r => new SemanticVariantInfo(r.Variant.ProjectName, r.Variant.ProjectPath, r.Variant.TargetFramework)).ToArray(), options);
        var report = new SemanticProbeReport("semantic-probe-1", DateTimeOffset.UtcNow.ToString("O"),
            SemanticEnvironment.Describe(Path.GetDirectoryName(options.TargetPath)!), options.TargetPath, options.Configuration, profile,
            variants.Values.OrderBy(v => v.ProjectName, StringComparer.Ordinal).ToArray(), [], [], limitations.ToArray(),
            new(variants.Count, variants.Count, variants.Count, 0, 0, 0));
        return (new(report, built, assemblies, generated.ToArray()), changed.Count != 0);

        HashSet<string> Closure(ProjectBuildRecipe recipe)
        {
            var queue = new Queue<string>(recipe.ProjectReferences.Select(r => r.Path));
            var seen = new HashSet<string>(StringComparer.Ordinal);
            while (queue.TryDequeue(out var id))
                if (seen.Add(id))
                    foreach (var reference in graph[id].ProjectReferences) queue.Enqueue(reference.Path);
            return seen;
        }

        async Task Compile(IEnumerable<string> selected)
        {
            var pending = selected.SelectMany(id => dependencies[id].Append(id)).Except(built.Keys).ToHashSet();
            while (pending.Count != 0)
            {
                var wave = pending.Where(id => !dependencies[id].Overlaps(pending)).ToArray();
                if (wave.Length == 0) throw new InvalidDataException("Cyclic compiler recipe.");
                await Parallel.ForEachAsync(wave, token, (id, cancellation) =>
                {
                    using var metrics = PhaseMetrics.Measure("semantic.compilation-get");
                    var recipe = graph[id];
                    if (!states.TryGetValue(id, out var state) || state.Retained.Length != 0)
                        states[id] = state = Create(recipe, paths, dependencies[id].Overlaps(direct) ? null : savedRazor, cancellation);
                    var refs = recipe.ProjectReferences.Select(r => directCompilations[r.Path]
                        .ToMetadataReference([.. r.Aliases], r.EmbedInteropTypes));
                    var compilation = state.Compile(paths, refs, cancellation);
                    directCompilations[id] = compilation;
                    var indirect = dependencies[id].Except(recipe.ProjectReferences.Select(r => r.Path)).ToArray();
                    if (indirect.Length != 0)
                        compilation = compilation.AddReferences(indirect.Select(key => built[key].ToMetadataReference()));
                    var errors = compilation.GetDiagnostics(cancellation).Where(d => d.Severity == DiagnosticSeverity.Error).ToArray();
                    if (errors.Length > 0)
                        limitations.Add(new("semantic.compilationErrors", errors[0].GetMessage(), errors.Length));
                    var outputs = state.Driver.GetRunResult().Results.SelectMany(r => r.GeneratedSources).ToArray();
                    foreach (var retained in state.Retained) generated.Add(retained);
                    var issues = new List<ProbeLimitation>();
                    foreach (var output in outputs)
                        generated.Add(SemanticLoader.DescribeGeneratedDocument(output.SourceText.ToString(), output.HintName,
                            output.SyntaxTree.FilePath, id, recipe.Variant.ProjectName, issues));
                    foreach (var issue in issues) limitations.Add(issue);
                    if (indirect.Length != 0)
                        limitations.Add(new("semantic.transitiveReferencesAdded", "Transitive project references.", indirect.Length));
                    variants[id] = recipe.Variant with
                    {
                        GeneratedDocumentCount = outputs.Length + state.Retained.Length,
                        ErrorDiagnosticCount = errors.Length,
                        FirstCompilerErrorCode = errors.FirstOrDefault()?.Id
                    };
                    built[id] = compilation;
                    return ValueTask.CompletedTask;
                });
                pending.ExceptWith(wave);
            }
        }
    }

    private ProjectState Create(ProjectBuildRecipe recipe, IReadOnlySet<string> paths,
        Func<string, GeneratedSourceDocumentInfo[]>? savedRazor, CancellationToken token)
    {
        var parse = new CSharpParseOptions(recipe.LanguageVersion, recipe.DocumentationMode, preprocessorSymbols: recipe.Defines);
        var options = new CSharpCompilationOptions(recipe.OutputKind, mainTypeName: recipe.Main, usings: recipe.Usings,
            optimizationLevel: recipe.Optimization, checkOverflow: recipe.Checked, allowUnsafe: recipe.Unsafe,
            platform: recipe.Platform, nullableContextOptions: recipe.Nullable);
        var references = recipe.References.Select(r => metadata.GetOrAdd(r.Path, path => MetadataReference.CreateFromFile(path))
            .WithAliases(r.Aliases).WithEmbedInteropTypes(r.EmbedInteropTypes));
        var trees = recipe.Sources.Select(path => CSharpSyntaxTree.ParseText(Read(path, recipe.ChecksumAlgorithm, token), parse, path, token));
        var compilation = CSharpCompilation.Create(recipe.AssemblyName, trees, references, options);
        GeneratedSourceDocumentInfo[] retained = [];
        var analyzersToRun = recipe.Analyzers;
        if (savedRazor is not null && recipe.RazorDeclarations is not null
            && paths.All(path => recipe.Sources.Contains(path) && !recipe.Additional.Contains(path))
            && recipe.RazorDeclarations == recipe.DeclarationHash(compilation, token)
            && SdkRazorCompiler(recipe.Analyzers) is { } razor)
        {
            retained = savedRazor(recipe.Variant.VariantKey);
            if (retained.Length > 0)
                analyzersToRun = recipe.Analyzers.Where(a => a != razor).ToArray();
        }
        GeneratorLoader LoaderFor(string path) => loaders.GetOrAdd(Path.GetDirectoryName(path)!,
            static _ => new Lazy<GeneratorLoader>(() => new GeneratorLoader())).Value;
        foreach (var path in analyzersToRun)
            LoaderFor(path).AddDependencyLocation(path);
        var analyzers = analyzersToRun.Select(path => new AnalyzerFileReference(path, LoaderFor(path)));
        var generators = new List<ISourceGenerator>();
        foreach (var analyzer in analyzers)
        {
            analyzer.AnalyzerLoadFailed += (_, failure) =>
            {
                if (failure.ErrorCode != AnalyzerLoadFailureEventArgs.FailureErrorCode.NoAnalyzers)
                    throw new InvalidDataException("Unable to load a cached generator.", failure.Exception);
            };
            generators.AddRange(analyzer.GetGenerators(LanguageNames.CSharp));
        }
        var configs = AnalyzerConfigSet.Create(recipe.Configs.Select(path => AnalyzerConfig.Parse(Read(path, recipe.ChecksumAlgorithm, token), path)).ToImmutableArray());
        var additional = recipe.Additional.Select(path => (AdditionalText)new Input(path, Read(path, recipe.ChecksumAlgorithm, token))).ToArray();
        var driver = CSharpGeneratorDriver.Create(generators, additional, parse, new Configs(configs));
        return new(compilation, driver, additional, retained, recipe.ChecksumAlgorithm);
    }

    private static string? SdkRazorCompiler(string[] analyzers)
    {
        var path = analyzers.FirstOrDefault(p => Path.GetFileName(p) == "Microsoft.CodeAnalysis.Razor.Compiler.dll");
        if (path == null || !path.Replace('\\', '/').EndsWith("/Sdks/Microsoft.NET.Sdk.Razor/source-generators/Microsoft.CodeAnalysis.Razor.Compiler.dll", StringComparison.Ordinal))
            return null;
        var sdk = Path.GetFullPath("../../..", Path.GetDirectoryName(path)!);
        var packs = Path.GetFullPath("../../packs", sdk);
        if (analyzers.Any(a => !a.StartsWith(sdk + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            && !a.StartsWith(packs + Path.DirectorySeparatorChar, StringComparison.Ordinal)))
            return null;
        var name = AssemblyName.GetAssemblyName(path);
        return name.Version?.Major == 11 && Convert.ToHexString(name.GetPublicKeyToken() ?? []) == "ADB9793829DDAE60" ? path : null;
    }

    private static SourceText Read(string path, SourceHashAlgorithm algorithm, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var input = File.OpenRead(path);
        return SourceText.From(input, checksumAlgorithm: algorithm);
    }

    private sealed class ProjectState(CSharpCompilation compilation, GeneratorDriver driver, AdditionalText[] additional,
        GeneratedSourceDocumentInfo[] retained, SourceHashAlgorithm algorithm)
    {
        internal GeneratedSourceDocumentInfo[] Retained => retained;
        private bool initial = true;
        internal GeneratorDriver Driver { get; private set; } = driver;

        internal Compilation Compile(IReadOnlySet<string> paths, IEnumerable<MetadataReference> references, CancellationToken token)
        {
            if (!initial)
            {
                foreach (var tree in compilation.SyntaxTrees.Where(t => paths.Contains(t.FilePath)))
                    compilation = compilation.ReplaceSyntaxTree(tree, tree.WithChangedText(Read(tree.FilePath, algorithm, token)));
                for (var i = 0; i < additional.Length; i++)
                {
                    var current = additional[i];
                    if (!paths.Contains(current.Path)) continue;
                    additional[i] = new Input(current.Path, Read(current.Path, algorithm, token));
                    Driver = Driver.ReplaceAdditionalText(current, additional[i]);
                }
            }
            initial = false;
            Driver = Driver.RunGeneratorsAndUpdateCompilation(compilation.AddReferences(references), out var result, out _, token);
            if (Driver.GetRunResult().Results.Any(r => r.Exception != null))
                throw new InvalidDataException("Source generation failed.");
            return retained.Length == 0 ? result : result.AddSyntaxTrees(retained.Select(d =>
                CSharpSyntaxTree.ParseText(d.Text!, (CSharpParseOptions)compilation.SyntaxTrees.First().Options,
                    d.FilePath!, Encoding.UTF8, token)));
        }
    }

    private sealed class Input(string path, SourceText text) : AdditionalText
    {
        public override string Path => path;
        public override SourceText GetText(CancellationToken cancellationToken = default) => text;
    }

    private sealed class Configs(AnalyzerConfigSet configs) : AnalyzerConfigOptionsProvider
    {
        public override AnalyzerConfigOptions GlobalOptions { get; } = new Options(configs.GlobalConfigOptions.AnalyzerOptions);
        public override AnalyzerConfigOptions GetOptions(SyntaxTree tree) => For(tree.FilePath);
        public override AnalyzerConfigOptions GetOptions(AdditionalText textFile) => For(textFile.Path);
        private AnalyzerConfigOptions For(string path) => new Options(configs.GetOptionsForSourcePath(path).AnalyzerOptions);

        private sealed class Options(ImmutableDictionary<string, string> values) : AnalyzerConfigOptions
        {
            public override IEnumerable<string> Keys => values.Keys;
            public override bool TryGetValue(string key, [NotNullWhen(true)] out string? value) => values.TryGetValue(key, out value);
        }
    }

    public void Dispose()
    {
        foreach (var loader in loaders.Values)
            if (loader.IsValueCreated) loader.Value.Unload();
    }

    private sealed class GeneratorLoader() : AssemblyLoadContext(isCollectible: true), IAnalyzerAssemblyLoader
    {
        private readonly ConcurrentDictionary<string, string> paths = new(StringComparer.OrdinalIgnoreCase);

        public void AddDependencyLocation(string path) => paths[Path.GetFileNameWithoutExtension(path)] = path;
        public Assembly LoadFromPath(string path) => LoadFromAssemblyPath(path);
        protected override Assembly? Load(AssemblyName name)
            => name.Name is { } key && !key.StartsWith("Microsoft.CodeAnalysis", StringComparison.Ordinal)
                && paths.TryGetValue(key, out var path) ? LoadFromAssemblyPath(path) : null;
    }
}
