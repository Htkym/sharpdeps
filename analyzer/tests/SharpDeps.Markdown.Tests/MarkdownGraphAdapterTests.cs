namespace SharpDeps.Markdown.Tests;

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SharpDeps.Analysis.Contracts.Harness;
using SharpDeps.Analysis.Core.Identity;

public sealed class MarkdownGraphAdapterTests
{
    private static readonly Guid Workspace = Guid.Parse("11111111-2222-4333-8444-555555555555");
    private static readonly Guid Document = Guid.Parse("aaaaaaaa-bbbb-4ccc-8ddd-eeeeeeeeeeee");
    private static MarkdownGraphRequest Request(string raw) => new(raw, Workspace, Document, "scope", "readme.md", "version-a", "snapshot-a", 1);

    [Fact]
    public void PreparedInputReprojectsTheSameFactsWithNewDocumentAndSectionIdentities()
    {
        var request = Request("\uFEFF---\r\ntitle: intro\r\nsecret: ignored\r\n---\r\n# A &amp; 😀\r\n\r\n`App.Service`\r\n[link](target.md)\r\n~~~csharp\r\nApp.Service\r\n~~~\r\n");
        var adapter = new LithoSharpMarkdownAdapter();
        var prepared = adapter.Prepare(request, true);
        var projected = adapter.Project(request, prepared, true);
        Assert.Equal(JsonSerializer.Serialize(adapter.Analyze(request, true)), JsonSerializer.Serialize(projected));
        Assert.Same(prepared.Facts, projected.Facts);
        Assert.Throws<NotSupportedException>(() => ((IList<MarkdownMetadataValue>)prepared.Attributes).Add(prepared.Attributes[0]));
        Assert.Throws<NotSupportedException>(() => ((IList<string>)prepared.IgnoredMetadataKeys).Clear());

        var rebound = request with
        {
            DocumentUuid = Guid.Parse("bbbbbbbb-cccc-4ddd-8eee-ffffffffffff"), SnapshotId = "snapshot-b", Generation = 2,
            Options = new MarkdownParseOptions(profileId: MarkdownProfile.Documentation),
            SectionTokens = prepared.Facts.Sections.Select((section, index) => (section.LocalKey, Token: "prepared:" + index))
                .ToDictionary(section => section.LocalKey, section => section.Token, StringComparer.Ordinal),
            SectionIdentityTextHash = prepared.Facts.TextHash
        };
        var durable = adapter.Project(rebound, prepared, true);
        Assert.Equal(JsonSerializer.Serialize(adapter.Analyze(rebound, true)), JsonSerializer.Serialize(durable));
        Assert.Same(prepared.Facts, durable.Facts);
        Assert.Same(prepared.Attributes, durable.Attributes);
        Assert.All(durable.Sections, section => Assert.True(section.Durable));
        Assert.Throws<ArgumentException>(() => adapter.Project(rebound with { SectionIdentityTextHash = new string('0', 64) }, prepared, true));
    }

