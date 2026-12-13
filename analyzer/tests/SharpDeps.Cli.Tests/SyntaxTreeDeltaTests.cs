namespace SharpDeps.Cli.Tests;

using SharpDeps.Analysis.Core.Diagnostics;
using SharpDeps.Index;
using System.Text.Json;
using Xunit;

public sealed partial class IncrementalSyncTests
{
    [Fact]
    public async Task BodyEditReusesUnchangedTreesButPrivateOverloadRebindsUnchangedCallSite()
    {
        using var fixture = new Fixture();
        var token = TestContext.Current.CancellationToken;
        var file = Path.Combine(fixture.Root, "App/App.cs");
        const string source = "partial class App { static int Pick(int value) => System.Math.Max(value, 1); }";
        File.WriteAllText(file, source);
        File.WriteAllText(Path.Combine(fixture.Root, "App/Caller.cs"), """
            using System.Linq;
            partial class App
            {
                int Read(short s, int[] values) => Pick(s) + values.First();
                int Invoke(dynamic other) => other.Read();
            }
            """);
        await fixture.Restore(token);
        var options = fixture.Options;
        using var writer = IndexWriter.Open(fixture.Root, options.IndexPath, options.WorkspaceUuid, true);
        (await CliIndexer.BuildForPublicationAsync(options, null, token)).Publish(writer, token);

        await Verify(source.Replace("Max", "Min"), true);
        await Verify(source.Replace("}", "static int Pick(short value) => value; }"), false);

        async Task Verify(string text, bool reused)
        {
            File.WriteAllText(file, text);
            using var reader = IndexReader.Open(options.IndexPath, options.WorkspaceUuid, token);
            var previous = reader.Snapshot(token);
            var metrics = Path.Combine(fixture.Root, ".sharpdeps", Guid.NewGuid().ToString("N"));
            CliIndexBuild delta;
            using (var run = PhaseMetrics.Start(metrics, "fixture")!)
            {
                delta = await CliIndexer.BuildForPublicationAsync(options, previous, token);
                run.Complete();
            }
            var counts = File.ReadLines(Assert.Single(Directory.GetFiles(metrics, "*.jsonl")))
                .Select(line => JsonElement.Parse(line).GetProperty("payload"))
                .Where(p => p.TryGetProperty("name", out var name) && name.GetString() == "operations.trees-reused");
            Assert.Equal(reused, counts.Any(c => c.GetProperty("value").GetInt32() > 0));
            delta.Publish(writer, token);
            using var actual = IndexReader.Open(options.IndexPath, options.WorkspaceUuid, token);
            var cold = await CliIndexer.BuildForPublicationAsync(options with { AllowSemanticReuse = false },
                previous, token, null, () => Guid.ParseExact(delta.Snapshot.Graph.SnapshotId, "N"));
            var differences = FullBuildOracle.Differences(new(cold.Snapshot, [], [], Environment.ProcessId),
                new(actual.Snapshot(token), [], [], Environment.ProcessId));
            Assert.True(differences.Count == 0, string.Join(Environment.NewLine, differences.Take(10)));
        }
    }
}
