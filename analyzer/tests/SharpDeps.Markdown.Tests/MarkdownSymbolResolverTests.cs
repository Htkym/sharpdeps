namespace SharpDeps.Markdown.Tests;

using SharpDeps.Analysis.Contracts.Harness;
using SharpDeps.Analysis.Core.Identity;

public sealed class MarkdownSymbolResolverTests
{
    private static readonly Guid Workspace = Guid.Parse("11111111-2222-4333-8444-555555555555");
    private static readonly Guid Document = Guid.Parse("aaaaaaaa-bbbb-4ccc-8ddd-eeeeeeeeeeee");
    private static readonly string ProjectId = HarnessIdentity.ProjectId(Workspace, "src/App/App.csproj");
    private static readonly string Net10 = HarnessIdentity.VariantId(Workspace, ProjectId, "net10.0", "Debug");
    private static readonly string Net9 = HarnessIdentity.VariantId(Workspace, ProjectId, "net9.0", "Debug");

    [Fact(DisplayName = "Unmatched prose stays searchable and only broken explicit metadata survives projection")]
    public void ProseDoesNotCreateUnmatchedMentions()
    {
        const string raw = "---\nsharpdeps:\n  symbols: [App.Missing]\n---\n# 設定\n下書き保存と配信。Unmatched prose and `Missing`.\n";
        var projection = Parse(raw);
        var resolution = MarkdownSymbolResolver.Resolve(projection, raw, Catalog(projection));
        var graph = MarkdownSymbolResolver.ProjectGraph(projection.Graph, resolution);
        var broken = Assert.Single(graph.Nodes, n => n.Kind == HarnessNodeKind.SymbolMention);
        Assert.Equal("App.Missing", broken.Name);
        Assert.Equal("hmdf_5d0d6c42f681bf3c30aeb6795ce0ce7c6392b29d92a045e778c8fda7171ccc47", broken.Id);
        Assert.Single(graph.Edges, e => e.TargetNodeId == broken.Id && e.Origin == "ExplicitMetadata");
        Assert.Contains(projection.SearchFields, field => field.Content.Text?.Contains("下書き保存", StringComparison.Ordinal) == true);
    }

    [Fact]
    public void InvalidMetadataCannotLeakThroughPreparedCacheTransitionsOrSymbolResolution()
    {
        const string valid = "---\ntitle: Metadata\ntags: [Service]\nsharpdeps:\n  symbols: [Service]\n---\n# Fallback\n";
        var invalid = valid.Replace("title: Metadata", "title: Metadata\ntitle: Duplicate", StringComparison.Ordinal);
        var adapter = new LithoSharpMarkdownAdapter();
        var cache = new MarkdownPreparedCache();
        var symbol = Symbol("App.Service", "Service", "T:App.Service", "App");
        var generation = 0;
        foreach (var raw in new[] { valid, invalid, valid })
        {
            var request = new MarkdownGraphRequest(raw, Workspace, Document, "scope", "readme.md",
                "version-" + ++generation, "snapshot-" + generation, generation);
            using var update = cache.BeginUpdate();
            var prepared = update.Prepare(request, true, out _);
            var projection = adapter.Project(request, prepared, true);
            Assert.Equal(System.Text.Json.JsonSerializer.Serialize(adapter.Analyze(request, true)),
                System.Text.Json.JsonSerializer.Serialize(projection));
            var resolution = MarkdownSymbolResolver.ResolvePrepared(projection, prepared, Catalog(projection, symbol));
            if (raw == invalid)
            {
                Assert.Equal(MarkdownFrontMatterState.Invalid, projection.Facts.FrontMatter.State);
                Assert.Empty(projection.Attributes);
                Assert.DoesNotContain(projection.SearchFields, field => field.Kind.StartsWith("metadata:", StringComparison.Ordinal));
                Assert.DoesNotContain(resolution.Mentions, mention => mention.Token == "Service"
                    || mention.Origin == MarkdownMentionOrigin.ExplicitMetadata);
                Assert.Equal("Fallback", Assert.Single(projection.Graph.Nodes, node => node.Kind == HarnessNodeKind.Document).Name);
            }
            else
            {
                Assert.Contains(projection.SearchFields, field => field.Kind == "metadata:tags" && field.Content.Text == "Service");
                Assert.Equal(symbol.NodeId, Assert.Single(resolution.Mentions,
                    mention => mention.Origin == MarkdownMentionOrigin.ExplicitMetadata).TargetNodeId);
            }
            Assert.True(update.Adopt());
            using var unchanged = cache.BeginUpdate();
            var reread = unchanged.Prepare(request, true, out var hit);
            Assert.Equal(raw == valid, hit);
            if (hit) Assert.Same(prepared, reread);
            else Assert.Empty(reread.Attributes);
        }
    }

    [Fact]
    public void QualifiedMemberKeysRespectNestedTypesGenericsAndNamespaceScope()
    {
        const string raw = """
            ---
            sharpdeps:
              symbols:
                - Store.SaveAsync
                - Outer.Store.SaveAsync
                - Outer<T>.Store<U>.SaveAsync
                - Other.Store.SaveAsync
            ---
            """;
        var projection = Parse(raw);
        var nested = Symbol("Shop.Outer<T>.Store<U>.SaveAsync", "SaveAsync", "M:Shop.Outer.Store.SaveAsync", "Shop");
        var other = Symbol("Other.Store.SaveAsync", "SaveAsync", "M:Other.Store.SaveAsync", "Other");
        var catalog = Catalog(projection, nested, other);
        var token = TestContext.Current.CancellationToken;
        var mentions = MarkdownSymbolResolver.Resolve(projection, raw, catalog, cancellationToken: token).Mentions;
        Assert.Equal("ambiguous-symbol", mentions[0].Reason);
        Assert.Equal(HarnessCertainty.Candidate, mentions[0].Certainty);
        Assert.Equal(nested.NodeId, mentions[1].TargetNodeId);
        Assert.Equal(nested.NodeId, mentions[2].TargetNodeId);
        Assert.Equal(other.NodeId, mentions[3].TargetNodeId);
        var filtered = MarkdownSymbolResolver.Resolve(projection, raw, catalog, new(Namespace: "Shop"), token).Mentions;
        Assert.Equal(nested.NodeId, filtered[0].TargetNodeId);
        Assert.Equal(HarnessCertainty.Unresolved, filtered[3].Certainty);
    }

