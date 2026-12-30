namespace SharpDeps.Cli.Tests;

using CsCheck;

[Collection("markdown-index")]
public sealed partial class IncrementalSyncTests : IDisposable
{
    private readonly CancellationToken token = TestContext.Current.CancellationToken;
    private readonly CliIndexOptions options;
    private readonly CliIndexOptions oracle;
    private string Root { get; } = Directory.CreateTempSubdirectory("sd-sync-").FullName;
    private string GuidePath => Path.Combine(Root, "Guide.md");
    private string AppSourcePath => Path.Combine(Root, "App/App.cs");
    private string LibrarySourcePath => Path.Combine(Root, "Library/Library.cs");

    public IncrementalSyncTests()
    {
        Directory.CreateDirectory(Path.Combine(Root, "Library"));
        Directory.CreateDirectory(Path.Combine(Root, "App"));
        var target = Path.Combine(Root, "Demo.slnx");
        File.WriteAllText(target, """<Solution><Project Path="Library/Library.csproj"/><Project Path="App/App.csproj"/></Solution>""");
        const string project = """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>""";
        File.WriteAllText(Path.Combine(Root, "Library/Library.csproj"), project + "</Project>");
        File.WriteAllText(Path.Combine(Root, "App/App.csproj"), project + """<ItemGroup><ProjectReference Include="../Library/Library.csproj"/></ItemGroup></Project>""");
        File.WriteAllText(AppSourcePath, "class App { public int Use() => Library.Read() + Library.Number; }");
        File.WriteAllText(GuidePath, "# Guide\n\n[Library](Library/Library.cs)\n");
        WriteLibrary("0", 0);
        options = new(Root, target, Path.Combine(Root, ".sharpdeps", "index.sqlite"),
            CliWorkspaceState.Open(Root, true).WorkspaceUuid, AllowSemanticReuse: true);
        oracle = options with { IndexPath = Path.Combine(Root, ".sharpdeps", "oracle.sqlite"), AllowSemanticReuse = false };
    }

    private void WriteLibrary(string body, int value)
        => File.WriteAllText(LibrarySourcePath, $$"""
            using System.Text.RegularExpressions;
            public static partial class Library
            {
                public const int Number = {{value}};
                public static int Read() => {{body}};
                [GeneratedRegex("ab")] public static partial Regex Pattern();
            }
            """);

    private Task Restore(CancellationToken token)
        => OracleProcess.ExecuteAsync(Root, ["restore", options.Target, "--verbosity", "quiet"], token);

    private string CreateRazorApp()
    {
        var app = Path.Combine(Root, "App");
        File.WriteAllText(Path.Combine(app, "App.csproj"), """
            <Project Sdk="Microsoft.NET.Sdk.Razor">
              <PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>
              <ItemGroup><FrameworkReference Include="Microsoft.AspNetCore.App" /></ItemGroup>
            </Project>
            """);
        return app;
    }

    private async Task<IndexWriter> RestoreAndOpenWriterAsync()
    {
        await Restore(token);
        return OpenWriter();
    }

    private IndexWriter OpenWriter() => IndexWriter.Open(Root, options.IndexPath, options.WorkspaceUuid, true);

    private IndexReader OpenReader(CancellationToken cancellation)
        => IndexReader.Open(options.IndexPath, options.WorkspaceUuid, cancellation);

    private async Task<CliIndexBuild> PublishInitialAsync(IndexWriter writer, CancellationToken cancellation)
    {
        var build = await CliIndexer.BuildForPublicationAsync(options, null, cancellation);
        build.Publish(writer, cancellation);
        return build;
    }

    private Task<CliIndexBuild> BuildUpdateAsync(CoordinatorExecutor executor)
        => executor.BuildAsync(IncrementalSyncPlanner.Plan(new(options, false), token), token);

    private async Task<CliIndexBuild> PublishAndAdoptAsync(IndexWriter writer, CoordinatorExecutor executor,
        Action<CliIndexBuild>? verify = null)
    {
        var build = await BuildUpdateAsync(executor);
        try
        {
            verify?.Invoke(build);
            build.Publish(writer, token);
            build.AdoptCommittedState!();
            return build;
        }
        finally { build.DiscardPreparedState!(); }
    }

