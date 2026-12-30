namespace SharpDeps.Cli;

internal sealed record CoverageCause(string Code, int Count, string? Project = null, string? TargetFramework = null,
    string? Diagnostic = null, string? File = null, int? Line = null, string? Symbol = null);

internal sealed record CollisionSite(string Type, string Member, string? File, int? Line);

internal sealed record CliIndexDiagnostic(string Stage, string? LastCompletedStage = null, string? Reason = null,
    long? Limit = null, long? Observed = null, string? SdkVersion = null, string? Project = null,
    string? TargetFramework = null, string? RepresentativeDiagnostic = null, long? RemainingDiagnostics = null,
    CoverageCause[]? Causes = null, string[]? Declarations = null, CollisionSite[]? DeclarationSites = null)
{
    public string? Category => Reason switch
    {
        "restore-required" => "RESTORE_REQUIRED",
        "compilation-errors" or "generator-errors" => "COMPILE_ERRORS",
        "project-references-unresolved" => "REFERENCE_RESOLUTION_FAILED",
        "graph-incomplete" or "member-id-collision" => "GRAPH_PROJECTION_INCOMPLETE",
        _ => null
    };
}

internal static partial class CliIndexDiagnostics
{
    internal static T Attach<T>(T error, CliIndexDiagnostic diagnostic) where T : Exception
    {
        error.Data[typeof(CliIndexDiagnostic)] = diagnostic;
        return error;
    }

    internal static CliIndexDiagnostic? Get(Exception error) => error.Data[typeof(CliIndexDiagnostic)] as CliIndexDiagnostic;

    internal static CliIndexException Budget(string reason, long limit, long observed)
        => Attach(new CliIndexException("CLI_INPUT_BUDGET_EXCEEDED"), new("input-scan", Reason: reason,
            Limit: limit, Observed: observed));

    internal static bool IsExecutionDiagnostic(string code) => code is "cli.semanticVariantsLoaded" or "cli.semanticWorkspaceReused"
        or "cli.projectCollectorsExtracted" or "cli.projectCollectorsReused"
        || code.StartsWith("cli.projectExtracted.", StringComparison.Ordinal)
        || code.StartsWith("cli.projectReused.", StringComparison.Ordinal);
}