    [Fact]
    public void ExplicitSelectorsFiltersAndLogicalVariantDedupNeverChooseAnOverload()
    {
        var first = Symbol("App.Service.Handle", "Handle", "M:App.Service.Handle(System.Int32)", "App", Net10);
        var otherVariant = first with { VariantId = Net9 };
        var overload = Symbol("App.Service.Handle", "Handle", "M:App.Service.Handle(System.String)", "App", Net10);
        var otherProject = Symbol("Elsewhere.Service.Handle", "Handle", "M:Elsewhere.Service.Handle", "Elsewhere", Net10,
            "src/Elsewhere/Elsewhere.csproj");
        var raw = "---\nsharpdeps:\n  symbols:\n    - project: src/App/App.csproj\n      documentationId: M:App.Service.Handle(System.Int32)\n"
            + "    - fullName: App.Service.Handle\n      namespace: App\n      variant: " + Net10
            + "\n    - symbolId: " + new string('a', 64).Insert(0, "hsym_") + "\n      fullName: App.Service.Handle\n---\n"
            + "```csharp\nHandle();\n```\n";
        var projection = Parse(raw);
        var catalog = Catalog(projection, first, otherVariant, overload, otherProject);
        var result = MarkdownSymbolResolver.Resolve(projection, raw, catalog);
        var mappings = result.Mentions.Where(m => m.Origin == MarkdownMentionOrigin.ExplicitMetadata).ToArray();
        Assert.Equal(3, mappings.Length);
        Assert.Equal(HarnessCertainty.Resolved, mappings[0].Certainty);
        Assert.Equal(first.NodeId, mappings[0].TargetNodeId);
        Assert.Equal("documents_symbol", mappings[0].Relation);
        Assert.Equal(HarnessCertainty.Candidate, mappings[1].Certainty);
        Assert.Equal(2, mappings[1].CandidateNodeIds.Count);
        Assert.Null(mappings[1].TargetNodeId);
        Assert.Equal(HarnessCertainty.Unresolved, mappings[2].Certainty); // No name fallback for a deleted explicit ID.
        var fence = Assert.Single(result.Mentions, m => m.Origin == MarkdownMentionOrigin.CodeFence);
        Assert.Equal(3, fence.CandidateNodeIds.Count); // Same logical symbol in two TFMs is counted once.
        Assert.Equal(HarnessCertainty.Candidate, fence.Certainty);
        var scoped = MarkdownSymbolResolver.Resolve(projection, raw, catalog,
            new("src/App/App.csproj", "App", Net9));
        var scopedFence = Assert.Single(scoped.Mentions, m => m.Origin == MarkdownMentionOrigin.CodeFence);
        Assert.Equal(HarnessCertainty.Resolved, scopedFence.Certainty);
        Assert.Equal(first.NodeId, scopedFence.TargetNodeId);
        Assert.Equal("mentions_symbol", scopedFence.Relation);

        var globalRaw = "```csharp\nglobal::Service\nService\n```\n";
        var globalProjection = Parse(globalRaw);
        var rootNamespace = Symbol("Service", "Service", "T:Service", "");
        var otherNamespace = Symbol("Other.Service", "Service", "T:Other.Service", "Other");
        var globalResult = MarkdownSymbolResolver.Resolve(globalProjection, globalRaw,
            Catalog(globalProjection, rootNamespace, otherNamespace));
        var qualified = Assert.Single(globalResult.Mentions, m => m.Token == "global::Service");
        Assert.Equal(HarnessCertainty.Resolved, qualified.Certainty);
        Assert.Equal(rootNamespace.NodeId, qualified.TargetNodeId);
        Assert.Equal(new[] { rootNamespace.NodeId }, qualified.CandidateNodeIds);
        var plain = Assert.Single(globalResult.Mentions, m => m.Token == "Service");
        Assert.Equal(HarnessCertainty.Candidate, plain.Certainty);
        Assert.Equal(2, plain.CandidateNodeIds.Count);
        Assert.Null(plain.TargetNodeId);
        Assert.Equal([qualified.Id], globalResult.TokenIndex["global::Service"]);
        Assert.Equal([qualified.Id, plain.Id], globalResult.TokenIndex["Service"]);
        var rebound = MarkdownSymbolResolver.ReResolve(globalResult, Catalog(globalProjection, otherNamespace),
            new([], [rootNamespace.NodeId], [], Complete: true), TestContext.Current.CancellationToken);
        Assert.Equal(HarnessCertainty.Unresolved, rebound.Mentions[0].Certainty);
        Assert.Equal(otherNamespace.NodeId, rebound.Mentions[1].TargetNodeId);
    }

    [Fact]
    public void ConfirmedAndExplicitMentionsReResolveAfterAdditionDeletionAndRenameWithoutParsing()
    {
        var raw = "---\nsharpdeps:\n  symbols: [Service]\n---\n```csharp\nService\n```\n";
        var projection = Parse(raw);
        var first = Symbol("App.Service", "Service", "T:App.Service", "App");
        var second = Symbol("Other.Service", "Service", "T:Other.Service", "Other");
        var resolved = MarkdownSymbolResolver.Resolve(projection, raw, Catalog(projection, first));
        Assert.All(resolved.Mentions, m => Assert.Equal(HarnessCertainty.Resolved, m.Certainty));
        Assert.Equal(2, resolved.TokenIndex["Service"].Count);
        Assert.Equal(2, resolved.TargetIndex[first.NodeId].Count);
        var ambiguous = MarkdownSymbolResolver.ReResolve(resolved, Catalog(projection, first, second),
            new(new[] { "Service", "Other.Service" }, Array.Empty<string>(), Array.Empty<string>(), Complete: true));
        Assert.All(ambiguous.Mentions, m =>
        {
            Assert.Equal(HarnessCertainty.Candidate, m.Certainty);
            Assert.Null(m.TargetNodeId);
            Assert.Equal(2, m.CandidateNodeIds.Count);
        });
        var renamed = Symbol("App.Renamed", "Renamed", "T:App.Renamed", "App");
        // Partial changes intentionally fall back to all mentions, including previously confirmed metadata.
        var missing = MarkdownSymbolResolver.ReResolve(ambiguous, Catalog(projection, renamed),
            new(TargetNodeIds: new[] { second.NodeId }));
        Assert.All(missing.Mentions, m =>
        {
            Assert.Equal(HarnessCertainty.Unresolved, m.Certainty);
            Assert.Empty(m.CandidateNodeIds);
            Assert.Null(m.TargetNodeId);
        });
        Assert.Empty(missing.TargetIndex);
        var restored = MarkdownSymbolResolver.ReResolve(missing, Catalog(projection, first),
            new(Array.Empty<string>(), Array.Empty<string>(), new[] { MarkdownSymbolResolver.ScopeKey(new()) }, Complete: true));
        Assert.All(restored.Mentions, m => Assert.Equal(first.NodeId, m.TargetNodeId));
        Assert.Equal(resolved.Mentions.Select(m => (m.Id, m.Location, m.Snippet)),
            restored.Mentions.Select(m => (m.Id, m.Location, m.Snippet)));
        Assert.Throws<NotSupportedException>(() => ((IList<string>)restored.TokenIndex["Service"]).Clear());
    }

