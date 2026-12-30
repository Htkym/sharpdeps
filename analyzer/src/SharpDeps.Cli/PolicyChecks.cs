namespace SharpDeps.Cli;

using System.Text.Json.Serialization;

internal sealed partial class PolicyChecks(CliWorkspace workspace, IndexSnapshot snapshot, PolicyChecks.Policy policy,
    CancellationToken token)
{
    internal sealed record Examples(string Project, string Tfm);
    internal sealed record Rule(string Scope, string From, string To, bool Transitive = false);
    internal sealed record Policy(Examples? Examples = null, Rule[]? Forbid = null, string[]? Baseline = null);
    internal sealed record Finding(string Code, ResolutionKind ResolutionKind, EvidenceSpan EvidenceSpan, string? Heading = null,
        string? Symbol = null, string? Target = null, string? Scope = null, string? Dependency = null, string[]? Path = null,
        EvidenceSpan[]? Via = null, string? Key = null, bool? Baseline = null);
    internal sealed record Report(long Epoch, string SnapshotId, int ExamplesChecked, int NewViolations,
        Finding[] Findings, AnalysisCompleteness Completeness, int ExitCode)
    {
        internal string Render(bool json)
        {
            if (json) return JsonSerializer.Serialize(this, CliApplication.Json);
            var text = new StringBuilder();
            foreach (var item in Findings)
            {
                var at = item.EvidenceSpan;
                text.Append($"{at.FilePath}:{at.StartLine} [{at.Tfm}] {item.ResolutionKind} {item.Code}");
                if (item.Heading != null) text.Append($" under {item.Heading}");
                if (item.Symbol != null) text.Append($" {item.Symbol}");
                if (item.Target != null) text.Append($" -> {item.Target}");
                if (item.Path != null) text.Append($" {item.Scope} {item.Dependency} {string.Join(" -> ", item.Path)}");
                if (item.Key != null) text.Append(item.Baseline == true ? " baseline " : " new ").Append(item.Key);
                text.AppendLine();
            }
            text.AppendLine($"index: {Completeness.Freshness} (epoch {Epoch})");
            foreach (var reason in Completeness.PartialReasons) text.AppendLine($"partial: {reason}");
            foreach (var project in Completeness.ExcludedProjects) text.AppendLine($"excluded: {project}");
            foreach (var (key, count) in Completeness.TruncatedCounts) text.AppendLine($"omitted {key}: {count}");
            return text.Append($"examples: {ExamplesChecked}, new violations: {NewViolations}").ToString();
        }
    }

    private readonly Dictionary<string, IndexFile> files = snapshot.Files.Where(f => !f.Deleted).ToDictionary(f => f.SourceId);
    private readonly Dictionary<string, int[]> lines = [];
    private readonly HashSet<string> reasons = new(StringComparer.Ordinal);
    private readonly List<Finding> findings = [];
    private readonly Dictionary<string, int> truncated = [];
    private int checkedCount;
    private bool incomplete;
    private bool stale;

    internal static Report Run(CliWorkspace workspace, string path, bool trusted, CancellationToken token)
    {
        if (!trusted) throw new CliFailure("WORKSPACE_UNTRUSTED", 5);
        if (workspace.WorktreeReadonly) throw new CliFailure("WORKTREE_REQUIRES_LOCAL_INDEX", 5);
        if (!File.Exists(workspace.IndexPath)) throw new CliFailure("INDEX_MISSING", 3);
        var policy = Read(workspace.Root, path);
        var uuid = CliWorkspaceState.Open(workspace.Root, false).WorkspaceUuid;
        using var reader = IndexReader.Open(workspace.IndexPath, uuid, token);
        var snapshot = reader.Snapshot(token);
        return new PolicyChecks(workspace, snapshot, policy, token).Evaluate(reader, uuid);
    }

    private static Policy Read(string root, string path)
    {
        static CliFailure Invalid() => new("POLICY_INVALID", 2);
        static bool Valid(string value) => !string.IsNullOrWhiteSpace(value) && value.Length <= 1024 && !value.Any(char.IsControl);
        var file = CliPaths.InRoot(root, path);
        if (Path.IsPathRooted(path) || !File.Exists(file)) throw Invalid();
        using var stream = File.OpenRead(file);
        if (stream.Length is < 2 or > 1024 * 1024) throw Invalid();
        try
        {
            var policy = JsonSerializer.Deserialize<Policy>(stream, new JsonSerializerOptions
            {
                PropertyNamingPolicy = JsonNamingPolicy.CamelCase, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
                RespectRequiredConstructorParameters = true, RespectNullableAnnotations = true, AllowDuplicateProperties = false
            }) ?? throw Invalid();
            if (policy.Examples == null && policy.Forbid is not { Length: > 0 }
                || policy.Forbid is { Length: > 128 }
                || policy.Forbid?.Any(r => r == null || r.Scope is not ("project" or "namespace")
                    || !Valid(r.From) || !Valid(r.To) || r.From == r.To) == true
                || policy.Baseline?.Any(key => key is not { Length: 64 } || !key.All(char.IsAsciiHexDigit)) == true)
                throw Invalid();
            if (policy.Examples is { } examples)
            {
                if (!Valid(examples.Project) || !Valid(examples.Tfm)) throw Invalid();
                _ = CliPaths.InRoot(root, examples.Project);
                if (Path.IsPathRooted(examples.Project)) throw Invalid();
            }
            return policy;
        }
        catch (JsonException) { throw Invalid(); }
    }

    private Report Evaluate(IndexReader reader, Guid uuid)
    {
        var graph = snapshot.Graph;
        var diagnostics = graph.Diagnostics ?? [];
        var selected = diagnostics.Any(d => d.Code == "cli.explicitlySelectedProjects");
        var excluded = new SortedSet<string>(StringComparer.Ordinal);
        stale = IndexPaths.DirtyInputs(workspace.Root, snapshot.Files, token).Length != 0 ||
            !IncrementalSyncPlanner.ExternalUnchanged(snapshot.ExternalInputs) || reader.RequiresMarkdownUpgrade;
        var paths = files.Values.ToDictionary(f => f.RelativePath);
        foreach (var path in CliIndexer.WalkInputs(workspace.Root, workspace.IndexPath, token, null))
        {
            var relative = Relative(path);
            var input = paths.GetValueOrDefault(relative);
            if (relative.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase) && input?.Kind != "project")
                excluded.Add(relative);
            if ((!selected || CliIndexer.IsMarkdown(path)) && input == null) stale = true;
        }
        if (graph.Coverage != HarnessCoverage.CompleteWithinScope)
        {
            foreach (var diagnostic in diagnostics.Where(d => d.Code.StartsWith("roslyn.", StringComparison.Ordinal)
                || d.Code.StartsWith("markdown.", StringComparison.Ordinal) || d.Code is "cli.compilerErrors" or "cli.generatorErrors"))
                reasons.Add(diagnostic.Code.Split(':')[0]);
            if (!diagnostics.Any(d => d.Code == "cli.completeCodeCatalog")) Incomplete("code-incomplete");
        }
        if (stale) Incomplete("sync-required");
        else if (snapshot.Projects.Count == 0 || snapshot.Projects.Any(p => p.CacheLength == 0)) Incomplete("missing-project-recipes");
        else
        {
            if (policy.Forbid is { Length: > 0 } rules) CheckDependencies(rules);
            if (!stale && policy.Examples != null) CheckExamples(policy.Examples, reader, uuid);
            using var latest = IndexReader.Open(workspace.IndexPath, uuid, token);
            if (latest.ReadSummary().Snapshot != graph.SnapshotId)
            {
                stale = true;
                Incomplete("snapshot-changed");
            }
        }
        var ordered = findings.OrderBy(f => f.ResolutionKind != ResolutionKind.VerifiedStatic).ThenBy(f => f.Baseline == true)
            .ThenBy(f => f.EvidenceSpan.FilePath, StringComparer.Ordinal).ThenBy(f => f.EvidenceSpan.StartLine)
            .ThenBy(f => f.EvidenceSpan.Tfm, StringComparer.Ordinal).ThenBy(f => f.Key, StringComparer.Ordinal).ToArray();
        var failures = ordered.Count(f => f.ResolutionKind == ResolutionKind.VerifiedStatic && f.Baseline != true);
        if (ordered.Length > 1024) truncated["findings"] = ordered.Length - 1024;
        return new(graph.Generation, graph.SnapshotId, checkedCount, failures, ordered.Take(1024).ToArray(),
            new(stale ? "stale" : "fresh", reasons.Order(StringComparer.Ordinal).ToArray(), excluded.ToArray(), truncated, [], truncated.Count == 0 ? null : "Narrow the policy scope."),
            incomplete ? 4 : failures > 0 ? 1 : 0);
    }

    private void Incomplete(string reason)
    {
        incomplete = true;
        reasons.Add(reason);
    }

    private string Relative(string path) => Path.GetRelativePath(workspace.Root, path).Replace('\\', '/');

    private SourceFile ReadSource(IndexFile file)
    {
        var source = file.Kind switch
        {
            IndexFileKinds.GeneratedSource => new SourceFile(snapshot.StoredGeneratedBodies.Single(s => s.SourceId == file.SourceId).Body, false),
            IndexFileKinds.PackageSource => new SourceFile(snapshot.StoredPackageBodies.Single(s => s.SourceId == file.SourceId).Body, false),
            _ => SourceFile.Open(workspace.Root, file.RelativePath, Convert.FromHexString(file.ContentHash), file.ByteLength, null, token)
        };
        if (source.Changed) throw new CliFailure("SOURCE_CHANGED_SINCE_STAGING", 4);
        lines[file.SourceId] = source.Lines;
        return source;
    }

    private EvidenceSpan Location(string sourceId, int start, int end, string tfm, string key)
    {
        var file = files[sourceId];
        if (!lines.TryGetValue(sourceId, out var map)) map = ReadSource(file).Lines;
        return new(snapshot.Graph.WorkspaceId, file.RelativePath, GraphProjection.Line(map, start),
            GraphProjection.Line(map, Math.Max(start, end - 1)), tfm, key);
    }
}
