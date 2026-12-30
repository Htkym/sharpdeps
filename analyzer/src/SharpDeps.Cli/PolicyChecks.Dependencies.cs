namespace SharpDeps.Cli;

using System.Xml;

internal sealed partial class PolicyChecks
{
    private sealed record Scope(string Name, string Project, string Tfm, string Variant);
    private sealed record Arc(Scope From, Scope To, string Symbol, string Target, HarnessLocation Site);

    private void CheckDependencies(Rule[] rules)
    {
        var baseline = (policy.Baseline ?? []).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var seen = new HashSet<string>();
        foreach (var group in rules.Distinct().GroupBy(r => r.Scope))
        {
            var project = group.Key == "project";
            var arcs = (project ? ProjectArcs() : NamespaceArcs())
                .OrderBy(arc => arc.From.Project, StringComparer.Ordinal)
                .ThenBy(arc => arc.From.Tfm, StringComparer.Ordinal)
                .ThenBy(arc => arc.From.Name, StringComparer.Ordinal)
                .ThenBy(arc => arc.To.Name, StringComparer.Ordinal)
                .ThenBy(arc => arc.Symbol, StringComparer.Ordinal)
                .ThenBy(arc => arc.Target, StringComparer.Ordinal)
                .ThenBy(arc => files[arc.Site.SourceId].RelativePath, StringComparer.Ordinal)
                .ThenBy(arc => arc.Site.RawSpan?.Start).ToArray();
            var incoming = arcs.ToLookup(arc => arc.To);
            foreach (var rule in group)
            {
                bool Matches(Scope node, string name) => node.Name == name ||
                    (project ? node.Project == name : node.Name.StartsWith(name + ".", StringComparison.Ordinal));
                if (project && new[] { rule.From, rule.To }.Any(name => snapshot.Projects.Count(p => p.Name == name || p.Path == name) != 1))
                {
                    Incomplete("unavailable-project");
                    continue;
                }
                var next = new Dictionary<Scope, Arc?>();
                var queue = new Queue<Scope>();
                foreach (var destination in incoming.Select(g => g.Key).Where(node => Matches(node, rule.To)))
                {
                    next[destination] = null;
                    queue.Enqueue(destination);
                }
                while (rule.Transitive && queue.TryDequeue(out var current))
                {
                    token.ThrowIfCancellationRequested();
                    foreach (var prior in incoming[current])
                        if (!Matches(prior.From, rule.From) && next.TryAdd(prior.From, prior))
                            queue.Enqueue(prior.From);
                }
                foreach (var start in arcs)
                {
                    token.ThrowIfCancellationRequested();
                    if (!Matches(start.From, rule.From) || !next.ContainsKey(start.To)) continue;
                    var path = new List<Arc> { start };
                    while (next[path[^1].To] is { } step) path.Add(step);
                    var key = Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
                    {
                        rule.Scope, rule.From, rule.To, start.Symbol, start.Target,
                        hops = path.Select(a => new { a.From.Project, a.From.Tfm, a.From.Name }),
                        to = new { path[^1].To.Project, path[^1].To.Tfm, path[^1].To.Name }
                    })));
                    if (!seen.Add(key)) continue;
                    var witness = path.Select(Evidence).ToArray();
                    findings.Add(new("forbidden-dependency", ResolutionKind.VerifiedStatic, witness[0], Symbol: start.Symbol, Target: start.Target,
                        Scope: group.Key, Dependency: path.Count == 1 ? "direct" : "transitive",
                        Path: [start.From.Name, .. path.Select(a => a.To.Name)], Via: witness[1..], Key: key,
                        Baseline: baseline.Contains(key)));
                }
            }
        }

        EvidenceSpan Evidence(Arc arc)
        {
            var key = $"{arc.From.Project}|{arc.From.Tfm}|{arc.Symbol}";
            if (arc.Site.RawSpan is { } site)
                return Location(arc.Site.SourceId, site.Start, site.End, arc.From.Tfm, key);
            return ProjectLocation(arc, key);
        }
    }

    private IEnumerable<Arc> ProjectArcs()
    {
        var recipes = CliProjectReuse.ReadHeaders(snapshot, workspace.Root, token, null)
            .ToDictionary(h => h.Recipe.Key, h => h.Recipe);
        var projects = files.Values.Where(f => f.Kind == "project").ToDictionary(f => f.RelativePath);
        Scope Project(ProjectBuildRecipe recipe)
        {
            var path = Relative(recipe.Variant.ProjectPath);
            return new(Path.GetFileNameWithoutExtension(path), path, recipe.Variant.TargetFramework!, recipe.Key);
        }
        foreach (var family in recipes.Values.GroupBy(r => Relative(r.Variant.ProjectPath)))
        {
            token.ThrowIfCancellationRequested();
            var file = projects[family.Key];
            var project = snapshot.Projects.Single(p => p.Path == family.Key);
            var references = RestoredReferences(project);
            foreach (var recipe in family)
            {
                var from = Project(recipe);
                if (references == null || !references.TryGetValue(from.Tfm, out var direct))
                {
                    Incomplete("unverified-project-assets");
                    continue;
                }
                var resolved = 0;
                foreach (var reference in recipe.ProjectReferences)
                {
                    if (!recipes.TryGetValue(reference.Path, out var target))
                    {
                        Incomplete("unresolved-project-reference");
                        continue;
                    }
                    if (!direct.Contains(target.Variant.ProjectPath)) continue;
                    resolved++;
                    yield return new(from, Project(target), from.Project, Relative(target.Variant.ProjectPath),
                        new(file.SourceId, null, file.ContentHash, null));
                }
                if (resolved != direct.Count) Incomplete("unresolved-project-reference");
            }
        }
    }

    private Dictionary<string, HashSet<string>>? RestoredReferences(IndexProject project)
    {
        var path = CliPaths.InRoot(workspace.Root, project.Path);
        var assets = CliPaths.InRoot(workspace.Root, Path.Combine(Path.GetDirectoryName(path)!, "obj", "project.assets.json"));
        if (project.AssetsHash.Length != 32) return null;
        if (!File.Exists(assets))
        {
            stale = true;
            return null;
        }
        using var stream = WorkspaceFile.OpenRead(assets);
        if (stream.Length > IndexSnapshotValidator.MaximumInputFileBytes) return null;
        var bytes = WorkspaceFile.Read(stream, stream.Length);
        if (!SHA256.HashData(bytes).AsSpan().SequenceEqual(project.AssetsHash))
        {
            stale = true;
            return null;
        }
        try
        {
            using var data = JsonDocument.Parse(bytes);
            var restore = data.RootElement.GetProperty("project").GetProperty("restore");
            if (!CliPaths.SamePath(restore.GetProperty("projectPath").GetString(), path)) return null;
            return restore.GetProperty("frameworks").EnumerateObject().ToDictionary(tfm => tfm.Name, tfm =>
                tfm.Value.GetProperty("projectReferences").EnumerateObject().Select(r => r.Name)
                    .ToHashSet(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal));
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException) { return null; }
    }

    private EvidenceSpan ProjectLocation(Arc arc, string key)
    {
        var project = files[arc.Site.SourceId];
        var text = ReadSource(project).Text;
        var directory = Path.GetDirectoryName(Path.Combine(workspace.Root, project.RelativePath))!;
        using var input = new StringReader(text.TrimStart('\uFEFF'));
        using var xml = XmlReader.Create(input, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
        int? match = null;
        while (xml.Read())
            if (xml.NodeType == XmlNodeType.Element && xml.LocalName == "ProjectReference"
                && xml.GetAttribute("Include") is { } path && !path.Contains('$')
                && Relative(Path.GetFullPath(path.Replace('\\', '/'), directory)) == arc.To.Project)
            {
                if (match != null) return Location(project.SourceId, 0, text.Length, arc.From.Tfm, key);
                match = ((IXmlLineInfo)xml).LineNumber;
            }
        if (match is { } line) return new(snapshot.Graph.WorkspaceId, project.RelativePath, line, line, arc.From.Tfm, key);
        return Location(project.SourceId, 0, text.Length, arc.From.Tfm, key);
    }

    private IEnumerable<Arc> NamespaceArcs()
    {
        var graph = snapshot.Graph;
        var scopes = graph.Variants.ToDictionary(v => v.Id);
        var local = graph.Nodes.Where(n => n.Signature?.Contains("|file:", StringComparison.Ordinal) == true)
            .Select(n => n.Id).ToHashSet();
        var symbols = snapshot.Catalog.Where(s => s.Namespace != null && s.VariantId != null)
            .DistinctBy(s => (s.NodeId, s.VariantId)).ToDictionary(s => (s.NodeId, s.VariantId));
        var occurrences = graph.SymbolOccurrences.ToDictionary(o => o.Id);
        string Name(IndexReuseSymbol symbol)
        {
            var label = symbol.DocumentationId ?? symbol.FullName;
            return symbol.SourceId != null && local.Contains(symbol.NodeId) ? label + "@" + files[symbol.SourceId].RelativePath : label;
        }
        Scope Namespace(IndexReuseSymbol symbol)
        {
            var variant = scopes[symbol.VariantId!];
            return new(symbol.Namespace!, files[variant.ProjectId].RelativePath, variant.TargetFramework, variant.Id);
        }
        foreach (var edge in graph.Edges)
        {
            token.ThrowIfCancellationRequested();
            if (edge is not { Certainty: HarnessCertainty.Resolved, SourceOccurrenceId: { } source,
                TargetOccurrenceId: { } target, Evidence.RawSpan: not null }
                || edge.Kind is "contains" or "mentions_symbol" or "documents_symbol" or "links_doc"
                || edge.Producer is "roslyn-di-registration" or "roslyn-di-summary"
                || !symbols.TryGetValue((edge.SourceNodeId, occurrences[source].VariantId), out var from)
                || !symbols.TryGetValue((edge.TargetNodeId, occurrences[target].VariantId), out var to)
                || from.Namespace == to.Namespace && from.VariantId == to.VariantId) continue;
            yield return new(Namespace(from), Namespace(to), Name(from), Name(to), edge.Evidence);
        }
    }
}
