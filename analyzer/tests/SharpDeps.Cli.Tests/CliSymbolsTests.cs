namespace SharpDeps.Cli.Tests;

using System.Text.Json;
using SharpDeps.Query;
using Xunit;

public sealed partial class CliTests
{
    [Fact]
    public async Task SymbolCommandsKeepExactSelectionAndCanonicalApiParity()
    {
        using var fixture = new Fixture();
        var found = await Run(["find-symbols", "--root", fixture.Root, "--term", "Service", "--max-milliseconds", "30000"]);
        Assert.Equal(0, found.Exit);
        var item = JsonDocument.Parse(found.Json).RootElement.GetProperty("results")[0].GetProperty("matches")[0];
        var id = item.GetProperty("id").GetString()!;
        Assert.DoesNotContain("public class Service", found.Json);
        var request = JsonSerializer.SerializeToElement(new { ids = new[] { id } });
        var direct = CliApplication.GraphQuery("read_symbols", request, fixture.Root, fixture.IndexPath, true, TestContext.Current.CancellationToken);
        var cli = await Run("read-symbols", "--root", fixture.Root, "--trusted", "--ids", id);
        Assert.Equal(0, cli.Exit);
        Assert.Equal(direct.Json.GetRawText(), cli.Json.TrimEnd());
        Assert.Contains("public class Service", cli.Json);
        var relations = await Run("relations", "--root", fixture.Root, "--ids", id,"--direction", "incoming");
        Assert.Equal(0, relations.Exit);

    }

    [Theory]
    [InlineData("find-symbols", "--cursor", "untrusted")]
    [InlineData("find-symbols", "--direction", "incoming")]
    [InlineData("find-symbols", "--max-milliseconds", "0")]
    [InlineData("find-symbols", "--max-results", "33")]
    [InlineData("find-symbols", "--prepare-max-milliseconds", "0")]
    public async Task SymbolCommandRejectsInvalidContractBeforeWorkspaceAccess(string command, string option, string value)
    {
        var result = await Run([command, "--root", Path.Combine(Path.GetTempPath(), "missing-typed-symbol-index"), "--term", "Service", option, value]);
        Assert.Equal(2, result.Exit);
        Assert.DoesNotContain("INDEX_MISSING", result.Json, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SymbolCommandMissingIndexDoesNotEchoLocalPaths()
    {
        using var fixture = new Fixture(seed: false);
        var result = await Run(["find-symbols", "--root", fixture.Root, "--term", "Service"]);
        Assert.Equal(3, result.Exit);
        Assert.Contains("WORKSPACE_STATE_MISSING", result.Json, StringComparison.Ordinal);
        Assert.DoesNotContain(fixture.Root, result.Json, StringComparison.Ordinal);
    }
}
