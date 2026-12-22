namespace SharpDeps.Markdown.Tests;

using SharpDeps.Analysis.Contracts.Harness;
using SharpDeps.Analysis.Markdown;
using Syntamark;
using Xunit;

public sealed class MarkdownConformanceTests
{
    private static MarkdownGraphRequest Input(string raw) =>
        new(raw, Guid.NewGuid(), Guid.NewGuid(), "docs", "guide.md", "7", "snapshot", 1);

    [Fact]
    public void DocumentationFactsKeepRawTextAndSectionOwnership()
    {
        const string raw = "\uFEFF---\r\ntitle: Guide\r\n---\r\n[before](other.md)\r\n\r\n# A &amp; 😀\r\n\r\n`Panel.Start` [self](#a--)\r\n\r\n~~~cs\r\nx\r\n~~~\r\n";
        var adapter = new LithoSharpMarkdownAdapter();
        var request = Input(raw);
        var prepared = adapter.Prepare(request, true);
        var projection = adapter.Project(request, prepared, true);
        var facts = projection.Facts;
        Assert.Same(prepared.Facts, facts);
        Assert.Equal(new HarnessMarkdownIdentity(SyntamarkInfo.ParserVersion, "4.0", "syntamark/4",
            new MarkdownParseOptions(profileId: MarkdownProfile.Documentation).Hash), projection.Graph.Markdown);
        Assert.Equal("Guide", Assert.Single(projection.Attributes).Source.Value);
        var heading = Assert.Single(facts.Headings);
        Assert.Equal("A & 😀", heading.Text.Text);
        Assert.Equal("a--", heading.Slug);
        Assert.Same(heading, facts.ResolveAnchor("#a--"));
        var entity = Assert.Single(heading.Text.Map(new SourceSpan(2, 1)).RawFragments);
        Assert.Equal("&amp;", raw[entity.Start..entity.End]);
        var preamble = Assert.Single(projection.Sections, s => s.Source.LocalKey == "preamble");
        var section = Assert.Single(projection.Sections, s => s.Heading == heading);
        Assert.Equal(preamble.NodeId, projection.Links[0].OwnerNodeId);
        Assert.Equal(section.NodeId, projection.Links[1].OwnerNodeId);
        Assert.Equal(section.NodeId, Assert.Single(projection.Fences).OwnerNodeId);
        var code = Assert.Single(facts.CodeSpans);
        Assert.Equal(section.Source.LocalKey, code.SectionLocalKey);
        Assert.Equal("`Panel.Start`", raw[code.RawSpan.Start..code.RawSpan.End]);
        Assert.Equal(code.Code, raw[code.ContentSpan.Start..code.ContentSpan.End]);
    }

    [Fact]
    public void IncompleteRevisionCannotReplaceTheLastCommittedInput()
    {
        var request = Input("# Start\n\n[link](target.md)\n");
        var cache = new MarkdownPreparedCache();
        using var first = cache.BeginUpdate();
        var complete = first.Prepare(request, true, out _);
        Assert.True(first.Adopt());
        using var candidate = cache.BeginUpdate();
        var limited = request with { SourceVersion = "8", Generation = 2,
            Options = new MarkdownParseOptions(maxOutputItems: 1, profileId: MarkdownProfile.Documentation) };
        var input = candidate.Prepare(limited, true, out var hit);
        Assert.False(hit);
        var result = new LithoSharpMarkdownAdapter().Project(limited, input, true);
        Assert.NotEqual(HarnessCoverage.CompleteWithinScope, result.Graph.Coverage);
        Assert.NotEqual(MarkdownParseStatus.Complete, result.Facts.Status);
        Assert.Contains(result.Facts.Diagnostics, d => d.Id == "LMD003" && d.Origin == "resource");
        Assert.Contains("parser-diagnostic.LMD003", result.ProjectionReasons);
        Assert.False(MarkdownIdentityMatcher.HasCompleteSectionStructure(result.Facts));
        Assert.True(candidate.Adopt());
        using var next = cache.BeginUpdate();
        Assert.Same(complete, next.Prepare(request, true, out hit));
        Assert.True(hit);
        Assert.Throws<OperationCanceledException>(() => next.Prepare(limited, true, out _, new(true)));
        Assert.Throws<ArgumentException>(() => new LithoSharpMarkdownAdapter().Project(limited, complete, true));
    }

    [Fact]
    public void DuplicatesAndSuffixCollisionsUseThePublishedHeadingIds()
    {
        var graph = new LithoSharpMarkdownAdapter().Analyze(Input("# Same\n# Same\n# Same-1\n# Same\n# 確認\n\n[ref][id]\n\n[id]: target.md\n\n[empty]()"), true);
        Assert.Equal(["same", "same-1", "same-1-1", "same-2", "確認"],
            graph.Graph.Nodes.Where(n => n.Anchor != null).Select(n => n.Anchor));
        var targets = graph.Links.Where(l => l.Source.Kind != MarkdownLinkKind.ReferenceDefinition).Select(l => l.Source).ToArray();
        Assert.Equal(["target.md", ""], targets.Select(t => t.Target));
        Assert.Equal(0, targets[1].TargetRawSpan!.Value.Length);
        Assert.Null(graph.Facts.ResolveAnchor("#Same"));
        Assert.Same(graph.Facts.Headings[^1], graph.Facts.ResolveAnchor("#%E7%A2%BA%E8%AA%8D"));
    }
}
