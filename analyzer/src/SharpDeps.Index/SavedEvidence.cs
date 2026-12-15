namespace SharpDeps.Index;

using System.Text.Json;
using SharpDeps.Analysis.Contracts.Harness;
using SharpDeps.Analysis.Core.Identity;

internal static class SavedEvidence
{
    internal static byte[] Encode(IndexSnapshot snapshot, CancellationToken token,
        IReadOnlyList<HarnessSymbolOccurrence>? referenceTable = null, IReadOnlyList<HarnessNode>? lookupNodes = null)
        => IndexDatabase.CompressCache(Serialize(snapshot, token, referenceTable, lookupNodes).Span, quality: 3);

    internal static ReadOnlyMemory<byte> Serialize(IndexSnapshot snapshot, CancellationToken token,
        IReadOnlyList<HarnessSymbolOccurrence>? referenceTable, IReadOnlyList<HarnessNode>? lookupNodes,
        HashSet<string>? customEvidence = null, bool derivedIds = false)
    {
        using var output = new MemoryStream();
        using var w = new SnapshotEncoder(output);
        var g = snapshot.Graph;
        var workspace = Guid.ParseExact(g.WorkspaceId[3..], "N");
        var tails = lookupNodes == null && snapshot.Documents.Count != 0;
        var localKeys = tails && snapshot.Documents is [{ LocalKeys: true }];
        Dictionary<string, int>? owners = null;
        if (!tails && lookupNodes == null && g.SymbolOccurrences.Count >= 512)
        {
            var variants = g.Variants.Index().ToDictionary(pair => pair.Item.Id, pair => pair.Index + 1);
            owners = new(g.SymbolOccurrences.Count, StringComparer.Ordinal);
            foreach (var occurrence in g.SymbolOccurrences)
            {
                token.ThrowIfCancellationRequested();
                if (variants.TryGetValue(occurrence.VariantId, out var number)) owners.TryAdd(occurrence.LogicalSymbolId, number);
            }
        }
        w.Write((byte)(owners != null ? 12 : localKeys ? 11 : tails ? 10 : lookupNodes is null ? 2 : 3));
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
            if (owners == null) return;
            if (owners.TryGetValue(n.Id, out var ordinal) &&
                n.Id == DerivedSymbol(workspace, g.Variants[ordinal - 1], n.Kind, n.SymbolKind, n.Signature) && w.TryIntern(n.Id))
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
        if (g.Edges.Count != 0 || g.LegacyReferences.Count != 0)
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
            if (localKeys && e.Producer == "markdown-symbol-resolver") return;
            var derived = derivedIds && e is
                { Producer: "roslyn-operation" or "roslyn-declaration", SourceOccurrenceId: not null,
                    TargetOccurrenceId: not null, Evidence.ContentHash: not null }
                ? e.Id : EdgeId(workspace, e);
            if (!w.Present(e.Id == derived ? null : e.Id)) return;
            if (e.Evidence != null) customEvidence?.Add(e.Evidence.SourceId);
            w.Write(e.Id);
        });
        w.Items(g.LegacyReferences, l =>
        {
            w.Text(l.LegacyId); Endpoint(l.NodeId, l.OccurrenceId);
        });
        if (w.Present(g.Markdown) && g.Markdown is { } m)
        {
            w.Text(m.ComponentVersion); w.Text(m.CanonicalSourceHash); w.Text(m.ParserVersion);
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
                if (tails) w.Write(s.WasAppendable);
            });
            w.Items(d.Diagnostics, w.Text);
            if (tails)
            {
                w.Write7BitEncodedInt((d.TailStart ?? -1) + 1);
                w.Items(d.BindingNames, w.Text);
                w.Text(d.BindingHash);
                w.Write7BitEncodedInt((d.MentionCount ?? -1) + 1);
                w.Write7BitEncodedInt((d.HeadingStart ?? -1) + 1);
                w.Items(d.Paragraphs, p =>
                {
                    w.Write7BitEncodedInt(p.Section);
                    w.Write7BitEncodedInt(p.Start);
                    w.Write7BitEncodedInt(p.Length);
                    w.Write7BitEncodedInt(p.Offset);
                    w.Write7BitEncodedInt(p.BodyStart);
                    w.Write7BitEncodedInt(p.BodyEnd);
                });
            }
        });
        w.Items(snapshot.Aliases, a =>
        {
            w.Text(a.Kind); w.Text(a.OldId); w.Text(a.NewId); w.Text(a.Reason); w.Write7BitEncodedInt((int)a.Certainty);
        });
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

    private static string? DerivedSymbol(Guid workspace, HarnessVariant variant, HarnessNodeKind kind, string? symbolKind, string? signature)
    {
        var seed = kind switch
        {
            HarnessNodeKind.Type => "type",
            HarnessNodeKind.Namespace => "namespace",
            HarnessNodeKind.Member => symbolKind,
            _ => null
        };
        return string.IsNullOrWhiteSpace(seed) || seed.Length > 128 || variant.ProjectId.Length != 68 ||
            string.IsNullOrWhiteSpace(signature) || signature.Length > IndexSnapshotValidator.MaximumSearchFieldUtf16 ? null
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
        IReadOnlyList<HarnessNode>? lookupNodes = null, string? partitionKey = null, bool documentPart = false)
    {
        try
        {
            var data = IndexDatabase.Expand(bytes, 1L << 30);
            if (partitionKey != null && RelationChunk.KeyFor(data) != partitionKey) throw new InvalidDataException();
            if (data.Length > 0 && data[0] == '{')
                return JsonSerializer.Deserialize<IndexSnapshot>(data, IndexStage.Json) ?? throw new InvalidDataException();
            using var input = new MemoryStream(data);
            using var r = new SnapshotDecoder(input, token);
            var format = r.ReadByte();
            var localKeys = format is 9 or 11 && documentPart;
            if (lookupNodes is null ? !localKeys && format is not (2 or 4 or 5 or 6 or 7 or 8 or 10 or 12) : format != 3)
                throw new InvalidDataException();
            var id = r.Required();
            var workspace = Guid.ParseExact(id[3..], "N");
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
                if (node == null)
                {
                    var ordinal = r.Read7BitEncodedInt();
                    if (ordinal == 0) node = r.Required();
                    else
                    {
                        node = DerivedSymbol(workspace, variants[ordinal - 1], kind, symbolKind, signature)
                            ?? throw new InvalidDataException();
                        r.Intern(node);
                    }
                }
                return new HarnessNode(node, kind, name, parent, location, signature, symbolKind, outline);
            });
            var occurrences = r.RequiredItems(() =>
            {
                var symbol = r.Required();
                var variant = r.Required();
                return new HarnessSymbolOccurrence(HarnessIdentity.SymbolOccurrenceId(workspace, symbol, variant),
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
                if (localKeys && edge.Producer == "markdown-symbol-resolver") return edge;
                return edge with { Id = r.ReadBoolean() ? r.ReadString() : EdgeId(workspace, edge) ?? throw new InvalidDataException() };
            });
            var legacy = r.RequiredItems(() =>
            {
                var key = r.Required();
                var occurrence = Endpoint(out var node);
                return new HarnessLegacyReference(2, key, node, occurrence?.Id);
            });
            var markdown = r.ReadBoolean() ? new HarnessMarkdownIdentity(r.Required(), r.Required(), r.Required(),
                r.Required(), r.Required(), r.Required()) : null;
            var diagnostics = r.Items(() => new HarnessGraphDiagnostic(r.Required(), r.Read7BitEncodedInt()));
            var graph = new HarnessGraphEnvelope(HarnessGraphContract.Format, HarnessGraphContract.SchemaVersion,
                HarnessGraphContract.IdentityVersion, id, snapshot, generation, coverage, variants, nodes, occurrences,
                edges, legacy, markdown, diagnostics);
            var documents = r.RequiredItems(() => new IndexDocumentIdentity(new Guid(r.ReadBytes(16)), r.Required(),
                r.Text(), r.Required(), r.Required(), r.Required(), r.Required(), r.Required(), r.Required(),
                r.RequiredItems(() => new IndexSectionIdentity(r.Required(), r.Required(), r.Text(), r.Text())
                {
                    WasAppendable = format >= 10 && r.ReadBoolean()
                }))
                {
                    Diagnostics = r.RequiredItems(r.Required),
                    LocalKeys = localKeys,
                    TailStart = format >= 4 && r.Read7BitEncodedInt() is > 0 and var tail ? tail - 1 : null,
                    BindingNames = format >= 5 ? r.Items(r.Required) : null,
                    BindingHash = format >= 5 ? r.Text() : null,
                    MentionCount = format >= 6 && r.Read7BitEncodedInt() is > 0 and var count ? count - 1 : null,
                    HeadingStart = format >= 8 && r.Read7BitEncodedInt() is > 0 and var heading ? heading - 1 : null,
                    Paragraphs = format >= 7 ? r.Items(() => new ParagraphProof(r.Read7BitEncodedInt(), r.Read7BitEncodedInt(),
                        r.Read7BitEncodedInt(), r.Read7BitEncodedInt(), r.Read7BitEncodedInt(), r.Read7BitEncodedInt())) : null
                });
            var aliases = r.RequiredItems(() => new IndexAlias(r.Required(), r.Required(), r.Required(),
                r.Required(), (HarnessCertainty)r.Read7BitEncodedInt()));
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
            if (input.Position != input.Length) throw new InvalidDataException();
            return new(graph, [], documents, aliases, search) { Catalog = catalog, OptionsHash = options };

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
        catch (Exception error) when (error is ArgumentException or InvalidDataException or IOException or OverflowException
            or IndexOutOfRangeException or FormatException or JsonException)
        {
            throw new IndexStoreException("INDEX_INVALID_SNAPSHOT", "Invalid saved evidence.", error);
        }
    }
}
