namespace SharpDeps.Query.Tests;

using System.Runtime.InteropServices;
using System.Text.Json;
using SharpDeps.Index;
using Xunit;

public sealed partial class ExplorationTests
{
    [Fact]
    public void PreservesReplayOrderRangesCountsAndBudgets()
    {
        using var fixture = CollectionReplayFixture();
        var (engine, requests, _) = CollectionReplay(fixture);
        var replies = requests.Select(request => engine.Execute(request)).ToArray();
        Assert.Equal(ReplayResults(replies), ReplayResults(requests.Select(request => engine.Execute(request)).ToArray()));
        Assert.Contains("kind=Member callerSymbols=1 callerOccurrences=1 savedCallEdges=2", replies[1].Text);
        Assert.Contains("selectedMembers=", replies[0].Text);
        Assert.NotEmpty(replies[0].Units);
        Assert.Contains(replies[0].Units, unit => unit.Path == Fixture.CorePath);
        Assert.Contains(replies[0].Units, unit => unit.Path == Fixture.PartialPath);
        Assert.NotEmpty(replies[2].OmissionReasons);
        for (var index = 0; index < replies.Length; index++)
        {
            var reply = replies[index];
            Assert.True(reply.Succeeded, reply.Text);
            AssertWireBudget(reply, requests[index].Budget!);
            Assert.Equal(reply.Units.OrderBy(unit => unit.SourceId, StringComparer.Ordinal).ThenBy(unit => unit.Span.Start), reply.Units);
            Assert.All(reply.Units, unit =>
            {
                Assert.True(unit.CompleteSavedRange);
                Assert.Equal(fixture.Sources[unit.Path].Substring(unit.Span.Start, unit.Span.Length), unit.Text);
                Assert.Equal(1 + fixture.Sources[unit.Path][..unit.Span.Start].Count(value => value == '\n'), unit.FirstLine);
            });
        }
    }

    [Fact]
    public void PreservesReplayCancellation()
    {
        using var fixture = CollectionReplayFixture();
        var (_, requests, snapshot) = CollectionReplay(fixture);
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var proofs = 0;
        var workspace = new QueryWorkspace(fixture.Root, _ =>
        {
            if (++proofs == 2) caller.Cancel();
            return new(fixture.Inventory(), true);
        });
        var engine = new ExplorationService(new FixedIndex(snapshot), workspace, true);
        var request = requests[0] with { Freshness = QueryFreshnessPolicy.RequireFresh };
        var reply = engine.Execute(request, caller.Token);
        Assert.Equal(2, proofs);
        Assert.Contains(reply.Errors, error => error.Code == "CANCELLED");
        Assert.Empty(reply.Units);
        AssertWireBudget(reply, request.Budget!);
    }

    public static object MeasureCollectionReplay(string inputPath, string outputPath)
    {
        using var fixture = CollectionReplayFixture();
        var (engine, requests, snapshot) = CollectionReplay(fixture);
        File.WriteAllText(inputPath, JsonSerializer.Serialize(new { fixture.Sources, snapshot, requests }, QueryJson.Options));
        var replies = new ExploreReply[requests.Length];
        for (var warmup = 0; warmup < 12; warmup++) Replay();

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var iteration = 0; iteration < 32; iteration++) Replay();
        var allocatedBytes = GC.GetAllocatedBytesForCurrentThread() - before;

        File.WriteAllText(outputPath, ReplayResults(replies));
        return new { runtime = RuntimeInformation.FrameworkDescription, allocatedBytes };

        void Replay()
        {
            for (var index = 0; index < requests.Length; index++)
                replies[index] = engine.Execute(requests[index]);
        }
    }

    private static Fixture CollectionReplayFixture()
        => new(dense: true, partial: true, format: ExploreFormat.Agent, runPadding: "/* " + new string('r', 500) + " */",
            workspaceUuid: Guid.Parse("75427887-b968-46c5-9057-da123acdb04b"),
            documentUuid: Guid.Parse("c2646433-0409-4086-a081-c972c7ac6225"));

    private static (ExplorationService Engine, ExploreRequest[] Requests, IndexSnapshot Snapshot) CollectionReplay(Fixture fixture)
    {
        var snapshot = fixture.Snapshot with { Graph = fixture.Snapshot.Graph with { Edges =
        [
            .. fixture.Snapshot.Graph.Edges,
            SavedPathEdge(fixture, "replay-caller-a", fixture.Suspect, fixture.RunInt),
            SavedPathEdge(fixture, "replay-caller-b", fixture.Suspect, fixture.RunInt)
        ] } };
        return (new(new FixedIndex(snapshot), new QueryWorkspace(fixture.Root), true),
        [
            fixture.Request(fixture.Occurrence(fixture.Pump)),
            fixture.Request(fixture.Occurrence(fixture.RunInt)),
            fixture.Request(fixture.Occurrence(fixture.Pump), Generous with { MaxChars = 2800, MaxBytes = 8192 })
        ], snapshot);
    }

    private static string ReplayResults(ExploreReply[] replies) => JsonSerializer.Serialize(replies, QueryJson.Options);
}
