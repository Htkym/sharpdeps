namespace SharpDeps.Cli;

internal sealed partial class SnapshotCapture(string root, IndexSnapshot input, CancellationToken token, string? selectedPackage = null)
{
    private readonly Guid workspace = Guid.ParseExact(input.Graph.WorkspaceId[3..], "N");
    private readonly Dictionary<string, IndexFile> files = input.Files.Where(f => !f.Deleted).ToDictionary(f => f.SourceId);
    private readonly Dictionary<string, GeneratedSourceDocumentInfo> generators = [];
    private readonly Dictionary<string, int[]> lines = [];
    private readonly Dictionary<(string Node, string Variant), int> indices = [];
    private readonly List<ModuleIdentity> modules = [];
    private readonly List<SnapshotSymbol> symbols = [];
    private readonly List<SnapshotLink> links = [];
    private readonly List<SnapshotCandidate> candidates = [];
    private readonly List<SnapshotPackage> packages = [];
    private readonly HashSet<string> frameworks = [];
    private readonly HashSet<string> reasons = [];
    private readonly Dictionary<string, string> contents = [];
    private readonly Dictionary<string, string> fileByPath = input.Files.Where(f => !f.Deleted).ToDictionary(f => f.RelativePath, f => f.SourceId);

    internal void RecordLines(string source, string text)
    {
        var offsets = GraphProjection.LineStarts(text);
        lock (lines) lines[source] = offsets;
    }

