using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using SharpDeps.Analysis.Contracts.Harness;
using SharpDeps.Analysis.Core.Identity;
using SharpDeps.Index;
using SharpDeps.Query;

const int WarmupCount = 4;
var session = args[0];
var prefix = args[1];
var measurements = new Dictionary<string, object>(StringComparer.Ordinal);
foreach (var (corpus, word) in new[] { ("ascii", "Pump"), ("bmp", "設定"), ("supplementary", "𠮷野") })
{
    var (snapshot, project, variant) = Create(word, validation: session == "validation");
    if (session == "validation")
    {
        var key = "validate-" + corpus;
        Save(key, "input", snapshot);
        var accepted = Measure(key, 24, _ =>
        {
            IndexSnapshotValidator.Validate(snapshot);
            return true;
        });
        Save(key, "output", accepted);
        continue;
    }

    IndexSnapshotValidator.Validate(snapshot);
    var first = "lexical-first-" + corpus;
    Save(first, "input", snapshot);
    const int coldCount = 12;
    var coldInputs = Enumerable.Range(0, coldCount + WarmupCount)
        .Select(_ => new ExplorationSnapshot(snapshot, default)).ToArray();
    var cold = Measure(first, coldCount, iteration => coldInputs[iteration].GetSearchIndex(default));
    var entries = cold.Search.Values.OrderBy(entry => entry.Node.Id, StringComparer.Ordinal)
        .Select(entry => new { entry.Node.Id, entry.NameWords, entry.SignatureWords, entry.ContextWords }).ToArray();
    Save(first, "output", new
    {
        entries,
        wordHits = cold.Words.GetValueOrDefault(word, []).Select(node => node.Id).Order(StringComparer.Ordinal).ToArray()
    });

    var keyCached = "search-cached-" + corpus;
    var request = new ExploreRequest(word, project, variant, Budget: new(MaxMilliseconds: 30000),
        Format: ExploreFormat.Agent) { ResponseMode = ExploreResponseMode.Overview };
    var ranked = request with { Query = "HTTP Server2" };
    var correction = corpus == "supplementary" ? request with { Query = "𠮷" } : null;
    Save(keyCached, "input", new { snapshot, request, ranked, correction });
    var engine = new ExplorationService(new ReplayIndex(snapshot));
    var result = Measure(keyCached, 12, _ => new
    {
        exact = engine.Execute(request),
        ranked = engine.Execute(ranked),
        correction = correction is null ? null : engine.Execute(correction)
    });
    if (!result.exact.Succeeded || !result.ranked.Succeeded) throw new InvalidOperationException(result.ranked.Text);
    Save(keyCached, "output", result);
}
Console.WriteLine(JsonSerializer.Serialize(new { runtime = RuntimeInformation.FrameworkDescription, measurements }));

T Measure<T>(string key, int count, Func<int, T> run)
{
    var result = run(0);
    for (var iteration = 1; iteration < WarmupCount; iteration++) result = run(iteration);
    var start = Stopwatch.GetTimestamp();
    var allocated = GC.GetAllocatedBytesForCurrentThread();
    for (var iteration = WarmupCount; iteration < WarmupCount + count; iteration++) result = run(iteration);
    var allocatedBytes = GC.GetAllocatedBytesForCurrentThread() - allocated;
    measurements.Add(key, new { milliseconds = Stopwatch.GetElapsedTime(start).TotalMilliseconds, allocatedBytes });
    return result;
}

void Save<T>(string key, string suffix, T value)
    => File.WriteAllText(prefix + "-" + key + "-" + suffix + ".json", JsonSerializer.Serialize(value, QueryJson.Options));

static (IndexSnapshot Snapshot, string Project, string Variant) Create(string word, bool validation)
{
    var uuid = Guid.Parse("d0045d27-d98f-4275-9b03-5aebe515dd0b");
    var root = HarnessIdentity.WorkspaceId(uuid);
    var project = HarnessIdentity.ProjectId(uuid, "TextReplay.csproj");
    var variant = HarnessIdentity.VariantId(uuid, project, "net11.0", "Release");
    var nodes = new List<HarnessNode>
    {
        new(root, HarnessNodeKind.Workspace, "Text replay", null, null),
        new(project, HarnessNodeKind.Project, "TextReplay", root, null)
    };
    var occurrences = new List<HarnessSymbolOccurrence>();
    var rows = new List<IndexSearchText>();
    var longText = string.Concat(Enumerable.Repeat(word, 512));
    for (var index = 0; index < 320; index++)
    {
        var name = index == 0 ? "Demo." + word
            : index == 1 && word == "𠮷野" ? "Demo.Lookup_𠮷_Adapter"
            : "Demo.Get_" + word + "_HTTPServer2_" + index.ToString(CultureInfo.InvariantCulture);
        var signature = "T:" + name;
        var id = HarnessIdentity.LogicalSymbolId(uuid, project, "type", signature);
        nodes.Add(new(id, HarnessNodeKind.Type, name, project, null, signature));
        occurrences.Add(new(HarnessIdentity.SymbolOccurrenceId(uuid, id, variant), id, variant, null));
        rows.Add(new(id, name, signature, "", validation ? longText : "", ""));
    }

    return (new(new(HarnessGraphContract.Format, HarnessGraphContract.SchemaVersion, HarnessGraphContract.IdentityVersion,
        root, "text-replay", 1, HarnessCoverage.CompleteWithinScope,
        [new(variant, project, "net11.0", "Release", null, null, null)], nodes, occurrences, [], [], null),
        [], [], [], rows), project, variant);
}

sealed class ReplayIndex(IndexSnapshot snapshot) : IQueryIndex
{
    public IndexSnapshot Snapshot => snapshot;
    public IReadOnlyList<IndexSearchHit> Search(string literal, int limit) => [];
}
