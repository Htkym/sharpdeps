namespace SharpDeps.Cli.Tests;

public sealed partial class IncrementalSyncTests
{
    [Fact]
    public async Task StandaloneSyncPublishesProvenLiteralEditsAndDefersCallChanges()
    {
        const string original = "class App { int Value() => 1; int Use() => Library.Read(); }";
        File.WriteAllText(AppSourcePath, original);
        using (var writer = await RestoreAndOpenWriterAsync())
            await PublishInitialAsync(writer, token);
        using var output = new StringWriter();
        Task<int> Sync() => CliApplication.TryStandaloneAsync(["sync", "--trusted", "--root", Root, "--json"],
            output, TextWriter.Null, token);
        var edited = original.Replace("=> 1", "=> 2");
        File.WriteAllText(AppSourcePath, edited);
        Assert.Equal(0, await Sync());
        Assert.Contains("tier1a-local", output.ToString());
        File.WriteAllText(AppSourcePath, edited.Replace("Read()", "Number"));
        Assert.Equal(CliApplication.ManagedCommand, await Sync());
        using var reader = OpenReader(token);
        Assert.Equal(2, reader.Generation);
        var file = Assert.Single(reader.Files(token), f => f.RelativePath == "App/App.cs");
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(edited))),
            file.ContentHash);
    }

    [Fact]
    public async Task ABodyEditCannotLeaveARenamedLocalInTheSavedGraph()
    {
        const string source = "class App { public int Use() { int Old() => 1; return Old(); } }";
        File.WriteAllText(AppSourcePath, source);
        using var writer = await RestoreAndOpenWriterAsync();
        await PublishInitialAsync(writer, token);
        using var executor = new CoordinatorExecutor(writer);
        File.WriteAllText(AppSourcePath, source.Replace("Old", "New"));
        await PublishOnceAsync(writer, executor);
        using var reader = OpenReader(token);
        var graph = reader.Snapshot(token).Graph;
        Assert.DoesNotContain(graph.Nodes, n => n.Name == "Use.Old");
        var local = Assert.Single(graph.Nodes, n => n.Name == "Use.New");
        Assert.Contains(graph.Edges, e => e.Kind == "calls" && e.TargetNodeId == local.Id);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ManagedBodyChangesRenewOnlyTheCurrentLiteralProof(bool multipleFiles)
    {
        const string original = "partial class App { int Value() => 11; int Use() => First(); int Flag() => (1); }";
        const string extra = "partial class App { int First() => Library.Read(); int Other() => Library.Number; int Level() => (1); }";
        var path = Path.Combine(Root, "App/Other.cs");
        File.WriteAllText(AppSourcePath, original);
        File.WriteAllText(path, extra);
        var changed = multipleFiles ? original.Replace("(1)", "(2)") : original.Replace("First()", "Other()").Replace("=> 11", "=> 111");
        using (var writer = await RestoreAndOpenWriterAsync())
        {
            await PublishInitialAsync(writer, token);
            File.WriteAllText(AppSourcePath, changed);
            if (multipleFiles) File.WriteAllText(path, extra.Replace("(1)", "(2)"));
            using var executor = new CoordinatorExecutor(writer);
            await PublishOnceAsync(writer, executor, update => Assert.Equal("tier1a-local", update.SyncMode));
        }
        var literal = changed.Replace("=> 11", "=> 33");
        File.WriteAllText(AppSourcePath, literal);
        using var output = new StringWriter();
        Task<int> Sync() => CliApplication.TryStandaloneAsync(["sync", "--trusted", "--root", Root, "--json"],
            output, TextWriter.Null, token);
        Assert.Equal(0, await Sync());
        using (var reader = OpenReader(token))
        {
            var graph = reader.Snapshot(token).Graph;
            var use = Assert.Single(graph.Nodes, n => n.Name == "Use");
            var target = Assert.Single(graph.Nodes, n => n.Name == (multipleFiles ? "First" : "Other"));
            Assert.Contains(graph.Edges, e => e.SourceNodeId == use.Id && e.TargetNodeId == target.Id && e.Kind == "calls");
        }
        File.WriteAllText(AppSourcePath, original);
        Assert.Equal(CliApplication.ManagedCommand, await Sync());
    }

    [Fact]
    public async Task SameWidthEditRefreshesValidationInterceptorLocations()
    {
        var app = Path.Combine(Root, "App", "App.cs");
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
        using var writer = await RestoreAndOpenWriterAsync();
        var initial = await PublishInitialAsync(writer, token);
        File.WriteAllText(app, source.Replace("Original", "Modified"));
        using var executor = new CoordinatorExecutor(writer);
        await PublishOnceAsync(writer, executor);
        using var reader = OpenReader(token);
        var cold = await CliIndexer.BuildForPublicationAsync(options with { AllowSemanticReuse = false }, initial.Snapshot, token);
        static string Interceptor(IndexSnapshot snapshot)
            => snapshot.StoredGeneratedBodies.Single(b => b.Body.Contains("InterceptsLocation")).Body;
        Assert.NotEqual(Interceptor(initial.Snapshot), Interceptor(cold.Snapshot));
        Assert.Equal(Interceptor(cold.Snapshot), Interceptor(reader.Snapshot(token)));
        var saved = reader.Snapshot(token).Graph;
        var callSite = Assert.Single(saved.Edges, e => e.Kind == "intercepted_by");
        Assert.NotNull(callSite.SourceOccurrenceId);
        Assert.Contains("intercepted_by", await QueryText("relations", "App.Setup", "--edge-kind", "intercepted_by"));
        var impact = await Analyze("impact", "App.Setup", "--edge-kind", "intercepted_by");
        var replacement = Assert.Single(impact.GetProperty("items").EnumerateArray(),
            i => i.GetProperty("kind").GetString() == "intercepted_by");
        Assert.Equal("GeneratedMapped", replacement.GetProperty("resolutionKind").GetString());
        var api = replacement.GetProperty("evidenceSpan").GetProperty("canonicalKey").GetString()!;
        var reverse = await Analyze("context-pack", api, "--edge-kind", "intercepted_by");
        var site = Assert.Single(reverse.GetProperty("items").EnumerateArray(),
            i => i.GetProperty("kind").GetString() == "intercepted_by");
        Assert.Equal("App.Setup", site.GetProperty("symbol").GetString());
        Assert.Contains("services.AddValidation()", site.GetProperty("text").GetString());
    }

    [Fact]
    public async Task TextResizeRebuildsWhenTheProjectCacheIsObsolete()
    {
        var app = Path.Combine(Root, "App", "App.cs");
        File.WriteAllText(app, """class App { string Name() => "first"; }""");
        using var writer = await RestoreAndOpenWriterAsync();
        var initial = await CliIndexer.BuildForPublicationAsync(options, null, token);
        var obsolete = initial.Snapshot.Projects.Select(p => p with { BuildCache = [1] }).ToArray();
        (initial with { Snapshot = initial.Snapshot with { Projects = obsolete } }).Publish(writer, token);
        File.WriteAllText(app, """class App { string Name() => "second"; }""");
        using var executor = new CoordinatorExecutor(writer);
        await PublishOnceAsync(writer, executor, update => Assert.Equal("tier2-full", update.SyncMode));
    }

    [Fact]
    public async Task RepeatedTextEditsKeepTheDependencyGraphUntilAnExpressionChanges()
    {
        var app = Path.Combine(Root, "App", "App.cs");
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
        using var writer = await RestoreAndOpenWriterAsync();
        var initial = await PublishInitialAsync(writer, token);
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
        File.AppendAllText(GuidePath, "\nMore information\n");
        await Verify(true);
        WriteLibrary("System.Math.Abs(2)", 0);
        await Verify(false);
        WriteLibrary("0", 0);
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
            var delta = await BuildUpdateAsync(executor);
            Assert.Equal(reuse, delta.Snapshot.Graph.Diagnostics!.Any(d => d.Code == "cli.semanticGraphReused"));
            delta.Publish(writer, token);
            delta.AdoptCommittedState?.Invoke();
            delta.DiscardPreparedState?.Invoke();
            using var reader = OpenReader(token);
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
            AssertEquivalent(cold.Snapshot, published, 10);
        }
    }
}
