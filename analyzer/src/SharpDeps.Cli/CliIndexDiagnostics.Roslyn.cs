namespace SharpDeps.Cli;

using System.Text.RegularExpressions;

internal static partial class CliIndexDiagnostics
{
    internal static CliIndexException Semantic(string code, SemanticProbeReport report, ProjectVariantInfo? variant,
        string? requestedPath = null, string? requestedFramework = null)
    {
        var failures = report.Diagnostics.Where(d => d.Kind == "Failure").ToArray();
        var loadFailure = report.Limitations.FirstOrDefault(l => l.Code == "semantic.loadFailed");
        var count = failures.LongLength + (loadFailure is null ? 0 : 1)
            + report.Variants.Sum(v => (long)v.ErrorDiagnosticCount);
        var message = variant?.FailureReason ?? failures.FirstOrDefault()?.Message ?? loadFailure?.Message;
        if (variant?.FailureReason is { } reason && !failures.Any(d => d.Message == reason)) count++;
        var project = Path.GetFileName((variant?.ProjectPath ?? requestedPath)?.Replace('\\', '/'));
        var diagnostic = variant?.FirstCompilerErrorCode is { } compiler && Regex.IsMatch(compiler, @"^CS[0-9]{4,5}$")
            ? compiler : message is null ? null : DescribeFailure(message);
        return Attach(new CliIndexException(code), new("semantic-load", "input-scan",
            Reason: code == "CLI_RESTORE_REQUIRED" ? "restore-required" :
                variant?.LoadState == "failed" ? "project-load-failed" :
                variant?.GeneratedDocumentError is not null ? "generated-input-unavailable" :
                variant is { ErrorDiagnosticCount: > 0 } ? "compilation-errors" :
                report.UnresolvedReferences > 0 ? "project-references-unresolved" :
                loadFailure is not null || failures.Length > 0 ? "project-load-failed" :
                variant is { CompilationObtained: false } ? "compilation-unavailable" : "variant-unavailable",
            SdkVersion: Identifier(SemanticEnvironment.RegisteredSdkVersion), Project: Identifier(project),
            TargetFramework: Identifier(variant?.TargetFramework ?? requestedFramework),
            RepresentativeDiagnostic: diagnostic, RemainingDiagnostics: Math.Max(0, count - (diagnostic is null ? 0 : 1)),
            Causes: code == "CLI_RESTORE_REQUIRED" ? null : LoadCauses(report, report.Variants).ToArray()));
    }

    internal static CliIndexException Collision(MemberIdentityCollisionException error)
    {
        var sites = error.Declarations.Select(d =>
        {
            var site = d.Member.Declarations.FirstOrDefault();
            var file = site?.RelativePath;
            if (file != null)
            {
                try { IndexSnapshotValidator.ValidateRelativePath(file); }
                catch (IndexStoreException) { file = null; }
            }
            return new CollisionSite(Declaration(d.Type), Declaration(d.Member.Name), file, site?.StartLine + 1);
        }).ToArray();
        return Attach(new CliIndexException("CLI_MEMBER_ID_COLLISION"), new("semantic-extraction", "semantic-load",
            "member-id-collision", Project: Identifier(error.Project), TargetFramework: Identifier(error.TargetFramework),
            Declarations: sites.Select(s => s.File == null ? s.Member : $"{s.Member} ({Path.GetFileName(s.File)}:{s.Line})").ToArray(),
            DeclarationSites: sites));
    }

    private static string Declaration(string value) => value is { Length: > 0 and <= 256 } &&
        !value.Any(c => c is '/' or '\\' || char.IsControl(c)) ? value : "(unavailable)";

