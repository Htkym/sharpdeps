namespace SharpDeps.Analysis.Markdown;

using System.Collections.ObjectModel;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using SharpDeps.Analysis.Core.Identity;

/// <summary>The trusted owner supplies aliases from actual nodes/occurrences in Graph; no files are opened.</summary>
public sealed record MarkdownSymbolCandidate(string NodeId, string FullName, string ShortName,
    string? DocumentationId = null, string? Project = null, string? Namespace = null, string? VariantId = null,
    string? SourceId = null)
{
    public override int GetHashCode() => NodeId?.GetHashCode(StringComparison.Ordinal) ?? 0;
}

public sealed record MarkdownSymbolCatalog(HarnessGraphEnvelope Graph, IReadOnlyList<MarkdownSymbolCandidate> Symbols,
    IReadOnlyDictionary<string, string>? CodeFileAliases = null);
public sealed record MarkdownSymbolScope(string? Project = null, string? Namespace = null, string? VariantId = null);
public enum MarkdownMentionOrigin { ExplicitMetadata, CodeFileLink, CodeFence, BodyText, InlineCode }

public sealed record MarkdownSymbolMention(string Id, string OwnerNodeId, string Token, string Selector,
    string Relation, MarkdownMentionOrigin Origin, MarkdownSymbolScope Scope, HarnessLocation Location,
    IReadOnlyList<HarnessRawSpan> RawFragments, MarkdownMappingPrecision Precision, string? Snippet,
    HarnessCertainty Certainty, string? TargetNodeId, IReadOnlyList<string> CandidateNodeIds, string? Reason);

/// <summary>Complete must mean old/new selectors, targets and scopes are all known. Otherwise every mention is revisited.</summary>
public sealed record MarkdownSymbolChanges(IReadOnlyList<string>? Tokens = null,
    IReadOnlyList<string>? TargetNodeIds = null, IReadOnlyList<string>? ScopeKeys = null, bool Complete = false);

public sealed class MarkdownSymbolResolution
{
    internal MarkdownSymbolResolution(string workspaceId, string documentId, HarnessLocation documentLocation, string snapshotId, long generation,
        HarnessCoverage catalogCoverage, IReadOnlyList<MarkdownSymbolMention> mentions, IReadOnlyList<string> reasons)
    {
        WorkspaceId = workspaceId; DocumentId = documentId; DocumentLocation = documentLocation;
        SnapshotId = snapshotId; Generation = generation;
        CatalogCoverage = catalogCoverage;
        Mentions = mentions; Reasons = reasons;
    }
    public string WorkspaceId { get; }
    public string DocumentId { get; }
    public HarnessLocation DocumentLocation { get; }
    public string SnapshotId { get; }
    public long Generation { get; }
    public HarnessCoverage CatalogCoverage { get; }
    public IReadOnlyList<MarkdownSymbolMention> Mentions { get; }
    public IReadOnlyList<string> Reasons { get; }
    public IReadOnlyDictionary<string, IReadOnlyList<string>> TokenIndex => LazyInitializer.EnsureInitialized(ref field,
        () => Index(Mentions.SelectMany(m => new[] { m.Token, MarkdownSymbolResolver.Unqualify(m.Token) }.Select(t => (t, m.Id)))));
    public IReadOnlyDictionary<string, IReadOnlyList<string>> TargetIndex => LazyInitializer.EnsureInitialized(ref field,
        () => Index(Mentions.SelectMany(m => m.CandidateNodeIds.Select(t => (t, m.Id)))));
    public IReadOnlyDictionary<string, IReadOnlyList<string>> ScopeIndex => LazyInitializer.EnsureInitialized(ref field,
        () => Index(Mentions.Select(m => (MarkdownSymbolResolver.ScopeKey(m.Scope), m.Id))));

    private static IReadOnlyDictionary<string, IReadOnlyList<string>> Index(IEnumerable<(string Key, string Id)> entries)
        => new ReadOnlyDictionary<string, IReadOnlyList<string>>(entries.GroupBy(e => e.Key, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<string>)Array.AsReadOnly(g.Select(e => e.Id)
                .Distinct(StringComparer.Ordinal).ToArray()), StringComparer.Ordinal));
}

