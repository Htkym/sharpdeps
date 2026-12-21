namespace SharpDeps.Cli;

using SharpDeps.Analysis.Contracts.Harness;
using SharpDeps.Analysis.Roslyn;
using SharpDeps.Analysis.Roslyn.Evidence;
using SharpDeps.Analysis.Roslyn.Symbols;
using SharpDeps.Index;

public static partial class CliIndexer
{
    private static SourceDelta? ProjectSource(IndexSnapshot previous, InputText input, int offset,
        CliProjectReuse.Cached saved, CliProjectReuse.Cached build, List<CliProjectReuse.Cached> builds,
        List<HarnessProjectVariant> projects, SymbolIndex symbols, CancellationToken token)
    {
        var source = input.File.SourceId;
        var old = saved.Extraction;
        var next = build.Extraction;
        if (old.Operations == null || old.Operations.Declarations != next.Operations?.Declarations ||
            old.Stats != next.Stats || input.EncodingName != "utf8" || input.Text.AsSpan().ContainsAny('\u0085','\u2028','\u2029') ||
            builds.Count(b => b.Recipe.Sources.Contains(input.AbsolutePath, PathComparer)) != 1 ||
            !ProjectCache.Encode([Stable(saved)]).AsSpan().SequenceEqual(ProjectCache.Encode([Stable(build)]))) return null;

        var lines = GraphProjection.LineStarts(input.Text);
        if (!previous.SourceLayouts![source].StartsWith($"{lines.Length}/", StringComparison.Ordinal)) return null;
        var before = old.Evidence.Where(Here).ToArray();
        var after = next.Evidence.Where(Here).ToArray();
        var local = before.Concat(after).ToArray();
        if (local.Length > SourceDelta.MaxComparedEdges || local.Any(e => e.Route != null || e.Evidence.Kind == "maps_route" || e.Evidence.MappedLocation != null ||
            e.Evidence.PhysicalSpan == null || e.Producer == "roslyn-di-registration")) return null;
        var difference = before.Select(e => e.TargetSymbol).OfType<HarnessTargetSymbol>().ToHashSet();
        difference.SymmetricExceptWith(after.Select(e => e.TargetSymbol).OfType<HarnessTargetSymbol>().Distinct());
        if (difference.Count > 16 || difference.Any(t => t.LegacyMemberId == null)) return null;

        var context = new List<CollectedEvidence>();
        var routes = local.Any(e => e.Route != null);
        var single = builds.Count != previous.Graph.Variants.Count;
        if (single && (routes || local.Any(e => e.TargetVariantId is { } key && key != build.Recipe.Variant.VariantKey))) return null;
        if (difference.Count != 0 || routes)
        {
            var members = difference.Select(t => t.LegacyMemberId).ToHashSet();
            var types = difference.Select(t => t.LegacyTypeId).ToHashSet();
            foreach (var other in builds)
            {
                token.ThrowIfCancellationRequested();
                foreach (var row in other.Extraction.Evidence)
                {
                    if (Here(row)) continue;
                    if (routes && row.Evidence.Kind == "maps_route") context.Add(row);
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
        var first = Project(before);
        var last = Project(after);
        if (!(first.Diagnostics ?? []).SequenceEqual(last.Diagnostics ?? []) ||
            (first.Diagnostics ?? []).Any(d => d.Code is "roslyn.missingOwner" or "roslyn.missingTarget")) return null;
        var prior = first.Edges.Where(FromFile).ToArray();
        var edges = last.Edges.Where(FromFile).ToArray();
        if (edges.Any(e => e.ExtensionBinding?.OmissionReason == "metadata-budget" ||
                e.HttpGetDeclaration?.OmissionReason == "metadata-budget") ||
            edges.Sum(DisplaySize) > prior.Sum(DisplaySize) ||
            edges.Sum(e => e.HttpGetDeclaration?.Template?.Length ?? 0) > prior.Sum(e => e.HttpGetDeclaration?.Template?.Length ?? 0) ||
            !Indexed(first, prior, before).SequenceEqual(Indexed(last, edges, after))) return null;

        static long DisplaySize(HarnessEdge edge) => (long)(edge.ExtensionBinding?.ReceiverTypeDisplay?.Length ?? 0)
            + (edge.ExtensionBinding?.ConstructedMethodDisplay?.Length ?? 0);
        var declarations = last.SymbolOccurrences.Where(o => o.Declarations?.Any(d => d.SourceId == source) == true).ToArray();
        var paths = previous.Files.Where(f => f.Kind == "project").ToDictionary(f => f.SourceId, f => f.RelativePath);
        var added = Changes(last, first, after);
        var removed = Changes(first, last, before);
        if (added == null || removed == null) return null;
        var delta = new SourceDelta(source, input.Text.Length, prior.Length, edges, declarations, added, removed);
        var names = delta.ReferenceNames().ToHashSet();
        if (names.Count != 0 && previous.Documents.Any(d => d.BindingNames == null || d.BindingNames.Any(names.Contains))) return null;
        if (!delta.Fits) return null;
        if (prior.Length + edges.Length <= SourceDelta.MaxReplacedEdges) return delta;
        return previous.Files.Single(f => f.SourceId == source).Utf16Length is int length
            ? delta.Compact(prior, length) : null;

        bool InFile(SymbolDeclarationLocation d) => d.DocumentId == source;
        bool Here(CollectedEvidence e) => e.Evidence.DocumentId == source;
        bool FromFile(HarnessEdge e) => e.Evidence?.SourceId == source;

        CliProjectReuse.Cached Stable(CliProjectReuse.Cached item)
        {
            var part = item.Extraction;
            var table = part.Symbols;
            return item with
            {
                Recipe = item.Recipe with { BindingFilter = null },
                Extraction = part with
                {
                    Evidence = part.Evidence.Where(e => !Here(e)).ToArray(), Operations = null,
                    Symbols = table with
                    {
                        Types = table.Types.Select(t => t with { Declarations = Normalize(t.Declarations) }).ToArray(),
                        Members = table.Members.Select(m => m with
                        {
                            Declarations = Normalize(m.Declarations),
                            HarnessDeclarations = m.HarnessDeclarations == null ? null : Normalize(m.HarnessDeclarations)
                        }).ToArray()
                    }
                }
            };
        }

        SymbolDeclarationLocation[] Normalize(IReadOnlyList<SymbolDeclarationLocation> locations) =>
            locations.Select(d => InFile(d) ? d with { Start = 0, Length = 0, StartCharacter = 0, EndCharacter = 0 } : d).ToArray();

        HarnessGraphEnvelope Project(CollectedEvidence[] rows) =>
            HarnessGraphProjector.Project(workspace, graph.SnapshotId, graph.Generation, graph.Coverage,
                projects, selection, [..rows, ..context], next.Stats, token, offset == 0 ? null : new HashSet<string> { source });

        IEnumerable<(string, string, string, HarnessCertainty, int)> Indexed(HarnessGraphEnvelope view,
            HarnessEdge[] relations, CollectedEvidence[] rows)
        {
            var external = view.Nodes.Where(n => n.Kind == HarnessNodeKind.ExternalSymbol).Select(n => n.Id).ToHashSet();
            var lines = rows.Select(e => e.Evidence.PhysicalSpan!).GroupBy(p => p.Start).ToDictionary(g => g.Key, g => g.First().StartLine);
            return relations.Where(e => !external.Contains(e.TargetNodeId)).Select(e => (e.SourceNodeId, e.TargetNodeId,
                e.Kind, e.Certainty, lines[e.Evidence!.RawSpan!.Value.Start - offset])).Order();
        }

        ExternalReference[]? Changes(HarnessGraphEnvelope view, HarnessGraphEnvelope other, CollectedEvidence[] rows)
        {
            var changes = view.SymbolOccurrences.ExceptBy(other.SymbolOccurrences.Select(o => o.Id), o => o.Id).ToArray();
            var unique = view.Nodes.ExceptBy(other.Nodes.Select(n => n.Id), n => n.Id).Select(n => n.Id).ToHashSet();
            var result = new List<ExternalReference>();
            var catalog = MakeCatalog(view, selection with { Types = [], Members = [] }, rows, paths);
            foreach (var occurrence in changes)
            {
                var id = occurrence.LogicalSymbolId;
                var node = view.Nodes.Single(n => n.Id == id);
                if (node.Kind != HarnessNodeKind.ExternalSymbol || node.ParentId == graph.WorkspaceId ||
                    view.LegacyReferences.Where(l => l.OccurrenceId == occurrence.Id).ToArray() is not [var legacy] ||
                    catalog.Where(c => c.NodeId == id && c.VariantId == occurrence.VariantId).ToArray() is not [var item]) return null;
                var only = unique.Remove(id);
                if (single)
                {
                    var add = ReferenceEquals(view, last);
                    if (!only || previous.EditProofs?.Calls is not { } calls ||
                        !calls.References.TryGetValue(id, out var count) || count < (add ? 0 : 1)) return null;
                    only = count == (add ? 0 : 1);
                }
                result.Add(new(node, occurrence, legacy, new(id, item.FullName, item.ShortName, item.DocumentationId,
                    item.Project, item.Namespace, item.VariantId, item.SourceId), only));
            }
            return unique.Count == 0 ? result.ToArray() : null;
        }
    }
}
