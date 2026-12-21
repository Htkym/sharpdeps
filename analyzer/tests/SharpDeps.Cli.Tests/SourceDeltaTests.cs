namespace SharpDeps.Cli.Tests;

using Microsoft.Data.Sqlite;
using SharpDeps.Index;
using Xunit;

public sealed partial class IncrementalSyncTests
{
    [Fact]
    public async Task AlternatingCallsReplaceOnlyTheTwoChangedSourcePartitions()
    {
        using var fixture = new Fixture();
        var options = fixture.Options;
        var token = TestContext.Current.CancellationToken;
        var paths = new[] { "Alpha", "Beta" };
        void Write(string name, string target, string line) =>
            File.WriteAllText(Path.Combine(fixture.Root,"App",name+".cs"),
                $"class {name} {{ int First() => 1; int Second() => 2; public int Run() => {line}{target}(); }}");
        foreach (var name in paths) Write(name,"First","");
        await fixture.Restore(token);
        using var writer = IndexWriter.Open(fixture.Root, options.IndexPath, options.WorkspaceUuid, true);
        using var executor = new CoordinatorExecutor(writer);
        var baseline = await CliIndexer.BuildForPublicationAsync(options,null,token);
        baseline.Publish(writer,token);
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = options.IndexPath, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        db.Open();
        using var count = db.CreateCommand();
        count.CommandText = "SELECT count(*) FROM source_partitions";
        for (var i = 0; i < 22; i++)
        {
            var name = paths[i % paths.Length];
            var target = (i / 2) % 2 == 0 ? "Second" : "First";
            Write(name,target,i % 3 == 0 ? "\n  " : "");
            var update = await executor.BuildAsync(IncrementalSyncPlanner.Plan(new(options,false),token),token);
            Assert.Equal("tier1a-local",update.SyncMode);
            try
            {
                update.Publish(writer,token);
                update.AdoptCommittedState?.Invoke();
            }
            finally { update.DiscardPreparedState?.Invoke(); }
            Assert.Equal(Math.Min(i+1,2),(long)count.ExecuteScalar()!);
            string Incoming(string method) => IndexTools.Query(fixture.Root,options.IndexPath,"relations",
                System.Text.Json.JsonSerializer.SerializeToElement(new { workspaceUuid = options.WorkspaceUuid,
                    symbol = name+"."+method, direction = "incoming", edgeKinds = new[] { "calls" } }),false,token);
            Assert.Contains(name+".Run",Incoming(target));
            Assert.DoesNotContain(name+".Run",Incoming(target == "First" ? "Second" : "First"));
        }
        using var final = IndexReader.Open(options.IndexPath,options.WorkspaceUuid,token);
        var saved = final.Snapshot(token);
        var cold = await CliIndexer.BuildForPublicationAsync(options with { AllowSemanticReuse = false },
            baseline.Snapshot,token,null,() => Guid.ParseExact(saved.Graph.SnapshotId,"N"));
        var differences = FullBuildOracle.Differences(new(cold.Snapshot,[],[],Environment.ProcessId),
            new(saved,[],[],Environment.ProcessId));
        Assert.True(differences.Count == 0,string.Join(Environment.NewLine,differences.Take(10)));
    }

    [Fact]
    public async Task RepeatedBodyEditsKeepTheOtherPartialDeclarationAndUnaffectedCalls()
    {
        using var fixture = new Fixture();
        var token = TestContext.Current.CancellationToken;
        var options = fixture.Options;
        var source = Path.Combine(fixture.Root, "App/App.cs");
        File.WriteAllText(Path.Combine(fixture.Root, "App/Other.cs"), "partial class App { int Read() => Calculate(1); }");
        var calls = string.Concat(Enumerable.Repeat("n = System.Math.Abs(n);\n", 540));
        void Edit(string expression) => File.WriteAllText(source, $$"""
            partial class App
            {
                int Calculate(int n)
                {
                    n = System.Math.Abs(n);
                    n = {{expression}};
                    {{calls}}
                    return n;
                }
            }
            """);
        Edit("System.Math.Abs(n)");
        await fixture.Restore(token);
        using var writer = IndexWriter.Open(fixture.Root, options.IndexPath, options.WorkspaceUuid, true);
        using var executor = new CoordinatorExecutor(writer);
        var initial = await CliIndexer.BuildForPublicationAsync(options, null, token);
        initial.Publish(writer, token);

        foreach (var expression in new[] { "System.Math.Abs(System.Math.Abs(n))", "n", "System.Math.Abs(n)" })
        {
            Edit(expression);
            var metrics = Path.Combine(fixture.Root, ".sharpdeps", Guid.NewGuid().ToString("N"));
            using (var run = SharpDeps.Analysis.Core.Diagnostics.PhaseMetrics.Start(metrics, "fixture")!)
            {
                var update = await executor.BuildAsync(IncrementalSyncPlanner.Plan(new(options, false), token), token);
                try
                {
                    update.Publish(writer, token);
                    update.AdoptCommittedState?.Invoke();
                }
                finally { update.DiscardPreparedState?.Invoke(); }
                run.Complete();
            }
            Assert.Contains("graph.files-replaced", PositiveCounters(metrics));
            using var reader = IndexReader.Open(options.IndexPath, options.WorkspaceUuid, token);
            var saved = reader.Snapshot(token);
            var cold = await CliIndexer.BuildForPublicationAsync(options with { AllowSemanticReuse = false },
                initial.Snapshot, token, null, () => Guid.ParseExact(saved.Graph.SnapshotId, "N"));
            var differences = FullBuildOracle.Differences(new(cold.Snapshot, [], [], Environment.ProcessId),
                new(saved, [], [], Environment.ProcessId));
            Assert.True(differences.Count == 0, string.Join(Environment.NewLine, differences.Take(10)));
        }
    }

