namespace SharpDeps.Mcp.Tests;

using System.Text.Json;
using ModelContextProtocol.Protocol;
using SharpDeps.Cli;
using SharpDeps.Index;
using Xunit;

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
                writer.Commit(IndexStage.Create(fixture.Snapshot with
                {
                    Graph = graph with { Generation = graph.Generation + 1, SnapshotId = "concurrent" }
                }), ct);
                return ("synced", false);
            }
            if (Interlocked.Increment(ref reads) == 16) saturated.SetResult();
            await release.Task.WaitAsync(ct);
            return await CliApplication.CallAsync(host, workspace, tool, input, ct);
        });
        var sync = adapter.CallAsync(new() { Name = "sync" }, token).AsTask();
        await started.Task.WaitAsync(token);
        var second = adapter.CallAsync(new() { Name = "sync" }, token).AsTask();
        var tasks = Enumerable.Range(0, 20).Select(i =>
        {
            var tool = new[] { "locate", "inspect", "relations" }[i % 3];
            return adapter.CallAsync(new()
            {
                Name = tool,
                Arguments = tool == "relations" ? new Dictionary<string, JsonElement> { ["symbol"] = JsonSerializer.SerializeToElement("Utf8") }
                    : new Dictionary<string, JsonElement> { ["queries"] = JsonSerializer.SerializeToElement(new[] { "Utf8" }) }
            }, token).AsTask();
        }).ToArray();
        await saturated.Task.WaitAsync(token);
        release.SetResult();
        await Task.WhenAll(sync, second);
        Assert.Equal(1, writes);
        foreach (var reply in await Task.WhenAll(tasks))
        {
            var text = Assert.IsType<TextContentBlock>(Assert.Single(reply.Content)).Text;
            Assert.False(reply.IsError, text);
            Assert.Null(reply.StructuredContent);
            Assert.Contains("Utf8", text);
        }
    }
}
