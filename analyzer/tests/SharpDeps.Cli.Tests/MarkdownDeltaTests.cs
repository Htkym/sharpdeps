namespace SharpDeps.Cli.Tests;

using System.IO.Pipes;

public sealed partial class IncrementalSyncTests
{
    [Fact]
    public async Task PublishedCallersRemainSearchableAndResolvableFromNewDocumentation()
    {
        const int callers = 1200;
        File.WriteAllLines(Path.Combine(Root, "App/Exports.cs"),
            ["public static class Exports {", .. Enumerable.Range(1, callers)
                .Select(i => $"public static int Export{i:D4}() => Library.Read();"), "}"]);
        File.WriteAllText(GuidePath, "# Exports\n");
        using var writer = await RestoreAndOpenWriterAsync();
        await PublishInitialAsync(writer, token);
        using var session = new IndexToolSession(options.IndexPath);
        var request = JsonSerializer.SerializeToElement(new { workspaceUuid = options.WorkspaceUuid, symbol = "Exports.Export1200" });
        string Relations() => session.Query(Root, "relations", request, token: token);
        Assert.DoesNotContain("mentions_symbol", Relations());
        File.AppendAllText(GuidePath, "\nUse Export1200.\n");
        using var executor = new CoordinatorExecutor(writer);
        await PublishOnceAsync(writer, executor, update => Assert.Equal("markdown-delta", update.SyncMode));

        var metrics = Path.Combine(Root, ".sharpdeps", "query-metrics");
        using (var run = SharpDeps.Analysis.Core.Diagnostics.PhaseMetrics.Start(metrics, "fixture")!)
        {
            var result = Relations();
            Assert.Contains("mentions_symbol",result);
            Assert.Contains("Library.Read",result);
            run.Complete();
        }
        Assert.Contains("query.csr-reused", PositiveCounters(metrics));

        using var reader = OpenReader(token);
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
        await Restore(token);
        File.WriteAllText(GuidePath,
            (explicitReference ? "---\nsharpdeps:\n  symbols: [Library.Read, System.Math.Abs]\n---\n\n# Guide\n"
                : "# Guide\n\nUses `System.Math.Abs`.\n") + "\n[Library](Library/Library.cs)\n");
        using var writer = OpenWriter();
        await PublishInitialAsync(writer, token);
        using var executor = new CoordinatorExecutor(writer);
        await Compare("System.String.Empty.Length", 0, 0);
        await Compare("System.Math.Abs(-1)", 1, 0);
        await Compare("System.String.Empty.Length", 0, 1);

        async Task Compare(string body, int prepared, int cacheHits)
        {
            WriteLibrary(body, 0);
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
            var cold = await CliIndexer.BuildForPublicationAsync(oracle, delta.Snapshot, token);
            using var independent = IndexWriter.Open(Root, oracle.IndexPath, options.WorkspaceUuid, true);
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
        await Restore(token);
        var original = anchor == null
            ? "---\ntitle: Guide\n---\n\n# Guide\n\n## Context\n\n[Library](Library/Library.cs) and `Library.Read`.\n\n~~~\nCode\n~~~\n\n"
            : "<p>\n<img alt=\"Library\" src=\"logo.png\"/>\n</p>\n\n# Guide\n\n## Context\n\n[More](Other.md) and `Library.Read`.\n";
        var suffix = new[] { "\n\n### AlpineMeadow\n", "\n\n#### WindyBay\n", "\n\n### NorthPort\n" };
        File.WriteAllText(GuidePath, original + (appendFirst ? suffix[0] : string.Concat(suffix)));
        if (anchor != null)
            File.WriteAllText(Path.Combine(Root, "Other.md"), $"# Other\n\n[Section](Guide.md#{anchor})\n");
        if (appendFirst)
            File.AppendAllText(Path.Combine(Root, "App", "App.cs"), "class Callers {" +
                string.Concat(Enumerable.Range(0, 1024).Select(n => $"int Call{n}() => Library.Read();")) + "}");
        using var writer = OpenWriter();
        var full = await PublishInitialAsync(writer, token);
        using var executor = new CoordinatorExecutor(writer);
        if (appendFirst)
            foreach (var heading in suffix.Skip(1))
            {
                File.AppendAllText(GuidePath, heading);
                await Publish();
            }
        using (var prior = OpenReader(token))
            Assert.NotEmpty(prior.Search("WindyBay", token: token));
        if (appendFirst) Assert.Contains("NorthPort", Children());
        File.WriteAllText(GuidePath, original);
        await Publish();
        if (appendFirst)
        {
            var children = Children();
            Assert.DoesNotContain("AlpineMeadow", children);
            Assert.DoesNotContain("NorthPort", children);
        }
        using var actual = OpenReader(token);
        Assert.Empty(actual.Search("WindyBay", token: token));
        var cold = await CliIndexer.BuildForPublicationAsync(oracle, full.Snapshot, token);
        using var independent = IndexWriter.Open(Root, oracle.IndexPath, options.WorkspaceUuid, true);
        independent.WriteFull(cold.Snapshot, token, cold.VerifySelection);
        Assert.Equal(ReadGraph(oracle.IndexPath), ReadGraph(options.IndexPath));
        AssertEquivalent(cold.Snapshot, actual.Snapshot(token), 15);

        if (anchor == null)
        {
            File.AppendAllText(GuidePath, "\nNext paragraph.\n");
            await Publish();
        }

        string Children() => IndexTools.Query(Root, options.IndexPath, "relations",
            JsonSerializer.SerializeToElement(new { workspaceUuid = options.WorkspaceUuid, symbol = "Context",
                edgeKinds = new[] { "contains" }, direction = "outgoing" }), cancellationToken: token);

        Task Publish() => PublishAndAdoptAsync(writer, executor, delta => Assert.Equal("markdown-delta", delta.SyncMode));
    }

    [Fact]
    public async Task ParagraphReplacementsKeepLaterLinksAndSymbolLocations()
    {
        await Restore(token);
        var markdown = "# Guide\r\n\r\n旧版の手順。\r\n\r\n保存の説明。\r\n\r\n[Details](Other.md)\r\n\r\n## Details\r\n\r\n`Library.Read`\r\n";
        File.WriteAllText(GuidePath, markdown);
        File.WriteAllText(Path.Combine(Root, "Other.md"), "# Other\n");
        using var writer = OpenWriter();
        var full = await PublishInitialAsync(writer, token);
        using var executor = new CoordinatorExecutor(writer);
        foreach (var (oldText, replacement) in new[] { ("旧版の手順", "新版の手順"), ("新版の手順", "変更後は、次の手順を確認。設定も確認"), ("保存の説明", "保存方法") })
        {
            markdown = markdown.Replace(oldText, replacement);
            File.WriteAllText(GuidePath, markdown);
            await PublishAndAdoptAsync(writer, executor, build => Assert.Equal(1, build.MarkdownPrepareCalls));
        }
        using var actual = OpenReader(token);
        var saved = actual.Snapshot(token);
        var cold = await CliIndexer.BuildForPublicationAsync(oracle, full.Snapshot, token);
        using var independent = IndexWriter.Open(Root, oracle.IndexPath, options.WorkspaceUuid, true);
        independent.WriteFull(cold.Snapshot, token, cold.VerifySelection);
        using var expected = IndexReader.Open(oracle.IndexPath, options.WorkspaceUuid, token);
        Assert.Empty(actual.Search("旧版", token: token));
        Assert.NotEmpty(actual.Search("保存方法", token: token));
        Assert.Equal(ReadGraph(oracle.IndexPath), ReadGraph(options.IndexPath));
        AssertEquivalent(expected.Snapshot(token), saved, 20);
    }

    [Fact]
    public async Task ReplacingTheLastRepeatedParagraphKeepsTheFirstSearchHit()
    {
        await Restore(token);
        const string prefix = "# Guide\n\n## Notes\n\nPreservedGarden.\n\n";
        File.WriteAllText(GuidePath, prefix + "PreservedGarden.\n");
        using var writer = OpenWriter();
        await PublishInitialAsync(writer, token);
        using var executor = new CoordinatorExecutor(writer);
        File.WriteAllText(GuidePath, prefix + "SecondPhrase.\n");
        await PublishOnceAsync(writer, executor);
        using var actual = OpenReader(token);
        Assert.NotEmpty(actual.Search("PreservedGarden", token: token));
        Assert.NotEmpty(actual.Search("SecondPhrase", token: token));
    }

    [Theory]
    [InlineData("App/Later.md", "# New document")]
    [InlineData("Library/Later.cs", "class Later {}")]
    public async Task MarkdownPublicationRechecksInputMembershipAfterPlanning(string relative, string text)
    {
        await Restore(token);
        File.WriteAllText(GuidePath, "# Guide\n\nOriginal.\n");
        using var writer = OpenWriter();
        var full = await PublishInitialAsync(writer, token);
        using var executor = new CoordinatorExecutor(writer);
        File.AppendAllText(GuidePath, "\n## Another paragraph\n");
        var plan = IncrementalSyncPlanner.Plan(new(options, false), token);
        File.WriteAllText(Path.Combine(Root, relative), text);
        var delta = await executor.BuildAsync(plan, token);
        try
        {
            Assert.Equal("SOURCE_CHANGED_SINCE_STAGING", Assert.Throws<CliIndexException>(() => delta.Publish(writer, token)).Code);
            using var actual = OpenReader(token);
            Assert.Equal(full.Snapshot.Graph.Generation, actual.Generation);
        }
        finally { delta.DiscardPreparedState?.Invoke(); }
    }

    [Fact]
    public async Task MarkdownDeltaDefersExternalReferenceChecksUntilTheNextCodeScan()
    {
        using var writer = await RestoreAndOpenWriterAsync();
        var original = await PublishInitialAsync(writer, token);
        var external = new Dictionary<string, long> { [Root + ".dll"] = 0 };
        SyncPlan Scan() => IncrementalSyncPlanner.Scan(options, original.Snapshot.Files,
            original.Snapshot.Graph.Generation, original.Snapshot.OptionsHash, external, token);
        Assert.True(Scan().Rebuild);
        File.AppendAllText(GuidePath, "\n## Changed\n");
        Assert.True(Scan().MarkdownOnly);
        var assets = Path.Combine(Root, "App", "obj", "project.assets.json");
        external[assets] = 0;
        Assert.True(Scan().Rebuild);
        external.Remove(assets);
        File.AppendAllText(AppSourcePath, "\n");
        Assert.True(Scan().Rebuild);
    }

    [Fact]
    public async Task StandaloneSyncRechecksUnreportedSourceEditsBeforePublishingMarkdown()
    {
        await Restore(token);
        string[] args = ["sync", "--trusted", "--root", Root, "--json", "--quiet"];
        using var output = new StringWriter();
        Task<int> Sync() => CliApplication.TryStandaloneAsync(args, output, TextWriter.Null, token);
        Assert.Equal(CliApplication.ManagedCommand, await Sync());
        Assert.False(File.Exists(options.IndexPath));
        var retained = Path.Combine(Root, "Other.md");
        File.WriteAllText(retained, "# Before");
        using (var writer = OpenWriter())
        {
            await PublishInitialAsync(writer, token);
            Assert.Equal(CliApplication.ManagedCommand, await Sync());
        }
        File.AppendAllText(GuidePath, "\n## New section\n");
        var original = File.ReadAllBytes(LibrarySourcePath);
        var time = File.GetLastWriteTimeUtc(LibrarySourcePath);
        WriteLibrary("1", 0);
        File.SetLastWriteTimeUtc(LibrarySourcePath, time);
        Assert.Equal(CliApplication.ManagedCommand, await Sync());
        Assert.Equal("", output.ToString());
        using (var before = OpenReader(token))
            Assert.Equal(1, before.Generation);
        File.WriteAllBytes(LibrarySourcePath, original);
        var savedTime = File.GetLastWriteTimeUtc(retained);
        File.WriteAllText(retained, "# Hidden");
        File.SetLastWriteTimeUtc(retained, savedTime);
        Assert.Equal(0, await Sync());
        using var result = JsonDocument.Parse(output.ToString());
        Assert.Equal("markdown-delta", result.RootElement.GetProperty("syncMode").GetString());
        using var after = OpenReader(token);
        Assert.Equal(2, after.Generation);
        Assert.Contains(after.Snapshot(token).Graph.Nodes, node => node.Anchor == "new-section");
        Assert.Contains(after.Snapshot(token).Graph.Nodes, node => node.Anchor == "hidden");
    }

    [Fact]
    public async Task StandaloneSyncChecksNewInputsAlongsideAnExistingMarkdownEdit()
    {
        await Restore(token);
        using (var writer = OpenWriter())
            await PublishInitialAsync(writer, token);
        File.AppendAllText(GuidePath, "\n## Revised\n");
        File.WriteAllText(Path.Combine(Root, "New.md"), "# Added\n");
        using var output = new StringWriter();
        var code = await CliApplication.TryStandaloneAsync(["sync", "--trusted", "--root", Root, "--json", "--quiet"],
            output, TextWriter.Null, token);
        Assert.Equal(0, code);
        using var reader = OpenReader(token);
        Assert.NotEmpty(reader.Search("Revised", token: token));
        Assert.NotEmpty(reader.Search("Added", token: token));
    }

    [Fact]
    public async Task StandaloneSyncRequiresReadableRetainedFilesBeforePublishingTheEditedGuide()
    {
        await Restore(token);
        using (var writer = OpenWriter())
            await PublishInitialAsync(writer, token);
        File.AppendAllText(GuidePath, "\n## Revised\n");
        Task<int> Sync() => CliApplication.TryStandaloneAsync(["sync", "--trusted", "--root", Root, "--json", "--quiet"],
            TextWriter.Null, TextWriter.Null, token);
        using (File.Open(LibrarySourcePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Assert.NotEqual(0, await Sync());
        using (var before = OpenReader(token))
            Assert.Equal(1, before.Generation);
        Assert.Equal(0, await Sync());
        using var after = OpenReader(token);
        Assert.Equal(2, after.Generation);
        Assert.NotEmpty(after.Search("Revised", token: token));
    }

    private Task<int> RunSyncAsync(TextWriter output)
        => CliApplication.RunAsync(["sync", "--trusted", "--root", Root, "--target",
            options.Target, "--index", options.IndexPath, "--configuration", options.Configuration, "--json"],
            output, TextWriter.Null, token);

    [Fact]
    public async Task SyncDoesNotSendAnUpdateToAnEndpointWithoutTheWriterLease()
    {
        await Restore(token);
        using (var writer = OpenWriter())
            await PublishInitialAsync(writer, token);

        var instance = Guid.NewGuid();
        var endpoint = "sharpdeps-" + instance.ToString("N");
        using var pipe = new NamedPipeServerStream(endpoint, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.CurrentUserOnly | PipeOptions.Asynchronous);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var connected = pipe.WaitForConnectionAsync(stop.Token);
        CoordinatorProtocol.Publish(new(CoordinatorProtocol.Version, instance, options.WorkspaceUuid,
            Root, options.IndexPath, endpoint, Environment.ProcessId, DateTime.UnixEpoch.ToString("O")));
        File.AppendAllText(GuidePath, "\n## New section\n");
        using var output = new StringWriter();
        var sync = RunSyncAsync(output);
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
        using var writer = await RestoreAndOpenWriterAsync();
        await PublishInitialAsync(writer, token);
        await using var owner = new CliCoordinator(writer);
        File.AppendAllText(GuidePath, "\n## New section\n");
        var source = Path.Combine(Root, "App", "App.cs");
        File.SetLastWriteTimeUtc(source, File.GetLastWriteTimeUtc(source).AddMinutes(-1));
        using var editing = new FileStream(source, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        owner.RequestAccepted = _ => editing.Dispose();

        using var output = new StringWriter();
        var exit = await RunSyncAsync(output);

        Assert.True(exit == 0, output.ToString());
        using var reply = JsonDocument.Parse(output.ToString());
        using var reader = OpenReader(token);
        Assert.Equal(2, reader.Generation);
        Assert.Equal(reader.Generation, reply.RootElement.GetProperty("epoch").GetInt64());
    }

    [Fact]
    public async Task SyncJoiningADocumentWriterRechecksTheCommittedGeneration()
    {
        await Restore(token);
        File.WriteAllText(GuidePath, "# Guide\n\nExisting description.\n");
        var output = new StringWriter();
        Task<int> pending;
        long expected;
        using (var writer = OpenWriter())
        {
            await PublishInitialAsync(writer, token);
            File.AppendAllText(GuidePath, "\n## New information\n");
            using var executor = new CoordinatorExecutor(writer);
            var delta = await BuildUpdateAsync(executor);
            try
            {
                pending = RunSyncAsync(output);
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
        await Restore(token);
        File.WriteAllText(GuidePath, "---\nsharpdeps:\n  symbols: [Library.Read]\n---\n\n# Guide\n\n## Inner\n\n" +
            "[external](https://example.org/) `Library`.\n\n```csharp\nLibrary.Read();\n```\n\n### App\n\n[Doc](Other.md)\n" + previous);
        File.WriteAllText(Path.Combine(Root, "Other.md"), $"[Read](Guide.md#{anchor})\n");
        using var writer = OpenWriter();
        var full = await PublishInitialAsync(writer, token);
        using var executor = new CoordinatorExecutor(writer);
        var originalText = File.ReadAllText(GuidePath);
        var prefix = originalText[..^previous.Length];
        File.AppendAllText(GuidePath, "\nRetain 12Library.Read references\n");
        var symbolEdit = await BuildUpdateAsync(executor);
        Assert.Equal(1, symbolEdit.MarkdownPrepareCalls);
        symbolEdit.DiscardPreparedState!();
        File.WriteAllText(GuidePath, prefix + edit);
        var delta = await BuildUpdateAsync(executor);
        Assert.Equal("markdown-delta", delta.SyncMode);
        Assert.Equal(1, delta.MarkdownPrepareCalls);
        if (anchor == "app")
        {
            var timestamp = File.GetLastWriteTimeUtc(GuidePath);
            File.WriteAllText(GuidePath, prefix + edit.Replace("Additional", "Mdditional").Replace("変更", "追加"));
            File.SetLastWriteTimeUtc(GuidePath, timestamp);
            var error = Assert.Throws<IndexStoreException>(() => delta.Publish(writer, token));
            Assert.Equal("SOURCE_CHANGED_SINCE_STAGING", error.Code);
            using var unchanged = OpenReader(token);
            Assert.Equal(full.Snapshot.Graph.Generation, unchanged.Generation);
            File.WriteAllText(GuidePath, prefix + edit);
            File.SetLastWriteTimeUtc(GuidePath, timestamp);
        }
        delta.Publish(writer, token);
        Assert.Equal("INDEX_GENERATION_CONFLICT", Assert.Throws<IndexStoreException>(() => delta.Publish(writer, token)).Code);
        delta.AdoptCommittedState!();
        delta.DiscardPreparedState!();
        using var actual = OpenReader(token);
        var original = full.Snapshot.Documents.Single(d => d.RelativePath == "Guide.md");
        var added = delta.Snapshot.Documents.Single(d => d.RelativePath == "Guide.md").Sections.Skip(original.Sections.Count);
        var ids = new Queue<Guid>(new[] { Guid.ParseExact(delta.Snapshot.Graph.SnapshotId, "N") }
            .Concat(added.Select(s => Guid.ParseExact(s.Token, "N"))));
        var cold = await CliIndexer.BuildForPublicationAsync(oracle, full.Snapshot, token, null, ids.Dequeue);
        using var oracleWriter = IndexWriter.Open(Root, oracle.IndexPath, options.WorkspaceUuid, true);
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
        AssertEquivalent(cold.Snapshot, actual.Snapshot(token), 20);
        using var session = new IndexToolSession(options.IndexPath);
        string Locate(string scope) => session.Query(Root, "locate",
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
        await Restore(token);
        File.WriteAllText(Path.Combine(Root, "Other.md"), "# Other\\n");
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
        using var writer = OpenWriter();
        writer.WriteFull(custom, token, full.VerifySelection);
        using var reader = OpenReader(token);
        var saved = reader.Snapshot(token);
        Assert.Contains(original with { Id = Rename(original.Id) }, saved.Graph.Nodes);
        Assert.Contains(saved.SearchText, f => f.NodeId == Rename(original.Id));
    }

    [Fact]
    public async Task StoredAnchorsMatchFreshAndRetainedSectionsAfterDocumentChanges()
    {
        await Restore(token);
        var links = Path.Combine(Root, "Index.md");
        const string body = "# Same\r\n# Same\r\n# Same-1\r\n# Same\r\n# 確認\r\n\r\n[yes](#same-2) [no](#Same) [empty]()\r\n";
        const string references = "[a](Guide.md#same-1-1) [b](Guide.md#%E7%A2%BA%E8%AA%8D) [c](Guide.md#Same) [d](Guide.md#missing)";
        File.WriteAllText(GuidePath, body, new System.Text.UTF8Encoding(true));
        File.WriteAllText(links, references);
        using var writer = OpenWriter();
        await PublishInitialAsync(writer, token);
        using var executor = new CoordinatorExecutor(writer);
        Check(3);
        await Change(links, "\r\n" + references, 3);
        await Change(GuidePath, body.Replace("# 確認", "# 更新", StringComparison.Ordinal), 4);
        await Change(GuidePath, body, 3);

        async Task Change(string file, string text, int count)
        {
            File.WriteAllText(file, text);
            var build = await BuildUpdateAsync(executor);
            Assert.Equal("markdown-delta", build.SyncMode);
            Assert.Equal(1, build.MarkdownPrepareCalls);
            build.Publish(writer, token);
            build.AdoptCommittedState!();
            Check(count);
        }

        void Check(int count)
        {
            var result = IndexTools.Query(Root, options.IndexPath, "check_docs",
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
        await Restore(token);
        var extra = Path.Combine(Root, "More.md");
        File.WriteAllText(GuidePath, "# Start\n\nBefore\n");
        File.WriteAllText(extra, "# More\n\nOldMarker\n");
        File.WriteAllText(Path.Combine(Root, "Index.md"), "[start](Guide.md#start)\n");
        using var writer = OpenWriter();
        await PublishInitialAsync(writer, token);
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
        File.WriteAllText(GuidePath, "# Next\n\nAfter\n");
        File.WriteAllText(extra, "# More\n\nNewMarker\n");
        using var executor = new CoordinatorExecutor(writer);
        await PublishAndAdoptAsync(writer, executor, delta => Assert.Equal(2, delta.MarkdownPrepareCalls));
        command.CommandText = "SELECT status FROM doc_links WHERE raw_target='Guide.md#start'";
        Assert.Equal(2L, command.ExecuteScalar());
        using var reader = OpenReader(token);
        Assert.Empty(reader.Search("OldMarker", token: token));
        Assert.NotEmpty(reader.Search("NewMarker", token: token));
        Assert.Equal(3, reader.Snapshot(token).Documents.Count);
    }

    [Fact]
    public async Task ModifiedSymbolTableInvalidatesTheWarmCatalogAndStagedDocument()
    {
        using var writer = await RestoreAndOpenWriterAsync();
        await PublishInitialAsync(writer, token);
        using var executor = new CoordinatorExecutor(writer);
        File.AppendAllText(GuidePath, "\nUse Library.Read.\n");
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
        using var reader = OpenReader(token);
        Assert.Equal(1, reader.Generation);
    }

    [Fact]
    public async Task BundleRootsControlAbsoluteLinksAndDocumentationExclusions()
    {
        var vault = Directory.CreateDirectory(Path.Combine(Root, "vault")).FullName;
        var index = Path.Combine(vault, "index.md");
        const string marker = "---\nokf_version: \"0.3\"\n---\n";
        const string links = """
            # Directory
            [present](/wiki/Note%20One.md#orders)
            [missing](/wiki/missing.md)
            [fragment](/wiki/Note%20One.md#absent)
            [escape](/../Guide.md)
            [remote](//example.org/remote.md) [email](mailto:example@example.org)
            """;
        File.WriteAllText(index, marker + links);
        File.WriteAllText(GuidePath, "[website](/outside.md)");
        File.WriteAllText(Path.Combine(Directory.CreateDirectory(Path.Combine(vault, "wiki")).FullName, "Note One.md"),
            "# Orders\n\n[broken](gone.md)");
        foreach (var folder in new[] { "raw", "archive" })
            File.WriteAllText(Path.Combine(Directory.CreateDirectory(Path.Combine(vault, folder)).FullName, "old.md"),
                "[broken](missing-source.md)");
        using var writer = await RestoreAndOpenWriterAsync();
        await PublishInitialAsync(writer, token);
        var issues = await QueryText("check-docs");
        Assert.Contains("issues: 4", issues);
        Assert.Contains("/wiki/missing.md", issues);
        Assert.Contains("/wiki/Note%20One.md#absent", issues);
        Assert.Contains("/../Guide.md", issues);
        Assert.Contains("gone.md", issues);
        Assert.Contains("issues: 1", await QueryText("check-docs", "--path-prefix", "vault/raw"));
        Assert.Contains("issues: 1", await QueryText("check-docs", "--path-prefix", "vault/archive/old.md"));
        Assert.Contains("issues: 0", await QueryText("check", "--checks", "docs",
            "--exclude-prefix", "vault/wiki/", "--exclude-prefix", "vault/index.md"));
        using var executor = new CoordinatorExecutor(writer);
        File.WriteAllText(index, "---\nokf_version: 0.3\n---\n" + links);
        await PublishAndAdoptAsync(writer, executor);
        Assert.Contains("issues: 3", await QueryText("check-docs"));
        File.WriteAllText(index, marker + links);
        await PublishAndAdoptAsync(writer, executor);
        Assert.Equal(issues, await QueryText("check-docs"));
    }

    [Fact]
    public async Task DocumentLinksUseTheNearestRootAndTrackChangedAnchorsWithoutExpandingImpact()
    {
        const string marker = "---\nokf_version: '0.3'\n---\n";
        var vault = Directory.CreateDirectory(Path.Combine(Root, "vault")).FullName;
        var guide = Path.Combine(vault, "Guide.md");
        const string body = "---\nsharpdeps: { symbols: [Library.Read] }\n---\n# Orders\n\n`Library.Read`\n";
        File.WriteAllText(guide, body);
        File.WriteAllText(GuidePath, "# Other\n");
        File.WriteAllText(Path.Combine(Root, "index.md"), marker + "# Overview\n[directory](/vault/index.md#directory)");
        File.WriteAllText(Path.Combine(vault, "index.md"), marker +
            "# Directory\n[guide](/Guide.md) [orders](/Guide.md#orders) [again](Guide.md#orders) [self](#directory)");
        using var writer = await RestoreAndOpenWriterAsync();
        await PublishInitialAsync(writer, token);
        Assert.Contains("issues: 0", await QueryText("check-docs"));
        var inspect = await QueryText("inspect", "Directory");
        Assert.Contains("links_doc_out=2", inspect);
        Assert.Contains("-> links_doc Orders", inspect);
        Assert.Contains("-> links_doc vault/Guide.md", inspect);
        Assert.Contains("(x2)", inspect);
        Assert.Contains("<- links_doc Overview", await QueryText("relations", "Directory", "--edge-kind", "links_doc"));
        Assert.Contains("path 1 (2 hops)", await QueryText("relations", "Overview", "--to", "Orders"));
        Assert.Contains("vault/Guide.md", await QueryText("locate", "Directory", "--scope", "docs"));
        using (var output = new StringWriter())
        {
            var exit = await CliApplication.RunAsync(["relations", "--map", "--json", "--root", Root], output, TextWriter.Null, token);
            Assert.True(exit == 0, output.ToString());
            var map = JsonElement.Parse(output.ToString());
            Assert.Equal(3, map.GetProperty("edges").EnumerateArray().Count(e => e.GetProperty("kind").ValueEquals("links_doc")));
        }
        await CheckImpact();
        using var executor = new CoordinatorExecutor(writer);
        File.WriteAllText(guide, body.Replace("# Orders", "# Purchases"));
        await PublishAndAdoptAsync(writer, executor, delta => Assert.Equal("markdown-delta", delta.SyncMode));
        Assert.Contains("issues: 2", await QueryText("check-docs"));
        Assert.Contains("links_doc_out=1", await QueryText("inspect", "Directory"));
        File.WriteAllText(guide, body);
        await PublishAndAdoptAsync(writer, executor);
        Assert.Contains("issues: 0", await QueryText("check-docs"));
        Assert.Contains("path 1 (2 hops)", await QueryText("relations", "Overview", "--to", "Orders"));
        await CheckImpact();

        async Task CheckImpact()
        {
            using var output = new StringWriter();
            var exit = await CliApplication.RunAsync(["relations", "--impact", "Library.Read", "--json", "--root", Root],
                output, TextWriter.Null, token);
            Assert.True(exit == 0, output.ToString());
            var docs = JsonElement.Parse(output.ToString()).GetProperty("affectedDocs").Deserialize<string[]>();
            Assert.NotNull(docs);
            Assert.Equal(["vault/Guide.md"], docs);
        }
    }

    private async Task<string> QueryText(params string[] args)
    {
        using var output = new StringWriter();
        var exit = await CliApplication.RunAsync([.. args, "--json", "--root", Root], output, TextWriter.Null, token);
        Assert.True(exit == 0, output.ToString());
        return JsonElement.Parse(output.ToString()).GetProperty("text").GetString()!;
    }

    [Fact]
    public async Task MemberBindingsMatchAcrossFullAndMarkdownOnlySync()
    {
        File.WriteAllText(LibrarySourcePath, "public static class Library { public static int Number; public static int Read() => 0; }");
        File.WriteAllText(Path.Combine(Root, "App/Global.cs"), """
            public class Box<T> { public void Pack() {} }
            public class Envelope { public class Row { public void Commit() {} } }
            """);
        File.WriteAllText(Path.Combine(Root, "App/Stores.cs"), """
            namespace Shop.Orders;
            public class OrderStore { public void SaveAsync() {} }
            public class Outer<T> { public class Inner { public void LoadAsync() {} } }
            public class Cache<T> { public void Flush() {} }
            """);
        var raw = """
            ---
            sharpdeps:
              symbols: [OrderStore.SaveAsync, Inner.LoadAsync, Cache.Flush, Box.Pack, Row.Commit]
            ---
            # Usage
            `OrderStore.SaveAsync` `Inner.LoadAsync` `Cache.Flush` `Box.Pack` `Row.Commit` `INFORMATION_SCHEMA.JOBS`
            """;
        File.WriteAllText(GuidePath, raw);
        using var writer = await RestoreAndOpenWriterAsync();
        var initial = await PublishInitialAsync(writer, token);
        using var executor = new CoordinatorExecutor(writer);
        Check(initial.Snapshot);
        File.WriteAllText(GuidePath, raw + "\n\nUpdated.");
        await PublishAndAdoptAsync(writer, executor, delta => Assert.Equal("markdown-delta", delta.SyncMode));
        using var reader = OpenReader(token);
        Check(reader.Snapshot(token));

        void Check(IndexSnapshot snapshot)
        {
            foreach (var method in new[] { "SaveAsync", "LoadAsync", "Flush", "Pack", "Commit" })
            {
                var target = Assert.Single(initial.Snapshot.Catalog, s => s.ShortName == method && s.Project == "App/App.csproj");
                var bindings = snapshot.Graph.Edges.Where(e => e.TargetNodeId == target.NodeId)
                    .Select(e => (e.Kind, e.Origin, e.Certainty)).ToArray();
                Assert.Contains(("documents_symbol", "ExplicitMetadata", HarnessCertainty.Resolved), bindings);
                Assert.Contains(("mentions_symbol", "InlineCode", HarnessCertainty.Candidate), bindings);
            }
            var issues = IndexTools.Query(Root, options.IndexPath, "check_docs",
                JsonSerializer.SerializeToElement(new { workspaceUuid = options.WorkspaceUuid }), cancellationToken: token);
            Assert.Contains("issues: 0", issues);
        }
    }

    [Fact]
    public async Task ScopedBindingsAndRelativeLinksSurviveSeparateDocumentEdits()
    {
        var nested = Path.Combine(Directory.CreateDirectory(Path.Combine(Root, "Docs")).FullName, "Usage.md");
        File.WriteAllText(Path.Combine(Root, "App/Library.cs"), "namespace Screen; public class Control { }");
        File.WriteAllText(nested, "# Usage\n");
        File.WriteAllText(Path.Combine(Root, "Index.md"), "# Home\n");
        using var writer = await RestoreAndOpenWriterAsync();
        var full = await PublishInitialAsync(writer, token);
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
        File.WriteAllText(GuidePath, $"""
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
        AssertEquivalent(cold.Snapshot, actual, 15);

        IndexSnapshot Read()
        {
            using var reader = OpenReader(token);
            return reader.Snapshot(token);
        }

        Task Publish(int count) => PublishAndAdoptAsync(writer, executor, delta =>
        {
            Assert.Equal("markdown-delta", delta.SyncMode);
            Assert.Equal(count, delta.MarkdownPrepareCalls);
        });
    }

    [Fact]
    public async Task AlternatingDocumentEditsKeepTheOtherDocumentsLinksAndSearchText()
    {
        await Restore(token);
        var other = Path.Combine(Root, "Other.md");
        File.WriteAllText(GuidePath, "# Guide\n\n[Other](Other.md#other) and [Library](Library/Library.cs)\n\nOriginal text.\n");
        File.WriteAllText(other, "# Other\n\n[Guide](Guide.md#guide) and [App](./App/App.cs)\n\nAnother entry.\n");
        using var writer = OpenWriter();
        var full = await PublishInitialAsync(writer, token);
        using var executor = new CoordinatorExecutor(writer);
        foreach (var (file, text) in new[] { (GuidePath, "HarvestNotes"), (other, "## VineyardPlans"),
            (GuidePath, "## GardenPlans"), (GuidePath, "PlantingSchedule.") })
        {
            File.AppendAllText(file, $"\n{text}\n");
            await PublishAndAdoptAsync(writer, executor, delta => Assert.Equal("markdown-delta", delta.SyncMode));
        }
        using var reader = OpenReader(token);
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
        await Restore(token);
        File.WriteAllText(GuidePath, "# Guide\n\nKeep these notes.\n");
        if (changeDocument) File.WriteAllText(Path.Combine(Root, "Other.md"), "# Other\n\n[Guide](Guide.md)\n");
        using var writer = OpenWriter();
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
        File.AppendAllText(GuidePath, "\n## DurableGardenNotes\n");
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
        using var unchanged = OpenReader(token);
        Assert.Equal(snapshot.Graph.Generation, unchanged.Generation);
        Assert.Empty(unchanged.Search("DurableGardenNotes", token: token));
        delta.Publish(writer, token);
        delta.AdoptCommittedState!();
        delta.DiscardPreparedState!();
        using var committed = OpenReader(token);
        Assert.NotEmpty(committed.Search("DurableGardenNotes", token: token));
        Assert.Contains(committed.Snapshot(token).StoredGeneratedBodies, input => input.SourceId == generated.SourceId && input.Body == body);
    }

    [Fact]
    public async Task PlannedMarkdownAppendMatchesColdPublicationAndRejectsStaleInput()
    {
        await Restore(token);
        File.WriteAllText(GuidePath, "# Guide\n");
        File.WriteAllText(Path.Combine(Root, "Other.md"), "[Library](Library/Library.cs) Library.Read System.Int32\n");
        using var writer = OpenWriter();
        var full = await PublishInitialAsync(writer, token);
        using var executor = new CoordinatorExecutor(writer);
        File.AppendAllText(GuidePath, "\r\nCheckpointPhrase 保存しました。\r\n");
        var planned = IncrementalSyncPlanner.Plan(new(options, false), token);
        var stale = await executor.BuildAsync(planned, token);
        File.AppendAllText(GuidePath, "\nSecondParagraph App Library.Read\n");
        Assert.Equal("SOURCE_CHANGED_SINCE_STAGING", Assert.Throws<IndexStoreException>(() => stale.Publish(writer, token)).Code);
        stale.DiscardPreparedState!();

        var delta = await BuildUpdateAsync(executor);
        Assert.Equal("markdown-delta", delta.SyncMode);
        Assert.Equal(1, delta.MarkdownPrepareCalls);
        Assert.NotEmpty(full.Snapshot.Graph.SymbolOccurrences);
        Assert.Empty(delta.Snapshot.Graph.SymbolOccurrences);
        Assert.NotEmpty(delta.Snapshot.SearchText);
        Assert.All(delta.Snapshot.SearchText, field => Assert.Contains(field.Path, new[] { "Guide.md", "Other.md" }));
        var timestamp = File.GetLastWriteTimeUtc(LibrarySourcePath);
        WriteLibrary("1", 0);
        File.SetLastWriteTimeUtc(LibrarySourcePath, timestamp);
        Assert.Equal("SOURCE_CHANGED_SINCE_STAGING", Assert.Throws<IndexStoreException>(() => delta.Publish(writer, token)).Code);
        WriteLibrary("0", 0);
        File.SetLastWriteTimeUtc(LibrarySourcePath, timestamp);
        delta.Publish(writer, token);
        delta.AdoptCommittedState!();
        delta.DiscardPreparedState!();
        using var actual = OpenReader(token);
        var snapshotId = Guid.ParseExact(delta.Snapshot.Graph.SnapshotId, "N");
        var cold = await CliIndexer.BuildForPublicationAsync(oracle, full.Snapshot, token, null, () => snapshotId);
        using var oracleWriter = IndexWriter.Open(Root, oracle.IndexPath, options.WorkspaceUuid, true);
        oracleWriter.WriteFull(cold.Snapshot, token, cold.VerifySelection);
        using var expected = IndexReader.Open(oracle.IndexPath, options.WorkspaceUuid, token);
        Assert.Equal(ReadGraph(oracle.IndexPath), ReadGraph(options.IndexPath));
        var matches = expected.Search("CheckpointPhrase", token: token);
        Assert.NotEmpty(matches);
        Assert.Equal(matches, actual.Search("CheckpointPhrase", token: token));
        AssertEquivalent(expected.Snapshot(token), actual.Snapshot(token), 20);

        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = options.IndexPath, Pooling = false
        }.ToString());
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = "DELETE FROM exact_catalog WHERE sid=(SELECT sid FROM symbols WHERE kind=10 LIMIT 1)";
        Assert.Equal(1, command.ExecuteNonQuery());
        var error = Assert.Throws<IndexStoreException>(() => OpenReader(token));
        Assert.Equal("INDEX_INVALID_SNAPSHOT", error.Code);
        Assert.Throws<IndexStoreException>(() => IncrementalSyncPlanner.Plan(new(options, false), token));
    }
}
