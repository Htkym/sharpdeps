namespace SharpDeps.Mcp.Tests;

using System.Text;
using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using Xunit;

public sealed class McpTests
{
    [Fact]
    public async Task ReadToolsAreAdvertisedWithoutHostCapabilityArguments()
    {
        await using var adapter = new McpQueryAdapter(new(Path.GetTempPath()));
        Assert.Equal(new[] { "lookup", "find_symbols", "read_symbols", "relations", "check_docs" }, adapter.ListTools().Select(tool => tool.Name));
        foreach (var tool in adapter.ListTools())
        {
            Assert.True(tool.Annotations!.ReadOnlyHint);
            var properties = tool.InputSchema.GetProperty("properties");
            foreach (var forbidden in new[] { "root", "index", "trusted", "allowMutations", "cursor", "depth" })
                Assert.False(properties.TryGetProperty(forbidden, out _));
            Assert.False(tool.InputSchema.GetProperty("additionalProperties").GetBoolean());
        }
    }

    [Theory]
    [InlineData("lookup", "{}")]
    [InlineData("lookup", "{\"query\":\"Service\",\"maxResults\":101}")]
    [InlineData("find_symbols", "{}")]
    [InlineData("find_symbols", "{\"query\":\"Service\",\"trusted\":true}")]
    [InlineData("find_symbols", "{\"query\":\"Service\",\"direction\":\"outgoing\"}")]
    [InlineData("find_symbols", "{\"query\":\"Service\",\"freshness\":\"unknown\"}")]
    [InlineData("find_symbols", "{\"query\":\"Service\",\"maxResults\":33}")]
    [InlineData("find_symbols", "{\"query\":\"Service\",\"maxMilliseconds\":0}")]
    [InlineData("find_symbols", "{\"query\":\"Service\",\"prepareMaxMilliseconds\":null}")]
    [InlineData("find_symbols", "{\"query\":\"Service\",\"maxBytes\":2047}")]
    [InlineData("find_symbols", "{\"query\":\"Service\",\"maxChars\":1000001}")]
    [InlineData("find_symbols", "{\"query\":\"Service\",\"maxResults\":1.5}")]
    [InlineData("find_symbols", "{\"query\":{\"name\":\"Service\"}}")]
    [InlineData("read_symbols", "{\"selectors\":[]}")]
    [InlineData("read_symbols", "{\"selectors\":[\"hocc_missing\"]}")]
    [InlineData("read_symbols", "{\"query\":\"Service\"}")]
    [InlineData("relations", "{\"selectors\":[\"hocc_missing\"],\"projectId\":\"p\",\"variantId\":\"v\",\"direction\":\"both\"}")]
    [InlineData("relations", "{\"selectors\":[\"hocc_missing\"],\"projectId\":\"p\",\"variantId\":\"v\",\"edgeKinds\":[\"unknown\"]}")]
    public async Task SymbolArgumentsFailClosedBeforeWorkspaceAccess(string name, string json)
    {
        var root = Path.Combine(Path.GetTempPath(), "sharpdeps-invalid-symbols-" + Guid.NewGuid().ToString("N"));
        await using var adapter = new McpQueryAdapter(new(root));
        var error = await Assert.ThrowsAsync<McpProtocolException>(async () => await adapter.CallAsync(new()
        { Name = name, Arguments = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json)! }));
        Assert.Equal("MCP_ARGUMENT_INVALID", error.Message);
        Assert.False(Directory.Exists(root));
    }

    [Fact]
    public async Task ToolSchemasUsePortableTopLevelObjectsWithoutConditionalCombinators()
    {
        await using var adapter = new McpQueryAdapter(new(Path.GetTempPath(), Trusted: true, AllowMutations: true));
        foreach (var tool in adapter.ListTools())
        {
            var schema = tool.InputSchema;
            Assert.Equal("object", schema.GetProperty("type").GetString());
            if (tool.Name == "relations")
            {
                var kinds = schema.GetProperty("properties").GetProperty("edgeKinds");
                Assert.Equal("string", kinds.GetProperty("items").GetProperty("type").GetString());
            }
            foreach (var keyword in new[] { "anyOf", "oneOf", "allOf", "not", "if", "then", "else" })
                Assert.False(schema.TryGetProperty(keyword, out _), $"{tool.Name}: unsupported top-level {keyword}");
        }
    }

    [Fact]
    public async Task HostCapabilityCannotBeEscalatedByToolArguments()
    {
        var root = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "sharpdeps-mcp-not-created-" + Guid.NewGuid().ToString("N")));
        await using var adapter = new McpQueryAdapter(new(root));
        foreach (var name in new[] { "explore", "index", "update" })
            await Assert.ThrowsAsync<McpProtocolException>(async () => await adapter.CallAsync(new() { Name = name }));
        Assert.False(Directory.Exists(root));
        await using var mutationAdapter = new McpQueryAdapter(new(root, Trusted: true, AllowMutations: true));
        Assert.Equal(7, mutationAdapter.ListTools().Count);
        foreach (var invalid in new[]
        {
            """{"target":"App.slnx","arguments":["--target","Other.slnx"]}""",
            """{"target":"App.slnx","projects":[]}""",
            """{"target":"App.slnx","projects":["--trusted"]}""",
            """{"target":"App.slnx","root":"other"}"""
        })
        {
            var error = await Assert.ThrowsAsync<McpProtocolException>(async () => await mutationAdapter.CallAsync(new()
            { Name = "index", Arguments = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(invalid) }));
            Assert.Equal(McpErrorCode.InvalidParams, error.ErrorCode);
        }
        Assert.False(Directory.Exists(root));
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
