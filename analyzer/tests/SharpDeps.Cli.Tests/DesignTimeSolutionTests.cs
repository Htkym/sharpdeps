using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.MSBuild;
using SharpDeps.Analysis.Roslyn;
using Xunit;

namespace SharpDeps.Cli.Tests;

public sealed partial class IncrementalSyncTests
{
    [Fact]
    public async Task ThreadedDesignTimeBuildPreservesReferencesAndGeneratedSources()
    {
        using var fixture = new Fixture();
        var token = TestContext.Current.CancellationToken;
        var library = Path.Combine(fixture.Root, "Library", "Library.csproj");
        File.WriteAllText(Path.Combine(fixture.Root, "Shared.cs"), "public record Shared(int Id);");
        File.WriteAllText(Path.Combine(fixture.Root, "rules.txt"), "checks");
        File.WriteAllText(Path.Combine(fixture.Root, ".editorconfig"), """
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
        await fixture.Restore(token);
        Assert.True(SemanticEnvironment.TryRegister(fixture.Root, out var reason), reason);
        Assert.SkipUnless(SemanticEnvironment.SupportsThreadedBuild, "The registered SDK does not support threaded builds.");
        using var candidate = MSBuildWorkspace.Create();
        var commands = await DesignTimeSolution.TryBuildAsync(candidate.Properties, fixture.Options.Target, null, token);
        Assert.NotNull(commands);
        var actual = DesignTimeSolution.TryOpen(commands, candidate, token);
        Assert.NotNull(actual);
        var options = new SemanticLoadOptions(fixture.Options.Target);
        var result = await SemanticLoader.EvaluateAsync(actual, options, [], token);
        Assert.NotEmpty(result.GeneratedDocuments);
        using var compiler = new ProjectBuildRecipeCache();
        using var direct = await compiler.TryLoadAsync(commands, options, token);
        Assert.NotNull(direct);
        Assert.NotNull(direct.Recipes);
        Assert.Equal(result.GeneratedDocuments.OrderBy(d => d.FilePath),
            direct.Result.GeneratedDocuments.OrderBy(d => d.FilePath));
        using var reference = MSBuildWorkspace.Create();
        var expected = await reference.OpenSolutionAsync(fixture.Options.Target, cancellationToken: token);
        Assert.Equal(expected.ProjectIds.Count, actual.ProjectIds.Count);
        foreach (var project in expected.Projects)
        {
            var loaded = actual.Projects.Single(p => p.FilePath == project.FilePath);
            Assert.Equal(project.ProjectReferences.Select(r => expected.GetProject(r.ProjectId)!.FilePath),
                loaded.ProjectReferences.Select(r => actual.GetProject(r.ProjectId)!.FilePath));
            var before = await project.GetCompilationAsync(token);
            var key = SemanticLoader.VariantKeyFor(loaded, options);
            Assert.NotNull(before);
            var variant = result.Report.Variants.Single(v => v.VariantKey == key);
            var recipe = ProjectBuildRecipe.Capture(loaded, variant, options);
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
        using var fixture = new Fixture();
        var token = TestContext.Current.CancellationToken;
        var project = Path.Combine(fixture.Root, "App", "App.csproj");
        File.WriteAllText(project, File.ReadAllText(project).Replace("</PropertyGroup>",
            "<WarningsAsErrors>CS0219</WarningsAsErrors></PropertyGroup>", StringComparison.Ordinal));
        File.WriteAllText(Path.Combine(fixture.Root, ".editorconfig"), """
            root = true

            [*.cs]
            dotnet_diagnostic.CS0168.severity = error
            """);
        File.WriteAllText(Path.Combine(fixture.Root, "App", "Missing.cs"), "class Missing : UnknownBase { }");
        var source = Path.Combine(fixture.Root, "App", "Checks.cs");
        File.WriteAllText(source, "class Checks { void Run() { int unset; int assigned = 1; } }");
        await fixture.Restore(token);
        var full = await CliIndexer.BuildForPublicationAsync(fixture.Options, null, token);
        Assert.Contains(full.Snapshot.Graph.Diagnostics ?? [], d => d is { Code: "cli.compilerErrors", Count: 3 });
        Assert.Contains(full.Snapshot.Graph.Diagnostics ?? [], d => d is { Code: "cli.loaderLimitations", Count: 2 });

        File.WriteAllText(source, "class Checks { void Run() { int assigned = 2; } }");
        var edited = await CliIndexer.BuildForPublicationAsync(fixture.Options, full.Snapshot, token);
        Assert.Equal("tier1a-local", edited.SyncMode);
        Assert.Contains(edited.Snapshot.Graph.Diagnostics ?? [], d => d is { Code: "cli.compilerErrors", Count: 2 });
        Assert.Contains(edited.Snapshot.Graph.Diagnostics ?? [], d => d is { Code: "cli.loaderLimitations", Count: 2 });
    }

    [Fact]
    public async Task CustomDesignTimeTargetsRunOnlyOnceDuringFallback()
    {
        using var fixture = new Fixture();
        var token = TestContext.Current.CancellationToken;
        await fixture.Restore(token);
        Assert.True(SemanticEnvironment.TryRegister(fixture.Root, out var reason), reason);
        Assert.SkipUnless(SemanticEnvironment.SupportsThreadedBuild, "The registered SDK does not support threaded builds.");
        var project = Path.Combine(fixture.Root, "Library", "Library.csproj");
        var marker = Path.Combine(fixture.Root, "Library", "marker.txt");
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
        using var fixture = new Fixture();
        var token = TestContext.Current.CancellationToken;
        var directory = Path.Combine(fixture.Root, "Library");
        await fixture.Restore(token);
        File.WriteAllText(Path.Combine(directory, "Directory.Build.targets"), """
            <Project>
              <PropertyGroup><CodePage>65001</CodePage></PropertyGroup>
              <Target Name="RecordBuild" BeforeTargets="CoreCompile">
                <WriteLinesToFile File="$(MSBuildProjectDirectory)/marker.txt" Lines="run" />
              </Target>
            </Project>
            """);
        Assert.True(SemanticEnvironment.TryRegister(fixture.Root, out var reason), reason);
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
        using var fixture = new Fixture();
        var token = TestContext.Current.CancellationToken;
        var props = Path.Combine(fixture.Root, "Directory.Build.props");
        File.WriteAllText(props, """
            <Project><PropertyGroup><BaseOutputPath>generated-site/</BaseOutputPath></PropertyGroup></Project>
            """);
        await fixture.Restore(token);
        Assert.True(SemanticEnvironment.TryRegister(fixture.Root, out var reason), reason);
        Assert.SkipUnless(SemanticEnvironment.SupportsThreadedBuild, "The registered SDK does not support threaded builds.");
        var options = fixture.Options;
        using var prepared = CliOutputDirectories.TryPrepare(fixture.Root, options.Target, options, token);
        Assert.NotNull(prepared);
        var expected = CliOutputDirectories.Evaluate(fixture.Root, options.Target, new HashSet<string>(), options, token);
        var actual = CliOutputDirectories.Evaluate(fixture.Root, options.Target, new HashSet<string>(), options, token, prepared);
        Assert.Contains(Path.Combine(fixture.Root, "App", "generated-site"), actual.Paths);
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
        using var fixture = new Fixture();
        var token = TestContext.Current.CancellationToken;
        var props = Path.Combine(fixture.Root, "Directory.Build.props");
        File.WriteAllText(props, """
            <Project>
              <PropertyGroup Condition="'$(SkipCompilerExecution)' != 'true'">
                <BaseOutputPath>generated-site/</BaseOutputPath>
              </PropertyGroup>
            </Project>
            """);
        Assert.True(SemanticEnvironment.TryRegister(fixture.Root, out var reason), reason);
        var options = fixture.Options;
        using var prepared = CliOutputDirectories.TryPrepare(fixture.Root, options.Target, options, token);
        Assert.Null(prepared);
        var outputs = CliOutputDirectories.Evaluate(fixture.Root, options.Target, new HashSet<string>(), options, token);
        Assert.Contains(Path.Combine(fixture.Root, "App", "generated-site"), outputs.Paths);
    }

    [Fact]
    public async Task ChangedImportWithSameTimestampForcesFreshEvaluation()
    {
        using var fixture = new Fixture();
        var token = TestContext.Current.CancellationToken;
        var props = Path.Combine(fixture.Root, "Directory.Build.props");
        const string build = "<Project><PropertyGroup><DefineConstants>OLD</DefineConstants></PropertyGroup></Project>";
        File.WriteAllText(props, build);
        File.WriteAllText(Path.Combine(fixture.Root, "Library", "Extra.cs"), """
            #if NEW
            public class Extra { }
            #endif
            """);
        await fixture.Restore(token);
        Assert.True(SemanticEnvironment.TryRegister(fixture.Root, out var reason), reason);
        Assert.SkipUnless(SemanticEnvironment.SupportsThreadedBuild, "The registered SDK does not support threaded builds.");
        var options = fixture.Options;
        using var prepared = CliOutputDirectories.TryPrepare(fixture.Root, options.Target, options, token);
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
