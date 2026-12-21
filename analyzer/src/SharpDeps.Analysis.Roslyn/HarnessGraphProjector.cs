namespace SharpDeps.Analysis.Roslyn;

using SharpDeps.Analysis.Contracts;
using SharpDeps.Analysis.Contracts.Harness;
using SharpDeps.Analysis.Core.Identity;
using SharpDeps.Analysis.Roslyn.Evidence;
using SharpDeps.Analysis.Roslyn.Symbols;
using System.Text;

/// <summary>Persisted project scope comes from the trusted owner; Key is the loader's variant key.</summary>
public sealed record HarnessProjectVariant(string Key, string ProjectId, string Name,
    string TargetFramework, string Configuration, string? Platform = null,
    string? RuntimeIdentifier = null, string? AnalysisFingerprint = null)
{
    internal string Id(Guid workspaceUuid) => HarnessIdentity.VariantId(workspaceUuid, ProjectId, TargetFramework,
        Configuration, Platform, RuntimeIdentifier);
}

/// <summary>Pure projection of the existing Roslyn collection; no file reads, UUID allocation or host activation.</summary>
public static class HarnessGraphProjector
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    public static HarnessGraphEnvelope Project(Guid workspaceUuid, string snapshotId, long generation,
        HarnessCoverage coverage, IReadOnlyList<HarnessProjectVariant> projects,
        SymbolIndex index, IReadOnlyList<CollectedEvidence> evidence, OperationCollectionStats stats,
        CancellationToken cancellationToken = default, IReadOnlySet<string>? utf8BomSources = null,
        IEnumerable<JavaScriptSource>? javaScript = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (generation < 0 || string.IsNullOrWhiteSpace(snapshotId) || !Enum.IsDefined(coverage))
            throw new ArgumentException("A valid snapshot, generation and loader coverage are required.");
        if (new[] { stats.BodiesScanned, stats.UnresolvedOperations, stats.DynamicReferences, stats.CandidateOnlySymbols }.Any(n => n < 0))
            throw new ArgumentException("Collection counts cannot be negative.", nameof(stats));

        var workspaceId = HarnessIdentity.WorkspaceId(workspaceUuid);
        var nodes = new Dictionary<string, HarnessNode>(StringComparer.Ordinal)
        {
            [workspaceId] = new(workspaceId, HarnessNodeKind.Workspace, "workspace", null, null)
        };
        var occurrences = new Dictionary<string, HarnessSymbolOccurrence>(StringComparer.Ordinal);
        var variants = new Dictionary<string, HarnessVariant>(StringComparer.Ordinal);
        var projectByKey = projects.ToDictionary(p => p.Key, StringComparer.Ordinal);
        var documents = index.Documents.ToDictionary(d => d.Id, StringComparer.Ordinal);
        var typesById = index.Types.ToDictionary(t => t.Id, StringComparer.Ordinal);
        var symbols = new Dictionary<string, HarnessSymbolOccurrence>(StringComparer.Ordinal);
        var methodSymbols = new HashSet<string>(StringComparer.Ordinal);
        var legacy = new HashSet<HarnessLegacyReference>();
        var projection = new Projection(evidence.Count);
        var edges = projection.Edges;
        var diagnostics = new Dictionary<string, int>(StringComparer.Ordinal);
        Count("roslyn.unresolvedReferences", stats.UnresolvedOperations);
        Count("roslyn.dynamicReferences", stats.DynamicReferences);
        Count("roslyn.candidateSymbols", stats.CandidateOnlySymbols);

        foreach (var project in projects)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(project.Key) || string.IsNullOrWhiteSpace(project.Name))
                throw new ArgumentException("A loader key and project name are required.", nameof(projects));
            var id = project.Id(workspaceUuid);
            if (variants.Values.Any(v => v.Id == id))
                throw new ArgumentException("Different loader keys cannot represent the same variant.", nameof(projects));
            variants.Add(project.Key, new(id, project.ProjectId, project.TargetFramework, project.Configuration,
                project.Platform, project.RuntimeIdentifier, project.AnalysisFingerprint));
            var node = new HarnessNode(project.ProjectId, HarnessNodeKind.Project, project.Name, workspaceId, null);
            if (nodes.TryGetValue(node.Id, out var old) && old != node)
                throw new ArgumentException("Project metadata must agree across variants.", nameof(projects));
            nodes[node.Id] = node;
        }

        foreach (var ns in index.Namespaces)
        {
            var project = ProjectFor(ns.ProjectVariantId);
            var id = HarnessIdentity.LogicalSymbolId(workspaceUuid, project.ProjectId, "namespace", ns.Name);
            AddSymbol(ns.Id, id, HarnessNodeKind.Namespace, ns.Name, project.ProjectId, ns.Name,
                ns.ProjectVariantId, []);
        }
        foreach (var type in index.Types)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var project = ProjectFor(type.ProjectVariantId);
            var id = HarnessIdentity.LogicalSymbolId(workspaceUuid, project.ProjectId, "type", type.SymbolKey);
            AddSymbol(type.Id, id, HarnessNodeKind.Type, type.FullName, project.ProjectId, type.SymbolKey,
                type.ProjectVariantId, type.Declarations, type.Kind, type.Outline);
        }
        // Containing types/namespaces have all been registered, including nested types.
        foreach (var type in index.Types)
        {
            var occurrence = symbols[type.Id];
            var parentKey = type.ContainingTypeId ?? type.NamespaceId;
            if (parentKey is not null && symbols.TryGetValue(parentKey, out var parent))
                nodes[occurrence.LogicalSymbolId] = nodes[occurrence.LogicalSymbolId] with { ParentId = parent.LogicalSymbolId };
        }
        foreach (var group in index.Members.GroupBy(m => m.Id, StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var member = group.First();
            if (!symbols.TryGetValue(member.TypeId, out var owner))
                throw new ArgumentException("A member's declaring type is missing.", nameof(index));
            var type = typesById[member.TypeId];
            var signature = string.Join("|", type.SymbolKey, member.Kind,
                member.HarnessSignature ?? member.DocumentationId ?? member.Name,
                member.Arity.ToString(System.Globalization.CultureInfo.InvariantCulture), member.Signature);
            var declarations = member.HarnessDeclarations ?? member.Declarations;
            if (group.Count() > 1 || declarations.Count > 1)
            {
                if (group.Any(m => m.ProjectVariantId != member.ProjectVariantId || m.TypeId != member.TypeId
                    || m.DocumentationId != member.DocumentationId || m.Signature != member.Signature || m.Kind != member.Kind))
                    throw new ArgumentException("A legacy member ID collides with a different declaration.", nameof(index));
                declarations = group.SelectMany(m => m.HarnessDeclarations ?? m.Declarations).Distinct().ToArray();
            }
            var id = HarnessIdentity.LogicalSymbolId(workspaceUuid, ProjectFor(member.ProjectVariantId).ProjectId,
                member.Kind, signature);
            AddSymbol(member.Id, id, HarnessNodeKind.Member, member.Name, owner.LogicalSymbolId, signature,
                member.ProjectVariantId, declarations, member.Kind);
            if (member.Kind == "method") methodSymbols.Add(member.Id);
        }

        foreach (var entry in evidence)
        {
            if (entry.Evidence.Kind != "attribute" || entry.CanonicalSourceMemberId is not { } method
                || !methodSymbols.Contains(method)) continue;
            var type = entry.TargetSymbol?.TypeName ?? typesById.GetValueOrDefault(entry.Evidence.TargetEntityId)?.Name;
            if (type is not null && type[(type.LastIndexOf('.') + 1)..] is "FactAttribute" or "TheoryAttribute" or "TestAttribute")
            {
                var id = symbols[method].LogicalSymbolId;
                nodes[id] = nodes[id] with { SymbolKind = "test_method" };
            }
        }

        var callers = evidence.Where(e => e.Evidence.Kind == "calls_registration").ToLookup(e => e.CanonicalTargetMemberId);
        foreach (var group in evidence.Where(entry => entry.Producer == "roslyn-di-registration").GroupBy(entry =>
            (entry.SourceVariantId, Owner: entry.CanonicalSourceMemberId ?? entry.Evidence.SourceMemberId ?? entry.Evidence.SourceEntityId,
                entry.Evidence.SourceEntityId, entry.Evidence.DocumentId, entry.Evidence.SourceContentHash,
                Start: entry.Evidence.PhysicalSpan?.Start, Length: entry.Evidence.PhysicalSpan?.Length)))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var pair = group.ToArray();
            var service = pair.FirstOrDefault(entry => entry.Evidence.Kind.EndsWith("_service", StringComparison.Ordinal));
            if (pair.Length < 2 || service is null
                || pair.Any(entry => entry != service && entry.Evidence.Kind != service.Evidence.Kind[..^8] + "_implementation")
                || pair.Any(entry => entry.Evidence.Confidence != "resolved" || entry.Access is not null
                    || entry.HarnessDeclarationOwners is not null || entry.Evidence.PhysicalSpan is null
                    || string.IsNullOrEmpty(entry.Evidence.SourceContentHash)
                    || entry.CanonicalTargetMemberId is not null || entry.Evidence.TargetMemberId is not null)
                || !symbols.TryGetValue(group.Key.Owner, out var registrationOwner)
                || !variants.TryGetValue(group.Key.SourceVariantId, out var registrationVariant)
                || registrationOwner.VariantId != registrationVariant.Id
                || !documents.TryGetValue(group.Key.DocumentId, out var registrationDocument)
                || registrationDocument.ContentHash != group.Key.SourceContentHash
                || pair.Any(entry => !RegistrationTargetAvailable(entry)))
            {
                Count("roslyn.incompleteDiRegistration", 1);
                continue;
            }
            var source = symbols.GetValueOrDefault(service.Evidence.TargetEntityId) ?? External(projection, service.TargetSymbol!, service.SourceVariantId);
            var kind = service.Evidence.Kind[..^8];
            foreach (var implementation in pair.Where(e => e != service))
            {
                var target = symbols.GetValueOrDefault(implementation.Evidence.TargetEntityId)
                    ?? External(projection, implementation.TargetSymbol!, implementation.SourceVariantId);
                Register(service, service.Producer!);
                if (callers.Contains(group.Key.Owner))
                {
                    var visited = new HashSet<string>(StringComparer.Ordinal);
                    var pending = new Queue<string>();
                    pending.Enqueue(group.Key.Owner);
                    while (pending.TryDequeue(out var owner))
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (!visited.Add(owner)) continue;
                        foreach (var caller in callers[owner])
                        {
                            Register(caller, "roslyn-di-summary");
                            if (caller.CanonicalSourceMemberId is { } next) pending.Enqueue(next);
                        }
                    }
                }

                void Register(CollectedEvidence entry, string producer)
                {
                    var site = entry.Evidence;
                    var span = site.PhysicalSpan!;
                    var location = new HarnessLocation(site.DocumentId, null, site.SourceContentHash,
                        Raw(site.DocumentId, span.Start, span.Length));
                    var id = HarnessIdentity.EdgeId(workspaceId, source.Id, target.Id, kind, location.SourceId,
                        location.ContentHash!, location.RawSpan, producer + registrationVariant.Id);
                    edges.Add(new(id, source.LogicalSymbolId, target.LogicalSymbolId, source.Id, target.Id,
                        source.VariantId, kind, HarnessCertainty.Resolved, producer, location, site.Origin));
                }
            }
        }

        var routes = new Dictionary<string, HarnessSymbolOccurrence>(StringComparer.OrdinalIgnoreCase);
        foreach (var mapping in evidence.Where(e => e.Route is not null && e.Evidence.Kind == "maps_route")
            .OrderBy(e => e.Evidence.Id, StringComparer.Ordinal))
        {
            var name = mapping.Route!;
            if (routes.ContainsKey(name)) continue;
            var project = ProjectFor(mapping.SourceVariantId);
            var id = HarnessIdentity.LogicalSymbolId(workspaceUuid, project.ProjectId, "route", name);
            var site = mapping.Evidence;
            var location = new HarnessLocation(site.DocumentId, null, site.SourceContentHash,
                site.PhysicalSpan is { } span ? Raw(site.DocumentId, span.Start, span.Length) : null);
            nodes.Add(id, new(id, HarnessNodeKind.Route, name, project.ProjectId, location, name, "route"));
            var variant = variants[mapping.SourceVariantId].Id;
            var occurrenceId = HarnessIdentity.SymbolOccurrenceId(workspaceUuid, id, variant);
            var occurrence = new HarnessSymbolOccurrence(occurrenceId, id, variant, location, [location]);
            occurrences.Add(occurrenceId, occurrence);
            routes.Add(name, occurrence);
        }

        var scripts = JavaScriptSource.Index(javaScript, workspaceId, nodes, cancellationToken);
        var addresses = evidence.Where(e => e.Evidence.Kind == "http_base")
            .GroupBy(e => e.Evidence.SourceEntityId)
            .ToDictionary(g => g.Key, g => g.Select(e => e.Route!).Distinct(StringComparer.OrdinalIgnoreCase).Take(2).ToArray());
        foreach (var group in evidence.Where(e => e.Evidence.Kind == "hub_method" && e.CanonicalSourceMemberId is not null)
            .GroupBy(e => e.Route!, StringComparer.OrdinalIgnoreCase))
        {
            var methods = group.Select(e => symbols.GetValueOrDefault(e.CanonicalSourceMemberId!)).OfType<HarnessSymbolOccurrence>()
                .DistinctBy(m => m.LogicalSymbolId).Take(2).ToArray();
            if (methods.Length == 1) routes.Add(group.Key, methods[0]);
        }

        var parallel = evidence.Count >= 1024 && Environment.ProcessorCount > 1;
        if (!parallel)
            ProjectRange(0, evidence.Count, projection);
        else
        {
            var partSize = Math.Min(8192, (evidence.Count - 1) / Environment.ProcessorCount + 1);
            var partitions = new Projection[(evidence.Count - 1) / partSize + 1];
            try
            {
                Parallel.For(0, partitions.Length, new ParallelOptions { CancellationToken = cancellationToken }, part =>
                {
                    var start = part * partSize;
                    var end = start + Math.Min(partSize, evidence.Count - start);
                    partitions[part] = new(end - start);
                    ProjectRange(start, end, partitions[part]);
                });
            }
            catch (AggregateException error)
            {
                cancellationToken.ThrowIfCancellationRequested();
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(error.Flatten().InnerExceptions[0]);
            }
            foreach (var partition in partitions)
            {
                edges.AddRange(partition.Edges);
                foreach (var pair in partition.External)
                    projection.External.TryAdd(pair.Key, pair.Value);
            }
        }
        foreach (var ((_, symbol), (typeId, site)) in projection.External)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var id = site.LogicalSymbolId;
            nodes.TryAdd(typeId, new(typeId, HarnessNodeKind.ExternalSymbol, symbol.TypeName, workspaceId, null, symbol.TypeCanonicalSignature));
            if (symbol.LegacyMemberId is not null)
                nodes.TryAdd(id, new(id, HarnessNodeKind.ExternalSymbol, symbol.Name, typeId, null, symbol.CanonicalSignature));
            occurrences.TryAdd(site.Id, site);
            legacy.Add(new(2, symbol.LegacyMemberId ?? symbol.LegacyTypeId, id, site.Id));
        }

        void ProjectRange(int start, int end, Projection part)
        {
            for (var i = start; i < end; i++)
            {
                var entry = evidence[i];
                cancellationToken.ThrowIfCancellationRequested();
                if (entry.Producer == "roslyn-di-registration" || entry.Evidence.Kind is "calls_registration" or "hub_method" or "http_base") continue;
                if (entry.HarnessDeclarationOwners is { Count: > 0 } owners)
                {
                    foreach (var owner in owners)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        ProjectOwner(part, entry, owner.SourceMemberId ?? entry.Evidence.SourceEntityId);
                    }
                }
                else ProjectOwner(part, entry, entry.CanonicalSourceMemberId ?? entry.Evidence.SourceMemberId ?? entry.Evidence.SourceEntityId);
            }
        }

        void ProjectOwner(Projection part, CollectedEvidence entry, string sourceKey)
        {
            var record = entry.Evidence;
            if (!symbols.TryGetValue(sourceKey, out var source))
            {
                Count("roslyn.missingOwner", 1);
                return;
            }
            if (!variants.TryGetValue(entry.SourceVariantId, out var sourceVariant) || source.VariantId != sourceVariant.Id && record.Kind != "maps_route")
                throw new ArgumentException("Evidence source and owner belong to different variants.", nameof(evidence));
            var targetKey = entry.CanonicalTargetMemberId ?? record.TargetMemberId ?? record.TargetEntityId;
            var target = symbols.GetValueOrDefault(targetKey);
            string? script = null;
            if (record.Kind == "calls_js")
            {
                if (entry.Route is null || !scripts.TryGetValue(entry.Route, out script) || script is null) return;
            }
            else if (entry.Route is { } route)
            {
                if (record.Kind == "calls_relative" && addresses.TryGetValue(record.SourceEntityId, out var paths))
                {
                    var slash = route.IndexOf('/');
                    if (paths.Length != 1 || slash < 0) return;
                    route = route[..slash] + paths[0] + route[(slash + 1)..];
                }
                target = routes.GetValueOrDefault(route);
                if (target is null)
                {
                    var matches = routes.Where(pair => MatchesRoute(pair.Key, route)).Take(2).ToArray();
                    if (matches.Length != 1) return;
                    target = matches[0].Value;
                }
            }
            if (target is null && entry.TargetIsExternal && entry.TargetSymbol is { } external)
                target = External(part, external, entry.SourceVariantId);
            if (target is null && script is null)
            {
                Count("roslyn.missingTarget", 1);
                return;
            }
            var certainty = record.Confidence switch
            {
                "resolved" => HarnessCertainty.Resolved,
                "candidate" or "inferred" => HarnessCertainty.Candidate,
                _ => HarnessCertainty.Unresolved
            };
            if (certainty != HarnessCertainty.Resolved) Count("roslyn.nonResolvedEvidence", 1);
            if (string.IsNullOrEmpty(record.SourceContentHash) || record.PhysicalSpan is null)
                Count("roslyn.sourceEvidenceUnavailable", 1);
            var location = new HarnessLocation(record.DocumentId, null, record.SourceContentHash,
                record.PhysicalSpan is { } span ? Raw(record.DocumentId, span.Start, span.Length) : null);
            var first = entry.Access switch
            {
                "read" or "readWrite" => "reads", "write" => "writes",
                null => record.Kind switch
                {
                    "memberAccess" => "references_member",
                    "implements_explicitly" => "implements",
                    "calls_relative" => "calls_endpoint",
                    _ => record.Kind
                },
                _ => throw new ArgumentException("Unsupported access provenance.", nameof(evidence))
            };
            ProjectEdge(first);
            if (entry.Access == "readWrite") ProjectEdge("writes");

            void ProjectEdge(string kind)
            {
                var producer = entry.Producer ?? "roslyn";
                var id = HarnessIdentity.EdgeId(workspaceId, source.Id, script ?? target!.Id, kind, location.SourceId,
                    location.ContentHash!, location.RawSpan, producer);
                var edge = new HarnessEdge(id, source.LogicalSymbolId, script ?? target!.LogicalSymbolId, source.Id, target?.Id,
                    source.VariantId, kind, certainty, producer, location, record.Origin,
                    kind == "calls" && certainty == HarnessCertainty.Resolved && producer == "roslyn-operation"
                        && location.RawSpan is not null && !string.IsNullOrEmpty(location.ContentHash)
                        ? entry.ExtensionBinding : null,
                    ProjectHttpGetDeclaration(entry, kind, certainty, sourceKey, source, location));
                part.Edges.Add(edge);
            }
        }

        static HarnessEdge Merge(HarnessEdge previous, HarnessEdge edge)
        {
            var conflictingBinding = previous.ExtensionBinding != edge.ExtensionBinding;
            var conflictingHttpGet = previous.HttpGetDeclaration != edge.HttpGetDeclaration;
            if ((int)previous.Certainty > (int)edge.Certainty) edge = previous;
            if (edge.Certainty != HarnessCertainty.Resolved) edge = edge with { ExtensionBinding = null, HttpGetDeclaration = null };
            else
            {
                if (conflictingBinding) edge = edge with
                { ExtensionBinding = new(HarnessExtensionBindingState.Omitted, OmissionReason: "semantic-unavailable") };
                if (conflictingHttpGet) edge = edge with
                { HttpGetDeclaration = new(HarnessHttpGetDeclarationState.Omitted, OmissionReason: "semantic-unavailable") };
            }
            return edge;
        }

        if (coverage == HarnessCoverage.CompleteWithinScope && diagnostics.Count > 0) coverage = HarnessCoverage.Partial;
        var bindingDisplayChars = 0;
        var httpGetTemplateChars = 0;
        IReadOnlyList<HarnessEdge>? orderedEdges = null;
        IReadOnlyList<HarnessNode> orderedNodes = [];
        IReadOnlyList<HarnessSymbolOccurrence> orderedOccurrences = [];
        IReadOnlyList<HarnessLegacyReference> orderedLegacy = [];

        void SortSymbols()
        {
            orderedNodes = Freeze(nodes.Values.OrderBy(n => n.Id, StringComparer.Ordinal));
            orderedOccurrences = Freeze(occurrences.Values.OrderBy(o => o.Id, StringComparer.Ordinal));
            orderedLegacy = Freeze(legacy.OrderBy(l => l.LegacyId, StringComparer.Ordinal).ThenBy(l => l.OccurrenceId, StringComparer.Ordinal));
        }
        if (parallel)
            Parallel.Invoke(new ParallelOptions { CancellationToken = cancellationToken }, () => orderedEdges = OrderedEdges(), SortSymbols);
        else
            SortSymbols();

        var graph = new HarnessGraphEnvelope(HarnessGraphContract.Format, HarnessGraphContract.SchemaVersion,
            HarnessGraphContract.IdentityVersion, workspaceId, snapshotId, generation, coverage,
            Freeze(variants.Values.OrderBy(v => v.Id, StringComparer.Ordinal)),
            orderedNodes, orderedOccurrences, orderedEdges ?? OrderedEdges(), orderedLegacy, null,
            Freeze(diagnostics.OrderBy(d => d.Key, StringComparer.Ordinal).Select(d => new HarnessGraphDiagnostic(d.Key, d.Value))));
        HarnessGraphContract.ValidateHeader(graph);
        cancellationToken.ThrowIfCancellationRequested();
        return graph;

        IReadOnlyList<HarnessEdge> OrderedEdges()
        {
            var order = new ulong[edges.Count];
            for (var i = 0; i < order.Length; i++)
            {
                var prefix = uint.Parse(edges[i].Id.AsSpan("hedg_".Length, 8),
                    System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture);
                order[i] = ((ulong)prefix << 32) | (uint)i;
            }
            Array.Sort(order);
            var rows = new HarnessEdge[edges.Count];
            var count = 0;
            for (var i = 0; i < order.Length; i++)
            {
                var first = i;
                while (i + 1 < order.Length && order[i + 1] >> 32 == order[first] >> 32) i++;
                if (i == first)
                {
                    rows[count++] = EdgeAt(order[i]);
                    continue;
                }
                foreach (var edge in order[first..(i + 1)].Select(EdgeAt).OrderBy(e => e.Id, StringComparer.Ordinal))
                {
                    if (count > 0 && rows[count - 1].Id == edge.Id)
                        rows[count - 1] = Merge(rows[count - 1], edge);
                    else rows[count++] = edge;
                }
            }
            if (count < rows.Length) Array.Resize(ref rows, count);
            for (var i = 0; i < rows.Length; i++)
                rows[i] = BoundOptionalMetadata(rows[i]);
            return Array.AsReadOnly(rows);

            HarnessEdge EdgeAt(ulong key) => edges[unchecked((int)key)];
        }

        HarnessRawSpan Raw(string sourceId, int start, int length)
            => new(checked(start + (utf8BomSources?.Contains(sourceId) == true ? 1 : 0)), length);

        HarnessProjectVariant ProjectFor(string key) => projectByKey.TryGetValue(key, out var p) ? p
            : throw new ArgumentException("Every indexed declaration needs an explicit project variant.", nameof(projects));
        HarnessEdge BoundOptionalMetadata(HarnessEdge edge)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (edge.ExtensionBinding is { State: HarnessExtensionBindingState.Saved } binding)
            {
                var length = (long)(binding.ReceiverTypeDisplay?.Length ?? 0) + (binding.ConstructedMethodDisplay?.Length ?? 0);
                if (length > HarnessExtensionBinding.MaximumSnapshotDisplayUtf16 - bindingDisplayChars)
                    edge = edge with { ExtensionBinding = new(HarnessExtensionBindingState.Omitted, OmissionReason: "metadata-budget") };
                else bindingDisplayChars += (int)length;
            }
            if (edge.HttpGetDeclaration is { State: HarnessHttpGetDeclarationState.Saved, Template: { } template })
            {
                if (template.Length > HarnessHttpGetDeclaration.MaximumSnapshotTemplateUtf16 - httpGetTemplateChars)
                    edge = edge with { HttpGetDeclaration = new(HarnessHttpGetDeclarationState.Omitted, OmissionReason: "metadata-budget") };
                else httpGetTemplateChars += template.Length;
            }
            return edge;
        }
        HarnessHttpGetDeclaration? ProjectHttpGetDeclaration(CollectedEvidence entry, string kind, HarnessCertainty certainty,
            string sourceKey, HarnessSymbolOccurrence source, HarnessLocation location)
        {
            if (entry.HttpGetDeclaration is not { } declaration || kind != "attribute" || certainty != HarnessCertainty.Resolved
                || entry.Producer != "roslyn-declaration" || !methodSymbols.Contains(sourceKey)
                || location.RawSpan is not { Length: > 0 } nameSpan || string.IsNullOrEmpty(location.ContentHash)
                || !documents.TryGetValue(location.SourceId, out var document) || document.ContentHash != location.ContentHash)
                return null;
            if (declaration.TemplateSpan is { } templateSpan && utf8BomSources?.Contains(location.SourceId) == true)
                declaration = declaration with { TemplateSpan = Raw(location.SourceId, templateSpan.Start, templateSpan.Length) };
            var locations = source.Declarations ?? (source.Location is { } primary ? new[] { primary } : []);
            var sameDeclaration = locations.Any(saved => saved.SourceId == location.SourceId
                && saved.SourceVersion == location.SourceVersion && saved.ContentHash == location.ContentHash
                && saved.RawSpan is { } range && range.Start <= nameSpan.Start && range.End >= nameSpan.End
                && (declaration.State != HarnessHttpGetDeclarationState.Saved
                    || declaration.TemplateSpan is { Length: > 0 } literal && literal.Start >= nameSpan.End && literal.End <= range.End));
            if (!sameDeclaration) return null;
            if (declaration.State == HarnessHttpGetDeclarationState.Omitted && declaration.Template is null && declaration.TemplateSpan is null
                && declaration.OmissionReason is "no-template" or "nonliteral-template" or "metadata-budget" or "semantic-unavailable") return declaration;
            if (declaration.State != HarnessHttpGetDeclarationState.Saved || declaration.Template is not { } template
                || declaration.TemplateSpan is not { } span || declaration.OmissionReason is not null)
                return new(HarnessHttpGetDeclarationState.Omitted, OmissionReason: "semantic-unavailable");
            if (template.Length > HarnessHttpGetDeclaration.MaximumTemplateUtf16 || span.Length > HarnessHttpGetDeclaration.MaximumLiteralSpanUtf16)
                return new(HarnessHttpGetDeclarationState.Omitted, OmissionReason: "metadata-budget");
            if (template.Any(char.IsControl)) return new(HarnessHttpGetDeclarationState.Omitted, OmissionReason: "semantic-unavailable");
            try { _ = StrictUtf8.GetByteCount(template); }
            catch (EncoderFallbackException) { return new(HarnessHttpGetDeclarationState.Omitted, OmissionReason: "semantic-unavailable"); }
            return declaration;
        }
        bool RegistrationTargetAvailable(CollectedEvidence entry)
            => symbols.ContainsKey(entry.Evidence.TargetEntityId)
                || entry.TargetIsExternal && entry.TargetSymbol is { Kind: "type", LegacyMemberId: null } target
                    && target.LegacyTypeId == entry.Evidence.TargetEntityId;
        void Count(string code, int count)
        {
            if (count <= 0) return;
            lock (diagnostics)
                diagnostics[code] = checked(diagnostics.GetValueOrDefault(code) + count);
        }
        void AddSymbol(string legacyId, string logicalId, HarnessNodeKind kind, string name, string parentId,
            string signature, string key, IReadOnlyList<SymbolDeclarationLocation> declarations,
            string? symbolKind = null, string? outline = null)
        {
            var locations = declarations.Count == 1 ? Array.AsReadOnly(new[] { Location(declarations[0]) })
                : Freeze(declarations.Select(Location).Distinct()
                    .OrderByDescending(l => documents[l.SourceId].RelativePath.EndsWith(".razor", StringComparison.OrdinalIgnoreCase))
                    .ThenBy(l => l.SourceId, StringComparer.Ordinal)
                    .ThenBy(l => l.RawSpan?.Start));
            var location = locations.FirstOrDefault();
            // Logical identity has no single TFM-specific location; those live on occurrences.
            var node = new HarnessNode(logicalId, kind, name, parentId, null, signature, symbolKind, outline);
            if (nodes.TryGetValue(logicalId, out var prior) && prior with { Outline = outline } != node)
                throw new ArgumentException("Logical declaration metadata differs across variants.", nameof(index));
            nodes[logicalId] = node;
            var variant = variants[key].Id;
            var id = HarnessIdentity.SymbolOccurrenceId(workspaceUuid, logicalId, variant);
            var occurrence = new HarnessSymbolOccurrence(id, logicalId, variant, location, locations);
            occurrences.Add(id, occurrence);
            symbols.Add(legacyId, occurrence);
            legacy.Add(new(2, legacyId, logicalId, id));
        }
        HarnessLocation Location(SymbolDeclarationLocation declaration)
        {
            if (!documents.TryGetValue(declaration.DocumentId, out var document))
                throw new ArgumentException("A declaration's source document is missing.", nameof(index));
            if (string.IsNullOrEmpty(document.ContentHash)) Count("roslyn.sourceEvidenceUnavailable", 1);
            return new(document.Id, null, document.ContentHash, Raw(document.Id, declaration.Start, declaration.Length));
        }
        HarnessSymbolOccurrence External(Projection part, HarnessTargetSymbol symbol, string key)
        {
            if (part.External.TryGetValue((key, symbol), out var existing)) return existing.Site;
            var typeId = HarnessIdentity.ExternalSymbolId(workspaceUuid, symbol.AssemblyIdentity, "type", symbol.TypeCanonicalSignature);
            var id = symbol.LegacyMemberId is null ? typeId
                : HarnessIdentity.ExternalSymbolId(workspaceUuid, symbol.AssemblyIdentity, symbol.Kind, symbol.CanonicalSignature);
            var variant = variants[key].Id;
            var occurrenceId = HarnessIdentity.SymbolOccurrenceId(workspaceUuid, id, variant);
            var site = new HarnessSymbolOccurrence(occurrenceId, id, variant, null);
            part.External.Add((key, symbol), (typeId, site));
            return site;
        }
    }

    private sealed class Projection(int capacity)
    {
        public List<HarnessEdge> Edges { get; } = new(capacity);
        public Dictionary<(string Variant, HarnessTargetSymbol Symbol), (string Type, HarnessSymbolOccurrence Site)> External { get; } = [];
    }

    private static bool MatchesRoute(string template, string path)
    {
        var segments = template.Split('/');
        var actual = path.Split('/');
        return segments.Length == actual.Length && segments.Zip(actual).All(part =>
            part.First.Equals(part.Second, StringComparison.OrdinalIgnoreCase)
            || part.First.StartsWith('{') && part.First.EndsWith('}') && part.Second.Length > 0);
    }

    private static IReadOnlyList<T> Freeze<T>(IEnumerable<T> values) => Array.AsReadOnly(values.ToArray());
}
