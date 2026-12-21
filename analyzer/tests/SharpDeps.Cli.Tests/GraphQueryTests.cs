namespace SharpDeps.Cli.Tests;

using System.Text.Json;
using SharpDeps.Index;
using Xunit;

public sealed partial class IncrementalSyncTests
{
    [Fact]
    public async Task ImpactFindsOnlyReachableTestClassesRoutesAndDocuments()
    {
        using var fixture = new Fixture();
        var token = TestContext.Current.CancellationToken;
        var options = fixture.Options;
        File.WriteAllText(Path.Combine(fixture.Root, "App/App.cs"), """
            namespace Xunit
            {
                class FactAttribute : System.Attribute { }
                class TheoryAttribute : System.Attribute { }
            }
            namespace NUnit.Framework { class TestAttribute : System.Attribute { } }
            namespace Microsoft.AspNetCore.Mvc { class HttpGetAttribute(string route) : System.Attribute { } }
            namespace Microsoft.AspNetCore.Components { class RouteAttribute(string route) : System.Attribute { } }
            namespace Sales
            {
                class Api
                {
                    [Microsoft.AspNetCore.Mvc.HttpGet("prices")]
                    public static int Get() => Library.Read();
                    public static int Unrelated() => 1;
                }
                [Microsoft.AspNetCore.Components.Route("/orders")]
                class Orders { int Price() => Api.Get(); }
                class Direct
                {
                    [Xunit.Fact] void Read() => Library.Read();
                    [Xunit.Theory] void AlsoRead() => Library.Read();
                }
                class Integration { [NUnit.Framework.Test] void Check() => Api.Get(); }
                class Unused
                {
                    void Helper() => Library.Read();
                    [Xunit.Theory] void Other() => Api.Unrelated();
                }
                interface IHandler { int Run(); int Other(); }
                class Handler : IHandler
                {
                    public int Run() => Library.Read();
                    public int Other() => 0;
                }
                class Sibling : IHandler
                {
                    public int Run() => 1;
                    public int Other() => 1;
                }
                class Contract { [Xunit.Fact] void Check(IHandler value) => value.Run(); }
                class Different { [Xunit.Fact] void Check() => new Sibling().Run(); }
                class DifferentMember { [Xunit.Fact] void Check(IHandler value) => value.Other(); }
                class Levels
                {
                    public static int A() => Library.Read();
                    static int B() => A();
                    static int C() => B();
                    static int D() => C();
                    static int E() => D();
                    static int F() => E();
                    public static int G() => F();
                    public static int H() => G();
                }
                class Eight { [Xunit.Fact] void Check() => Levels.G(); }
                class Nine { [Xunit.Fact] void Check() => Levels.H(); }
            }
            """);
        File.WriteAllText(Path.Combine(fixture.Root, "Guide.md"), "---\nsharpdeps:\n  symbols:\n    - documentationId: M:Library.Read\n---\n");
        await fixture.Restore(token);
        using var writer = IndexWriter.Open(fixture.Root, options.IndexPath, options.WorkspaceUuid, true);
        (await CliIndexer.BuildForPublicationAsync(options, null, token)).Publish(writer, token);

        using var output = new StringWriter();
        var exit = await CliApplication.RunAsync(["relations", "--impact", "Library.Read", "--json", "--root", fixture.Root],
            output, TextWriter.Null, token);
        Assert.True(exit == 0, output.ToString());
        var result = JsonElement.Parse(output.ToString());
        Assert.Equal(["Sales.Direct", "Sales.Integration", "Sales.Contract", "Sales.Eight"],
            result.GetProperty("affectedTests").Deserialize<string[]>()!);
        Assert.Equal(["GET /prices", "GET /orders"], result.GetProperty("affectedEndpoints").Deserialize<string[]>()!);
        Assert.Equal(["Guide.md"], result.GetProperty("affectedDocs").Deserialize<string[]>()!);
        Assert.False(result.GetProperty("truncated").GetBoolean());

        using var session = new IndexToolSession(options.IndexPath);
        var batch = JsonSerializer.SerializeToElement(new { workspaceUuid = options.WorkspaceUuid, mode = "impact",
            symbols = new[] { "Library/Library.cs", "Sales.Api.Unrelated" } });
        var combined = JsonElement.Parse(session.Query(fixture.Root, "relations", batch, token: token));
        Assert.Equal(["Sales.Contract", "Sales.Direct", "Sales.Eight", "Sales.Integration", "Sales.Unused"],
            combined.GetProperty("affectedTests").Deserialize<string[]>()!.Order());
        var limited = JsonSerializer.SerializeToElement(new { workspaceUuid = options.WorkspaceUuid,
            mode = "impact", symbol = "Library.Read", limit = 1 });
        var shortList = JsonElement.Parse(session.Query(fixture.Root, "relations", limited, token: token));
        Assert.True(shortList.GetProperty("truncated").GetBoolean());
        Assert.Equal("Sales.Direct", Assert.Single(shortList.GetProperty("affectedTests").EnumerateArray()).GetString());
    }
}
