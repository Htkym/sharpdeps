using System.Diagnostics;
using System.Text.Json;
using SharpDeps.Analysis.Markdown;
using Syntamark;

var adapter = new LithoSharpMarkdownAdapter();
var workspace = Guid.NewGuid();
var requests = Directory.GetFiles(args.Single(), "guide-*.md").Order(StringComparer.Ordinal)
    .Select(path => new MarkdownGraphRequest(File.ReadAllText(path), workspace, Guid.NewGuid(),
        "guides", Path.GetFileName(path), "1", "sample", 1)).ToArray();
if (requests.Length != 45 || requests.Sum(r => r.RawText.Length) != 96946)
    throw new InvalidDataException("Expected the original 45 Japanese guides.");
#if LEGACY
var options = new MarkdownParseOptions();
#else
var options = new MarkdownParseOptions(profileId: MarkdownProfile.Documentation);
#endif
var prepared = new MarkdownPreparedInput[requests.Length];
var partial = new MarkdownAnalysisResult[requests.Length];
Measure("prepare", i => prepared[i] = adapter.Prepare(requests[i], true));
var facts = prepared.Select(item => item.Facts).ToArray();
var projections = requests.Select((request, i) => adapter.Project(request, prepared[i], true)).ToArray();
var counts = new
{
    headings = facts.Sum(f => f.Headings.Count),
    links = facts.Sum(f => f.Links.Count),
    fences = facts.Sum(f => f.Fences.Count),
#if LEGACY
    inline = prepared.Sum(p => p.SyntaxRoot!.DescendantsAndSelf().Count(n => n.Kind == MarkdownSyntaxKind.CodeSpan)),
#else
    inline = facts.Sum(f => f.CodeSpans.Count),
#endif
    projectedHeadings = projections.Sum(p => p.Sections.Count(s => s.Heading != null)),
    projectedLinks = projections.Sum(p => p.Links.Count),
    projectedFences = projections.Sum(p => p.Fences.Count),
    diagnostics = facts.Sum(f => f.Diagnostics.Count),
    limits = facts.Sum(f => f.Diagnostics.Count(d => d.Id == "LMD003"))
};
Console.WriteLine(JsonSerializer.Serialize(counts));
if (facts.Any(f => f.Status != MarkdownParseStatus.Complete) ||
    counts is not { headings: 180, links: 111, fences: 45, inline: 45, projectedHeadings: 180,
        projectedLinks: 111, projectedFences: 45, limits: 0 })
    throw new InvalidDataException("Unexpected facts in prepared guide data.");
Measure("headings_links", i => partial[i] = MarkdownParser.Analyze(requests[i].RawText,
    MarkdownAnalysisParts.Headings | MarkdownAnalysisParts.Links, "guides", requests[i].SourceId, "1", options));
if (partial.Sum(p => p.Headings!.Count) != 180 || partial.Sum(p => p.Links!.Count) != 111
    || partial.Any(p => p.Status != MarkdownParseStatus.Complete || p.Diagnostics.Any(d => d.Id == "LMD003")))
    throw new InvalidDataException("Unexpected selective analysis results.");

void Measure(string operation, Action<int> analyze)
{
    for (var pass = -5; pass < 20; pass++)
    {
        var before = GC.GetAllocatedBytesForCurrentThread();
        var start = Stopwatch.GetTimestamp();
        for (var i = 0; i < requests.Length; i++) analyze(i);
        var elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Console.WriteLine(JsonSerializer.Serialize(new { operation, pass, elapsed, allocated }));
    }
}
