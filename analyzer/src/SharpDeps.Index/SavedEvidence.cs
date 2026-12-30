namespace SharpDeps.Index;

internal static class SavedEvidence
{
    private const int EmptyList = 1;

    internal static byte[] Encode(IndexSnapshot snapshot, CancellationToken token,
        IReadOnlyList<HarnessSymbolOccurrence>? referenceTable = null, IReadOnlyList<HarnessNode>? lookupNodes = null)
        => IndexDatabase.CompressCache(Serialize(snapshot, token, referenceTable, lookupNodes).Span, quality: 3);

    internal static ReadOnlyMemory<byte> Serialize(IndexSnapshot snapshot, CancellationToken token,
        IReadOnlyList<HarnessSymbolOccurrence>? referenceTable, IReadOnlyList<HarnessNode>? lookupNodes,
        HashSet<string>? customEvidence = null, bool derivedIds = false)
    {
        var g = snapshot.Graph;
        var estimate = g.Nodes.Count * 320L + g.Edges.Count * 24L + snapshot.SearchText.Count * 16L;
        using var output = new MemoryStream((int)Math.Min(estimate, 16 * 1024 * 1024));
        using var w = new SnapshotEncoder(output);
        var workspace = Guid.ParseExact(g.WorkspaceId[3..], "N");
        Dictionary<string, int>? owners = null;
        if (lookupNodes == null && g.SymbolOccurrences.Count >= 512)
        {
            var variants = g.Variants.Index().ToDictionary(pair => pair.Item.Id, pair => pair.Index + 1);
            owners = new(g.SymbolOccurrences.Count, StringComparer.Ordinal);
            foreach (var occurrence in g.SymbolOccurrences)
            {
                token.ThrowIfCancellationRequested();
                if (variants.TryGetValue(occurrence.VariantId, out var number)) owners.TryAdd(occurrence.LogicalSymbolId, number);
            }
        }
        var format = owners != null ? 12 : lookupNodes is null ? 2 : 3;
        w.Write((byte)(format | 16));
        w.Text(g.WorkspaceId); w.Text(g.SnapshotId); w.Write(g.Generation); w.Write((int)g.Coverage);
        w.Items(g.Variants, v =>
        {
            w.Text(v.Id); w.Text(v.ProjectId); w.Text(v.TargetFramework); w.Text(v.Configuration);
            w.Text(v.Platform); w.Text(v.RuntimeIdentifier); w.Text(v.AnalysisFingerprint);
        });
        w.Items(g.Nodes, n =>
        {
            if (owners == null) w.Text(n.Id);
            w.Write7BitEncodedInt((int)n.Kind); w.Text(n.Name); w.Text(n.ParentId);
            Location(n.Location); w.Text(n.Signature); w.Text(n.SymbolKind); w.Text(n.Outline);
            if (n.Kind == HarnessNodeKind.Section) w.Text(n.Anchor);
            if (owners == null) return;
            if (owners.TryGetValue(n.Id, out var ordinal) &&
                n.Id == DerivedSymbol(g.WorkspaceId, g.Variants[ordinal - 1], n.Kind, n.SymbolKind, n.Signature) && w.TryIntern(n.Id))
            {
                w.Write7BitEncodedInt(ordinal);
                return;
            }
            w.Write7BitEncodedInt(0);
            w.Text(n.Id);
        });
        w.Items(g.SymbolOccurrences, o =>
        {
            w.Text(o.LogicalSymbolId); w.Text(o.VariantId); Location(o.Location); w.Items(o.Declarations, Location);
        });
        var occurrences = new Dictionary<string, int>(StringComparer.Ordinal);
        if (g.Edges.Count != 0)
        {
            var table = referenceTable ?? g.SymbolOccurrences;
            occurrences.EnsureCapacity(table.Count);
            for (var index = 0; index < table.Count; index++)
                occurrences.Add(table[index].Id, index + 1);
        }
        w.Items(g.Edges, e =>
        {
            token.ThrowIfCancellationRequested();
            Endpoint(e.SourceNodeId, e.SourceOccurrenceId); Endpoint(e.TargetNodeId, e.TargetOccurrenceId);
            if (e.SourceOccurrenceId is null) w.Text(e.VariantId);
            w.Text(e.Kind); w.Write7BitEncodedInt((int)e.Certainty); w.Text(e.Producer); Location(e.Evidence);
            w.Text(e.Origin); w.Binding(e.ExtensionBinding); w.Http(e.HttpGetDeclaration);
            var derived = derivedIds && e is
                { Producer: "roslyn-operation" or "roslyn-declaration", SourceOccurrenceId: not null,
                    TargetOccurrenceId: not null, Evidence.ContentHash: not null }
                ? e.Id : EdgeId(workspace, e);
            if (!w.Present(e.Id == derived ? null : e.Id)) return;
            if (e.Evidence != null) customEvidence?.Add(e.Evidence.SourceId);
            w.Write(e.Id);
        });
        w.Write7BitEncodedInt(EmptyList);
        if (w.Present(g.Markdown) && g.Markdown is { } m)
        {
            w.Text(m.ParserVersion);
            w.Text(m.ContractVersion); w.Text(m.ProfileId); w.Text(m.OptionsHash);
        }
        w.Items(g.Diagnostics, d => { w.Text(d.Code); w.Write7BitEncodedInt(d.Count); });
        w.Items(snapshot.Documents, d =>
        {
            w.Write(d.DocumentUuid.ToByteArray()); w.Text(d.RelativePath); w.Text(d.ExplicitId); w.Text(d.ContentHash);
            w.Text(d.ScopeId); w.Text(d.ParserVersion); w.Text(d.ContractVersion); w.Text(d.ProfileId); w.Text(d.OptionsHash);
            w.Items(d.Sections, s =>
            {
                w.Text(s.LocalKey); w.Text(s.Token); w.Text(s.HeadingKey); w.Text(s.BodyHash);
            });
            w.Items(d.Diagnostics, w.Text);
            w.Items(d.BindingNames, w.Text);
            w.Text(d.BindingHash);
        });
        w.Write7BitEncodedInt(EmptyList);
        var ordinals = lookupNodes?.Select((node, index) => (node.Id, index)).ToDictionary(pair => pair.Id, pair => pair.index);
        w.Items(snapshot.SearchText, t =>
        {
            if (ordinals is null)
            {
                w.Text(t.NodeId); w.Text(t.Name); w.Text(t.Signature);
            }
            else
            {
                var ordinal = ordinals[t.NodeId];
                var node = lookupNodes![ordinal];
                w.Write7BitEncodedInt(ordinal);
                w.Text(t.Name == node.Name ? null : t.Name);
                w.Text(t.Signature == node.Signature ? null : t.Signature);
            }
            w.Text(t.Heading); w.Text(t.Body); w.Text(t.Path);
            w.Write(t.IsTest); w.Write(t.IsInterface); w.Write(t.IsPublic);
        });
        w.Items(snapshot.Catalog, c =>
        {
            w.Text(c.NodeId); w.Text(c.FullName); w.Text(c.ShortName); w.Text(c.DocumentationId);
            w.Text(c.Project); w.Text(c.Namespace); w.Text(c.VariantId); w.Text(c.SourceId);
        });
        w.Text(snapshot.OptionsHash);
        return output.GetBuffer().AsMemory(0, (int)output.Length);

        void Endpoint(string node, string? occurrence)
        {
            w.Write7BitEncodedInt(occurrence is null ? 0 : occurrences[occurrence]);
            if (occurrence is null) w.Text(node);
        }
        void Location(HarnessLocation? location)
        {
            if (!w.Present(location)) return;
            w.Text(location!.SourceId); w.Text(location.SourceVersion); w.Text(location.ContentHash); w.Span(location.RawSpan);
        }
    }

