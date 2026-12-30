namespace SharpDeps.Analysis.Markdown;

using System.Globalization;
using SharpDeps.Analysis.Core.Identity;

/// <summary>Supplied text -> shared immutable facts -> harness graph. No link traversal, rendering or code execution.</summary>
public sealed class LithoSharpMarkdownAdapter
{
    public MarkdownGraphProjection Analyze(MarkdownGraphRequest request, bool isTrusted, CancellationToken cancellationToken = default)
    {
        var options = ValidateRequest(request, isTrusted, cancellationToken);
        var tokens = CopyTokens(request);
        var prepared = PrepareCore(request, options, cancellationToken);
        return ProjectCore(request, prepared, tokens, cancellationToken);
    }

    public MarkdownPreparedInput Prepare(MarkdownGraphRequest request, bool isTrusted, CancellationToken cancellationToken = default)
    {
        var options = ValidateRequest(request, isTrusted, cancellationToken);
        return PrepareCore(request, options, cancellationToken);
    }

    public MarkdownGraphProjection Project(MarkdownGraphRequest request, MarkdownPreparedInput prepared, bool isTrusted,
        CancellationToken cancellationToken = default)
    {
        var options = ValidateRequest(request, isTrusted, cancellationToken);
        ArgumentNullException.ThrowIfNull(prepared);
        if (!prepared.Matches(request, options))
            throw new ArgumentException("Prepared Markdown must match the requested source and options.", nameof(request));
        return ProjectCore(request, prepared, CopyTokens(request), cancellationToken);
    }

    internal static MarkdownParseOptions ValidateRequest(MarkdownGraphRequest request, bool isTrusted, CancellationToken cancellationToken)
    {
        if (!HarnessTrustPolicy.Allows(HarnessOperation.Index, isTrusted))
            throw new UnauthorizedAccessException("Markdown indexing requires a trusted workspace.");
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrWhiteSpace(request.SnapshotId);
        if (request.Generation < 0)
            throw new ArgumentOutOfRangeException(nameof(request.Generation));
        _ = HarnessIdentity.WorkspaceId(request.WorkspaceUuid);
        _ = HarnessIdentity.DocumentId(request.WorkspaceUuid, request.DocumentUuid);
        if (request.ExpectedParserVersion != MarkdownRuntimePin.ParserVersion)
            throw new InvalidOperationException("The requested Markdown parser version does not match Syntamark.");
        var options = request.Options ?? MarkdownRuntimePin.Options;
        if (options.ProfileId != MarkdownRuntimePin.ProfileId)
            throw new ArgumentException("Markdown indexing requires the Documentation profile.");
        return options;
    }

