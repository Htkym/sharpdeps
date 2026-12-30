namespace SharpDeps.Cli.Tests;

using System.IO.Pipes;
using SharpDeps.Analysis.Core.Identity;
using SharpDeps.Analysis.Markdown;

public sealed partial class CliTests
{
    [Fact]
    public void WatchIgnoresIndexWritesAndGitMetadataButNotNestedSources()
    {
        using var fixture = new Fixture(seed: false);
        var options = new CliIndexOptions(fixture.Root, "App.csproj", fixture.IndexPath, fixture.Uuid);
        bool Relevant(string name) => CoordinatorWatch.Relevant(options,
            new FileSystemEventArgs(WatcherChangeTypes.Created, fixture.Root, name));
        Assert.False(Relevant(".sharpdeps/index.sqlite-wal"));
        Assert.False(Relevant(".git/ignore.cs"));
        Assert.True(Relevant("src/Change.cs"));
        Assert.True(Relevant("src/Guide.md"));
    }

    [Fact]
    public async Task IndexReportsTheFirstExceededFileBudgetWithoutLeakingItsPath()
    {
        using var fixture = new Fixture(seed: false);
        File.WriteAllText(Path.Combine(fixture.Root, "App.csproj"), "<Project />");
        PinRegisteredSdk(fixture.Root);
        var size = IndexSnapshotValidator.MaximumInputFileBytes + 1;
        using (var input = File.Create(Path.Combine(fixture.Root, "private-guide.md")))
            input.SetLength(size);
        var reply = await Run("sync", "--full", "--root", fixture.Root, "--target", "App.csproj", "--trusted");
        Assert.Equal(4, reply.Exit);
        Assert.Equal("CLI_INPUT_BUDGET_EXCEEDED", Code(reply.Json));
        using var json = JsonDocument.Parse(reply.Json);
        var detail = json.RootElement.GetProperty("indexDiagnostic");
        Assert.Equal("input-scan", detail.GetProperty("stage").GetString());
        Assert.Equal("file-bytes", detail.GetProperty("reason").GetString());
        Assert.Equal(IndexSnapshotValidator.MaximumInputFileBytes, detail.GetProperty("limit").GetInt64());
        Assert.Equal(size, detail.GetProperty("observed").GetInt64());
        Assert.DoesNotContain("private-guide.md", reply.Json);
        Assert.DoesNotContain(Path.GetFileName(fixture.Root), reply.Json);
    }

