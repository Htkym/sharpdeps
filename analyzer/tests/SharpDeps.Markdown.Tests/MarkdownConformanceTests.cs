namespace SharpDeps.Markdown.Tests;

using System.Collections;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Syntamark;
using SharpDeps.Analysis.Markdown;
using Xunit;

public sealed class MarkdownConformanceTests
{
    [Fact]
    public void FormalSelectionBindsBothPackagesAndTheLoadedRuntimeToTheReleasePin()
    {
        using var pinFile = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "markdown-runtime-pin.json")));
        var pin = pinFile.RootElement;
        Assert.False(pin.TryGetProperty("developmentOnly", out _));
        Assert.Equal("3.0.0", MarkdownRuntimePin.ComponentVersion);
        Assert.Equal(MarkdownRuntimePin.ComponentVersion, pin.GetProperty("componentVersion").GetString());
        Assert.Equal("41d47084b7bf20dccafce107601fecc272a04ca6", pin.GetProperty("sourceCommit").GetString());
        Assert.Equal(MarkdownRuntimePin.CanonicalSourceHash, pin.GetProperty("canonicalSourceHash").GetString());
        Assert.Equal(MarkdownRuntimePin.ParserVersion, pin.GetProperty("parserVersion").GetString());
        Assert.Equal(MarkdownRuntimePin.ContractVersion, pin.GetProperty("contractVersion").GetString());
        Assert.Empty(pin.GetProperty("dependencies").EnumerateArray());
        Assert.DoesNotContain(typeof(MarkdownParser).Assembly.GetReferencedAssemblies(), assembly => assembly.Name == "YamlDotNet");
        Assert.Equal(MarkdownRuntimePin.YamlProfileId, MarkdownParser.Parse("# Native YAML", "scope", "readme.md").YamlProfileId);
        var artifacts = pin.GetProperty("artifacts");
        Assert.Equal(MarkdownRuntimePin.ComponentVersion, artifacts.GetProperty("runtime").GetProperty("componentVersion").GetString());
        Assert.Equal(MarkdownRuntimePin.ComponentVersion, artifacts.GetProperty("source").GetProperty("componentVersion").GetString());
        Assert.Equal(MarkdownRuntimePin.RuntimeAssemblySha256, artifacts.GetProperty("runtime").GetProperty("assemblySha256").GetProperty("net11.0").GetString());
        MarkdownRuntimePin.RequireLoaded(MarkdownRuntimePin.ParserVersion);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void ActualRuntimeFactsMatchTheLithoRuntimeAndSourceConsumerGolden(int index)
    {
        using var fixtureFile = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "markdown-consumer-conformance-v1.json")));
        var fixture = fixtureFile.RootElement.GetProperty("fixtures")[index];
        var raw = fixture.GetProperty("rawText").GetString()!;
        var request = new MarkdownGraphRequest(raw, Guid.Parse("11111111-2222-4333-8444-555555555555"),
            Guid.Parse("aaaaaaaa-bbbb-4ccc-8ddd-eeeeeeeeeeee"), "pair-scope", "same.md", null, "snapshot-1", 1);
        var projection = new LithoSharpMarkdownAdapter().Analyze(request, true);
        Assert.Equal(fixture.GetProperty("utf16Length").GetInt32(), raw.Length);
        Assert.Equal(MarkdownRuntimePin.ParserVersion, projection.Facts.ParserVersion);
        Assert.Equal(MarkdownRuntimePin.ContractVersion, projection.Facts.ContractVersion);
        Assert.Equal(MarkdownRuntimePin.ProfileId, projection.Facts.ProfileId);
        Assert.Equal(MarkdownRuntimePin.YamlProfileId, projection.Facts.YamlProfileId);
        Assert.Null(projection.Facts.FrontMatter.FailureSpan);
        Assert.Null(projection.Facts.FrontMatter.FailureLine);
        var golden = (Dictionary<string, object?>)Normalize(projection.Facts)!;
        Assert.Equal(MarkdownFeatureState.Unsupported,
            Assert.Single(projection.Facts.Capabilities, capability => capability.Feature == "footnotes").State);
        golden[nameof(projection.Facts.Capabilities)] = Normalize(
            projection.Facts.Capabilities.Where(capability => capability.Feature != "footnotes").ToArray());
        // The old immutable oracle includes its stamp; only this root field changes with the selected parser.
        golden[nameof(projection.Facts.ParserVersion)] = fixtureFile.RootElement.GetProperty("parserVersion").GetString();
        var json = JsonSerializer.Serialize(golden);
        var actual = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(json))).ToLowerInvariant();
        Assert.Equal(fixture.GetProperty("lithoRuntimeSourceFactsSha256").GetString(), actual);
        Assert.Equal(MarkdownRuntimePin.ParserVersion, projection.Graph.Markdown!.ParserVersion);
        using var pinFile = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "markdown-runtime-pin.json")));
        Assert.Equal(MarkdownRuntimePin.CanonicalSourceHash, pinFile.RootElement.GetProperty("canonicalSourceHash").GetString());
        Assert.Equal(MarkdownRuntimePin.RuntimeAssemblySha256,
            pinFile.RootElement.GetProperty("artifacts").GetProperty("runtime").GetProperty("assemblySha256").GetProperty("net11.0").GetString());
    }

    // The same normalized property selection/order as the accepted MD-05 artifact comparison,
    // including every original nested span, source segment, diagnostic and coverage fact.
    // Additive failure fields, the v2 YAML profile and its disabled footnote capability are checked separately.
    private static object? Normalize(object? value)
    {
        if (value is null || value is string || value.GetType().IsPrimitive || value is decimal) return value;
        if (value.GetType().IsEnum) return value.ToString();
        if (value is IEnumerable sequence) return sequence.Cast<object?>().Select(Normalize).ToArray();
        var properties = value.GetType().GetProperties(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            .Where(p => p.GetMethod is not null && p.GetIndexParameters().Length == 0
                && p.Name is not ("RawText" or "ContractVersion" or "ProfileId" or "YamlProfileId")
                && (value is not MarkdownFrontMatter || p.Name is not ("FailureSpan" or "FailureLine")))
            .OrderBy(p => p.Name, StringComparer.Ordinal).ToArray();
        Assert.NotEmpty(properties);
        return properties.ToDictionary(p => p.Name, p => Normalize(p.GetValue(value)), StringComparer.Ordinal);
    }
}
