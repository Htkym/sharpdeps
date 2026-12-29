namespace SharpDeps.Cli;

public static partial class CliIndexer
{
    private static SourcePartition? ProjectSource(IndexSnapshot previous, InputText input, int offset,
        CliProjectReuse.Cached saved, CliProjectReuse.Cached build, List<CliProjectReuse.Cached> builds,
        List<HarnessProjectVariant> projects, SymbolIndex symbols, CancellationToken token)
    {
        var source = input.File.SourceId;
        var old = saved.Extraction;
        var next = build.Extraction;
        if (old.Operations == null || old.Operations.Declarations != next.Operations?.Declarations ||
            old.Stats != next.Stats || input.EncodingName != "utf8" || input.Text.AsSpan().ContainsAny('\u0085','\u2028','\u2029') ||
            builds.Count(b => b.Recipe.Sources.Contains(input.AbsolutePath, PathComparer)) != 1 ||
            !ProjectCache.Same(saved,build,source)) return null;

        var lines = GraphProjection.LineStarts(input.Text);
        var moved = !previous.SourceLayouts![source].StartsWith($"{lines.Length}/", StringComparison.Ordinal);
        var before = old.Evidence.Where(Here).ToArray();
        var after = next.Evidence.Where(Here).ToArray();
        var local = before.Concat(after).ToArray();
        if (local.Length > SourcePartition.MaxComparedEdges || local.Any(e => e.Route != null || e.Evidence.Kind == "maps_route" || e.Evidence.MappedLocation != null ||
            e.Evidence.PhysicalSpan == null || e.Producer == "roslyn-di-registration")) return null;
        var difference = before.Select(e => e.TargetSymbol).OfType<HarnessTargetSymbol>().ToHashSet();
        difference.SymmetricExceptWith(after.Select(e => e.TargetSymbol).OfType<HarnessTargetSymbol>().Distinct());
        if (difference.Count != 0 && builds.Count != previous.Graph.Variants.Count) return null;
        if (difference.Count > 16 || difference.Any(t => t.LegacyMemberId == null)) return null;

        var context = new List<CollectedEvidence>();
        if (difference.Count != 0)
        {
            var members = difference.Select(t => t.LegacyMemberId).ToHashSet();
            var types = difference.Select(t => t.LegacyTypeId).ToHashSet();
            foreach (var other in builds)
            {
                token.ThrowIfCancellationRequested();
                foreach (var row in other.Extraction.Evidence)
                {
                    if (Here(row)) continue;
                    if (row is not { TargetIsExternal: true, TargetSymbol: { } target }) continue;
                    if (members.Contains(target.LegacyMemberId))
                    {
                        if (!difference.Contains(target)) return null;
                        context.Add(row);
                    }
                    else if (row.Producer != "roslyn-di-registration" && types.Remove(target.LegacyTypeId)) context.Add(row);
                }
            }
        }
        if (context.Count > 2048) return null;
        var ids = new HashSet<string?>();
        foreach (var row in local.Concat(context))
        {
            ids.Add(row.CanonicalSourceMemberId ?? row.Evidence.SourceMemberId ?? row.Evidence.SourceEntityId);
            ids.Add(row.CanonicalTargetMemberId ?? row.Evidence.TargetMemberId ?? row.Evidence.TargetEntityId);
            foreach (var owner in row.HarnessDeclarationOwners ?? []) ids.Add(owner.SourceMemberId ?? row.Evidence.SourceEntityId);
        }
        var membersInScope = symbols.Members.Where(m => ids.Contains(m.Id) || (m.HarnessDeclarations ?? m.Declarations).Any(InFile)).ToArray();
        ids.UnionWith(membersInScope.Select(m => m.TypeId));
        var selection = symbols with
        {
            Namespaces = [], Members = membersInScope,
            Types = symbols.Types.Where(t => ids.Contains(t.Id) || t.Declarations.Any(InFile)).ToArray()
        };
        var graph = previous.Graph;
        var workspace = Guid.ParseExact(graph.WorkspaceId[3..], "N");
        var beforeSites = new SymbolSites();
        var afterSites = new SymbolSites();
        var first = Project(before, beforeSites);
        var last = Project(after, afterSites);
        if (!(first.Diagnostics ?? []).SequenceEqual(last.Diagnostics ?? []) ||
            (first.Diagnostics ?? []).Any(d => d.Code is "roslyn.missingOwner" or "roslyn.missingTarget"
                or "roslyn.localFunctionTarget" or "roslyn.backingFieldTarget" or "roslyn.delegateInvokeTarget"
                or "roslyn.synthesizedMemberTarget" or "roslyn.unionImplementationOwner")) return null;
        var prior = first.Edges.Where(FromFile).ToArray();
        var edges = last.Edges.Where(FromFile).ToArray();
        if (edges.Any(e => e.ExtensionBinding?.OmissionReason == "metadata-budget" ||
                e.HttpGetDeclaration?.OmissionReason == "metadata-budget") ||
            edges.Sum(DisplaySize) > prior.Sum(DisplaySize) ||
            edges.Sum(e => e.HttpGetDeclaration?.Template?.Length ?? 0) > prior.Sum(e => e.HttpGetDeclaration?.Template?.Length ?? 0)) return null;

        static long DisplaySize(HarnessEdge edge) => (long)(edge.ExtensionBinding?.ReceiverTypeDisplay?.Length ?? 0)
            + (edge.ExtensionBinding?.ConstructedMethodDisplay?.Length ?? 0);
        var declarations = last.SymbolOccurrences.Where(o => o.Declarations?.Any(d => d.SourceId == source) == true).ToArray();
        var paths = previous.Files.Where(f => f.Kind == "project").ToDictionary(f => f.SourceId, f => f.RelativePath);
        var added = Changes(last, first, after, afterSites);
        var removed = Changes(first, last, before, beforeSites);
        if (added == null || removed == null) return null;
        var oldEdges = Indexed(first, prior, before).ToLookup(e => e.Item1);
        var newEdges = Indexed(last, edges, after).ToLookup(e => e.Item1);
        var rewritten = oldEdges.Concat(newEdges).Select(g => g.Key).Distinct()
            .Where(id => !oldEdges[id].SequenceEqual(newEdges[id])).ToHashSet();
        if (moved && declarations.Any(o => o.Declarations!.Count(d => d.SourceId == source) != 1)) return null;
        if (rewritten.Count > 0 && (local.Any(e => e.Producer is "roslyn-endpoint" || e.Evidence.Kind is "binds_options" or "calls_js")
            || rewritten.Except(declarations.Where(o => o.Declarations!.All(d => d.SourceId == source))
                .Select(o => o.LogicalSymbolId)).Any())) return null;
        var delta = new SourcePartition(source, input.Text.Length, prior.Length, edges, declarations)
        {
            References = new(added, removed), Rewritten = rewritten, MovedLines = moved,
            SameExternalEdges = SameExternalEdges()
        };
        var names = delta.References.ReferenceNames().ToHashSet();
        if (names.Count != 0 && previous.Documents.Any(d => d.BindingNames == null || d.BindingNames.Any(names.Contains))) return null;
        return delta.Fits ? delta : null;

        bool InFile(SymbolDeclarationLocation d) => d.DocumentId == source;
        bool Here(CollectedEvidence e) => e.Evidence.DocumentId == source;
        bool FromFile(HarnessEdge e) => e.Evidence?.SourceId == source;

        bool SameExternalEdges()
        {
            if (rewritten.Count == 0) return true;
            var types = last.Nodes.Where(n => n.Kind == HarnessNodeKind.Member && n.ParentId != null)
                .ToDictionary(n => n.Id, n => n.ParentId!);
            bool External((string Source, string Target, string Kind, HarnessCertainty Certainty, int Line) edge)
                => types.GetValueOrDefault(edge.Source, edge.Source) != types.GetValueOrDefault(edge.Target, edge.Target);
            return rewritten.All(id => oldEdges[id].Where(External).SequenceEqual(newEdges[id].Where(External)));
        }

        HarnessGraphEnvelope Project(CollectedEvidence[] rows, SymbolSites sites) =>
            HarnessGraphProjector.Project(workspace, graph.SnapshotId, graph.Generation, graph.Coverage,
                projects, selection, [..rows, ..context], next.Stats, token, offset == 0 ? null : new HashSet<string> { source }, symbolSites: sites);

        IEnumerable<(string, string, string, HarnessCertainty, int)> Indexed(HarnessGraphEnvelope view,
            HarnessEdge[] relations, CollectedEvidence[] rows)
        {
            var external = view.Nodes.Where(n => n.Kind == HarnessNodeKind.ExternalSymbol).Select(n => n.Id).ToHashSet();
            var lines = rows.Select(e => e.Evidence.PhysicalSpan!).GroupBy(p => p.Start).ToDictionary(g => g.Key, g => g.First().StartLine);
            return relations.Where(e => !external.Contains(e.TargetNodeId)).Select(e => (e.SourceNodeId, e.TargetNodeId,
                e.Kind, e.Certainty, lines[e.Evidence!.RawSpan!.Value.Start - offset])).Order();
        }

        ExternalReference[]? Changes(HarnessGraphEnvelope view, HarnessGraphEnvelope other, CollectedEvidence[] rows, SymbolSites sites)
        {
            var changes = view.SymbolOccurrences.ExceptBy(other.SymbolOccurrences.Select(o => o.Id), o => o.Id).ToArray();
            var unique = view.Nodes.ExceptBy(other.Nodes.Select(n => n.Id), n => n.Id).Select(n => n.Id).ToHashSet();
            if (changes.Length == 0) return unique.Count == 0 ? [] : null;
            var result = new List<ExternalReference>();
            var catalog = MakeCatalog(view, sites, selection with { Types = [], Members = [] }, rows, paths);
            foreach (var occurrence in changes)
            {
                var id = occurrence.LogicalSymbolId;
                var node = view.Nodes.Single(n => n.Id == id);
                if (node.Kind != HarnessNodeKind.ExternalSymbol || node.ParentId == graph.WorkspaceId ||
                    sites.Count(s => s.Site.Id == occurrence.Id) != 1 ||
                    catalog.Where(c => c.NodeId == id && c.VariantId == occurrence.VariantId).ToArray() is not [var item]) return null;
                var only = unique.Remove(id);
                result.Add(new(node, occurrence, new(id, item.FullName, item.ShortName, item.DocumentationId,
                    item.Project, item.Namespace, item.VariantId, item.SourceId), only));
            }
            return unique.Count == 0 ? result.ToArray() : null;
        }
    }
}