    internal static CliIndexDiagnostic Incomplete(SemanticProbeReport report, IReadOnlyList<ProjectVariantInfo> variants,
        IReadOnlyList<HarnessGraphDiagnostic> diagnostics, Dictionary<string, CollectedEvidence> examples,
        IReadOnlyDictionary<string, CliProjectReuse.Extraction> extractions, IReadOnlyList<SourceDocument> documents)
    {
        var causes = LoadCauses(report, variants).ToList();
        var reason = causes.FirstOrDefault()?.Code switch
        {
            "cli.generatorErrors" => "generator-errors",
            "cli.compilerErrors" => "compilation-errors",
            "cli.unresolvedProjectReferences" => "project-references-unresolved",
            "cli.loadFailures" => "project-load-failed",
            _ => "graph-incomplete"
        };
        foreach (var diagnostic in diagnostics.OrderByDescending(d => d.Count).ThenBy(d => d.Code, StringComparer.Ordinal))
        {
            var example = examples.GetValueOrDefault(diagnostic.Code);
            var sample = variants.FirstOrDefault(v => diagnostic.Code switch
            {
                "roslyn.dynamicReferences" => extractions[v.VariantKey].Stats.DynamicReferences > 0,
                "roslyn.unresolvedReferences" => extractions[v.VariantKey].Stats.UnresolvedOperations > 0,
                "roslyn.candidateSymbols" => extractions[v.VariantKey].Stats.CandidateOnlySymbols > 0,
                _ => v.VariantKey == example?.SourceVariantId
            });
            DiagnosticSite? site = null;
            string? symbol = null;
            if (sample != null && diagnostic.Code is "roslyn.dynamicReferences" or "roslyn.unresolvedReferences" or "roslyn.candidateSymbols")
            {
                var extraction = extractions[sample.VariantKey];
                var isDynamic = diagnostic.Code == "roslyn.dynamicReferences";
                if (isDynamic) site = extraction.DynamicSite;
                if ((isDynamic || extraction.Stats is { CandidateOnlySymbols: 0 } or { UnresolvedOperations: 0 }) &&
                    extraction.UnboundCalls.FirstOrDefault(c => c.Dynamic == isDynamic) is { } call)
                {
                    site = new(call.Path, call.Line);
                    symbol = call.Name;
                }
            }
            else if (example?.Evidence.PhysicalSpan is { } span &&
                documents.FirstOrDefault(d => d.Id == example.Evidence.DocumentId) is { } document)
            {
                site = new(document.RelativePath, span.StartLine + 1);
                if (sample != null)
                {
                    var symbols = extractions[sample.VariantKey].Symbols;
                    var source = example.CanonicalSourceMemberId ?? example.Evidence.SourceMemberId;
                    symbol = symbols.Members.FirstOrDefault(m => m.Id == source)?.Name
                        ?? symbols.Types.FirstOrDefault(t => t.Id == example.Evidence.SourceEntityId)?.Name;
                }
            }
            causes.Add(Cause(diagnostic.Code, diagnostic.Count, sample, site: site) with { Symbol = Identifier(symbol ?? site?.Symbol) });
        }
        var first = causes.FirstOrDefault();
        return new("semantic-extraction", "semantic-load", reason, SdkVersion: Identifier(SemanticEnvironment.RegisteredSdkVersion),
            Project: first?.Project, TargetFramework: first?.TargetFramework,
            RepresentativeDiagnostic: first?.Diagnostic ?? first?.Code, Causes: causes.ToArray());
    }

    private static IEnumerable<CoverageCause> LoadCauses(SemanticProbeReport report, IReadOnlyList<ProjectVariantInfo> variants)
    {
        if (variants.FirstOrDefault(v => v.GeneratorErrorCount > 0) is { } generator)
            yield return Cause("cli.generatorErrors", variants.Sum(v => v.GeneratorErrorCount), generator,
                generator.FirstGeneratorErrorCode, generator.GeneratorSite);
        if (variants.FirstOrDefault(v => v.ErrorDiagnosticCount > v.GeneratorErrorCount) is { } compiler)
            yield return Cause("cli.compilerErrors", variants.Sum(v => v.ErrorDiagnosticCount - v.GeneratorErrorCount),
                compiler, compiler.FirstCompilerErrorCode, compiler.CompilerSite);
        if (report.UnresolvedReferences > 0)
        {
            var key = report.References.FirstOrDefault(r => r.Resolution == "unresolved")?.SourceVariantKey;
            yield return Cause("cli.unresolvedProjectReferences", report.UnresolvedReferences,
                report.Variants.FirstOrDefault(v => v.VariantKey == key));
        }
        if (report.Diagnostics.FirstOrDefault(d => d.Kind == "Failure") is { } failure)
            yield return Cause("cli.loadFailures", report.Diagnostics.Count(d => d.Kind == "Failure"),
                report.Variants.FirstOrDefault(v => v.FailureReason == failure.Message), DescribeFailure(failure.Message));
    }

    private static CoverageCause Cause(string code, int count, ProjectVariantInfo? variant, string? diagnostic = null,
        DiagnosticSite? site = null)
        => new(code, count, Identifier(Path.GetFileName(variant?.ProjectPath.Replace('\\', '/'))),
            Identifier(variant?.TargetFramework), diagnostic is { Length: <= 64 } &&
                Regex.IsMatch(diagnostic, @"\A[A-Za-z][A-Za-z0-9_-]*\z") ? diagnostic : null,
            Identifier(Path.GetFileName(site?.Path.Replace('\\', '/'))), site?.Line);

    private static string DescribeFailure(string message)
    {
        var match = Regex.Match(message, @"\b(?:MSB|NETSDK|NU|CS)[0-9]{4,5}\b",
            RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
        if (match.Success) return match.Value;
        if (message.Contains("and has not been tested with it", StringComparison.OrdinalIgnoreCase)
            || message.Contains("does not support targeting", StringComparison.OrdinalIgnoreCase))
            return "unsupported-target";
        return "workspace-load-failure";
    }

    private static string? Identifier(string? value) => value is { Length: > 0 and <= 128 }
        && value.All(c => char.IsLetterOrDigit(c) || c is '.' or '-' or '_' or '+' or ' ') ? value : null;
}
