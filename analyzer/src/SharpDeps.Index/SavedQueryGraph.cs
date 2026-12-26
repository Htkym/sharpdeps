namespace SharpDeps.Index;

using System.Globalization;
using static SharpDeps.Analysis.Contracts.Harness.HarnessNodeKind;
using static SharpDeps.Analysis.Contracts.Harness.HarnessCertainty;

internal sealed class SavedQueryGraph
{
    private readonly Dictionary<string, HarnessNode> nodes;
    private readonly Dictionary<string, IndexFile> files;
    private readonly Dictionary<string, HarnessVariant> variants;
    private readonly ILookup<string, HarnessSymbolOccurrence> declarations;
    private readonly ILookup<string, HarnessNode> members;
    private readonly IReadOnlyList<HarnessEdge> edges;
    private readonly ArchitectureCycle[] cycles;
    private readonly Dictionary<(HarnessNodeKind Kind, string Name), int> membership = [];
    private ILookup<string, HarnessEdge>? incoming, outgoing;

    internal SavedQueryGraph(IndexReader reader, string? overlay, CancellationToken token)
    {
        var saved = reader.MapSnapshot(overlay, token, queryOnly: true);
        var graph = saved.Graph;
        nodes = graph.Nodes.ToDictionary(n => n.Id);
        files = saved.Files.Where(f => !f.Deleted).ToDictionary(f => f.SourceId);
        variants = graph.Variants.ToDictionary(v => v.Id);
        declarations = graph.SymbolOccurrences.ToLookup(o => o.LogicalSymbolId);
        members = graph.Nodes.Where(n => n.Kind == Member && n.ParentId != null).ToLookup(n => n.ParentId!);
        edges = graph.Edges;
        cycles = reader.ReadCycles(token);
        foreach (var (index, cycle) in cycles.Index())
            foreach (var name in cycle.Members)
                membership[(cycle.Project ? Project : Namespace, name)] = index;
    }

    private int Group(HarnessNode node) => membership.GetValueOrDefault((node.Kind, node.Name), -1);
    private static string CycleId(int index) => $"cyc_{index:x16}";

    private string? Ancestor(HarnessNode node, HarnessNodeKind kind)
    {
        for (var level = 0; level < 128; level++)
        {
            if (node.Kind == kind) return node.Id;
            if (node.ParentId == null || !nodes.TryGetValue(node.ParentId, out var parent)) return null;
            node = parent;
        }
        throw InvalidSnapshot("Invalid parent chain.");
    }

    private IndexFile? File(HarnessLocation? location) =>
        location is { RawSpan: not null } && files.TryGetValue(location.SourceId, out var file) &&
        file.ContentHash == location.ContentHash && !file.IsStored ? file : null;

    private static string Result(HarnessNode n) => n.Kind switch
    {
        Document or Section or FrontMatter or CodeFence or LinkTarget or SymbolMention => "Docs",
        Workspace or HarnessNodeKind.SourceFile => "Other",
        _ => "Code"
    };

    private static IEnumerable<HarnessLocation> Locations(HarnessSymbolOccurrence occurrence)
        => occurrence.Declarations ?? (occurrence.Location is { } location ? [location] : []);

