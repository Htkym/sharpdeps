namespace SharpDeps.Mcp.Tests;

using System.IO.Pipelines;
using System.Text;
using System.Text.Json;
using Xunit;

public sealed class McpTests
{
    [Fact(DisplayName = "The six tools and server instructions fit in five kilobytes")]
    public void CompactSchema()
    {
        var tools = McpQueryAdapter.Tools.EnumerateArray().ToArray();
        Assert.Equal(["locate", "inspect", "relations", "read", "check_docs", "sync"], tools.Select(tool => tool.GetProperty("name").GetString()));
        var wire = JsonSerializer.SerializeToUtf8Bytes(new { tools });
        Assert.InRange(wire.Length + Encoding.UTF8.GetByteCount(McpHost.Instructions), 1, 5000);
        McpQueryAdapter.ValidateArguments("inspect", JsonElement.Parse("""{"queries":["A","B","C","D","E","F","G","H"]}"""));
        McpQueryAdapter.ValidateArguments("relations", JsonElement.Parse("""{"mode":"impact","symbols":["A","B.cs"]}"""));
        McpQueryAdapter.ValidateArguments("relations", JsonElement.Parse("""{"mode":"shortest_path","symbol":"A","to":"B"}"""));
        foreach (var tool in tools)
        {
            var readOnly = tool.TryGetProperty("annotations", out var annotations) &&
                annotations.TryGetProperty("readOnlyHint", out var hint) && hint.GetBoolean();
            Assert.Equal(tool.GetProperty("name").GetString() is "inspect" or "relations" or "read", readOnly);
            var properties = tool.GetProperty("inputSchema").GetProperty("properties");
            foreach (var forbidden in new[] { "root", "index", "trusted", "allowMutations", "worktreeReadonly" })
                Assert.False(properties.TryGetProperty(forbidden, out _));
            Assert.False(tool.GetProperty("inputSchema").GetProperty("additionalProperties").GetBoolean());
        }
    }

    [Theory(DisplayName = "Malformed calls cannot reach storage or change host permissions")]
    [InlineData("locate", "{}")]
    [InlineData("inspect", """{"queries":["A","B","C","D","E","F","G","H","I"]}""")]
    [InlineData("locate", """{"queries":["Service"],"trusted":true}""")]
    [InlineData("read", """{"targets":["Service"],"startLine":3,"endLine":2}""")]
    [InlineData("relations", """{"symbol":"A","edgeKinds":["unknown"]}""")]
    [InlineData("relations", """{"symbol":"A","depth":3}""")]
    [InlineData("relations", """{"mode":"impact","symbols":[]}""")]
    [InlineData("relations", """{"mode":"impact","symbol":"A","to":"B"}""")]
    [InlineData("relations", """{"symbols":["A","B"]}""")]
    [InlineData("relations", """{"mode":"shortest_path","symbol":"A"}""")]
    [InlineData("relations", """{"mode":"neighbors","symbol":"A","to":"B"}""")]
    [InlineData("check_docs", """{"root":"other"}""")]
    [InlineData("sync", """{"full":true,"checkOnly":true}""")]
    [InlineData("sync", """{"allowMutations":true}""")]
    public async Task InvalidFields(string name, string json)
    {
        await using var adapter = new McpQueryAdapter((_, _, _) => throw new InvalidOperationException());
        var error = await Assert.ThrowsAsync<McpArgumentException>(async () =>
            await adapter.CallAsync(name, JsonElement.Parse(json), TestContext.Current.CancellationToken));
        Assert.Contains("MCP_ARGUMENT_INVALID:", error.Message);
    }

    [Fact]
    public async Task ModernDiscoveryAndRequestMetadataAreEnforcedOnStdio()
    {
        var commands = """
            {"jsonrpc":"2.0","id":"v","method":"server/discover","params":{"_meta":{"io.modelcontextprotocol/protocolVersion":"unknown"}}}
            {"jsonrpc":"2.0","id":2,"method":"server/discover","params":{"_meta":{"io.modelcontextprotocol/protocolVersion":"2026-07-28","io.modelcontextprotocol/clientCapabilities":{}}}}
            {"jsonrpc":"2.0","id":3,"method":"tools/list"}
            {"jsonrpc":"2.0","method":"notifications/initialized"}
            {"jsonrpc":"2.0","id":4,"method":"tools/list","params":{"_meta":{"io.modelcontextprotocol/protocolVersion":"2026-07-28","io.modelcontextprotocol/clientCapabilities":{}}}}
            """;
        using var input = new MemoryStream(Encoding.UTF8.GetBytes(commands));
        using var output = new MemoryStream();
        await using var adapter = new McpQueryAdapter((_, _, _) => throw new InvalidOperationException());
        await new McpHost(output).ServeAsync(input, adapter, TestContext.Current.CancellationToken);
        var replies = Encoding.UTF8.GetString(output.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => JsonElement.Parse(line)).ToArray();
        Assert.Equal(4, replies.Length);
        Assert.Equal("v", replies[0].GetProperty("id").GetString());
        Assert.Equal(-32022, replies[0].GetProperty("error").GetProperty("code").GetInt32());
        Assert.Equal("2026-07-28", replies[1].GetProperty("result").GetProperty("supportedVersions")[0].GetString());
        Assert.Equal(-32602, replies[2].GetProperty("error").GetProperty("code").GetInt32());
        var list = replies[3].GetProperty("result");
        Assert.Equal("complete", list.GetProperty("resultType").GetString());
        Assert.Equal(6, list.GetProperty("tools").GetArrayLength());
        Assert.Equal("sharpdeps", list.GetProperty("_meta").GetProperty("io.modelcontextprotocol/serverInfo").GetProperty("name").GetString());
    }

