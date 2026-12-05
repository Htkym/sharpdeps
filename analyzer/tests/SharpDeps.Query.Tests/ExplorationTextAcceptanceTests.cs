namespace SharpDeps.Query.Tests;

using Xunit;

public sealed partial class ExplorationTests
{
    [Fact]
    public void FindsSupplementaryPlaneWords()
    {
        using var fixture = new Fixture(format: ExploreFormat.Agent);
        var snapshot = fixture.Snapshot with { Graph = fixture.Snapshot.Graph with
        {
            Nodes = fixture.Snapshot.Graph.Nodes.Select(node => node.Id == fixture.RunInt
                ? node with { Name = "Lookup_𠮷野_Handler", Signature = "Lookup_𠮷野_Handler(int value)" } : node).ToArray()
        } };
        var token = TestContext.Current.CancellationToken;
        Assert.Equal(new[] { "𠮷", "𠮷野", "Pump" }, ExplorationSnapshot.Terms("𠮷 𠮷野 Pump"));
        var lexical = new ExplorationSnapshot(snapshot, token).GetSearchIndex(token);
        Assert.Contains(lexical.Words["𠮷野"], node => node.Id == fixture.RunInt);
        Assert.False(lexical.Words.ContainsKey("野"));
        var reply = new ExplorationService(new FixedIndex(snapshot), new QueryWorkspace(fixture.Root), true)
            .Execute(fixture.Request("𠮷野"), token);
        Assert.True(reply.Succeeded, reply.Text);
        Assert.Contains(reply.Units, unit => unit.SymbolIds.Contains(fixture.RunInt));
    }

    [Fact]
    public void PreservesAsciiRankingCancellationAndUtf16Units()
    {
        var token = TestContext.Current.CancellationToken;
        Assert.Equal(new[] { "HTTP", "Server2", "FA", "read", "Only" },
            ExplorationSnapshot.Components("HTTPServer2FA_readOnly", token));
        Assert.Equal(new[] { "𐐨", "𐐀", "𠮷野", "A", "B" },
            ExplorationSnapshot.Components("𐐨𐐀_𠮷野😀A\uD842B", token));
        using var stopped = CancellationTokenSource.CreateLinkedTokenSource(token);
        stopped.Cancel();
        Assert.Throws<OperationCanceledException>(() => ExplorationSnapshot.Components("", stopped.Token));

        using var fixture = new Fixture(format: ExploreFormat.Agent);
        var reply = fixture.Engine().Execute(fixture.Request("Pump.Run"), token);
        Assert.True(reply.Succeeded, reply.Text);
        var unit = Assert.Single(reply.Units, unit => unit.SymbolIds.Contains(fixture.RunInt));
        Assert.Contains("😀", unit.Text);
        Assert.Equal(fixture.Sources[unit.Path].Substring(unit.Span.Start, unit.Span.Length), unit.Text);
        Assert.Equal(unit.Text.Length, unit.Span.Length);
        Assert.Throws<ArgumentException>(() => fixture.Engine().Execute(fixture.Request(string.Concat(Enumerable.Repeat("𠮷", 513))), token));
    }
}
