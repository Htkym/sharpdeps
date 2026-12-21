using Microsoft.CodeAnalysis;

namespace SharpDeps.Analysis.Roslyn;

internal sealed class SemanticColdLoad(Workspace? workspace, Solution? solution, SemanticLoadOptions options,
    IReadOnlyList<ProbeDiagnostic> diagnostics, SemanticLoadResult result) : IDisposable
{
    private Workspace? ownedWorkspace = workspace;
    internal Solution? Solution { get; } = solution;
    internal IReadOnlyDictionary<string, ProjectBuildRecipe>? Recipes { get; init; }
    internal SemanticLoadOptions Options { get; } = options;
    internal IReadOnlyList<ProbeDiagnostic> Diagnostics { get; } = diagnostics;
    internal SemanticLoadResult Result { get; } = result;
    public void Dispose() => Interlocked.Exchange(ref ownedWorkspace, null)?.Dispose();
}
