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

    [Theory]
    [InlineData("設定")]
    [InlineData("𠮷野")]
    [InlineData("設9")]
    [InlineData("𠮷𝟡")]
    public void CompleteUnicodeNamePhrasesSurviveAndOutrankPartialExactMatches(string word)
    {
        using var fixture = new Fixture(format: ExploreFormat.Agent);
        var name = $"Order_{word}";
        var snapshot = RankingSnapshot(fixture,
            (fixture.RunInt, "Order", "M:Demo.Pump.Order()"),
            (fixture.RunString, name, $"M:Demo.Pump.{name}()"));
        var engine = new ExplorationService(new FixedIndex(snapshot));
        var token = TestContext.Current.CancellationToken;
        AssertRankingSelectors(engine.Execute(fixture.Request($"Order {word}", Generous with { MaxNodes = 2 }), token),
            fixture.Occurrence(fixture.RunInt), fixture.Occurrence(fixture.RunString));
        AssertRankingSelectors(engine.Execute(fixture.Request($"Order {word}", Generous with { MaxNodes = 1 }), token),
            fixture.Occurrence(fixture.RunString));
    }

    [Theory]
    [InlineData("設定")]
    [InlineData("𠮷野")]
    [InlineData("設9")]
    [InlineData("𠮷𝟡")]
    public void UnicodeIdentifierWildcardsMatchPrefixesAndSuffixes(string literal)
    {
        using var fixture = new Fixture(format: ExploreFormat.Agent);
        var snapshot = RankingSnapshot(fixture,
            (fixture.RunInt, $"{literal}Loader", $"M:Demo.Pump.{literal}Loader()"),
            (fixture.RunString, $"Load{literal}", $"M:Demo.Pump.Load{literal}()"));
        var engine = new ExplorationService(new FixedIndex(snapshot));
        var token = TestContext.Current.CancellationToken;
        AssertRankingSelectors(engine.Execute(fixture.Request($"{literal}*", Generous), token), fixture.Occurrence(fixture.RunInt));
        AssertRankingSelectors(engine.Execute(fixture.Request($"*{literal}", Generous), token), fixture.Occurrence(fixture.RunString));
    }

    [Theory]
    [InlineData("設")]
    [InlineData("𠮷")]
    public void UnicodeIdentifierWildcardsRequireTwoScalars(string literal)
    {
        using var fixture = new Fixture();
        var token = TestContext.Current.CancellationToken;
        var engine = fixture.Engine();
        Assert.Throws<ArgumentException>(() => engine.Execute(fixture.Request($"{literal}*"), token));
        Assert.Throws<ArgumentException>(() => engine.Execute(fixture.Request($"*@{literal}"), token));
    }

    [Theory]
    [InlineData("設")]
    [InlineData("𠮷")]
    [InlineData("9")]
    [InlineData("𝟡")]
    public void UnicodeIdentifierCharactersPreventMaskingAPartialDeclaration(string suffix)
    {
        using var fixture = new Fixture();
        var snapshot = RankingSnapshot(fixture,
            (fixture.Pump, "Demo.Pump", $"T:Demo.Pump{suffix}"));
        var token = TestContext.Current.CancellationToken;
        var lexical = new ExplorationSnapshot(snapshot, token).GetSearchIndex(token);
        Assert.Contains("Demo", lexical.Search[fixture.Pump].SignatureWords);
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
