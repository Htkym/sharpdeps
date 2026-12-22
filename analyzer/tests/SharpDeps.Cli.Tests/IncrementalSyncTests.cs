namespace SharpDeps.Cli.Tests;

using System.Text.Json;
using CsCheck;
using Microsoft.Data.Sqlite;
using SharpDeps.Index;
using Xunit;

[Collection("markdown-index")]
public sealed partial class IncrementalSyncTests
{
    [Fact]
    public async Task InspectKeepsInterfaceSourceAndLinksWithinTheCharacterLimit()
    {
        using var fixture = new Fixture();
        var token = TestContext.Current.CancellationToken;
        var options = fixture.Options;
        File.WriteAllText(Path.Combine(fixture.Root, "App", "App.cs"), """
            namespace Example.Orders.Notifications;
            public interface ISender
            {
                void Send(string body);
            }
            public class Handler : ISender
            {
                public void Send(string body) { }
            }
            public class A : Handler, ISender { }
            public class B : Handler, ISender { }
            public class C : Handler, ISender { }
            public class D : Handler, ISender { }
            """);
        await fixture.Restore(token);
        using var writer = IndexWriter.Open(fixture.Root, options.IndexPath, options.WorkspaceUuid, true);
        (await CliIndexer.BuildForPublicationAsync(options, null, token)).Publish(writer, token);

        JsonElement Inspect(int maxChars) => JsonElement.Parse(IndexTools.Query(fixture.Root, options.IndexPath, "inspect",
            JsonSerializer.SerializeToElement(new { workspaceUuid = options.WorkspaceUuid, queries = new[] { "ISender" },
                trusted = true, maxChars }), true, token));

        var full = Inspect(5000).GetProperty("text").GetString()!;
        Assert.Equal(4, full.Split("=> class ").Length - 1);
        Assert.Contains("... +1 more implementations (query relations with edgeKinds:[\"implements\"])", full);
        Assert.Contains("Example.Orders.Notifications.Handler.Send [#", full);
        var compact = Inspect(full.Length - 5);
        Assert.False(compact.GetProperty("truncated").GetBoolean());
        var text = compact.GetProperty("text").GetString()!;
        Assert.Contains("interface Example.Orders.Notifications.ISender [#", text);
        Assert.Contains("## impl_bridge", text);
        Assert.Contains("Handler.Send [#", text);
        Assert.EndsWith("}", text);
        Assert.True(Inspect(80).GetProperty("truncated").GetBoolean());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WatchKeepsSavesThatArriveAsTheFirstGenerationIsAdopted(bool added)
    {
        using var fixture = new Fixture();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(60));
        var token = deadline.Token;
        await fixture.Restore(token);
        var options = fixture.Options;
        var path = Path.Combine(fixture.Root, added ? "New.md" : "Guide.md");
        var recorded = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var published = new TaskCompletionSource<SyncPlan>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var writer = IndexWriter.Open(fixture.Root,options.IndexPath,options.WorkspaceUuid,true);
        using var executor = new CoordinatorExecutor(writer);
        CliCoordinator? active = null;
        await using var owner = new CliCoordinator(writer,async (update,ct) =>
        {
            var build = await executor.BuildAsync(update,ct);
            return build with { AdoptCommittedState = () =>
            {
                build.AdoptCommittedState?.Invoke();
                if (recorded.Task.IsCompleted)
                {
                    published.TrySetResult(update.Options.Plan!);
                    return;
                }
                var watcher = active!.Watch!;
                var revision = watcher.Revision;
                File.WriteAllText(path,"# CommittedDuringAdoption");
                recorded.TrySetResult(SpinWait.SpinUntil(() => watcher.Revision != revision,TimeSpan.FromSeconds(5)));
            }};
        });
        active = owner;
        owner.StartWatch(new(options,false),TimeSpan.FromHours(1));
        Assert.True(await recorded.Task.WaitAsync(token));
        var plan = await published.Task.WaitAsync(token);
        using var reader = IndexReader.Open(options.IndexPath,options.WorkspaceUuid,token);
        Assert.NotEmpty(reader.Search("CommittedDuringAdoption",token:token));
        if (added) Assert.Contains(options.Target,plan.Inputs);
        else Assert.Equal([path],plan.Inputs);
    }

