namespace SharpDeps.Mcp.Tests;

using System.IO.Pipelines;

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
        McpQueryAdapter.ValidateArguments("inspect", JsonElement.Parse("""{"queries":["Order.Save"],"includeDiagnostics":true}"""));
        McpQueryAdapter.ValidateArguments("relations", JsonElement.Parse("""{"mode":"impact","symbols":["A","B.cs"]}"""));
        McpQueryAdapter.ValidateArguments("relations", JsonElement.Parse("""{"mode":"shortest_path","symbol":"A","to":"B"}"""));
        McpQueryAdapter.ValidateArguments("relations", JsonElement.Parse("""{"mode":"impact","gitDiff":"main...HEAD"}"""));
        McpQueryAdapter.ValidateArguments("relations", JsonElement.Parse("""{"symbol":"Guide","edgeKinds":["links_doc"]}"""));
        McpQueryAdapter.ValidateArguments("check_docs", JsonElement.Parse("""{"excludePrefixes":["internal/","legacy/"]}"""));
        McpQueryAdapter.ValidateArguments("relations", JsonElement.Parse("""{"symbol":"A","edgeKinds":["intercepted_by"]}"""));
        McpQueryAdapter.ValidateArguments("check_docs", JsonElement.Parse("""{"checks":["docs","cycles","di","routes"]}"""));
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

    [Fact]
    public void ContextPackIdentifiesTheUnsupportedNeighborOption()
    {
        var args = JsonElement.Parse("""{"mode":"context_pack","symbol":"Client","edgeKinds":["calls_endpoint"],"depth":2}""");
        var error = Assert.Throws<McpArgumentException>(() => McpQueryAdapter.ValidateArguments("relations", args));
        Assert.Contains("depth", error.Message);
        Assert.Contains("context_pack", error.Message);
        McpQueryAdapter.ValidateArguments("relations", JsonElement.Parse("""{"mode":"neighbors","symbol":"Client","depth":2}"""));
    }

    [Theory(DisplayName = "Malformed calls cannot reach storage or change host permissions")]
    [InlineData("locate", "{}")]
    [InlineData("inspect", """{"queries":["A","B","C","D","E","F","G","H","I"]}""")]
    [InlineData("inspect", """{"queries":["A"],"includeDiagnostics":"true"}""")]
    [InlineData("locate", """{"queries":["Service"],"trusted":true}""")]
    [InlineData("read", """{"targets":["Service"],"startLine":3,"endLine":2}""")]
    [InlineData("relations", """{"symbol":"A","edgeKinds":["unknown"]}""")]
    [InlineData("relations", """{"mode":"context_pack","symbol":"A","history":"HEAD~1..HEAD","scope":"."}""")]
    [InlineData("relations", """{"mode":"context_pack","symbol":"A","trace":"trace.json"}""")]
    [InlineData("relations", """{"mode":"context_pack","symbol":"A","history":"HEAD~1..HEAD"}""")]
    [InlineData("relations", """{"mode":"diff","from":"old","trace":"example.json"}""")]
    [InlineData("relations", """{"symbol":"A","depth":3}""")]
    [InlineData("relations", """{"mode":"impact","gitDiff":"--stat"}""")]
    [InlineData("relations", """{"mode":"impact","gitDiff":"a\nb"}""")]
    [InlineData("relations", """{"mode":"impact","gitDiff":"HEAD","symbol":"A"}""")]
    [InlineData("relations", """{"mode":"impact","gitDiff":"HEAD","symbols":["A"]}""")]
    [InlineData("relations", """{"mode":"neighbors","gitDiff":"HEAD","symbol":"A"}""")]
    [InlineData("relations", """{"mode":"impact","symbols":[]}""")]
    [InlineData("relations", """{"mode":"impact","symbol":"A","to":"B"}""")]
    [InlineData("relations", """{"symbols":["A","B"]}""")]
    [InlineData("relations", """{"mode":"shortest_path","symbol":"A"}""")]
    [InlineData("relations", """{"mode":"neighbors","symbol":"A","to":"B"}""")]
    [InlineData("check_docs", """{"root":"other"}""")]
    [InlineData("check_docs", """{"checks":[]}""")]
    [InlineData("check_docs", """{"excludePrefixes":[""]}""")]
    [InlineData("check_docs", """{"checks":["unknown"]}""")]
    [InlineData("check_docs", """{"checks":["docs","cycles","di","routes","docs"]}""")]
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
        await using var adapter = new McpQueryAdapter((_, _, _) => throw new InvalidOperationException());
        var serving = new McpHost(Stream.Null).ServeAsync(idle, adapter, shutdown.Token);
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
        var token = TestContext.Current.CancellationToken;
        var limit = new string('a', BoundedMcpInput.MaximumMessageBytes);
        using var wire = new MemoryStream(Encoding.UTF8.GetBytes(limit + "\n日本語\n" + limit + "x\n"));
        var reader = new BoundedMcpInput(wire, default);
        Assert.Equal(limit.Length, (await reader.ReadLineAsync(token))!.Value.Length);
        Assert.Equal("日本語", Encoding.UTF8.GetString((await reader.ReadLineAsync(token))!.Value.Span));
        await Assert.ThrowsAsync<IOException>(() => reader.ReadLineAsync(token).AsTask());
        using var invalid = new MemoryStream([0xe3, 0x81]);
        await Assert.ThrowsAsync<IOException>(() => new BoundedMcpInput(invalid, default).ReadLineAsync(token).AsTask());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task NativeInitializationRepliesThroughTheListAndPreservesTheNextRequest(bool list)
    {
        var token = TestContext.Current.CancellationToken;
        var opening = """
            {"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-11-25"}}
            {"jsonrpc":"2.0","method":"notifications/initialized"}
            """ + "\n";
        if (list) opening += """{"jsonrpc":"2.0","id":2,"method":"tools/list"}""" + "\n";
        var call = """{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"sync"}}""";
        var next = """{"jsonrpc":"2.0","id":"日本","method":"ping"}""";
        var bytes = Encoding.UTF8.GetBytes(opening + call + "\n" + next);
        var end = bytes.AsSpan().IndexOf("日本"u8) + 1;
        using var input = new MemoryStream(bytes, 0, end);
        using var output = new MemoryStream();
        var pending = await new McpHost(output).InitializeAsync(input, token);
        Assert.Equal(bytes[Encoding.UTF8.GetByteCount(opening)..end], pending.ToArray());
        var results = Encoding.UTF8.GetString(output.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(list ? 2 : 1, results.Length);
        if (list) Assert.Equal(6, JsonElement.Parse(results[1]).GetProperty("result").GetProperty("tools").GetArrayLength());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StartupImpactPreservesPendingCallsAndCancellation(bool overlap)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        var token = deadline.Token;
        var pipe = new Pipe();
        var replies = new Pipe();
        await using var input = pipe.Reader.AsStream();
        await using var output = replies.Writer.AsStream();
        using var results = new StreamReader(replies.Reader.AsStream());
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var request = """{"jsonrpc":"2.0","id":7,"method":"tools/call","params":{"name":"relations","arguments":{"mode":"impact","symbol":"Shop.Store"}}}""" + "\n";
        var next = (overlap
            ? """{"jsonrpc":"2.0","method":"notifications/cancelled","params":{"requestId":7}}"""
            : """{"jsonrpc":"2.0","id":"次","method":"tools/call","params":{"name":"sync"}}""") + "\n";
        var startup = new McpHost(output).ServeStartupAsync(input, default, () => false, (_, ct) =>
        {
            started.SetResult();
            if (overlap) ct.WaitHandle.WaitOne();
            ct.ThrowIfCancellationRequested();
            return ("impact", false);
        }, token);
        await pipe.Writer.WriteAsync(Encoding.UTF8.GetBytes(request), token);
        await started.Task.WaitAsync(token);
        if (!overlap)
        {
            var reply = JsonElement.Parse((await results.ReadLineAsync(token))!);
            Assert.Equal(7, reply.GetProperty("id").GetInt32());
            Assert.Equal("impact", reply.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString());
        }
        await pipe.Writer.WriteAsync(Encoding.UTF8.GetBytes(next), token);
        var rest = await startup.WaitAsync(token);
        Assert.Equal(overlap ? request + next : next, Encoding.UTF8.GetString(rest.Span));
        await output.DisposeAsync();
        Assert.Null(await results.ReadLineAsync(token));
    }

    [Fact]
    public async Task ReadyDuringAnIdleReadTransfersTheNextPingAndPartialRequest()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        var token = deadline.Token;
        var pipe = new Pipe();
        await using var input = pipe.Reader.AsStream();
        using var output = new MemoryStream();
        var ready = false;
        var startup = new McpHost(output).ServeStartupAsync(input, default, () => Volatile.Read(ref ready),
            (_, _) => throw new InvalidOperationException(), token);
        var requests = Encoding.UTF8.GetBytes("""
            {"jsonrpc":"2.0","id":1,"method":"ping"}
            {"jsonrpc":"2.0","id":"次","method":"ping"}
            """);
        var split = requests.AsSpan().IndexOf("次"u8) + 1;
        Volatile.Write(ref ready, true);
        await pipe.Writer.WriteAsync(requests.AsMemory(0, split), token);
        var pending = await startup.WaitAsync(token);
        Assert.Empty(output.ToArray());
        Assert.Equal(requests[..split], pending.ToArray());
        await pipe.Writer.WriteAsync(requests.AsMemory(split), token);
        await pipe.Writer.CompleteAsync();
        await new McpHost(output).ServeAsync(input, null, token, pending);
        var replies = Encoding.UTF8.GetString(output.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(2, replies.Length);
        Assert.Equal(1, JsonElement.Parse(replies[0]).GetProperty("id").GetInt32());
        Assert.Equal("次", JsonElement.Parse(replies[1]).GetProperty("id").GetString());
    }

    [Fact]
    public async Task ModernListHandoffStillRequiresRequestMetadata()
    {
        var token = TestContext.Current.CancellationToken;
        var commands = """
            {"jsonrpc":"2.0","id":1,"method":"server/discover","params":{"_meta":{"io.modelcontextprotocol/protocolVersion":"2026-07-28","io.modelcontextprotocol/clientCapabilities":{}}}}
            {"jsonrpc":"2.0","id":2,"method":"tools/list","params":{"_meta":{"io.modelcontextprotocol/protocolVersion":"2026-07-28","io.modelcontextprotocol/clientCapabilities":{}}}}
            {"jsonrpc":"2.0","id":3,"method":"tools/list"}
            """;
        using var input = new MemoryStream(Encoding.UTF8.GetBytes(commands));
        using var output = new MemoryStream();
        var native = new McpHost(output);
        var pending = await native.InitializeAsync(input, token);
        Assert.True(native.ModernSession);
        using var managedOutput = new MemoryStream();
        await new McpHost(managedOutput, modernSession: native.ModernSession).ServeAsync(input, null, token, pending);
        var reply = JsonElement.Parse(managedOutput.ToArray());
        Assert.Equal(3, reply.GetProperty("id").GetInt32());
        Assert.Equal(-32602, reply.GetProperty("error").GetProperty("code").GetInt32());
    }

    [Fact]
    public async Task SyncCanFinishWhileImpactPreparationIsPending()
    {
        var token = TestContext.Current.CancellationToken;
        using var input = new MemoryStream("""{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"sync"}}"""u8.ToArray());
        using var output = new MemoryStream();
        var preparation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var adapter = new McpQueryAdapter((name, _, _) => Task.FromResult((name, false)));
        await new McpHost(output, preparation.Task).ServeAsync(input, adapter, token, drain: true)
            .WaitAsync(TimeSpan.FromSeconds(5), token);
        var reply = JsonElement.Parse(output.ToArray());
        Assert.Equal("sync", reply.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString());
    }

    [Fact]
    public async Task PendingPreparationDoesNotBlockDiscoveryOrCancellation()
    {
        var commands = """
            {"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"relations","arguments":{"mode":"impact","symbol":"Store"}}}
            {"jsonrpc":"2.0","id":2,"method":"tools/list"}
            {"jsonrpc":"2.0","method":"notifications/cancelled","params":{"requestId":1}}
            """;
        var token = TestContext.Current.CancellationToken;
        using var input = new MemoryStream(Encoding.UTF8.GetBytes(commands));
        using var output = new MemoryStream();
        await using var adapter = new McpQueryAdapter((_, _, _) => throw new InvalidOperationException());
        var preparation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await new McpHost(output, preparation.Task).ServeAsync(input, adapter, token, drain: true)
            .WaitAsync(TimeSpan.FromSeconds(5), token);
        var reply = JsonElement.Parse(output.ToArray());
        Assert.Equal(2, reply.GetProperty("id").GetInt32());
        Assert.Equal(6, reply.GetProperty("result").GetProperty("tools").GetArrayLength());
    }

    [Fact]
    public async Task DiscoveryTransfersTheFirstCallAndPartialUtf8ExactlyOnce()
    {
        var token = TestContext.Current.CancellationToken;
        var wire = """
            {"jsonrpc":"2.0","id":1,"method":"ping"}
            {"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"sync"}}
            {"jsonrpc":"2.0","id":"日本","method":"ping"}
            """;
        var bytes = Encoding.UTF8.GetBytes(wire);
        var split = bytes.AsSpan().IndexOf("日本"u8) + 1;
        using var start = new MemoryStream(bytes, 0, split);
        using var output = new MemoryStream();
        var pending = await new McpHost(output).DiscoverAsync(start, (_, _) => null, token);
        Assert.Equal(bytes[(Array.IndexOf(bytes, (byte)'\n') + 1)..split], pending.ToArray());
        using var rest = new MemoryStream(bytes[split..]);
        var reader = new BoundedMcpInput(rest, pending);
        var call = await reader.ReadLineAsync(token);
        Assert.Equal(2, JsonElement.Parse(call!.Value.Span).GetProperty("id").GetInt32());
        var ping = await reader.ReadLineAsync(token);
        Assert.Equal("日本", JsonElement.Parse(ping!.Value.Span).GetProperty("id").GetString());
        Assert.Null(await reader.ReadLineAsync(token));
    }
}
