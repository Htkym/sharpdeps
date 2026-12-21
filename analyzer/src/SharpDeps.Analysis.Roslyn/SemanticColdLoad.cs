using Microsoft.CodeAnalysis;

namespace SharpDeps.Analysis.Roslyn;

internal sealed class SemanticColdLoad(Workspace? workspace, Solution? solution, SemanticLoadResult result) : IDisposable
{
    private Workspace? ownedWorkspace = workspace;
    internal Solution? Solution { get; } = solution;
    internal IReadOnlyDictionary<string, ProjectBuildRecipe>? Recipes { get; init; }
    internal SemanticLoadResult Result { get; } = result;
    public void Dispose() => Interlocked.Exchange(ref ownedWorkspace, null)?.Dispose();
}