/// <summary>Pure mention binding over shared parser facts. A code example never becomes a calls/conforms edge.</summary>
public static partial class MarkdownSymbolResolver
{
    private const string BodyReferenceReason = "body-symbol-heuristic: a name in prose does not establish a symbol binding";
    private const string CatalogIncomplete = "catalog-incomplete";
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    // Lexes names in already decoded shared projections; it does not parse Markdown or C#.
    [GeneratedRegex(@"(?:global::)?[A-Za-z_][A-Za-z0-9_]*(?:\.[A-Za-z_][A-Za-z0-9_]*)*",
        RegexOptions.CultureInvariant, 1000)]
    private static partial Regex Names { get; }

    public static MarkdownSymbolResolution Resolve(MarkdownGraphProjection projection, string rawText,
        MarkdownSymbolCatalog catalog, MarkdownSymbolScope? scope = null, CancellationToken cancellationToken = default)
        => ResolveCore(projection, rawText, catalog, scope, cancellationToken);

    public static MarkdownSymbolResolution ResolvePrepared(MarkdownGraphProjection projection, MarkdownPreparedInput prepared,
        MarkdownSymbolCatalog catalog, MarkdownSymbolScope? scope = null, CancellationToken cancellationToken = default)
        => ResolvePrepared(projection, prepared, catalog, null, scope, cancellationToken);

    internal static HashSet<string> LookupNames(MarkdownPreparedInput input, CancellationToken token)
    {
        var facts = input.Facts;
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var text in facts.TextRegions.Select(r => r.Content.Text)
            .Concat(facts.Headings.Select(h => h.Text.Text)).Concat(facts.Fences.Select(f => f.Content.Text))
            .Concat(facts.CodeSpans.Select(c => c.Code)))
        {
            if (text == null) continue;
            foreach (Match match in Names.Matches(text))
            {
                token.ThrowIfCancellationRequested();
                keys.Add(Unqualify(match.Value));
            }
        }
        foreach (var attribute in input.Attributes.Where(a => a.Key == "sharpdeps.symbols"))
            Collect(attribute.Source);
        return keys;

