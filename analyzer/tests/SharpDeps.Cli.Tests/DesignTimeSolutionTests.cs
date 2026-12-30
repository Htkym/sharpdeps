using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.MSBuild;

namespace SharpDeps.Cli.Tests;

public sealed partial class IncrementalSyncTests
{
    private async Task<SemanticLoadResult[]> LoadWorkspaceAndRecipesAsync()
    {
        await Restore(token);
        Assert.True(SemanticEnvironment.TryRegister(Root, out var reason), reason);
        var load = new SemanticLoadOptions(options.Target);
        using var loaded = await SemanticLoader.LoadCandidateAsync(load, token);
        var recipes = loaded.Solution!.Projects.Select(p => ProjectBuildRecipe.Capture(p,
            loaded.Result.Report.Variants.Single(v => v.VariantKey == SemanticLoader.VariantKeyFor(p, load)), load)).ToArray();
        using var compiler = new ProjectBuildRecipeCache();
        return [loaded.Result, (await compiler.CompileAsync(recipes, load, token)).Loaded];
    }

    [Fact]
    public async Task DirectFrameworkWinsOverAnotherVariantReachedThroughADependency()
    {
        var library = Path.Combine(Root, "Library", "Library.csproj");
        File.WriteAllText(library, File.ReadAllText(library).Replace("<TargetFramework>net11.0</TargetFramework>",
            "<TargetFrameworks>net10.0;net11.0</TargetFrameworks>"));
        var bridge = Directory.CreateDirectory(Path.Combine(Root, "Bridge")).FullName;
        File.WriteAllText(Path.Combine(bridge, "Bridge.csproj"), """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
              <ItemGroup><ProjectReference Include="../Library/Library.csproj"/></ItemGroup>
            </Project>
            """);
        File.WriteAllText(options.Target, File.ReadAllText(options.Target).Replace("</Solution>",
            """<Project Path="Bridge/Bridge.csproj"/></Solution>"""));
        var app = Path.Combine(Root, "App", "App.csproj");
        File.WriteAllText(app, File.ReadAllText(app).Replace("</ItemGroup>",
            """<ProjectReference Include="../Bridge/Bridge.csproj"/></ItemGroup>"""));
        foreach (var result in await LoadWorkspaceAndRecipesAsync())
            foreach (var (name, framework) in new[] { ("App", "net11.0"), ("Bridge", "net10.0") })
            {
                var key = result.Report.Variants.Single(v => v.ProjectName == name).VariantKey;
                var target = result.Report.Variants.Single(v => v.ProjectPath == library && v.TargetFramework == framework);
                Assert.Equal(target.VariantKey, result.DefiningVariantByAssembly[key]["Library"]);
                var reference = Assert.Single(result.Compilations[key].References.OfType<CompilationReference>(),
                    r => r.Compilation.AssemblyName == "Library");
                Assert.Contains(framework == "net11.0" ? "NET11_0" : "NET10_0",
                    reference.Compilation.SyntaxTrees.First().Options.PreprocessorSymbolNames);
            }
    }