    [Fact]
    public async Task IndexTimeoutDefaultsAndRangeSupportLargeWorkspaces()
    {
        using var fixture = new Fixture(seed: false);
        File.WriteAllText(Path.Combine(fixture.Root, "App.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk\" />");
        foreach (var command in new[] { "sync" })
        {
            var arguments = new[] { command, "--root", fixture.Root, "--target", "App.csproj", "--trusted" };
            CoordinatorUpdate Parse(params string[] extra) => CoordinatorUpdate.Parse(CliArguments.Parse([.. arguments, .. extra]),
                fixture.Root, fixture.IndexPath, fixture.Uuid);
            Assert.Equal(1800, Parse().Options.TimeoutSeconds);
            Assert.Equal(3600, Parse("--timeout-seconds", "3600").Options.TimeoutSeconds);
            Assert.Equal(0, Parse("--timeout-seconds", "0").Options.TimeoutSeconds);
            var invalid = await Run([.. arguments, "--timeout-seconds", "3601"]);
            Assert.Equal(2, invalid.Exit);
            Assert.Equal("ARGUMENT_INVALID", Code(invalid.Json));
        }
        Assert.Equal(1800, new CliIndexOptions(fixture.Root, "App.csproj", fixture.IndexPath, fixture.Uuid).TimeoutSeconds);
        Assert.False(Directory.Exists(Path.Combine(fixture.Root, ".sharpdeps")));
    }

    [Fact]
    public async Task ReadOnlyMapKeepsCandidateAndScopedVariantIdentityWithoutSourceBodies()
    {
        using var fixture = new Fixture();
        using var original = IndexReader.Open(fixture.IndexPath, fixture.Uuid);
        var saved = original.Snapshot();
        var primary = Assert.Single(saved.Graph.Variants);
        var alternate = HarnessIdentity.VariantId(fixture.Uuid, primary.ProjectId, "net9.0", "Debug");
        var parent = saved.Graph.Nodes.Single(n => n.Name == "Service");
        var target = HarnessIdentity.LogicalSymbolId(fixture.Uuid, primary.ProjectId, "method", "M:Service.Run");
        var tail = HarnessIdentity.LogicalSymbolId(fixture.Uuid, primary.ProjectId, "method", "M:Service.Other");
        string Occurrence(string node, string variant) => HarnessIdentity.SymbolOccurrenceId(fixture.Uuid, node, variant);
        var graph = saved.Graph with { SnapshotId = "markdown-connectivity", Generation = 2,
            Variants = [.. saved.Graph.Variants, new(alternate, primary.ProjectId, "net9.0", "Debug", null, null, null)],
            Nodes = [.. saved.Graph.Nodes, new(target, HarnessNodeKind.Member, "Run", parent.Id, parent.Location),
                new(tail, HarnessNodeKind.Member, "Other", parent.Id, parent.Location)],
            SymbolOccurrences = [.. saved.Graph.SymbolOccurrences, .. new[] { target, tail }.SelectMany(node =>
                new[] { primary.Id, alternate }.Select(variant => new HarnessSymbolOccurrence(
                    Occurrence(node, variant), node, variant, parent.Location, [parent.Location!])))],
            Edges = new[] { primary.Id, alternate }.Select(variant => new HarnessEdge("calls-" + variant,
                target, tail, Occurrence(target, variant), Occurrence(tail, variant), variant,
                "calls", HarnessCertainty.Resolved, "fixture-semantic", parent.Location)).ToArray() };
        const string raw = "---\nsharpdeps:\n  symbols:\n    - documentationId: M:Service.Run\n---\n# Guide\n\nService.Run\n";
        File.WriteAllText(Path.Combine(fixture.Root, "readme.md"), raw, new UTF8Encoding(false));
        var documentUuid = Guid.NewGuid();
        var request = new MarkdownGraphRequest(raw, fixture.Uuid, documentUuid, graph.WorkspaceId,
            "readme.md", "v1", graph.SnapshotId, graph.Generation);
        var adapter = new LithoSharpMarkdownAdapter();
        var parsed = adapter.Analyze(request, true);
        var tokens = parsed.Facts.Sections.ToDictionary(s => s.LocalKey, s => "regression:" + s.LocalKey);
        var projection = adapter.Analyze(request with { SectionTokens = tokens,
            SectionIdentityTextHash = parsed.Facts.TextHash }, true);
        graph = graph with { Nodes = graph.Nodes.Concat(projection.Graph.Nodes).DistinctBy(n => n.Id).ToArray(),
            Edges = graph.Edges.Concat(projection.Graph.Edges).ToArray(), Markdown = projection.Graph.Markdown };
        var catalog = new MarkdownSymbolCatalog(graph, new[] { primary.Id, alternate }.Select(variant =>
            new MarkdownSymbolCandidate(target, "Service.Run", "Run", "M:Service.Run", VariantId: variant)).ToArray());
        var resolution = MarkdownSymbolResolver.Resolve(projection, raw, catalog);
        var projected = MarkdownSymbolResolver.ProjectGraph(graph, resolution);
        var stamp = projected.Markdown!;
        var contentHash = Assert.IsType<string>(parsed.Facts.TextHash);
        var snapshot = saved with { Graph = projected,
            Files = [.. saved.Files, new("readme.md", "readme.md", "markdown", contentHash,
                Encoding.UTF8.GetByteCount(raw), raw.Length)],
            Documents = [new(documentUuid, "readme.md", null, parsed.Facts.TextHash, graph.WorkspaceId,
                stamp.ParserVersion, stamp.ContractVersion, stamp.ProfileId, stamp.OptionsHash,
                projection.Sections.Select(s => new IndexSectionIdentity(s.Source.LocalKey,
                    tokens[s.Source.LocalKey], null, null)).ToArray())] };
        using var writer = IndexWriter.Open(fixture.Root, fixture.IndexPath, fixture.Uuid, true);
        writer.WriteFull(snapshot, TestContext.Current.CancellationToken);
        var result = await Run("relations", "--map", "--root", fixture.Root);
        Assert.True(result.Exit == 0, result.Json);
        Assert.DoesNotContain(fixture.Root, result.Json);
        Assert.DoesNotContain("public class Service", result.Json);
        Assert.DoesNotContain("sharpdeps:", result.Json);
        Assert.DoesNotContain("cursorKey", result.Json);
        var map = JsonElement.Parse(result.Json);
        Assert.Equal(2, map.GetProperty("generation").GetInt64());
        Assert.Equal("markdown-connectivity", map.GetProperty("snapshotId").GetString());
        Assert.Equal(saved.Graph.WorkspaceId, map.GetProperty("workspaceId").GetString());
        Assert.Equal(2, map.GetProperty("variants").GetArrayLength());
        Assert.Equal(2, map.GetProperty("files").EnumerateArray().Count(f=>f.TryGetProperty("relativePath", out _)));
        var nodes = map.GetProperty("nodes");
        var bindings = map.GetProperty("edges").EnumerateArray()
            .Where(e => nodes[e.GetProperty("target").GetInt32()].GetProperty("id").GetString() == target).ToArray();
        Assert.Equal(resolution.Mentions.Where(m => m.CandidateNodeIds.Contains(target)).Select(m => m.Id).Order(),
            bindings.Select(e => nodes[e.GetProperty("source").GetInt32()].GetProperty("id").GetString()).Order());
        Assert.Equal(2, bindings.Length);
        Assert.All(bindings, edge =>
        {
            Assert.Equal("Candidate", edge.GetProperty("certainty").GetString());
            Assert.False(edge.TryGetProperty("targetOccurrence", out _));
            Assert.False(edge.TryGetProperty("variant", out _));
        });
        Assert.Equal("ARGUMENT_INVALID", Code((await Run("relations", "--map", "--symbol", "Service")).Json));
        var scoped = MarkdownSymbolResolver.Resolve(projection, raw,
            catalog with { Graph = graph with { Coverage = HarnessCoverage.CompleteWithinScope } },
            new(VariantId: primary.Id));
        var scopedGraph = MarkdownSymbolResolver.ProjectGraph(graph, scoped);
        writer.WriteFull(snapshot with { Graph = scopedGraph with { Generation = 3, SnapshotId = "scoped" } }, TestContext.Current.CancellationToken);
        var selected = await Run("relations", "--map", "--root", fixture.Root);
        Assert.True(selected.Exit == 0, selected.Json);
        var updated = JsonElement.Parse(selected.Json);
        Assert.Equal(3, updated.GetProperty("generation").GetInt64());
        var bound = Assert.Single(updated.GetProperty("edges").EnumerateArray(), e =>
            e.GetProperty("kind").GetString() == "documents_symbol" && updated.GetProperty("nodes")[e.GetProperty("target").GetInt32()].GetProperty("id").GetString() == target);
        Assert.Equal(Occurrence(target, primary.Id), updated.GetProperty("occurrences")[bound.GetProperty("targetOccurrence").GetInt32()].GetProperty("id").GetString());
        Assert.Equal(primary.Id, updated.GetProperty("variants")[bound.GetProperty("variant").GetInt32()].GetProperty("id").GetString());
    }

    [Fact]
    public async Task TrustAndArgumentFailuresHappenBeforeAnyWorkspaceCreation()
    {
        using var fixture = new Fixture(seed: false);
        foreach (var retired in new[] { "explore", "search", "symbol", "callers", "callees", "context", "query", "status", "coordinator-status", "agent-export", "agent-remove", "install", "uninstall", "prompt-context", "mutation-entry" })
            Assert.Equal("COMMAND_UNKNOWN", Code((await Run(retired, "--root",fixture.Root)).Json));
        foreach (var command in new[] { "snapshot", "diff", "impact", "context-pack" })
            Assert.Equal("WORKSPACE_UNTRUSTED", Code((await Run(command, "--root", fixture.Root)).Json));
        Assert.Equal("WORKSPACE_UNTRUSTED", Code((await Run("sync","--root",fixture.Root,"--target","App.csproj")).Json));
        var network = await Run("sync", "--check", "--root", "//invalid.invalid/sharpdeps");
        Assert.Equal(5, network.Exit);
        Assert.Equal("ROOT_INVALID", Code(network.Json));
        var duplicate = await Run("sync", "--check", "--root", fixture.Root, "--root", fixture.Root);
        Assert.Equal(2, duplicate.Exit);
        Assert.Equal("ARGUMENT_DUPLICATE", Code(duplicate.Json));
        var badBudget = await Run("search", "--root", fixture.Root, "--term", "Service", "--max-nodes", "0");
        Assert.Equal(2, badBudget.Exit);
        var outside = await Run("sync", "--check", "--root", fixture.Root, "--index", "../outside.sqlite");
        Assert.Equal(5, outside.Exit);
        Assert.Equal("PATH_OUTSIDE_ROOT", Code(outside.Json));
        var invalidWatchTarget = await Run("watch", "--root", fixture.Root, "--trusted", "--target", "absent.csproj");
        Assert.Equal("TARGET_INVALID", Code(invalidWatchTarget.Json));
        Assert.False(Directory.Exists(Path.Combine(fixture.Root, ".sharpdeps")));
    }

    [Fact]
    public async Task CancellationAndUnsupportedStateProduceOneJsonWithoutWritingOrLeakingPaths()
    {
        using var fixture = new Fixture();
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        var output = new StringWriter();
        var errors = new StringWriter();
        Assert.Equal(130, await CliApplication.RunAsync(["sync", "--check", "--json", "--root", fixture.Root], output, errors, cancelled.Token));
        Assert.Equal("CANCELLED", Code(output.ToString()));
        Assert.Empty(errors.ToString());
        File.WriteAllText(Path.Combine(fixture.Root, ".sharpdeps/workspace.json"), "{\"schemaVersion\":99}");
        var invalid = await Run("sync", "--check", "--root", fixture.Root);
        Assert.Equal(6, invalid.Exit);
        Assert.Equal("WORKSPACE_STATE_INVALID", Code(invalid.Json));
        Assert.DoesNotContain(fixture.Root, invalid.Json, StringComparison.Ordinal);
        using var document = JsonDocument.Parse(invalid.Json);
        Assert.Single(document.RootElement.GetProperty("errors").EnumerateArray());
        File.WriteAllText(Path.Combine(fixture.Root, "App.csproj"), "<Project/>");
        var state = Path.Combine(fixture.Root, ".sharpdeps/workspace.json");
        Assert.Equal("WORKSPACE_STATE_INVALID", Code((await Run("sync", "--trusted", "--root", fixture.Root)).Json));
        File.Delete(state);
        Assert.Equal("WORKSPACE_STATE_MISSING", Code((await Run("sync", "--trusted", "--root", fixture.Root)).Json));
        Assert.False(File.Exists(state));
        File.WriteAllText(state, JsonSerializer.Serialize(new { schemaVersion = 1, workspaceUuid = Guid.NewGuid(),
            cursorKey = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)) }));
        Assert.Equal("INDEX_WORKSPACE_MISMATCH", Code((await Run("sync", "--trusted", "--root", fixture.Root)).Json));
        Assert.False(File.Exists(CoordinatorProtocol.MetadataPath(fixture.IndexPath)));
        using var latest = IndexReader.Open(fixture.IndexPath, fixture.Uuid, TestContext.Current.CancellationToken);
        Assert.Equal(1, latest.Generation);
    }

    [Fact]
    public async Task HelpAndDoctorAreMachineReadableAndReportSdkCapabilities()
    {
        var help = await Run("help");
        Assert.Equal(0, help.Exit);
        Assert.Empty(help.Progress);
        using var helpDoc = JsonDocument.Parse(help.Json);
        Assert.Contains("sharpdeps sync", helpDoc.RootElement.GetProperty("usage").GetString());
        var doctor = await Run("doctor");
        Assert.Equal(0, doctor.Exit);
        using var info = JsonDocument.Parse(doctor.Json);
        var result = info.RootElement.GetProperty("result");
        Assert.Equal("found",result.GetProperty("sdkProbe").GetString());
        Assert.Empty(result.GetProperty("missingRoslyn").EnumerateArray());
        Assert.Equal(JsonValueKind.Array,result.GetProperty("actions").ValueKind);
    }

    [Fact]
    public async Task DoctorDistinguishesRetiredCoordinatorsFromMissingAndReusedProcesses()
    {
        using var fixture = new Fixture();
        CoordinatorOwner record;
        await using (var owner = new CliCoordinator(IndexWriter.Open(fixture.Root, fixture.IndexPath, fixture.Uuid, true)))
        {
            record = owner.Owner;
            var active = await DoctorAsync();
            Assert.Equal("active", active.GetProperty("ownerHealth").GetString());
            Assert.Equal(Environment.ProcessId, active.GetProperty("ownerPid").GetInt32());
            Assert.Equal("fresh", active.GetProperty("freshness").GetString());
        }
        File.AppendAllText(Path.Combine(fixture.Root, "Service.cs"), " ");
        var retired = await DoctorAsync();
        Assert.Equal("released", retired.GetProperty("ownerHealth").GetString());
        Assert.Equal("stale", retired.GetProperty("freshness").GetString());
        Assert.False(retired.TryGetProperty("ownerPid", out _));
        Assert.False(retired.TryGetProperty("issue", out _));
        var history = CoordinatorProtocol.MetadataPath(fixture.IndexPath) + ".released";
        Assert.Equal(record, CoordinatorProtocol.Decode<CoordinatorOwner>(File.ReadAllBytes(history)));

        CoordinatorProtocol.Publish(record);
        Assert.Equal("unlocked", (await DoctorAsync()).GetProperty("ownerHealth").GetString());
        CoordinatorProtocol.Publish(record with { ProcessId = int.MaxValue });
        var crashed = await DoctorAsync();
        Assert.Equal("missing-process", crashed.GetProperty("ownerHealth").GetString());
        Assert.Equal("COORDINATOR_OWNER_STALE", crashed.GetProperty("issue").GetString());
        CoordinatorProtocol.Publish(record with { ProcessStartUtc = DateTime.UnixEpoch.ToString("O") });
        var reused = await DoctorAsync();
        Assert.Equal("pid-reused", reused.GetProperty("ownerHealth").GetString());
        Assert.False(reused.TryGetProperty("ownerPid", out _));
        Assert.Equal("COORDINATOR_OWNER_STALE", reused.GetProperty("issue").GetString());

        async Task<JsonElement> DoctorAsync()
        {
            var reply = await Run("doctor", "--root", fixture.Root);
            Assert.Equal(0, reply.Exit);
            using var json = JsonDocument.Parse(reply.Json);
            return json.RootElement.GetProperty("result").Clone();
        }
    }

    [Fact]
    public async Task ActualIpcCoalescesPendingClientsAndCancellingOneCannotCancelSharedPublication()
    {
        using var fixture = new Fixture();
        File.WriteAllText(Path.Combine(fixture.Root, "App.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk\" />");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var firstBuild = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseBuild = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondBuild = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSecond = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var admitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var builds = 0;
        var publications = 0;
        var discarded = 0;
        var adopted = 0;
        var remoteAdmissions = 0;
        using var pinned = IndexReader.Open(fixture.IndexPath, fixture.Uuid);
        var original = pinned.Snapshot();
        using var writer = IndexWriter.Open(fixture.Root, fixture.IndexPath, fixture.Uuid, true);
        await using var owner = new CliCoordinator(writer, async (_, token) =>
        {
            var count = Interlocked.Increment(ref builds);
            if (count == 1)
            {
                firstBuild.TrySetResult();
                await releaseBuild.Task.WaitAsync(token);
            }
            else
            {
                secondBuild.TrySetResult();
                await releaseSecond.Task.WaitAsync(token);
            }
            using var latest = IndexReader.Open(fixture.IndexPath, fixture.Uuid);
            var previous = latest.Snapshot();
            return new(previous with
            {
                Graph = previous.Graph with
                {
                    Generation = previous.Graph.Generation + 1,
                    SnapshotId = Guid.NewGuid().ToString("N")
                }
            }, () => Interlocked.Increment(ref publications))
            {
                AdoptCommittedState = () => Interlocked.Increment(ref adopted),
                DiscardPreparedState = () => Interlocked.Increment(ref discarded)
            };
        });
        owner.RequestAccepted = id =>
        {
            if ((id is "cancel-client" or "surviving-client") && Interlocked.Increment(ref remoteAdmissions) == 2)
                admitted.TrySetResult();
        };
        var arguments = new[] { "sync", "--json", "--root", fixture.Root, "--index", fixture.IndexPath, "--trusted", "--target", "App.csproj" };
        var update = CoordinatorUpdate.Parse(CliArguments.Parse(arguments), fixture.Root, fixture.IndexPath, fixture.Uuid);
        var initial = owner.UpdateAsync(update, "initial", deadline.Token);
        await firstBuild.Task.WaitAsync(deadline.Token);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        var canceledClient = CoordinatorProtocol.TrySendAsync(owner.Owner, Request("cancel-client"), cancel.Token);
        var survivingClient = CoordinatorProtocol.TrySendAsync(owner.Owner, Request("surviving-client"), deadline.Token);
        await admitted.Task.WaitAsync(deadline.Token);
        Assert.Equal(2, owner.Status("status").DesiredRevision);
        releaseBuild.TrySetResult();
        await secondBuild.Task.WaitAsync(deadline.Token);
        Assert.Equal("INDEX_BUSY", Assert.Throws<IndexStoreException>(() =>
            IndexWriter.Open(fixture.Root, fixture.IndexPath, fixture.Uuid, true)).Code);
        var nextClient = owner.UpdateAsync(update, "latest", deadline.Token);
        var shortOwner = FinishShortOwnerAsync();
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await canceledClient);
        releaseSecond.TrySetResult();
        var survivor = Assert.IsType<CoordinatorReply>(await survivingClient);
        Assert.Null(survivor.ErrorCode);
        Assert.Equal(original.Graph.Generation + 1, survivor.Result!.Generation);
        Assert.Equal(survivor.Result.Generation, (await shortOwner).Result!.Generation);
        Assert.Equal(survivor.Result.Generation, (await nextClient).Result!.Generation);
        Assert.Equal(3, builds);
        Assert.Equal(1, publications);
        Assert.Equal(1, Volatile.Read(ref adopted));
        Assert.Equal(3, Volatile.Read(ref discarded));
        Assert.Equal(original.Graph.Generation, pinned.Snapshot().Graph.Generation);
        Assert.Contains(pinned.Search("Service"), hit => hit.NodeId == fixture.Symbol("Service"));
        using var current = IndexReader.Open(fixture.IndexPath, fixture.Uuid);
        Assert.Equal(survivor.Result.Generation, current.Snapshot().Graph.Generation);
        Assert.Contains(current.Search("Service"), hit => hit.NodeId == fixture.Symbol("Service"));
        CoordinatorRequest Request(string id) => new(CoordinatorProtocol.Version, owner.Owner.Instance, fixture.Uuid,
            id, "update", fixture.Root, fixture.IndexPath, true, arguments);

        async Task<CoordinatorReply> FinishShortOwnerAsync()
        {
            var reply = await initial;
            await owner.DrainAsync();
            await owner.DisposeAsync();
            return reply;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ActualCliDeadlineAndCallerCancellationDoNotCancelSharedOwner(bool cancelCaller)
    {
        using var fixture = new Fixture();
        File.WriteAllText(Path.Combine(fixture.Root, "App.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk\" />");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        var building = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var admitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var writer = IndexWriter.Open(fixture.Root, fixture.IndexPath, fixture.Uuid, true);
        await using var owner = new CliCoordinator(writer, async (_, token) =>
        {
            building.TrySetResult(token);
            await release.Task.WaitAsync(token);
            using var current = IndexReader.Open(fixture.IndexPath, fixture.Uuid);
            var previous = current.Snapshot();
            return new(previous with
            {
                Graph = previous.Graph with
                {
                    Generation = previous.Graph.Generation + 1,
                    SnapshotId = Guid.NewGuid().ToString("N")
                }
            }, () => { });
        });
        owner.RequestAccepted = id =>
        {
            if (id == "deadline-survivor")
                admitted.TrySetResult();
        };
        var arguments = new[] { "sync", "--json", "--root", fixture.Root, "--index", fixture.IndexPath,
            "--trusted", "--target", "App.csproj" };
        var output = new StringWriter();
        var expired = CliApplication.RunAsync([.. arguments, "--request-id", "deadline-client", "--timeout-seconds",
            cancelCaller ? "3600" : "1"], output, TextWriter.Null, caller.Token);
        var sharedToken = await building.Task.WaitAsync(deadline.Token);
        var survivor = Run([.. arguments, "--request-id", "deadline-survivor", "--timeout-seconds", "1800"]);
        await admitted.Task.WaitAsync(deadline.Token);
        if (cancelCaller)
            caller.Cancel();
        Assert.Equal(cancelCaller ? 130 : 4, await expired.WaitAsync(deadline.Token));
        Assert.Equal(cancelCaller ? "CANCELLED" : "TIMEOUT", Code(output.ToString()));
        Assert.False(sharedToken.IsCancellationRequested);
        Assert.False(survivor.IsCompleted);
        Assert.Equal("INDEX_BUSY", Assert.Throws<IndexStoreException>(() =>
            IndexWriter.Open(fixture.Root, fixture.IndexPath, fixture.Uuid, true)).Code);
        release.TrySetResult();
        var completed = await survivor.WaitAsync(deadline.Token);
        Assert.Equal(0, completed.Exit);
        using var reply = JsonDocument.Parse(completed.Json);
        Assert.Equal(2, reply.RootElement.GetProperty("epoch").GetInt64());
        Assert.False(sharedToken.IsCancellationRequested);
        await owner.DrainAsync().WaitAsync(deadline.Token);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "Integration")]
    public async Task ActualCliShortOwnerDrainsSharedPublicationAfterItsDeadlineOrCallerCancellation(bool cancelCaller)
    {
        using var fixture = new Fixture();
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        using var survivorCancellation = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        var mutexName = "sharpdeps-drain-" + Guid.NewGuid().ToString("N");
        var acquired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // Named mutex ownership must stay on this dedicated thread across the asynchronous test.
        var held = Task.Factory.StartNew(() =>
        {
            using var mutex = new Mutex(true, mutexName, out var created);
            try
            {
                Assert.True(created);
                acquired.TrySetResult();
                release.Task.GetAwaiter().GetResult();
            }
            finally
            {
                if (created)
                    mutex.ReleaseMutex();
            }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        using var progress = new OwnerStartGateWriter();
        Task<int>? shortOwner = null;
        Task<int>? survivor = null;
        try
        {
            await acquired.Task.WaitAsync(deadline.Token);
            PinRegisteredSdk(fixture.Root);
            var target = Path.Combine(fixture.Root, "App.csproj");
            File.WriteAllText(target, $$"""
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net11.0</TargetFramework>
                    <EnableNETAnalyzers>false</EnableNETAnalyzers>
                  </PropertyGroup>
                  <UsingTask TaskName="HoldSharedPublication" TaskFactory="RoslynCodeTaskFactory"
                             AssemblyFile="$(MSBuildToolsPath)/Microsoft.Build.Tasks.Core.dll">
                    <ParameterGroup>
                      <MutexName ParameterType="System.String" Required="true" />
                      <ReadyFile ParameterType="System.String" Required="true" />
                    </ParameterGroup>
                    <Task>
                      <Code Type="Fragment" Language="cs"><![CDATA[
                        using (var mutex = new System.Threading.Mutex(false, MutexName))
                        {
                            System.IO.File.WriteAllText(ReadyFile, "waiting");
                            if (!mutex.WaitOne(System.TimeSpan.FromSeconds(90)))
                                throw new System.TimeoutException("Shared publication gate was not released.");
                            mutex.ReleaseMutex();
                        }
                      ]]></Code>
                    </Task>
                  </UsingTask>
                  <Target Name="HoldSharedPublicationBeforeCompile" BeforeTargets="CoreCompile"
                          Condition="'$(DesignTimeBuild)' == 'true'">
                    <HoldSharedPublication MutexName="{{mutexName}}"
                        ReadyFile="$(MSBuildProjectDirectory)/.sharpdeps/drain.ready" />
                  </Target>
                </Project>
                """);
            var config = Path.Combine(fixture.Root, "restore.config");
            File.WriteAllText(config, "<configuration><packageSources><clear /></packageSources></configuration>");
            await OracleProcess.ExecuteAsync(fixture.Root, ["restore", target, "--configfile", config, "--verbosity", "quiet"],
                deadline.Token, packageRoot: Path.Combine(fixture.Root, "packages"));
            using var pinned = IndexReader.Open(fixture.IndexPath, fixture.Uuid);
            var original = pinned.Snapshot();
            Assert.Null(CoordinatorProtocol.Discover(fixture.Root, fixture.IndexPath, fixture.Uuid));
            var arguments = new[] { "sync", "--json", "--root", fixture.Root, "--index", fixture.IndexPath,
                "--trusted", "--target", target };
            var output = new StringWriter();
            shortOwner = CliApplication.RunAsync([.. arguments, "--request-id", "short-owner", "--timeout-seconds",
                cancelCaller ? "3600" : "30"], output, progress, caller.Token);
            await progress.Started.Task.WaitAsync(deadline.Token);
            var owner = Assert.IsType<CoordinatorOwner>(CoordinatorProtocol.Discover(fixture.Root, fixture.IndexPath, fixture.Uuid));
            Assert.Equal(Environment.ProcessId, owner.ProcessId);
            var survivorOutput = new StringWriter();
            survivor = CliApplication.RunAsync([.. arguments, "--request-id", "drain-survivor", "--timeout-seconds", "1800"],
                survivorOutput, TextWriter.Null, survivorCancellation.Token);
            CoordinatorReply status;
            // Admit the survivor before cold SDK/workspace startup can consume the owner's deadline.
            do
            {
                status = Assert.IsType<CoordinatorReply>(await StatusAsync(deadline.Token));
                if (status.DesiredRevision != 1 || status.State != "updating")
                    await Task.Delay(20, deadline.Token);
            } while (status.DesiredRevision != 1 || status.State != "updating");
            progress.Resume.TrySetResult();
            do
            {
                status = Assert.IsType<CoordinatorReply>(await StatusAsync(deadline.Token));
                if (status.DesiredRevision < 2)
                    await Task.Delay(20, deadline.Token);
            } while (status.DesiredRevision < 2);
            while (!File.Exists(Path.Combine(fixture.Root, ".sharpdeps", "drain.ready")))
            {
                Assert.False(shortOwner.IsCompleted, output.ToString());
                Assert.False(survivor.IsCompleted, survivorOutput.ToString());
                await Task.Delay(20, deadline.Token);
            }
            Assert.False(shortOwner.IsCompleted);
            Assert.Equal(owner.Instance, status.Instance);
            Assert.Equal(0, status.Revision);
            Assert.Equal(2, status.DesiredRevision);
            Assert.Equal("updating", status.State);
            Assert.Null(status.ErrorCode);
            if (cancelCaller)
                caller.Cancel();
            // Observe status admission, not socket connectivity: Unix shares a listener across admitted sessions.
            while (true)
            {
                using var probeDeadline = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
                probeDeadline.CancelAfter(TimeSpan.FromSeconds(2));
                try
                {
                    var probe = await StatusAsync(probeDeadline.Token);
                    if (probe is null)
                    {
                        break;
                    }
                    Assert.Equal(owner.Instance, probe.Instance);
                    Assert.Equal(0, probe.Revision);
                    Assert.Equal(2, probe.DesiredRevision);
                    Assert.Equal("updating", probe.State);
                    Assert.Null(probe.ErrorCode);
                }
                catch (OperationCanceledException) when (probeDeadline.IsCancellationRequested && !deadline.IsCancellationRequested)
                {
                    break;
                }
                catch (CliFailure failure) when (failure.Code == "COORDINATOR_RESULT_UNKNOWN")
                {
                    // A connection raced admission shutdown; retry without treating transport failure as proof.
                }
                await Task.Delay(20, deadline.Token);
            }
            Assert.False(shortOwner.IsCompleted);
            Assert.False(survivor.IsCompleted);
            Assert.Empty(output.ToString());
            Assert.Contains("extraction started", progress.ToString(), StringComparison.Ordinal);
            Assert.Equal(owner.Instance, CoordinatorProtocol.Discover(fixture.Root, fixture.IndexPath, fixture.Uuid)!.Instance);
            Assert.Equal("INDEX_BUSY", Assert.Throws<IndexStoreException>(() =>
                IndexWriter.Open(fixture.Root, fixture.IndexPath, fixture.Uuid, true)).Code);
            using (var unchanged = IndexReader.Open(fixture.IndexPath, fixture.Uuid))
                Assert.Equal(original.Graph.SnapshotId, unchanged.Snapshot().Graph.SnapshotId);
            release.TrySetResult();
            await held.WaitAsync(deadline.Token);
            var survivorExit = await survivor.WaitAsync(deadline.Token);
            Assert.True(survivorExit == 0, $"Exit={survivorExit}; {survivorOutput}");
            Assert.Equal(cancelCaller ? 130 : 4, await shortOwner.WaitAsync(deadline.Token));
            Assert.Equal(cancelCaller ? "CANCELLED" : "TIMEOUT", Code(output.ToString()));
            using var reply = JsonDocument.Parse(survivorOutput.ToString());
            var result = reply.RootElement;
            Assert.Equal(original.Graph.Generation + 1, result.GetProperty("epoch").GetInt64());
            using var current = IndexReader.Open(fixture.IndexPath, fixture.Uuid);
            var published = current.Snapshot().Graph;
            Assert.Equal(original.Graph.Generation + 1, published.Generation);
            var service = Assert.Single(published.Nodes, node => node.Kind == HarnessNodeKind.Type && node.Name == "Service");
            Assert.Equal(HarnessIdentity.LogicalSymbolId(fixture.Uuid,
                HarnessIdentity.ProjectId(fixture.Uuid, "App.csproj"), "type", "doc:T:Service"), service.Id);
            Assert.Contains(current.Search("Service"), hit => hit.NodeId == service.Id);
            Assert.Equal(original.Graph.SnapshotId, pinned.Snapshot().Graph.SnapshotId);
            Assert.Contains(pinned.Search("Service"), hit => hit.NodeId == fixture.Symbol("Service"));
            Assert.Null(CoordinatorProtocol.Discover(fixture.Root, fixture.IndexPath, fixture.Uuid));
            Assert.True(CoordinatorProtocol.Released(fixture.Root, fixture.IndexPath, fixture.Uuid));
            Assert.Null(await StatusAsync(deadline.Token));
            using var available = IndexWriter.Open(fixture.Root, fixture.IndexPath, fixture.Uuid, true);
            Assert.Equal(fixture.Uuid, available.WorkspaceUuid);
            Task<CoordinatorReply?> StatusAsync(CancellationToken token) => CoordinatorProtocol.TrySendAsync(owner, new(CoordinatorProtocol.Version,
                owner.Instance, fixture.Uuid, "drain-status", "status", fixture.Root, fixture.IndexPath, false, []), token);
        }
        finally
        {
            progress.Resume.TrySetResult();
            release.TrySetResult();
            caller.Cancel();
            survivorCancellation.Cancel();
            await Task.WhenAll(new Task?[] { held, shortOwner, survivor }.OfType<Task>()).WaitAsync(TimeSpan.FromMinutes(2));
        }
    }

    [Fact]
    public async Task PreparedStateIsDiscardedOnRollbackAndAdoptionFailureCannotUndoCommit()
    {
        using var fixture = new Fixture();
        File.WriteAllText(Path.Combine(fixture.Root, "App.csproj"), "<Project />");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var pinned = IndexReader.Open(fixture.IndexPath, fixture.Uuid);
        var original = pinned.Snapshot();
        using var writer = IndexWriter.Open(fixture.Root, fixture.IndexPath, fixture.Uuid, true);
        var reject = true;
        var adopted = 0;
        var discarded = 0;
        await using var owner = new CliCoordinator(writer, (_, _) => Task.FromResult(new CliIndexBuild(
            original with
            {
                Graph = original.Graph with
                {
                    Generation = original.Graph.Generation + 1,
                    SnapshotId = Guid.NewGuid().ToString("N")
                }
            },
            () =>
            {
                if (reject)
                    throw new CliFailure("TEST_PUBLICATION_REJECTED", 3);
            })
        {
            AdoptCommittedState = () =>
            {
                Interlocked.Increment(ref adopted);
                throw new InvalidOperationException("Optional state adoption failed.");
            },
            DiscardPreparedState = () =>
            {
                Interlocked.Increment(ref discarded);
                throw new InvalidOperationException("Optional state cleanup failed.");
            }
        }));
        var update = CoordinatorUpdate.Parse(CliArguments.Parse(["sync", "--root", fixture.Root,
            "--trusted", "--target", "App.csproj"]), fixture.Root, fixture.IndexPath, fixture.Uuid);
        var failed = await owner.UpdateAsync(update, "reject-prepared", deadline.Token);
        Assert.Equal("TEST_PUBLICATION_REJECTED", failed.ErrorCode);
        await WaitUntilAsync(() => Volatile.Read(ref discarded) == 1, deadline.Token);
        Assert.Equal(0, Volatile.Read(ref adopted));
        using (var unchanged = IndexReader.Open(fixture.IndexPath, fixture.Uuid))
            Assert.Equal(original.Graph.Generation, unchanged.Snapshot().Graph.Generation);
        reject = false;
        var committed = await owner.UpdateAsync(update, "commit-despite-cache", deadline.Token);
        Assert.Null(committed.ErrorCode);
        Assert.Equal(original.Graph.Generation + 1, committed.Result!.Generation);
        await WaitUntilAsync(() => Volatile.Read(ref discarded) == 2, deadline.Token);
        Assert.Equal(1, Volatile.Read(ref adopted));
        using var current = IndexReader.Open(fixture.IndexPath, fixture.Uuid);
        Assert.Equal(committed.Result.SnapshotId, current.Snapshot().Graph.SnapshotId);
        Assert.Equal(original.Graph.Generation, pinned.Snapshot().Graph.Generation);
        Assert.Equal(pinned.Search("Service").Select(h => h.NodeId), current.Search("Service").Select(h => h.NodeId));
    }

    [Fact]
    public async Task IpcRejectsUnsupportedRequestsAndExclusiveIndexCannotJoinItsOwner()
    {
        using var fixture = new Fixture();
        File.WriteAllText(Path.Combine(fixture.Root, "App.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk\" />");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var writer = IndexWriter.Open(fixture.Root, fixture.IndexPath, fixture.Uuid, true);
        await using var owner = new CliCoordinator(writer, (_, _) => throw new InvalidOperationException("Must not extract"));
        foreach (var operation in new[] { "update", "refresh" })
        {
            var denied = await CoordinatorProtocol.TrySendAsync(owner.Owner, new(CoordinatorProtocol.Version, owner.Owner.Instance,
                fixture.Uuid, "denied", operation, fixture.Root, fixture.IndexPath, false, []), deadline.Token);
            Assert.Equal("WORKSPACE_UNTRUSTED", denied!.ErrorCode);
        }
        var inactive = await CoordinatorProtocol.TrySendAsync(owner.Owner, new(CoordinatorProtocol.Version, owner.Owner.Instance,
            fixture.Uuid, "docs", "refresh", fixture.Root, fixture.IndexPath, true, []), deadline.Token);
        Assert.Equal("INDEX_BUSY", inactive!.ErrorCode);
        var mismatch = await CoordinatorProtocol.TrySendAsync(owner.Owner, new(99, owner.Owner.Instance,
            fixture.Uuid, "mismatch", "status", fixture.Root, fixture.IndexPath, false, []), deadline.Token);
        Assert.Equal("COORDINATOR_PROTOCOL_MISMATCH", mismatch!.ErrorCode);
        foreach (var command in new[] { "sync" })
        {
            var arguments = new[] { command, "--root", fixture.Root, "--index", fixture.IndexPath,
                "--trusted", "--target", "App.csproj", "--timeout-seconds", "0" };
            var remote = await CoordinatorProtocol.TrySendAsync(owner.Owner, new(CoordinatorProtocol.Version,
                owner.Owner.Instance, fixture.Uuid, "exclusive", "update", fixture.Root, fixture.IndexPath, true,
                arguments), deadline.Token);
            Assert.Equal("ARGUMENT_UNSUPPORTED", remote!.ErrorCode);
            var exclusive = await Run(arguments);
            Assert.Equal(6, exclusive.Exit);
            Assert.Equal("INDEX_BUSY", Code(exclusive.Json));
        }
        Assert.Equal(0, owner.Status("status").DesiredRevision);
        Assert.Equal("INDEX_BUSY", Assert.Throws<IndexStoreException>(() =>
            IndexWriter.Open(fixture.Root, fixture.IndexPath, fixture.Uuid, true)).Code);
        Assert.Throws<CliFailure>(() => CoordinatorProtocol.Decode<CoordinatorRequest>(
            Encoding.UTF8.GetBytes("{\"protocol\":1,\"protocol\":99}")));
        Assert.Throws<CliFailure>(() => CoordinatorProtocol.Decode<CoordinatorReply>(
            """{"result":{"files":2,"f\u0069les":1}}"""u8.ToArray()));
        Assert.Throws<CliFailure>(() => CoordinatorProtocol.Decode<CoordinatorRequest>([0xff, 0xfe]));
        using var tooLarge = new MemoryStream([0xff, 0xff, 0xff, 0x7f]);
        await Assert.ThrowsAsync<CliFailure>(() => CoordinatorProtocol.ReadAsync<CoordinatorRequest>(tooLarge, deadline.Token));
        Assert.Equal(owner.Owner, CoordinatorProtocol.Discover(fixture.Root, fixture.IndexPath, fixture.Uuid));
        var descriptor = CoordinatorProtocol.MetadataPath(fixture.IndexPath);
        var valid = File.ReadAllText(descriptor);
        foreach (var (malformed, diagnostic) in new[]
        {
            ("{\"protocol\":1," + valid[1..], "COORDINATOR_FRAME_INVALID"),
            ("{\"unexpected\":1," + valid[1..], "COORDINATOR_FRAME_INVALID"),
            ("""{"protocol":"1"}""", "COORDINATOR_FRAME_INVALID"),
            (valid.Replace(owner.Owner.ProcessStartUtc, "2026-02-30T08:00:00.0000000Z"), "COORDINATOR_OWNER_INVALID"),
            ("""{"protocol":1}""", "COORDINATOR_OWNER_INVALID"),
            ("{}", "COORDINATOR_PROTOCOL_MISMATCH")
        })
        {
            File.WriteAllText(descriptor, malformed);
            Assert.Equal(diagnostic, Assert.Throws<CliFailure>(() =>
                CoordinatorProtocol.Discover(fixture.Root, fixture.IndexPath, fixture.Uuid)).Code);
        }
        using var reader = IndexReader.Open(fixture.IndexPath, fixture.Uuid);
        Assert.Equal(1, reader.Snapshot().Graph.Generation);
    }

    [Fact]
    public void SdkUnavailableAtPublicationRequiresOwnerRestartAndKeepsSavedGeneration()
    {
        using var fixture = new Fixture();
        var sdk = CliSdkSelection.Capture(fixture.Root);
        using var pinned = IndexReader.Open(fixture.IndexPath, fixture.Uuid);
        var previous = pinned.Snapshot();
        var next = previous with { Graph = previous.Graph with { Generation = previous.Graph.Generation + 1,
            SnapshotId = Guid.NewGuid().ToString("N") } };
        using var writer = IndexWriter.Open(fixture.Root, fixture.IndexPath, fixture.Uuid, true);
        var buildGuardCalled = false;
        var guard = CoordinatorExecutor.PublicationGuard(sdk, fixture.Root, () => buildGuardCalled = true);
        // Change SDK selection after staging, before the real transaction's publication callback.
        File.WriteAllText(Path.Combine(fixture.Root, "global.json"),
            "{\"sdk\":{\"version\":\"99.0.999\",\"rollForward\":\"disable\"}}");
        Assert.Equal("CLI_SDK_UNAVAILABLE", Assert.Throws<CliFailure>(() => CliSdkSelection.Capture(fixture.Root)).Code);
        var failure = Assert.Throws<CliFailure>(() => writer.WriteFull(next, TestContext.Current.CancellationToken, guard));
        Assert.Equal("COORDINATOR_SDK_RESTART_REQUIRED", failure.Code);
        Assert.Equal(6, failure.ExitCode);
        Assert.False(buildGuardCalled);
        Assert.Equal(previous.Graph.Generation, pinned.Snapshot().Graph.Generation);
        using var current = IndexReader.Open(fixture.IndexPath, fixture.Uuid);
        Assert.Equal(previous.Graph.Generation, current.Snapshot().Graph.Generation);
        Assert.Equal(previous.Graph.SnapshotId, current.Snapshot().Graph.SnapshotId);
        Assert.Equal(previous.Graph.Nodes.Select(node => node.Id), current.Snapshot().Graph.Nodes.Select(node => node.Id));
        Assert.Equal(pinned.Search("Service").Select(hit => hit.NodeId), current.Search("Service").Select(hit => hit.NodeId));
    }

    [Fact]
    public async Task ConnectionBudgetDoesNotStopOwnerOrCancelExistingSessions()
    {
        using var fixture = new Fixture();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var writer = IndexWriter.Open(fixture.Root, fixture.IndexPath, fixture.Uuid, true);
        await using var owner = new CliCoordinator(writer, (_, _) => throw new InvalidOperationException("Must not extract"));
        var connections = new List<NamedPipeClientStream>();
        try
        {
            for (var i = 0; i < 32; i++)
            {
                var pipe = new NamedPipeClientStream(".", owner.Owner.Endpoint, PipeDirection.InOut,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                connections.Add(pipe);
                await pipe.ConnectAsync(1000, deadline.Token);
            }
            var request = new CoordinatorRequest(CoordinatorProtocol.Version, owner.Owner.Instance, fixture.Uuid,
                "within-cap", "status", fixture.Root, fixture.IndexPath, false, []);
            await CoordinatorProtocol.WriteAsync(connections[0], request, deadline.Token);
            var reply = await CoordinatorProtocol.ReadAsync<CoordinatorReply>(connections[0], deadline.Token);
            Assert.Equal("idle", reply.State);
            Assert.Null(reply.ErrorCode);
            Assert.False(owner.Stopped.IsCompleted);
            Assert.Equal("INDEX_BUSY", Assert.Throws<IndexStoreException>(() =>
                IndexWriter.Open(fixture.Root, fixture.IndexPath, fixture.Uuid, true)).Code);
        }
        finally { foreach (var connection in connections) connection.Dispose(); }
    }

    [Fact]
    public async Task WatchReconcilesAfterAnExplicitSyncSupersedesItsScan()
    {
        using var fixture = new Fixture();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        var token = deadline.Token;
        File.WriteAllText(Path.Combine(fixture.Root, "App.csproj"), "<Project />");
        var update = CoordinatorUpdate.Parse(CliArguments.Parse(["sync", "--trusted", "--target", "App.csproj"]),
            fixture.Root, fixture.IndexPath, fixture.Uuid);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reconciled = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var writer = IndexWriter.Open(fixture.Root, fixture.IndexPath, fixture.Uuid, true);
        await using var owner = new CliCoordinator(writer, async (request, ct) =>
        {
            using var reader = IndexReader.Open(fixture.IndexPath, fixture.Uuid, ct);
            var saved = reader.Snapshot(ct);
            if (request.Options.Plan is { } plan)
            {
                if (started.TrySetResult()) await release.Task.WaitAsync(ct);
                return new(saved, () => reconciled.TrySetResult(plan.Generation)) { SyncMode = "noop" };
            }
            return new(saved with { Graph = saved.Graph with
                { Generation = reader.Generation + 1, SnapshotId = Guid.NewGuid().ToString("N") } }, () => { });
        });
        owner.StartWatch(update, TimeSpan.FromHours(1), nativeNotifications: false);
        await started.Task.WaitAsync(token);
        using var doctor = JsonDocument.Parse((await Run("doctor", "--root", fixture.Root)).Json);
        Assert.Equal(Environment.ProcessId, doctor.RootElement.GetProperty("result").GetProperty("ownerPid").GetInt32());
        var sync = owner.UpdateAsync(update, "sync", token);
        release.SetResult();
        var reply = await sync;
        Assert.Null(reply.ErrorCode);
        Assert.Equal(reply.Result!.Generation, await reconciled.Task.WaitAsync(token));
        Assert.Null(owner.Status("status").ErrorCode);
    }

    [Fact]
    public async Task NativeWatchKeepsTheLeaseAndRecoversLostNotificationsIncrementally()
    {
        using var fixture = new Fixture();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        File.WriteAllText(Path.Combine(fixture.Root, "App.csproj"), "<Project />");
        var markdown = Path.Combine(fixture.Root, "guide.markdown");
        File.WriteAllText(markdown, "# Before\n");
        File.WriteAllText(Path.Combine(fixture.Root, "view.mdx"), "# Static MDX text\n");
        using var pinned = IndexReader.Open(fixture.IndexPath, fixture.Uuid);
        var original = pinned.Snapshot();
        // A custom index with an input-like suffix must never become a Markdown input or an event loop.
        var customIndex = Path.Combine(fixture.Root, "state", "index.mdx");
        using var writer = IndexWriter.Open(fixture.Root, customIndex, fixture.Uuid, true);
        writer.WriteFull(original, TestContext.Current.CancellationToken);
        var neighbor = customIndex + ".owner.json.notes.md";
        File.WriteAllText(neighbor, "# User source\n");
        Assert.False(CliIndexer.IsIndexOutput(neighbor, customIndex));
        Assert.True(CliIndexer.IsIndexOutput(customIndex + ".owner.json." + Guid.NewGuid().ToString("N") + ".tmp", customIndex));
        var recoveryInput = Path.Combine(fixture.Root, "additional.cs");
        string? recoveredSnapshot = null;
        var incrementalBuilds = 0;
        await using var owner = new CliCoordinator(writer, (update, token) =>
        {
            if (!update.Full) Interlocked.Increment(ref incrementalBuilds);
            using var reader = IndexReader.Open(customIndex, fixture.Uuid);
            var prior = reader.Snapshot();
            var snapshot = prior with { Graph = prior.Graph with {
                Generation = prior.Graph.Generation + 1, SnapshotId = Guid.NewGuid().ToString("N") } };
            if (!update.Full && File.Exists(recoveryInput)
                && File.ReadAllBytes(recoveryInput).SequenceEqual(new byte[] { 1, 0, 2, 0 }))
                Volatile.Write(ref recoveredSnapshot, snapshot.Graph.SnapshotId);
            return Task.FromResult(new CliIndexBuild(snapshot, () => { }));
        });
        var update = CoordinatorUpdate.Parse(CliArguments.Parse(["sync", "--root", fixture.Root, "--index", customIndex,
            "--trusted", "--target", "App.csproj"]), fixture.Root, customIndex, fixture.Uuid);
        // Keep the periodic timer out of the native-event/self-output assertions.
        owner.StartWatch(update, TimeSpan.FromHours(1));
        await WaitUntilAsync(() => owner.Status("initial").Result?.Generation >= 2, deadline.Token);
        Assert.Equal("INDEX_BUSY", Assert.Throws<IndexStoreException>(() =>
            IndexWriter.Open(fixture.Root, customIndex, fixture.Uuid, true)).Code);
        // Probe excluded outputs before editing an input: delayed duplicate save hints are not self-output loops.
        var generation = owner.Status("initial-committed").Result!.Generation;
        var temporary = customIndex + ".owner.json." + Guid.NewGuid().ToString("N") + ".tmp";
        File.WriteAllText(temporary, "{}");
        File.Delete(temporary);
        await Task.Delay(200, deadline.Token);
        Assert.Equal(generation, owner.Status("no-self-loop").Result!.Generation);
        // Prove the real native notification path by observing a non-full extraction, rather than timing a sleep.
        var beforeEdit = Volatile.Read(ref incrementalBuilds);
        File.WriteAllText(markdown, "# Native edit\n");
        await WaitUntilAsync(() => Volatile.Read(ref incrementalBuilds) > beforeEdit
            && owner.Status("native").State == "idle", deadline.Token);
        generation = owner.Status("saved").Result!.Generation;
        // Restart only the watch on the same owner/lease, then observe a subsequent periodic extraction.
        await owner.StopWatchAsync();
        owner.StartWatch(update, TimeSpan.FromSeconds(1));
        await WaitUntilAsync(() => owner.Status("resync-started").Result?.Generation > generation
            && owner.Status("resync-started").State == "idle", deadline.Token);
        owner.Watch!.SetNotificationsEnabled(false);
        File.WriteAllBytes(recoveryInput, [1, 0, 2, 0]);
        IndexReader? recoveredReader = null;
        await WaitUntilAsync(() =>
        {
            var expected = Volatile.Read(ref recoveredSnapshot);
            if (expected is null || owner.Status("periodic").Result?.SnapshotId != expected) return false;
            var committed = IndexReader.Open(customIndex, fixture.Uuid);
            if (committed.Snapshot().Graph.SnapshotId != expected) { committed.Dispose(); return false; }
            recoveredReader = committed;
            return true;
        }, deadline.Token);
        using var current = recoveredReader!;
        Assert.Equal(original.Graph.Nodes.Select(node => node.Id), current.Snapshot().Graph.Nodes.Select(node => node.Id));
        Assert.Equal(pinned.Search("Service").Select(hit => hit.NodeId), current.Search("Service").Select(hit => hit.NodeId));
        Assert.Equal(1, pinned.Snapshot().Graph.Generation);
        await owner.StopWatchAsync();
        using var stoppedReader = IndexReader.Open(customIndex, fixture.Uuid);
        var stoppedGeneration = stoppedReader.Snapshot().Graph.Generation;
        File.WriteAllText(markdown, "# After stop\n");
        await Task.Delay(200, deadline.Token);
        using var afterStop = IndexReader.Open(customIndex, fixture.Uuid);
        Assert.Equal(stoppedGeneration, afterStop.Snapshot().Graph.Generation);
        var saved = await Run("sync", "--check", "--root", fixture.Root, "--index", customIndex);
        Assert.Equal(0, saved.Exit);
        Assert.Contains("freshness", saved.Json, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WatchHashGuardRollsBackLostEventAndStoppedStageCannotPublish(bool measured)
    {
        using var fixture = new Fixture();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        File.WriteAllText(Path.Combine(fixture.Root, "App.csproj"), "<Project />");
        var source = Path.Combine(fixture.Root, "Service.cs");
        var originalText = File.ReadAllText(source);
        using var pinned = IndexReader.Open(fixture.IndexPath, fixture.Uuid);
        var original = pinned.Snapshot();
        using var writer = IndexWriter.Open(fixture.Root, fixture.IndexPath, fixture.Uuid, true);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var owner = new CliCoordinator(writer, async (_, token) =>
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(token);
            return new(original with { Graph = original.Graph with { Generation = 2, SnapshotId = "watch-staged" } }, () => { });
        });
        var directory = Path.Combine(fixture.Root, ".sharpdeps", "watch-metrics");
        var update = CoordinatorUpdate.Parse(CliArguments.Parse(["sync", "--root", fixture.Root,
            "--trusted", "--target", "App.csproj"]), fixture.Root, fixture.IndexPath, fixture.Uuid);
        if (measured)
            update = update with { Options = update.Options with { MetricsDirectory = directory } };
        owner.StartWatch(update, TimeSpan.FromSeconds(30), nativeNotifications: false);
        await entered.Task.WaitAsync(deadline.Token);
        Assert.False(owner.Watch!.NativeAvailable);
        File.WriteAllText(source, "public class Changed {}");
        release.TrySetResult();
        await WaitUntilAsync(() => owner.Status("guard").ErrorCode == "SOURCE_CHANGED_SINCE_STAGING", deadline.Token);
        File.WriteAllText(source, originalText);
        using (var unchanged = IndexReader.Open(fixture.IndexPath, fixture.Uuid))
        {
            Assert.Equal(original.Graph.Generation, unchanged.Snapshot().Graph.Generation);
            Assert.Equal(original.Graph.SnapshotId, unchanged.Snapshot().Graph.SnapshotId);
            Assert.Equal(pinned.Search("Service").Select(hit => hit.NodeId), unchanged.Search("Service").Select(hit => hit.NodeId));
        }
        await owner.StopWatchAsync();
        entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        owner.StartWatch(update, TimeSpan.FromSeconds(30), nativeNotifications: false);
        await entered.Task.WaitAsync(deadline.Token);
        Assert.False(owner.Watch!.NativeAvailable);
        await owner.StopWatchAsync(); // cancels only the watch waiter, invalidating its eventual publication
        release.TrySetResult();
        await owner.DrainAsync();
        await owner.DisposeAsync();
        using var reacquired = IndexWriter.Open(fixture.Root, fixture.IndexPath, fixture.Uuid, true);
        using var final = IndexReader.Open(fixture.IndexPath, fixture.Uuid);
        Assert.Equal(original.Graph.Generation, final.Snapshot().Graph.Generation);
        Assert.Equal(original.Graph.Nodes.Select(node => node.Id), final.Snapshot().Graph.Nodes.Select(node => node.Id));
        Assert.Equal(pinned.Search("Service").Select(hit => hit.NodeId), final.Search("Service").Select(hit => hit.NodeId));
        if (measured)
        {
            var records = Directory.GetFiles(directory, "*.jsonl").Select(file => File.ReadAllText(file)).ToArray();
            Assert.All(records, text => Assert.DoesNotContain(fixture.Root, text, StringComparison.Ordinal));
            var cycles = records.Select(text => text.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(line => JsonSerializer.Deserialize<JsonElement>(line).GetProperty("payload")).ToArray())
                .Where(events => events[0].GetProperty("operation").GetString() == "watch-cycle").ToArray();
            Assert.Equal(2, cycles.Length);
            Assert.Contains(cycles, events => events[^1].GetProperty("outcome").GetString() == "failed");
            Assert.Contains(cycles, events => events[^1].GetProperty("outcome").GetString() == "cancelled");
            Assert.All(cycles, events => Assert.Contains(events, value => value.GetProperty("type").GetString() == "phase"
                && value.GetProperty("phase").GetString() == "watch.update-wait"));
            Assert.Contains(cycles.SelectMany(events => events), value => value.GetProperty("type").GetString() == "phase"
                && value.GetProperty("phase").GetString() == "watch.idle-wait");
        }
        else
            Assert.False(Directory.Exists(directory));
        Assert.False(SharpDeps.Analysis.Core.Diagnostics.PhaseMetrics.Enabled);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task GeneratedDomainVariantsSurviveIndexingAndTheStoreRoundTrip()
    {
        var (fixtureRoot, _) = SemanticBaselineFixture();
        var root = Path.Combine(Path.GetTempPath(), "sharpdeps-generated-" + Guid.NewGuid().ToString("N"));
        try
        {
            CopyFixture(fixtureRoot, root);
            PinRegisteredSdk(root);
            var target = Path.Combine(root, "SemanticBaseline.sln");
            using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(5));
            await RestoreAndBuildAsync(root, target, deadline.Token);

            var workspace = Guid.NewGuid();
            var outputDirectory = Path.Combine(root, ".sharpdeps", "generated-test-" + Guid.NewGuid().ToString("N"));
            var indexPath = Path.Combine(outputDirectory, "index.sqlite");
            using var writer = IndexWriter.Open(root, indexPath, workspace, true);
            var snapshot = await CliIndexer.BuildAsync(new(root, target, indexPath, workspace), null, deadline.Token);
            var generated = snapshot.Files.Where(file => file.Kind == IndexFileKinds.GeneratedSource).ToArray();
            Assert.Equal(2, generated.Length);
            Assert.Equal(2, generated.Select(file => file.RelativePath).Distinct(StringComparer.Ordinal).Count());
            Assert.Equal(2, snapshot.StoredGeneratedBodies.Count);
            Assert.All(generated, file =>
            {
                Assert.StartsWith("generated/Domain", file.RelativePath);
                Assert.False(Path.IsPathRooted(file.RelativePath));
                var body = Assert.Single(snapshot.StoredGeneratedBodies, body => body.SourceId == file.SourceId);
                Assert.Contains("class OrderFactory", body.Body, StringComparison.Ordinal);
            });

            writer.WriteFull(snapshot, deadline.Token);
            using var reader = IndexReader.Open(indexPath, workspace);
            var saved = reader.Snapshot();
            Assert.Equal(generated.OrderBy(file => file.SourceId, StringComparer.Ordinal),
                saved.Files.Where(file => file.Kind == IndexFileKinds.GeneratedSource).OrderBy(file => file.SourceId, StringComparer.Ordinal));
            Assert.Equal(snapshot.StoredGeneratedBodies.OrderBy(body => body.SourceId, StringComparer.Ordinal),
                saved.StoredGeneratedBodies.OrderBy(body => body.SourceId, StringComparer.Ordinal));
        }
        finally
        {
            TryDeleteDirectory(root);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task OverBudgetGeneratedDocumentFailsTheIndexAndKeepsThePreviousSnapshot()
    {
        var (fixtureRoot, _) = SemanticBaselineFixture();
        var root = Path.Combine(Path.GetTempPath(), "sharpdeps-overbudget-" + Guid.NewGuid().ToString("N"));
        try
        {
            // Work on a copy: the marker below changes what the generator emits, and
            // no other test may observe that state.
            CopyFixture(fixtureRoot, root);
            PinRegisteredSdk(root);
            var domainProject = Path.Combine(root, "src", "Domain", "Domain.csproj");
            File.WriteAllText(domainProject, File.ReadAllText(domainProject).Replace("</Project>",
                "  <ItemGroup>\n    <AdditionalFiles Include=\"*.overbudget\" />\n  </ItemGroup>\n</Project>",
                StringComparison.Ordinal));
            File.WriteAllText(Path.Combine(root, "src", "Generator", "GeneratedOrderFactory.cs"), OverBudgetGeneratorSource);

            var target = Path.Combine(root, "SemanticBaseline.sln");
            using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(5));
            await RestoreAndBuildAsync(root, target, deadline.Token);

            var workspace = Guid.NewGuid();
            var indexPath = Path.Combine(root, ".sharpdeps", "index.sqlite");
            using var writer = IndexWriter.Open(root, indexPath, workspace, true);
            var options = new CliIndexOptions(root, target, indexPath, workspace);
            var first = await CliIndexer.BuildAsync(options, null, deadline.Token);
            Assert.Equal(2, first.Files.Count(file => file.Kind == IndexFileKinds.GeneratedSource));
            writer.WriteFull(first, deadline.Token);

            // The marker makes the generator emit a document over the retained-content
            // budget, so the build must fail before publishing anything.
            var marker = Path.Combine(root, "src", "Domain", "boundary.overbudget");
            File.WriteAllText(marker, "on");
            CliIndexException failure;
            try
            {
                failure = await Assert.ThrowsAsync<CliIndexException>(
                    () => CliIndexer.BuildAsync(options, first, deadline.Token));
            }
            finally
            {
                File.Delete(marker);
            }

            Assert.Equal("CLI_GENERATED_CONTENT_UNAVAILABLE", failure.Code);
            Assert.Contains("OverBudget.g.cs", failure.Message, StringComparison.Ordinal);

            using var reader = IndexReader.Open(indexPath, workspace);
            var saved = reader.Snapshot();
            Assert.Equal(1, saved.Graph.Generation);
            Assert.Equal(2, saved.Files.Count(file => file.Kind == IndexFileKinds.GeneratedSource));
            Assert.Equal(2, saved.StoredGeneratedBodies.Count);
            Assert.DoesNotContain(saved.Files,
                file => file.RelativePath.Contains("OverBudget", StringComparison.Ordinal));
        }
        finally
        {
            // The in-process build host keeps the copied analyzer assembly loaded
            // until the test process exits, so cleanup is best effort.
            TryDeleteDirectory(root);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ScopedIndexFindsServiceCallBesideLargeCacheAndPreservesGenerationOnFailure()
    {
        using var fixture = new Fixture(seed: false);
        var root = fixture.Root;
        foreach (var directory in new[] { "Api", "Services", ".nuget" })
            Directory.CreateDirectory(Path.Combine(root, directory));
        void Write(string name, string contents) => File.WriteAllText(Path.Combine(root, name), contents);
        Write("Example.slnx", """
            <Solution><Project Path="Api/Api.csproj" /><Project Path="Services/Services.csproj" /><Project Path="Unused.csproj" /></Solution>
            """);
        Write("Unused.csproj", "<invalid");
        Write("Services/Services.csproj", """
            <Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup></Project>
            """);
        Write("Api/Api.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>
              <Import Project="../.nuget/used.props" />
              <ItemGroup><ProjectReference Include="../Services/Services.csproj" /></ItemGroup>
            </Project>
            """);
        Write(".nuget/used.props", "<Project><PropertyGroup><DefineConstants>FIRST</DefineConstants></PropertyGroup></Project>");
        Write("Api/QueryHandler.cs", """
            public class QueryHandler
            {
                public int Handle() =>
            #if FIRST
                    Service.Read();
            #else
                    Service.ReadNew();
            #endif
            }
            """);
        Write("Services/Service.cs", "public static class Service { public static int Read() => 1; public static int ReadNew() => 2; }");
        PinRegisteredSdk(root);
        Write("restore.config", "<configuration><packageSources><clear /></packageSources></configuration>");
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        await OracleProcess.ExecuteAsync(root, ["restore", "Api/Api.csproj", "--configfile", "restore.config"],
            deadline.Token, packageRoot: Path.Combine(root, ".nuget", "packages"));
        using (var cache = File.Create(Path.Combine(root, ".nuget", "unused.nupkg")))
            cache.SetLength(257L * 1024 * 1024);

        string[] scope = ["--root", root, "--target", "Example.slnx", "--project", "Api/Api.csproj",
            "--project", "Services/Services.csproj", "--configuration", "Release", "--trusted", "--timeout-seconds", "0"];
        var created = await Run(["sync", "--full", .. scope]);
        Assert.True(created.Exit == 0, created.Json);
        var workspace = CliWorkspaceState.Open(root, create: false).WorkspaceUuid;
        CheckPublishedCall("Read", 1, 5);
        var callees = await Run("relations", "--root", root, "--symbol", "Handle", "--edge-kind", "calls");
        Assert.True(callees.Exit == 0, callees.Json);
        var linked = JsonElement.Parse(callees.Json).GetProperty("text").GetString();
        Assert.Contains("Api/QueryHandler.cs:5", linked);
        Assert.Contains("Read", linked);

        Write(".nuget/used.props", "<Project />");
        var fresh = await Run("sync", "--check", "--root", root, "--trusted");
        Assert.Contains("stale", fresh.Json);
        var updated = await Run(["sync", .. scope]);
        Assert.True(updated.Exit == 0, updated.Json);
        CheckPublishedCall("ReadNew", 2, 7);
        File.AppendAllText(Path.Combine(root, "Services/Service.cs"), "\n#error PRIVATE_DIAGNOSTIC_TEXT\n");
        var failed = await Run("sync", "--root", root, "--target", "Example.slnx", "--project", "Api/Api.csproj",
            "--configuration", "Release", "--trusted", "--timeout-seconds", "0");
        Assert.Equal(4, failed.Exit);
        Assert.Equal("CLI_SEMANTIC_LOAD_INCOMPLETE", Code(failed.Json));
        using var failure = JsonDocument.Parse(failed.Json);
        var detail = failure.RootElement.GetProperty("indexDiagnostic");
        Assert.Equal("semantic-load", detail.GetProperty("stage").GetString());
        Assert.Equal("compilation-errors", detail.GetProperty("reason").GetString());
        Assert.Equal("Services.csproj", detail.GetProperty("project").GetString());
        Assert.Equal("net11.0", detail.GetProperty("targetFramework").GetString());
        var sdkVersion = detail.GetProperty("sdkVersion").GetString();
        Assert.False(string.IsNullOrEmpty(sdkVersion));
        Assert.Equal(SharpDeps.Analysis.Roslyn.SemanticEnvironment.RegisteredSdkVersion, sdkVersion);
        Assert.Equal("CS1029", detail.GetProperty("representativeDiagnostic").GetString());
        Assert.DoesNotContain("PRIVATE_DIAGNOSTIC_TEXT", failed.Json);
        Assert.DoesNotContain(Path.GetFileName(root), failed.Json);
        CheckPublishedCall("ReadNew", 2, 7);

        void CheckPublishedCall(string name, long generation, int line)
        {
            using var reader = IndexReader.Open(fixture.IndexPath, workspace);
            var snapshot = reader.Snapshot();
            Assert.Equal(generation, snapshot.Graph.Generation);
            Assert.Contains(snapshot.Graph.Diagnostics!, item => item.Code == "cli.explicitlySelectedProjects" && item.Count == 2);
            var handler = Assert.Single(snapshot.Graph.Nodes, node => node.Name == "Handle");
            var service = Assert.Single(snapshot.Graph.Nodes, node => node.Name == name);
            var edge = Assert.Single(snapshot.Graph.Edges, e => e.Kind == "calls" && e.SourceNodeId == handler.Id && e.TargetNodeId == service.Id);
            var location = Assert.IsType<HarnessLocation>(edge.Evidence);
            var file = Assert.Single(snapshot.Files, item => item.SourceId == location.SourceId);
            Assert.Equal("Api/QueryHandler.cs", file.RelativePath);
            var source = File.ReadAllText(Path.Combine(root, file.RelativePath));
            var span = Assert.IsType<HarnessRawSpan>(location.RawSpan);
            Assert.Equal(line, source[..span.Start].Count(c => c == '\n') + 1);
            Assert.Contains(name, source.Substring(span.Start, span.Length));
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ScopedIndexRejectsReferenceReplacedBeforeCommit()
    {
        using var fixture = new Fixture();
        var root = fixture.Root;
        var project = Path.Combine(root, "App.csproj");
        var reference = Path.Combine(root, ".nuget", "SharpDeps.Analysis.Contracts.dll");
        Directory.CreateDirectory(Path.GetDirectoryName(reference)!);
        File.Copy(typeof(HarnessGraphEnvelope).Assembly.Location, reference);
        File.WriteAllText(project, """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>
              <ItemGroup>
                <Reference Include="SharpDeps.Analysis.Contracts"><HintPath>.nuget/SharpDeps.Analysis.Contracts.dll</HintPath></Reference>
              </ItemGroup>
            </Project>
            """);
        PinRegisteredSdk(root);
        File.WriteAllText(Path.Combine(root, "NuGet.Config"), "<configuration><packageSources><clear /></packageSources></configuration>");
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        await OracleProcess.ExecuteAsync(root, ["restore", project], deadline.Token);
        using var writer = IndexWriter.Open(root, fixture.IndexPath, fixture.Uuid, true);
        IndexSnapshot previous;
        using (var reader = IndexReader.Open(fixture.IndexPath, fixture.Uuid))
            previous = reader.Snapshot();
        var build = await CliIndexer.BuildForPublicationAsync(new(root, project, fixture.IndexPath, fixture.Uuid,
            ProjectPaths: [project]), previous, deadline.Token);
        Assert.DoesNotContain(build.Snapshot.Files, f => f.Kind == "reference");
        Assert.Contains(build.Snapshot.Projects.SelectMany(p => p.References),
            r => r.Path == ".nuget/SharpDeps.Analysis.Contracts.dll" && r.ContentHash.Length == 64);
        var replacement = Path.Combine(root, "replacement.dll");
        File.Copy(typeof(IndexReader).Assembly.Location, replacement);
        File.Move(replacement, reference, overwrite: true);
        var failure = Assert.Throws<IndexStoreException>(() =>
            writer.WriteFull(build.Snapshot, deadline.Token, build.VerifySelection));
        Assert.Equal("SOURCE_CHANGED_SINCE_STAGING", failure.Code);
        using var saved = IndexReader.Open(fixture.IndexPath, fixture.Uuid);
        Assert.Equal(previous.Graph.SnapshotId, saved.Snapshot().Graph.SnapshotId);
    }

    private const string OverBudgetGeneratorSource = """
        using System;
        using System.IO;
        using System.Linq;
        using System.Text;
        using Microsoft.CodeAnalysis;
        using Microsoft.CodeAnalysis.Text;

        namespace SampleGeneration;

        [Generator]
        public sealed class GeneratedOrderFactory : IIncrementalGenerator
        {
            public void Initialize(IncrementalGeneratorInitializationContext context)
            {
                context.RegisterPostInitializationOutput(static production =>
                {
                    const string source =
                        "namespace Generated;\n\n" +
                        "public static class OrderFactory\n" +
                        "{\n" +
                        "    public static Domain.Order Create(string id) => new() { Id = id };\n" +
                        "}\n";
                    production.AddSource("OrderFactory.g.cs", SourceText.From(source, Encoding.UTF8));
                });

                var additional = context.AdditionalTextsProvider.Collect();
                context.RegisterSourceOutput(additional, static (production, files) =>
                {
                    if (!files.Any(file => Path.GetFileName(file.Path)
                            .Equals("boundary.overbudget", StringComparison.OrdinalIgnoreCase)))
                    {
                        return;
                    }

                    production.AddSource("OverBudget.g.cs", SourceText.From(
                        "// " + new string('-', 1_100_000) + "\npublic static class OverBudget { }\n",
                        Encoding.UTF8));
                });
            }
        }
        """;

    internal static void PinRegisteredSdk(string root)
    {
        Assert.True(SharpDeps.Analysis.Roslyn.SemanticEnvironment.TryRegister(AppContext.BaseDirectory, out var reason), reason);
        var sdk = SharpDeps.Analysis.Roslyn.SemanticEnvironment.RegisteredSdkVersion;
        Assert.NotNull(sdk);
        File.WriteAllText(Path.Combine(root, "global.json"), JsonSerializer.Serialize(new
        { sdk = new { version = sdk, rollForward = "disable" } }));
    }

    private static (string Root, string Target) SemanticBaselineFixture()
    {
        var repository = Environment.GetEnvironmentVariable("SHARPDEPS_TEST_REPOSITORY_ROOT");
        if (string.IsNullOrWhiteSpace(repository))
        {
            var directory = new DirectoryInfo(AppContext.BaseDirectory);
            while (directory is not null && !Directory.Exists(Path.Combine(directory.FullName, "tests", "fixtures")))
                directory = directory.Parent;
            repository = directory?.FullName ?? throw new InvalidOperationException("Repository root could not be located from the test output directory.");
        }

        var root = Path.Combine(repository, "tests", "fixtures", "semantic-baseline");
        return (root, Path.Combine(root, "SemanticBaseline.sln"));
    }

    private static void CopyFixture(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (var directory in Directory.EnumerateDirectories(source))
        {
            var name = Path.GetFileName(directory);
            if (name is "bin" or "obj" or ".sharpdeps") continue;
            CopyFixture(directory, Path.Combine(destination, name));
        }

        foreach (var file in Directory.EnumerateFiles(source))
        {
            File.Copy(file, Path.Combine(destination, Path.GetFileName(file)));
        }
    }

    private static async Task RestoreAndBuildAsync(string root, string target, CancellationToken token)
    {
        foreach (var command in new[] { "restore", "build" })
            await OracleProcess.ExecuteAsync(root,
                [command, target, "--verbosity", "quiet", "--disable-build-servers", "-nodeReuse:false", "-p:UseSharedCompilation=false"], token);
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // A loaded analyzer assembly can keep a file open; the OS temp directory
            // owns the remainder.
        }
    }

    private static async Task WaitUntilAsync(Func<bool> ready, CancellationToken token)
    {
        while (!ready()) await Task.Delay(20, token);
    }

    private static string Code(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.GetProperty("errors")[0].GetProperty("code").GetString()!;
    }
    private static async Task<(int Exit, string Json, string Progress)> Run(params string[] arguments)
    {
        var output = new StringWriter(); var progress = new StringWriter();
        var exit = await CliApplication.RunAsync(arguments.Contains("--json") ? arguments : [.. arguments, "--json"], output, progress);
        return (exit, output.ToString(), progress.ToString());
    }

    private sealed class OwnerStartGateWriter : StringWriter
    {
        internal TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override async Task WriteLineAsync(string? value)
        {
            await base.WriteLineAsync(value);
            Started.TrySetResult();
            await Resume.Task;
        }
    }

    private sealed class Fixture : IDisposable
    {
        private static readonly string Base = OperatingSystem.IsMacOS()
            ? "/private/tmp/sharpdeps-sd207-fixtures" : Path.Combine(Path.GetTempPath(), "sharpdeps-sd207-fixtures");
        private const string Text = "public class Service {} public class ServiceExtra {}\n";
        private readonly Guid uuid = Guid.NewGuid();
        public Guid Uuid => uuid;
        public string Root { get; } = Path.Combine(Base, Guid.NewGuid().ToString("N"));
        public string IndexPath => Path.Combine(Root, ".sharpdeps/index.sqlite");
        private string Project => HarnessIdentity.ProjectId(uuid, "App.csproj");
        private string Variant => HarnessIdentity.VariantId(uuid, Project, "net10.0", "Debug");
        public string Symbol(string name) => HarnessIdentity.LogicalSymbolId(uuid, Project, "type", "T:" + name);
        public Fixture(bool seed = true)
        {
            Directory.CreateDirectory(Root);
            if (!seed) return;
            Directory.CreateDirectory(Path.Combine(Root, ".sharpdeps"));
            File.WriteAllText(Path.Combine(Root, ".sharpdeps/workspace.json"), JsonSerializer.Serialize(new {
                schemaVersion = 1, workspaceUuid = uuid, cursorKey = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)) }));
            var bytes = new UTF8Encoding(false).GetBytes(Text);
            File.WriteAllBytes(Path.Combine(Root, "Service.cs"), bytes);
            var hash = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
            var location = new HarnessLocation("src", "v1", hash, new(0, Text.Length));
            var nodes = new[] { new HarnessNode(Symbol("Service"), HarnessNodeKind.Type, "Service", Project, location),
                new HarnessNode(Symbol("ServiceExtra"), HarnessNodeKind.Type, "ServiceExtra", Project, location) };
            var workspace = HarnessIdentity.WorkspaceId(uuid);
            var graph = new HarnessGraphEnvelope(HarnessGraphContract.Format, HarnessGraphContract.SchemaVersion, HarnessGraphContract.IdentityVersion, workspace, "cli-fixture", 1,
                HarnessCoverage.Partial, [new(Variant, Project, "net10.0", "Debug", null, null, null)],
                [new(workspace, HarnessNodeKind.Workspace, "Fixture", null, null), new(Project, HarnessNodeKind.Project, "App", workspace, null), .. nodes],
                nodes.Select(n => new HarnessSymbolOccurrence(HarnessIdentity.SymbolOccurrenceId(uuid, n.Id, Variant), n.Id, Variant, location, [location])).ToArray(),
                [], null);
            var snapshot = new IndexSnapshot(graph, [new("src", "Service.cs", "code", hash, bytes.Length, Text.Length)], [],
                nodes.Select(n => new IndexSearchText(n.Id, n.Name, "", "", "", "Service.cs")).ToArray());
            using var writer = IndexWriter.Open(Root, IndexPath, uuid, true);
            writer.WriteFull(snapshot);
        }
        public void Dispose()
        {
            if (!Path.GetFullPath(Root).StartsWith(Path.GetFullPath(Base) + Path.DirectorySeparatorChar,
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                throw new InvalidOperationException("Fixture cleanup escaped run root.");
            Directory.Delete(Root, recursive: true);
        }
    }
}