    [Fact]
    public void PreservesAtomicUtf16EvidenceAndKeepsInlineBodyHeuristicsSeparateFromExampleBindings()
    {
        var raw = "# Guide\r\n\r\n😀 `App.Service` and &#65;pp.Service\r\n\r\n```csharp\r\nApp.Service\r\n```\r\n";
        var projection = Parse(raw);
        var symbol = Symbol("App.Service", "Service", "T:App.Service", "App");
        var catalog = Catalog(projection, symbol);
        var result = MarkdownSymbolResolver.Resolve(projection, raw, catalog);
        var body = result.Mentions.Where(m => m.Token == "App.Service" && m.Origin is MarkdownMentionOrigin.BodyText or MarkdownMentionOrigin.InlineCode).ToArray();
        Assert.Equal([MarkdownMentionOrigin.InlineCode, MarkdownMentionOrigin.BodyText], body.Select(m => m.Origin));
        Assert.All(body, m =>
        {
            Assert.Equal(HarnessCertainty.Candidate, m.Certainty);
            Assert.Null(m.TargetNodeId);
            Assert.Equal("mentions_symbol", m.Relation);
            Assert.Equal("readme.md", m.Location.SourceId);
            Assert.Equal("version-a", m.Location.SourceVersion);
            Assert.Equal(projection.Facts.TextHash, m.Location.ContentHash);
            Assert.Equal(string.Concat(m.RawFragments.Select(s => raw.Substring(s.Start, s.Length))), m.Snippet);
        });
        var entity = Assert.Single(body, m => m.Snippet!.Contains("&#65;", StringComparison.Ordinal));
        Assert.NotEqual(MarkdownMappingPrecision.Unknown, entity.Precision);
        Assert.Equal(raw.IndexOf("&#65;", StringComparison.Ordinal), entity.RawFragments[0].Start);
        Assert.Contains(result.Reasons, r => r.Contains("body-symbol-heuristic", StringComparison.Ordinal));
        var fence = Assert.Single(result.Mentions, m => m.Origin == MarkdownMentionOrigin.CodeFence);
        Assert.Equal(HarnessCertainty.Resolved, fence.Certainty);
        Assert.Equal("App.Service", fence.Snippet);
        var merged = projection.Graph with { Nodes = projection.Graph.Nodes.Concat(catalog.Graph.Nodes
            .Where(n => n.Kind == HarnessNodeKind.Type)).ToArray() };
        var graph = MarkdownSymbolResolver.ProjectGraph(merged, result);
        Assert.Contains(graph.Edges, e => e.SourceNodeId == fence.Id && e.Certainty == HarnessCertainty.Resolved
            && e.Kind == "mentions_symbol" && e.Origin == "CodeFence");
        Assert.DoesNotContain(graph.Edges, e => e.Kind is "calls" or "conforms_to");
        Assert.All(graph.Edges.Where(e => result.Mentions.Any(m => m.Id == e.SourceNodeId)
            && e.Origin == "BodyText"), e => Assert.Equal(HarnessCertainty.Candidate, e.Certainty));
        Assert.Throws<ArgumentException>(() => MarkdownSymbolResolver.ProjectGraph(projection.Graph, result));
        Assert.Throws<ArgumentException>(() => MarkdownSymbolResolver.ProjectGraph(merged with { Generation = 2 }, result));
    }

    [Fact]
    public void RepeatedNamesInMultilineInlineCodePointToDistinctOriginalTokens()
    {
        const string raw = "\uFEFF`Service`\r\n\r\n# One\r\n😀 `` Service\r\nService `` and &#83;ervice";
        var projection = Parse(raw);
        var result = MarkdownSymbolResolver.Resolve(projection, raw,
            Catalog(projection, Symbol("App.Service", "Service", "T:App.Service", "App")));
        var code = result.Mentions.Where(m => m.Origin == MarkdownMentionOrigin.InlineCode).ToArray();
        Assert.Equal([raw.IndexOf("Service", StringComparison.Ordinal), raw.IndexOf("Service\r\n", StringComparison.Ordinal),
            raw.LastIndexOf("Service", StringComparison.Ordinal)], code.Select(m => m.Location.RawSpan!.Value.Start));
        Assert.All(code, m => Assert.Equal("Service", m.Snippet));
        Assert.Equal(projection.Sections.Single(s => s.Source.LocalKey == "preamble").NodeId, code[0].OwnerNodeId);
        Assert.Equal(projection.Sections.Single(s => s.Heading != null).NodeId, code[1].OwnerNodeId);
        Assert.Equal("&#83;ervice", Assert.Single(result.Mentions, m => m.Origin == MarkdownMentionOrigin.BodyText).Snippet);
    }

