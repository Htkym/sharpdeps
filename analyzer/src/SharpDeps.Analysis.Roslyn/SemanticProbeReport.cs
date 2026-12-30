namespace SharpDeps.Analysis.Roslyn;

public sealed record SemanticProbeReport(
    SemanticProfileInfo Profile,
    IReadOnlyList<ProjectVariantInfo> Variants,
    IReadOnlyList<ReferenceEdgeInfo> References,
    IReadOnlyList<ProbeDiagnostic> Diagnostics,
    IReadOnlyList<ProbeLimitation> Limitations,
    int UnresolvedReferences);

/// <summary>
/// The analysis profile the loader actually used. Changing any input produces a new
/// analysis, so the profile is reported alongside the result (never assumed).
/// </summary>
public sealed record SemanticProfileInfo(
    string Configuration,
    string? Platform,
    string ProfileHash,
    IReadOnlyList<SemanticVariantInfo> Variants);

public sealed record SemanticVariantInfo(
    string ProjectName,
    string ProjectPath,
    string? TargetFramework);

internal sealed record DiagnosticSite(string Path, int Line, string? Symbol = null)
{
    internal static DiagnosticSite? From(Location? location, string? symbol = null)
        => location is { IsInSource: true } && location.GetLineSpan() is { IsValid: true } span
            ? new(span.Path, span.StartLinePosition.Line + 1, symbol) : null;
}

public sealed record ProjectVariantInfo(
    string ProjectName,
    string ProjectPath,
    string? TargetFramework,
    string Configuration,
    string VariantKey,
    string LoadState,
    int GeneratedDocumentCount,
    string? GeneratedDocumentError,
    int AddedTransitiveReferences,
    bool CompilationObtained,
    int ErrorDiagnosticCount,
    string? FailureReason,
    string Kind = "unknown")
{
    internal DiagnosticSite? CompilerSite { get; init; }
    internal DiagnosticSite? GeneratorSite { get; init; }
    internal int GeneratorErrorCount { get; init; }
    internal string? FirstGeneratorErrorCode { get; init; }
    internal string? FirstCompilerErrorCode { get; init; }
}

public sealed record ReferenceEdgeInfo(
    string SourceVariantKey,
    string SourceProjectName,
    string SourceTargetFramework,
    string TargetProjectName,
    string TargetProjectPath,
    string? TargetVariantKey,
    string? TargetTargetFramework,
    string Resolution,
    string? Note);

public sealed record ProbeDiagnostic(string Kind, string Message);

public sealed record ProbeLimitation(string Code, string Message, int? Count);
