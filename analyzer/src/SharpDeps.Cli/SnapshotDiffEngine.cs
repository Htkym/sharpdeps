namespace SharpDeps.Cli;

internal sealed record SnapshotChange(string Kind, string Change, string Symbol, string? Target, string? Before,
    string? After, ResolutionKind ResolutionKind, EvidenceSpan EvidenceSpan, string? SourceCompatibility = null,
    string? BinaryCompatibility = null, EvidenceSpan? PreviousSpan = null, int Count = 1,
    ModuleIdentity? CurrentResolved = null, ModuleIdentity? CandidateApi = null);
internal sealed record SnapshotReview(string Heading, string Symbol, string Change, ResolutionKind ResolutionKind,
    EvidenceSpan EvidenceSpan, string SnapshotId, string TargetKey);
internal sealed record SnapshotComparison(List<SnapshotChange> Changes, FrameworkStatus[] Frameworks, SnapshotReview[] Reviews);
internal sealed record FrameworkStatus(string Project, string State);

internal static class SnapshotDiffEngine
{
    internal static SnapshotComparison Compare(AnalysisSnapshot left, AnalysisSnapshot right,
        string? frameworks, string? project, CancellationToken token)
    {
        string? first = null, second = null;
        var statuses = new List<FrameworkStatus>();
        var selected = new HashSet<string>(StringComparer.Ordinal);
        if (frameworks != null)
        {
            if (frameworks.Split("..", StringSplitOptions.None) is not [var a, var b] ||
                string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(b) || a == b || !ReferenceEquals(left, right))
                throw new CliFailure("TFM_PAIR_REQUIRED", 2);
            (first, second) = (a, b);
            foreach (var group in left.Modules.Where(m => !m.External && m.Project.Length > 0 && (project == null || m.Project == project))
                .GroupBy(m => m.Project).OrderBy(g => g.Key, StringComparer.Ordinal))
            {
                var known = left.TargetFrameworks.Where(f => f.StartsWith(group.Key + "|", StringComparison.Ordinal)).ToArray();
                var state = group.Any(m => m.Tfm == a) && group.Any(m => m.Tfm == b) ? "compared"
                    : known.Length == 1 ? "notApplicable" : "notAnalyzed";
                statuses.Add(new(group.Key, state));
                if (state == "compared") selected.Add(group.Key);
            }
            if (statuses.Count == 0) statuses.Add(new(project ?? "*", "notAnalyzed"));
        }

        if (project != null && frameworks == null && !left.Modules.Concat(right.Modules).Any(m => !m.External && m.Project == project))
            throw new CliFailure("PROJECT_NOT_FOUND", 2);
        var before = Facts(left, first);
        var after = Facts(right, second);
        var changes = new List<SnapshotChange>();
        foreach (var (key, previous) in before)
        {
            token.ThrowIfCancellationRequested();
            if (!after.Remove(key, out var current))
            {
                changes.Add(Change(previous, "removed", previous.Value, null, previous.Count));
                continue;
            }
            if (previous.Value != current.Value || previous.Defaults != current.Defaults)
            {
                var reason = current.Kind == "package" ? "versionChanged" :
                    previous.Value == current.Value ? "defaultChanged" : "signatureChanged";
                var change = Change(current, reason, previous.Defaults ?? previous.Value, current.Defaults ?? current.Value, 1);
                changes.Add(change with { PreviousSpan = previous.Span });
            }
            else if (current.Count != previous.Count)
                changes.Add(current.Count > previous.Count
                    ? Change(current, "added", null, current.Value, current.Count - previous.Count)
                    : Change(previous, "removed", previous.Value, null, previous.Count - current.Count));
        }
        changes.AddRange(after.Values.Select(f => Change(f, "added", null, f.Defaults ?? f.Value, f.Count)));
        var reviews = Reviews(right, changes.Where(c => c.Change != "removed"))
            .Concat(Reviews(left, changes.Where(c => c.Change == "removed"))).Distinct()
            .OrderBy(r => r.EvidenceSpan.FilePath, StringComparer.Ordinal).ThenBy(r => r.EvidenceSpan.StartLine)
            .ThenBy(r => r.TargetKey, StringComparer.Ordinal).ToArray();
        return new(changes.OrderBy(c => c.Kind, StringComparer.Ordinal).ThenBy(c => c.Symbol, StringComparer.Ordinal)
            .ThenBy(c => c.Target, StringComparer.Ordinal).ThenBy(c => c.EvidenceSpan.CanonicalKey, StringComparer.Ordinal)
            .ThenBy(c => c.Change, StringComparer.Ordinal).ToList(), [.. statuses], reviews);

        IEnumerable<SnapshotReview> Reviews(AnalysisSnapshot snapshot, IEnumerable<SnapshotChange> delta)
        {
            var changed = delta.ToLookup(c => c.EvidenceSpan.CanonicalKey);
            if (changed.Count == 0) yield break;
            foreach (var link in snapshot.Links)
            {
                if (link.Kind is not ("mentions_symbol" or "documents_symbol")) continue;
                var target = snapshot.Symbols[link.To];
                var heading = snapshot.Symbols[link.From];
                foreach (var change in changed[target.Key])
                    yield return new(heading.Name, target.Name, change.Change, ResolutionKind.HeuristicCandidate,
                        link.Site.Evidence("local", snapshot.Module(target).Tfm, heading.Key), snapshot.SnapshotId, target.Key);
            }
        }

        Dictionary<string, Fact> Facts(AnalysisSnapshot snapshot, string? tfm)
        {
            bool Include(string path, string target) => tfm == null ? project == null || project == path
                : target == tfm && selected.Contains(path);
            var facts = new Dictionary<string, Fact>(StringComparer.Ordinal);
            var ids = new string[snapshot.Symbols.Length];
            for (var i = 0; i < ids.Length; i++)
            {
                var symbol = snapshot.Symbols[i];
                var module = snapshot.Module(symbol);
                var scope = symbol.Scope != null && symbol.Sites.FirstOrDefault() is { GeneratorType: { } generator } origin
                    ? generator + "/" + origin.HintName : symbol.Scope;
                ids[i] = string.Join('\0', module.Project, module.Name, module.PackageId, tfm == null ? module.Tfm : null, scope, symbol.DocId);
                if (module.External || !Include(module.Project, module.Tfm) || symbol.Sites.Length == 0) continue;
                var site = symbol.Sites[0];
                var span = site.Evidence("local", module.Tfm, symbol.Key);
                if (symbol.Contract != null)
                    Add("api", ids[i], symbol.Name, null, symbol.Contract, symbol.Defaults, span, site.Resolution);
                if (symbol.Test && symbol.Kind is "method" or "test_method")
                    Add("test", ids[i], symbol.Name, null, symbol.Signature, null, span, site.Resolution);
                foreach (var generated in symbol.Sites.Where(s => s.GeneratorType != null))
                    if (symbol.Contract != null)
                        Add("generatedApi", ids[i] + "\0" + generated.GeneratorType + "\0" + generated.HintName, symbol.Name,
                            generated.GeneratorType, symbol.Contract, symbol.Defaults, generated.Evidence("local", module.Tfm, symbol.Key),
                            ResolutionKind.GeneratedMapped);
            }
            foreach (var link in snapshot.Links)
            {
                token.ThrowIfCancellationRequested();
                if (link.Kind is not ("calls" or "constructs" or "maps_route" or "calls_endpoint" or "intercepted_by") &&
                    !link.Kind.StartsWith("registers_", StringComparison.Ordinal)) continue;
                var source = snapshot.Symbols[link.From];
                var target = snapshot.Symbols[link.To];
                var module = snapshot.Module(source);
                if (module.Project.Length == 0) module = snapshot.Module(target);
                if (!Include(module.Project, module.Tfm)) continue;
                Add(link.Kind, ids[link.From] + "\0" + ids[link.To], source.Name, target.Name, null, null,
                    link.Site.Evidence("local", module.Tfm, source.Key), link.Resolution);
            }
            foreach (var package in snapshot.Packages)
            {
                if (!Include(package.Project, package.Tfm)) continue;
                var key = string.Join('\0', package.Project, tfm == null ? package.Tfm : null, package.Id);
                Add("package", key, package.Id, null, package.Version, null,
                    new("local", package.Project, 1, 1, package.Tfm, SnapshotSymbol.Hash(key, package.Version)), ResolutionKind.VerifiedStatic);
            }
            if (project == null)
                foreach (var cycle in snapshot.Cycles)
                {
                    if (tfm != null && (tfm != cycle.Tfm || selected.Count != statuses.Count)) continue;
                    var key = (tfm == null ? cycle.Tfm : "") + '\0' + string.Join('\0', cycle.Members);
                    Add(cycle.Kind, key, string.Join(", ", cycle.Members), null, null, null,
                        cycle.Site.Evidence("local", cycle.Tfm, SnapshotSymbol.Hash(cycle.Kind, key)), ResolutionKind.VerifiedStatic);
                }
            return facts;

            void Add(string kind, string identity, string name, string? target, string? value, string? defaults,
                EvidenceSpan span, ResolutionKind resolution)
            {
                var key = kind + '\0' + identity;
                if (facts.TryGetValue(key, out var prior)) facts[key] = prior with { Count = prior.Count + 1 };
                else facts.Add(key, new(kind, name, target, value, defaults, span, resolution, 1));
            }
        }
    }

    private sealed record Fact(string Kind, string Name, string? Target, string? Value, string? Defaults,
        EvidenceSpan Span, ResolutionKind Resolution, int Count);

    private static SnapshotChange Change(Fact fact, string reason, string? before, string? after, int count)
    {
        var (source, binary) = fact.Kind is "api" or "generatedApi" ? Compatibility(reason) : (null, null);
        return new(fact.Kind, reason, fact.Name, fact.Target, before, after, fact.Resolution, fact.Span, source, binary, Count: count);
    }

    internal static (string Source, string Binary) Compatibility(string change) => change switch
    {
        "removed" => ("breaking", "breaking"),
        "defaultChanged" => ("review", "compatible"),
        "added" => ("review", "review"),
        _ => ("review", "review")
    };
}
