namespace SharpDeps.Cli.Tests;

public sealed partial class IncrementalSyncTests
{
    [Fact]
    public async Task NestedMethodAllowsCommentEditsButNotDoubleSlashesInsideRawStrings()
    {
        var path = Path.Combine(Root, "App", "App.cs");
        const string source = "namespace Sample; class Outer { class Inner { public int Read() { " +
            "var text = \"\"\"\n// data\n\"\"\"; /**/// note\nreturn text.Length + Library.Read(); } } }";
        File.WriteAllText(path, source);
        await Restore(token);
        using var writer = OpenWriter();
        await PublishInitialAsync(writer, token);
        using var reader = OpenReader(token);
        Assert.NotNull(await Reuse("note"));
        Assert.Null(await Reuse("data"));
        Assert.Null(await Reuse("note", "\u2028{} "));

        Task<CliIndexBuild?> Reuse(string word, string value = "edit")
        {
            File.WriteAllText(path, source.Replace(word, value));
            var update = IncrementalSyncPlanner.Plan(new CoordinatorUpdate(options, false).RecheckInputs(), token);
            return CliIndexer.TryReuseSourceAsync(options, reader, update.Options.Plan!, token);
        }
    }

    [Fact]
    public async Task StableFactsRebindHashesButAChangedCallReplacesTheEdge()
    {
        var app = Path.Combine(Root, "App", "App.cs");
        void Edit(string operation, int number) => File.WriteAllText(app,
            $"class App {{ public int Use() => System.Math.{operation}(Library.Read(), {number}); }}");
        Edit("Max", 1);
        await Restore(token);
        using var writer = OpenWriter();
        var initial = await PublishInitialAsync(writer, token);
        using var executor = new CoordinatorExecutor(writer);
        foreach (var (method, value, unchanged) in new[] { ("Max", 2, true), ("Min", 2, false) })
        {
            Edit(method, value);
            var delta = await PublishAndAdoptAsync(writer, executor, build => Assert.Equal("tier1a-local", build.SyncMode));
            using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = options.IndexPath, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = "SELECT COUNT(*) FROM meta WHERE key='rebound_sources'";
            Assert.Equal(1L, command.ExecuteScalar());
            command.CommandText = "SELECT count(*) FROM source_partitions";
            Assert.Equal(unchanged ? 0L : 1L, command.ExecuteScalar());
            using var actual = OpenReader(token);
            var cold = await CliIndexer.BuildForPublicationAsync(options with { AllowSemanticReuse = false },
                initial.Snapshot, token, null, () => Guid.ParseExact(delta.Snapshot.Graph.SnapshotId, "N"));
            AssertEquivalent(cold.Snapshot, actual.Snapshot(token), 10);
        }
    }
}