    private static string? DerivedSymbol(string workspace, HarnessVariant variant, HarnessNodeKind kind, string? symbolKind, string? signature)
    {
        var seed = kind switch
        {
            HarnessNodeKind.Type => "type",
            HarnessNodeKind.Namespace => "namespace",
            HarnessNodeKind.Member => symbolKind,
            _ => null
        };
        return string.IsNullOrWhiteSpace(seed) || seed.Length > 128 || variant.ProjectId.Length != 68 ||
            string.IsNullOrWhiteSpace(signature) || signature.Length > MaximumSearchFieldUtf16 ? null
            : HarnessIdentity.LogicalSymbolId(workspace, variant.ProjectId, seed, signature);
    }

    internal static string? EdgeId(Guid workspace, HarnessEdge e)
    {
        if (e.Kind.Length > 128 || e.Producer.Length > 256 || e.Evidence?.SourceId.Length > 2048 ||
            e.Evidence?.ContentHash?.Length > 64) throw new InvalidDataException();
        return e is { SourceOccurrenceId: { } source, TargetOccurrenceId: { } target, Evidence.ContentHash: { } hash }
            ? HarnessIdentity.EdgeId(workspace, source, target, e.Kind, e.Evidence.SourceId, hash, e.Evidence.RawSpan, e.Producer)
            : null;
    }