    [Fact]
    public void PreparedInputRejectsChangedSourceOptionsTrustAndCancellation()
    {
        var adapter = new LithoSharpMarkdownAdapter();
        var request = Request("# A\ntext\n");
        var prepared = adapter.Prepare(request, true);
        var mismatches = new[]
        {
            request with { RawText = request.RawText + "changed" },
            request with { WorkspaceUuid = Guid.Parse("22222222-3333-4444-8555-666666666666") },
            request with { ScopeId = "other-scope" },
            request with { SourceId = "other.md" },
            request with { SourceVersion = "version-b" },
            request with { Options = new MarkdownParseOptions(maxInputUtf16: 1048577, profileId: MarkdownProfile.Documentation) },
            request with { Options = new MarkdownParseOptions(maxOutputItems: 131073, profileId: MarkdownProfile.Documentation) },
            request with { Options = new MarkdownParseOptions(maxNestingDepth: 199, profileId: MarkdownProfile.Documentation) },
            request with { Options = new MarkdownParseOptions(maxScanUnits: 16777217, profileId: MarkdownProfile.Documentation) },
            request with { Options = new MarkdownParseOptions(profileId: "commonmark/0.31.2") }
        };
        foreach (var mismatch in mismatches)
            Assert.Throws<ArgumentException>(() => adapter.Project(mismatch, prepared, true));
        foreach (var options in new[] { new MarkdownParseOptions(MarkdownInputKind.Body, profileId: MarkdownProfile.Documentation),
            new MarkdownParseOptions(MarkdownFrontMatterRecovery.TreatAsBody, profileId: MarkdownProfile.Documentation) })
        {
            var changed = request with { Options = options };
            var changedPrepared = adapter.Prepare(changed, true);
            Assert.Throws<ArgumentException>(() => adapter.Project(changed, prepared, true));
            Assert.Throws<ArgumentException>(() => adapter.Project(request, changedPrepared, true));
        }
        Assert.Throws<InvalidOperationException>(() => adapter.Project(request with { ExpectedParserVersion = "other" }, prepared, true));
        Assert.Throws<UnauthorizedAccessException>(() => adapter.Prepare(request, false));
        Assert.Throws<UnauthorizedAccessException>(() => adapter.Project(request, prepared, false));
        Assert.Throws<OperationCanceledException>(() => adapter.Prepare(request, true, new CancellationToken(true)));
        Assert.Throws<OperationCanceledException>(() => adapter.Project(request, prepared, true, new CancellationToken(true)));
    }

    [Theory]
    [InlineData("IReadOnlyState<T>", "LMD006", MarkdownParseStatus.Complete)]
    [InlineData("---\ntitle: value\n", "LMD004", MarkdownParseStatus.Partial)]
    public void NonResourceDiagnosticsMatchOrdinaryAnalysis(string raw, string diagnosticId, MarkdownParseStatus status)
    {
        var request = Request(raw);
        var adapter = new LithoSharpMarkdownAdapter();
        var baseline = adapter.Analyze(request, true);
        var prepared = adapter.Prepare(request, true);
        var projected = adapter.Project(request, prepared, true);

        Assert.Equal(status, projected.Facts.Status);
        Assert.Contains(projected.Facts.Diagnostics, diagnostic => diagnostic.Id == diagnosticId);
        Assert.DoesNotContain(projected.Facts.Diagnostics, diagnostic => diagnostic.Id == "LMD003");
        if (projected.Facts.FrontMatter.State == MarkdownFrontMatterState.Unterminated)
        {
            Assert.Equal<SourceSpan?>(new SourceSpan(raw.Length, 0), projected.Facts.FrontMatter.FailureSpan);
            Assert.Equal<int?>(3, projected.Facts.FrontMatter.FailureLine);
        }
        Assert.Equal(JsonSerializer.Serialize(baseline), JsonSerializer.Serialize(projected));
    }