    private async Task PublishOnceAsync(IndexWriter writer, CoordinatorExecutor executor, Action<CliIndexBuild>? verify = null)
    {
        var build = await BuildUpdateAsync(executor);
        try
        {
            verify?.Invoke(build);
            build.Publish(writer, token);
        }
        finally { build.DiscardPreparedState?.Invoke(); }
    }

    private static void AssertEquivalent(IndexSnapshot expected, IndexSnapshot actual, int limit)
    {
        var differences = FullBuildOracle.Differences(new(expected, [], [], Environment.ProcessId),
            new(actual, [], [], Environment.ProcessId));
        Assert.True(differences.Count == 0, string.Join(Environment.NewLine, differences.Take(limit)));
    }

    public void Dispose()
    {
        var objects = Path.Combine(Root, ".git", "objects");
        if (OperatingSystem.IsWindows() && Directory.Exists(objects))
            foreach (var file in Directory.EnumerateFiles(objects, "*", SearchOption.AllDirectories))
                File.SetAttributes(file, FileAttributes.Normal);
        Directory.Delete(Root, true);
    }

    [Fact]
    public async Task InspectKeepsInterfaceSourceAndLinksWithinTheCharacterLimit()
    {
        File.WriteAllText(Path.Combine(Root, "App", "App.cs"), """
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
        using var writer = await RestoreAndOpenWriterAsync();
        await PublishInitialAsync(writer, token);

        JsonElement Inspect(int maxChars) => JsonElement.Parse(IndexTools.Query(Root, options.IndexPath, "inspect",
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
    [InlineData(false, false, true)]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    [InlineData(true, true, true)]
    [InlineData(false, true, false)]
    public async Task WatchKeepsSavesThatArriveAsTheFirstGenerationIsAdopted(bool added, bool resident, bool notifications)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(60));
        var watchToken = deadline.Token;
        await Restore(watchToken);
        var path = Path.Combine(Root, added ? "New.md" : "Guide.md");
        var recorded = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var published = new TaskCompletionSource<SyncPlan>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var writer = OpenWriter();
        using var executor = new CoordinatorExecutor(writer);
        using var queries = resident ? new IndexToolSession(options.IndexPath) : null;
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
                recorded.TrySetResult(!notifications || SpinWait.SpinUntil(() => watcher.Revision != revision,TimeSpan.FromSeconds(5)));
            }};
        }, queries);
        active = owner;
        owner.StartWatch(new(options,false),TimeSpan.FromHours(1),notifications);
        if (resident)
            Assert.Null((await owner.UpdateAsync(new(options, true), "mcp", watchToken)).ErrorCode);
        Assert.True(await recorded.Task.WaitAsync(watchToken));
        var plan = await published.Task.WaitAsync(watchToken);
        using var reader = OpenReader(watchToken);
        Assert.NotEmpty(reader.Search("CommittedDuringAdoption",token:watchToken));
        if (added || !notifications) Assert.Contains(options.Target,plan.Inputs);
        else Assert.Equal([path],plan.Inputs);
    }

    [Fact]
    public async Task ExplicitSyncIncludesDocumentsSavedDuringPublication()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(60));
        var current = deadline.Token;
        var other = Path.Combine(Root, "Details.md");
        File.WriteAllText(other, "# Original");
        using var writer = await RestoreAndOpenWriterAsync();
        var initial = await PublishInitialAsync(writer, current);
        using var executor = new CoordinatorExecutor(writer);
        var queued = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var observed = false;
        CoordinatorWatch? monitor = null;
        await using var owner = new CliCoordinator(writer, async (update, ct) =>
        {
            if (update.Options.Plan == null && !queued.Task.IsCompleted)
            {
                File.WriteAllText(GuidePath, "# TransientGuide");
                await queued.Task.WaitAsync(current);
            }
            var planned = update.Options.Plan == null ? IncrementalSyncPlanner.Plan(update, ct) : update;
            var build = await executor.BuildAsync(planned, ct);
            if (observed || monitor == null || update.Options.Plan?.MarkdownOnly != true) return build;
            return build with { VerifySelection = () =>
            {
                var before = monitor.Revision;
                File.WriteAllText(other, "# RelatedDetails");
                File.WriteAllText(GuidePath, "# RevisedGuide");
                observed = SpinWait.SpinUntil(() => monitor.Revision > before, TimeSpan.FromSeconds(5));
                build.VerifySelection();
            }};
        });
        var update = new CoordinatorUpdate(options, false);
        owner.StartWatch(update, TimeSpan.FromHours(1));
        while (owner.Status("start").Result == null) await Task.Delay(10, current);
        monitor = owner.Watch!;
        owner.RequestAccepted = id => { if (id == "watch") queued.TrySetResult(); };
        var reply = await owner.UpdateAsync(update, "save", current);
        Assert.True(observed);
        Assert.Null(reply.ErrorCode);
        using var reader = OpenReader(current);
        Assert.Equal(initial.Snapshot.Graph.Generation + 1, reply.Result!.Generation);
        Assert.Equal(reader.Generation, reply.Result.Generation);
        Assert.Empty(reader.Search("TransientGuide", token: current));
        Assert.NotEmpty(reader.Search("RevisedGuide", token: current));
        Assert.NotEmpty(reader.Search("RelatedDetails", token: current));
    }

    [Fact]
    public async Task ARepeatedMarkdownNotificationKeepsThePublishedGeneration()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(60));
        var current = deadline.Token;
        using var writer = await RestoreAndOpenWriterAsync();
        using var queries = new IndexToolSession(options.IndexPath);
        await using var owner = new CliCoordinator(writer, queries: queries);
        var update = new CoordinatorUpdate(options, false);
        owner.StartWatch(update, TimeSpan.FromHours(1));
        var first = await owner.UpdateAsync(new(options, true), "mcp", current);
        Assert.Null(first.ErrorCode);
        var stamp = File.GetLastWriteTimeUtc(GuidePath);
        var duplicate = await Save(() => File.WriteAllBytes(GuidePath, File.ReadAllBytes(GuidePath)));
        Assert.Equal("noop", duplicate.UpdateMode);
        Assert.Equal(first.Result!.SnapshotId, duplicate.SnapshotId);
        Assert.Equal(first.Result.Generation, duplicate.Generation);
        Assert.Equal((first.Result.Files, first.Result.Nodes, first.Result.Edges), (duplicate.Files, duplicate.Nodes, duplicate.Edges));
        var next = await Save(() =>
        {
            File.WriteAllText(GuidePath, File.ReadAllText(GuidePath).Replace("# Guide", "# Topic"));
            File.SetLastWriteTimeUtc(GuidePath, stamp);
        });
        Assert.Equal(first.Result.Generation + 1, next.Generation);
        using var reader = OpenReader(current);
        Assert.NotEmpty(reader.Search("Topic", token: current));

        async Task<CoordinatorResult> Save(Action save)
        {
            var queued = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            owner.RequestAccepted = id => { if (id == "watch") queued.TrySetResult(); };
            save();
            await queued.Task.WaitAsync(current);
            while (owner.Status("watch").State is "dirty" or "updating") await Task.Delay(10, current);
            var reply = owner.Status("watch");
            Assert.Null(reply.ErrorCode);
            return reply.Result!;
        }
    }

    [Fact]
    public async Task ExplicitSyncInterruptsOnlyTheObsoletePeriodicScan()
    {
        using var writer = await RestoreAndOpenWriterAsync();
        var first = await PublishInitialAsync(writer, token);
        await using var owner = new CliCoordinator(writer);
        var started = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var watch = owner.UpdateAsync(new(options with { RecheckContentHashes = true }, false), "watch", token, scan =>
        {
            if (started.TrySetResult(scan)) release.Wait(scan);
        });
        var scanning = await started.Task.WaitAsync(token);
        Task<CoordinatorReply> save;
        try
        {
            var timestamp = File.GetLastWriteTimeUtc(GuidePath);
            File.WriteAllText(GuidePath, File.ReadAllText(GuidePath).Replace("# Guide", "# Topic"));
            File.SetLastWriteTimeUtc(GuidePath, timestamp);
            save = owner.UpdateAsync(new(options, false), "save", token);
            Assert.True(scanning.IsCancellationRequested);
        }
        finally { release.Set(); }
        Assert.Equal("COORDINATOR_SUPERSEDED", (await watch).ErrorCode);
        Assert.Null((await save).ErrorCode);
        using var reader = OpenReader(token);
        Assert.NotEmpty(reader.Search("Topic", token: token));
        Assert.Equal(first.Snapshot.Graph.Generation + 1, reader.Generation);
    }

    [Fact]
    public async Task SupersededWatchStartupStillChecksBytesWithPreservedTimestamps()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(60));
        var watchToken = deadline.Token;
        await Restore(watchToken);
        using var writer = OpenWriter();
        var full = await PublishInitialAsync(writer, watchToken);
        var stamp = File.GetLastWriteTimeUtc(GuidePath);
        File.WriteAllText(GuidePath, File.ReadAllText(GuidePath).Replace("# Guide", "# Topic"));
        File.SetLastWriteTimeUtc(GuidePath, stamp);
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
        while (owner.Status("initial") is { Result: null, ErrorCode: null }) await Task.Delay(10, watchToken);
        Assert.Null(owner.Status("initial").ErrorCode);
        Assert.Equal("markdown-delta", owner.Status("initial").Result?.UpdateMode);
        using var reader = OpenReader(watchToken);
        Assert.NotEmpty(reader.Search("Topic", token: watchToken));
        Assert.Equal(full.Snapshot.Graph.Generation + 1, reader.Generation);
        owner.Watch!.SetNotificationsEnabled(false);
        File.WriteAllText(GuidePath, "# SharedChange");
        await IncrementalSyncPlanner.SyncMarkdownAsync(Root, options.IndexPath, watchToken);
        using var next = OpenReader(watchToken);
        Assert.NotEmpty(next.Search("SharedChange", token: watchToken));
        Assert.Equal(reader.Generation + 1, next.Generation);
    }

    [Fact(DisplayName = "Project caches distinguish endpoints with the same member ID and preserve source spans")]
    public async Task CachePreservesReusedMemberIdentities()
    {
        await Restore(token);
        var build = await CliIndexer.BuildForPublicationAsync(options, null, token);
        var app = build.Snapshot.Projects.Single(p => p.Name == "App").BuildCache;
        var project = Assert.Single(ProjectCache.Decode(app, token));
        var template = project.Extraction.Evidence.First(x => x.Evidence.TargetMemberId != null);
        using var encoder = new ProjectCache.Encoder();
        var library = build.Snapshot.Projects.Single(p => p.Name == "Library").BuildCache;
        var saved = Assert.Single(ProjectCache.Decode(library, token));
        var method = Assert.Single(saved.Contracts!, pair => pair.Key == "M:Library.Read").Value;
        Assert.Equal("T:Library", method.Owner);
        Assert.StartsWith("M:Library.Read|", method.Signature);
        Assert.Equal(library, encoder.Encode([saved]).ToArray());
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
            var decoded = Assert.Single(ProjectCache.Decode(encoder.Encode([variant]).ToArray(), token));
            Assert.Equal(facts, decoded.Extraction.Evidence);
            Assert.True(ProjectCache.Same(variant, decoded));
            var changed = facts.ToArray();
            changed[values[0]] = changed[values[0]] with { Access = "changed" };
            Assert.False(ProjectCache.Same(variant, variant with { Extraction = variant.Extraction with { Evidence = changed } }));
        }, iter: 32, threads: 1);
        Assert.Equal(app, encoder.Encode([project]).ToArray());
    }

    [Fact(DisplayName = "Generated C# body, public API and Markdown edits preserve the full graph")]
    public async Task IncrementalGraphMatchesColdAfterEdits()
    {
        using var writer = await RestoreAndOpenWriterAsync();
        var full = await PublishInitialAsync(writer, token);
        Assert.NotEmpty(full.Snapshot.StoredGeneratedBodies);
        var update = new CoordinatorUpdate(options, false);
        Assert.NotNull(IncrementalSyncPlanner.Plan(update, token).Noop);

        await Gen.Int[1, 50_000].SampleAsync(async value =>
        {
            var body = "System.Math.Abs(" + value + ")";
            WriteLibrary(body, 0);
            await Compare("tier1a-local");
            WriteLibrary(body, value);
            await Compare("tier1b-cascade");
            File.AppendAllText(GuidePath, $"# 保存 {value}\n\n[Broken](missing-{value}.md)\n");
            await Compare("markdown-delta");
            WriteLibrary("0", 0);
            await Compare("tier1b-cascade");
        }, iter: 2, threads: 1);

        File.WriteAllText(LibrarySourcePath, File.ReadAllText(LibrarySourcePath).Replace("""GeneratedRegex("ab")""", """GeneratedRegex("ab+")"""));
        await Compare("tier1a-local");

        using (var current = OpenReader(token))
        {
            var previous = current.Snapshot(token);
            var broken = previous with { Projects = previous.Projects.Select(p => p with { BuildCache = "[]"u8.ToArray() }).ToArray() };
            WriteLibrary("1", 1);
            var recovered = await CliIndexer.BuildForPublicationAsync(options, broken, token);
            Assert.Equal("tier2-full", recovered.SyncMode);
            Assert.All(recovered.Snapshot.Projects, p => Assert.NotEmpty(p.BuildCache));
        }

        async Task Compare(string mode)
        {
            using var current = OpenReader(token);
            var previous = current.Snapshot(token);
            var delta = await CliIndexer.BuildForPublicationAsync(options, previous, token);
            Assert.Equal(mode, delta.SyncMode);
            if (mode == "tier1a-local")
                Assert.Contains(delta.Snapshot.Graph.Diagnostics!, d => d.Code == "cli.projectCollectorsReused" && d.Count == 1);
            if (mode == "tier1b-cascade")
                Assert.Contains(delta.Snapshot.Graph.Diagnostics!, d => d.Code == "cli.projectCollectorsExtracted" && d.Count == 2);
            delta.Publish(writer, token);
            var cold = await CliIndexer.BuildForPublicationAsync(oracle, previous, token);
            Assert.Equal(cold.Snapshot.StoredGeneratedBodies, delta.Snapshot.StoredGeneratedBodies);
            using var independent = IndexWriter.Open(Root, oracle.IndexPath, options.WorkspaceUuid, true);
            independent.WriteFull(cold.Snapshot, token, cold.VerifySelection);
            Assert.Equal(ReadGraph(oracle.IndexPath), ReadGraph(options.IndexPath));
        }
    }

    [Fact(DisplayName = "Razor generated sources and call sites match a cold build after C# and markup edits")]
    public async Task RazorGraphMatchesColdAfterEdits()
    {
        var app = CreateRazorApp();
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
        using var writer = await RestoreAndOpenWriterAsync();
        var full = await PublishInitialAsync(writer, token);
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
            using var reader = OpenReader(token);
            var previous = reader.Snapshot(token);
            var delta = await CliIndexer.BuildForPublicationAsync(options, previous, token);
            Assert.Equal("tier1a-local", delta.SyncMode);
            Assert.Contains(delta.Snapshot.StoredGeneratedBodies, b => b.Body.Contains(route));
            delta.Publish(writer, token);
            var cold = await CliIndexer.BuildForPublicationAsync(oracle, previous, token);
            if (route == "/new")
            {
                Assert.DoesNotContain(cold.Snapshot.Graph.Diagnostics!, d => d.Code == "cli.compilerErrors");
                Assert.Contains(cold.Snapshot.StoredGeneratedBodies, b =>
                    b.Body.Contains("MatchLetters()") && !b.Body.Contains("GeneratedRegexAttribute(\"abc\")"));
            }
            Assert.Equal(cold.Snapshot.StoredGeneratedBodies.Select(b => b.Body).Order(), delta.Snapshot.StoredGeneratedBodies.Select(b => b.Body).Order());
            using var independent = IndexWriter.Open(Root, oracle.IndexPath, options.WorkspaceUuid, true);
            independent.WriteFull(cold.Snapshot, token, cold.VerifySelection);
            Assert.Equal(ReadGraph(oracle.IndexPath), ReadGraph(options.IndexPath));
        }
    }

    [Fact(DisplayName = "Watch catches saved edits and keeps the previous epoch through idle scans")]
    public async Task WatchUsesIncrementalPipeline()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(2));
        await Restore(timeout.Token);
        using var writer = OpenWriter();
        await using var owner = new CliCoordinator(writer);
        owner.StartWatch(new(options, false), TimeSpan.FromSeconds(1));
        await Observe(1, "tier2-full");
        await Observe(1, "noop");
        WriteLibrary("System.Math.Abs(1)", 0);
        using var code = Edit("Library/Library.cs");
        await Observe(2, "tier1a-local");
        File.WriteAllText(GuidePath, "# 保存");
        using var guide = Edit("Guide.md");
        await Observe(3, "markdown-delta");

        Microsoft.Win32.SafeHandles.SafeFileHandle Edit(string path)
            => File.OpenHandle(Path.Combine(Root, path), FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);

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
}
