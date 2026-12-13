namespace SharpDeps.Mcp.Tests;

using System.Text;
using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using Xunit;

public sealed class McpTests
{
    [Fact(DisplayName = "The six tools and server instructions fit in five kilobytes")]
    public async Task CompactSchema()
    {
        await using var adapter = new McpQueryAdapter((_, _, _) => throw new InvalidOperationException());
        var tools = adapter.ListTools();
        Assert.Equal(["locate", "inspect", "relations", "read", "check_docs", "sync"], tools.Select(tool => tool.Name));
        var wire = JsonSerializer.SerializeToUtf8Bytes(new ListToolsResult { Tools = tools }, McpJsonUtilities.DefaultOptions);
        Assert.InRange(wire.Length + Encoding.UTF8.GetByteCount(McpHost.Instructions), 1, 5000);
        foreach (var tool in tools)
        {
            var properties = tool.InputSchema.GetProperty("properties");
            foreach (var forbidden in new[] { "root", "index", "trusted", "allowMutations", "worktreeReadonly" })
                Assert.False(properties.TryGetProperty(forbidden, out _));
            Assert.False(tool.InputSchema.GetProperty("additionalProperties").GetBoolean());
        }
    }

    [Theory(DisplayName = "Malformed calls cannot reach storage or change host permissions")]
    [InlineData("locate", "{}")]
    [InlineData("inspect", """{"queries":["one","two","three","four","five"]}""")]
    [InlineData("locate", """{"queries":["Service"],"trusted":true}""")]
    [InlineData("read", """{"targets":["Service"],"startLine":3,"endLine":2}""")]
    [InlineData("relations", """{"symbol":"A","edgeKinds":["unknown"]}""")]
    [InlineData("relations", """{"symbol":"A","depth":3}""")]
    [InlineData("check_docs", """{"root":"other"}""")]
    [InlineData("sync", """{"full":true,"checkOnly":true}""")]
    [InlineData("sync", """{"allowMutations":true}""")]
    public async Task InvalidFields(string name, string json)
    {
        await using var adapter = new McpQueryAdapter((_, _, _) => throw new InvalidOperationException());
        var error = await Assert.ThrowsAsync<McpProtocolException>(async () => await adapter.CallAsync(new()
        { Name = name, Arguments = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json)! }, TestContext.Current.CancellationToken));
        Assert.Equal(McpErrorCode.InvalidParams, error.ErrorCode);
        Assert.Contains("MCP_ARGUMENT_INVALID:", error.Message);
    }

    [Fact]
    public async Task StdioInputBoundsBytesAndRejectsIncompleteUtf8BeforeJsonAllocation()
    {
        var buffer = new byte[4096];
        using var input = new BoundedMcpInput(new MemoryStream(Encoding.UTF8.GetBytes(new string('a', BoundedMcpInput.MaximumMessageBytes + 1))));
        await Assert.ThrowsAsync<IOException>(async () => { while (await input.ReadAsync(buffer.AsMemory()) > 0) { } });
        using var invalid = new BoundedMcpInput(new MemoryStream([0xe3, 0x81]));
        await Assert.ThrowsAsync<IOException>(async () => { while (await invalid.ReadAsync(buffer.AsMemory()) > 0) { } });
        using var lines = new BoundedMcpInput(new MemoryStream(Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("日本語\n", 10000)))));
        while (await lines.ReadAsync(buffer.AsMemory()) > 0) { }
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
            Assert.Equal(1, await input.ReadAsync(actual.AsMemory(0, 1)));
            Assert.Equal(0, await input.ReadAsync(Memory<byte>.Empty));
            Assert.Equal(expected.Length - 1, await input.ReadAsync(actual.AsMemory(1)));
            Assert.Equal(0, await input.ReadAsync(actual.AsMemory()));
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