    [Fact]
    public void PreparedCodeSpansRetainMentionEvidenceOrderAndConservativeBindings()
    {
        const string raw = "\uFEFF# Guide\r\n\r\n😀 `Service` and &#65;pp.Service then `App.Service`\r\n\r\n```csharp\r\nApp.Service\r\n```\r\n";
        var request = new MarkdownGraphRequest(raw, Workspace, Document, "scope", "readme.md", "version-a", "snapshot-a", 1);
        var adapter = new LithoSharpMarkdownAdapter();
        var prepared = adapter.Prepare(request, true);
        var projection = adapter.Project(request, prepared, true);
        var first = Symbol("App.Service", "Service", "T:App.Service", "App", Net10);
        var second = Symbol("Other.Service", "Service", "T:Other.Service", "Other", Net9);
        var catalog = Catalog(projection, first, second);
        var legacy = MarkdownSymbolResolver.Resolve(projection, raw, catalog);
        var result = MarkdownSymbolResolver.ResolvePrepared(projection, prepared, catalog);
        Assert.Equal(legacy.Mentions.Select(m => (m.Id, m.OwnerNodeId, m.Token, m.Selector, m.Relation, m.Scope,
                m.Location, m.Precision, m.Snippet, m.Certainty, m.TargetNodeId, m.Reason)),
            result.Mentions.Select(m => (m.Id, m.OwnerNodeId, m.Token, m.Selector, m.Relation, m.Scope,
                m.Location, m.Precision, m.Snippet, m.Certainty, m.TargetNodeId, m.Reason)));
        for (var i = 0; i < legacy.Mentions.Count; i++)
        {
            Assert.Equal(legacy.Mentions[i].RawFragments, result.Mentions[i].RawFragments);
            Assert.Equal(legacy.Mentions[i].CandidateNodeIds, result.Mentions[i].CandidateNodeIds);
        }
        Assert.Equal([MarkdownMentionOrigin.CodeFence, MarkdownMentionOrigin.InlineCode,
            MarkdownMentionOrigin.BodyText, MarkdownMentionOrigin.InlineCode], result.Mentions.Select(m => m.Origin));
        var inline = result.Mentions[1];
        Assert.Equal("Service", inline.Token);
        Assert.Equal(2, inline.CandidateNodeIds.Count);
        Assert.Equal(HarnessCertainty.Candidate, inline.Certainty);
        Assert.Null(inline.TargetNodeId);
        Assert.Equal(MarkdownMentionOrigin.InlineCode, legacy.Mentions.Single(m => m.Id == inline.Id).Origin);
        Assert.Contains(result.Mentions, m => m.Origin == MarkdownMentionOrigin.BodyText && m.Snippet!.Contains("&#65;", StringComparison.Ordinal));
        Assert.Equal(HarnessCertainty.Resolved, Assert.Single(result.Mentions, m => m.Origin == MarkdownMentionOrigin.CodeFence).Certainty);
        Assert.Contains(result.Reasons, reason => reason.StartsWith("body-symbol-heuristic", StringComparison.Ordinal));
        Assert.Contains(result.Reasons, reason => reason.StartsWith("inline-code-symbol-heuristic", StringComparison.Ordinal));
        Assert.Throws<ArgumentException>(() => MarkdownSymbolResolver.ResolvePrepared(Parse(raw), prepared, catalog));
        var otherWorkspace = HarnessIdentity.WorkspaceId(Guid.Parse("bbbbbbbb-cccc-4ddd-8eee-ffffffffffff"));
        Assert.Throws<ArgumentException>(() => MarkdownSymbolResolver.ResolvePrepared(
            projection with { Graph = projection.Graph with { WorkspaceId = otherWorkspace } }, prepared,
            catalog with { Graph = catalog.Graph with { WorkspaceId = otherWorkspace } }));
        Assert.Throws<OperationCanceledException>(() => MarkdownSymbolResolver.ResolvePrepared(projection, prepared, catalog,
            cancellationToken: new CancellationToken(true)));

        var scoped = MarkdownSymbolResolver.ResolvePrepared(projection, prepared, catalog, new(VariantId: Net10));
        var rebound = MarkdownSymbolResolver.ReResolve(scoped, catalog);
        Assert.Equal(result.Mentions.Select(m => m.Origin), rebound.Mentions.Select(m => m.Origin));
        Assert.All(rebound.Mentions.Where(m => m.Origin == MarkdownMentionOrigin.InlineCode), mention =>
        {
            Assert.Equal([first.NodeId], mention.CandidateNodeIds);
            Assert.Equal(HarnessCertainty.Candidate, mention.Certainty);
            Assert.Null(mention.TargetNodeId);
        });
    }

    [Fact]
    public void PreparedInlineOnlyEvidenceKeepsItsHeuristicReasonAndPartialGraph()
    {
        const string raw = "`App.Service`";
        var request = new MarkdownGraphRequest(raw, Workspace, Document, "scope", "readme.md", "version-a", "snapshot-a", 1);
        var adapter = new LithoSharpMarkdownAdapter();
        var prepared = adapter.Prepare(request, true);
        var projection = adapter.Project(request with
        {
            SectionTokens = prepared.Facts.Sections.ToDictionary(section => section.LocalKey, section => "inline-only-" + section.LocalKey),
            SectionIdentityTextHash = prepared.Facts.TextHash
        }, prepared, true);
        Assert.Equal(HarnessCoverage.CompleteWithinScope, projection.Graph.Coverage);
        var symbol = Symbol("App.Service", "Service", "T:App.Service", "App");
        var catalog = Catalog(projection, symbol);
        var resolution = MarkdownSymbolResolver.ResolvePrepared(projection, prepared, catalog);
        var mention = Assert.Single(resolution.Mentions);
        Assert.Equal(MarkdownMentionOrigin.InlineCode, mention.Origin);
        Assert.Equal(HarnessCertainty.Candidate, mention.Certainty);
        Assert.Contains(resolution.Reasons, reason => reason.StartsWith("inline-code-symbol-heuristic", StringComparison.Ordinal));
        Assert.DoesNotContain(resolution.Reasons, reason => reason.StartsWith("body-symbol-heuristic", StringComparison.Ordinal));
        var merged = projection.Graph with { Nodes = projection.Graph.Nodes.Concat(catalog.Graph.Nodes).ToArray() };
        var graph = MarkdownSymbolResolver.ProjectGraph(merged, resolution);
        Assert.Equal(HarnessCoverage.Partial, graph.Coverage);
        Assert.Contains(graph.Edges, edge => edge.SourceNodeId == mention.Id && edge.Kind == "mentions_symbol"
            && edge.Origin == "InlineCode" && edge.Certainty == HarnessCertainty.Candidate);
        Assert.DoesNotContain(graph.Edges, edge => edge.Kind is "calls" or "conforms_to");
    }

