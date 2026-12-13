namespace SharpDeps.Cli.Tests;

using SharpDeps.Index;
using Xunit;

public sealed partial class IncrementalSyncTests
{
    [Fact]
    public async Task PlannedMarkdownAppendMatchesColdPublicationAndRejectsStaleInput()
    {
        using var fixture = new Fixture();
        var token = TestContext.Current.CancellationToken;
        await fixture.Restore(token);
        var options = fixture.Options;
        using var writer = IndexWriter.Open(fixture.Root, options.IndexPath, options.WorkspaceUuid, true);
        var full = await CliIndexer.BuildForPublicationAsync(options, null, token);
        full.Publish(writer, token);
        using var executor = new CoordinatorExecutor(writer);
        var path = Path.Combine(fixture.Root, "Guide.md");
        File.AppendAllText(path, "\r\nCheckpointPhrase 保存しました。\r\n");
        var planned = IncrementalSyncPlanner.Plan(new(options, false), token);
        var stale = await executor.BuildAsync(planned, token);
        File.AppendAllText(path, "\nSecondParagraph\n");
        Assert.Equal("SOURCE_CHANGED_SINCE_STAGING", Assert.Throws<IndexStoreException>(() => stale.Publish(writer, token)).Code);
        stale.DiscardPreparedState!();

        var delta = await executor.BuildAsync(IncrementalSyncPlanner.Plan(new(options, false), token), token);
        Assert.Equal("markdown-delta", delta.SyncMode);
        Assert.Equal(1, delta.MarkdownPrepareCalls);
        Assert.NotEmpty(full.Snapshot.Graph.LegacyReferences);
        Assert.Empty(delta.Snapshot.Graph.LegacyReferences);
        Assert.NotEmpty(delta.Snapshot.SearchText);
        Assert.All(delta.Snapshot.SearchText, field => Assert.Equal("Guide.md", field.Path));
        delta.Publish(writer, token);
        delta.AdoptCommittedState!();
        delta.DiscardPreparedState!();
        using var actual = IndexReader.Open(options.IndexPath, options.WorkspaceUuid, token);
        var oracle = options with { IndexPath = Path.Combine(fixture.Root, ".sharpdeps", "oracle.sqlite"), AllowSemanticReuse = false };
        var snapshotId = Guid.ParseExact(delta.Snapshot.Graph.SnapshotId, "N");
        var cold = await CliIndexer.BuildForPublicationAsync(oracle, full.Snapshot, token, null, () => snapshotId);
        using var oracleWriter = IndexWriter.Open(fixture.Root, oracle.IndexPath, options.WorkspaceUuid, true);
        oracleWriter.WriteFull(cold.Snapshot, token, cold.VerifySelection);
        using var expected = IndexReader.Open(oracle.IndexPath, options.WorkspaceUuid, token);
        Assert.Equal(ReadGraph(oracle.IndexPath), ReadGraph(options.IndexPath));
        var matches = expected.Search("CheckpointPhrase", token: token);
        Assert.NotEmpty(matches);
        Assert.Equal(matches, actual.Search("CheckpointPhrase", token: token));
        var differences = FullBuildOracle.Differences(new(expected.Snapshot(token), [], [], Environment.ProcessId),
            new(actual.Snapshot(token), [], [], Environment.ProcessId));
        Assert.True(differences.Count == 0, string.Join(Environment.NewLine, differences.Take(20)));
    }
}
