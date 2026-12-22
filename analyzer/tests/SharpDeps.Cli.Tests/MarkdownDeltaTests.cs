namespace SharpDeps.Cli.Tests;

using System.IO.Pipes;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using SharpDeps.Analysis.Contracts.Harness;
using SharpDeps.Index;
using Xunit;

public sealed partial class IncrementalSyncTests
{
    [Fact]
    public async Task PublishedCallersRemainSearchableAndResolvableFromNewDocumentation()
    {
        using var fixture = new Fixture();
        var token = TestContext.Current.CancellationToken;
        var options = fixture.Options;
        const int callers = 1200;
        File.WriteAllLines(Path.Combine(fixture.Root, "App/Exports.cs"),
            ["public static class Exports {", .. Enumerable.Range(1, callers)
                .Select(i => $"public static int Export{i:D4}() => Library.Read();"), "}"]);
        var guide = Path.Combine(fixture.Root, "Guide.md");
        File.WriteAllText(guide, "# Exports\n");
        await fixture.Restore(token);
        using var writer = IndexWriter.Open(fixture.Root, options.IndexPath, options.WorkspaceUuid, true);
        (await CliIndexer.BuildForPublicationAsync(options, null, token)).Publish(writer, token);
        using var session = new IndexToolSession(options.IndexPath);
        var request = JsonSerializer.SerializeToElement(new { workspaceUuid = options.WorkspaceUuid, symbol = "Exports.Export1200" });
        string Relations() => session.Query(fixture.Root, "relations", request, token: token);
        Assert.DoesNotContain("mentions_symbol", Relations());
        File.AppendAllText(guide, "\nUse Export1200.\n");
        using var executor = new CoordinatorExecutor(writer);
        var update = await executor.BuildAsync(IncrementalSyncPlanner.Plan(new(options, false), token), token);
        try
        {
            Assert.Equal("markdown-delta", update.SyncMode);
            update.Publish(writer, token);
        }
        finally { update.DiscardPreparedState?.Invoke(); }

        var metrics = Path.Combine(fixture.Root, ".sharpdeps", "query-metrics");
        using (var run = SharpDeps.Analysis.Core.Diagnostics.PhaseMetrics.Start(metrics, "fixture")!)
        {
            var result = Relations();
            Assert.Contains("mentions_symbol",result);
            Assert.Contains("Library.Read",result);
            run.Complete();
        }
        Assert.Contains("query.csr-reused", PositiveCounters(metrics));

        using var reader = IndexReader.Open(options.IndexPath, options.WorkspaceUuid, token);
        var graph = reader.Snapshot(token).Graph;
        var last = Assert.Single(graph.Nodes, node => node is { Kind: HarnessNodeKind.Member, Name: "Export1200" });
        var mention = Assert.Single(graph.Nodes, node => node is { Kind: HarnessNodeKind.SymbolMention, Name: "Export1200" });
        Assert.Contains(reader.Search(last.Name, token: token), hit => hit.NodeId == last.Id);
        Assert.Contains(graph.Edges, edge => edge.Kind == "mentions_symbol" && edge.SourceNodeId == mention.Id && edge.TargetNodeId == last.Id);
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = options.IndexPath, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        db.Open();
        using var query = db.CreateCommand();
        query.CommandText = """
            SELECT count(DISTINCT caller.sid)
            FROM edges JOIN symbols caller ON caller.sid=src_sid JOIN symbols target ON target.sid=dst_sid
            WHERE caller.full_name GLOB 'Exports.Export*' AND target.full_name='Library.Read'
              AND first_line=CAST(substr(caller.name,7) AS INTEGER)+1
            """;
        Assert.Equal((long)callers, query.ExecuteScalar());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BodyEditsReuseDocumentsUntilAnUnresolvedNameGainsACandidate(bool explicitReference)
    {
        using var fixture = new Fixture();
        var token = TestContext.Current.CancellationToken;
        await fixture.Restore(token);
        var options = fixture.Options;
        File.WriteAllText(Path.Combine(fixture.Root, "Guide.md"),
            (explicitReference ? "---\nsharpdeps:\n  symbols: [Library.Read, System.Math.Abs]\n---\n\n# Guide\n"
                : "# Guide\n\nUses `System.Math.Abs`.\n") + "\n[Library](Library/Library.cs)\n");
        using var writer = IndexWriter.Open(fixture.Root, options.IndexPath, options.WorkspaceUuid, true);
        var full = await CliIndexer.BuildForPublicationAsync(options, null, token);
        full.Publish(writer, token);
        using var executor = new CoordinatorExecutor(writer);
        await Compare("System.String.Empty.Length", 0, 0);
        await Compare("System.Math.Abs(-1)", 1, 0);
        await Compare("System.String.Empty.Length", 0, 1);

        async Task Compare(string body, int prepared, int cacheHits)
        {
            fixture.WriteLibrary(body, 0);
            var update = IncrementalSyncPlanner.Plan(new(options, false), token);
            var delta = await executor.BuildAsync(update, token);
            try
            {
                Assert.Equal("tier1a-local", delta.SyncMode);
                Assert.Equal(prepared, delta.MarkdownPrepareCalls);
                Assert.Equal(cacheHits, delta.MarkdownPreparedCacheHits);
                delta.Publish(writer, token);
                delta.AdoptCommittedState?.Invoke();
            }
            finally { delta.DiscardPreparedState?.Invoke(); }
            var oracle = options with { IndexPath = Path.Combine(fixture.Root, ".sharpdeps", "oracle.sqlite"), AllowSemanticReuse = false };
            var cold = await CliIndexer.BuildForPublicationAsync(oracle, delta.Snapshot, token);
            using var independent = IndexWriter.Open(fixture.Root, oracle.IndexPath, options.WorkspaceUuid, true);
            independent.WriteFull(cold.Snapshot, token, cold.VerifySelection);
            Assert.Equal(ReadGraph(oracle.IndexPath), ReadGraph(options.IndexPath));
        }
    }

    [Theory]
    [InlineData(false, "context")]
    [InlineData(true, "context")]
    [InlineData(false, "windybay")]
    [InlineData(false, null)]
    public async Task RemovingTrailingHeadingsPreservesSearchLinksAndTheRemainingGraph(bool appendFirst, string? anchor)
    {
        using var fixture = new Fixture();
        var token = TestContext.Current.CancellationToken;
        await fixture.Restore(token);
        var options = fixture.Options;
        var path = Path.Combine(fixture.Root, "Guide.md");
        var original = anchor == null
            ? "---\ntitle: Guide\n---\n\n# Guide\n\n## Context\n\n[Library](Library/Library.cs) and `Library.Read`.\n\n~~~\nCode\n~~~\n\n"
            : "<p>\n<img alt=\"Library\" src=\"logo.png\"/>\n</p>\n\n# Guide\n\n## Context\n\n[More](Other.md) and `Library.Read`.\n";
        var suffix = new[] { "\n\n### AlpineMeadow\n", "\n\n#### WindyBay\n", "\n\n### NorthPort\n" };
        File.WriteAllText(path, original + (appendFirst ? suffix[0] : string.Concat(suffix)));
        if (anchor != null)
            File.WriteAllText(Path.Combine(fixture.Root, "Other.md"), $"# Other\n\n[Section](Guide.md#{anchor})\n");
        if (appendFirst)
            File.AppendAllText(Path.Combine(fixture.Root, "App", "App.cs"), "class Callers {" +
                string.Concat(Enumerable.Range(0, 1024).Select(n => $"int Call{n}() => Library.Read();")) + "}");
        using var writer = IndexWriter.Open(fixture.Root, options.IndexPath, options.WorkspaceUuid, true);
        var full = await CliIndexer.BuildForPublicationAsync(options, null, token);
        full.Publish(writer, token);
        using var executor = new CoordinatorExecutor(writer);
        if (appendFirst)
            foreach (var heading in suffix.Skip(1))
            {
                File.AppendAllText(path, heading);
                await Publish();
            }
        using (var prior = IndexReader.Open(options.IndexPath, options.WorkspaceUuid, token))
            Assert.NotEmpty(prior.Search("WindyBay", token: token));
        if (appendFirst) Assert.Contains("NorthPort", Children());
        File.WriteAllText(path, original);
        await Publish();
        if (appendFirst)
        {
            var children = Children();
            Assert.DoesNotContain("AlpineMeadow", children);
            Assert.DoesNotContain("NorthPort", children);
        }
        using var actual = IndexReader.Open(options.IndexPath, options.WorkspaceUuid, token);
        Assert.Empty(actual.Search("WindyBay", token: token));
        var oracle = options with { IndexPath = Path.Combine(fixture.Root, ".sharpdeps", "oracle.sqlite"), AllowSemanticReuse = false };
        var cold = await CliIndexer.BuildForPublicationAsync(oracle, full.Snapshot, token);
        using var independent = IndexWriter.Open(fixture.Root, oracle.IndexPath, options.WorkspaceUuid, true);
        independent.WriteFull(cold.Snapshot, token, cold.VerifySelection);
        Assert.Equal(ReadGraph(oracle.IndexPath), ReadGraph(options.IndexPath));
        var differences = FullBuildOracle.Differences(new(cold.Snapshot, [], [], Environment.ProcessId),
            new(actual.Snapshot(token), [], [], Environment.ProcessId));
        Assert.True(differences.Count == 0, string.Join(Environment.NewLine, differences.Take(15)));

        if (anchor == null)
        {
            File.AppendAllText(path, "\nNext paragraph.\n");
            await Publish();
        }

        string Children() => IndexTools.Query(fixture.Root, options.IndexPath, "relations",
            JsonSerializer.SerializeToElement(new { workspaceUuid = options.WorkspaceUuid, symbol = "Context",
                edgeKinds = new[] { "contains" }, direction = "outgoing" }), cancellationToken: token);

        async Task Publish()
        {
            var delta = await executor.BuildAsync(IncrementalSyncPlanner.Plan(
                new(options, false), token), token);
            Assert.Equal("markdown-delta", delta.SyncMode);
            delta.Publish(writer, token);
            delta.AdoptCommittedState!();
            delta.DiscardPreparedState!();
        }
    }

    [Fact]
    public async Task ParagraphReplacementsKeepLaterLinksAndSymbolLocations()
    {
        using var fixture = new Fixture();
        var token = TestContext.Current.CancellationToken;
        await fixture.Restore(token);
        var options = fixture.Options;
        var path = Path.Combine(fixture.Root, "Guide.md");
        var markdown = "# Guide\r\n\r\n旧版の手順。\r\n\r\n保存の説明。\r\n\r\n[Details](Other.md)\r\n\r\n## Details\r\n\r\n`Library.Read`\r\n";
        File.WriteAllText(path, markdown);
        File.WriteAllText(Path.Combine(fixture.Root, "Other.md"), "# Other\n");
        using var writer = IndexWriter.Open(fixture.Root, options.IndexPath, options.WorkspaceUuid, true);
        var full = await CliIndexer.BuildForPublicationAsync(options, null, token);
        full.Publish(writer, token);
        using var executor = new CoordinatorExecutor(writer);
        foreach (var (oldText, replacement) in new[] { ("旧版の手順", "新版の手順"), ("新版の手順", "変更後は、次の手順を確認。設定も確認"), ("保存の説明", "保存方法") })
        {
            markdown = markdown.Replace(oldText, replacement);
            File.WriteAllText(path, markdown);
            var build = await executor.BuildAsync(IncrementalSyncPlanner.Plan(new(options, false), token), token);
            try
            {
                Assert.Equal(1, build.MarkdownPrepareCalls);
                build.Publish(writer, token);
                build.AdoptCommittedState!();
            }
            finally { build.DiscardPreparedState!(); }
        }
        using var actual = IndexReader.Open(options.IndexPath, options.WorkspaceUuid, token);
        var saved = actual.Snapshot(token);
        var oracle = options with { IndexPath = Path.Combine(fixture.Root, ".sharpdeps", "oracle.sqlite"), AllowSemanticReuse = false };
        var cold = await CliIndexer.BuildForPublicationAsync(oracle, full.Snapshot, token);
        using var independent = IndexWriter.Open(fixture.Root, oracle.IndexPath, options.WorkspaceUuid, true);
        independent.WriteFull(cold.Snapshot, token, cold.VerifySelection);
        using var expected = IndexReader.Open(oracle.IndexPath, options.WorkspaceUuid, token);
        Assert.Empty(actual.Search("旧版", token: token));
        Assert.NotEmpty(actual.Search("保存方法", token: token));
        Assert.Equal(ReadGraph(oracle.IndexPath), ReadGraph(options.IndexPath));
        var differences = FullBuildOracle.Differences(new(expected.Snapshot(token), [], [], Environment.ProcessId),
            new(saved, [], [], Environment.ProcessId));
        Assert.True(differences.Count == 0, string.Join(Environment.NewLine, differences.Take(20)));
    }

    [Fact]
    public async Task ReplacingTheLastRepeatedParagraphKeepsTheFirstSearchHit()
    {
        using var fixture = new Fixture();
        var token = TestContext.Current.CancellationToken;
        await fixture.Restore(token);
        var options = fixture.Options;
        var path = Path.Combine(fixture.Root, "Guide.md");
        const string prefix = "# Guide\n\n## Notes\n\nPreservedGarden.\n\n";
        File.WriteAllText(path, prefix + "PreservedGarden.\n");
        using var writer = IndexWriter.Open(fixture.Root, options.IndexPath, options.WorkspaceUuid, true);
        var full = await CliIndexer.BuildForPublicationAsync(options, null, token);
        full.Publish(writer, token);
        using var executor = new CoordinatorExecutor(writer);
        File.WriteAllText(path, prefix + "SecondPhrase.\n");
        var delta = await executor.BuildAsync(IncrementalSyncPlanner.Plan(new(options, false), token), token);
        try { delta.Publish(writer, token); }
        finally { delta.DiscardPreparedState?.Invoke(); }
        using var actual = IndexReader.Open(options.IndexPath, options.WorkspaceUuid, token);
        Assert.NotEmpty(actual.Search("PreservedGarden", token: token));
        Assert.NotEmpty(actual.Search("SecondPhrase", token: token));
    }

    [Theory]
    [InlineData("App/Later.md", "# New document")]
    [InlineData("Library/Later.cs", "class Later {}")]
    public async Task MarkdownPublicationRechecksInputMembershipAfterPlanning(string relative, string text)
    {
        using var fixture = new Fixture();
        var token = TestContext.Current.CancellationToken;
        await fixture.Restore(token);
        var options = fixture.Options;
        File.WriteAllText(Path.Combine(fixture.Root, "Guide.md"), "# Guide\n\nOriginal.\n");
        using var writer = IndexWriter.Open(fixture.Root, options.IndexPath, options.WorkspaceUuid, true);
        var full = await CliIndexer.BuildForPublicationAsync(options, null, token);
        full.Publish(writer, token);
        using var executor = new CoordinatorExecutor(writer);
        File.AppendAllText(Path.Combine(fixture.Root, "Guide.md"), "\n## Another paragraph\n");
        var plan = IncrementalSyncPlanner.Plan(new(options, false), token);
        File.WriteAllText(Path.Combine(fixture.Root, relative), text);
        var delta = await executor.BuildAsync(plan, token);
        try
        {
            Assert.Equal("SOURCE_CHANGED_SINCE_STAGING", Assert.Throws<CliIndexException>(() => delta.Publish(writer, token)).Code);
            using var actual = IndexReader.Open(options.IndexPath, options.WorkspaceUuid, token);
            Assert.Equal(full.Snapshot.Graph.Generation, actual.Generation);
        }
        finally { delta.DiscardPreparedState?.Invoke(); }
    }

    [Fact]
    public async Task StandaloneSyncRechecksUnreportedSourceEditsBeforePublishingMarkdown()
    {
        using var fixture = new Fixture();
        var token = TestContext.Current.CancellationToken;
        var options = fixture.Options;
        await fixture.Restore(token);
        string[] args = ["sync", "--trusted", "--root", fixture.Root, "--json", "--quiet"];
        using var output = new StringWriter();
        Task<int> Sync() => CliApplication.TryStandaloneAsync(args, output, TextWriter.Null, token);
        Assert.Equal(CliApplication.ManagedCommand, await Sync());
        Assert.False(File.Exists(options.IndexPath));
        using (var writer = IndexWriter.Open(fixture.Root, options.IndexPath, options.WorkspaceUuid, true))
        {
            (await CliIndexer.BuildForPublicationAsync(options, null, token)).Publish(writer, token);
            Assert.Equal(CliApplication.ManagedCommand, await Sync());
        }
        var guide = Path.Combine(fixture.Root, "Guide.md");
        File.AppendAllText(guide, "\n## New section\n");
        var code = Path.Combine(fixture.Root, "Library/Library.cs");
        var original = File.ReadAllBytes(code);
        var time = File.GetLastWriteTimeUtc(code);
        fixture.WriteLibrary("1", 0);
        File.SetLastWriteTimeUtc(code, time);
        Assert.Equal(CliApplication.ManagedCommand, await Sync());
        Assert.Equal("", output.ToString());
        using (var before = IndexReader.Open(options.IndexPath, options.WorkspaceUuid, token))
            Assert.Equal(1, before.Generation);
        File.WriteAllBytes(code, original);
        Assert.Equal(0, await Sync());
        using var result = JsonDocument.Parse(output.ToString());
        Assert.Equal("markdown-delta", result.RootElement.GetProperty("syncMode").GetString());
        using var after = IndexReader.Open(options.IndexPath, options.WorkspaceUuid, token);
        Assert.Equal(2, after.Generation);
        Assert.Contains(after.Snapshot(token).Graph.Nodes, node => node.Anchor == "new-section");
    }

    [Fact]
    public async Task SyncDoesNotSendAnUpdateToAnEndpointWithoutTheWriterLease()
    {
        using var fixture = new Fixture();
        var token = TestContext.Current.CancellationToken;
        var options = fixture.Options;
        await fixture.Restore(token);
        using (var writer = IndexWriter.Open(fixture.Root, options.IndexPath, options.WorkspaceUuid, true))
            (await CliIndexer.BuildForPublicationAsync(options, null, token)).Publish(writer, token);

        var instance = Guid.NewGuid();
        var endpoint = "sharpdeps-" + instance.ToString("N");
        using var pipe = new NamedPipeServerStream(endpoint, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.CurrentUserOnly | PipeOptions.Asynchronous);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var connected = pipe.WaitForConnectionAsync(stop.Token);
        CoordinatorProtocol.Publish(new(CoordinatorProtocol.Version, instance, options.WorkspaceUuid,
            fixture.Root, options.IndexPath, endpoint, Environment.ProcessId, DateTime.UnixEpoch.ToString("O")));
        File.AppendAllText(Path.Combine(fixture.Root, "Guide.md"), "\n## New section\n");
        using var output = new StringWriter();
        var sync = CliApplication.RunAsync(["sync", "--trusted", "--root", fixture.Root, "--target",
            options.Target, "--index", options.IndexPath, "--configuration", options.Configuration, "--json"],
            output, TextWriter.Null, token);
        if (await Task.WhenAny(connected, sync) == connected) pipe.Disconnect();
        var exit = await sync;
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => connected);
        Assert.Equal(0, exit);
        using var reply = JsonDocument.Parse(output.ToString());
        Assert.Equal("markdown-delta", reply.RootElement.GetProperty("syncMode").GetString());
    }