    [Fact]
    public void KeepsAtomicOriginalEvidenceAndRequiresTextBoundDurableSectionTokens()
    {
        var request = Request("# A &amp; 😀\r\n\r\n[link](target.md)\r\n");
        var adapter = new LithoSharpMarkdownAdapter();
        var projection = adapter.Analyze(request, true);
        var heading = Assert.Single(projection.Facts.Headings);
        var decoded = heading.Text.Text!;
        var mapping = heading.Text.Map(new SourceSpan(decoded.IndexOf('&'), 1));
        var fragment = Assert.Single(mapping.RawFragments);
        Assert.Equal("&amp;", request.RawText.Substring(fragment.Start, fragment.Length));
        Assert.Contains(heading.Text.SourceSegments, s => s.Kind == MarkdownSegmentKind.Atomic);
        var document = Assert.Single(projection.Graph.Nodes, n => n.Kind == HarnessNodeKind.Document);
        Assert.Equal(HarnessIdentity.DocumentId(Workspace, Document), document.Id);
        Assert.Equal(request.RawText.Length, document.Location!.RawSpan!.Value.End);
        Assert.Equal("version-a", document.Location.SourceVersion);
        Assert.All(projection.Sections, s => { Assert.False(s.Durable); Assert.StartsWith("hmdf_", s.NodeId); });
        Assert.Equal(HarnessCoverage.Partial, projection.Graph.Coverage);
        Assert.Contains(projection.Graph.Edges.Where(e => e.Kind == "markdown-link"), e => e.Certainty == HarnessCertainty.Candidate);
        var tokens = projection.Facts.Sections.Select((s, i) => (s.LocalKey, Token: "persisted-fixture:" + i))
            .ToDictionary(s => s.LocalKey, s => s.Token, StringComparer.Ordinal);
        var bound = request with { SectionTokens = tokens, SectionIdentityTextHash = projection.Facts.TextHash, SnapshotId = "snapshot-b", Generation = 2 };
        var durable = adapter.Analyze(bound, true);
        Assert.All(durable.Sections, s => { Assert.True(s.Durable); Assert.StartsWith("hsec_", s.NodeId); });
        Assert.Throws<ArgumentException>(() => adapter.Analyze(bound with { SectionIdentityTextHash = new string('0', 64) }, true));
        if (tokens.Count > 1)
            Assert.Throws<ArgumentException>(() => adapter.Analyze(bound with { SectionTokens = tokens.Keys.ToDictionary(k => k, _ => "same-token") }, true));
        var other = adapter.Analyze(request with { DocumentUuid = Guid.Parse("bbbbbbbb-cccc-4ddd-8eee-ffffffffffff"), SourceId = "other.md" }, true);
        Assert.Equal(projection.Facts.TextHash, other.Facts.TextHash);
        Assert.NotEqual(document.Id, Assert.Single(other.Graph.Nodes, n => n.Kind == HarnessNodeKind.Document).Id);
        Assert.All(other.Graph.Nodes.Where(n => n.Location is not null), n => Assert.Equal("other.md", n.Location!.SourceId));
    }