    [Fact]
    public void ExplicitCodeFileLinksUseOwnerAliasesAndParserTargetEvidenceWithoutUrlGuessing()
    {
        var raw = "[source][code]\n[unknown](../unknown.cs)\n[remote](https://example.invalid/App.cs)\n\n[code]: src/App.cs\n";
        var projection = Parse(raw);
        Assert.Equal(4, projection.Links.Count); // Shared facts retain both use and definition.
        var definition = Assert.Single(projection.Links, l => l.Source.Kind == MarkdownLinkKind.ReferenceDefinition);
        var use = Assert.Single(projection.Links, l => l.Source.Kind == MarkdownLinkKind.ReferenceUse);
        Assert.Equal(MarkdownLinkResolution.ResolvedReference, use.Source.Resolution);
        Assert.Equal(definition.Source.Target, use.Source.Target);
        Assert.Equal(definition.Source.TargetRawSpan, use.Source.TargetRawSpan);
        var symbol = Symbol("App.Service", "Service", "T:App.Service", "App") with { SourceId = "src/App.cs" };
        var catalog = Catalog(projection, symbol) with
        { CodeFileAliases = new Dictionary<string, string> { ["src/App.cs"] = "src/App.cs" } };
        var result = MarkdownSymbolResolver.Resolve(projection, raw, catalog);
        var links = result.Mentions.Where(m => m.Origin == MarkdownMentionOrigin.CodeFileLink).ToArray();
        Assert.Equal(3, links.Length);
        var source = Assert.Single(links, m => m.Token == "src/App.cs");
        Assert.Equal(symbol.NodeId, source.TargetNodeId);
        Assert.Equal(HarnessCertainty.Resolved, source.Certainty);
        Assert.Equal("documents_symbol", source.Relation);
        Assert.Equal("src/App.cs", source.Snippet);
        Assert.Equal(new HarnessRawSpan(use.Source.TargetRawSpan!.Value.Start, use.Source.TargetRawSpan.Value.Length),
            source.Location.RawSpan);
        Assert.All(links.Where(m => m.Id != source.Id), m =>
        {
            Assert.Equal(HarnessCertainty.Unresolved, m.Certainty);
            Assert.Empty(m.CandidateNodeIds);
        });
        var rebound = MarkdownSymbolResolver.ReResolve(result, catalog with { CodeFileAliases = null });
        Assert.Equal(HarnessCertainty.Unresolved, rebound.Mentions.Single(m => m.Id == source.Id).Certainty);
        Assert.Null(rebound.Mentions.Single(m => m.Id == source.Id).TargetNodeId);
        var withoutCatalogSource = catalog with { Symbols = new[] { symbol with { SourceId = null } } };
        Assert.Throws<ArgumentException>(() => MarkdownSymbolResolver.Resolve(projection, raw, withoutCatalogSource));
        var fileOnlyAlias = withoutCatalogSource with { Graph = catalog.Graph with
        {
            Nodes = catalog.Graph.Nodes.Append(new HarnessNode("source-file", HarnessNodeKind.SourceFile,
                "src/App.cs", null, new("src/App.cs", "code-version", "code-hash", new(0, 1)))).ToArray()
        } };
        Assert.Equal(HarnessCertainty.Unresolved, MarkdownSymbolResolver.Resolve(projection, raw, fileOnlyAlias)
            .Mentions.Single(m => m.Token == "src/App.cs").Certainty);
        const string unusedDefinitionRaw = "[code]: src/App.cs\n";
        var unusedDefinition = Parse(unusedDefinitionRaw);
        var unusedResult = MarkdownSymbolResolver.Resolve(unusedDefinition, unusedDefinitionRaw,
            Catalog(unusedDefinition, symbol) with { CodeFileAliases = catalog.CodeFileAliases });
        Assert.DoesNotContain(unusedResult.Mentions, m => m.Origin == MarkdownMentionOrigin.CodeFileLink);
        var duplicateRaw = "---\nsharpdeps:\n  symbols:\n    - name: Service\n      name: Another\n---\n";
        var duplicate = Parse(duplicateRaw);
        Assert.Equal(MarkdownFrontMatterState.Invalid, duplicate.Facts.FrontMatter.State);
        var rejectedMapping = MarkdownSymbolResolver.Resolve(duplicate, duplicateRaw, Catalog(duplicate, symbol));
        Assert.DoesNotContain(rejectedMapping.Mentions, m => m.Origin == MarkdownMentionOrigin.ExplicitMetadata);
        Assert.Contains(rejectedMapping.Reasons, r => r.StartsWith("front-matter-not-usable", StringComparison.Ordinal));
    }

