namespace SharpDeps.Cli.Tests;

using Microsoft.Data.Sqlite;
using SharpDeps.Index;
using Xunit;

public sealed partial class IncrementalSyncTests
{
    [Fact]
    public async Task SameWidthEditRefreshesValidationInterceptorLocations()
    {
        using var fixture = new Fixture();
        var token = TestContext.Current.CancellationToken;
        var options = fixture.Options;
        var app = Path.Combine(fixture.Root, "App", "App.cs");
        var project = Path.ChangeExtension(app, ".csproj");
        File.WriteAllText(project, File.ReadAllText(project).Replace("</ItemGroup>",
            """<FrameworkReference Include="Microsoft.AspNetCore.App" /></ItemGroup>"""));
        const string source = """
            using Microsoft.Extensions.DependencyInjection;
            [Microsoft.Extensions.Validation.ValidatableType]
            public sealed class Model
            {
                [System.ComponentModel.DataAnnotations.Required] public string Title { get; set; }
            }
            public static class App
            {
                public static string Label() => "Original";
                public static void Setup(IServiceCollection services) => services.AddValidation();
            }
            """;
        File.WriteAllText(app, source);
        await fixture.Restore(token);
        using var writer = IndexWriter.Open(fixture.Root, options.IndexPath, options.WorkspaceUuid, true);
        var initial = await CliIndexer.BuildForPublicationAsync(options, null, token);
        initial.Publish(writer, token);
        File.WriteAllText(app, source.Replace("Original", "Modified"));
        using var executor = new CoordinatorExecutor(writer);
        var delta = await executor.BuildAsync(IncrementalSyncPlanner.Plan(new(options, false), token), token);
        try { delta.Publish(writer, token); }
        finally { delta.DiscardPreparedState?.Invoke(); }
        using var reader = IndexReader.Open(options.IndexPath, options.WorkspaceUuid, token);
        var cold = await CliIndexer.BuildForPublicationAsync(options with { AllowSemanticReuse = false }, initial.Snapshot, token);
        static string Interceptor(IndexSnapshot snapshot)
            => snapshot.StoredGeneratedBodies.Single(b => b.Body.Contains("InterceptsLocation")).Body;
        Assert.NotEqual(Interceptor(initial.Snapshot), Interceptor(cold.Snapshot));
        Assert.Equal(Interceptor(cold.Snapshot), Interceptor(reader.Snapshot(token)));
    }

    [Fact]
    public async Task TextResizeRebuildsWhenTheProjectCacheIsObsolete()
    {
        using var fixture = new Fixture();
        var token = TestContext.Current.CancellationToken;
        var options = fixture.Options;
        var app = Path.Combine(fixture.Root, "App", "App.cs");
        File.WriteAllText(app, """class App { string Name() => "first"; }""");
        await fixture.Restore(token);
        using var writer = IndexWriter.Open(fixture.Root, options.IndexPath, options.WorkspaceUuid, true);
        var initial = await CliIndexer.BuildForPublicationAsync(options, null, token);
        var obsolete = initial.Snapshot.Projects.Select(p => p with { BuildCache = [1] }).ToArray();
        (initial with { Snapshot = initial.Snapshot with { Projects = obsolete } }).Publish(writer, token);
        File.WriteAllText(app, """class App { string Name() => "second"; }""");
        using var executor = new CoordinatorExecutor(writer);
        var update = await executor.BuildAsync(IncrementalSyncPlanner.Plan(new(options, false), token), token);
        try
        {
            Assert.Equal("tier2-full", update.SyncMode);
            update.Publish(writer, token);
        }
        finally { update.DiscardPreparedState?.Invoke(); }
    }

    [Fact]
    public async Task RepeatedTextEditsKeepTheDependencyGraphUntilAnExpressionChanges()
    {
        using var fixture = new Fixture();
        var token = TestContext.Current.CancellationToken;
        var app = Path.Combine(fixture.Root, "App", "App.cs");
        void Edit(string label, string member, string comment, string number = "0") => File.WriteAllText(app, $$"""
            class App
            {
                public int Count => {{number}};
                public string Show()
                {
                    {{comment}}
                    return "{{label}}" + Library.{{member}};
                }
            }
            """);
        Edit("Value", "Read()", "// demo");
        await fixture.Restore(token);
        var options = fixture.Options;
        using var writer = IndexWriter.Open(fixture.Root, options.IndexPath, options.WorkspaceUuid, true);
        var initial = await CliIndexer.BuildForPublicationAsync(options, null, token);
        initial.Publish(writer, token);
        using var executor = new CoordinatorExecutor(writer);
        Edit("Value", "Read()", "// demo", "3");
        await Verify(true);
        Edit("保存先名称", "Read()", "// demo");
        await Verify(true);
        Edit("保存先名称", "Read()", "// 保存方法");
        await Verify(true);
        Edit("保存先のファイル名", "Read()", "// 保存方法");
        await Verify(false, positionsOnly: true);
        Edit("名前", "Read()", "// 保存方法");
        await Verify(false, positionsOnly: true);
        Edit("名前", "Read()", "// 使い方と保存方法");
        await Verify(false, positionsOnly: true);
        File.AppendAllText(Path.Combine(fixture.Root, "Guide.md"), "\nMore information\n");
        await Verify(true);
        fixture.WriteLibrary("System.Math.Abs(2)", 0);
        await Verify(false);
        fixture.WriteLibrary("0", 0);
        await Verify(false);
        Edit("名前", "Number", "// 使い方と保存方法");
        await Verify(false);

        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = options.IndexPath, Pooling = false
        }.ToString());
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = "DELETE FROM meta WHERE key='markdown_snapshot_id'";
        Assert.Equal(1, command.ExecuteNonQuery());
        Edit("変更", "Number", "// 使い方と保存方法");
        var update = IncrementalSyncPlanner.Plan(new(options, false), token);
        var error = await Assert.ThrowsAsync<IndexStoreException>(() => executor.BuildAsync(update, token));
        Assert.Equal("INDEX_INVALID_SNAPSHOT", error.Code);

        async Task Verify(bool reuse, bool positionsOnly = false)
        {
            var delta = await executor.BuildAsync(IncrementalSyncPlanner.Plan(new(options, false), token), token);
            Assert.Equal(reuse, delta.Snapshot.Graph.Diagnostics!.Any(d => d.Code == "cli.semanticGraphReused"));
            delta.Publish(writer, token);
            delta.AdoptCommittedState?.Invoke();
            delta.DiscardPreparedState?.Invoke();
            using var reader = IndexReader.Open(options.IndexPath, options.WorkspaceUuid, token);
            var cold = await CliIndexer.BuildForPublicationAsync(options with { AllowSemanticReuse = false },
                initial.Snapshot, token, null, () => Guid.ParseExact(delta.Snapshot.Graph.SnapshotId, "N"));
            var published = reader.Snapshot(token);
            if (positionsOnly)
            {
                Assert.Equal("tier1a-local", delta.SyncMode);
                static IEnumerable<(string, string, string)> Links(IndexSnapshot snapshot) =>
                    snapshot.Graph.Edges.Select(e => (e.SourceNodeId, e.Kind, e.TargetNodeId)).Order();
                Assert.Equal(Links(initial.Snapshot), Links(published));
            }
            var differences = FullBuildOracle.Differences(new(cold.Snapshot, [], [], Environment.ProcessId),
                new(published, [], [], Environment.ProcessId));
            Assert.True(differences.Count == 0, string.Join(Environment.NewLine, differences.Take(10)));
        }
    }
}