    internal void Select(QuerySelection request, QueryWireReply reply, IndexReader reader,
        GraphQuery.Cache cache, int[]? seeds, CancellationToken token)
    {
        var scope = request.Scope;
        var selected = scope.VariantIds.ToHashSet();
        var combined = selected.Count == variants.Count;
        var projects = selected.Select(v => variants[v].ProjectId).ToHashSet();
        var budget = request.Budget;
        var visible = new Dictionary<string, HarnessNode>();
        var shown = new HashSet<string>();
        var relations = new List<(string Id, string Source, string Target)>();
        var grouping = scope.Kind != null && Enum.TryParse<HarnessNodeKind>(scope.Kind, out var kind) ? kind : (HarnessNodeKind?)null;
        var hasLens = request.Lens != null;
        var adjacency = hasLens ? cache.Adjacency(reader, token) : null;

        bool Allowed(HarnessEdge e) => combined || e.VariantId == null || selected.Contains(e.VariantId);

        bool Matches(HarnessNode node)
        {
            if (node.Kind is Workspace or HarnessNodeKind.SourceFile || scope.Kind != null && node.Kind != grouping ||
                scope.ParentId != null && node.ParentId != scope.ParentId || !scope.IncludeExternal && node.Kind == ExternalSymbol ||
                scope.ProjectId != null && Ancestor(node, Project) != scope.ProjectId ||
                scope.ResultKinds != null && !scope.ResultKinds.Contains(Result(node)) ||
                scope.CycleId != null && (Group(node) < 0 || CycleId(Group(node)) != scope.CycleId)) return false;
            if (combined) return true;
            if (declarations.Contains(node.Id) && !declarations[node.Id].Any(o => selected.Contains(o.VariantId))) return false;
            return Ancestor(node, Project) is not { } owner || projects.Contains(owner);
        }

        HarnessLocation? Location(HarnessNode node)
            => declarations[node.Id].FirstOrDefault(o => selected.Contains(o.VariantId))?.Location ?? node.Location;

        void Add(HarnessNode node, HarnessCertainty certainty = Resolved, HarnessLocation? declaration = null,
            int? hops = null, bool isTest = false)
        {
            if (visible.ContainsKey(node.Id)) return;
            if (visible.Count >= budget.MaxNodes) { reply.TruncationReasons.Add("NODE_LIMIT"); return; }
            visible.Add(node.Id, node);
            var location = declaration ?? Location(node);
            var file = File(location);
            var category = hops == null ? null : node.Kind == Route ? "route" : Result(node) == "Docs" ? "doc"
                : isTest || node.SymbolKind == "test_method" ? "test" : "code";
            reply.Add(new
            {
                node.Id, node.Kind, label = node.Name, certainty, resultKind = Result(node), path = file?.RelativePath,
                node = new { node.Id, node.Kind, node.Name, node.ParentId, node.Signature, location = file != null ? location : null },
                inCycle = Group(node) >= 0, hops, category
            }, certainty);
        }

        void Edge(HarnessEdge edge, string from, string to)
        {
            if (shown.Contains(edge.Id) || !visible.ContainsKey(from) || !visible.ContainsKey(to)) return;
            if (shown.Count >= budget.MaxEdges) { reply.TruncationReasons.Add("EDGE_LIMIT"); return; }
            shown.Add(edge.Id);
            var file = File(edge.Evidence);
            var group = Group(visible[from]);
            var inCycle = group >= 0 && group == Group(visible[to]) && edge.Kind is not ("contains" or "documents_symbol" or "mentions_symbol");
            if (inCycle) relations.Add((edge.Id, from, to));
            reply.Add(new
            {
                edge.Id, edge.Kind, label = edge.Kind, edge.Certainty, path = file?.RelativePath, inCycle,
                displaySource = from, displayTarget = to,
                edge = new
                {
                    edge.Id, edge.SourceNodeId, edge.TargetNodeId, edge.SourceOccurrenceId, edge.TargetOccurrenceId,
                    edge.VariantId, edge.Kind, edge.Certainty, edge.Producer, evidence = file != null ? edge.Evidence : null
                }
            }, edge.Certainty);
        }

        string? Resolve(string value)
        {
            if (!value.StartsWith('#')) return value;
            if (!int.TryParse(value.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out var sid) ||
                sid is < 1 or > CsrGraphCache.MaximumSid) throw new JsonException();
            using var command = reader.Command("SELECT node_id FROM exact_catalog WHERE sid=$sid", ("$sid",sid));
            return command.ExecuteScalar() as string;
        }

        switch (request.Kind)
        {
            case "TypeAt":
                var source = request.Text != null ? new SourceFile(request.Text, true) : null;
                var offset = request.Offset!.Value;
                HarnessNode? found = null;
                HarnessLocation? shortest = null;
                foreach (var node in nodes.Values)
                {
                    if (node.Kind != Type || !Matches(node)) continue;
                    token.ThrowIfCancellationRequested();
                    foreach (var occurrence in declarations[node.Id])
                    {
                        if (!selected.Contains(occurrence.VariantId)) continue;
                        foreach (var location in Locations(occurrence))
                        {
                            if (location.RawSpan is not { } span || File(location)?.RelativePath != request.Path ||
                                shortest?.RawSpan?.Length <= span.Length) continue;
                            if (source != null)
                            {
                                var symbol = new GraphQuery.Symbol(0, node.Name[(node.Name.LastIndexOf('.') + 1)..], node.Name,
                                    "class", request.Path!, 0, 0, false, 0);
                                if (!source.Locate(request.Path!, symbol, offset, token)) continue;
                            }
                            else if (offset < span.Start || offset >= span.End) continue;
                            (found, shortest) = (node, location);
                        }
                    }
                }
                if (found != null) Add(found, declaration: shortest);
                return;

            case "Symbol":
                foreach (var value in request.Ids ?? (request.NodeId != null ? [request.NodeId] : []))
                {
                    if (Resolve(value) is not { } id || !nodes.TryGetValue(id, out var node) || !Matches(node)) continue;
                    Add(node);
                    if (!request.IncludeDeclarationRows) continue;
                    foreach (var occurrence in declarations[id])
                    {
                        if (!selected.Contains(occurrence.VariantId)) continue;
                        foreach (var (index, location) in Locations(occurrence).Index())
                        {
                            if (index >= (request.PageSize ?? 16) || reply.Items.Count >= budget.MaxNodes)
                            {
                                reply.TruncationReasons.Add("DECLARATION_LIMIT");
                                break;
                            }
                            if (File(location) is not { } file) continue;
                            reply.Add(new
                            {
                                id = occurrence.Id + "/" + index, kind = "declaration", label = node.Name, certainty = Resolved,
                                resultKind = Result(node), occurrence = occurrence with { Location = location, Declarations = [location] },
                                path = file.RelativePath, evidence = location
                            });
                        }
                    }
                }
                return;

            case "Impact" when hasLens:
                Lens();
                break;

            case "Impact":
                Walk();
                return;

            default:
                var term = request.Term?.Trim();
                var skip = int.Parse(request.Cursor ?? "0", CultureInfo.InvariantCulture);
                var count = 0;
                var limit = Math.Min(budget.MaxNodes, request.PageSize ?? budget.MaxNodes);
                foreach (var node in nodes.Values)
                {
                    token.ThrowIfCancellationRequested();
                    if (!Matches(node)) continue;
                    if (!string.IsNullOrEmpty(term) && !node.Name.Contains(term, StringComparison.OrdinalIgnoreCase) &&
                        node.Signature?.Contains(term, StringComparison.OrdinalIgnoreCase) != true &&
                        File(Location(node))?.RelativePath.Contains(term, StringComparison.OrdinalIgnoreCase) != true) continue;
                    if (count++ < skip) continue;
                    if (visible.Count >= limit)
                    {
                        reply.NextCursor = (skip + limit).ToString(CultureInfo.InvariantCulture);
                        reply.TruncationReasons.Add("NODE_LIMIT");
                        break;
                    }
                    Add(node);
                }
                if (request.PageSize != null) return;
                break;
        }

        var ancestors = new Dictionary<string, string?>();
        string? Display(string id)
        {
            if (visible.ContainsKey(id)) return id;
            if (grouping == null) return null;
            if (!ancestors.TryGetValue(id, out var parent))
                ancestors[id] = parent = Ancestor(nodes[id], grouping.Value);
            return parent != null && visible.ContainsKey(parent) ? parent : null;
        }
        foreach (var edge in edges)
        {
            token.ThrowIfCancellationRequested();
            if (!Allowed(edge) || !hasLens && edge.Kind == "contains" || Display(edge.SourceNodeId) is not { } a ||
                Display(edge.TargetNodeId) is not { } b || a == b) continue;
            Edge(edge, a, b);
            if (reply.TruncationReasons.Contains("EDGE_LIMIT")) break;
        }
        foreach (var group in visible.Values.GroupBy(Group).Where(g => g.Key >= 0))
        {
            var cycle = cycles[group.Key];
            var byName = group.ToLookup(n => n.Name);
            var interior = relations.Where(e => Group(visible[e.Source]) == group.Key).ToArray();
            var path = cycle.Witness.Select(name => byName[name].FirstOrDefault()?.Id).OfType<string>().ToArray();
            var links = path.Zip(path.Skip(1), (a, b) => interior.FirstOrDefault(e => e.Source == a && e.Target == b).Id)
                .OfType<string>().ToArray();
            var complete = path.Length == cycle.Witness.Length && links.Length == path.Length - 1;
            (reply.CycleGroups ??= []).Add(new
            {
                id = CycleId(group.Key), scope = cycle.Project ? "project" : "namespace", basis = "savedIndex",
                memberIds = group.Select(n => n.Id), internalRelationIds = interior.Select(e => e.Id),
                witness = complete ? new { memberIds = path, relationIds = links } : null,
                truncated = !complete || byName.Count != cycle.Members.Length
            });
        }

        void Walk()
        {
            if (Resolve(request.NodeId!) is not { } start || !nodes.TryGetValue(start, out var origin))
                throw new IndexStoreException("QUERY_ENTITY_UNKNOWN", "Unknown saved symbol.");
            if (!Matches(origin)) return;
            Add(origin);
            var reverse = request.Dependents;
            var adjacent = reverse ? incoming ??= edges.ToLookup(e => e.TargetNodeId) : outgoing ??= edges.ToLookup(e => e.SourceNodeId);
            var expanded = new HashSet<string>();
            var queue = new Queue<(HarnessNode Node, HarnessSymbolOccurrence? Occurrence, int Depth)>();
            queue.Enqueue((origin, null, 0));
            while (queue.TryDequeue(out var step))
            {
                token.ThrowIfCancellationRequested();
                if (step.Depth >= budget.MaxDepth || !expanded.Add(step.Occurrence?.Id ?? step.Node.Id)) continue;
                foreach (var source in members[step.Node.Id].Prepend(step.Node))
                foreach (var edge in adjacent[source.Id])
                {
                    if (!Allowed(edge) || shown.Contains(edge.Id)) continue;
                    if (step.Occurrence is { } occurrence)
                    {
                        var at = reverse ? edge.TargetOccurrenceId : edge.SourceOccurrenceId;
                        if (source == step.Node ? occurrence.Id != at :
                            !declarations[source.Id].Any(o => o.Id == at && o.VariantId == occurrence.VariantId)) continue;
                    }
                    var other = nodes[reverse ? edge.SourceNodeId : edge.TargetNodeId];
                    if (!Matches(other)) continue;
                    if (shown.Count >= budget.MaxEdges) { reply.TruncationReasons.Add("EDGE_LIMIT"); return; }
                    Add(other, edge.Certainty);
                    if (!visible.ContainsKey(other.Id)) continue;
                    if (edge.Certainty == Resolved)
                    {
                        var target = reverse ? edge.SourceOccurrenceId : edge.TargetOccurrenceId;
                        queue.Enqueue((other, declarations[other.Id].FirstOrDefault(o => o.Id == target), step.Depth + 1));
                    }
                    Edge(edge, reverse ? other.Id : step.Node.Id, reverse ? step.Node.Id : other.Id);
                }
            }
        }

        void Lens()
        {
            int Sid(string id)
            {
                using var command = reader.Command("SELECT sid FROM exact_catalog WHERE node_id=$id", ("$id", Resolve(id)));
                return command.ExecuteScalar() is long sid ? checked((int)sid)
                    : throw new IndexStoreException("QUERY_ENTITY_UNKNOWN", "Unknown saved symbol.");
            }
            var roots = seeds ?? [Sid(request.NodeId!)];
            var reached = new Dictionary<int, (int Hops, bool Resolved)>();
            if (request.TargetId != null)
            {
                var source = roots[0];
                var path = adjacency!.Shortest(source, Sid(request.TargetId), "both", e => e.Certainty == 1, token).FirstOrDefault();
                if (path == null || path.Length > budget.MaxDepth) return;
                reached[source] = (0, true);
                foreach (var (index, edge) in path.Index())
                {
                    source = edge.Other(source);
                    reached[source] = (index + 1, true);
                }
            }
            else
            {
                adjacency!.Impact(roots, (sid, depth, resolved) =>
                {
                    if (depth > budget.MaxDepth) return;
                    if (reached.Count < budget.MaxNodes) reached.TryAdd(sid, (depth, resolved));
                    else reply.TruncationReasons.Add("NODE_LIMIT");
                }, token);
            }
            using var command = reader.Command("SELECT sid,node_id FROM exact_catalog WHERE sid IN (SELECT value FROM json_each($sids))",
                ("$sids", IndexJson.Text(reached.Keys.ToList())));
            using var rows = command.ExecuteReader();
            var ids = new Dictionary<int, string>();
            while (rows.Read()) ids.Add(rows.GetInt32(0), rows.GetString(1));
            foreach (var (sid, (hops, resolved)) in reached)
            {
                if (!ids.TryGetValue(sid, out var id) || !nodes.TryGetValue(id, out var n) || !Matches(n)) continue;
                Add(n, resolved ? Resolved : Candidate, hops: hops, isTest: adjacency!.IsTest(sid));
            }
        }
    }
}
