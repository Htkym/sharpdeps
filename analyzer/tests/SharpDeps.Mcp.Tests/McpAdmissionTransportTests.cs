namespace SharpDeps.Mcp.Tests;

using Microsoft.Data.Sqlite;
using SharpDeps.Cli;
using SharpDeps.Index;

public sealed class McpAdmissionTransportTests
{
    [Fact(DisplayName = "Twenty reads queue while overlapping sync requests share one WAL commit")]
    public async Task BurstDuringSync()
    {
        using var fixture = new ReplayFixture();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        var token = deadline.Token;
        var host = CliArguments.Parse(["mcp", "--root", fixture.Root]);
        var workspace = CliWorkspace.Resolve(host);
        using var session = new IndexToolSession(workspace.IndexPath);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var saturated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reads = 0;
        var writes = 0;
        await using var adapter = new McpQueryAdapter(async (tool, input, ct) =>
        {
            if (tool == "sync")
            {
                Interlocked.Increment(ref writes);
                using var writer = IndexWriter.Open(fixture.Root, fixture.IndexPath,
                    CliWorkspaceState.Open(fixture.Root, false).WorkspaceUuid, true);
                started.SetResult();
                await release.Task.WaitAsync(ct);
                var graph = fixture.Snapshot.Graph;
                writer.WriteFull(fixture.Snapshot with
                {
                    Graph = graph with { Generation = graph.Generation + 1, SnapshotId = "concurrent" }
                }, ct);
                return ("synced", false);
            }
            if (Interlocked.Increment(ref reads) == 16) saturated.SetResult();
            await release.Task.WaitAsync(ct);
            return await CliApplication.CallAsync(host, workspace, tool, input, ct, session);
        });
        var sync = adapter.CallAsync("sync", JsonElement.Parse("{}"u8), token).AsTask();
        await started.Task.WaitAsync(token);
        var second = adapter.CallAsync("sync", JsonElement.Parse("{}"u8), token).AsTask();
        var tasks = Enumerable.Range(0, 20).Select(i =>
        {
            var tool = new[] { "locate", "inspect", "relations" }[i % 3];
            return adapter.CallAsync(tool,tool == "relations" ? JsonElement.Parse("""{"symbol":"Utf8"}""")
                : JsonElement.Parse("""{"queries":["Utf8"]}"""), token).AsTask();
        }).ToArray();
        await saturated.Task.WaitAsync(token);
        release.SetResult();
        await Task.WhenAll(sync, second);
        Assert.Equal(1, writes);
        foreach (var reply in await Task.WhenAll(tasks))
        {
            Assert.False(reply.Error, reply.Text);
            Assert.Contains("Utf8", reply.Text);
        }
    }

    [Fact]
    public async Task AnInternalImpactWarmupDoesNotDelayInitialReconciliation()
    {
        using var fixture = new ReplayFixture();
        var token = TestContext.Current.CancellationToken;
        var host = CliArguments.Parse(["mcp", "--root", fixture.Root, "--trusted"]);
        var workspace = CliWorkspace.Resolve(host);
        using var session = new IndexToolSession(workspace.IndexPath);
        using var writer = IndexWriter.Open(fixture.Root, fixture.IndexPath, CliWorkspaceState.Open(fixture.Root, false).WorkspaceUuid, true);
        await using var owner = new CliCoordinator(writer, queries: session);
        var result = await CliApplication.CallAsync(host, workspace, "relations",
            JsonElement.Parse("""{"mode":"impact","symbol":"Utf8"}"""), token, session, warmup: true);
        Assert.False(result.Error, result.Text);
        Assert.True(owner.WaitForReadPauseAsync(token).IsCompletedSuccessfully);
    }

    [Fact]
    public void SessionObservesExternalCommitsWithTheSameGenerationAndReleasesWalSnapshots()
    {
        using var fixture = new ReplayFixture();
        using var session = new IndexToolSession(fixture.IndexPath);
        var request = JsonSerializer.SerializeToElement(new
        {
            workspaceUuid = CliWorkspaceState.Open(fixture.Root, false).WorkspaceUuid,
            symbol = "Utf8"
        });
        string Query() => session.Query(fixture.Root, "relations", request, token: TestContext.Current.CancellationToken);
        var before = Query();
        Assert.Contains("Utf8", before);
        Assert.DoesNotContain("ExternalChange", before);
        using var writer = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = fixture.IndexPath, Pooling = false, DefaultTimeout = 1
        }.ToString());
        writer.Open();
        using var command = writer.CreateCommand();
        command.CommandText = """
            UPDATE symbols SET full_name='ExternalChange' WHERE name='Utf8';
            INSERT INTO edges SELECT src.sid,dst.sid,4,src.file_id,1,4096,2
            FROM symbols src, symbols dst WHERE src.name='Utf8' AND dst.name='Utf16Le';
            """;
        command.ExecuteNonQuery();
        command.CommandText = "PRAGMA wal_checkpoint(TRUNCATE)";
        Assert.Equal(0L, command.ExecuteScalar());
        var after = Query();
        Assert.Contains("ExternalChange", after);
        Assert.Contains("calls? Utf16Le", after);
        Assert.Contains("(x4096)", after);
    }
}
