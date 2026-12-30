namespace SharpDeps.Cli.Tests;

using Microsoft.CodeAnalysis.MSBuild;
using Microsoft.CodeAnalysis.Text;
using SharpDeps.Analysis.Roslyn.Symbols;

public sealed class SemanticSessionWorkspaceTests
{
    [Fact]
    public async Task RepeatedMethodEditsRetainRazorRegexAndAdditionalInputsUntilTheirSourceChanges()
    {
        var token = TestContext.Current.CancellationToken;
        var root = Directory.CreateTempSubdirectory("sd-compiler-");
        try
        {
            var target = Path.Combine(root.FullName, "App.slnx");
            var file = Path.Combine(root.FullName, "Body.cs");
            var razor = Path.Combine(root.FullName, "View.razor");
            File.WriteAllText(target, """<Solution><Project Path="App.csproj"/></Solution>""");
            File.WriteAllText(Path.Combine(root.FullName, "App.csproj"), """
                <Project Sdk="Microsoft.NET.Sdk.Razor">
                  <PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>
                  <ItemGroup>
                    <FrameworkReference Include="Microsoft.AspNetCore.App" />
                    <AdditionalFiles Include="rules.txt" />
                  </ItemGroup>
                </Project>
                """);
            File.WriteAllText(Path.Combine(root.FullName, "rules.txt"), "enabled");
            var config = Path.Combine(root.FullName, ".editorconfig");
            File.WriteAllText(config, "root = true\n[Body.cs]\ndotnet_diagnostic.CS0168.severity = error\n");
            File.WriteAllText(razor, """@page "/old" """);
            File.WriteAllText(file, Code("return 1;"));
            await OracleProcess.ExecuteAsync(root.FullName, ["restore", target, "--verbosity", "quiet"], token);
            Assert.True(SemanticEnvironment.TryRegister(root.FullName, out var reason), reason);
            using var workspace = MSBuildWorkspace.Create();
            var builds = await Task.WhenAll(
                DesignTimeSolution.TryBuildAsync(workspace.Properties, target, null, token),
                DesignTimeSolution.TryBuildAsync(workspace.Properties, target, null, token));
            Assert.All(builds, result => Assert.NotNull(result));
            var commands = builds[0]!;
            using var compiler = new ProjectBuildRecipeCache();
            var options = new SemanticLoadOptions(target);
            using var cold = await compiler.TryLoadAsync(commands, options, token);
            Assert.NotNull(cold);
            var loaded = cold.Result;
            var recipe = Assert.Single(cold.Recipes!).Value;
            var key = recipe.Variant.VariantKey;
            Assert.Contains(loaded.GeneratedDocuments, d => d.GeneratorIdentity == ProjectBuildRecipe.RazorIdentity);
            Assert.Contains(loaded.GeneratedDocuments, d => d.GeneratorIdentity == ProjectBuildRecipe.RegexIdentity);
            Assert.Contains(Path.Combine(root.FullName, "rules.txt"), recipe.Additional);
            Assert.True(recipe.SupportsLiteralReuse);
            for (var i = 2; i < 22; i++) await Change(file, Code($"return {i};"), 0);
            await Change(file, Code("return System.Math.Max(13, 7);"), 0);
            await Change(file, Code("int unused; return 1;"), 1);
            await Change(file, Code("return 3;"), 0, retain: false);
            await Change(razor, """@page "/changed" """, 0, retain: false);
            Assert.Contains(loaded.GeneratedDocuments, d => d.Text!.Contains("/changed", StringComparison.Ordinal));
            await Change(file, Code("return 4;").Replace("abc", "xyz", StringComparison.Ordinal), 0, retain: false);
            Assert.Contains(loaded.GeneratedDocuments, d => d.GeneratorIdentity == ProjectBuildRecipe.RegexIdentity
                && d.Text!.Contains("xyz", StringComparison.Ordinal));

            File.WriteAllText(file, Code("int unused; return 1;"));
            File.WriteAllText(config, "root = true\n[Body.cs]\ndotnet_diagnostic.CS0168.severity = none\n");
            using var configured = await compiler.TryLoadAsync(commands, options, token);
            Assert.NotNull(configured);
            Assert.Equal(0, Assert.Single(configured.Result.Report.Variants).ErrorDiagnosticCount);
            Assert.Contains(configured.Result.Compilations[key].SyntaxTrees, tree => tree.FilePath == file
                && tree.GetText(token).ToString().Contains("int unused;", StringComparison.Ordinal));

            async Task Change(string input, string body, int errors, bool retain = true)
            {
                var before = loaded.Compilations[key];
                var original = before.SyntaxTrees.ToDictionary(tree => tree.FilePath);
                recipe = (recipe with { Variant = Assert.Single(loaded.Report.Variants) })
                    .WithSyntaxInputs(before, loaded.GeneratedDocuments, token);
                var hash = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(input)));
                var changes = new ProjectBuildRecipeCache.Changes(new HashSet<string> { input },
                    new Dictionary<string, byte[]> { [key] = PublicApiHashBuilder.Compute(before, token) },
                    _ => loaded.GeneratedDocuments.ToArray(), _ => Task.FromResult(Array.Empty<string>()),
                    _ => Task.FromResult(new HashSet<string>()), _ => null, input == file ? (File.ReadAllText(input).Length, hash) : null);
                File.WriteAllText(input, body);
                loaded = (await compiler.CompileAsync([recipe], options, token, changes)).Loaded;
                var current = loaded.Compilations[key];
                Assert.Equal(errors, Assert.Single(loaded.Report.Variants).ErrorDiagnosticCount);
                Assert.Equal(errors, current.GetDiagnostics(token).Count(d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error));
                if (!retain) return;
                foreach (var tree in current.SyntaxTrees)
                    if (tree.FilePath == file) Assert.NotSame(original[file], tree);
                    else Assert.Same(original[tree.FilePath], tree);
            }