    [Fact]
    public void RetainsFrontMatterWhitelistFenceBytesAndLinePositionsWithoutExecution()
    {
        var raw = "\uFEFF---\r\ntitle: x\r\ntags: [日本語]\r\nsharpdeps:\r\n  id: explicit-doc\r\n  symbols: [App.Service]\r\nsecret: ignored\r\n---\r\n# Foo\r\n~~~csharp\r\n😀\r\n~~~\r\n";
        var projection = new LithoSharpMarkdownAdapter().Analyze(Request(raw), true);
        Assert.Equal(MarkdownFrontMatterState.Parsed, projection.Facts.FrontMatter.State);
        Assert.Equal(new[] { "title", "tags", "sharpdeps.id", "sharpdeps.symbols" }, projection.Attributes.Select(a => a.Key));
        Assert.Contains("secret", projection.IgnoredMetadataKeys);
        var doc = Assert.Single(projection.Graph.Nodes, n => n.Kind == HarnessNodeKind.Document);
        Assert.Equal("x", doc.Name);
        Assert.Equal(HarnessIdentity.DocumentId(Workspace, Document), doc.Id);
        var fence = Assert.Single(projection.Fences);
        var slice = raw.Substring(fence.Source.ContentSpan.Start, fence.Source.ContentSpan.Length);
        Assert.Contains("😀", slice);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(slice))).ToLowerInvariant(), fence.RawContentHash);
        var line = projection.Facts.GetLinePosition(fence.Source.OpeningMarkerSpan.Start);
        Assert.Equal(raw[..fence.Source.OpeningMarkerSpan.Start].Count(c => c == '\n') + 1, line.Line);
        Assert.Equal(1, line.Column);
        Assert.Contains(projection.SearchFields, s => s.Kind == "metadata:tags" && s.Content.Text == "日本語");
        Assert.Same(fence.Source.Content, Assert.Single(projection.SearchFields, s => s.Kind == "code-fence").Content);
    }

    [Theory]
    [InlineData("sources")]
    [InlineData("'sources'")]
    [InlineData("\"source\\u0073\"")]
    public void OnlyUnambiguousStringSourceIdsResolveExternalFootnotes(string key)
    {
        var raw = $"""
            ---
            {key}:
              - id: design
              - id: repeated
              - id: repeated
              - id: repeated
              - id: 42
            ---
            [^design] [^Design] [^repeated] [^42] [^missing] [^known]
            """;
        var request = Request(raw) with
        {
            Options = new MarkdownParseOptions(profileId: MarkdownProfile.Documentation) { ExternalFootnoteLabels = ["known"] }
        };
        var token = TestContext.Current.CancellationToken;
        var adapter = new LithoSharpMarkdownAdapter();
        var prepared = adapter.Prepare(request, true, token);
        var projection = adapter.Project(request, prepared, true, token);
        var missing = projection.Facts.Diagnostics.Where(d => d.Id == "LMD031").Select(d => d.RawSpan!.Value);
        Assert.Equal(["Design", "repeated", "42", "missing"], missing.Select(s => raw.Substring(s.Start, s.Length)));
        Assert.Throws<ArgumentException>(() => adapter.Project(request with { Options = null }, prepared, true, token));
    }

    [Theory]
    [InlineData(MarkdownInputKind.Document)]
    [InlineData(MarkdownInputKind.Body)]
    public void SourceIdsOutsideTheHeaderDoNotSuppressUnknownFootnotes(MarkdownInputKind kind)
    {
        const string raw = "\uFEFF---\r\ntitle: Example\r\n---\r\nsources:\r\n  - id: wrong\r\n\r\n[^wrong] [^known]";
        var options = new MarkdownParseOptions(inputKind: kind, profileId: MarkdownProfile.Documentation)
        {
            ExternalFootnoteLabels = ["known"]
        };
        var prepared = new LithoSharpMarkdownAdapter().Prepare(Request(raw) with { Options = options }, true,
            TestContext.Current.CancellationToken);
        var missing = Assert.Single(prepared.Facts.Diagnostics, diagnostic => diagnostic.Id == "LMD031");
        Assert.Equal(raw.IndexOf("[^wrong]", StringComparison.Ordinal) + 2, missing.RawSpan!.Value.Start);
        Assert.Equal(options.Hash, prepared.Facts.OptionsHash);
    }

    [Fact]
    public void OnlyDefinedShortcutsBecomeLinksAlongsideExplicitReferences()
    {
        const string raw = """
            Median [25th–75th percentile] and time 7.54 [7.25–7.65] ns. [draft]

            [1], [Known][ok], [Missing](missing.md), [unresolved][absent], [collapsed][]

            [1]: data.md
            [ok]: readme.md
            """;
        var projection = new LithoSharpMarkdownAdapter().Analyze(Request(raw), true, TestContext.Current.CancellationToken);

        Assert.Equal(["data.md", "readme.md", "missing.md", "absent", "collapsed"], projection.Links
            .Where(link => link.Source.Kind != MarkdownLinkKind.ReferenceDefinition)
            .Select(link => link.Source.Target ?? link.Source.ReferenceLabel));
    }

    [Fact]
    public void AssignsAdjacentSectionsAndRetainsUnresolvedReferenceEvidence()
    {
        var projection = new LithoSharpMarkdownAdapter().Analyze(Request("# One\n[a](a.md)\n# Two\n[b][missing]\n"), true);
        Assert.Equal(2, projection.Links.Count);
        Assert.Equal("One", projection.Sections.Single(s => s.NodeId == projection.Links[0].OwnerNodeId).Heading!.Text.Text);
        Assert.Equal("Two", projection.Sections.Single(s => s.NodeId == projection.Links[1].OwnerNodeId).Heading!.Text.Text);
        Assert.Equal(MarkdownLinkResolution.UnresolvedReference, projection.Links[1].Source.Resolution);
        Assert.Equal(HarnessCertainty.Unresolved, projection.Graph.Edges.Single(e => e.Id == projection.Links[1].EdgeId).Certainty);
        var duplicateTokens = projection.Facts.Sections.ToDictionary(s => s.LocalKey, _ => "duplicate-token");
        Assert.Throws<ArgumentException>(() => new LithoSharpMarkdownAdapter().Analyze(
            Request("# One\n[a](a.md)\n# Two\n[b][missing]\n") with
            { SectionTokens = duplicateTokens, SectionIdentityTextHash = projection.Facts.TextHash }, true));
    }

    [Fact]
    public void PreservesAbsentUnknownAndPartialWithoutTreatingThemAsCompleteGraphs()
    {
        var adapter = new LithoSharpMarkdownAdapter();
        var readme = adapter.Analyze(Request("# README\ntext\n"), true);
        Assert.Equal(MarkdownFrontMatterState.Absent, readme.Facts.FrontMatter.State);
        Assert.DoesNotContain(readme.Graph.Nodes, n => n.Kind == HarnessNodeKind.FrontMatter);
        Assert.DoesNotContain(readme.Facts.Diagnostics, d => d.Severity == MarkdownDiagnosticSeverity.Error);
        var invalidMetadata = adapter.Analyze(Request("---\ntitle: first\ntitle: second\n---\n# Fallback\n"), true);
        Assert.Equal(MarkdownFrontMatterState.Invalid, invalidMetadata.Facts.FrontMatter.State);
        Assert.Empty(invalidMetadata.Attributes);
        Assert.Equal("Fallback", Assert.Single(invalidMetadata.Graph.Nodes, n => n.Kind == HarnessNodeKind.Document).Name);
        var failed = adapter.Analyze(Request("\uD800"), true);
        Assert.Equal(MarkdownParseStatus.Failed, failed.Facts.Status);
        Assert.Equal(HarnessCoverage.Failed, failed.Graph.Coverage);
        Assert.Null(failed.Facts.TextHash);
        var limited = adapter.Analyze(Request("# First\n# Second\n") with { Options = new MarkdownParseOptions(maxInputUtf16: 1, profileId: MarkdownProfile.Documentation) }, true);
        Assert.NotEqual(HarnessCoverage.CompleteWithinScope, limited.Graph.Coverage);
    }

    [Fact]
    public void RejectsUntrustedIndexingWrongExpectedStampAndCancellation()
    {
        var adapter = new LithoSharpMarkdownAdapter();
        Assert.Throws<UnauthorizedAccessException>(() => adapter.Analyze(Request("# A\n"), false));
        Assert.Throws<InvalidOperationException>(() => adapter.Analyze(Request("# A\n") with { ExpectedParserVersion = "1/" + new string('0', 64) }, true));
        Assert.Throws<OperationCanceledException>(() => adapter.Analyze(Request("# A\n"), true, new CancellationToken(true)));
    }

    [Fact]
    public void OpaqueGenericInputKeepsPartialMappingAndDurableRawSectionBindings()
    {
        var request = Request("IReadOnlyState<T>");
        var adapter = new LithoSharpMarkdownAdapter();
        var parsed = adapter.Analyze(request, true);
        var sections = MarkdownIdentityMatcher.MatchSections(Workspace, Document, request.RawText, parsed.Facts, null,
            () => Guid.NewGuid().ToString("N"));
        var projected = adapter.Analyze(request with { SectionTokens = sections.SectionTokens,
            SectionIdentityTextHash = sections.TextHash }, true);

        Assert.Equal(MarkdownParseStatus.Complete, projected.Facts.Status);
        Assert.Equal(MarkdownCoverageState.Complete, projected.Facts.Coverage.RawPositions);
        Assert.Equal(MarkdownCoverageState.Partial, projected.Facts.Coverage.DecodedMapping);
        Assert.NotEmpty(projected.Facts.Coverage.UnprojectedRegions);
        Assert.Contains(projected.Facts.Diagnostics, diagnostic => diagnostic.Id == "LMD006");
        Assert.Contains("parser-diagnostic.LMD006", projected.ProjectionReasons);
        Assert.Contains("decoded-mapping-incomplete", projected.ProjectionReasons);
        Assert.Equal(HarnessCoverage.Partial, projected.Graph.Coverage);
        Assert.All(projected.Sections, section => Assert.True(section.Durable));
        Assert.Equal(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(request.RawText))).ToLowerInvariant(), projected.Facts.TextHash);
        var document = Assert.Single(projected.Graph.Nodes, node => node.Kind == HarnessNodeKind.Document);
        Assert.Equal(new HarnessRawSpan(0, request.RawText.Length), document.Location!.RawSpan);
    }
}
