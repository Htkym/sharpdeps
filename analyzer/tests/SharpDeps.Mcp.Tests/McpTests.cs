namespace SharpDeps.Mcp.Tests;

using System.Text;
using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using Xunit;

public sealed class McpTests
{
    [Fact]
    public async Task FourReadToolsAreAdvertisedWithoutHostCapabilityArguments()
    {
        await using var adapter = new McpQueryAdapter(new(Path.GetTempPath()));
        Assert.Equal(new[] { "explore", "find_symbols", "read_symbols", "relations" }, adapter.ListTools().Select(tool => tool.Name));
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
                var names = kinds.GetProperty("items").GetProperty("enum").EnumerateArray().Select(value => value.GetString()).ToArray();
                Assert.Contains("signature", names);
                Assert.Equal(names.Length, kinds.GetProperty("maxItems").GetInt32());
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
        var tool = Assert.Single(adapter.ListTools(), tool => tool.Name == "explore");
        Assert.Equal("explore", tool.Name);
        Assert.Equal("query", tool.InputSchema.GetProperty("required")[0].GetString());
        Assert.False(tool.InputSchema.GetProperty("additionalProperties").GetBoolean());
        Assert.Equal("agent", tool.InputSchema.GetProperty("properties").GetProperty("format").GetProperty("default").GetString());
        var scopePolicy = tool.InputSchema.GetProperty("properties").GetProperty("scopePolicy");
        Assert.False(scopePolicy.TryGetProperty("default", out _));
        Assert.Equal(new[] { "discover", "unique", "prefer-debug" }, scopePolicy.GetProperty("enum").EnumerateArray().Select(value => value.GetString()));
        Assert.Equal("boolean", tool.InputSchema.GetProperty("properties").GetProperty("ownerStatus").GetProperty("type").GetString());
        Assert.False(tool.InputSchema.GetProperty("properties").GetProperty("ownerStatus").GetProperty("default").GetBoolean());
        Assert.Throws<ArgumentException>(() => McpHostOptions.Parse(["--root", root, "--allow-mutations"]));
        await Assert.ThrowsAsync<McpProtocolException>(async () => await adapter.CallAsync(new() { Name = "index" }));
        await Assert.ThrowsAsync<McpProtocolException>(async () => await adapter.CallAsync(new()
        {
            Name = "explore", Arguments = new Dictionary<string, JsonElement>
            { ["arguments"] = JsonSerializer.SerializeToElement(new[] { "--root", root, "--term", "Service" }) }
        }));
        await Assert.ThrowsAsync<McpProtocolException>(async () => await adapter.CallAsync(new()
        {
            Name = "explore", Arguments = new Dictionary<string, JsonElement> { ["trusted"] = JsonSerializer.SerializeToElement(true) }
        }));
        Assert.False(Directory.Exists(root));
        await using var mutationAdapter = new McpQueryAdapter(new(root, Trusted: true, AllowMutations: true));
        Assert.Equal(6, mutationAdapter.ListTools().Count);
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
    public async Task NestedQueryGetsActionableRecoveryWithoutOpeningTheWorkspaceOrEchoingInput()
    {
        var root = Path.Combine(Path.GetTempPath(), "sharpdeps-mcp-not-created-" + Guid.NewGuid().ToString("N"));
        await using var adapter = new McpQueryAdapter(new(root));
        var tool = Assert.Single(adapter.ListTools(), tool => tool.Name == "explore");
        var properties = tool.InputSchema.GetProperty("properties");
        Assert.Equal("string", properties.GetProperty("query").GetProperty("type").GetString());
        foreach (var (name, expectedDefault) in new[] { ("maxMilliseconds", 1000), ("prepareMaxMilliseconds", 30000) })
        {
            var budget = properties.GetProperty(name);
            Assert.Equal("integer", budget.GetProperty("type").GetString());
            Assert.Equal(10, budget.GetProperty("minimum").GetInt32());
            Assert.Equal(30000, budget.GetProperty("maximum").GetInt32());
            Assert.Equal(expectedDefault, budget.GetProperty("default").GetInt32());
        }
        Assert.Contains("flat arguments", tool.Description, StringComparison.Ordinal);
        Assert.True(Encoding.UTF8.GetByteCount(tool.InputSchema.GetRawText()) < 3700);
        var example = tool.InputSchema.GetProperty("examples")[0];
        Assert.Equal(JsonValueKind.String, example.GetProperty("query").ValueKind);
        Assert.Equal(1000, example.GetProperty("maxMilliseconds").GetInt32());
        Assert.Equal(30000, example.GetProperty("prepareMaxMilliseconds").GetInt32());

        const string failed = """{"query":{"query":"GrainFactory GetGrain GrainReferenceActivator","maxMilliseconds":8000}}""";
        var error = await Assert.ThrowsAsync<McpProtocolException>(async () => await adapter.CallAsync(new()
        {
            Name = "explore", Arguments = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(failed)!
        }));
        Assert.StartsWith("MCP_ARGUMENT_INVALID:", error.Message, StringComparison.Ordinal);
        Assert.Contains("query must be a string", error.Message, StringComparison.Ordinal);
        Assert.Contains("\"query\":\"Service\"", error.Message, StringComparison.Ordinal);
        Assert.Contains("\"prepareMaxMilliseconds\":30000", error.Message, StringComparison.Ordinal);
        Assert.Contains("\"maxMilliseconds\":1000", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("GrainFactory", error.Message, StringComparison.Ordinal);
        Assert.False(Directory.Exists(root));
    }

    [Theory]
    [InlineData("null")]
    [InlineData("\"1000\"")]
    [InlineData("0")]
    [InlineData("9")]
    [InlineData("30001")]
    [InlineData("-1")]
    [InlineData("1000.5")]
    [InlineData("2147483648")]
    public async Task BothTimeBudgetsRequireFiniteIntegersBeforeWorkspaceAccess(string value)
    {
        var root = Path.Combine(Path.GetTempPath(), "sharpdeps-mcp-not-created-" + Guid.NewGuid().ToString("N"));
        await using var adapter = new McpQueryAdapter(new(root));
        foreach (var name in new[] { "maxMilliseconds", "prepareMaxMilliseconds" })
        {
            var arguments = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(
                "{\"query\":\"Service\",\"" + name + "\":" + value + "}")!;
            var error = await Assert.ThrowsAsync<McpProtocolException>(async () => await adapter.CallAsync(new()
            { Name = "explore", Arguments = arguments }));
            Assert.Equal("MCP_ARGUMENT_INVALID", error.Message);
        }
        Assert.False(Directory.Exists(root));
    }

    [Fact]
    public async Task TypedExploreArgumentsAreValidatedBeforeOpeningTheWorkspace()
    {
        var root = Path.Combine(Path.GetTempPath(), "sharpdeps-mcp-not-created-" + Guid.NewGuid().ToString("N"));
        await using var adapter = new McpQueryAdapter(new(root));
        var schema = Assert.Single(adapter.ListTools(), tool => tool.Name == "explore").InputSchema;
        var kind = schema.GetProperty("properties").GetProperty("queryKind");
        Assert.Equal("symbol", kind.GetProperty("default").GetString());
        Assert.Equal(new[] { "symbol", "http-get-literal" }, kind.GetProperty("enum").EnumerateArray().Select(value => value.GetString()));
        Assert.False(schema.GetProperty("properties").GetProperty("query").TryGetProperty("minLength", out _));
        Assert.Contains("Symbol queries must be nonempty", schema.GetProperty("properties").GetProperty("query").GetProperty("description").GetString());
        Assert.Contains("Empty text requires explicit queryKind=http-get-literal", schema.GetProperty("properties").GetProperty("query").GetProperty("description").GetString());
        var modes = schema.GetProperty("properties").GetProperty("responseMode");
        Assert.Equal(new[] { "overview", "evidence", "detail" }, modes.GetProperty("enum").EnumerateArray().Select(value => value.GetString()));
        Assert.Equal("evidence", modes.GetProperty("default").GetString());
        Assert.False(schema.GetProperty("properties").GetProperty("includeEvidenceRefs").GetProperty("default").GetBoolean());
        Assert.Equal(47, schema.GetProperty("properties").GetProperty("evidenceRef").GetProperty("maxLength").GetInt32());

        foreach (var json in new[] {

            JsonSerializer.Serialize(new { query = "Service", includeEvidenceRefs = "true" }),
            JsonSerializer.Serialize(new { query = "Service", includeEvidenceRefs = (bool?)null }),
            JsonSerializer.Serialize(new { query = "Service", evidenceRef = 1 }),
            JsonSerializer.Serialize(new { query = "Service", evidenceRef = (string?)null }),
            JsonSerializer.Serialize(new { query = "Service", evidenceRef = "er1_" + new string('a', 43) }),
            JsonSerializer.Serialize(new { query = "Service", responseMode = "auto" }),
            JsonSerializer.Serialize(new { query = "Service", responseMode = "Overview" }),
            JsonSerializer.Serialize(new { query = "Service", responseMode = 1 }),
            JsonSerializer.Serialize(new { query = "Service", responseMode = (string?)null }),
            JsonSerializer.Serialize(new { query = "Service", ResponseMode = "overview" }),
            "{}", "{\"query\":\"\"}", "{\"query\":null}", "{\"query\":\"--trusted\"}",
            "{\"query\":\" \"}",
            "{\"query\":\"\",\"queryKind\":\"symbol\"}",
            "{\"query\":\"Service\",\"queryKind\":\"literal\"}",
            "{\"query\":\"Service\",\"queryKind\":\"Symbol\"}",
            "{\"query\":\"Service\",\"queryKind\":1}",
            "{\"query\":\"Service\",\"queryKind\":null}",
            "{\"query\":\"Service\",\"QueryKind\":\"symbol\"}",
            "{\"queryKind\":\"http-get-literal\"}",
            "{\"queryKind\":\"http-get-literal\",\"query\":null}",
            "{\"queryKind\":\"http-get-literal\",\"query\":\"bad\\nvalue\"}",
            JsonSerializer.Serialize(new { queryKind = "http-get-literal", query = new string('x', 1025) }),
            JsonSerializer.Serialize(new { query = "", pathTo = "hocc_" + new string('a', 64), queryKind = "http-get-literal" }),
            "{\"query\":\"Service\\n\"}",
            "{\"query\":\"Service\",\"root\":\"elsewhere\"}",
            "{\"query\":\"Service\",\"Format\":\"agent\"}",
            "{\"query\":\"Service\",\"maxChars\":2047}",
            "{\"query\":\"Service\",\"maxChars\":2048.5}",
            "{\"query\":\"Service\",\"maxChars\":null}",
            "{\"query\":\"Service\",\"maxBytes\":4000001}",
            "{\"query\":\"Service\",\"maxBytes\":null}",
            "{\"query\":\"Service\",\"PrepareMaxMilliseconds\":1000}",
            "{\"query\":\"Service\",\"maxNodes\":1}",
            "{\"query\":\"Service\",\"freshness\":\"current\"}",
            "{\"query\":\"Service\",\"format\":\"verbose\"}",
            "{\"query\":\"Service\",\"format\":\"Agent\"}",
            "{\"query\":\"Service\",\"format\":1}",
            "{\"query\":\"Service\",\"format\":null}",
            "{\"query\":\"Service\",\"scopePolicy\":\"auto\"}",
            "{\"query\":\"Service\",\"scopePolicy\":\"PreferDebug\"}",
            "{\"query\":\"Service\",\"scopePolicy\":true}",
            "{\"query\":\"Service\",\"scopePolicy\":null}",
            JsonSerializer.Serialize(new { query = "Service hocc_" + new string('a', 64), scopePolicy = "discover" }),
            JsonSerializer.Serialize(new { query = "Service", pathTo = "hocc_" + new string('a', 64), scopePolicy = "discover" }),
            "{\"query\":\"items/{id}\",\"queryKind\":\"http-get-literal\",\"scopePolicy\":\"discover\"}",
            "{\"query\":\"Service\",\"ownerStatus\":null}",
            "{\"query\":\"Service\",\"ownerStatus\":\"true\"}",
            "{\"query\":\"Service\",\"ownerStatus\":1}",
            "{\"query\":\"Service\",\"pathTo\":true}",
            "{\"query\":\"Service\",\"pathTo\":null}",
            "{\"query\":\"Service\",\"pathTo\":\" \"}",
            JsonSerializer.Serialize(new { query = "Service", pathTo = new string('x', 129) }) })
        {
            var properties = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json)!;
            var error = await Assert.ThrowsAsync<McpProtocolException>(async () => await adapter.CallAsync(new()
            { Name = "explore", Arguments = properties }));
            Assert.Equal("MCP_ARGUMENT_INVALID", error.Message);
        }
        using var malformed = JsonDocument.Parse("\"\\uD800\"");
        var unicodeError = await Assert.ThrowsAsync<McpProtocolException>(async () => await adapter.CallAsync(new()
        {
            Name = "explore", Arguments = new Dictionary<string, JsonElement>
            {
                ["queryKind"] = JsonSerializer.SerializeToElement("http-get-literal"),
                ["query"] = malformed.RootElement.Clone()
            }
        }));
        Assert.Equal("MCP_ARGUMENT_INVALID", unicodeError.Message);
        var maximum = string.Concat(Enumerable.Repeat("😀", 512));
        var accepted = await adapter.CallAsync(new()
        {
            Name = "explore", Arguments = new Dictionary<string, JsonElement>
            {
                ["query"] = JsonSerializer.SerializeToElement(maximum),
                ["queryKind"] = JsonSerializer.SerializeToElement("http-get-literal")
            }
        });
        Assert.True(accepted.IsError);
        using var hostError = JsonDocument.Parse(Assert.IsType<TextContentBlock>(Assert.Single(accepted.Content)).Text);
        Assert.Equal("ROOT_INVALID", hostError.RootElement.GetProperty("errors")[0].GetProperty("code").GetString());
        await Assert.ThrowsAsync<McpProtocolException>(async () => await adapter.CallAsync(new() { Name = "search" }));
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