    [Fact]
    public async Task GeneratorsSeeMetadataWhileCallsStillResolveToProjectSources()
    {
        var analyzer = Path.Combine(AppContext.BaseDirectory, "MetadataGenerator.dll");
        const string source = """
            using Microsoft.CodeAnalysis;
            [Generator]
            public sealed class MetadataGenerator : IIncrementalGenerator
            {
                public void Initialize(IncrementalGeneratorInitializationContext context) =>
                    context.RegisterSourceOutput(context.CompilationProvider, (output, compilation) =>
                    {
                        if (compilation.GetTypeByMetadataName("Library")?.DeclaringSyntaxReferences.Length == 0)
                            output.AddSource("Client.g.cs", "public partial class Client { public static int Run() => Library.Read(); }");
                    });
            }
            """;
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator);
        var generator = CSharpCompilation.Create("MetadataGenerator", [CSharpSyntaxTree.ParseText(source, cancellationToken: token)],
            references.Select(path => MetadataReference.CreateFromFile(path)), new(OutputKind.DynamicallyLinkedLibrary));
        Assert.True(generator.Emit(analyzer, cancellationToken: token).Success);
        var app = Path.Combine(Root, "App", "App.csproj");
        File.WriteAllText(app, File.ReadAllText(app).Replace("</ItemGroup>",
            $"""<Analyzer Include="{System.Security.SecurityElement.Escape(analyzer)}"/></ItemGroup>"""));
        File.WriteAllText(AppSourcePath, "public partial class Client {} class App { int Use() => Client.Run(); }");
        var consumer = Directory.CreateDirectory(Path.Combine(Root, "Consumer")).FullName;
        File.WriteAllText(Path.Combine(consumer, "Consumer.csproj"), """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>
              <ItemGroup><ProjectReference Include="../App/App.csproj"/></ItemGroup>
            </Project>
            """);
        File.WriteAllText(Path.Combine(consumer, "Consumer.cs"), "class Consumer { int Use() => Client.Run(); }");
        File.WriteAllText(options.Target, File.ReadAllText(options.Target).Replace("</Solution>",
            """<Project Path="Consumer/Consumer.csproj"/></Solution>"""));
        foreach (var result in await LoadWorkspaceAndRecipesAsync())
        {
            var variant = result.Report.Variants.Single(v => v.ProjectName == "App");
            Assert.Equal(0, variant.ErrorDiagnosticCount);
            Assert.Equal(0, result.Report.Variants.Single(v => v.ProjectName == "Consumer").ErrorDiagnosticCount);
            Assert.Contains(result.GeneratedDocuments, d => d.ProjectName == "App" && d.HintName == "Client.g.cs");
            var compilation = result.Compilations[variant.VariantKey];
            var tree = compilation.SyntaxTrees.Single(t => t.FilePath.EndsWith("Client.g.cs", StringComparison.Ordinal));
            var call = tree.GetRoot(token).DescendantNodes().OfType<InvocationExpressionSyntax>().Single();
            var method = compilation.GetSemanticModel(tree).GetSymbolInfo(call, token).Symbol!;
            Assert.Equal(Path.GetFullPath(LibrarySourcePath), Assert.Single(method.DeclaringSyntaxReferences).SyntaxTree.FilePath);
        }
        File.AppendAllText(LibrarySourcePath, "public class Broken : UnknownType { }");
        foreach (var result in await LoadWorkspaceAndRecipesAsync())
            Assert.Equal("CS0117", result.Report.Variants.Single(v => v.ProjectName == "App").FirstCompilerErrorCode);
    }

    [Fact]
    public async Task ThreadedDesignTimeBuildPreservesReferencesAndGeneratedSources()
    {
        var library = Path.Combine(Root, "Library", "Library.csproj");
        File.WriteAllText(Path.Combine(Root, "Shared.cs"), "public record Shared(int Id);");
        File.WriteAllText(Path.Combine(Root, "rules.txt"), "checks");
        File.WriteAllText(Path.Combine(Root, ".editorconfig"), """
            root = true

            [Shared.cs]
            generated_code = true

            [*.g.cs]
            generated_code = false
            dotnet_diagnostic.CS0168.severity = error
            """);
        File.WriteAllText(library, File.ReadAllText(library).Replace("</Project>", """
            <ItemGroup>
              <Compile Include="../Shared.cs"/>
              <AdditionalFiles Include="../rules.txt"/>
            </ItemGroup>
            </Project>
            """, StringComparison.Ordinal));
        await Restore(token);
        Assert.True(SemanticEnvironment.TryRegister(Root, out var reason), reason);
        Assert.SkipUnless(SemanticEnvironment.SupportsThreadedBuild, "The registered SDK does not support threaded builds.");
        using var candidate = MSBuildWorkspace.Create();
        var commands = await DesignTimeSolution.TryBuildAsync(candidate.Properties, options.Target, null, token);
        Assert.NotNull(commands);
        var actual = DesignTimeSolution.TryOpen(commands, candidate, token);
        Assert.NotNull(actual);
        var semanticOptions = new SemanticLoadOptions(options.Target);
        var result = await SemanticLoader.EvaluateAsync(actual, semanticOptions, [], token);
        Assert.NotEmpty(result.GeneratedDocuments);
        using var compiler = new ProjectBuildRecipeCache();
        using var direct = await compiler.TryLoadAsync(commands, semanticOptions, token);
        Assert.NotNull(direct);
        Assert.NotNull(direct.Recipes);
        Assert.Equal(result.GeneratedDocuments.OrderBy(d => d.FilePath),
            direct.Result.GeneratedDocuments.OrderBy(d => d.FilePath));
        using var reference = MSBuildWorkspace.Create();
        var expected = await reference.OpenSolutionAsync(options.Target, cancellationToken: token);
        Assert.Equal(expected.ProjectIds.Count, actual.ProjectIds.Count);
        foreach (var project in expected.Projects)
        {
            var loaded = actual.Projects.Single(p => p.FilePath == project.FilePath);
            Assert.Equal(project.ProjectReferences.Select(r => expected.GetProject(r.ProjectId)!.FilePath),
                loaded.ProjectReferences.Select(r => actual.GetProject(r.ProjectId)!.FilePath));
            var before = await project.GetCompilationAsync(token);
            var key = SemanticLoader.VariantKeyFor(loaded, semanticOptions);
            Assert.NotNull(before);
            var variant = result.Report.Variants.Single(v => v.VariantKey == key);
            var recipe = ProjectBuildRecipe.Capture(loaded, variant, semanticOptions);
            Assert.Equal(recipe.Sources, direct.Recipes[key].Sources);
            Assert.Equal(recipe.Additional, direct.Recipes[key].Additional);
            Assert.Equal(recipe.Analyzers, direct.Recipes[key].Analyzers);
            Assert.Equal(recipe.SupportsLiteralReuse, direct.Recipes[key].SupportsLiteralReuse);
            Assert.Equal(result.DefiningVariantByAssembly[key], direct.Result.DefiningVariantByAssembly[key]);
            foreach (var tree in before.SyntaxTrees)
            {
                var compiled = direct.Result.Compilations[key].SyntaxTrees.Single(t => t.FilePath == tree.FilePath);
                var prior = before.Options.SyntaxTreeOptionsProvider!;
                var current = direct.Result.Compilations[key].Options.SyntaxTreeOptionsProvider!;
                Assert.Equal(prior.IsGenerated(tree, token), current.IsGenerated(compiled, token));
                Assert.Equal(prior.TryGetDiagnosticValue(tree, "CS0168", token, out var expectedSeverity),
                    current.TryGetDiagnosticValue(compiled, "CS0168", token, out var actualSeverity));
                Assert.Equal(expectedSeverity, actualSeverity);
            }
            foreach (var after in new[] { result.Compilations[key], direct.Result.Compilations[key] })
            {
                Assert.DoesNotContain(after.GetDiagnostics(token), d => d.Severity == DiagnosticSeverity.Error);
                Assert.Equal(before.SyntaxTrees.Select(t => (t.FilePath, t.GetText(token).ToString())),
                    after.SyntaxTrees.Select(t => (t.FilePath, t.GetText(token).ToString())));
            }
        }
    }

    [Fact]
    public async Task FreshAndCachedCompilationsRespectDiagnosticSeverity()
    {
        var project = Path.Combine(Root, "App", "App.csproj");
        File.WriteAllText(project, File.ReadAllText(project).Replace("</PropertyGroup>",
            "<WarningsAsErrors>CS0219</WarningsAsErrors></PropertyGroup>", StringComparison.Ordinal));
        File.WriteAllText(Path.Combine(Root, ".editorconfig"), """
            root = true

            [*.cs]
            dotnet_diagnostic.CS0168.severity = error
            """);
        File.WriteAllText(Path.Combine(Root, "App", "Missing.cs"), "class Missing : UnknownBase { }");
        var source = Path.Combine(Root, "App", "Checks.cs");
        File.WriteAllText(source, "class Checks { void Run() { int unset; int assigned = 1; } }");
        await Restore(token);
        var full = await CliIndexer.BuildForPublicationAsync(options, null, token);
        Assert.Contains(full.Snapshot.Graph.Diagnostics ?? [], d => d is { Code: "cli.compilerErrors", Count: 3 });
        Assert.Contains(full.Snapshot.Graph.Diagnostics ?? [], d => d is { Code: "cli.loaderLimitations", Count: 2 });

        File.WriteAllText(source, "class Checks { void Run() { int assigned = 2; } }");
        var edited = await CliIndexer.BuildForPublicationAsync(options, full.Snapshot, token);
        Assert.Equal("tier1a-local", edited.SyncMode);
        Assert.Contains(edited.Snapshot.Graph.Diagnostics ?? [], d => d is { Code: "cli.compilerErrors", Count: 2 });
        Assert.Contains(edited.Snapshot.Graph.Diagnostics ?? [], d => d is { Code: "cli.loaderLimitations", Count: 2 });
    }

    [Fact]
    public async Task CustomDesignTimeTargetsRunOnlyOnceDuringFallback()
    {
        await Restore(token);
        Assert.True(SemanticEnvironment.TryRegister(Root, out var reason), reason);
        Assert.SkipUnless(SemanticEnvironment.SupportsThreadedBuild, "The registered SDK does not support threaded builds.");
        var project = Path.Combine(Root, "Library", "Library.csproj");
        var marker = Path.Combine(Root, "Library", "marker.txt");
        File.WriteAllText(project, File.ReadAllText(project).Replace("</Project>", """
            <Target Name="RecordBuild" BeforeTargets="CoreCompile">
              <WriteLinesToFile File="$(MSBuildProjectDirectory)/marker.txt" Lines="run" />
            </Target>
            </Project>
            """, StringComparison.Ordinal));
        using var candidate = MSBuildWorkspace.Create();
        Assert.Null(await DesignTimeSolution.TryBuildAsync(candidate.Properties, project, null, token));
        var result = await SemanticLoader.LoadAsync(new SemanticLoadOptions(project), token);
        Assert.Single(result.Compilations);
        Assert.Equal(["run"], File.ReadAllLines(marker));
    }

    [Fact]
    public async Task FallbackForCustomEncodingRunsAnImportedBuildTargetOnce()
    {
        var directory = Path.Combine(Root, "Library");
        await Restore(token);
        File.WriteAllText(Path.Combine(directory, "Directory.Build.targets"), """
            <Project>
              <PropertyGroup><CodePage>65001</CodePage></PropertyGroup>
              <Target Name="RecordBuild" BeforeTargets="CoreCompile">
                <WriteLinesToFile File="$(MSBuildProjectDirectory)/marker.txt" Lines="run" />
              </Target>
            </Project>
            """);
        Assert.True(SemanticEnvironment.TryRegister(Root, out var reason), reason);
        using var compiler = new ProjectBuildRecipeCache();
        using var loaded = await SemanticLoader.LoadCandidateAsync(
            new(Path.Combine(directory, "Library.csproj")), token, compiler: compiler);
        Assert.Single(loaded.Result.Compilations);
        Assert.Null(loaded.Recipes);
        Assert.Equal(["run"], File.ReadAllLines(Path.Combine(directory, "marker.txt")));
    }

    [Fact]
    public async Task SharedEvaluationKeepsImportedOutputExclusions()
    {
        var props = Path.Combine(Root, "Directory.Build.props");
        File.WriteAllText(props, """
            <Project><PropertyGroup><BaseOutputPath>generated-site/</BaseOutputPath></PropertyGroup></Project>
            """);
        await Restore(token);
        Assert.True(SemanticEnvironment.TryRegister(Root, out var reason), reason);
        Assert.SkipUnless(SemanticEnvironment.SupportsThreadedBuild, "The registered SDK does not support threaded builds.");
        using var prepared = CliOutputDirectories.TryPrepare(Root, options.Target, options, token);
        Assert.NotNull(prepared);
        var expected = CliOutputDirectories.Evaluate(Root, options.Target, new HashSet<string>(), options, token);
        var actual = CliOutputDirectories.Evaluate(Root, options.Target, new HashSet<string>(), options, token, prepared);
        Assert.Contains(Path.Combine(Root, "App", "generated-site"), actual.Paths);
        Assert.Contains(props, actual.Imports);
        Assert.True(expected.Paths.SetEquals(actual.Paths));
        Assert.True(expected.Imports.SetEquals(actual.Imports));
        using var loaded = await SemanticLoader.LoadCandidateAsync(
            new SemanticLoadOptions(options.Target, options.Configuration, options.Platform), token, prepared);
        Assert.Equal(2, loaded.Result.Compilations.Count);
        Assert.NotEmpty(loaded.Result.GeneratedDocuments);
    }

    [Fact]
    public void OutputScanKeepsItsOwnConditionsWhenCompilerGlobalsDiffer()
    {
        var props = Path.Combine(Root, "Directory.Build.props");
        File.WriteAllText(props, """
            <Project>
              <PropertyGroup Condition="'$(SkipCompilerExecution)' != 'true'">
                <BaseOutputPath>generated-site/</BaseOutputPath>
              </PropertyGroup>
            </Project>
            """);
        Assert.True(SemanticEnvironment.TryRegister(Root, out var reason), reason);
        using var prepared = CliOutputDirectories.TryPrepare(Root, options.Target, options, token);
        Assert.Null(prepared);
        var outputs = CliOutputDirectories.Evaluate(Root, options.Target, new HashSet<string>(), options, token);
        Assert.Contains(Path.Combine(Root, "App", "generated-site"), outputs.Paths);
    }

    [Fact]
    public async Task ChangedImportWithSameTimestampForcesFreshEvaluation()
    {
        var props = Path.Combine(Root, "Directory.Build.props");
        const string build = "<Project><PropertyGroup><DefineConstants>OLD</DefineConstants></PropertyGroup></Project>";
        File.WriteAllText(props, build);
        File.WriteAllText(Path.Combine(Root, "Library", "Extra.cs"), """
            #if NEW
            public class Extra { }
            #endif
            """);
        await Restore(token);
        Assert.True(SemanticEnvironment.TryRegister(Root, out var reason), reason);
        Assert.SkipUnless(SemanticEnvironment.SupportsThreadedBuild, "The registered SDK does not support threaded builds.");
        using var prepared = CliOutputDirectories.TryPrepare(Root, options.Target, options, token);
        Assert.NotNull(prepared);
        var stamp = File.GetLastWriteTimeUtc(props);
        File.WriteAllText(props, build.Replace("OLD", "NEW", StringComparison.Ordinal));
        File.SetLastWriteTimeUtc(props, stamp);
        using var loaded = await SemanticLoader.LoadCandidateAsync(
            new SemanticLoadOptions(options.Target, options.Configuration, options.Platform), token, prepared);
        var library = loaded.Result.Compilations.Values.Single(c => c.AssemblyName == "Library");
        Assert.NotNull(library.GetTypeByMetadataName("Extra"));
    }
}