    [Fact]
    public async Task JoinedSyncReturnsOnlyTheOwnersResultAfterALocalReadFailure()
    {
        using var fixture = new Fixture();
        var token = TestContext.Current.CancellationToken;
        await fixture.Restore(token);
        var options = fixture.Options;
        using var writer = IndexWriter.Open(fixture.Root, options.IndexPath, options.WorkspaceUuid, true);
        (await CliIndexer.BuildForPublicationAsync(options, null, token)).Publish(writer, token);
        await using var owner = new CliCoordinator(writer);
        File.AppendAllText(Path.Combine(fixture.Root, "Guide.md"), "\n## New section\n");
        var source = Path.Combine(fixture.Root, "App", "App.cs");
        File.SetLastWriteTimeUtc(source, File.GetLastWriteTimeUtc(source).AddMinutes(-1));
        using var editing = new FileStream(source, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        owner.RequestAccepted = _ => editing.Dispose();

        using var output = new StringWriter();
        var exit = await CliApplication.RunAsync(["sync", "--trusted", "--root", fixture.Root, "--target",
            options.Target, "--index", options.IndexPath, "--configuration", options.Configuration, "--json"],
            output, TextWriter.Null, token);

        Assert.True(exit == 0, output.ToString());
        using var reply = JsonDocument.Parse(output.ToString());
        using var reader = IndexReader.Open(options.IndexPath, options.WorkspaceUuid, token);
        Assert.Equal(2, reader.Generation);
        Assert.Equal(reader.Generation, reply.RootElement.GetProperty("epoch").GetInt64());
    }

    [Fact]
    public async Task SyncJoiningADocumentWriterRechecksTheCommittedGeneration()
    {
        using var fixture = new Fixture();
        var token = TestContext.Current.CancellationToken;
        await fixture.Restore(token);
        var options = fixture.Options;
        var path = Path.Combine(fixture.Root, "Guide.md");
        File.WriteAllText(path, "# Guide\n\nExisting description.\n");
        var output = new StringWriter();
        Task<int> pending;
        long expected;
        using (var writer = IndexWriter.Open(fixture.Root, options.IndexPath, options.WorkspaceUuid, true))
        {
            var full = await CliIndexer.BuildForPublicationAsync(options, null, token);
            full.Publish(writer, token);
            File.AppendAllText(path, "\n## New information\n");
            using var executor = new CoordinatorExecutor(writer);
            var delta = await executor.BuildAsync(IncrementalSyncPlanner.Plan(new(options, false), token), token);
            try
            {
                pending = CliApplication.RunAsync(["sync", "--trusted", "--root", fixture.Root, "--target",
                    options.Target, "--index", options.IndexPath, "--configuration", options.Configuration, "--json"],
                    output, TextWriter.Null, token);
                delta.Publish(writer, token);
                expected = delta.Snapshot.Graph.Generation;
            }
            finally { delta.DiscardPreparedState?.Invoke(); }
        }
        Assert.Equal(0, await pending);
        using var result = JsonDocument.Parse(output.ToString());
        Assert.Equal("noop", result.RootElement.GetProperty("syncMode").GetString());
        Assert.Equal(expected, result.RootElement.GetProperty("epoch").GetInt64());
    }

    [Theory]
    [InlineData("\n## Additional information\n", "additional-information")]
    [InlineData("\n## Additional information\n", "app")]
    [InlineData("\n## Additional Library Read Library Pattern\n", "app")]
    [InlineData("\n## Additional Library reference\n\nApp calls Library twice.\n", "app")]
    [InlineData("\r\n## Additional information\r\n\r\n変更はLibraryで確認。\r\n", "app")]
    [InlineData("\nAdditional 12Library App App references.\n", "app")]
    [InlineData("\n## Guide\n", "guide")]
    [InlineData("\r\n変更内容を保存。\r\n", "app")]
    [InlineData("\r\n変更内容を保存。\r\n", "app", "\r\nTemporary prose awaiting cleanup.\r\n")]
    public async Task LiteralTailKeepsDocumentAndSymbolEvidence(string edit, string anchor, string previous = "")
    {
        using var fixture = new Fixture();
        var token = TestContext.Current.CancellationToken;
        await fixture.Restore(token);
        var options = fixture.Options;
        var path = Path.Combine(fixture.Root, "Guide.md");
        File.WriteAllText(path, "---\nsharpdeps:\n  symbols: [Library.Read]\n---\n\n# Guide\n\n## Inner\n\n" +
            "[external](https://example.org/) `Library`.\n\n```csharp\nLibrary.Read();\n```\n\n### App\n\n[Doc](Other.md)\n" + previous);
        File.WriteAllText(Path.Combine(fixture.Root, "Other.md"), $"[Read](Guide.md#{anchor})\n");
        using var writer = IndexWriter.Open(fixture.Root, options.IndexPath, options.WorkspaceUuid, true);
        var full = await CliIndexer.BuildForPublicationAsync(options, null, token);
        full.Publish(writer, token);
        using var executor = new CoordinatorExecutor(writer);
        var originalText = File.ReadAllText(path);
        var prefix = originalText[..^previous.Length];
        File.AppendAllText(path, "\nRetain 12Library.Read references\n");
        var symbolEdit = await executor.BuildAsync(IncrementalSyncPlanner.Plan(
            new(options, false), token), token);
        Assert.Equal(1, symbolEdit.MarkdownPrepareCalls);
        symbolEdit.DiscardPreparedState!();
        File.WriteAllText(path, prefix + edit);
        var delta = await executor.BuildAsync(IncrementalSyncPlanner.Plan(
            new(options, false), token), token);
        Assert.Equal("markdown-delta", delta.SyncMode);
        Assert.Equal(1, delta.MarkdownPrepareCalls);
        if (anchor == "app")
        {
            var timestamp = File.GetLastWriteTimeUtc(path);
            File.WriteAllText(path, prefix + edit.Replace("Additional", "Mdditional").Replace("変更", "追加"));
            File.SetLastWriteTimeUtc(path, timestamp);
            var error = Assert.Throws<IndexStoreException>(() => delta.Publish(writer, token));
            Assert.Equal("SOURCE_CHANGED_SINCE_STAGING", error.Code);
            using var unchanged = IndexReader.Open(options.IndexPath, options.WorkspaceUuid, token);
            Assert.Equal(full.Snapshot.Graph.Generation, unchanged.Generation);
            File.WriteAllText(path, prefix + edit);
            File.SetLastWriteTimeUtc(path, timestamp);
        }
        delta.Publish(writer, token);
        Assert.Equal("INDEX_GENERATION_CONFLICT", Assert.Throws<IndexStoreException>(() => delta.Publish(writer, token)).Code);
        delta.AdoptCommittedState!();
        delta.DiscardPreparedState!();
        using var actual = IndexReader.Open(options.IndexPath, options.WorkspaceUuid, token);
        var oracle = options with { IndexPath = Path.Combine(fixture.Root, ".sharpdeps", "oracle.sqlite"), AllowSemanticReuse = false };
        var original = full.Snapshot.Documents.Single(d => d.RelativePath == "Guide.md");
        var added = delta.Snapshot.Documents.Single(d => d.RelativePath == "Guide.md").Sections.Skip(original.Sections.Count);
        var ids = new Queue<Guid>(new[] { Guid.ParseExact(delta.Snapshot.Graph.SnapshotId, "N") }
            .Concat(added.Select(s => Guid.ParseExact(s.Token, "N"))));
        var cold = await CliIndexer.BuildForPublicationAsync(oracle, full.Snapshot, token, null, ids.Dequeue);
        using var oracleWriter = IndexWriter.Open(fixture.Root, oracle.IndexPath, options.WorkspaceUuid, true);
        oracleWriter.WriteFull(cold.Snapshot, token, cold.VerifySelection);
        using var expected = IndexReader.Open(oracle.IndexPath, options.WorkspaceUuid, token);
        Assert.Equal(ReadGraph(oracle.IndexPath), ReadGraph(options.IndexPath));
        if (previous.Length > 0)
        {
            Assert.Empty(actual.Search("awaiting", token: token));
            var saved = actual.Search("変更", token: token);
            Assert.NotEmpty(saved);
            Assert.Equal(expected.Search("変更", token: token), saved);
        }
        Assert.Equal(expected.ReadSummary().Coverage, actual.ReadSummary().Coverage);
        var differences = FullBuildOracle.Differences(new(cold.Snapshot, [], [], Environment.ProcessId),
            new(actual.Snapshot(token), [], [], Environment.ProcessId));
        Assert.True(differences.Count == 0, string.Join(Environment.NewLine, differences.Take(20)));
        using var session = new IndexToolSession(options.IndexPath);
        string Locate(string scope) => session.Query(fixture.Root, "locate",
            JsonSerializer.SerializeToElement(new { workspaceUuid = options.WorkspaceUuid, queries = new[] { "App" }, scope }), token: token);
        var docs = Locate("docs");
        Assert.Contains("Guide.md:", docs);
        Assert.Contains("App.cs:", docs);
        var code = Locate("code");
        Assert.Contains("App.cs:", code);
        Assert.DoesNotContain("Guide.md:", code);
    }

    [Fact]
    public async Task MarkdownRoundTripPreservesOwnerAssignedSourceFileId()
    {
        using var fixture = new Fixture();
        var token = TestContext.Current.CancellationToken;
        await fixture.Restore(token);
        var options = fixture.Options;
        File.WriteAllText(Path.Combine(fixture.Root, "Other.md"), "# Other\\n");
        var full = await CliIndexer.BuildForPublicationAsync(options, null, token);
        var snapshot = full.Snapshot;
        var source = snapshot.Files.Single(f => f.RelativePath == "Guide.md").SourceId;
        var graph = snapshot.Graph;
        var original = graph.Nodes.Single(n => n.Kind == HarnessNodeKind.SourceFile && n.Location?.SourceId == source);
        string Rename(string id) => id == original.Id ? "link-target0" : id;
        var custom = snapshot with
        {
            Graph = graph with
            {
                Nodes = graph.Nodes.Select(n => n with { Id = Rename(n.Id), ParentId = n.ParentId == null ? null : Rename(n.ParentId) }).ToArray(),
                Edges = graph.Edges.Select(e => e with { SourceNodeId = Rename(e.SourceNodeId), TargetNodeId = Rename(e.TargetNodeId) }).ToArray()
            },
            SearchText = snapshot.SearchText.Select(f => f with { NodeId = Rename(f.NodeId) }).ToArray()
        };
        using var writer = IndexWriter.Open(fixture.Root, options.IndexPath, options.WorkspaceUuid, true);
        writer.WriteFull(custom, token, full.VerifySelection);
        using var reader = IndexReader.Open(options.IndexPath, options.WorkspaceUuid, token);
        var saved = reader.Snapshot(token);
        Assert.Contains(original with { Id = Rename(original.Id) }, saved.Graph.Nodes);
        Assert.Contains(saved.SearchText, f => f.NodeId == Rename(original.Id));
    }

    [Fact]
    public async Task StoredAnchorsMatchFreshAndRetainedSectionsAfterDocumentChanges()
    {
        using var fixture = new Fixture();
        var token = TestContext.Current.CancellationToken;
        await fixture.Restore(token);
        var options = fixture.Options;
        var path = Path.Combine(fixture.Root, "Guide.md");
        var links = Path.Combine(fixture.Root, "Index.md");
        const string body = "# Same\r\n# Same\r\n# Same-1\r\n# Same\r\n# 確認\r\n\r\n[yes](#same-2) [no](#Same) [empty]()\r\n";
        const string references = "[a](Guide.md#same-1-1) [b](Guide.md#%E7%A2%BA%E8%AA%8D) [c](Guide.md#Same) [d](Guide.md#missing)";
        File.WriteAllText(path, body, new System.Text.UTF8Encoding(true));
        File.WriteAllText(links, references);
        using var writer = IndexWriter.Open(fixture.Root, options.IndexPath, options.WorkspaceUuid, true);
        (await CliIndexer.BuildForPublicationAsync(options, null, token)).Publish(writer, token);
        using var executor = new CoordinatorExecutor(writer);
        Check(3);
        await Change(links, "\r\n" + references, 3);
        await Change(path, body.Replace("# 確認", "# 更新", StringComparison.Ordinal), 4);
        await Change(path, body, 3);

        async Task Change(string file, string text, int count)
        {
            File.WriteAllText(file, text);
            var build = await executor.BuildAsync(IncrementalSyncPlanner.Plan(new(options, false), token), token);
            Assert.Equal("markdown-delta", build.SyncMode);
            Assert.Equal(1, build.MarkdownPrepareCalls);
            build.Publish(writer, token);
            build.AdoptCommittedState!();
            Check(count);
        }

        void Check(int count)
        {
            var result = IndexTools.Query(fixture.Root, options.IndexPath, "check_docs",
                JsonSerializer.SerializeToElement(new { workspaceUuid = options.WorkspaceUuid }), cancellationToken: token);
            Assert.Contains($"issues: {count}", result);
            Assert.Contains("Guide.md:7 #Same", result);
            Assert.Contains("Guide.md#Same", result);
            Assert.Contains("Guide.md#missing", result);
            Assert.DoesNotContain("#same-1-1", result);
            Assert.Equal(count == 4, result.Contains("#%E7%A2%BA%E8%AA%8D", StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task TwoDocumentChangesRecheckIncomingAnchorsWithoutRewritingTheThirdFile()
    {
        using var fixture = new Fixture();
        var token = TestContext.Current.CancellationToken;
        await fixture.Restore(token);
        var options = fixture.Options;
        var path = Path.Combine(fixture.Root, "Guide.md");
        var extra = Path.Combine(fixture.Root, "More.md");
        File.WriteAllText(path, "# Start\n\nBefore\n");
        File.WriteAllText(extra, "# More\n\nOldMarker\n");
        File.WriteAllText(Path.Combine(fixture.Root, "Index.md"), "[start](Guide.md#start)\n");
        using var writer = IndexWriter.Open(fixture.Root, options.IndexPath, options.WorkspaceUuid, true);
        (await CliIndexer.BuildForPublicationAsync(options, null, token)).Publish(writer, token);
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = options.IndexPath, Pooling = false }.ToString());
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = """
            CREATE TRIGGER protect_unchanged BEFORE DELETE ON symbols
            WHEN OLD.file_id NOT IN (SELECT file_id FROM files WHERE path IN ('Guide.md','More.md'))
            BEGIN SELECT RAISE(ABORT, 'unchanged symbol'); END;
            CREATE TRIGGER protect_catalog BEFORE DELETE ON exact_catalog
            WHEN OLD.sid NOT IN (SELECT sid FROM symbols JOIN files USING(file_id) WHERE path IN ('Guide.md','More.md'))
            BEGIN SELECT RAISE(ABORT, 'unchanged name'); END;
            """;
        command.ExecuteNonQuery();
        File.WriteAllText(path, "# Next\n\nAfter\n");
        File.WriteAllText(extra, "# More\n\nNewMarker\n");
        using var executor = new CoordinatorExecutor(writer);
        var delta = await executor.BuildAsync(IncrementalSyncPlanner.Plan(new(options, false), token), token);
        try
        {
            Assert.Equal(2, delta.MarkdownPrepareCalls);
            delta.Publish(writer, token);
            delta.AdoptCommittedState!();
        }
        finally { delta.DiscardPreparedState!(); }
        command.CommandText = "SELECT status FROM doc_links WHERE raw_target='Guide.md#start'";
        Assert.Equal(2L, command.ExecuteScalar());
        using var reader = IndexReader.Open(options.IndexPath, options.WorkspaceUuid, token);
        Assert.Empty(reader.Search("OldMarker", token: token));
        Assert.NotEmpty(reader.Search("NewMarker", token: token));
        Assert.Equal(3, reader.Snapshot(token).Documents.Count);
    }

    [Fact]
    public async Task ModifiedSymbolTableInvalidatesTheWarmCatalogAndStagedDocument()
    {
        using var fixture = new Fixture();
        var options = fixture.Options;
        var token = TestContext.Current.CancellationToken;
        await fixture.Restore(token);
        using var writer = IndexWriter.Open(fixture.Root, options.IndexPath, options.WorkspaceUuid, true);
        (await CliIndexer.BuildForPublicationAsync(options, null, token)).Publish(writer, token);
        using var executor = new CoordinatorExecutor(writer);
        File.AppendAllText(Path.Combine(fixture.Root, "Guide.md"), "\nUse Library.Read.\n");
        var plan = IncrementalSyncPlanner.Plan(new(options, false), token);
        var staged = await executor.BuildAsync(plan, token);
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = options.IndexPath, Pooling = false }.ToString());
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = "UPDATE meta SET value=zeroblob(length(value)) WHERE key='symbol_ids'";
        Assert.Equal(1, command.ExecuteNonQuery());
        try
        {
            Assert.Equal("INDEX_INVALID_SNAPSHOT", Assert.Throws<IndexStoreException>(() => staged.Publish(writer, token)).Code);
        }
        finally { staged.DiscardPreparedState!(); }
        var error = await Assert.ThrowsAsync<IndexStoreException>(() => executor.BuildAsync(plan, token));
        Assert.Equal("INDEX_INVALID_SNAPSHOT", error.Code);
        using var reader = IndexReader.Open(options.IndexPath, options.WorkspaceUuid, token);
        Assert.Equal(1, reader.Generation);
    }

    [Fact]
    public async Task ScopedBindingsAndRelativeLinksSurviveSeparateDocumentEdits()
    {
        using var fixture = new Fixture();
        var token = TestContext.Current.CancellationToken;
        var options = fixture.Options;
        var guide = Path.Combine(fixture.Root, "Guide.md");
        var nested = Path.Combine(Directory.CreateDirectory(Path.Combine(fixture.Root, "Docs")).FullName, "Usage.md");
        File.WriteAllText(Path.Combine(fixture.Root, "App/Library.cs"), "namespace Screen; public class Control { }");
        File.WriteAllText(nested, "# Usage\n");
        File.WriteAllText(Path.Combine(fixture.Root, "Index.md"), "# Home\n");
        await fixture.Restore(token);
        using var writer = IndexWriter.Open(fixture.Root, options.IndexPath, options.WorkspaceUuid, true);
        var full = await CliIndexer.BuildForPublicationAsync(options, null, token);
        full.Publish(writer, token);
        var method = Assert.Single(full.Snapshot.Catalog, s => s.FullName == "Library.Read");
        var control = Assert.Single(full.Snapshot.Catalog, s => s.FullName == "Screen.Control");
        var occurrence = Assert.Single(full.Snapshot.Graph.SymbolOccurrences, o => o.LogicalSymbolId == method.NodeId);
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = options.IndexPath, Pooling = false }.ToString());
        db.Open();
        using var command = db.CreateCommand();
        var retained = full.Snapshot.Documents.Single(d => d.RelativePath == "Index.md").DocumentUuid;
        command.CommandText = $"""
            CREATE TRIGGER unchanged BEFORE INSERT ON meta WHEN NEW.key='md:{retained:N}' OR NEW.key='markdown_inputs'
            BEGIN SELECT RAISE(ABORT, 'rewrote unchanged partition'); END;
            """;
        command.ExecuteNonQuery();
        File.WriteAllText(guide, $"""
            ---
            sharpdeps:
              symbols:
                - documentationId: "{method.DocumentationId}"
                  variant: {method.VariantId}
                  project: {method.Project}
                - name: Control
                  namespace: Screen
                - symbolId: {control.NodeId}
                  variant: {method.VariantId}
            ---
            # Guide
            """);
        File.WriteAllText(nested, $"# Usage\n\n[API](../Library/Library.cs) and {control.NodeId}.\n");
        using var executor = new CoordinatorExecutor(writer);
        await Publish(2);
        var before = Read();
        File.AppendAllText(nested, "\nAlso `global::Library.Read`.\n");
        await Publish(1);
        var actual = Read();
        var names = actual.Graph.Nodes.ToDictionary(n => n.Id, n => n.Name);
        var bindings = actual.Graph.Edges.Where(e => e.Kind == "documents_symbol").ToArray();
        Assert.Contains(bindings, e => names[e.SourceNodeId] == method.DocumentationId && e.TargetOccurrenceId == occurrence.Id);
        Assert.Contains(bindings, e => names[e.SourceNodeId] == "Control" && e.TargetNodeId == control.NodeId);
        Assert.DoesNotContain(bindings, e => names[e.SourceNodeId] == control.NodeId);
        command.CommandText = """
            SELECT f.path FROM doc_links d JOIN files f ON f.file_id=d.resolved_file_id
            WHERE d.raw_target='../Library/Library.cs' AND d.status=1
            """;
        Assert.Equal("Library/Library.cs", command.ExecuteScalar());
        Assert.Contains(bindings, e => names[e.SourceNodeId] == "../Library/Library.cs" && e.TargetNodeId == method.NodeId);
        Assert.DoesNotContain(bindings, e => names[e.SourceNodeId] == "../Library/Library.cs" && e.TargetNodeId == control.NodeId);
        Assert.Contains(actual.Graph.Edges, e => e.Kind == "mentions_symbol" && names[e.SourceNodeId] == control.NodeId && e.TargetNodeId == control.NodeId);
        var cold = await CliIndexer.BuildForPublicationAsync(options with { AllowSemanticReuse = false }, before, token);
        var differences = FullBuildOracle.Differences(new(cold.Snapshot, [], [], Environment.ProcessId),
            new(actual, [], [], Environment.ProcessId));
        Assert.True(differences.Count == 0, string.Join(Environment.NewLine, differences.Take(15)));