    internal AnalysisSnapshot Capture(bool fresh, bool contracts)
    {
        var graph = input.Graph;
        var parts = CliProjectReuse.Read(input, token);
        var documents = new SourceDocumentRegistry(Identity.WorkspaceRootId(root), root, graph.WorkspaceId);
        foreach (var body in input.StoredGeneratedBodies) contents.Add(body.SourceId, body.Body);
        foreach (var body in input.StoredPackageBodies) contents.Add(body.SourceId, body.Body);
        foreach (var doc in parts.Values.SelectMany(p => p.Generated))
        {
            var source = documents.RegisterGenerated(doc.VariantKey, doc.ProjectName, doc.GeneratorIdentity, doc.HintName,
                doc.FilePath, doc.ContentHash, doc.ByteLength);
            generators.Add(source.Id, doc);
        }
        if (graph.Coverage != HarnessCoverage.CompleteWithinScope)
        {
            foreach (var diagnostic in graph.Diagnostics ?? [])
                if (diagnostic.Count > 0 && (!diagnostic.Code.StartsWith("cli.", StringComparison.Ordinal) ||
                    diagnostic.Code is "cli.compilerErrors" or "cli.generatorErrors" or "cli.loaderLimitations"))
                    reasons.Add($"{diagnostic.Code.Split(':')[0]}={diagnostic.Count}");
            if (reasons.Count == 0) reasons.Add(graph.Coverage.ToString());
        }
        if (!fresh) reasons.Add("stale");
        if (graph.Diagnostics?.Any(d => d.Code == "cli.explicitlySelectedProjects") == true) reasons.Add("selected-projects-only");
        if (parts.Count != graph.Variants.Count) reasons.Add("missing-project-recipes");

        var unmapped = new HashSet<int>();
        var nodes = graph.Nodes.ToDictionary(n => n.Id);
        var moduleByVariant = new Dictionary<string, int>();
        foreach (var item in parts.Values.OrderBy(p => p.Recipe.Key, StringComparer.Ordinal))
        {
            token.ThrowIfCancellationRequested();
            var recipe = item.Recipe;
            var info = recipe.Variant;
            var project = Relative(info.ProjectPath);
            var id = fileByPath[project];
            var tfm = info.TargetFramework!;
            var variant = graph.Variants.Single(v => v.ProjectId == id && v.TargetFramework == tfm).Id;
            var source = new ModuleIdentity(project, recipe.AssemblyName, tfm, AssemblyIdentity:
                item.Extraction.Symbols.Types.FirstOrDefault()?.AssemblyIdentity);
            var references = Assets(item, ref source);
            var module = modules.Count;
            modules.Add(source);
            moduleByVariant.Add(variant, module);
            var api = fresh && contracts ? item.Contracts?.ToDictionary(StringComparer.Ordinal) : null;
            if (fresh && contracts && api == null) reasons.Add("declaration-replay-unavailable");
            var types = item.Extraction.Symbols.Types.ToDictionary(t => t.Id);
            var start = symbols.Count;
            var benchmarks = new HashSet<string>();
            var interceptors = new HashSet<string>();
            foreach (var row in item.Extraction.Evidence)
            {
                if (row.Evidence.Kind != "attribute" || row.CanonicalSourceMemberId is not { } owner) continue;
                var attribute = row.TargetSymbol?.TypeName ?? types.GetValueOrDefault(row.Evidence.TargetEntityId)?.FullName;
                if (attribute is "BenchmarkDotNet.Attributes.BenchmarkAttribute" or "global::BenchmarkDotNet.Attributes.BenchmarkAttribute")
                    benchmarks.Add(owner);
                if (attribute is "System.Runtime.CompilerServices.InterceptsLocationAttribute" or
                    "global::System.Runtime.CompilerServices.InterceptsLocationAttribute") interceptors.Add(owner);
            }
            foreach (var type in types.Values)
                Add(type, null, type.Declarations);
            foreach (var group in item.Extraction.Symbols.Members.GroupBy(m => m.Id))
            {
                var member = group.First();
                Add(types[member.TypeId], member, group.SelectMany(m => m.HarnessDeclarations ?? m.Declarations).Distinct());
            }
            if (contracts && api != null)
            {
                var owners = symbols.Skip(start).Where(s => s.Scope == null && s.DocId.StartsWith("T:", StringComparison.Ordinal))
                    .ToLookup(s => s.DocId);
                foreach (var (doc, surface) in api)
                {
                    if (surface.Owner == null || owners[surface.Owner].ToArray() is not [var owner]) continue;
                    symbols.Add(SnapshotSymbol.Create(source, module, surface.Name, surface.Kind, doc, surface.Signature,
                        surface.Contract, surface.Defaults, null, owner.Sites));
                }
            }
            foreach (var call in item.Extraction.UnboundCalls)
                candidates.Add(new(call.Name, tfm, call.Dynamic ? "dynamic" : "unresolved", new(call.Path, call.Line, call.Line)));
            AddExternal(item, variant, module, references, fresh && contracts);

            void Add(IndexedType type, IndexedMember? member, IEnumerable<SymbolDeclarationLocation> declarations)
            {
                var kind = member?.Kind ?? "type";
                var key = member == null ? type.SymbolKey : HarnessGraphProjector.MemberSignature(type.SymbolKey, kind,
                    member.HarnessSignature ?? member.DocumentationId ?? member.Name, member.Arity, member.Signature);
                var node = HarnessIdentity.LogicalSymbolId(workspace, id, kind, key);
                if (!nodes.TryGetValue(node, out var declaration)) return;
                var name = member == null ? type.FullName : $"{type.FullName}.{member.Name}";
                var doc = member == null ? type.DocumentationId : member.DocumentationId;
                var sites = declarations.Select(d => Site(d.DocumentId, d.StartLine + 1, d.EndLine + 1))
                    .Distinct().OrderBy(s => s.GeneratorType != null).ThenBy(s => s.FilePath, StringComparer.Ordinal)
                    .ThenBy(s => s.StartLine).ToArray();
                var scope = type.SymbolKey.Contains("|file:", StringComparison.Ordinal) ? sites.FirstOrDefault()?.FilePath : null;
                var signature = member?.HarnessSignature ?? member?.Signature ?? type.SymbolKey.Split("|file:", 2)[0];
                if (scope != null && signature.StartsWith("local:", StringComparison.Ordinal))
                    signature = signature.Replace(type.SymbolKey, type.SymbolKey.Split("|file:", 2)[0], StringComparison.Ordinal);
                ApiSurface? surface = null;
                if (doc != null && scope == null) api?.Remove(doc, out surface);
                var category = member != null && benchmarks.Contains(member.Id) ? "benchmark" : member?.Kind ?? type.Kind;
                var symbol = SnapshotSymbol.Create(source, module, name, category, doc ?? signature,
                    signature, surface?.Contract, surface?.Defaults, scope, sites,
                    declaration.SymbolKind == "test_method", member != null && declaration.ParentId != null &&
                        indices.TryGetValue((declaration.ParentId, variant), out var parent) ? parent : null, node);
                if (member != null && interceptors.Contains(member.Id)) unmapped.Add(symbols.Count);
                indices.Add((node, variant), symbols.Count);
                symbols.Add(symbol);
            }
        }
        var supplemental = modules.Count;
        modules.Add(new("", "", ""));
        foreach (var occurrence in graph.SymbolOccurrences)
        {
            var route = nodes[occurrence.LogicalSymbolId];
            if (route.Kind != HarnessNodeKind.Route || !moduleByVariant.TryGetValue(occurrence.VariantId, out var module) ||
                Position(occurrence.Location ?? route.Location) is not { } site) continue;
            indices.Add((route.Id, occurrence.VariantId), symbols.Count);
            symbols.Add(SnapshotSymbol.Create(modules[module], module, route.Name, "route", route.Name, route.Name, null, null, null, [site], localNode: route.Id));
        }
        foreach (var node in graph.Nodes.Where(n => n.Kind is HarnessNodeKind.Section or HarnessNodeKind.Document or HarnessNodeKind.CodeFence))
        {
            var site = Position(node.Location);
            if (site == null) continue;
            var kind = node.Kind == HarnessNodeKind.CodeFence ? "example" : "document";
            var id = site.FilePath + "#" + (node.Anchor ?? node.Name);
            indices.Add((node.Id, ""), symbols.Count);
            symbols.Add(SnapshotSymbol.Create(modules[supplemental], supplemental, node.Name, kind, id, id, null, null, null, [site], localNode: node.Id));
        }
        var occurrences = graph.SymbolOccurrences.ToDictionary(o => o.Id);
        var byNode = indices.ToLookup(k => k.Key.Node, k => k.Value);
        var handlers = new List<(int Route, int Owner, HarnessLocation Site)>();
        var hubs = new List<(int Index, HarnessLocation Site)>();
        foreach (var edge in graph.Edges)
        {
            token.ThrowIfCancellationRequested();
            if (edge.Kind is "contains" or "links_doc") continue;
            var document = edge.Kind is "documents_symbol" or "mentions_symbol";
            var owner = edge.SourceNodeId;
            if (document)
                while (nodes[owner] is { Kind: not (HarnessNodeKind.Document or HarnessNodeKind.Section or HarnessNodeKind.CodeFence), ParentId: { } parent })
                    owner = parent;
            var from = Resolve(owner, edge.SourceOccurrenceId, edge.VariantId);
            var to = Resolve(edge.TargetNodeId, edge.TargetOccurrenceId, edge.VariantId);
            if (from == null || to == null && !document) continue;
            var site = Position(edge.Evidence) ?? symbols[from.Value].Sites.FirstOrDefault();
            if (site == null) continue;
            var resolution = edge.Certainty switch
            {
                HarnessCertainty.Resolved when edge.Kind != "mentions_symbol" => site.Resolution,
                HarnessCertainty.Unresolved => ResolutionKind.Unresolved,
                _ => ResolutionKind.HeuristicCandidate
            };
            if (to != null)
            {
                if (edge.Certainty == HarnessCertainty.Resolved && edge.Evidence?.RawSpan != null)
                {
                    if (edge.Kind == "maps_route")
                        handlers.Add((to.Value, symbols[from.Value].Owner ?? from.Value, edge.Evidence));
                    if (edge.Kind == "uses_hub_context") hubs.Add((links.Count, edge.Evidence));
                }
                if (edge.Kind == "intercepted_by" && edge.Certainty == HarnessCertainty.Resolved)
                {
                    unmapped.Remove(to.Value);
                    if (symbols[to.Value].Sites.Any(s => s.GeneratorType != null))
                        resolution = ResolutionKind.GeneratedMapped;
                }
                links.Add(new(from.Value, to.Value, edge.Kind, site, resolution));
            }
            else if (edge.TargetOccurrenceId == null && edge.VariantId == null)
                foreach (var variant in byNode[edge.TargetNodeId])
                    links.Add(new(from.Value, variant, edge.Kind, site, ResolutionKind.HeuristicCandidate));
        }

        foreach (var index in unmapped)
        {
            var interceptor = symbols[index];
            foreach (var generatedSite in interceptor.Sites.Where(s => s.GeneratorType != null))
                candidates.Add(new(interceptor.Name, modules[interceptor.Module].Tfm, "interceptor-site-not-proven", generatedSite));
        }

        if (hubs.Count != 0)
        {
            var registrations = handlers.ToLookup(h => (h.Owner, h.Site.SourceId));
            foreach (var (index, site) in hubs)
            {
                var link = links[index];
                var span = site.RawSpan!.Value;
                if (registrations[(link.From, site.SourceId)].Where(h => h.Site.RawSpan!.Value.Start <= span.Start &&
                    h.Site.RawSpan.Value.End >= span.End).Take(2).ToArray() is [var registration])
                    links[index] = link with { Route = registration.Route };
            }
        }

        int? Resolve(string node, string? site, string? variant)
        {
            if (site != null && occurrences.TryGetValue(site, out var at)) variant = at.VariantId;
            if (indices.TryGetValue((node, variant ?? ""), out var index) || indices.TryGetValue((node, ""), out index)) return index;
            if (variant == null && byNode[node].Take(2).ToArray() is [var single]) return single;
            return null;
        }

        var excluded = input.Files.Where(f => !f.Deleted && f.RelativePath.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase) &&
            !graph.Variants.Any(v => v.ProjectId == f.SourceId)).Select(f => f.RelativePath).Order(StringComparer.Ordinal).ToArray();
        return new(graph.WorkspaceId, graph.SnapshotId, graph.Generation, null, [.. modules], [.. symbols], [.. links],
            [.. candidates], contracts ? Cycles(nodes).ToArray() : [], packages.Distinct().ToArray(),
            frameworks.Order(StringComparer.Ordinal).ToArray(), reasons.Order(StringComparer.Ordinal).ToArray(), excluded);
    }

    private string Relative(string path) => Path.GetRelativePath(root, CliPaths.InRoot(root, path)).Replace('\\', '/');

    private SourceSite Site(string id, int start, int end)
    {
        generators.TryGetValue(id, out var generator);
        return new(files[id].RelativePath, start, end, generator?.GeneratorIdentity, generator?.HintName);
    }

    private SourceSite? Position(HarnessLocation? location)
    {
        if (location?.RawSpan is not { } span || !files.TryGetValue(location.SourceId, out var file)) return null;
        if (!lines.TryGetValue(file.SourceId, out var starts))
        {
            if (contents.TryGetValue(file.SourceId, out var saved)) starts = GraphProjection.LineStarts(saved);
            else
            {
                try
                {
                    var source = SourceFile.Open(root, file.RelativePath, Convert.FromHexString(file.ContentHash), file.ByteLength, null, token);
                    starts = source.Changed ? [] : source.Lines;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or IndexStoreException)
                { starts = []; }
                if (starts.Length == 0) reasons.Add("stale");
            }
            lines[file.SourceId] = starts;
        }
        if (starts.Length == 0) return null;
        return Site(file.SourceId, GraphProjection.Line(starts, span.Start), GraphProjection.Line(starts, Math.Max(span.Start, span.End - 1)));
    }

    private IEnumerable<SnapshotCycle> Cycles(Dictionary<string, HarnessNode> nodes)
    {
        var tests = input.Projects.Where(p => GraphProjection.IsTestProject(p.Name)).Select(p => p.Path).ToHashSet();
        var variants = new Dictionary<string, ArchitectureCycles>();
        foreach (var ((node, variant), index) in indices)
        {
            var symbol = symbols[index];
            var module = modules[symbol.Module];
            if (variant.Length == 0 || module.External || symbol.Test || tests.Contains(module.Project)) continue;
            if (!variants.TryGetValue(module.Tfm, out var graph)) variants.Add(module.Tfm, graph = new(token));
            graph.AddSymbol(index, node, nodes);
        }
        var files = fileByPath.Keys.Order(StringComparer.Ordinal).Index().ToDictionary(p => p.Item, p => p.Index);
        var paths = files.ToDictionary(p => p.Value, p => p.Key);
        foreach (var edge in links)
        {
            var framework = modules[symbols[edge.From].Module].Tfm;
            if (framework != modules[symbols[edge.To].Module].Tfm || !variants.TryGetValue(framework, out var graph) ||
                edge.Resolution is ResolutionKind.Unresolved or ResolutionKind.HeuristicCandidate) continue;
            graph.AddEdge(edge.From, edge.To, GraphProjection.EdgeKind(edge.Kind), files[edge.Site.FilePath], edge.Site.StartLine, 1);
        }
        foreach (var (framework, graph) in variants)
            foreach (var cycle in graph.Summary(paths))
                yield return new(cycle.Project ? "projectCycle" : "namespaceCycle", cycle.Members,
                    new(cycle.File!, cycle.Line, cycle.Line), framework);
    }
}