            static string Code(string body) => $$"""
                using System.Text.RegularExpressions;
                public partial class Body
                {
                    public int Read() { {{body}} }
                    [GeneratedRegex("abc")] public static partial Regex Match();
                }
                """;
        }
        finally { root.Delete(true); }
    }

    [Theory]
    [InlineData(SourceHashAlgorithm.Sha1)]
    [InlineData(SourceHashAlgorithm.Sha256)]
    public void CapturesAndReplacementsPreserveCompilerTextEncodingAndChecksum(SourceHashAlgorithm algorithm)
    {
        var token = TestContext.Current.CancellationToken;
        var path = Path.GetTempFileName();
        try
        {
            var tree = CSharpSyntaxTree.ParseText("", path: path, cancellationToken: token);
            foreach (var encoding in new Encoding[] { new UTF8Encoding(false), new UTF8Encoding(true),
                         new UnicodeEncoding(false, true), new UnicodeEncoding(true, true) })
            foreach (var value in new[] { "日本語", "日本語🙂" })
            {
                var code = $"class Sample {{ string Value() => \"{value}\"; }}";
                var bytes = encoding.GetPreamble().Concat(encoding.GetBytes(code)).ToArray();
                var captured = ProjectBuildRecipeCache.Read(path, algorithm, token, new Dictionary<string, byte[]> { [path] = bytes });
                File.WriteAllBytes(path, bytes);
                tree = ProjectBuildRecipeCache.Update(tree, algorithm, token);
                Assert.Equal(ProjectBuildRecipeCache.Read(path, algorithm, token).CanBeEmbedded, captured.CanBeEmbedded);
                foreach (var source in new[] { tree.GetText(token), captured })
                {
                    Assert.Equal(code, source.ToString());
                    Assert.Equal(encoding.WebName, source.Encoding!.WebName);
                    Assert.Equal(encoding.GetPreamble(), source.Encoding.GetPreamble());
                    Assert.Equal(algorithm, source.ChecksumAlgorithm);
                    Assert.Equal(algorithm == SourceHashAlgorithm.Sha1 ? SHA1.HashData(bytes) : SHA256.HashData(bytes),
                        source.GetChecksum().ToArray());
                }
            }
        }
        finally { File.Delete(path); }
    }
}