    [Fact]
    public async Task SupersededWatchStartupStillChecksBytesWithPreservedTimestamps()
    {
        using var fixture = new Fixture();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(60));
        var token = deadline.Token;
        await fixture.Restore(token);
        var options = fixture.Options;
        using var writer = IndexWriter.Open(fixture.Root, options.IndexPath, options.WorkspaceUuid, true);
        var full = await CliIndexer.BuildForPublicationAsync(options, null, token);
        full.Publish(writer, token);
        var path = Path.Combine(fixture.Root, "Guide.md");
        var stamp = File.GetLastWriteTimeUtc(path);
        File.WriteAllText(path, File.ReadAllText(path).Replace("# Guide", "# Topic"));
        File.SetLastWriteTimeUtc(path, stamp);
        using var executor = new CoordinatorExecutor(writer);
        CliCoordinator? interrupt = null;
        await using var owner = new CliCoordinator(writer, (update, ct) =>
        {
            if (interrupt is { } target)
            {
                interrupt = null;
                target.WatchDirty(target.Watch!);
            }
            return executor.BuildAsync(update, ct);
        });
        interrupt = owner;
        owner.StartWatch(new(options, false), TimeSpan.FromHours(1));
        while (owner.Status("initial") is { Result: null, ErrorCode: null }) await Task.Delay(10, token);
        Assert.Null(owner.Status("initial").ErrorCode);
        Assert.Equal("markdown-delta", owner.Status("initial").Result?.UpdateMode);
        using var reader = IndexReader.Open(options.IndexPath, options.WorkspaceUuid, token);
        Assert.NotEmpty(reader.Search("Topic", token: token));
        Assert.Equal(full.Snapshot.Graph.Generation + 1, reader.Generation);
        owner.Watch!.SetNotificationsEnabled(false);
        File.WriteAllText(path, "# SharedChange");
        await IncrementalSyncPlanner.SyncMarkdownAsync(fixture.Root, options.IndexPath, token);
        using var next = IndexReader.Open(options.IndexPath, options.WorkspaceUuid, token);
        Assert.NotEmpty(next.Search("SharedChange", token: token));
        Assert.Equal(reader.Generation + 1, next.Generation);
    }

    [Fact(DisplayName = "Project caches distinguish endpoints with the same member ID and preserve source spans")]
    public async Task CachePreservesReusedMemberIdentities()
    {
        using var fixture = new Fixture();
        var token = TestContext.Current.CancellationToken;
        await fixture.Restore(token);
        var build = await CliIndexer.BuildForPublicationAsync(fixture.Options, null, token);
        var app = build.Snapshot.Projects.Single(p => p.Name == "App");
        var project = Assert.Single(ProjectCache.Decode(app.BuildCache, token));
        var template = project.Extraction.Evidence.First(x => x.Evidence.TargetMemberId != null);
        Gen.Int[0, 15].Array[32].Sample(values =>
        {
            var facts = values.Select((value, index) => template with
            {
                Producer = "custom",
                HarnessDeclarationOwners = null,
                CanonicalTargetMemberId = value % 2 == 0 ? null : "overload",
                SourceVariantId = value < 8 ? template.SourceVariantId : "other",
                Evidence = template.Evidence with
                {
                    Id = $"fact-{index}",
                    PhysicalSpan = (value % 4) switch
                    {
                        0 => null,
                        1 => new(index, value, 0, index, 0, index + value),
                        2 => new(index, value, 0, index, 1, 0),
                        _ => new(index, value, 0, index, 0, index + 1)
                    }
                }
            }).ToArray();
            var variant = project with { Extraction = project.Extraction with { Evidence = facts } };
            using var buffer = new MemoryStream();
            var decoded = ProjectCache.Decode(ProjectCache.Encode([variant],buffer).ToArray(), token);
            Assert.Equal(facts, Assert.Single(decoded).Extraction.Evidence);
        }, iter: 32, threads: 1);
    }

    [Fact(DisplayName = "Generated C# body, public API and Markdown edits preserve the full graph")]
    public async Task IncrementalGraphMatchesColdAfterEdits()
    {
        using var fixture = new Fixture();
        var token = TestContext.Current.CancellationToken;
        await fixture.Restore(token);
        var options = fixture.Options;
        using var writer = IndexWriter.Open(fixture.Root, options.IndexPath, options.WorkspaceUuid, true);
        var full = await CliIndexer.BuildForPublicationAsync(options, null, token);
        full.Publish(writer, token);
        Assert.NotEmpty(full.Snapshot.StoredGeneratedBodies);
        var update = new CoordinatorUpdate(options, false);
        Assert.NotNull(IncrementalSyncPlanner.Plan(update, token).Noop);

        await Gen.Int[1, 50_000].SampleAsync(async value =>
        {
            var body = "System.Math.Abs(" + value + ")";
            fixture.WriteLibrary(body, 0);
            await Compare("tier1a-local");
            fixture.WriteLibrary(body, value);
            await Compare("tier1b-cascade");
            File.AppendAllText(Path.Combine(fixture.Root, "Guide.md"), $"# 保存 {value}\n\n[Broken](missing-{value}.md)\n");
            await Compare("markdown-delta");
            fixture.WriteLibrary("0", 0);
            await Compare("tier1b-cascade");
        }, iter: 2, threads: 1);

        var library = Path.Combine(fixture.Root, "Library/Library.cs");
        File.WriteAllText(library, File.ReadAllText(library).Replace("""GeneratedRegex("ab")""", """GeneratedRegex("ab+")"""));
        await Compare("tier1a-local");

        using (var current = IndexReader.Open(options.IndexPath, options.WorkspaceUuid, token))
        {
            var previous = current.Snapshot(token);
            var broken = previous with { Projects = previous.Projects.Select(p => p with { BuildCache = "[]"u8.ToArray() }).ToArray() };
            fixture.WriteLibrary("1", 1);
            var recovered = await CliIndexer.BuildForPublicationAsync(options, broken, token);
            Assert.Equal("tier2-full", recovered.SyncMode);
            Assert.All(recovered.Snapshot.Projects, p => Assert.NotEmpty(p.BuildCache));
        }

        async Task Compare(string mode)
        {
            using var current = IndexReader.Open(options.IndexPath, options.WorkspaceUuid, token);
            var previous = current.Snapshot(token);
            var delta = await CliIndexer.BuildForPublicationAsync(options, previous, token);
            Assert.Equal(mode, delta.SyncMode);
            if (mode == "tier1a-local")
                Assert.Contains(delta.Snapshot.Graph.Diagnostics!, d => d.Code == "cli.projectCollectorsReused" && d.Count == 1);
            if (mode == "tier1b-cascade")
                Assert.Contains(delta.Snapshot.Graph.Diagnostics!, d => d.Code == "cli.projectCollectorsExtracted" && d.Count == 2);
            delta.Publish(writer, token);
            var oracle = options with { IndexPath = Path.Combine(fixture.Root, ".sharpdeps", "oracle.sqlite"), AllowSemanticReuse = false };
            var cold = await CliIndexer.BuildForPublicationAsync(oracle, previous, token);
            Assert.Equal(cold.Snapshot.StoredGeneratedBodies, delta.Snapshot.StoredGeneratedBodies);
            using var independent = IndexWriter.Open(fixture.Root, oracle.IndexPath, options.WorkspaceUuid, true);
            independent.WriteFull(cold.Snapshot, token, cold.VerifySelection);
            Assert.Equal(ReadGraph(oracle.IndexPath), ReadGraph(options.IndexPath));
        }
    }

    [Fact(DisplayName = "Razor generated sources and call sites match a cold build after C# and markup edits")]
    public async Task RazorGraphMatchesColdAfterEdits()
    {
        using var fixture = new Fixture();
        var token = TestContext.Current.CancellationToken;
        var app = Path.Combine(fixture.Root, "App");
        File.WriteAllText(Path.Combine(app, "App.csproj"), """
            <Project Sdk="Microsoft.NET.Sdk.Razor">
              <PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>
              <ItemGroup><FrameworkReference Include="Microsoft.AspNetCore.App" /></ItemGroup>
            </Project>
            """);
        var source = Path.Combine(app, "App.cs");
        var markup = Path.Combine(app, "Page.razor");
        File.WriteAllText(Path.Combine(app, ".editorconfig"), """
            root = true
            [App.cs]
            dotnet_diagnostic.CS0168.severity = error
            """);
        File.WriteAllText(source, """namespace App; public partial class Page { public string Label() { return "one"; } }""");
        File.WriteAllText(markup, """
            @page "/editor"
            <b>@Label()</b>
            """);
        await fixture.Restore(token);
        var options = fixture.Options;
        using var writer = IndexWriter.Open(fixture.Root, options.IndexPath, options.WorkspaceUuid, true);
        var full = await CliIndexer.BuildForPublicationAsync(options, null, token);
        full.Publish(writer, token);
        Assert.Contains(full.Snapshot.StoredGeneratedBodies, b => b.Body.Contains("/editor"));
        File.WriteAllText(source, """namespace App; public partial class Page { public string Label() { int unused; return "one"; } }""");
        var invalid = await CliIndexer.BuildForPublicationAsync(options, full.Snapshot, token);
        Assert.Equal("tier1a-local", invalid.SyncMode);
        Assert.Contains(invalid.Snapshot.Graph.Diagnostics!, d => d is { Code: "cli.compilerErrors", Count: 1 });
        File.WriteAllText(source, """namespace App; public partial class Page { public string Label() { return "one".Trim(); } }""");
        await Compare("/editor");
        File.WriteAllText(markup, """
            @page "/new"
            <em>@Label()</em>
            @code {
                [global::System.Text.RegularExpressions.GeneratedRegexAttribute("abc")]
                private static partial global::System.Text.RegularExpressions.Regex MatchLetters();
            }
            """);
        await Compare("/new");

        async Task Compare(string route)
        {
            using var reader = IndexReader.Open(options.IndexPath, options.WorkspaceUuid, token);
            var previous = reader.Snapshot(token);
            var delta = await CliIndexer.BuildForPublicationAsync(options, previous, token);
            Assert.Equal("tier1a-local", delta.SyncMode);
            Assert.Contains(delta.Snapshot.StoredGeneratedBodies, b => b.Body.Contains(route));
            delta.Publish(writer, token);
            var oracle = options with { IndexPath = Path.Combine(fixture.Root, ".sharpdeps", "oracle.sqlite"), AllowSemanticReuse = false };
            var cold = await CliIndexer.BuildForPublicationAsync(oracle, previous, token);
            if (route == "/new")
            {
                Assert.DoesNotContain(cold.Snapshot.Graph.Diagnostics!, d => d.Code == "cli.compilerErrors");
                Assert.Contains(cold.Snapshot.StoredGeneratedBodies, b =>
                    b.Body.Contains("MatchLetters()") && !b.Body.Contains("GeneratedRegexAttribute(\"abc\")"));
            }
            Assert.Equal(cold.Snapshot.StoredGeneratedBodies.Select(b => b.Body).Order(), delta.Snapshot.StoredGeneratedBodies.Select(b => b.Body).Order());
            using var independent = IndexWriter.Open(fixture.Root, oracle.IndexPath, options.WorkspaceUuid, true);
            independent.WriteFull(cold.Snapshot, token, cold.VerifySelection);
            Assert.Equal(ReadGraph(oracle.IndexPath), ReadGraph(options.IndexPath));
        }
    }

    [Fact(DisplayName = "Watch catches saved edits and keeps the previous epoch through idle scans")]
    public async Task WatchUsesIncrementalPipeline()
    {
        using var fixture = new Fixture();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(2));
        await fixture.Restore(timeout.Token);
        var options = fixture.Options;
        using var writer = IndexWriter.Open(fixture.Root, options.IndexPath, options.WorkspaceUuid, true);
        await using var owner = new CliCoordinator(writer);
        owner.StartWatch(new(options, false), TimeSpan.FromSeconds(1));
        await Observe(1, "tier2-full");
        await Observe(1, "noop");
        fixture.WriteLibrary("System.Math.Abs(1)", 0);
        using var code = Edit("Library/Library.cs");
        await Observe(2, "tier1a-local");
        File.WriteAllText(Path.Combine(fixture.Root, "Guide.md"), "# 保存");
        using var guide = Edit("Guide.md");
        await Observe(3, "markdown-delta");

        Microsoft.Win32.SafeHandles.SafeFileHandle Edit(string path)
            => File.OpenHandle(Path.Combine(fixture.Root, path), FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);

        async Task Observe(long epoch, string mode)
        {
            while (true)
            {
                var status = owner.Status("watch");
                Assert.Null(status.ErrorCode);
                if (status.Result is { } result && result.Generation == epoch && result.UpdateMode == mode)
                    return;
                await Task.Delay(25, timeout.Token);
            }
        }
    }

    private static string[] ReadGraph(string path)
    {
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = """
            WITH names AS (
              SELECT sid, json_array(path, symbols.kind, full_name, signature, start_line, end_line, in_degree, is_generated, symbols.is_test) AS name
              FROM symbols JOIN files USING(file_id)
            )
            SELECT name FROM names
            UNION ALL
            SELECT json_array(a.name, b.name, kind_id, f.path, first_line, hit_count, certainty)
            FROM edges e JOIN names a ON a.sid=e.src_sid JOIN names b ON b.sid=e.dst_sid JOIN files f ON f.file_id=e.site_file_id
            UNION ALL
            SELECT json_array(f.path, line, raw_target, link_kind, target.path, n.name, status)
            FROM doc_links d JOIN files f ON f.file_id=d.doc_file_id LEFT JOIN names n ON n.sid=d.resolved_sid
            LEFT JOIN files target ON target.file_id=d.resolved_file_id
            ORDER BY 1
            """;
        using var reader = command.ExecuteReader();
        var rows = new List<string>();
        while (reader.Read())
            rows.Add(reader.GetString(0));
        Assert.NotEmpty(rows);
        return rows.ToArray();
    }

    private sealed class Fixture : IDisposable
    {
        public string Root { get; } = Directory.CreateTempSubdirectory("sd-sync-").FullName;
        public CliIndexOptions Options { get; }

        public Fixture()
        {

            Directory.CreateDirectory(Path.Combine(Root, "Library"));
            Directory.CreateDirectory(Path.Combine(Root, "App"));
            var target = Path.Combine(Root, "Demo.slnx");
            File.WriteAllText(target, """<Solution><Project Path="Library/Library.csproj"/><Project Path="App/App.csproj"/></Solution>""");
            const string project = """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>""";
            File.WriteAllText(Path.Combine(Root, "Library/Library.csproj"), project + "</Project>");
            File.WriteAllText(Path.Combine(Root, "App/App.csproj"), project + """<ItemGroup><ProjectReference Include="../Library/Library.csproj"/></ItemGroup></Project>""");
            File.WriteAllText(Path.Combine(Root, "App/App.cs"), "class App { public int Use() => Library.Read() + Library.Number; }");
            File.WriteAllText(Path.Combine(Root, "Guide.md"), "# Guide\n\n[Library](Library/Library.cs)\n");
            WriteLibrary("0", 0);
            Options = new(Root, target, Path.Combine(Root, ".sharpdeps", "index.sqlite"),
                CliWorkspaceState.Open(Root, true).WorkspaceUuid, AllowSemanticReuse: true);
        }

        internal void WriteLibrary(string body, int value)
            => File.WriteAllText(Path.Combine(Root, "Library/Library.cs"), $$"""
                using System.Text.RegularExpressions;
                public static partial class Library
                {
                    public const int Number = {{value}};
                    public static int Read() => {{body}};
                    [GeneratedRegex("ab")] public static partial Regex Pattern();
                }
                """);

        internal Task Restore(CancellationToken token)
            => OracleProcess.ExecuteAsync(Root, ["restore", Options.Target, "--verbosity", "quiet"], token);

        public void Dispose() => Directory.Delete(Root, true);
    }
}
