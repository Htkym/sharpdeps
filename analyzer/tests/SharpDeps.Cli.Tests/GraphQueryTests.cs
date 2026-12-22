namespace SharpDeps.Cli.Tests;

using System.Text.Json;
using SharpDeps.Index;
using Xunit;

public sealed partial class IncrementalSyncTests
{
    [Fact]
    public async Task DirtyDeclarationsFollowTheirSignatureAndReportStaleCallersWithoutChangingTheIndex()
    {
        using var fixture = new Fixture();
        var token = TestContext.Current.CancellationToken;
        var options = fixture.Options;
        var app = Path.Combine(fixture.Root, "App");
        File.WriteAllText(Path.Combine(app, "App.csproj"), """
            <Project Sdk="Microsoft.NET.Sdk.Razor">
              <PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>
              <ItemGroup><FrameworkReference Include="Microsoft.AspNetCore.App" /></ItemGroup>
            </Project>
            """);
        var code = Path.Combine(app, "App.cs");
        var markup = Path.Combine(app, "Page.razor");
        File.WriteAllText(code, """
            namespace App;
            public class Service
            {
                public int Read(int x) => x;
                public string Read(string x) => x;
                public string Read(ref string x) => x;
                public int Read<T>(int x) => x;
            }
            public partial class Page { public string Label() => "one"; public string LabelDetails() => "two"; }
            public class OtherPage { public string Label() => "other"; }
            """);
        File.WriteAllText(markup, "@page \"/prices\"\n<p>@Label()</p>\n@code { public int Count() => 1; }\n");
        await fixture.Restore(token);
        using var writer = IndexWriter.Open(fixture.Root, options.IndexPath, options.WorkspaceUuid, true);
        (await CliIndexer.BuildForPublicationAsync(options, null, token)).Publish(writer, token);
        using var session = new IndexToolSession(options.IndexPath);
        Assert.Contains("App.Page.Label", Query("inspect", "Page.Label").GetProperty("text").GetString());
        var ambiguous = Assert.Throws<IndexStoreException>(() => Query("inspect", "Service.Read"));
        Assert.Equal("SYMBOL_AMBIGUOUS", ambiguous.Code);
        var matches = Query("locate", "App.Service.Read");
        var id = "#" + matches.GetProperty("results").EnumerateArray().Single(s => s.GetProperty("startLine").GetInt32() == 6)
            .GetProperty("sid").GetInt32();
        var generic = "#" + matches.GetProperty("results").EnumerateArray().Single(s => s.GetProperty("startLine").GetInt32() == 7)
            .GetProperty("sid").GetInt32();
        File.WriteAllText(code, """
            namespace App;
            class Other { public string Read(ref string x) => "wrong"; }
            public class Service
            {
                public string Read(string x) => "other overload";
                public int Read(int x) => 42;
                public string Read(ref string x)
                {
                    return "changed";
                }
                public int Read<T>(int x) => 6;
            }
            public partial class Page { public string Label() => "two"; }
            """);
        File.WriteAllText(markup, "@page \"/prices\"\n\n<p>@Label()</p>\n@code {\n    public int Count() => 7;\n}\n");
        foreach (var tool in new[] { "locate", "inspect" })
        {
            var summary = Query(tool, id, false).GetProperty("text").GetString();
            Assert.Contains("[stale-lines]", summary);
            Assert.DoesNotContain("changed", summary);
        }
        foreach (var tool in new[] { "read", "inspect" })
        {
            using var editor = File.OpenHandle(code, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
            var result = Query(tool, id);
            var text = result.GetProperty("text").GetString();
            Assert.Contains("[dirty-remapped: run sync to refresh callers]", text);
            Assert.Contains("App/App.cs:7-10", text);
            Assert.Contains("return \"changed\";", text);
            Assert.DoesNotContain("other overload", text);
            Assert.Equal(7, result.GetProperty("results")[0].GetProperty("startLine").GetInt32());
            Assert.Equal(matches.GetProperty("epoch").GetInt64(), result.GetProperty("epoch").GetInt64());
        }
        var page = Query("inspect", "App.Page").GetProperty("text").GetString();
        Assert.Contains("@Label()", page);
        Assert.Contains("App/App.cs:13-13", page);
        var count = Query("read", "App.Page.Count").GetProperty("text").GetString();
        Assert.Contains("Page.razor:5-5", count);
        Assert.Contains("=> 7;", count);
        Assert.Contains("Read<T>(int x) => 6;", Query("read", generic).GetProperty("text").GetString());
        var stamp = File.GetLastWriteTimeUtc(code);
        File.WriteAllText(code,File.ReadAllText(code).Replace("changed","another"));
        File.SetLastWriteTimeUtc(code,stamp);
        Assert.Contains("return \"another\";", Query("read", id).GetProperty("text").GetString());

        File.WriteAllText(code, "namespace App; class Service { public string Read(string x) => \"wrong\"; }");
        var deleted = Query("read", id).GetProperty("text").GetString();
        Assert.Contains("[stale-lines]", deleted);
        Assert.DoesNotContain("wrong", deleted);

        JsonElement Query(string tool, string name, bool trusted = true) => JsonElement.Parse(session.Query(fixture.Root, tool,
            JsonSerializer.SerializeToElement(new { workspaceUuid = options.WorkspaceUuid,
                queries = new[] { name }, targets = new[] { name }, trusted }), true, token));
    }

    [Fact]
    public async Task DirtyOverloadsKeepTheNamespaceOfTheParameterType()
    {
        using var fixture = new Fixture();
        var token = TestContext.Current.CancellationToken;
        var options = fixture.Options;
        var file = Path.Combine(fixture.Root, "App/App.cs");
        const string left = "    public string Find(Left.Item value) => \"left\";\n";
        const string right = "    public string Find(Right.Item value) => \"right\";\n";
        const string prefix = "namespace Left { public class Item {} }\nnamespace Right { public class Item {} }\nclass App {\n";
        File.WriteAllText(file, prefix + left + right + "}");
        await fixture.Restore(token);
        using var writer = IndexWriter.Open(fixture.Root, options.IndexPath, options.WorkspaceUuid, true);
        (await CliIndexer.BuildForPublicationAsync(options, null, token)).Publish(writer, token);
        using var session = new IndexToolSession(options.IndexPath);
        var located = JsonElement.Parse(session.Query(fixture.Root, "locate", JsonSerializer.SerializeToElement(
            new { workspaceUuid = options.WorkspaceUuid, queries = new[] { "App.Find" } }), true, token));
        var id = "#" + located.GetProperty("results").EnumerateArray().Single(s => s.GetProperty("startLine").GetInt32() == 4)
            .GetProperty("sid").GetInt32();
        string Read() => session.Query(fixture.Root, "read", JsonSerializer.SerializeToElement(
            new { workspaceUuid = options.WorkspaceUuid, targets = new[] { id }, trusted = true }), token: token);
        File.WriteAllText(file, prefix + right + "}");
        var missing = Read();
        Assert.Contains("[stale-lines]", missing);
        Assert.DoesNotContain("right", missing);
        File.WriteAllText(file, prefix + right.Replace("Right.Item", "global::Item") + "}\nclass Item {}");
        Assert.Contains("[stale-lines]", Read());
        File.WriteAllText(file, prefix + right + left + "}");
        Assert.Contains(left.Trim(), Read());
    }

    [Fact]
    public async Task InspectChecksTheCallSiteOnEachRequestEvenWhenTheCalleeHasNotChanged()
    {
        using var fixture = new Fixture();
        var token = TestContext.Current.CancellationToken;
        var options = fixture.Options;
        var file = Path.Combine(fixture.Root, "App/App.cs");
        var body = File.ReadAllText(file);
        File.WriteAllText(file, body + "\n");
        var stamp = File.GetLastWriteTimeUtc(file);
        await fixture.Restore(token);
        using var writer = IndexWriter.Open(fixture.Root, options.IndexPath, options.WorkspaceUuid, true);
        (await CliIndexer.BuildForPublicationAsync(options, null, token)).Publish(writer, token);
        using var session = new IndexToolSession(options.IndexPath);
        string Inspect() => session.Query(fixture.Root, "inspect", JsonSerializer.SerializeToElement(
            new { workspaceUuid = options.WorkspaceUuid, queries = new[] { "Library.Read" }, trusted = true }), token: token);
        var fresh = Inspect();
        Assert.Contains("App/App.cs:1", fresh);
        Assert.DoesNotContain("[stale-lines]", fresh);
        File.WriteAllText(file, "\n" + body);
        File.SetLastWriteTimeUtc(file, stamp);
        Assert.Contains("App/App.cs:1 [stale-lines]", Inspect());
        File.WriteAllText(file, body + "\n");
        Assert.Equal(fresh, Inspect());
    }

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
                interface IRoot { }
                interface IHandler : IRoot { int Run(); int Other(); }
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
                class Base { }
                class Derived : Base
                {
                    public static void One() { }
                    public static void Two() { }
                }
                class Inherited { [Xunit.Fact] void Check() => Derived.Two(); }
            }
            """);
        File.WriteAllText(Path.Combine(fixture.Root, "Guide.md"), "---\nsharpdeps:\n  symbols:\n    - documentationId: M:Library.Read\n---\n");
        File.WriteAllLines(Path.Combine(fixture.Root, "App/Routes.cs"),
            ["class Routes {", .. Enumerable.Range(0, 60).Select(i =>
                $"[Microsoft.AspNetCore.Mvc.HttpGet(\"many/screens/inventory/catalog/item/{i}\")] public int Route{i}() => {i};"), "}"]);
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
        Assert.Equal(["Sales.Inherited"], Tests("Sales.Base", "Sales.Derived.One"));
        Assert.Equal(["Sales.Inherited"], Tests("Sales.Derived.One", "Sales.Base"));
        Assert.DoesNotContain("Sales.Different", Tests("Sales.Handler"));
        Assert.Contains("Sales.Different", Tests("Sales.IRoot"));
        Assert.Contains("Sales.Different", Tests("Sales.Handler", "Sales.IRoot"));

        var crowded = JsonSerializer.SerializeToElement(new { workspaceUuid = options.WorkspaceUuid, mode = "impact",
            symbols = new[] { "App/Routes.cs", "Library.Read" } });
        var compact = session.Query(fixture.Root, "relations", crowded, token: token);
        Assert.True(System.Text.Encoding.UTF8.GetByteCount(compact) <= 2048);
        var preview = JsonElement.Parse(compact);
        Assert.True(preview.GetProperty("truncated").GetBoolean());
        Assert.Contains("Sales.Direct", preview.GetProperty("affectedTests").Deserialize<string[]>()!);
        Assert.NotEmpty(preview.GetProperty("affectedEndpoints").EnumerateArray());
        Assert.Equal(["Guide.md"], preview.GetProperty("affectedDocs").Deserialize<string[]>()!);

        File.Move(Path.Combine(fixture.Root, "Guide.md"), Path.Combine(fixture.Root, "Renamed.md"));
        using var executor = new CoordinatorExecutor(writer);
        var update = IncrementalSyncPlanner.Plan(new(options, false), token);
        (await executor.BuildAsync(update, token)).Publish(writer, token);
        var latest = JsonElement.Parse(session.Query(fixture.Root, "relations", batch, token: token));
        Assert.Equal(["Renamed.md"], latest.GetProperty("affectedDocs").Deserialize<string[]>()!);

        string[] Tests(params string[] symbols)
        {
            var query = JsonSerializer.SerializeToElement(new { workspaceUuid = options.WorkspaceUuid, mode = "impact", symbols });
            var impact = JsonElement.Parse(session.Query(fixture.Root, "relations", query, token: token));
            return impact.GetProperty("affectedTests").Deserialize<string[]>()!;
        }
    }
}