    internal static IndexSnapshot Decode(byte[] bytes, CancellationToken token,
        IReadOnlyList<HarnessSymbolOccurrence>? referenceTable = null, IReadOnlyDictionary<string, string>? rebound = null,
        IReadOnlyList<HarnessNode>? lookupNodes = null, string? partitionKey = null)
    {
        try
        {
            var data = IndexDatabase.Expand(bytes, 1L << 30);
            if (partitionKey != null && RelationChunk.KeyFor(data) != partitionKey) throw new InvalidDataException();
            using var r = new SnapshotDecoder(data, token);
            var version = r.ReadByte();
            var anchors = (version & 16) != 0;
            var format = version & ~16;
            if (lookupNodes is null ? format is not (2 or 12) : format != 3)
                throw new InvalidDataException();
            var id = r.Required();
            var workspace = Guid.ParseExact(id[3..], "N");
            var workspaceId = HarnessIdentity.WorkspaceId(workspace);
            var snapshot = r.Required();
            var generation = r.ReadInt64();
            var coverage = (HarnessCoverage)r.ReadInt32();
            var variants = r.RequiredItems(() => new HarnessVariant(r.Required(), r.Required(), r.Required(),
                r.Required(), r.Text(), r.Text(), r.Text()));
            var nodes = r.RequiredItems(() =>
            {
                var node = format == 12 ? null : r.Required();
                var kind = (HarnessNodeKind)r.Read7BitEncodedInt();
                var name = r.Required();
                var parent = r.Text();
                var location = Location();
                var signature = r.Text();
                var symbolKind = r.Text();
                var outline = r.Text();
                var anchor = anchors && kind == HarnessNodeKind.Section ? r.Text() : null;
                if (node == null)
                {
                    var ordinal = r.Read7BitEncodedInt();
                    if (ordinal == 0) node = r.Required();
                    else
                    {
                        node = DerivedSymbol(workspaceId, variants[ordinal - 1], kind, symbolKind, signature)
                            ?? throw new InvalidDataException();
                        r.Intern(node);
                    }
                }
                return new HarnessNode(node, kind, name, parent, location, signature, symbolKind, outline, anchor);
            });
            var occurrences = r.RequiredItems(() =>
            {
                var symbol = r.Required();
                var variant = r.Required();
                return new HarnessSymbolOccurrence(HarnessIdentity.SymbolOccurrenceId(workspaceId, symbol, variant),
                    symbol, variant, Location(), r.Items(() => Location() ?? throw new InvalidDataException()));
            });
            var edges = r.RequiredItems(() =>
            {
                token.ThrowIfCancellationRequested();
                var source = Endpoint(out var from);
                var target = Endpoint(out var to);
                var variant = source is null ? r.Text() : source.VariantId;
                var edge = new HarnessEdge("", from, to, source?.Id, target?.Id, variant, r.Required(),
                    (HarnessCertainty)r.Read7BitEncodedInt(), r.Required(), Location(), r.Text(), r.Binding(), r.Http());
                return edge with { Id = r.ReadBoolean() ? r.ReadString() : EdgeId(workspace, edge) ?? throw new InvalidDataException() };
            });
            var references = r.Read7BitEncodedInt() - 1;
            if ((uint)references > MaximumCollectionItems) throw new InvalidDataException();
            if (references > 0)
            {
                var seen = new HashSet<(string, string)>();
                for (var i = 0; i < references; i++)
                {
                    token.ThrowIfCancellationRequested();
                    var key = r.Required();
                    Identifier(key, "Legacy ID");
                    if (Endpoint(out _) is not { } site || !seen.Add((key, site.Id))) throw new InvalidDataException();
                }
            }
            HarnessMarkdownIdentity? markdown = null;
            if (r.ReadBoolean())
            {
                if (!anchors)
                {
                    r.Required();
                    r.Required();
                }
                markdown = new(r.Required(), r.Required(), r.Required(), r.Required());
            }
            var diagnostics = r.Items(() => new HarnessGraphDiagnostic(r.Required(), r.Read7BitEncodedInt()));
            var graph = new HarnessGraphEnvelope(HarnessGraphContract.Format, HarnessGraphContract.SchemaVersion,
                HarnessGraphContract.IdentityVersion, id, snapshot, generation, coverage, variants, nodes, occurrences,
                edges, markdown, diagnostics);
            var documents = r.RequiredItems(() => new IndexDocumentIdentity(new Guid(r.ReadBytes(16)), r.Required(),
                r.Text(), r.Required(), r.Required(), r.Required(), r.Required(), r.Required(), r.Required(),
                r.RequiredItems(() => new IndexSectionIdentity(r.Required(), r.Required(), r.Text(), r.Text())))
                {
                    Diagnostics = r.RequiredItems(r.Required),
                    BindingNames = r.Items(r.Required),
                    BindingHash = r.Text()
                });
            var aliases = r.Read7BitEncodedInt();
            if (aliases < EmptyList || aliases > MaximumCollectionItems + 1) throw new InvalidDataException();
            if (aliases != EmptyList)
                throw new IndexStoreException("INDEX_SCHEMA_UPGRADE_REQUIRED", "Retain the previous alias index and rebuild using --index <new-path>.");
            var search = r.RequiredItems(() =>
            {
                var node = lookupNodes?[r.Read7BitEncodedInt()];
                return new IndexSearchText(node?.Id ?? r.Required(), r.Text() ?? node?.Name ?? throw new InvalidDataException(),
                    r.Text() ?? node?.Signature ?? throw new InvalidDataException(), r.Required(), r.Required(), r.Required())
                { IsTest = r.ReadBoolean(), IsInterface = r.ReadBoolean(), IsPublic = r.ReadBoolean() };
            });
            var catalog = r.RequiredItems(() => new IndexReuseSymbol(r.Required(), r.Required(), r.Required(),
                r.Text(), r.Text(), r.Text(), r.Text(), r.Text()));
            var options = r.Text();
            if (!r.AtEnd) throw new InvalidDataException();
            return new(graph, [], documents, search) { Catalog = catalog, OptionsHash = options };

            HarnessLocation? Location()
            {
                if (!r.ReadBoolean()) return null;
                var source = r.Required();
                var version = r.Text();
                var hash = r.Text();
                if (rebound != null && rebound.TryGetValue(source, out var current)) hash = current;
                return new(source, version, hash, r.Span());
            }
            HarnessSymbolOccurrence? Endpoint(out string node)
            {
                var index = r.Read7BitEncodedInt();
                var occurrence = index == 0 ? null : (referenceTable ?? occurrences)[index - 1];
                node = occurrence?.LogicalSymbolId ?? r.Required();
                return occurrence;
            }
        }
        catch (Exception error) when (SnapshotDecoder.Malformed(error))
        {
            throw InvalidSnapshot("Invalid saved evidence.", error);
        }
    }
}