    [Fact]
    public async Task CancellationTargetsTheOutstandingCallAndKeepsTheSessionOpen()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        var token = deadline.Token;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var adapter = new McpQueryAdapter(async (_, _, ct) =>
        {
            started.SetResult();
            try { await Task.Delay(Timeout.InfiniteTimeSpan, ct); }
            finally { stopped.SetResult(); }
            return ("unexpected", false);
        });
        var pipe = new Pipe();
        await using var input = pipe.Reader.AsStream();
        using var output = new MemoryStream();
        var serve = new McpHost(output).ServeAsync(input, adapter, token);
        await Send("""{"jsonrpc":"2.0","id":"1","method":"tools/call","params":{"name":"locate","arguments":{"queries":["Utf8"]}}}""");
        await started.Task.WaitAsync(token);
        await Send("""{"jsonrpc":"2.0","method":"notifications/cancelled","params":{"requestId":"1"}}""");
        await stopped.Task.WaitAsync(token);
        await Send("""{"jsonrpc":"2.0","id":2,"method":"\ud800"}""");
        await Send("""{"jsonrpc":"2.0","id":3,"method":"ping"}""");
        await pipe.Writer.CompleteAsync();
        await serve;
        var replies = Encoding.UTF8.GetString(output.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(2, replies.Length);
        Assert.Equal(-32700, JsonElement.Parse(replies[0]).GetProperty("error").GetProperty("code").GetInt32());
        Assert.Equal(3, JsonElement.Parse(replies[1]).GetProperty("id").GetInt32());

        async Task Send(string request) => await pipe.Writer.WriteAsync(Encoding.UTF8.GetBytes(request + "\n"), token);
    }

    [Fact]
    public async Task ShutdownDoesNotRequireAnotherLineFromTheClient()
    {
        using var shutdown = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        using var idle = new IdleInput();
        using var input = new BoundedMcpInput(idle);
        await using var adapter = new McpQueryAdapter((_, _, _) => throw new InvalidOperationException());
        var serving = new McpHost(Stream.Null).ServeAsync(input, adapter, shutdown.Token);
        try
        {
            Assert.False(serving.IsCompleted);
            shutdown.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                serving.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken));
        }
        finally { idle.Pending.TrySetResult(0); }
    }

    private sealed class IdleInput : MemoryStream
    {
        internal TaskCompletionSource<int> Pending { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => new(Pending.Task);
    }

    [Fact]
    public async Task StdioInputBoundsBytesAndRejectsIncompleteUtf8BeforeJsonAllocation()
    {
        var buffer = new byte[4096];
        using var input = new BoundedMcpInput(new MemoryStream(Encoding.UTF8.GetBytes(new string('a', BoundedMcpInput.MaximumMessageBytes + 1))));
        await Assert.ThrowsAsync<IOException>(async () => { while (await input.ReadAsync(buffer.AsMemory(), TestContext.Current.CancellationToken) > 0) { } });
        using var invalid = new BoundedMcpInput(new MemoryStream([0xe3, 0x81]));
        await Assert.ThrowsAsync<IOException>(async () => { while (await invalid.ReadAsync(buffer.AsMemory(), TestContext.Current.CancellationToken) > 0) { } });
        using var lines = new BoundedMcpInput(new MemoryStream(Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("日本語\n", 10000)))));
        while (await lines.ReadAsync(buffer.AsMemory(), TestContext.Current.CancellationToken) > 0) { }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ZeroLengthReadsPreservePendingUtf8(bool asynchronous)
    {
        var expected = Encoding.UTF8.GetBytes("\u65e5\n");
        var actual = new byte[expected.Length];
        using var input = new BoundedMcpInput(new MemoryStream(expected));
        if (asynchronous)
        {
            Assert.Equal(1, await input.ReadAsync(actual.AsMemory(0, 1), TestContext.Current.CancellationToken));
            Assert.Equal(0, await input.ReadAsync(Memory<byte>.Empty, TestContext.Current.CancellationToken));
            Assert.Equal(expected.Length - 1, await input.ReadAsync(actual.AsMemory(1), TestContext.Current.CancellationToken));
            Assert.Equal(0, await input.ReadAsync(actual.AsMemory(), TestContext.Current.CancellationToken));
        }
        else
        {
            Assert.Equal(1, input.Read(actual, 0, 1));
            Assert.Equal(0, input.Read(actual, 1, 0));
            Assert.Equal(expected.Length - 1, input.Read(actual, 1, actual.Length - 1));
            Assert.Equal(0, input.Read(actual, 0, actual.Length));
        }
        Assert.Equal(expected, actual);
    }
}