        void Collect(YamlNode node)
        {
            token.ThrowIfCancellationRequested();
            if (node.Kind == MarkdownYamlKind.Sequence)
            {
                foreach (var child in node.Children) Collect(child);
                return;
            }
            if (node.Kind != MarkdownYamlKind.Scalar)
            {
                var (values, selector) = Selection(node);
                if (selector == null) return;
                node = values[selector];
            }
            if (node.Value is { Length: > 0 } key) keys.Add(Unqualify(key));
        }
    }

    internal static string Unqualify(string key) => key.StartsWith("global::", StringComparison.Ordinal) ? key[8..] : key;

    private static (Dictionary<string, YamlNode> Values, string? Selector) Selection(YamlNode node)
    {
        var values = new Dictionary<string, YamlNode>(StringComparer.Ordinal);
        foreach (var entry in node.Entries)
            if (entry.Key.Value is { } key && !values.TryAdd(key, entry.Value))
                throw new ArgumentException("Shared YAML facts must not contain duplicate mapping keys.");
        return (values, new[] { "symbolId", "documentationId", "fullName", "name" }.FirstOrDefault(values.ContainsKey));
    }

    internal sealed class CatalogIndex(HarnessGraphEnvelope graph, IReadOnlyList<MarkdownSymbolCandidate> symbols,
        CancellationToken token, HashSet<string>? keys = null)
    {
        private readonly HashSet<string?> sources = ValidateCatalog(new(graph, symbols), graph.WorkspaceId, token);
        internal ILookup<string, MarkdownSymbolCandidate> Names { get; } = IndexNames(symbols, token, keys);

        internal void Check(MarkdownSymbolCatalog catalog, string workspaceId, CancellationToken cancellation)
        {
            if (!ReferenceEquals(graph, catalog.Graph) || !ReferenceEquals(symbols, catalog.Symbols)
                || graph.WorkspaceId != workspaceId) throw new ArgumentException("Mismatched Markdown catalog.");
            ValidateAliases(catalog, sources, cancellation);
        }
    }

    internal static MarkdownSymbolResolution ResolvePrepared(MarkdownGraphProjection projection, MarkdownPreparedInput prepared,
        MarkdownSymbolCatalog catalog, CatalogIndex? names, MarkdownSymbolScope? scope,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(projection);
        ArgumentNullException.ThrowIfNull(prepared);
        cancellationToken.ThrowIfCancellationRequested();
        if (!ReferenceEquals(projection.Facts, prepared.Facts)
            || projection.Graph?.WorkspaceId != HarnessIdentity.WorkspaceId(prepared.WorkspaceUuid))
            throw new ArgumentException("Projection facts and workspace must belong to this prepared input.");
        return ResolveCore(projection, prepared.RawText, catalog, scope, cancellationToken, names);
    }

    private static MarkdownSymbolResolution ResolveCore(MarkdownGraphProjection projection, string rawText,
        MarkdownSymbolCatalog catalog, MarkdownSymbolScope? scope,
        CancellationToken cancellationToken, CatalogIndex? index = null)
    {
        ArgumentNullException.ThrowIfNull(projection);
        ArgumentNullException.ThrowIfNull(rawText);
        cancellationToken.ThrowIfCancellationRequested();
        HarnessGraphContract.ValidateHeader(projection.Graph);
        var document = projection.Graph.Nodes.Single(n => n.Kind == HarnessNodeKind.Document);
        var facts = projection.Facts;
        MarkdownRuntimePin.RequireFacts(facts);
        if (projection.Graph.Markdown is not { } identity || identity.ParserVersion != facts.ParserVersion
            || identity.ContractVersion != facts.ContractVersion || identity.ProfileId != facts.ProfileId
            || identity.OptionsHash != facts.OptionsHash)
            throw new ArgumentException("Graph parser/profile/options identity must match the shared facts.");
        var hash = Convert.ToHexStringLower(SHA256.HashData(StrictUtf8.GetBytes(rawText)));
        if (facts.TextHash != hash || document.Location is not { } location || location.SourceId != facts.SourceId
            || location.SourceVersion != facts.SourceVersion || location.ContentHash != hash
            || location.RawSpan != new HarnessRawSpan(0, rawText.Length))
            throw new ArgumentException("Raw source and graph binding must match the parser source/version/TextHash.");
        if (index == null) ValidateCatalog(catalog, projection.Graph.WorkspaceId, cancellationToken);
        else index.Check(catalog, projection.Graph.WorkspaceId, cancellationToken);
        var sections = projection.Sections.ToDictionary(s => s.Source.LocalKey, s => s.NodeId, StringComparer.Ordinal);
        string Owner(string key) => sections.GetValueOrDefault(key, document.Id);
        var names = index?.Names ?? IndexNames(catalog.Symbols, cancellationToken);
        scope ??= new MarkdownSymbolScope();
        var mentions = new List<MarkdownSymbolMention>();
        var reasons = new List<string>();
        var codeIndex = 0;
        foreach (var attribute in projection.Attributes.Where(a => a.Key == "sharpdeps.symbols"))
            AddMetadata(attribute.Source);
        // Definitions provide targets for ReferenceUse facts; they are not a second document mention.
        foreach (var link in projection.Links.Where(l => !l.Source.Image && l.Source.Target is not null
            && l.Source.Kind != MarkdownLinkKind.ReferenceDefinition))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var fragments = link.Source.TargetRawSpan is { } span ? new[] { new HarnessRawSpan(span.Start, span.Length) }
                : Array.Empty<HarnessRawSpan>();
            AddEvidence(link.Source.Target!, "sourceId", link.OwnerNodeId, MarkdownMentionOrigin.CodeFileLink,
                scope, fragments, fragments.Length == 0 ? MarkdownMappingPrecision.Unknown : MarkdownMappingPrecision.CoveringTokens);
        }
        foreach (var fence in projection.Fences)
            if (fence.Source.Info?.Split(' ', 2)[0].ToLowerInvariant() is "csharp" or "cs" or "c#")
                AddText(fence.Source.Content, fence.NodeId, MarkdownMentionOrigin.CodeFence);
        var prose = facts.TextRegions.Where(r => r.Kind is "paragraph" or "tableCell")
            .Select(r => (r.Content, r.SectionLocalKey, Start: r.RawSpan?.Start ?? int.MaxValue))
            .Concat(facts.Headings.Select(h => (Content: h.Text, h.SectionLocalKey, Start: h.RawSpan.Start)));
        foreach (var region in prose.OrderBy(r => r.Start))
            AddText(region.Content, Owner(region.SectionLocalKey), MarkdownMentionOrigin.BodyText);
        while (codeIndex < facts.CodeSpans.Count)
            AddCode(facts.CodeSpans[codeIndex++]);
        cancellationToken.ThrowIfCancellationRequested();
        if (mentions.Any(m => m.Origin == MarkdownMentionOrigin.BodyText))
            reasons.Add(BodyReferenceReason);
        if (mentions.Any(m => m.Origin == MarkdownMentionOrigin.InlineCode))
            reasons.Add("inline-code-symbol-heuristic: a code span does not establish a symbol binding");
        if (facts.FrontMatter.State is MarkdownFrontMatterState.Invalid or MarkdownFrontMatterState.Unterminated or MarkdownFrontMatterState.Unknown)
            reasons.Add("front-matter-not-usable: no explicit symbol mapping was inferred from invalid/unknown YAML");
        if (catalog.Graph.Coverage != HarnessCoverage.CompleteWithinScope) reasons.Add(CatalogIncomplete);
        var result = new MarkdownSymbolResolution(projection.Graph.WorkspaceId, document.Id,
            projection.Graph.Nodes.Single(n => n.Id == document.Id).Location!,
            projection.Graph.SnapshotId, projection.Graph.Generation, catalog.Graph.Coverage,
            mentions.AsReadOnly(), reasons.AsReadOnly());
        cancellationToken.ThrowIfCancellationRequested();
        return result;

        void AddMetadata(YamlNode node)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (node.Kind == MarkdownYamlKind.Sequence)
            {
                foreach (var child in node.Children) AddMetadata(child);
                return;
            }
            if (node.Kind == MarkdownYamlKind.Scalar)
            {
                if (!string.IsNullOrWhiteSpace(node.Value))
                    Add(node.Value!, "auto", node.Projection, new SourceSpan(0, node.Value!.Length),
                        document.Id, MarkdownMentionOrigin.ExplicitMetadata, scope);
                return;
            }
            var (values, selector) = Selection(node);
            if (selector is null || values[selector].Value is not { Length: > 0 } token)
            {
                reasons.Add("unsupported-symbol-mapping: a scalar symbolId/documentationId/fullName/name selector is required");
                return;
            }
            var source = values[selector];
            if (new[] { "project", "namespace", "variant" }.Any(key => values.TryGetValue(key, out var value)
                && (value.Kind != MarkdownYamlKind.Scalar || string.IsNullOrWhiteSpace(value.Value))))
            {
                reasons.Add("unsupported-symbol-scope: scope filters must be non-empty scalars");
                return;
            }
            var selectedScope = new MarkdownSymbolScope(Value("project") ?? scope.Project,
                Value("namespace") ?? scope.Namespace, Value("variant") ?? scope.VariantId);
            Add(token, selector, source.Projection, new SourceSpan(0, token.Length),
                document.Id, MarkdownMentionOrigin.ExplicitMetadata, selectedScope);
            string? Value(string key) => values.TryGetValue(key, out var value) ? value.Value : null;
        }

        void AddText(MarkdownTextProjection text, string owner, MarkdownMentionOrigin origin)
        {
            if (text.Text is not { } decoded) return;
            foreach (Match match in Names.Matches(decoded))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var key = Unqualify(match.Value);
                if (!names.Contains(key)) continue;
                Add(match.Value, "auto", text, new SourceSpan(match.Index, match.Length), owner, origin, scope);
            }
        }

        void Add(string token, string selector, MarkdownTextProjection text, SourceSpan decodedSpan,
            string owner, MarkdownMentionOrigin origin, MarkdownSymbolScope selectedScope)
        {
            var mapped = text.Map(decodedSpan);
            var fragments = mapped.RawFragments.Select(s => new HarnessRawSpan(s.Start, s.Length)).ToArray();
            if (origin == MarkdownMentionOrigin.BodyText && fragments.Length > 0)
            {
                var start = fragments[0].Start;
                var end = fragments[^1].End;
                while (codeIndex < facts.CodeSpans.Count && facts.CodeSpans[codeIndex].RawSpan.End <= start)
                    AddCode(facts.CodeSpans[codeIndex++]);
                if (codeIndex < facts.CodeSpans.Count && facts.CodeSpans[codeIndex].RawSpan.Start < end)
                    return;
            }
            AddEvidence(token, selector, owner, origin, selectedScope, fragments, mapped.Precision);
        }

        void AddEvidence(string token, string selector, string owner, MarkdownMentionOrigin origin,
            MarkdownSymbolScope selectedScope, HarnessRawSpan[] fragments, MarkdownMappingPrecision precision)
        {
            if (fragments.Any(s => s.End > rawText.Length)) throw new ArgumentException("Parser mapping is outside raw source.");
            HarnessRawSpan? covering = fragments.Length == 0 ? null : new(fragments.Min(s => s.Start),
                fragments.Max(s => s.End) - fragments.Min(s => s.Start));
            var snippet = fragments.Length == 0 ? null : string.Concat(fragments.Select(s => rawText.Substring(s.Start, s.Length)));
            var mention = new MarkdownSymbolMention(MarkdownIdentity.ResolverId(document.Id, hash, "mention", mentions.Count.ToString(CultureInfo.InvariantCulture)),
                owner, token, selector, origin is MarkdownMentionOrigin.ExplicitMetadata or MarkdownMentionOrigin.CodeFileLink
                    ? "documents_symbol" : "mentions_symbol",
                origin, selectedScope, new(facts.SourceId, facts.SourceVersion, hash, covering),
                Array.AsReadOnly(fragments), precision, snippet, HarnessCertainty.Unresolved, null, Array.Empty<string>(), null);
            mentions.Add(Bind(mention, catalog, names));
        }

        void AddCode(MarkdownCodeSpanFact code)
        {
            var offset = code.ContentSpan.Start;
            foreach (Match match in Names.Matches(code.Code))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var found = rawText.IndexOf(match.Value, offset, code.ContentSpan.End - offset, StringComparison.Ordinal);
                if (found < 0) return;
                offset = found + match.Length;
                if (names.Contains(Unqualify(match.Value)))
                    AddEvidence(match.Value, "auto", Owner(code.SectionLocalKey), MarkdownMentionOrigin.InlineCode,
                        scope, [new(found, match.Length)], MarkdownMappingPrecision.Exact);
            }
        }
    }

    /// <summary>No parse or I/O occurs. Unknown change metadata safely rebinds every confirmed/candidate/unresolved mention.</summary>
    public static MarkdownSymbolResolution ReResolve(MarkdownSymbolResolution previous, MarkdownSymbolCatalog catalog,
        MarkdownSymbolChanges? changes = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(previous);
        cancellationToken.ThrowIfCancellationRequested();
        ValidateCatalog(catalog, previous.WorkspaceId, cancellationToken);
        HashSet<string>? affected = null;
        // Coverage applies to every mention, including confirmed ones outside the selected token changes.
        if (previous.CatalogCoverage == catalog.Graph.Coverage
            && changes is { Complete: true, Tokens: not null, TargetNodeIds: not null, ScopeKeys: not null })
        {
            affected = new(StringComparer.Ordinal);
            if (changes.Tokens.Count != 0) Include(previous.TokenIndex, changes.Tokens);
            if (changes.TargetNodeIds.Count != 0) Include(previous.TargetIndex, changes.TargetNodeIds);
            if (changes.ScopeKeys.Count != 0) Include(previous.ScopeIndex, changes.ScopeKeys);
        }
        var keys = previous.Mentions.Where(Affected).Select(m => LookupKey(m, catalog.CodeFileAliases))
            .OfType<string>().ToHashSet(StringComparer.Ordinal);
        var names = IndexNames(catalog.Symbols, cancellationToken, keys);
        var mentions = previous.Mentions.Select(m => Affected(m) ? Bind(m, catalog, names) : m).ToArray();
        var reasons = previous.Reasons.Where(r => r != CatalogIncomplete).ToList();
        if (catalog.Graph.Coverage != HarnessCoverage.CompleteWithinScope) reasons.Add(CatalogIncomplete);
        var result = new MarkdownSymbolResolution(previous.WorkspaceId, previous.DocumentId, previous.DocumentLocation,
            previous.SnapshotId, previous.Generation, catalog.Graph.Coverage,
            Array.AsReadOnly(mentions), reasons.AsReadOnly());
        cancellationToken.ThrowIfCancellationRequested();
        return result;

        bool Affected(MarkdownSymbolMention mention)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return affected is null || affected.Contains(mention.Id);
        }

        void Include(IReadOnlyDictionary<string, IReadOnlyList<string>> index, IReadOnlyList<string> keys)
        {
            foreach (var key in keys)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (index.TryGetValue(key, out var ids)) affected!.UnionWith(ids);
            }
        }
    }

    /// <summary>Append evidence to this source generation. The owner first merges referenced nodes/variants/occurrences into graph.</summary>
    public static HarnessGraphEnvelope ProjectGraph(HarnessGraphEnvelope graph, MarkdownSymbolResolution resolution)
        => ProjectGraphs(graph, [resolution]);

    internal static HarnessGraphEnvelope ProjectGraphs(HarnessGraphEnvelope graph, IReadOnlyList<MarkdownSymbolResolution> resolutions)
    {
        HarnessGraphContract.ValidateHeader(graph);
        var existing = graph.Nodes.ToDictionary(n => n.Id, StringComparer.Ordinal);
        foreach (var resolution in resolutions)
        {
            ArgumentNullException.ThrowIfNull(resolution);
            if (graph.WorkspaceId != resolution.WorkspaceId || graph.SnapshotId != resolution.SnapshotId
                || graph.Generation != resolution.Generation || !existing.TryGetValue(resolution.DocumentId, out var document)
                || document.Location != resolution.DocumentLocation)
                throw new ArgumentException("Mention evidence must be projected into its original workspace/source generation.");
            if (resolution.Mentions.Any(m => !existing.ContainsKey(m.OwnerNodeId)
                || m.CandidateNodeIds.Any(id => !existing.ContainsKey(id) || (m.Scope.VariantId is { } variant
                    && (!graph.Variants.Any(v => v.Id == variant) || !graph.SymbolOccurrences.Any(o =>
                        o.LogicalSymbolId == id && o.VariantId == variant))))))
                throw new ArgumentException("The owner must merge all mention owners and selected symbol nodes/variants/occurrences before projection.");
        }
        var mentions = resolutions.Count == 1 ? resolutions[0].Mentions : resolutions.SelectMany(r => r.Mentions).ToArray();
        var oldIds = mentions.Select(m => m.Id).ToHashSet(StringComparer.Ordinal);
        var retained = mentions.Where(m => m.Origin == MarkdownMentionOrigin.ExplicitMetadata
            || m.CandidateNodeIds.Count > 0).ToArray();
        var nodes = graph.Nodes.Where(n => !oldIds.Contains(n.Id)).Concat(retained.Select(m =>
            new HarnessNode(m.Id, HarnessNodeKind.SymbolMention, m.Token, m.OwnerNodeId, m.Location))).ToArray();
        var edges = graph.Edges.Where(e => !oldIds.Contains(e.SourceNodeId)
            && !(oldIds.Contains(e.TargetNodeId) && e.Kind == "contains" && e.Producer == "markdown-symbol-resolver"))
            .Concat(retained.Select(m => new HarnessEdge(MarkdownIdentity.ResolverId(m.OwnerNodeId, m.Id, "contains"),
                m.OwnerNodeId, m.Id, null, null, null, "contains", HarnessCertainty.Resolved,
                "markdown-symbol-resolver", m.Location, m.Origin.ToString())))
            .Concat(retained.SelectMany(m =>
            m.CandidateNodeIds.Select(target => new HarnessEdge(MarkdownIdentity.ResolverId(m.Id, target, m.Relation), m.Id, target,
                null, m.Scope.VariantId is null ? null : graph.SymbolOccurrences.First(o =>
                    o.LogicalSymbolId == target && o.VariantId == m.Scope.VariantId).Id,
                m.Scope.VariantId, m.Relation, m.Certainty, "markdown-symbol-resolver", m.Location,
                m.Origin.ToString())))).ToArray();
        return graph with { Nodes = Array.AsReadOnly(nodes), Edges = Array.AsReadOnly(edges),
            Coverage = graph.Coverage == HarnessCoverage.Failed ? graph.Coverage
                : resolutions.Any(r => r.Reasons.Count != 0) || mentions.Any(m => m.Certainty != HarnessCertainty.Resolved)
                    ? HarnessCoverage.Partial : graph.Coverage };
    }

    // Length prefixes preserve null/empty and prevent scope-key collisions; this is an index key, not a persistent ID.
    public static string ScopeKey(MarkdownSymbolScope scope)
        => string.Concat(new[] { scope.Project, scope.Namespace, scope.VariantId }.Select(s => s is null ? "-:" : s.Length + ":" + s));

    private static ILookup<string, MarkdownSymbolCandidate> IndexNames(IReadOnlyList<MarkdownSymbolCandidate> symbols,
        CancellationToken token, HashSet<string>? keys = null)
    {
        return NamesAndSymbols().Where(pair => keys == null || keys.Contains(pair.Key))
            .ToLookup(pair => pair.Key, pair => pair.Symbol, StringComparer.Ordinal);

        IEnumerable<(string Key, MarkdownSymbolCandidate Symbol)> NamesAndSymbols()
        {
            if (keys is { Count: 0 }) yield break;
            foreach (var symbol in symbols)
            {
                token.ThrowIfCancellationRequested();
                yield return (symbol.ShortName, symbol);
                if (symbol.FullName != symbol.ShortName) yield return (symbol.FullName, symbol);
                foreach (var key in SymbolNameFilter.QualifiedMemberKeys(symbol.FullName, symbol.ShortName, symbol.Namespace))
                    yield return (key, symbol);
                if (symbol.DocumentationId is { } doc) yield return (doc, symbol);
                if (symbol.SourceId is { } source) yield return (source, symbol);
                yield return (symbol.NodeId, symbol);
            }
        }
    }

    internal static string? LookupKey(MarkdownSymbolMention mention, IReadOnlyDictionary<string, string>? aliases)
    {
        var token = Unqualify(mention.Token);
        return mention.Selector == "sourceId" ? aliases?.GetValueOrDefault(token) : token;
    }

    private static MarkdownSymbolMention Bind(MarkdownSymbolMention mention, MarkdownSymbolCatalog catalog,
        ILookup<string, MarkdownSymbolCandidate> names)
    {
        var token = LookupKey(mention, catalog.CodeFileAliases);
        var selected = token is null ? [] : names[token];
        var candidates = selected.Where(s => MatchesScope(s, mention.Scope));
        candidates = mention.Selector switch
        {
            "symbolId" => candidates.Where(s => s.NodeId == token),
            "documentationId" => candidates.Where(s => s.DocumentationId == token),
            "fullName" => candidates.Where(s => s.FullName == token),
            "name" => candidates.Where(s => s.ShortName == token),
            "sourceId" => candidates.Where(s => s.SourceId == token),
            "auto" when mention.Token != token => candidates.Where(s => s.FullName == token),
            _ when token?.StartsWith("hsym_", StringComparison.Ordinal) == true => candidates.Where(s => s.NodeId == token),
            _ when token is { Length: > 2 } && token[1] == ':' => candidates.Where(s => s.DocumentationId == token),
            _ => candidates.Where(s => s.FullName == token || s.ShortName == token ||
                SymbolNameFilter.QualifiedMemberKeys(s.FullName, s.ShortName, s.Namespace).Contains(token)),
        };
        // Filter occurrences before deduplicating their logical identity; two TFMs are not two symbols.
        var ids = candidates.Select(s => s.NodeId).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        var incompleteCatalog = catalog.Graph.Coverage != HarnessCoverage.CompleteWithinScope;
        var uncertain = incompleteCatalog || mention.Origin is MarkdownMentionOrigin.BodyText or MarkdownMentionOrigin.InlineCode
            || mention.Precision is MarkdownMappingPrecision.Unknown or MarkdownMappingPrecision.Partial
            || mention.RawFragments.Count == 0;
        var certainty = ids.Length == 0 ? HarnessCertainty.Unresolved
            : ids.Length == 1 && !uncertain ? HarnessCertainty.Resolved : HarnessCertainty.Candidate;
        return mention with { Certainty = certainty, TargetNodeId = certainty == HarnessCertainty.Resolved ? ids[0] : null,
            CandidateNodeIds = Array.AsReadOnly(ids), Reason = incompleteCatalog ? CatalogIncomplete : ids.Length == 0
                ? mention.Selector == "sourceId" ? "code-file-alias-or-symbol-not-provided" : "no-matching-symbol"
                : ids.Length > 1 ? "ambiguous-symbol" : uncertain ? "heuristic-or-unknown-source-mapping" : null };
    }

    private static bool MatchesScope(MarkdownSymbolCandidate symbol, MarkdownSymbolScope scope)
        => (scope.Project is null || symbol.Project == scope.Project)
            && (scope.VariantId is null || symbol.VariantId == scope.VariantId)
            && (scope.Namespace is null || symbol.Namespace == scope.Namespace
                || symbol.Namespace?.StartsWith(scope.Namespace + ".", StringComparison.Ordinal) == true);

    private static HashSet<string?> ValidateCatalog(MarkdownSymbolCatalog catalog, string workspaceId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(catalog.Symbols);
        HarnessGraphContract.ValidateHeader(catalog.Graph);
        if (catalog.Graph.WorkspaceId != workspaceId) throw new ArgumentException("Symbol catalog belongs to another workspace.");
        cancellationToken.ThrowIfCancellationRequested();
        var nodes = new HashSet<string>(StringComparer.Ordinal);
        var nodeSources = new HashSet<(string NodeId, string? SourceId)>();
        var aliasSources = new HashSet<string?>(StringComparer.Ordinal);
        foreach (var node in catalog.Graph.Nodes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (node.Kind is HarnessNodeKind.Type or HarnessNodeKind.Member or HarnessNodeKind.ExternalSymbol) nodes.Add(node.Id);
            nodeSources.Add((node.Id, node.Location?.SourceId));
            if (node.Kind == HarnessNodeKind.SourceFile) aliasSources.Add(node.Location?.SourceId);
        }
        var variants = new HashSet<string>(StringComparer.Ordinal);
        foreach (var variant in catalog.Graph.Variants)
        {
            cancellationToken.ThrowIfCancellationRequested();
            variants.Add(variant.Id);
        }
        var occurrences = new HashSet<(string NodeId, string VariantId)>();
        var occurrenceSources = new HashSet<(string NodeId, string? SourceId)>();
        var variantSources = new HashSet<(string NodeId, string VariantId, string? SourceId)>();
        foreach (var occurrence in catalog.Graph.SymbolOccurrences)
        {
            cancellationToken.ThrowIfCancellationRequested();
            occurrences.Add((occurrence.LogicalSymbolId, occurrence.VariantId));
            AddSource(occurrence, occurrence.Location?.SourceId);
            if (occurrence.Declarations is not { } declarations) continue;
            foreach (var declaration in declarations)
            {
                cancellationToken.ThrowIfCancellationRequested();
                AddSource(occurrence, declaration.SourceId);
            }
        }
        foreach (var symbol in catalog.Symbols)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (symbol.NodeId is null || symbol.NodeId.Length != 69 || !symbol.NodeId.StartsWith("hsym_", StringComparison.Ordinal)
                || symbol.NodeId.AsSpan(5).ContainsAnyExcept("0123456789abcdef") || !nodes.Contains(symbol.NodeId)
                || string.IsNullOrWhiteSpace(symbol.FullName) || string.IsNullOrWhiteSpace(symbol.ShortName))
                throw new ArgumentException("Catalog entries must identify real harness symbol nodes and explicit names.");
            if (symbol.VariantId is not null && (!variants.Contains(symbol.VariantId)
                || !occurrences.Contains((symbol.NodeId, symbol.VariantId))))
                throw new ArgumentException("Catalog variant must identify an actual symbol occurrence.");
            if (symbol.SourceId is not null && !nodeSources.Contains((symbol.NodeId, symbol.SourceId))
                && !(symbol.VariantId is null ? occurrenceSources.Contains((symbol.NodeId, symbol.SourceId))
                    : variantSources.Contains((symbol.NodeId, symbol.VariantId, symbol.SourceId))))
                throw new ArgumentException("Catalog source must identify an actual symbol declaration.");
            aliasSources.Add(symbol.SourceId);
        }
        ValidateAliases(catalog, aliasSources, cancellationToken);
        return aliasSources;

        void AddSource(HarnessSymbolOccurrence occurrence, string? sourceId)
        {
            occurrenceSources.Add((occurrence.LogicalSymbolId, sourceId));
            variantSources.Add((occurrence.LogicalSymbolId, occurrence.VariantId, sourceId));
        }
    }

    private static void ValidateAliases(MarkdownSymbolCatalog catalog, HashSet<string?> aliasSources, CancellationToken cancellationToken)
    {
        if (catalog.CodeFileAliases is not null)
            foreach (var alias in catalog.CodeFileAliases)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (string.IsNullOrWhiteSpace(alias.Key) || string.IsNullOrWhiteSpace(alias.Value) || !aliasSources.Contains(alias.Value))
                    throw new ArgumentException("Code-file aliases must map exact shared targets to catalogued declaration source IDs.");
            }
        cancellationToken.ThrowIfCancellationRequested();
    }
}