    private static Dictionary<string, string> CopyTokens(MarkdownGraphRequest request)
        => request.SectionTokens is null
            ? new Dictionary<string, string>(StringComparer.Ordinal)
            : request.SectionTokens.ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal);

    internal static MarkdownPreparedInput PrepareCore(MarkdownGraphRequest request, MarkdownParseOptions options,
        CancellationToken cancellationToken)
    {
        if (options.InputKind == MarkdownInputKind.Document && request.RawText.Length <= options.MaxInputUtf16
            && (options.Features & (MarkdownFeatures.FrontMatter | MarkdownFeatures.Footnotes))
                == (MarkdownFeatures.FrontMatter | MarkdownFeatures.Footnotes)
            && request.RawText.AsSpan().TrimStart('\uFEFF').StartsWith("---")
            && request.RawText.Contains("[^", StringComparison.Ordinal))
            options = WithSourceLabels(request, options, cancellationToken);
        var facts = MarkdownParser.Analyze(request.RawText, MarkdownAnalysisParts.AllFacts, request.ScopeId,
            request.SourceId, request.SourceVersion, options, cancellationToken).Document;
        var (attributes, ignored) = Metadata(facts.FrontMatter);
        cancellationToken.ThrowIfCancellationRequested();
        return new(request, options, facts, attributes, ignored);
    }

    private static MarkdownParseOptions WithSourceLabels(MarkdownGraphRequest request, MarkdownParseOptions options,
        CancellationToken token)
    {
        if (MarkdownParser.ScanFrontMatter(request.RawText, options, token).YamlSpan is { } span)
        {
            var yaml = request.RawText.AsSpan(span.Start, span.Length);
            if (!yaml.Contains("sources", StringComparison.Ordinal) && !yaml.Contains('\\')) return options;
        }
        var header = MarkdownParser.Analyze(request.RawText, MarkdownAnalysisParts.FrontMatter, request.ScopeId,
            request.SourceId, request.SourceVersion, options, token).FrontMatter;
        if (header is not { State: MarkdownFrontMatterState.Parsed, Root: { } root } ||
            root.Entries.FirstOrDefault(e => e.Key.Value == "sources")?.Value is not { Kind: MarkdownYamlKind.Sequence } sources)
            return options;
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var source in sources.Children)
        {
            token.ThrowIfCancellationRequested();
            foreach (var entry in source.Entries)
            {
                if (entry.Key.Value != "id") continue;
                if (entry.Value is { Kind: MarkdownYamlKind.Scalar, ScalarKind: YamlScalarKind.String, Value: { } label }
                    && !string.IsNullOrWhiteSpace(label))
                    counts[label] = counts.GetValueOrDefault(label) + 1;
                break;
            }
        }
        List<string>? labels = null;
        foreach (var (label, count) in counts)
            if (count == 1) (labels ??= []).Add(label);
        if (labels == null) return options;
        if (options.ExternalFootnoteLabels is { } existing) labels.AddRange(existing);
        return new MarkdownParseOptions(options.InputKind, options.FrontMatterRecovery, options.MaxInputUtf16,
            options.MaxOutputItems, options.MaxNestingDepth, options.MaxScanUnits, options.ProfileId,
            options.OptionsSchemaVersion, options.Features)
        {
            ExternalFootnoteLabels = labels
        };
    }

    private static MarkdownGraphProjection ProjectCore(MarkdownGraphRequest request, MarkdownPreparedInput prepared,
        Dictionary<string, string> tokens, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var workspaceId = HarnessIdentity.WorkspaceId(request.WorkspaceUuid);
        var documentId = HarnessIdentity.DocumentId(request.WorkspaceUuid, request.DocumentUuid);
        var facts = prepared.Facts;
        if (tokens.Count > 0 && (facts.TextHash is null || request.SectionIdentityTextHash != facts.TextHash))
            throw new ArgumentException("Section identity bindings must match this parsed raw TextHash.");
        var sectionsByKey = facts.Sections.ToDictionary(s => s.LocalKey, StringComparer.Ordinal);
        if (tokens.Keys.Any(k => !sectionsByKey.ContainsKey(k)))
            throw new ArgumentException("Section identity bindings contain a key absent from these facts.");

        var nodes = new List<HarnessNode>();
        var edges = new List<HarnessEdge>();
        var sections = new List<MarkdownSectionBinding>();
        var links = new List<MarkdownLinkBinding>();
        var fences = new List<MarkdownFenceBinding>();
        var search = new List<MarkdownSearchField>();
        var reasons = new List<string>();
        var attributes = prepared.Attributes;
        var ignored = prepared.IgnoredMetadataKeys;
        var title = attributes.FirstOrDefault(a => a.Key == "title" && a.Source.Kind == MarkdownYamlKind.Scalar)?.Source.Value
            ?? facts.Headings.FirstOrDefault()?.Text.Text ?? request.SourceId;
        nodes.Add(new(workspaceId, HarnessNodeKind.Workspace, "workspace", null, null));
        nodes.Add(new(documentId, HarnessNodeKind.Document, title, workspaceId, Location(new SourceSpan(0, request.RawText.Length))));
        AddEdge(workspaceId, documentId, "contains", new SourceSpan(0, request.RawText.Length), HarnessCertainty.Resolved);

        var headingByKey = facts.Headings.ToDictionary(h => h.LocalKey, StringComparer.Ordinal);
        var sectionIds = new Dictionary<string, string>(StringComparer.Ordinal);
        var seenIds = new HashSet<string>(StringComparer.Ordinal) { workspaceId, documentId };
        foreach (var section in facts.Sections)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var durable = tokens.TryGetValue(section.LocalKey, out var token);
            var id = durable ? HarnessIdentity.SectionId(request.WorkspaceUuid, documentId, token!)
                : LocalId("section", section.LocalKey);
            if (!seenIds.Add(id)) throw new ArgumentException("Section bindings map distinct sections to the same identity.");
            sectionIds.Add(section.LocalKey, id);
            var heading = section.HeadingLocalKey is null ? null : headingByKey.GetValueOrDefault(section.HeadingLocalKey);
            sections.Add(new(id, durable, section, heading));
            if (!durable) reasons.Add("section-identity-pending");
            if (heading is not null) search.Add(new(id, "heading", heading.Text));
        }
        foreach (var binding in sections)
        {
            var parent = binding.Source.ParentLocalKey is null ? documentId
                : sectionIds.GetValueOrDefault(binding.Source.ParentLocalKey);
            if (parent is null) reasons.Add("section-parent-unavailable");
            nodes.Add(new(binding.NodeId, HarnessNodeKind.Section, binding.Heading?.Text.Text ?? "preamble",
                parent, Location(binding.Source.SubtreeSpan), Anchor: binding.Heading?.Slug));
            if (parent is not null) AddEdge(parent, binding.NodeId, "contains", binding.Source.SubtreeSpan,
                binding.Source.SubtreeSpan is null ? HarnessCertainty.Unresolved : HarnessCertainty.Resolved);
        }
        if (facts.FrontMatter.State != MarkdownFrontMatterState.Absent)
        {
            var id = LocalId("frontmatter", "0");
            nodes.Add(new(id, HarnessNodeKind.FrontMatter, facts.FrontMatter.State.ToString(), documentId, Location(facts.FrontMatter.YamlSpan)));
            AddEdge(documentId, id, "contains", facts.FrontMatter.YamlSpan,
                facts.FrontMatter.YamlSpan is null ? HarnessCertainty.Unresolved : HarnessCertainty.Resolved);
            foreach (var attribute in attributes.Where(a => a.Key is "title" or "tags"))
                AddMetadataSearch(attribute.Key, attribute.Source);
        }
        for (var i = 0; i < facts.Links.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var source = facts.Links[i];
            if (source.Resolution == MarkdownLinkResolution.UnresolvedReference
                && !request.RawText.AsSpan(source.RawSpan.Start, source.RawSpan.Length).Contains("][", StringComparison.Ordinal))
                continue;
            var id = LocalId("link-target", i.ToString(CultureInfo.InvariantCulture));
            var owner = sectionIds.GetValueOrDefault(source.SectionLocalKey, documentId);
            nodes.Add(new(id, HarnessNodeKind.LinkTarget, source.Target ?? source.ReferenceLabel ?? "unresolved",
                null, Location(source.TargetRawSpan)));
            // ResolvedReference means only Markdown definition resolution, never a resolved file/symbol target.
            var certainty = source.Target switch
            {
                null => HarnessCertainty.Unresolved,
                { Length: > 1 } target when target[0] == '#' => facts.ResolveAnchor(target) != null
                    ? HarnessCertainty.Resolved : HarnessCertainty.Unresolved,
                _ => HarnessCertainty.Candidate
            };
            var edgeId = AddEdge(owner, id, "markdown-link", source.RawSpan, certainty);
            links.Add(new(id, edgeId, owner, source));
            search.Add(new(owner, "link-label", source.Label));
            if (certainty != HarnessCertainty.Resolved)
                reasons.Add(source.Target is null ? "reference-target-unresolved" : certainty == HarnessCertainty.Unresolved
                    ? "missing-heading" : "link-target-resolution-pending");
        }
        for (var i = 0; i < facts.Fences.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var source = facts.Fences[i];
            var id = LocalId("code-fence", i.ToString(CultureInfo.InvariantCulture));
            var owner = sectionIds.GetValueOrDefault(source.SectionLocalKey, documentId);
            var rawHash = MarkdownIdentityMatcher.Hash(request.RawText.AsSpan(source.ContentSpan.Start, source.ContentSpan.Length));
            nodes.Add(new(id, HarnessNodeKind.CodeFence, source.Info ?? "plain", owner, Location(source.RawSpan)));
            AddEdge(owner, id, "contains", source.RawSpan, HarnessCertainty.Resolved);
            fences.Add(new(id, owner, rawHash, source));
            search.Add(new(id, "code-fence", source.Content));
        }
        foreach (var region in facts.TextRegions.Where(r => r.Kind is "paragraph" or "tableCell"))
        {
            cancellationToken.ThrowIfCancellationRequested();
            search.Add(new(sectionIds.GetValueOrDefault(region.SectionLocalKey, documentId), region.Kind, region.Content));
        }
        if (facts.Status != MarkdownParseStatus.Complete) reasons.Add("parser-" + facts.Status.ToString().ToLowerInvariant());
        if (facts.Coverage.RawPositions != MarkdownCoverageState.Complete) reasons.Add("raw-positions-incomplete");
        if (facts.Coverage.DecodedMapping != MarkdownCoverageState.Complete) reasons.Add("decoded-mapping-incomplete");
        foreach (var diagnostic in facts.Diagnostics) reasons.Add("parser-diagnostic." + diagnostic.Id);
        var coverage = facts.Status == MarkdownParseStatus.Failed ? HarnessCoverage.Failed
            : facts.Status != MarkdownParseStatus.Complete || facts.Coverage.RawPositions != MarkdownCoverageState.Complete
                || facts.Coverage.DecodedMapping != MarkdownCoverageState.Complete || reasons.Count > 0
                ? HarnessCoverage.Partial : HarnessCoverage.CompleteWithinScope;
        var graph = new HarnessGraphEnvelope(HarnessGraphContract.Format, HarnessGraphContract.SchemaVersion,
            HarnessGraphContract.IdentityVersion, workspaceId, request.SnapshotId, request.Generation, coverage,
            Array.Empty<HarnessVariant>(), Freeze(nodes), Array.Empty<HarnessSymbolOccurrence>(), Freeze(edges),
            new(facts.ParserVersion, facts.ContractVersion, facts.ProfileId, facts.OptionsHash));
        HarnessGraphContract.ValidateHeader(graph);
        cancellationToken.ThrowIfCancellationRequested();
        return new(graph, facts, Freeze(sections), Freeze(links), Freeze(fences), attributes, ignored,
            Freeze(search), Freeze(reasons.Distinct(StringComparer.Ordinal)));

        HarnessLocation Location(SourceSpan? span) => new(facts.SourceId, facts.SourceVersion, facts.TextHash,
            span is { } known ? new HarnessRawSpan(known.Start, known.Length) : null);
        string AddEdge(string from, string to, string kind, SourceSpan? evidence, HarnessCertainty certainty)
        {
            var id = LocalId("edge", edges.Count.ToString(CultureInfo.InvariantCulture));
            edges.Add(new(id, from, to, null, null, null, kind, certainty, "sharpdeps-markdown/1", Location(evidence)));
            return id;
        }
        string LocalId(string kind, string key) => MarkdownIdentity.OccurrenceId(documentId, request.ScopeId, request.SourceId,
            request.SourceVersion, facts.TextHash, facts.ParserVersion, facts.OptionsHash, kind, key);
        void AddMetadataSearch(string key, YamlNode value)
        {
            if (value.Kind == MarkdownYamlKind.Scalar) search.Add(new(documentId, "metadata:" + key, value.Projection));
            else if (key == "tags" && value.Kind == MarkdownYamlKind.Sequence)
                foreach (var item in value.Children.Where(c => c.Kind == MarkdownYamlKind.Scalar))
                    search.Add(new(documentId, "metadata:tags", item.Projection));
        }
    }

    private static (List<MarkdownMetadataValue> Values, List<string> Ignored) Metadata(MarkdownFrontMatter frontMatter)
    {
        var values = new List<MarkdownMetadataValue>();
        var ignored = new List<string>();
        // Native YAML retains invalid syntax for inspection; only parsed metadata can drive graph meaning.
        var root = frontMatter.State == MarkdownFrontMatterState.Parsed ? frontMatter.Root : null;
        if (root?.Kind != MarkdownYamlKind.Mapping) return (values, ignored);
        foreach (var (key, value) in Entries(root))
        {
            if (key is "title" or "tags") values.Add(new(key, value));
            else if (key == "sharpdeps" && value.Kind == MarkdownYamlKind.Mapping)
                foreach (var (nested, child) in Entries(value))
                    if (nested is "id" or "symbols") values.Add(new("sharpdeps." + nested, child));
                    else ignored.Add("sharpdeps." + nested);
            else ignored.Add(key);
        }
        return (values, ignored);

        static IEnumerable<(string Key, YamlNode Value)> Entries(YamlNode mapping)
        {
            foreach (var entry in mapping.Entries)
                if (entry.Key.Value is { } key)
                    yield return (key, entry.Value);
        }
    }

    private static IReadOnlyList<T> Freeze<T>(IEnumerable<T> values) => Array.AsReadOnly(values.ToArray());
}
