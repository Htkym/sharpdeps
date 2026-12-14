namespace SharpDeps.Cli.Tests;

using Microsoft.Data.Sqlite;
using SharpDeps.Index;
using Xunit;

public sealed partial class IncrementalSyncTests
{
    [Fact]
    public async Task StableFactsRebindHashesButAChangedCallReplacesTheEdge()
    {
        using var fixture = new Fixture();
        var token = TestContext.Current.CancellationToken;
        var app = Path.Combine(fixture.Root, "App", "App.cs");
        void Edit(string operation, int number) => File.WriteAllText(app,
            $"class App {{ public int Use() => System.Math.{operation}(Library.Read(), {number}); }}");
        Edit("Max", 1);
        await fixture.Restore(token);
        var options = fixture.Options;
        using var writer = IndexWriter.Open(fixture.Root, options.IndexPath, options.WorkspaceUuid, true);
        var initial = await CliIndexer.BuildForPublicationAsync(options, null, token);
        initial.Publish(writer, token);
        using var executor = new CoordinatorExecutor(writer);
        foreach (var (method, value, unchanged) in new[] { ("Max", 2, true), ("Min", 2, false) })
        {
            Edit(method, value);
            var update = IncrementalSyncPlanner.Plan(new(options, false), token);
            var delta = await executor.BuildAsync(update, token);
            Assert.Equal("tier1a-local", delta.SyncMode);
            delta.Publish(writer, token);
            delta.AdoptCommittedState!();
            delta.DiscardPreparedState!();
            using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = options.IndexPath, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = "SELECT COUNT(*) FROM meta WHERE key='rebound_sources'";
            Assert.Equal(1L, command.ExecuteScalar());
            command.CommandText = "SELECT count(*) FROM meta WHERE key GLOB 'body:*'";
            Assert.Equal(unchanged ? 0L : 1L, command.ExecuteScalar());
            using var actual = IndexReader.Open(options.IndexPath, options.WorkspaceUuid, token);
            var cold = await CliIndexer.BuildForPublicationAsync(options with { AllowSemanticReuse = false },
                initial.Snapshot, token, null, () => Guid.ParseExact(delta.Snapshot.Graph.SnapshotId, "N"));
            var differences = FullBuildOracle.Differences(new(cold.Snapshot, [], [], Environment.ProcessId),
                new(actual.Snapshot(token), [], [], Environment.ProcessId));
            Assert.True(differences.Count == 0, string.Join(Environment.NewLine, differences.Take(10)));
        }
    }
}
