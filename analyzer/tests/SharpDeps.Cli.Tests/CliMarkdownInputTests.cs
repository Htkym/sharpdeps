namespace SharpDeps.Cli.Tests;

using SharpDeps.Analysis.Core.Identity;
using SharpDeps.Analysis.Markdown;
using SharpDeps.Cli;
using Syntamark;

[CollectionDefinition("markdown-index", DisableParallelization = true)]
public sealed class MarkdownIndexCollection { }

[Collection("markdown-index")]
public sealed class CliMarkdownInputTests
{
    [Fact]
    public void StandardBackslashOutputPathsAreExcludedAcrossSeparators()
    {
        Assert.Equal("obj/Debug/net10.0/", CliOutputDirectories.NormalizeSeparator(@"obj\Debug\net10.0\", '/'));
        Assert.Equal(@"obj\Debug\net10.0\", CliOutputDirectories.NormalizeSeparator("obj/Debug/net10.0/", '\\'));
        Assert.False(CliOutputDirectories.IsCustomOutputRelativePath(@"obj\"));
        Assert.False(CliOutputDirectories.IsCustomOutputRelativePath(@"A/obj\Debug\net10.0\"));
        Assert.False(CliOutputDirectories.IsCustomOutputRelativePath(@"bin\Debug\net10.0\"));
        Assert.False(CliOutputDirectories.IsCustomOutputRelativePath("../outside"));
        Assert.True(CliOutputDirectories.IsCustomOutputRelativePath("generated-site"));
        Assert.True(CliOutputDirectories.IsCustomOutputRelativePath(".obj/App"));
    }

    [Fact]
    public async Task CompilerInputUnderLinkedIntermediateDirectoryIsRejected()
    {
        using var fixture = new Fixture();
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var directory = Directory.CreateDirectory(Path.Combine(fixture.Root, "obj", "source"));
        File.WriteAllText(Path.Combine(directory.FullName, "Generated.cs"), "public class FromBuild { }");
        Directory.CreateSymbolicLink(Path.Combine(fixture.Root, "obj", "linked"), directory.FullName);
        File.WriteAllText(Path.Combine(fixture.Root, "Directory.Build.targets"),
            """<Project><ItemGroup><Compile Include="obj/linked/Generated.cs" /></ItemGroup></Project>""");
        await fixture.Restore(deadline.Token);

        var failure = await Assert.ThrowsAsync<CliFailure>(() =>
            CliIndexer.BuildForPublicationAsync(fixture.Options, null, deadline.Token));
        Assert.Equal("PATH_LINK_FORBIDDEN", failure.Code);
    }

    [Fact]
    public async Task GitignoredSubdirectoryFallsBackToNonGitWorkspaceScan()
    {
        var baseDir = Path.Combine(Path.GetTempPath(), "sharpdeps-gitignored-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(baseDir);
        try
        {
            await RunGit(baseDir, "init");
            File.WriteAllText(Path.Combine(baseDir, ".gitignore"), ".local/\n");
            await RunGit(baseDir, "update-index", "--add", "--info-only", "--", ".gitignore");
            var trackedSubdir = Path.Combine(baseDir, "src");
            var ignoredWorkspace = Path.Combine(baseDir, ".local", "workspace");
            Directory.CreateDirectory(trackedSubdir);
            Directory.CreateDirectory(ignoredWorkspace);
            Assert.True(CliIndexer.IsGitWorkspace(baseDir));
            Assert.True(CliIndexer.IsGitWorkspace(trackedSubdir));
            Assert.False(CliIndexer.IsGitWorkspace(ignoredWorkspace));

            await RunGit(baseDir, "config", "--local", "core.worktree", "../.local");
            Assert.True(CliIndexer.IsGitWorkspace(ignoredWorkspace));
        }
        finally
        {
            Directory.Delete(baseDir, recursive: true);
        }
    }

    [Fact]
    public async Task TrackedInputsRespectGitRemovalAndDiscoverNewDocuments()
    {
        using var fixture = new Fixture();
        var token = TestContext.Current.CancellationToken;
        await RunGit(fixture.Root, "init");
        File.WriteAllText(Path.Combine(fixture.Root, ".gitignore"), "README.md\nignored/\n");
        await RunGit(fixture.Root, "update-index", "--add", "--info-only", "--", "README.md", "global.json", "App.csproj", "Example.cs");
        await RunGit(fixture.Root, "update-index", "--index-version=2");
        var baseline = await Discover(null);
        Assert.Contains("README.md", baseline.Paths);
        Assert.NotNull(baseline.TrackedKey);
        File.SetLastWriteTimeUtc(Path.Combine(fixture.Root, "README.md"), DateTime.UtcNow.AddMinutes(-2));
        await RunGit(fixture.Root, "update-index", "--info-only", "--", "README.md");
        var refreshed = await Discover(baseline.TrackedKey);
        Assert.Contains("README.md", refreshed.Paths);
        Assert.Equal(baseline.TrackedKey, refreshed.TrackedKey);
        using (new FileStream(Path.Combine(fixture.Root, ".git", "index.lock"), FileMode.CreateNew,
            FileAccess.Write, FileShare.Read, 1, FileOptions.DeleteOnClose))
            Assert.Null((await Discover(baseline.TrackedKey)).TrackedKey);
        await RunGit(fixture.Root, "update-index", "--force-remove", "--", "README.md");
        Assert.DoesNotContain("README.md", (await Discover(baseline.TrackedKey)).Paths);
        SdkProfileTestData.Write(fixture.Root, "ignored/Private.md", "# Private");
        SdkProfileTestData.Write(fixture.Root, "docs/Guide.md", "# Guide");
        var changed = await Discover(baseline.TrackedKey);
        Assert.Contains("docs/Guide.md", changed.Paths);
        Assert.DoesNotContain("ignored/Private.md", changed.Paths);
        var discovered = await CliIndexer.DiscoverInputs(fixture.Root, fixture.Options.IndexPath, token);
        var markdown = discovered.MarkdownPaths(fixture.Root, fixture.Options.IndexPath, baseline.TrackedKey, token);
        Assert.Equal(Path.Combine(fixture.Root, "docs", "Guide.md"), Assert.Single(markdown));

        async Task<CliIndexer.Inventory> Discover(string? key)
            => (await CliIndexer.DiscoverInputs(fixture.Root, fixture.Options.IndexPath, token))
                .Confirm(fixture.Root, key, token);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SyncFindsEditsWithPreservedSizeAndTimeAloneAndAlongsideAnAppend(bool tracked)
    {
        using var fixture = new Fixture();
        var token = TestContext.Current.CancellationToken;
        var code = Path.Combine(fixture.Root, "Example.cs");
        File.WriteAllText(code, "public class Example { public int Read() => 1; }");
        File.WriteAllText(fixture.MarkdownPath, "# Guide\n\nExisting text.\n");
        await fixture.Restore(token);
        if (tracked)
        {
            for (var i = 0; i < 128; i++)
                File.WriteAllText(Path.Combine(fixture.Root, $"Part{i}.cs"), $"class Part{i} {{ }}");
            await RunGit(fixture.Root, "init");
            await RunGit(fixture.Root, ["update-index", "--add", "--info-only", "--",
                .. Directory.GetFiles(fixture.Root).Select(file => Path.GetFileName(file)!)]);
        }
        Assert.Equal("tier2-full", await Sync());
        File.AppendAllText(fixture.MarkdownPath, "\n## Reading\n");
        Assert.Equal("markdown-delta", await Sync());

        var timestamp = File.GetLastWriteTimeUtc(fixture.MarkdownPath);
        File.WriteAllText(fixture.MarkdownPath, File.ReadAllText(fixture.MarkdownPath).Replace("Guide", "Notes"));
        File.SetLastWriteTimeUtc(fixture.MarkdownPath, timestamp);
        Assert.Equal("stale", await Sync(check: true));
        Assert.Equal("markdown-delta", await Sync());
        Assert.Equal("fresh", await Sync(check: true));
        Assert.Equal("noop", await Sync());

        timestamp = File.GetLastWriteTimeUtc(code);
        File.WriteAllText(code, "public class Example { public int Read() => 2; }");
        File.SetLastWriteTimeUtc(code, timestamp);
        File.AppendAllText(fixture.MarkdownPath, "\n## Writing\n");
        await Sync();
        using var saved = IndexReader.Open(fixture.Options.IndexPath, fixture.Options.WorkspaceUuid, token);
        var snapshot = saved.Snapshot(token);
        Assert.Equal(4, saved.Generation);
        foreach (var path in new[] { code, fixture.MarkdownPath })
            Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path))),
                snapshot.Files.Single(f => f.RelativePath == Path.GetFileName(path)).ContentHash);

        async Task<string?> Sync(bool check = false)
        {
            var output = new StringWriter();
            var error = new StringWriter();
            string[] options = check ? ["--check"] : ["--target", fixture.Options.Target, "--trusted"];
            var exit = await CliApplication.RunAsync(["sync", "--root", fixture.Root, "--json", .. options], output, error, token);
            Assert.True(exit == 0, output.ToString() + error);
            using var result = JsonDocument.Parse(output.ToString());
            return result.RootElement.GetProperty(check ? "freshness" : "syncMode").GetString();
        }
    }

    internal static async Task RunGit(string cwd, params string[] args)
    {
        var start = new ProcessStartInfo("git")
        {
            WorkingDirectory = cwd,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var p = Process.Start(start) ?? throw new InvalidOperationException("git failed to start.");
        var ct = TestContext.Current.CancellationToken;
        var stdout = p.StandardOutput.ReadToEndAsync(ct);
        var stderr = p.StandardError.ReadToEndAsync(ct);
        await p.WaitForExitAsync(ct);
        Assert.True(p.ExitCode == 0, await stdout + await stderr);
    }

    [Fact]
    public void InvalidSiblingProjectPreservesKnownOutputExclusions()
    {
        using var fixture = new Fixture();
        var broken = Path.Combine(fixture.Root, "Broken.csproj");
        File.WriteAllText(broken, """<Project><Import Project="missing.targets"/></Project>""");
        File.WriteAllText(fixture.Options.Target,
            "<Project><PropertyGroup><OutputPath>generated-site</OutputPath></PropertyGroup></Project>");
        Assert.True(SharpDeps.Analysis.Roslyn.SemanticEnvironment.TryRegister(fixture.Root, out var reason), reason);
        foreach (var projects in new[] { new[] { broken, fixture.Options.Target }, new[] { fixture.Options.Target, broken } })
        {
            var outputs = CliOutputDirectories.Evaluate(fixture.Root, fixture.Options.Target, projects.ToHashSet(),
                fixture.Options, TestContext.Current.CancellationToken);
            Assert.False(outputs.Complete);
            Assert.Contains(Path.Combine(fixture.Root, "generated-site"), outputs.Paths);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ContractRelationsIncludeImplementationCallerAndDocumentation()
    {
        using var fixture = new Fixture();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(3));
        Directory.CreateDirectory(Path.Combine(fixture.Root, "Contracts"));
        Directory.CreateDirectory(Path.Combine(fixture.Root, "Command"));
        const string sdk = """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>""";
        File.WriteAllText(Path.Combine(fixture.Root, "Contracts/Contracts.csproj"), sdk + "</Project>");
        File.WriteAllText(Path.Combine(fixture.Root, "Command/Command.csproj"),
            sdk + """<ItemGroup><ProjectReference Include="../Contracts/Contracts.csproj"/></ItemGroup></Project>""");
        File.WriteAllText(fixture.Options.Target, sdk + """
            <ItemGroup><Compile Remove="Command/**;Contracts/**"/>
            <ProjectReference Include="Contracts/Contracts.csproj"/><ProjectReference Include="Command/Command.csproj"/>
            </ItemGroup></Project>
            """);
        File.WriteAllText(Path.Combine(fixture.Root, "Contracts/IPublisher.cs"), "public interface IPublisher { void PublishCsv(); }");
        File.WriteAllText(Path.Combine(fixture.Root, "Command/Publisher.cs"), "public class Publisher : IPublisher { void IPublisher.PublishCsv() {} }");
        File.WriteAllText(Path.Combine(fixture.Root, "Example.cs"), "public class Handler(IPublisher publisher) { public void Handle() => publisher.PublishCsv(); }");
        File.WriteAllText(fixture.MarkdownPath, "---\nsharpdeps:\n  symbols:\n    - documentationId: M:IPublisher.PublishCsv\n    - name: RemovedSymbol\n---\n[Missing](absent.md)\n");
        await fixture.Restore(deadline.Token);
        using var writer = IndexWriter.Open(fixture.Root, fixture.Options.IndexPath, fixture.Options.WorkspaceUuid, true);
        var build = await CliIndexer.BuildForPublicationAsync(fixture.Options, null, deadline.Token);
        build.Publish(writer, deadline.Token);
        var found = await Query("locate", "PublishCsv");
        var id = found.GetProperty("results").EnumerateArray()
            .Single(row => row.GetProperty("fullName").GetString() == "IPublisher.PublishCsv").GetProperty("sid").GetInt32();
        var incoming = await Query("relations", $"#{id}", "--direction", "incoming");
        var text = incoming.GetProperty("text").GetString();
        Assert.Contains("Example.cs:1", text);
        Assert.Contains("Command/Publisher.cs:1", text);
        Assert.Contains("README.md:4", text);
        var issues = (await Query("check-docs")).GetProperty("text").GetString();
        Assert.Contains("RemovedSymbol", issues);
        Assert.Contains("absent.md", issues);

        async Task<JsonElement> Query(string command, params string[] arguments)
        {
            using var output = new StringWriter();
            var exit = await CliApplication.RunAsync([command, "--json", "--root", fixture.Root, .. arguments], output, TextWriter.Null, deadline.Token);
            Assert.True(exit == 0, output.ToString());
            return JsonSerializer.Deserialize<JsonElement>(output.ToString());
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SelectedProjectPublishesWorkspaceMarkdownAndRechecksMembership(bool git)
    {
        using var fixture = new Fixture();
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var cache = Directory.CreateDirectory(Path.Combine(fixture.Root, git ? "custom-cache" : "build/intermediate"));
        File.WriteAllBytes(Path.Combine(cache.FullName, "bad.md"), [0xff]);
        if (git)
        {
            SdkProfileTestData.Git(fixture.Root);
            File.WriteAllText(Path.Combine(fixture.Root, ".gitignore"), "custom-cache/\n");
        }
        else
            File.WriteAllText(Path.Combine(fixture.Root, "Directory.Build.props"),
                "<Project><PropertyGroup><BaseIntermediateOutputPath>build/intermediate/</BaseIntermediateOutputPath></PropertyGroup></Project>");
        await fixture.Restore(deadline.Token);
        var options = fixture.Options with { ProjectPaths = [fixture.Options.Target] };
        var build = await CliIndexer.BuildForPublicationAsync(options, null, deadline.Token);
        Assert.Equal("README.md", Assert.Single(build.Snapshot.Documents).RelativePath);
        build.VerifySelection();
        File.WriteAllText(Path.Combine(fixture.Root, "new.md"), "# Added");
        Assert.Equal("SOURCE_CHANGED_SINCE_STAGING", Assert.Throws<CliIndexException>(build.VerifySelection).Code);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RealIndexingPublishesTheOriginalBareGenericInputAndPreservesThePinnedGeneration()
    {
        using var fixture = new Fixture();
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        await fixture.Restore(deadline.Token);
        using var writer = IndexWriter.Open(fixture.Root, fixture.Options.IndexPath, fixture.Options.WorkspaceUuid, true);
        var executor = new CoordinatorExecutor(writer);
        Task<CliIndexBuild> Build(bool full = false) => executor.BuildAsync(new(fixture.Options, full), deadline.Token);
        // Exact original first-index failure input, before testing a complete-to-Partial update.
        File.WriteAllText(fixture.MarkdownPath, "IReadOnlyState<T>");
        var initial = await Build(full: true);
        Assert.Equal(1, initial.MarkdownPrepareCalls);
        Assert.Equal(0, initial.MarkdownPreparedCacheHits);
        Assert.Equal(1, initial.Snapshot.Graph.Generation);
        Assert.Equal(HarnessCoverage.Partial, initial.Snapshot.Graph.Coverage);
        Assert.Single(initial.Snapshot.Documents);
        initial.Publish(writer, deadline.Token);
        initial.AdoptCommittedState!();
        File.WriteAllText(fixture.MarkdownPath, "`IReadOnlyState<T>`");
        var complete = await Build();
        Assert.Equal(1, complete.MarkdownPrepareCalls);
        Assert.Equal(0, complete.MarkdownPreparedCacheHits);
        Assert.Single(complete.Snapshot.Documents);
        complete.Publish(writer, deadline.Token);
        complete.AdoptCommittedState!();
        using var pinned = IndexReader.Open(fixture.Options.IndexPath, fixture.Options.WorkspaceUuid);
        var original = JsonSerializer.Serialize(pinned.Snapshot(), CliApplication.Json);
        File.WriteAllText(fixture.MarkdownPath, "IReadOnlyState<T>");
        var partial = await Build();
        Assert.Equal(1, partial.MarkdownPrepareCalls);
        Assert.Equal(0, partial.MarkdownPreparedCacheHits);
        Assert.Equal(complete.Snapshot.Graph.Generation + 1, partial.Snapshot.Graph.Generation);
        Assert.Equal(HarnessCoverage.Partial, partial.Snapshot.Graph.Coverage);
        Assert.Contains(partial.Snapshot.Graph.Diagnostics!, diagnostic => diagnostic.Code == "markdown.parser-diagnostic.LMD006");
        Assert.Equal(Assert.Single(complete.Snapshot.Documents).DocumentUuid, Assert.Single(partial.Snapshot.Documents).DocumentUuid);
        Assert.NotEmpty(Assert.Single(partial.Snapshot.Documents).Sections);
        IndexSnapshotValidator.Validate(partial.Snapshot);
        partial.Publish(writer, deadline.Token);
        partial.AdoptCommittedState!();
        Assert.Equal(original, JsonSerializer.Serialize(pinned.Snapshot(), CliApplication.Json));
        using var current = IndexReader.Open(fixture.Options.IndexPath, fixture.Options.WorkspaceUuid);
        Assert.Equal(partial.Snapshot.Graph.Generation, current.Snapshot().Graph.Generation);
        Assert.Contains(current.Snapshot().Files, file => file.Kind == "markdown" && file.RelativePath == "README.md"
            && file.ContentHash == Assert.Single(partial.Snapshot.Documents).ContentHash);
        Assert.Equal(HarnessCoverage.Partial, current.ReadSummary().Coverage);

        var committed = JsonSerializer.Serialize(current.Snapshot(), CliApplication.Json);
        var unchanged = await Build();
        Assert.Equal(0, unchanged.MarkdownPrepareCalls);
        Assert.Equal("noop", unchanged.SyncMode);
        Assert.Equal(Assert.Single(partial.Snapshot.Documents).Sections, Assert.Single(unchanged.Snapshot.Documents).Sections);
        const string duplicateId = "---\nsharpdeps:\n  id: duplicate\n---\n# Duplicate\n";
        File.WriteAllText(fixture.MarkdownPath, duplicateId);
        File.WriteAllText(Path.Combine(fixture.Root, "duplicate.md"), duplicateId);
        var duplicate = await Assert.ThrowsAsync<CliIndexException>(() => CliIndexer.BuildForPublicationAsync(
            fixture.Options, partial.Snapshot, deadline.Token));
        Assert.Equal("CLI_MARKDOWN_ID_AMBIGUOUS", duplicate.Code);
        File.Delete(Path.Combine(fixture.Root, "duplicate.md"));
        CliIndexBuild? ownerBuild = null;
        var rejectPublication = false;
        await using (var owner = new CliCoordinator(writer, async (update, token) =>
        {
            ownerBuild = await executor.BuildAsync(update, token);
            return rejectPublication ? ownerBuild with
            {
                VerifySelection = () => throw new CliFailure("TEST_PUBLICATION_REJECTED", 4)
            } : ownerBuild;
        }))
        {
            var update = new CoordinatorUpdate(fixture.Options, false);
            // The coordinator must not adopt a parsed replacement whose transaction is rejected.
            File.WriteAllText(fixture.MarkdownPath, "# Replacement\n[Example](Example.cs)\nChanged paragraph.\n");
            rejectPublication = true;
            var rejected = await owner.UpdateAsync(update, "reject-prepared-candidate", deadline.Token);
            Assert.Equal("TEST_PUBLICATION_REJECTED", rejected.ErrorCode);
            Assert.Equal(1, ownerBuild!.MarkdownPrepareCalls);
            Assert.Equal(0, ownerBuild.MarkdownPreparedCacheHits);
            using (var afterRejection = IndexReader.Open(fixture.Options.IndexPath, fixture.Options.WorkspaceUuid))
                Assert.Equal(committed, JsonSerializer.Serialize(afterRejection.Snapshot(), CliApplication.Json));

            File.WriteAllText(fixture.MarkdownPath, "IReadOnlyState<T>");
            rejectPublication = false;
            var cached = await owner.UpdateAsync(update, "retain-committed-prepared", deadline.Token);
            Assert.Null(cached.ErrorCode);
            Assert.Equal(0, ownerBuild!.MarkdownPrepareCalls);
            Assert.Equal("noop", ownerBuild.SyncMode);
            // A successful publication must adopt its new facts before the next owner update.
            File.WriteAllText(fixture.MarkdownPath, "# Replacement\n[Example](Example.cs)\nChanged paragraph.\n");
            Assert.Null((await owner.UpdateAsync(update, "adopt-new-prepared", deadline.Token)).ErrorCode);
            Assert.Equal(1, ownerBuild!.MarkdownPrepareCalls);
            Assert.Null((await owner.UpdateAsync(update, "reuse-new-prepared", deadline.Token)).ErrorCode);
            Assert.Equal(0, ownerBuild!.MarkdownPrepareCalls);
            Assert.Equal("noop", ownerBuild.SyncMode);
            Assert.Equal(original, JsonSerializer.Serialize(pinned.Snapshot(), CliApplication.Json));

            var beforeCatalogEdit = ownerBuild.Snapshot;
            var mention = Assert.Single(beforeCatalogEdit.Graph.Nodes, node =>
                node.Kind == HarnessNodeKind.SymbolMention && node.Name == "Example.cs");
            var oldTargets = beforeCatalogEdit.Graph.Edges.Where(edge => edge.SourceNodeId == mention.Id
                && edge.Kind == "documents_symbol").Select(edge => edge.TargetNodeId).ToHashSet(StringComparer.Ordinal);
            Assert.NotEmpty(oldTargets);
            File.WriteAllText(Path.Combine(fixture.Root, "Example.cs"), "public sealed class Renamed { }");
            Assert.Null((await owner.UpdateAsync(update, "rebind-cached-mentions", deadline.Token)).ErrorCode);
            Assert.Equal(0, ownerBuild!.MarkdownPrepareCalls);
            Assert.Equal(1, ownerBuild.MarkdownPreparedCacheHits);
            Assert.DoesNotContain(ownerBuild.Snapshot.Graph.Edges, edge => edge.SourceNodeId == mention.Id
                && edge.Kind == "documents_symbol" && oldTargets.Contains(edge.TargetNodeId));
            Assert.Contains(ownerBuild.Snapshot.Graph.Edges, edge => edge.SourceNodeId == mention.Id
                && edge.Kind == "documents_symbol");
            await AssertColdEquivalent(beforeCatalogEdit, ownerBuild.Snapshot);

            var beforeRename = ownerBuild.Snapshot;
            var documentUuid = Assert.Single(beforeRename.Documents).DocumentUuid;
            File.Move(fixture.MarkdownPath, Path.Combine(fixture.Root, "renamed.md"));
            Assert.Null((await owner.UpdateAsync(update, "rename-prepared-source", deadline.Token)).ErrorCode);
            Assert.Equal(1, ownerBuild!.MarkdownPrepareCalls);
            Assert.Equal(0, ownerBuild.MarkdownPreparedCacheHits);
            var renamed = Assert.Single(ownerBuild.Snapshot.Documents);
            Assert.Equal("renamed.md", renamed.RelativePath);
            Assert.Equal(documentUuid, renamed.DocumentUuid);
            await AssertColdEquivalent(beforeRename, ownerBuild.Snapshot);
        }
        using (var latest = IndexReader.Open(fixture.Options.IndexPath, fixture.Options.WorkspaceUuid))
            committed = JsonSerializer.Serialize(latest.Snapshot(), CliApplication.Json);
        File.WriteAllBytes(fixture.MarkdownPath, [0xff]);
        await Assert.ThrowsAsync<CliIndexException>(() => CliIndexer.BuildForPublicationAsync(fixture.Options, partial.Snapshot, deadline.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => CliIndexer.BuildForPublicationAsync(
            fixture.Options, partial.Snapshot, new CancellationToken(true)));
        using var retained = IndexReader.Open(fixture.Options.IndexPath, fixture.Options.WorkspaceUuid);
        Assert.Equal(committed, JsonSerializer.Serialize(retained.Snapshot(), CliApplication.Json));

        async Task AssertColdEquivalent(IndexSnapshot previous, IndexSnapshot cached)
        {
            // Snapshot-local Markdown IDs include this run identity; bind the same input as the process oracle.
            var allocations = 0;
            Guid AllocateSnapshot() => ++allocations == 1 ? Guid.ParseExact(cached.Graph.SnapshotId, "N")
                : throw new InvalidOperationException("The oracle unexpectedly allocated a new durable identity.");
            var cold = await CliIndexer.BuildForPublicationAsync(fixture.Options, previous, deadline.Token, null, AllocateSnapshot);
            var differences = FullBuildOracle.Differences(new(cold.Snapshot, [], [], Environment.ProcessId),
                new(cached, [], [], Environment.ProcessId));
            Assert.True(differences.Count == 0, string.Join(Environment.NewLine, differences.Take(20)));
        }
    }

    [Fact]
    public void BareGenericFactsKeepPartialMappingAndCompleteRawPositions()
    {
        using var fixture = new Fixture();
        File.WriteAllText(fixture.MarkdownPath, "IReadOnlyState<T>");
        var partial = fixture.Facts();
        CliIndexer.RequireIndexableMarkdownFacts(partial, "README.md");
        Assert.Equal(MarkdownParseStatus.Complete, partial.Status);
        Assert.Equal(MarkdownCoverageState.Complete, partial.Coverage.RawPositions);
        Assert.Equal(MarkdownCoverageState.Partial, partial.Coverage.DecodedMapping);
        Assert.Contains(partial.Diagnostics, diagnostic => diagnostic.Id == "LMD006");
        Assert.False(File.Exists(fixture.Options.IndexPath));
        File.WriteAllText(fixture.MarkdownPath, "`IReadOnlyState<T>`");
        CliIndexer.RequireIndexableMarkdownFacts(fixture.Facts(), "README.md");
        Assert.Equal(MarkdownParseStatus.Complete, fixture.Facts().Status);
    }

    [Fact]
    public async Task StrictSyncResolvesSourceFootnotesAndIndexesTheNote()
    {
        using var fixture = new Fixture();
        var token = TestContext.Current.CancellationToken;
        File.WriteAllText(fixture.MarkdownPath, """
            ---
            sources:
              - id: design
                resource: https://example.com/design
            ---
            # Orders
            Save the order.[^design] See [overview](index.md).

            > [!WARNING]+ Deprecated
            > Use the new API.
            """);
        File.WriteAllText(Path.Combine(fixture.Root, "index.md"), "---\nokf_version: \"0.3\"\n---\n# Overview\n");
        File.WriteAllText(Path.Combine(fixture.Root, "log.md"), "## 2026-12-27\nUpdated documentation.");
        await fixture.Restore(token);
        using var output = new StringWriter();
        var exit = await CliApplication.RunAsync(["sync", "--root", fixture.Root, "--trusted", "--require-complete", "--json"],
            output, TextWriter.Null, token);
        Assert.True(exit == 0, output.ToString());
        using var saved = IndexReader.Open(fixture.Options.IndexPath, fixture.Options.WorkspaceUuid, token);
        var snapshot = saved.Snapshot(token);
        Assert.DoesNotContain(snapshot.Graph.Diagnostics!, d => d.Code == "markdown.parser-diagnostic.LMD031");
        Assert.Contains(snapshot.Graph.Nodes, n => n.Kind == HarnessNodeKind.Section && n.Name == "Orders");
        var issues = IndexTools.Query(fixture.Root, fixture.Options.IndexPath, "check_docs",
            JsonSerializer.SerializeToElement(new { workspaceUuid = fixture.Options.WorkspaceUuid }), cancellationToken: token);
        Assert.Contains("issues: 0", issues);
    }

    [Fact]
    public async Task DoctorDoesNotRecommendRebuildingCompleteCodeForMissingFootnotes()
    {
        using var fixture = new Fixture();
        var token = TestContext.Current.CancellationToken;
        File.WriteAllText(fixture.MarkdownPath, "An unbound citation[^missing].\n");
        await fixture.Restore(token);
        using var output = new StringWriter();
        var exit = await CliApplication.RunAsync(["sync", "--root", fixture.Root, "--trusted", "--require-complete", "--json"],
            output, TextWriter.Null, token);
        Assert.True(exit == 0, output.ToString());
        using var saved = IndexReader.Open(fixture.Options.IndexPath, fixture.Options.WorkspaceUuid, token);
        var graph = saved.Snapshot(token).Graph;
        Assert.Equal(HarnessCoverage.Partial, graph.Coverage);
        Assert.Contains(graph.Diagnostics!, d => d.Code == "markdown.parser-diagnostic.LMD031");
        Assert.Contains(graph.Diagnostics!, d => d.Code == "cli.completeCodeCatalog");
        using var info = new StringWriter();
        Assert.Equal(0, await CliApplication.RunAsync(["doctor", "--root", fixture.Root, "--json"], info, TextWriter.Null, token));
        using var doctor = JsonDocument.Parse(info.ToString());
        var result = doctor.RootElement.GetProperty("result");
        Assert.Equal("fresh", result.GetProperty("freshness").GetString());
        Assert.DoesNotContain("sharpdeps sync --trusted --require-complete",
            result.GetProperty("actions").EnumerateArray().Select(a => a.GetString()));
    }

    [Fact]
    public async Task IncompleteUpdateRetainsTheCompleteDocumentAndReturnsActionableIpcError()
    {
        using var fixture = new Fixture();
        var previous = fixture.CompleteSnapshot();
        using var writer = IndexWriter.Open(fixture.Root, fixture.Options.IndexPath, fixture.Options.WorkspaceUuid, true);
        writer.WriteFull(previous, TestContext.Current.CancellationToken);
        using var pinned = IndexReader.Open(fixture.Options.IndexPath, fixture.Options.WorkspaceUuid);
        var original = pinned.Snapshot();
        File.WriteAllText(fixture.MarkdownPath, "---\na: [\n---\n# A\nbody\n");
        await using var owner = new CliCoordinator(writer, (_, token) =>
        {
            token.ThrowIfCancellationRequested();
            CliIndexer.RequireIndexableMarkdownFacts(fixture.Facts(), "README.md");
            throw new InvalidOperationException("Incomplete facts must fail before publication.");
        });
        using var output = new StringWriter();
        using var stderr = new StringWriter();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var exit = await CliApplication.RunAsync(["sync", "--json", "--root", fixture.Root, "--target", "App.csproj",
            "--trusted", "--quiet"], output, stderr, deadline.Token);
        Assert.Equal(4, exit);
        using var json = JsonDocument.Parse(output.ToString());
        var error = Assert.Single(json.RootElement.GetProperty("errors").EnumerateArray());
        Assert.Equal("CLI_MARKDOWN_FACTS_INCOMPLETE", error.GetProperty("code").GetString());
        Assert.Contains("CLI_MARKDOWN_FACTS_INCOMPLETE", error.GetProperty("message").GetString());
        Assert.DoesNotContain(fixture.Root, output.ToString());
        Assert.Empty(stderr.ToString());
        Assert.Same(original, pinned.Snapshot());
        using var current = IndexReader.Open(fixture.Options.IndexPath, fixture.Options.WorkspaceUuid);
        Assert.Equal(previous.Graph.SnapshotId, current.Snapshot().Graph.SnapshotId);
        Assert.Equal(previous.Graph.Generation, current.Snapshot().Graph.Generation);
        Assert.Equal(JsonSerializer.Serialize(original, CliApplication.Json), JsonSerializer.Serialize(current.Snapshot(), CliApplication.Json));
        Assert.Equal(HarnessCoverage.CompleteWithinScope, current.ReadSummary().Coverage);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task OwnerCacheCatalogRefreshAndPublicationRejectionMatchTheSavedColdOracle()
    {
        using var fixture = new Fixture();
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        await fixture.Restore(deadline.Token);
        const string raw = "Alpha 😀\r\n\r\nExample Beta\r\n\r\nGamma suffix\r\n";
        File.WriteAllText(fixture.MarkdownPath, raw);
        using var writer = IndexWriter.Open(fixture.Root, fixture.Options.IndexPath, fixture.Options.WorkspaceUuid, true);
        var oraclePath = Path.Combine(fixture.Root, ".sharpdeps", "oracle.sqlite");
        using var oracleWriter = IndexWriter.Open(fixture.Root, oraclePath, fixture.Options.WorkspaceUuid, true);
        using var executor = new CoordinatorExecutor(writer);
        var initial = await Build("full", full: true);
        Commit(initial);
        using var pinned = IndexReader.Open(fixture.Options.IndexPath, fixture.Options.WorkspaceUuid);
        var pinnedJson = JsonSerializer.Serialize(pinned.Snapshot(), CliApplication.Json);
        var documentId = Assert.Single(initial.Snapshot.Documents).DocumentUuid;
        var sectionToken = Assert.Single(Assert.Single(initial.Snapshot.Documents).Sections).Token;

        var editedRaw = raw.Replace("Beta", "Beta longer");
        File.WriteAllText(fixture.MarkdownPath, editedRaw);
        var edited = await Build("full");
        Assert.Equal(documentId, Assert.Single(edited.Snapshot.Documents).DocumentUuid);
        Assert.Equal(sectionToken, Assert.Single(Assert.Single(edited.Snapshot.Documents).Sections).Token);
        var mention = Assert.Single(edited.Snapshot.Graph.Nodes, node => node.Kind == HarnessNodeKind.SymbolMention && node.Name == "Example");
        Assert.Equal(new HarnessRawSpan(editedRaw.IndexOf("Example", StringComparison.Ordinal), "Example".Length), mention.Location!.RawSpan);
        var oldTargets = edited.Snapshot.Graph.Edges.Where(edge => edge.SourceNodeId == mention.Id && edge.Kind == "mentions_symbol")
            .Select(edge => edge.TargetNodeId).ToHashSet(StringComparer.Ordinal);
        Assert.NotEmpty(oldTargets);
        Commit(edited);
        await AssertColdEquivalent(initial.Snapshot, edited.Snapshot);

        File.WriteAllText(Path.Combine(fixture.Root, "Example.cs"), "public sealed class Renamed { }");
        var catalogOnly = await Build("cache");
        Assert.Equal(0, catalogOnly.MarkdownPrepareCalls);
        Assert.Equal(1, catalogOnly.MarkdownPreparedCacheHits);
        Assert.DoesNotContain(catalogOnly.Snapshot.Graph.Edges, edge => edge.SourceNodeId == mention.Id
            && edge.Kind == "mentions_symbol" && oldTargets.Contains(edge.TargetNodeId));
        Commit(catalogOnly);
        await AssertColdEquivalent(edited.Snapshot, catalogOnly.Snapshot);

        File.WriteAllText(fixture.MarkdownPath, "\uFEFF# Heading\r\n[Example](Example.cs)\r\n" + editedRaw);
        var unsupported = await Build("full");
        Commit(unsupported);
        await AssertColdEquivalent(catalogOnly.Snapshot, unsupported.Snapshot);
        File.WriteAllText(fixture.MarkdownPath, editedRaw);
        var undo = await Build("full");
        Commit(undo);
        await AssertColdEquivalent(unsupported.Snapshot, undo.Snapshot);

        File.WriteAllText(fixture.MarkdownPath, editedRaw.Replace("longer", "rejected publication"));
        var rejected = await Build("full");
        Assert.Throws<CliFailure>(() => rejected.Publish(writer, deadline.Token,
            () => throw new CliFailure("TEST_PUBLICATION_REJECTED", 4)));
        rejected.DiscardPreparedState!();
        using (var afterRejection = IndexReader.Open(fixture.Options.IndexPath, fixture.Options.WorkspaceUuid))
            Assert.Equal(undo.Snapshot.Graph.SnapshotId, afterRejection.Snapshot().Graph.SnapshotId);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => executor.BuildAsync(new(fixture.Options, false), new(true)));
        File.WriteAllText(fixture.MarkdownPath, editedRaw);
        var unchanged = await executor.BuildAsync(new(fixture.Options, false), deadline.Token);
        Assert.Equal("noop", unchanged.SyncMode);
        Assert.Equal(undo.Snapshot.Graph.SnapshotId, unchanged.Snapshot.Graph.SnapshotId);
        Assert.Equal(0, unchanged.MarkdownPrepareCalls);
        unchanged.DiscardPreparedState!();

        var source = Path.Combine(fixture.Root, "Example.cs");
        File.WriteAllText(source, "public sealed class Example { }");
        var retained = await Build("cache");
        Assert.Equal(1, retained.MarkdownPreparedCacheHits);
        Commit(retained);
        await AssertColdEquivalent(undo.Snapshot, retained.Snapshot);
        Assert.Equal(pinnedJson, JsonSerializer.Serialize(pinned.Snapshot(), CliApplication.Json));

        File.WriteAllText(source, "public sealed class Renamed { }");
        using var restarted = new CoordinatorExecutor(writer);
        var rebuilt = await restarted.BuildAsync(new(fixture.Options, false), deadline.Token);
        Assert.Equal(1, rebuilt.MarkdownPrepareCalls);
        Assert.Equal(0, rebuilt.MarkdownPreparedCacheHits);
        Commit(rebuilt);
        await AssertColdEquivalent(retained.Snapshot, rebuilt.Snapshot);

        async Task<CliIndexBuild> Build(string mode, bool full = false)
        {
            var directory = Path.Combine(fixture.Root, ".sharpdeps", "metrics");
            string runId;
            CliIndexBuild build;
            using (var metrics = PhaseMetrics.Start(directory, "markdown-owner") ?? throw new InvalidOperationException("Metrics did not start."))
            {
                runId = metrics.RunId;
                build = await executor.BuildAsync(new(fixture.Options, full), deadline.Token);
                metrics.Complete();
            }
            var events = File.ReadAllLines(Path.Combine(directory, runId + ".jsonl"))
                .Select(line => JsonSerializer.Deserialize<JsonElement>(line).GetProperty("payload")).ToArray();
            Assert.Contains(events, item => item.GetProperty("type").GetString() == "decision"
                && item.GetProperty("stage").GetString() == "markdown.prepare.mode" && item.GetProperty("reason").GetString() == mode);
            return build;
        }

        void Commit(CliIndexBuild build)
        {
            build.Publish(writer, deadline.Token);
            build.AdoptCommittedState!();
        }

        async Task AssertColdEquivalent(IndexSnapshot previous, IndexSnapshot cached)
        {
            var previousTokens = previous.Documents.SelectMany(document => document.Sections.Select(section => section.Token))
                .ToHashSet(StringComparer.Ordinal);
            var allocations = new Queue<Guid>(new[] { Guid.ParseExact(cached.Graph.SnapshotId, "N") }
                .Concat(cached.Documents.SelectMany(document => document.Sections).Where(section => !previousTokens.Contains(section.Token))
                    .Select(section => Guid.ParseExact(section.Token, "N"))));
            var cold = await CliIndexer.BuildForPublicationAsync(fixture.Options, previous, deadline.Token, null, () => allocations.Dequeue());
            Assert.Empty(allocations);
            oracleWriter.WriteFull(cold.Snapshot, deadline.Token, cold.VerifySelection);
            using var coldReader = IndexReader.Open(oraclePath, fixture.Options.WorkspaceUuid);
            using var actualReader = IndexReader.Open(fixture.Options.IndexPath, fixture.Options.WorkspaceUuid);
            var differences = FullBuildOracle.Differences(Observe(coldReader), Observe(actualReader));
            Assert.True(differences.Count == 0, string.Join(Environment.NewLine, differences.Take(20)));
        }

        static OracleObservation Observe(IndexReader reader)
            => new(reader.Snapshot(), new[] { "Example", "longer", "suffix", "Alpha", "Renamed" }
                .ToDictionary(term => term, term => reader.Search(term, 500).ToArray(), StringComparer.Ordinal), [], Environment.ProcessId);
    }

    private sealed class Fixture : IDisposable
    {
        private static readonly string Base = OperatingSystem.IsMacOS()
            ? "/private/tmp/sharpdeps-markdown-fixtures" : Path.Combine(Path.GetTempPath(), "sharpdeps-markdown-fixtures");
        public string Root { get; } = Path.Combine(Base, Guid.NewGuid().ToString("N"));
        public string MarkdownPath => Path.Combine(Root, "README.md");
        public CliIndexOptions Options { get; }

        public Fixture()
        {
            Directory.CreateDirectory(Root);
            CliTests.PinRegisteredSdk(Root);
            File.WriteAllText(Path.Combine(Root, "App.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup></Project>");
            File.WriteAllText(Path.Combine(Root, "Example.cs"), "public sealed class Example { }");
            File.WriteAllText(MarkdownPath, "`IReadOnlyState<T>`");
            var state = CliWorkspaceState.Open(Root, create: true);
            Options = new(Root, Path.Combine(Root, "App.csproj"), Path.Combine(Root, ".sharpdeps", "index.sqlite"), state.WorkspaceUuid);
        }

        public async Task Restore(CancellationToken token)
        {
            var config = Path.Combine(Root, "NuGet.Config");
            File.WriteAllText(config, "<configuration><packageSources><clear /></packageSources></configuration>");
            var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
            {
                WorkingDirectory = Root,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            foreach (var argument in new[] { "restore", Options.Target, "--configfile", config, "--verbosity", "quiet", "-m:1", "-nr:false" })
                start.ArgumentList.Add(argument);
            using (var restore = Process.Start(start) ?? throw new InvalidOperationException("Offline fixture restore did not start."))
            {
                var stdout = restore.StandardOutput.ReadToEndAsync();
                var stderr = restore.StandardError.ReadToEndAsync();
                try
                {
                    await restore.WaitForExitAsync(token);
                }
                finally
                {
                    if (!restore.HasExited)
                    {
                        restore.Kill(entireProcessTree: true);
                        await restore.WaitForExitAsync();
                    }
                }
                Assert.True(restore.ExitCode == 0, await stdout + await stderr);
            }
        }

        public IndexSnapshot CompleteSnapshot()
        {
            var raw = File.ReadAllText(MarkdownPath);
            var bytes = Encoding.UTF8.GetBytes(raw);
            var hash = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
            var document = Guid.NewGuid();
            var scope = HarnessIdentity.WorkspaceId(Options.WorkspaceUuid);
            var request = new MarkdownGraphRequest(raw, Options.WorkspaceUuid, document, scope, "readme", hash, "complete-markdown", 1);
            var adapter = new LithoSharpMarkdownAdapter();
            var facts = adapter.Analyze(request, true).Facts;
            Assert.Equal(MarkdownParseStatus.Complete, facts.Status);
            var sections = MarkdownIdentityMatcher.MatchSections(Options.WorkspaceUuid, document, raw, facts, null,
                () => Guid.NewGuid().ToString("N"));
            var projection = adapter.Analyze(request with { SectionTokens = sections.SectionTokens,
                SectionIdentityTextHash = sections.TextHash }, true);
            Assert.Equal(HarnessCoverage.CompleteWithinScope, projection.Graph.Coverage);
            return new(projection.Graph, [new("readme", "README.md", "markdown", hash, bytes.Length, raw.Length)],
                [new(document, "README.md", null, hash, scope, facts.ParserVersion, facts.ContractVersion, facts.ProfileId,
                    facts.OptionsHash, sections.Snapshot.Sections.Select(s =>
                        new IndexSectionIdentity(s.LocalKey, s.Token, s.HeadingKey, s.BodyHash)).ToArray())], [], []);
        }

        public MarkdownDocument Facts() => new LithoSharpMarkdownAdapter().Analyze(
            new(File.ReadAllText(MarkdownPath), Options.WorkspaceUuid, Guid.NewGuid(),
                HarnessIdentity.WorkspaceId(Options.WorkspaceUuid), "readme", null, "facts", 1), true).Facts;

        public void Dispose()
        {
            if (Path.GetDirectoryName(Path.GetFullPath(Root)) != Path.TrimEndingDirectorySeparator(Path.GetFullPath(Base)))
                throw new InvalidOperationException("Fixture cleanup escaped the temporary directory.");
            Directory.Delete(Root, recursive: true);
        }
    }
}