    [Fact]
    public async Task SourceEditsPreservePhysicalSpansAndRebindMarkdownDocumentationIds()
    {
        using var fixture = new Fixture();
        var token = TestContext.Current.CancellationToken;
        var options = fixture.Options;
        var source = Path.Combine(fixture.Root, "App/App.cs");
        var guide = Path.Combine(fixture.Root, "Guide.md");
        const string initial = """
            #nullable enable
            class App
            {
                string Read(string text) => Echo(text);
                static string Echo(string value) => value;
                string? Maybe(string? optional) => Accept(optional);
                static string? Accept(string? item) => item;
            }
            """;
        File.WriteAllText(source, initial);
        File.WriteAllText(Path.Combine(fixture.Root, "App/.editorconfig"), "root = true\n[*.cs]\ndotnet_diagnostic.CS8602.severity = error\n");
        File.WriteAllText(guide, "---\nsharpdeps:\n  symbols:\n    - documentationId: M:System.String.TrimEnd\n---\n# Guide\n");
        await fixture.Restore(token);
        using var writer = IndexWriter.Open(fixture.Root, options.IndexPath, options.WorkspaceUuid, true);
        using var executor = new CoordinatorExecutor(writer);
        (await CliIndexer.BuildForPublicationAsync(options, null, token)).Publish(writer, token);
        await Verify(initial.Replace("Echo(text)", "Echo(text.Trim())"), 1);
        await Verify(File.ReadAllText(guide) + "\n## Examples\n", 1, markdown: true);
        await Verify(initial.Replace("Echo(text)", "Echo(text.TrimStart())"), 1);
        await Verify(initial, 1);
        await Verify(File.ReadAllText(guide) + "\n## Trimming\n\nUse `Trim`.\n", 1, markdown: true);
        await Verify(initial.Replace("Echo(text)", "Echo(text.Trim())"), 0);
        await Verify(initial.Replace("Echo(text)", "Echo(text.TrimEnd())"), 0);
        await Verify(initial, 0);
        await Verify(initial.Replace("Accept(optional)", "Accept(optional.Trim())"), 0, error: true);
        await Verify(initial, 0);
        var split = initial.Replace("Echo(text)", "Echo(\u2028text)");
        await Verify(split, 0);
        await Verify(split.Replace('\u2028', '\n'), 0);

        const string returns = """
            using System;
            class App
            {
                static string Echo(string value) => value;
                string Show() => Echo("value");
                string Slice() => Echo("another");
                string Sample(string value) => value.Substring(0);
                string Shadow(int StringComparison) => Echo("other");
                string Existing(string value) => value.Replace("a", "b", StringComparison.Ordinal);
                int Read() => Library.Read();
            }
            """;
        await Verify(returns, 0);
        const string suffix = """.Replace("old", "new", StringComparison.Ordinal)""";
        var replaced = returns.Replace("""Echo("value")""", """Echo("value")""" + suffix);
        await Verify(replaced, 1);
        var sliced = replaced.Replace("""Echo("another")""", """Echo("another").Substring(2)""");
        await Verify(sliced, 1);
        await Verify(sliced.Replace("""Echo("other")""", """Echo("other")""" + suffix), 0, error: true);

        async Task Verify(string code, int patches, bool markdown = false, bool error = false)
        {
            File.WriteAllText(markdown ? guide : source, code);
            using var baseline = IndexReader.Open(options.IndexPath, options.WorkspaceUuid, token);
            var previous = baseline.Snapshot(token);
            var delta = await executor.BuildAsync(IncrementalSyncPlanner.Plan(new(options, false), token), token);
            Assert.Equal(markdown ? "markdown-delta" : "tier1a-local", delta.SyncMode);
            if (!markdown && patches > 0)
                Assert.Contains(delta.Snapshot.Graph.Diagnostics!, d => d is { Code: "cli.projectCollectorsReused", Count: 1 });
            if (error) Assert.Contains(delta.Snapshot.Graph.Diagnostics!, d => d is { Code: "cli.compilerErrors", Count: 1 });
            delta.Publish(writer, token);
            delta.AdoptCommittedState?.Invoke();
            delta.DiscardPreparedState?.Invoke();
            using var actual = IndexReader.Open(options.IndexPath, options.WorkspaceUuid, token);
            var oracle = options with { IndexPath = Path.Combine(fixture.Root, ".sharpdeps", "oracle.sqlite"), AllowSemanticReuse = false };
            var saved = actual.Snapshot(token);
            var allocations = new Queue<Guid>();
            allocations.Enqueue(Guid.ParseExact(saved.Graph.SnapshotId, "N"));
            if (markdown) allocations.Enqueue(Guid.ParseExact(Assert.Single(saved.Documents).Sections[^1].Token, "N"));
            var cold = await CliIndexer.BuildForPublicationAsync(oracle, previous, token, null, allocations.Dequeue);
            Assert.Empty(allocations);
            using var independent = IndexWriter.Open(fixture.Root, oracle.IndexPath, options.WorkspaceUuid, true);
            independent.WriteFull(cold.Snapshot, token, cold.VerifySelection);
            var differences = FullBuildOracle.Differences(new(cold.Snapshot, [], [], Environment.ProcessId),
                new(saved, [], [], Environment.ProcessId));
            Assert.True(differences.Count == 0, string.Join(Environment.NewLine, differences.Take(10)));
            Assert.Equal(ReadGraph(oracle.IndexPath), ReadGraph(options.IndexPath));
            using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = options.IndexPath,
                Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
            db.Open();
            using var query = db.CreateCommand();
            query.CommandText = "SELECT count(*) FROM source_partitions";
            Assert.Equal((long)patches, query.ExecuteScalar());
        }
    }
}
