using SharpDeps.Analysis.Core.Identity;
using SharpDeps.Analysis.Roslyn;
using SharpDeps.Analysis.Roslyn.Symbols;
using Xunit;

namespace SharpDeps.Analysis.Tests;

internal sealed record SemanticFixture(SymbolIndexInput[] Inputs, SourceDocumentRegistry Documents, SymbolIndex Index,
    SymbolResolver Resolver, SemanticLoadResult Load)
{
    public const string Baseline = "semantic-baseline/SemanticBaseline.sln";

    public static void RegisterMSBuild()
        => Assert.True(SemanticEnvironment.TryRegister(TestPaths.RepositoryRoot, out var reason), reason ?? "MSBuild registration failed.");

    public static Task<SemanticLoadResult> LoadAsync(string target = Baseline, string configuration = "Debug")
    {
        var path = TestPaths.Fixture(target.Replace('/', Path.DirectorySeparatorChar));
        Assert.True(File.Exists(path), $"Fixture not found: {path}");
        return SemanticLoader.LoadAsync(new(path, configuration), TestContext.Current.CancellationToken);
    }

    public static async Task<SemanticFixture> IndexBaselineAsync()
    {
        var load = await LoadAsync();
        var root = TestPaths.Fixture("semantic-baseline");
        var documents = new SourceDocumentRegistry(Identity.WorkspaceRootId(root), root);
        var inputs = load.Report.Variants
            .Where(variant => variant.LoadState == "loaded" && load.Compilations.ContainsKey(variant.VariantKey))
            .Select(variant => new SymbolIndexInput(variant.VariantKey, variant.ProjectName, load.Compilations[variant.VariantKey]))
            .ToArray();
        Assert.True(inputs.Length != 0, string.Join(Environment.NewLine,
            load.Report.Diagnostics.Select(d => d.Message).Concat(load.Report.Limitations.Select(d => d.Message))));
        var index = SymbolIndexBuilder.Build(documents, inputs, TestContext.Current.CancellationToken);
        return new(inputs, documents, index, new SymbolResolver(load.DefiningVariantByAssembly), load);
    }
}