    [Fact]
    public void CatalogSourceChecksPreserveVariantAndDuplicateExistentialSemantics()
    {
        const string raw = "```csharp\nService\n```\n";
        var projection = Parse(raw);
        var symbol = Symbol("App.Service", "Service", "T:App.Service", "App", Net10) with { SourceId = "src/Service.cs" };
        var catalog = Catalog(projection, symbol, symbol with { VariantId = Net9, SourceId = null });
        var net10 = catalog.Graph.SymbolOccurrences.Single(o => o.VariantId == Net10);
        var net9 = catalog.Graph.SymbolOccurrences.Single(o => o.VariantId == Net9);
        var location = new HarnessLocation("src/Service.cs", "code-version", "code-hash", new(0, 1));
        var graph = catalog.Graph with
        {
            Nodes = catalog.Graph.Nodes.Select(node => node with { Location = null }).ToArray(),
            SymbolOccurrences = new[] { net10, net9 with { Location = location } }
        };
        catalog = catalog with { Graph = graph, Symbols = new[] { symbol } };
        Assert.Equal("Catalog source must identify an actual symbol declaration.",
            Assert.Throws<ArgumentException>(() => MarkdownSymbolResolver.Resolve(projection, raw, catalog)).Message);
        Assert.Equal(symbol.NodeId, Assert.Single(MarkdownSymbolResolver.Resolve(projection, raw,
            catalog with { Symbols = new[] { symbol with { VariantId = null } } }).Mentions).TargetNodeId);

        var declarationOnly = graph with { SymbolOccurrences = new[] { net10, net9 with { Declarations = new[] { location } } } };
        Assert.Throws<ArgumentException>(() => MarkdownSymbolResolver.Resolve(projection, raw, catalog with { Graph = declarationOnly }));
        Assert.Equal(symbol.NodeId, Assert.Single(MarkdownSymbolResolver.Resolve(projection, raw,
            catalog with { Graph = declarationOnly, Symbols = new[] { symbol with { VariantId = null } } }).Mentions).TargetNodeId);

        var occurrences = new[] { net10, net10 with { Declarations = new[] { location } }, net9 };
        foreach (var ordered in new[] { occurrences, occurrences.Reverse().ToArray() })
        {
            var duplicates = graph with
            {
                Nodes = graph.Nodes.Append(graph.Nodes[0]).ToArray(),
                Variants = graph.Variants.Append(graph.Variants[0]).ToArray(),
                SymbolOccurrences = ordered
            };
            Assert.Equal(symbol.NodeId, Assert.Single(MarkdownSymbolResolver.Resolve(projection, raw,
                catalog with { Graph = duplicates }).Mentions).TargetNodeId);
        }
        // Membership and source may be supplied by different same-ID nodes, regardless of kind or variant.
        var nodeSource = graph with { Nodes = graph.Nodes.Append(graph.Nodes[0] with
            { Kind = HarnessNodeKind.SourceFile, Location = location }).ToArray() };
        Assert.Equal(symbol.NodeId, Assert.Single(MarkdownSymbolResolver.Resolve(projection, raw,
            catalog with { Graph = nodeSource }).Mentions).TargetNodeId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CatalogCancellationStopsDuringDeclarationTraversal(bool reResolve)
    {
        var projection = Parse("");
        var symbol = Symbol("App.Service", "Service", "T:App.Service", "App", Net10);
        var catalog = Catalog(projection, symbol);
        var previous = MarkdownSymbolResolver.Resolve(projection, "", catalog);
        using var cancellation = new CancellationTokenSource();
        var declarations = new CancelingDeclarations(new[]
        {
            new HarnessLocation("other.cs", "v", "h", new(0, 1)),
            new HarnessLocation("wanted.cs", "v", "h", new(0, 1))
        }, cancellation);
        catalog = catalog with
        {
            Symbols = new[] { symbol with { SourceId = "wanted.cs" } },
            Graph = catalog.Graph with { SymbolOccurrences = new[] { catalog.Graph.SymbolOccurrences[0] with { Declarations = declarations } } }
        };
        Assert.Throws<OperationCanceledException>(() =>
        {
            if (reResolve) MarkdownSymbolResolver.ReResolve(previous, catalog, cancellationToken: cancellation.Token);
            else MarkdownSymbolResolver.Resolve(projection, "", catalog, cancellationToken: cancellation.Token);
        });
        Assert.Equal(1, declarations.ReadCount);
    }

    [Fact]
    public void IncompleteCatalogCoverageDowngradesAllBindingsAndPropagatesEvenWithoutMentions()
    {
        var raw = "---\nsharpdeps:\n  symbols: [Service]\n---\n```csharp\nApp.Service\n```\n";
        var projection = CompleteProjection(raw);
        var symbol = Symbol("App.Service", "Service", "T:App.Service", "App");
        var catalog = Catalog(projection, symbol);
        var resolved = MarkdownSymbolResolver.Resolve(projection, raw, catalog);
        Assert.Equal(2, resolved.Mentions.Count);
        Assert.All(resolved.Mentions, m =>
        {
            Assert.Equal(HarnessCertainty.Resolved, m.Certainty);
            Assert.Equal(symbol.NodeId, m.TargetNodeId);
        });
        var metadata = Assert.Single(resolved.Mentions, m => m.Origin == MarkdownMentionOrigin.ExplicitMetadata);
        Assert.Equal("Service", metadata.Token);
        Assert.Equal("documents_symbol", metadata.Relation);
        Assert.Equal(symbol.NodeId, metadata.TargetNodeId);
        Assert.Equal(HarnessCoverage.CompleteWithinScope, resolved.CatalogCoverage);
        var merged = projection.Graph with { Nodes = projection.Graph.Nodes.Concat(catalog.Graph.Nodes).ToArray() };
        Assert.Equal(HarnessCoverage.CompleteWithinScope, MarkdownSymbolResolver.ProjectGraph(merged, resolved).Coverage);
        var noSymbolChanges = new MarkdownSymbolChanges(Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>(), Complete: true);
        foreach (var coverage in new[] { HarnessCoverage.Partial, HarnessCoverage.Failed })
        {
            var incomplete = catalog with { Graph = catalog.Graph with { Coverage = coverage } };
            var direct = MarkdownSymbolResolver.Resolve(projection, raw, incomplete);
            Assert.Equal(2, direct.Mentions.Count);
            Assert.All(direct.Mentions, m =>
            {
                Assert.Equal(HarnessCertainty.Candidate, m.Certainty);
                Assert.Null(m.TargetNodeId);
                Assert.Equal("catalog-incomplete", m.Reason);
            });
            var downgraded = MarkdownSymbolResolver.ReResolve(resolved, incomplete, noSymbolChanges);
            Assert.Equal(coverage, downgraded.CatalogCoverage);
            Assert.Equal(2, downgraded.Mentions.Count);
            Assert.All(downgraded.Mentions, candidate =>
            {
                Assert.Equal(HarnessCertainty.Candidate, candidate.Certainty);
                Assert.Null(candidate.TargetNodeId);
                Assert.Equal(new[] { symbol.NodeId }, candidate.CandidateNodeIds);
                Assert.Equal("catalog-incomplete", candidate.Reason);
            });
            Assert.Contains("catalog-incomplete", downgraded.Reasons);
            var projected = MarkdownSymbolResolver.ProjectGraph(merged, downgraded);
            Assert.Equal(HarnessCoverage.Partial, projected.Coverage);
            foreach (var mention in downgraded.Mentions)
            {
                var containment = Assert.Single(projected.Edges, e => e.SourceNodeId == mention.OwnerNodeId
                    && e.TargetNodeId == mention.Id && e.Kind == "contains");
                Assert.Equal(HarnessCertainty.Resolved, containment.Certainty);
                Assert.Equal(mention.Location, containment.Evidence);
                var binding = Assert.Single(projected.Edges, e => e.SourceNodeId == mention.Id);
                Assert.Equal(HarnessCertainty.Candidate, binding.Certainty);
                Assert.Null(binding.VariantId);
                Assert.Null(binding.TargetOccurrenceId);
            }
            var repeated = MarkdownSymbolResolver.ProjectGraph(projected, downgraded);
            Assert.Equal(projected.Edges.OrderBy(e => e.Id), repeated.Edges.OrderBy(e => e.Id));
            var foreign = new HarnessEdge("foreign-containment", metadata.OwnerNodeId, metadata.Id,
                null, null, null, "contains", HarnessCertainty.Resolved, "other-producer", metadata.Location);
            Assert.Contains(foreign, MarkdownSymbolResolver.ProjectGraph(
                projected with { Edges = projected.Edges.Append(foreign).ToArray() }, downgraded).Edges);
            var deleted = MarkdownSymbolResolver.ReResolve(downgraded, Catalog(projection));
            var cleared = MarkdownSymbolResolver.ProjectGraph(projected, deleted);
            Assert.DoesNotContain(cleared.Edges, e => deleted.Mentions.Any(m => m.Id == e.SourceNodeId));
            Assert.Equal(metadata.Id, Assert.Single(cleared.Nodes, node => node.Kind == HarnessNodeKind.SymbolMention).Id);
            Assert.Equal(projected.Edges.Where(e => e.Kind == "contains"
                && (e.Producer != "markdown-symbol-resolver" || e.TargetNodeId == metadata.Id)).OrderBy(e => e.Id),
                cleared.Edges.OrderBy(e => e.Id));
            var restored = MarkdownSymbolResolver.ReResolve(downgraded, catalog, noSymbolChanges);
            Assert.Equal(HarnessCoverage.CompleteWithinScope, restored.CatalogCoverage);
            Assert.Equal(2, restored.Mentions.Count);
            Assert.All(restored.Mentions, m =>
            {
                Assert.Equal(symbol.NodeId, m.TargetNodeId);
                Assert.Equal(HarnessCertainty.Resolved, m.Certainty);
                Assert.Null(m.Reason);
            });
            Assert.Equal(symbol.NodeId, restored.Mentions.Single(m => m.Id == metadata.Id).TargetNodeId);
            Assert.DoesNotContain("catalog-incomplete", restored.Reasons);
            Assert.Equal(HarnessCoverage.CompleteWithinScope, MarkdownSymbolResolver.ProjectGraph(merged, restored).Coverage);

            var empty = CompleteProjection("");
            var emptyIncomplete = MarkdownSymbolResolver.Resolve(empty, "", incomplete);
            Assert.Empty(emptyIncomplete.Mentions);
            Assert.Contains("catalog-incomplete", emptyIncomplete.Reasons);
            Assert.Equal(HarnessCoverage.Partial, MarkdownSymbolResolver.ProjectGraph(empty.Graph, emptyIncomplete).Coverage);
            var emptyRestored = MarkdownSymbolResolver.ReResolve(emptyIncomplete, catalog, noSymbolChanges);
            Assert.DoesNotContain("catalog-incomplete", emptyRestored.Reasons);
            Assert.Equal(HarnessCoverage.CompleteWithinScope, MarkdownSymbolResolver.ProjectGraph(empty.Graph, emptyRestored).Coverage);
        }

        static MarkdownGraphProjection CompleteProjection(string text)
        {
            var parsed = Parse(text);
            var tokens = parsed.Facts.Sections.Select((s, i) => (s.LocalKey, Token: "persisted-coverage:" + i))
                .ToDictionary(s => s.LocalKey, s => s.Token, StringComparer.Ordinal);
            var bound = new LithoSharpMarkdownAdapter().Analyze(new(text, Workspace, Document, "scope", "readme.md", "version-a",
                "snapshot-a", 1, tokens, parsed.Facts.TextHash), true);
            Assert.Equal(HarnessCoverage.CompleteWithinScope, bound.Graph.Coverage);
            return bound;
        }
    }

    [Fact]
    public void PartialDocumentDoesNotDowngradeAnIndependentCodeCatalogOrInventVariantBindings()
    {
        var raw = "---\nsharpdeps:\n  symbols:\n    - fullName: App.Service\n      variant: " + Net10
            + "\n---\n# API\nIReadOnlyState<T>\nApp.Service\n";
        var parsed = Parse(raw);
        var sections = MarkdownIdentityMatcher.MatchSections(Workspace, Document, raw, parsed.Facts, null,
            () => Guid.NewGuid().ToString("N"));
        var projection = new LithoSharpMarkdownAdapter().Analyze(new(raw, Workspace, Document, "scope", "readme.md", "version-a",
            "snapshot-a", 1, sections.SectionTokens, sections.TextHash), true);
        Assert.Equal(MarkdownParseStatus.Complete, projection.Facts.Status);
        Assert.Equal(MarkdownCoverageState.Partial, projection.Facts.Coverage.DecodedMapping);
        Assert.Equal(HarnessCoverage.Partial, projection.Graph.Coverage);
        var symbol = Symbol("App.Service", "Service", "T:App.Service", "App", Net10);
        var catalog = Catalog(projection, symbol, symbol with { VariantId = Net9 });
        var resolution = MarkdownSymbolResolver.Resolve(projection, raw, catalog);
        var metadata = Assert.Single(resolution.Mentions, mention => mention.Origin == MarkdownMentionOrigin.ExplicitMetadata);
        Assert.Equal("documents_symbol", metadata.Relation);
        Assert.Equal(HarnessCertainty.Resolved, metadata.Certainty);
        Assert.Equal(symbol.NodeId, metadata.TargetNodeId);
        Assert.Equal(Net10, metadata.Scope.VariantId);
        var body = Assert.Single(resolution.Mentions, mention => mention.Origin == MarkdownMentionOrigin.BodyText && mention.Token == "App.Service");
        Assert.Equal("mentions_symbol", body.Relation);
        Assert.Equal(HarnessCertainty.Candidate, body.Certainty);
        Assert.Null(body.Scope.VariantId);
        var merged = projection.Graph with
        {
            Nodes = projection.Graph.Nodes.Concat(catalog.Graph.Nodes).ToArray(),
            Variants = catalog.Graph.Variants, SymbolOccurrences = catalog.Graph.SymbolOccurrences
        };
        var projected = MarkdownSymbolResolver.ProjectGraph(merged, resolution);
        Assert.Equal(HarnessCoverage.Partial, projected.Coverage);
        var explicitEdge = Assert.Single(projected.Edges, edge => edge.SourceNodeId == metadata.Id);
        Assert.Equal(Net10, explicitEdge.VariantId);
        Assert.Equal(HarnessIdentity.SymbolOccurrenceId(Workspace, symbol.NodeId, Net10), explicitEdge.TargetOccurrenceId);
        var bodyEdge = Assert.Single(projected.Edges, edge => edge.SourceNodeId == body.Id);
        Assert.Equal(HarnessCertainty.Candidate, bodyEdge.Certainty);
        Assert.Null(bodyEdge.TargetOccurrenceId);
        Assert.Null(bodyEdge.VariantId);
        Assert.DoesNotContain(projected.Edges, edge => edge.SourceNodeId == metadata.Id && edge.VariantId == Net9);

        var incomplete = MarkdownSymbolResolver.Resolve(projection, raw,
            catalog with { Graph = catalog.Graph with { Coverage = HarnessCoverage.Partial } });
        Assert.All(incomplete.Mentions.Where(mention => mention.CandidateNodeIds.Count > 0),
            mention => Assert.Equal(HarnessCertainty.Candidate, mention.Certainty));
        Assert.Null(incomplete.Mentions.Single(mention => mention.Id == metadata.Id).TargetNodeId);
        Assert.Contains("catalog-incomplete", incomplete.Reasons);

        var changedRaw = raw.Replace(Net10, Net9, StringComparison.Ordinal);
        var changedProjection = Parse(changedRaw);
        Assert.NotEqual(projection.Facts.TextHash, changedProjection.Facts.TextHash);
        var changedResolution = MarkdownSymbolResolver.Resolve(changedProjection, changedRaw, catalog);
        Assert.Equal(Net9, changedResolution.Mentions.Single(mention => mention.Origin == MarkdownMentionOrigin.ExplicitMetadata).Scope.VariantId);
        Assert.Throws<ArgumentException>(() => MarkdownSymbolResolver.ProjectGraph(projected, changedResolution));
    }

    [Fact]
    public void RejectsStaleRawSourceWrongBindingAndUnownedCatalogIds()
    {
        var raw = "```csharp\nApp.Service\n```\n";
        var projection = Parse(raw);
        var symbol = Symbol("App.Service", "Service", "T:App.Service", "App");
        var catalog = Catalog(projection, symbol);
        Assert.Throws<ArgumentException>(() => MarkdownSymbolResolver.Resolve(projection, raw + " ", catalog));
        var wrongSource = projection with { Graph = projection.Graph with { Nodes = projection.Graph.Nodes.Select(n =>
            n.Kind == HarnessNodeKind.Document ? n with { Location = n.Location! with { SourceId = "other.md" } } : n).ToArray() } };
        Assert.Throws<ArgumentException>(() => MarkdownSymbolResolver.Resolve(wrongSource, raw, catalog));
        var wrongVersion = projection with { Graph = projection.Graph with { Nodes = projection.Graph.Nodes.Select(n =>
            n.Kind == HarnessNodeKind.Document ? n with { Location = n.Location! with { SourceVersion = "other-version" } } : n).ToArray() } };
        Assert.Throws<ArgumentException>(() => MarkdownSymbolResolver.Resolve(wrongVersion, raw, catalog));
        Assert.Throws<ArgumentException>(() => MarkdownSymbolResolver.Resolve(projection, raw,
            catalog with { Symbols = new[] { symbol with { NodeId = "legacy-opaque-id" } } }));
        Assert.Throws<ArgumentException>(() => MarkdownSymbolResolver.Resolve(projection, raw,
            catalog with { Graph = catalog.Graph with { Nodes = Array.Empty<HarnessNode>() } }));
        Assert.Throws<ArgumentException>(() => MarkdownSymbolResolver.Resolve(projection, raw,
            catalog with { Graph = catalog.Graph with { WorkspaceId = "hw_aaaaaaaaaaaa4aaa8aaaaaaaaaaaaaaa" } }));
        Assert.Throws<OperationCanceledException>(() => MarkdownSymbolResolver.Resolve(projection, raw, catalog,
            cancellationToken: new CancellationToken(true)));
    }

    private static MarkdownGraphProjection Parse(string raw)
        => new LithoSharpMarkdownAdapter().Analyze(new(raw, Workspace, Document, "scope", "readme.md", "version-a", "snapshot-a", 1), true);

    private static MarkdownSymbolCandidate Symbol(string fullName, string shortName, string documentationId, string ns,
        string? variant = null, string project = "src/App/App.csproj")
        => new(HarnessIdentity.LogicalSymbolId(Workspace, ProjectId, "type", documentationId),
            fullName, shortName, documentationId, project, ns, variant);

    private static MarkdownSymbolCatalog Catalog(MarkdownGraphProjection projection, params MarkdownSymbolCandidate[] symbols)
    {
        var nodes = symbols.DistinctBy(s => s.NodeId).Select(s => new HarnessNode(s.NodeId,
            s.DocumentationId?.StartsWith("M:", StringComparison.Ordinal) == true ? HarnessNodeKind.Member : HarnessNodeKind.Type,
            s.FullName, ProjectId, s.SourceId is null ? null : new HarnessLocation(s.SourceId, "code-version", "code-hash", new(0, 1)))).ToArray();
        var occurrences = symbols.Where(s => s.VariantId is not null).Select(s => new HarnessSymbolOccurrence(
            HarnessIdentity.SymbolOccurrenceId(Workspace, s.NodeId, s.VariantId!), s.NodeId, s.VariantId!, null)).ToArray();
        var variants = symbols.Where(s => s.VariantId is not null).DistinctBy(s => s.VariantId).Select(s =>
            new HarnessVariant(s.VariantId!, ProjectId, s.VariantId == Net9 ? "net9.0" : "net10.0", "Debug", null, null, null)).ToArray();
        // The symbol producer's coverage is independent of the Markdown document's pending section identities.
        return new(projection.Graph with { Coverage = HarnessCoverage.CompleteWithinScope,
            Nodes = nodes, SymbolOccurrences = occurrences, Variants = variants }, Array.AsReadOnly(symbols));
    }

    private sealed class CancelingDeclarations(IReadOnlyList<HarnessLocation> items, CancellationTokenSource cancellation)
        : IReadOnlyList<HarnessLocation>
    {
        public int ReadCount { get; private set; }
        public int Count => items.Count;
        public HarnessLocation this[int index] => items[index];
        public IEnumerator<HarnessLocation> GetEnumerator()
        {
            foreach (var item in items)
            {
                ReadCount++;
                cancellation.Cancel();
                yield return item;
            }
        }
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
