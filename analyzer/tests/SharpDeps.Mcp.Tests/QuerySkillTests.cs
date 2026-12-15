namespace SharpDeps.Mcp.Tests;

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Xunit;

public sealed class QuerySkillTests
{
    private const string Root = "skill://sharpdeps-query";
    private const string Entry = Root + "/SKILL.md";
    private const string References = Root + "/references";

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DiscoverAndVerifyTheCompleteSkillWithoutAnIndex(bool modern)
    {
        string[] files = [Entry, Root + "/SKILL.ja.md", References + "/interface-contracts.md",
            References + "/interface-contracts.ja.md"];
        var replies = await Exchange(modern, [
            ("skills/list", null), ("skills/get", Entry), ("resources/list", null),
            ("resources/directory/read", Root), ("resources/directory/read", References),
            ("resources/templates/list", null), .. files.Select(uri => ("resources/read", uri))
        ]);
        var results = replies.Select(reply => reply.GetProperty("result")).ToArray();
        var capabilities = results[0].GetProperty("capabilities");
        Assert.True(capabilities.TryGetProperty("tools", out _));
        Assert.True(capabilities.TryGetProperty("resources", out _));
        Assert.True(capabilities.GetProperty("extensions").GetProperty("io.modelcontextprotocol/skills")
            .GetProperty("directoryRead").GetBoolean());
        if (modern)
            Assert.All(results, result =>
            {
                Assert.Equal("complete", result.GetProperty("resultType").GetString());
                Assert.Equal("private", result.GetProperty("cacheScope").GetString());
                Assert.Equal(0, result.GetProperty("ttlMs").GetInt32());
            });

        var skill = Assert.Single(results[1].GetProperty("skills").EnumerateArray());
        Assert.True(JsonElement.DeepEquals(skill, results[2].GetProperty("skill")));
        Assert.Equal(Entry, skill.GetProperty("uri").GetString());
        var header = skill.GetProperty("frontmatter");
        Assert.Equal("sharpdeps-query", header.GetProperty("name").GetString());
        var manifest = skill.GetProperty("resources").EnumerateArray().ToDictionary(UriOf);
        Assert.Equal(files.Order(), manifest.Keys.Order());
        Assert.Equal(files.Order(), results[3].GetProperty("resources").EnumerateArray().Select(UriOf).Order());
        var root = results[4].GetProperty("resources").EnumerateArray().ToDictionary(UriOf);
        Assert.Equal(files.Take(2).Append(References).Order(), root.Keys.Order());
        Assert.Equal("inode/directory", root[References].GetProperty("mimeType").GetString());
        Assert.Equal(files.Skip(2).Order(), results[5].GetProperty("resources").EnumerateArray().Select(UriOf).Order());
        Assert.Empty(results[6].GetProperty("resourceTemplates").EnumerateArray());
        foreach (var (uri, result) in files.Zip(results.Skip(7)))
        {
            var content = Assert.Single(result.GetProperty("contents").EnumerateArray());
            Assert.Equal(uri, UriOf(content));
            Assert.Equal("text/markdown", content.GetProperty("mimeType").GetString());
            var text = content.GetProperty("text").GetString()!;
            var bytes = Encoding.UTF8.GetBytes(text);
            Assert.NotEmpty(bytes);
            Assert.Equal(bytes.Length, manifest[uri].GetProperty("size").GetInt32());
            Assert.Equal("sha256:" + Convert.ToHexStringLower(SHA256.HashData(bytes)), manifest[uri].GetProperty("digest").GetString());
            if (uri == Entry)
                Assert.StartsWith($"---\nname: sharpdeps-query\ndescription: {header.GetProperty("description").GetString()}\n---\n",
                    text.ReplaceLineEndings("\n"));
        }
        static string UriOf(JsonElement item) => item.GetProperty("uri").GetString()!;
    }

    [Fact]
    public async Task OnlyPublishedUrisAreReadable()
    {
        var replies = await Exchange(true, [
            ("skills/get", Root), ("skills/get", Root + "/SKILL.ja.md"), ("resources/read", null),
            ("resources/read", Root + "/../SKILL.md"), ("resources/read", "file:///SKILL.md"),
            ("resources/read", References), ("resources/directory/read", Entry), ("resources/directory/read", Root + "/other")
        ]);
        Assert.All(replies.Skip(1), reply => Assert.Equal(-32602, reply.GetProperty("error").GetProperty("code").GetInt32()));
    }

    private static async Task<JsonElement[]> Exchange(bool modern, (string Method, string? Uri)[] calls)
    {
        var commands = new StringBuilder();
        var id = 0;
        foreach (var (method, uri) in calls.Prepend((modern ? "server/discover" : "initialize", (string?)null)))
        {
            var args = new Dictionary<string, object>();
            if (modern)
                args["_meta"] = JsonElement.Parse("""{"io.modelcontextprotocol/protocolVersion":"2026-07-28","io.modelcontextprotocol/clientCapabilities":{}}""");
            else if (method == "initialize") args["protocolVersion"] = "2025-11-25";
            if (uri != null) args["uri"] = uri;
            commands.AppendLine(JsonSerializer.Serialize(new { jsonrpc = "2.0", id = id++, method, @params = args }));
        }
        using var input = new MemoryStream(Encoding.UTF8.GetBytes(commands.ToString()));
        using var output = new MemoryStream();
        await new McpHost(output).ServeAsync(input, null, TestContext.Current.CancellationToken);
        var replies = Encoding.UTF8.GetString(output.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => JsonElement.Parse(line)).ToArray();
        Assert.Equal(id, replies.Length);
        return replies;
    }
}