        IndexSnapshot Read()
        {
            using var reader = IndexReader.Open(options.IndexPath, options.WorkspaceUuid, token);
            return reader.Snapshot(token);
        }

        async Task Publish(int count)
        {
            var delta = await executor.BuildAsync(IncrementalSyncPlanner.Plan(new(options, false), token), token);
            try
            {
                Assert.Equal("markdown-delta", delta.SyncMode);
                Assert.Equal(count, delta.MarkdownPrepareCalls);
                delta.Publish(writer, token);
                delta.AdoptCommittedState!();
            }
            finally { delta.DiscardPreparedState!(); }
        }
    }

    [Fact]
    public async Task AlternatingDocumentEditsKeepTheOtherDocumentsLinksAndSearchText()
    {
        using var fixture = new Fixture();
        var token = TestContext.Current.CancellationToken;
        await fixture.Restore(token);
        var options = fixture.Options;
        var guide = Path.Combine(fixture.Root, "Guide.md");
        var other = Path.Combine(fixture.Root, "Other.md");
        File.WriteAllText(guide, "# Guide\n\n[Other](Other.md#other) and [Library](Library/Library.cs)\n\nOriginal text.\n");
        File.WriteAllText(other, "# Other\n\n[Guide](Guide.md#guide) and [App](./App/App.cs)\n\nAnother entry.\n");
        using var writer = IndexWriter.Open(fixture.Root, options.IndexPath, options.WorkspaceUuid, true);
        var full = await CliIndexer.BuildForPublicationAsync(options, null, token);
        full.Publish(writer, token);
        using var executor = new CoordinatorExecutor(writer);
        foreach (var (file, text) in new[] { (guide, "HarvestNotes"), (other, "## VineyardPlans"),
            (guide, "## GardenPlans"), (guide, "PlantingSchedule.") })
        {
            File.AppendAllText(file, $"\n{text}\n");
            var delta = await executor.BuildAsync(IncrementalSyncPlanner.Plan(
                new(options, false), token), token);
            try
            {
                Assert.Equal("markdown-delta", delta.SyncMode);
                delta.Publish(writer, token);
                delta.AdoptCommittedState!();
            }
            finally { delta.DiscardPreparedState!(); }
        }
        using var reader = IndexReader.Open(options.IndexPath, options.WorkspaceUuid, token);
        var actual = reader.Snapshot(token);
        var nodes = actual.Graph.Nodes.ToDictionary(n => n.Id);
        var links = actual.Graph.Edges.Where(e => e.Kind == "documents_symbol")
            .Select(e => (nodes[e.SourceNodeId].Name, nodes[e.TargetNodeId].Name)).ToHashSet();
        Assert.Contains(("Library/Library.cs", "Read"), links);
        Assert.Contains(("./App/App.cs", "Use"), links);
        Assert.NotEmpty(reader.Search("HarvestNotes", token: token));
        Assert.NotEmpty(reader.Search("VineyardPlans", token: token));
        Assert.Equal("PlantingSchedule.", actual.SearchText.Single(f => f.Heading == "GardenPlans").Body);
        Assert.Equal(full.Snapshot.Graph.Edges.Count + 2, actual.Graph.Edges.Count);
        Assert.Equal(3, actual.Documents.Single(d => d.RelativePath == "Other.md").Sections.Count);
        Assert.Equal(3, actual.Documents.Single(d => d.RelativePath == "Guide.md").Sections.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StoredBodyChangedBetweenMarkdownStagingAndPublicationRollsBackTheEdit(bool changeDocument)
    {
        using var fixture = new Fixture();
        var token = TestContext.Current.CancellationToken;
        await fixture.Restore(token);
        var options = fixture.Options;
        var path = Path.Combine(fixture.Root, "Guide.md");
        File.WriteAllText(path, "# Guide\n\nKeep these notes.\n");
        if (changeDocument) File.WriteAllText(Path.Combine(fixture.Root, "Other.md"), "# Other\n\n[Guide](Guide.md)\n");
        using var writer = IndexWriter.Open(fixture.Root, options.IndexPath, options.WorkspaceUuid, true);
        var full = await CliIndexer.BuildForPublicationAsync(options, null, token);
        const string body = "sealed class GeneratedGuideSupport {}";
        var bytes = System.Text.Encoding.UTF8.GetBytes(body);
        var hash = System.Security.Cryptography.SHA256.HashData(bytes);
        var generated = new IndexFile("cli-generated:guide", "virtual/Guide.g.cs", IndexFileKinds.GeneratedSource,
            Convert.ToHexStringLower(hash), bytes.Length, body.Length);
        var snapshot = full.Snapshot with
        {
            Files = [.. full.Snapshot.Files, generated],
            GeneratedBodies = [.. full.Snapshot.StoredGeneratedBodies, new(generated.SourceId, body)]
        };
        writer.WriteFull(snapshot, token, full.VerifySelection);
        using var executor = new CoordinatorExecutor(writer);
        File.AppendAllText(path, "\n## DurableGardenNotes\n");
        var request = IncrementalSyncPlanner.Plan(new(options, false), token);
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = options.IndexPath, Pooling = false, DefaultTimeout = 1
        }.ToString());
        db.Open();
        using var command = db.CreateCommand();
        var delta = await executor.BuildAsync(request, token);
        Assert.Equal("markdown-delta", delta.SyncMode);
        command.CommandText = changeDocument
            ? "SELECT value FROM meta WHERE key=$key"
            : "SELECT body_compressed FROM generated_bodies WHERE content_hash=$key";
        command.Parameters.AddWithValue("$key", changeDocument
            ? "md:" + snapshot.Documents.Single(d => d.RelativePath == "Other.md").DocumentUuid.ToString("N")
            : hash);
        var stored = Assert.IsType<byte[]>(command.ExecuteScalar());
        command.CommandText = changeDocument
            ? "UPDATE meta SET value=$body WHERE key=$key"
            : "UPDATE generated_bodies SET body_compressed=$body WHERE content_hash=$key";
        var parameter = command.Parameters.AddWithValue("$body", new byte[stored.Length]);
        Assert.Equal(1, command.ExecuteNonQuery());
        Assert.Equal("INDEX_INVALID_SNAPSHOT", Assert.Throws<IndexStoreException>(() => delta.Publish(writer, token)).Code);
        parameter.Value = stored;
        Assert.Equal(1, command.ExecuteNonQuery());
        using var unchanged = IndexReader.Open(options.IndexPath, options.WorkspaceUuid, token);
        Assert.Equal(snapshot.Graph.Generation, unchanged.Generation);
        Assert.Empty(unchanged.Search("DurableGardenNotes", token: token));
        delta.Publish(writer, token);
        delta.AdoptCommittedState!();
        delta.DiscardPreparedState!();
        using var committed = IndexReader.Open(options.IndexPath, options.WorkspaceUuid, token);
        Assert.NotEmpty(committed.Search("DurableGardenNotes", token: token));
        Assert.Contains(committed.Snapshot(token).StoredGeneratedBodies, input => input.SourceId == generated.SourceId && input.Body == body);
    }

    [Fact]
    public async Task PlannedMarkdownAppendMatchesColdPublicationAndRejectsStaleInput()
    {
        using var fixture = new Fixture();
        var token = TestContext.Current.CancellationToken;
        await fixture.Restore(token);
        var options = fixture.Options;
        File.WriteAllText(Path.Combine(fixture.Root, "Guide.md"), "# Guide\n");
        File.WriteAllText(Path.Combine(fixture.Root, "Other.md"), "[Library](Library/Library.cs) Library.Read System.Int32\n");
        using var writer = IndexWriter.Open(fixture.Root, options.IndexPath, options.WorkspaceUuid, true);
        var full = await CliIndexer.BuildForPublicationAsync(options, null, token);
        full.Publish(writer, token);
        using var executor = new CoordinatorExecutor(writer);
        var path = Path.Combine(fixture.Root, "Guide.md");
        File.AppendAllText(path, "\r\nCheckpointPhrase 保存しました。\r\n");
        var planned = IncrementalSyncPlanner.Plan(new(options, false), token);
        var stale = await executor.BuildAsync(planned, token);
        File.AppendAllText(path, "\nSecondParagraph App Library.Read\n");
        Assert.Equal("SOURCE_CHANGED_SINCE_STAGING", Assert.Throws<IndexStoreException>(() => stale.Publish(writer, token)).Code);
        stale.DiscardPreparedState!();

        var delta = await executor.BuildAsync(IncrementalSyncPlanner.Plan(new(options, false), token), token);
        Assert.Equal("markdown-delta", delta.SyncMode);
        Assert.Equal(1, delta.MarkdownPrepareCalls);
        Assert.NotEmpty(full.Snapshot.Graph.LegacyReferences);
        Assert.Empty(delta.Snapshot.Graph.LegacyReferences);
        Assert.Empty(delta.Snapshot.Graph.SymbolOccurrences);
        Assert.NotEmpty(delta.Snapshot.SearchText);
        Assert.All(delta.Snapshot.SearchText, field => Assert.Contains(field.Path, new[] { "Guide.md", "Other.md" }));
        var library = Path.Combine(fixture.Root, "Library/Library.cs");
        var timestamp = File.GetLastWriteTimeUtc(library);
        fixture.WriteLibrary("1", 0);
        File.SetLastWriteTimeUtc(library, timestamp);
        Assert.Equal("SOURCE_CHANGED_SINCE_STAGING", Assert.Throws<IndexStoreException>(() => delta.Publish(writer, token)).Code);
        fixture.WriteLibrary("0", 0);
        File.SetLastWriteTimeUtc(library, timestamp);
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

        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = options.IndexPath, Pooling = false
        }.ToString());
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = "DELETE FROM exact_catalog WHERE sid=(SELECT sid FROM symbols WHERE kind=10 LIMIT 1)";
        Assert.Equal(1, command.ExecuteNonQuery());
        var error = Assert.Throws<IndexStoreException>(() => IndexReader.Open(options.IndexPath, options.WorkspaceUuid, token));
        Assert.Equal("INDEX_INVALID_SNAPSHOT", error.Code);
        Assert.Throws<IndexStoreException>(() => IncrementalSyncPlanner.Plan(new(options, false), token));
    }
}
