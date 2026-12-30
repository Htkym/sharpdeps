namespace SharpDeps.Cli.Tests;

public sealed partial class IncrementalSyncTests
{
    [Fact]
    public async Task CallerEvidenceSeparatesBoundEdgesFromNameMatchesAcrossUpdates()
    {
        File.WriteAllText(AppSourcePath, """
            interface IStore { void Save(); }
            class Store : IStore { public void Save() {} public void Load() {} }
            class Entry
            {
                void Direct(Store store) { store.Save(); store.Save(); }
                void Indirect(IStore store) => store.Save();
                void Late(dynamic receiver) => receiver.Save();
                [Fact] void Test(dynamic receiver) { receiver.Save(); new Store().Save(); }
            }
            class FactAttribute : System.Attribute { }
            """);
        using var writer = await RestoreAndOpenWriterAsync();
        await PublishInitialAsync(writer, token);
        using var session = new IndexToolSession(options.IndexPath);
        JsonElement Query(string tool, string name, bool includeTests = false) => JsonElement.Parse(session.Query(Root, tool,
            JsonSerializer.SerializeToElement(new { workspaceUuid = options.WorkspaceUuid, queries = new[] { name },
                symbol = name, includeTests, direction = "incoming", edgeKinds = new[] { "calls" } }), true, token));
        static JsonElement Evidence(JsonElement reply) => reply.GetProperty("results")[0].GetProperty("callerEvidence");

        var result = Query("inspect", "Store.Save");
        var evidence = Evidence(result);
        Assert.Equal(1, evidence.GetProperty("directCallers").GetInt32());
        Assert.Equal(1, evidence.GetProperty("interfaceCallers").GetInt32());
        Assert.Equal(1, evidence.GetProperty("dynamicNameMatches").GetInt32());
        Assert.Contains("App/App.cs:6", result.GetProperty("text").GetString());
        Assert.DoesNotContain("<- calls Entry.Late", result.GetProperty("text").GetString());
        var withTests = Evidence(Query("inspect", "Store.Save", true));
        Assert.Equal(2, withTests.GetProperty("directCallers").GetInt32());
        Assert.Equal(2, withTests.GetProperty("dynamicNameMatches").GetInt32());
        Assert.Equal(0, Evidence(Query("locate", "Store.Load")).GetProperty("dynamicNameMatches").GetInt32());

        using var executor = new CoordinatorExecutor(writer);
        File.WriteAllText(AppSourcePath, File.ReadAllText(AppSourcePath).Replace("=> receiver.Save()", "=> receiver.Load()"));
        Assert.True(Evidence(Query("inspect", "Store.Save")).GetProperty("examples")[0].GetProperty("staleLines").GetBoolean());
        await PublishOnceAsync(writer, executor);
        Assert.Equal(0, Evidence(Query("inspect", "Store.Save")).GetProperty("dynamicNameMatches").GetInt32());
        var load = Evidence(Query("relations", "Store.Load"));
        Assert.Equal(0, load.GetProperty("directCallers").GetInt32());
        Assert.Equal(1, load.GetProperty("dynamicNameMatches").GetInt32());

        File.AppendAllText(AppSourcePath, "\nclass Bad { void Run(Store store) => store.Save(123); }");
        await PublishOnceAsync(writer, executor);
        var invalid = Evidence(Query("inspect", "Store.Save"));
        Assert.Equal(1, invalid.GetProperty("unresolvedNameMatches").GetInt32());
        Assert.Equal(1, invalid.GetProperty("directCallers").GetInt32());
    }

    [Fact]
    public async Task DirtyDiagnosticsReportOnlyTheSelectedMemberAndLeaveTheIndexUntouched()
    {
        const string initial = """
            namespace Shop;
            class Store
            {
                int Before() => 1;
                int After() => 2;
                int Keep() => 3; int Over(int value) => value; int Over(string value) => value.Length;
                int Save() => Before() + Keep() + Library.Read() + Over(1); int Other() => 0;
            }
            """;
        File.WriteAllText(AppSourcePath, initial);
        using (var writer = await RestoreAndOpenWriterAsync()) await PublishInitialAsync(writer, token);
        var digest = SHA256.HashData(File.ReadAllBytes(options.IndexPath));
        var denied = await Inspect(5, "--include-diagnostics");
        Assert.Equal("WORKSPACE_UNTRUSTED", denied.GetProperty("errors")[0].GetProperty("code").GetString());
        var clean = await Inspect(0, "--include-diagnostics", "--trusted");
        Assert.Contains("diagnostics: clean (synced epoch 1)", clean.GetProperty("text").GetString());

        var dirty = initial.Replace("=> Before() + Keep() + Library.Read() + Over(1); int Other() => 0;",
            """{ int value = "bad"; return After() + Keep() + Library.Read() + Over("x"); } int Other() => Missing;""");
        File.WriteAllText(AppSourcePath, dirty);
        var basic = await Inspect(0, "--trusted");
        Assert.DoesNotContain("dirty_diagnostics", basic.GetProperty("text").GetString());
        using (var session = new IndexToolSession(options.IndexPath))
        await using (var owner = new CliCoordinator(OpenWriter()))
        {
            owner.SemanticSession!.Prepare(options, token);
            var pending = new Lazy<Task<CliCoordinator?>>(() => Task.FromResult<CliCoordinator?>(owner));
            _ = pending.Value;
            var host = CliArguments.Parse(["mcp", "--root", Root, "--trusted"]);
            var workspace = CliWorkspace.Resolve(host);
            var request = JsonElement.Parse("""{"queries":["Store.Save"],"includeDiagnostics":true}""");
            var blocked = await CliApplication.CallAsync(CliArguments.Parse(["mcp"]), workspace, "inspect", request, token, session);
            Assert.True(blocked.Error);
            Assert.StartsWith("WORKSPACE_UNTRUSTED", blocked.Text);
            await using var adapter = new SharpDeps.Mcp.McpQueryAdapter((name, input, ct) =>
                CliApplication.CallAsync(host, workspace, name, input, ct, session, pending));
            var reply = await adapter.CallAsync("inspect", request, token);
            Assert.False(reply.Error, reply.Text);
            Assert.Contains("## dirty_diagnostics", reply.Text);
            Assert.Contains("Error CS0029 App/App.cs:7:", reply.Text);
            Assert.DoesNotContain("CS0103", reply.Text);
            Assert.Contains("+calls Shop.Store.After", reply.Text);
            Assert.Contains("-calls Shop.Store.Before", reply.Text);
            Assert.Contains("+calls Shop.Store.Over", reply.Text);
            Assert.Contains("-calls Shop.Store.Over", reply.Text);
            Assert.DoesNotContain("calls Shop.Store.Keep", reply.Text.Split("facets:")[0]);
            Assert.DoesNotContain("calls Library.Read", reply.Text.Split("facets:")[0]);

            File.WriteAllText(AppSourcePath, dirty.Replace("int value = \"bad\";", string.Concat(
                Enumerable.Range(1, 24).Select(i => $"int value{i} = \"bad\";"))));
            var repeated = await adapter.CallAsync("inspect", request, token);
            Assert.False(repeated.Error, repeated.Text);
            Assert.Equal(20, repeated.Text.Split("Error CS0029").Length - 1);
            File.WriteAllText(AppSourcePath, dirty.Replace("int value = \"bad\";", "int unused = 1;"));
            var warning = await Inspect(0, "--include-diagnostics", "--trusted");
            Assert.Contains("Warning CS0219", warning.GetProperty("text").GetString());
            File.WriteAllText(AppSourcePath, initial);
            var restored = await adapter.CallAsync("inspect", request, token);
            Assert.Contains("diagnostics: clean (synced epoch 1)", restored.Text);
        }
        Assert.Equal(digest, SHA256.HashData(File.ReadAllBytes(options.IndexPath)));
        using var current = OpenReader(token);
        Assert.Equal(1, current.Generation);

        async Task<JsonElement> Inspect(int expected, params string[] flags)
        {
            using var output = new StringWriter();
            var exit = await CliApplication.RunAsync(["inspect", "Store.Save", "--root", Root, "--json", ..flags],
                output, TextWriter.Null, token);
            Assert.True(exit == expected, output.ToString());
            return JsonElement.Parse(output.ToString());
        }
    }

    [Fact]
    public void DiagnosticTimeoutIsDistinctFromRequestCancellation()
    {
        var failure = Assert.Throws<CliFailure>(() => DirtyDiagnosticEvaluator.WithinDeadline(ct =>
        {
            Assert.True(ct.WaitHandle.WaitOne(TimeSpan.FromSeconds(5)));
            return "late";
        }, token));
        Assert.Equal("QUERY_TIMEOUT", failure.Code);
        using var caller = new CancellationTokenSource();
        caller.Cancel();
        Assert.Throws<OperationCanceledException>(() => DirtyDiagnosticEvaluator.WithinDeadline(_ => "late", caller.Token));
    }

    [Fact]
    public async Task DirtyDeclarationsFollowTheirSignatureAndReportStaleCallersWithoutChangingTheIndex()
    {
        var app = CreateRazorApp();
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
        using var writer = await RestoreAndOpenWriterAsync();
        await PublishInitialAsync(writer, token);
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

        JsonElement Query(string tool, string name, bool trusted = true) => JsonElement.Parse(session.Query(Root, tool,
            JsonSerializer.SerializeToElement(new { workspaceUuid = options.WorkspaceUuid,
                queries = new[] { name }, targets = new[] { name }, trusted }), true, token));
    }

    [Fact]
    public async Task DirtyOverloadsKeepTheNamespaceOfTheParameterType()
    {
        const string left = "    public string Find(Left.Item value) => \"left\";\n";
        const string right = "    public string Find(Right.Item value) => \"right\";\n";
        const string prefix = "namespace Left { public class Item {} }\nnamespace Right { public class Item {} }\nclass App {\n";
        File.WriteAllText(AppSourcePath, prefix + left + right + "}");
        using var writer = await RestoreAndOpenWriterAsync();
        await PublishInitialAsync(writer, token);
        using var session = new IndexToolSession(options.IndexPath);
        var located = JsonElement.Parse(session.Query(Root, "locate", JsonSerializer.SerializeToElement(
            new { workspaceUuid = options.WorkspaceUuid, queries = new[] { "App.Find" } }), true, token));
        var id = "#" + located.GetProperty("results").EnumerateArray().Single(s => s.GetProperty("startLine").GetInt32() == 4)
            .GetProperty("sid").GetInt32();
        string Read() => session.Query(Root, "read", JsonSerializer.SerializeToElement(
            new { workspaceUuid = options.WorkspaceUuid, targets = new[] { id }, trusted = true }), token: token);
        File.WriteAllText(AppSourcePath, prefix + right + "}");
        var missing = Read();
        Assert.Contains("[stale-lines]", missing);
        Assert.DoesNotContain("right", missing);
        File.WriteAllText(AppSourcePath, prefix + right.Replace("Right.Item", "global::Item") + "}\nclass Item {}");
        Assert.Contains("[stale-lines]", Read());
        File.WriteAllText(AppSourcePath, prefix + right + left + "}");
        Assert.Contains(left.Trim(), Read());
    }

    [Fact]
    public async Task InspectChecksTheCallSiteOnEachRequestEvenWhenTheCalleeHasNotChanged()
    {
        var body = File.ReadAllText(AppSourcePath);
        File.WriteAllText(AppSourcePath, body + "\n");
        var stamp = File.GetLastWriteTimeUtc(AppSourcePath);
        using var writer = await RestoreAndOpenWriterAsync();
        await PublishInitialAsync(writer, token);
        using var session = new IndexToolSession(options.IndexPath);
        string Inspect() => session.Query(Root, "inspect", JsonSerializer.SerializeToElement(
            new { workspaceUuid = options.WorkspaceUuid, queries = new[] { "Library.Read" }, trusted = true }), token: token);
        var fresh = Inspect();
        Assert.Contains("App/App.cs:1", fresh);
        Assert.DoesNotContain("[stale-lines]", fresh);
        File.WriteAllText(AppSourcePath, "\n" + body);
        File.SetLastWriteTimeUtc(AppSourcePath, stamp);
        Assert.Contains("App/App.cs:1 [stale-lines]", Inspect());
        File.WriteAllText(AppSourcePath, body + "\n");
        Assert.Equal(fresh, Inspect());
    }

    [Fact]
    public async Task ImpactFindsOnlyReachableTestClassesRoutesAndDocuments()
    {
        File.WriteAllText(AppSourcePath, """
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
        File.WriteAllText(GuidePath, "---\nsharpdeps:\n  symbols:\n    - documentationId: M:Library.Read\n---\n");
        File.WriteAllLines(Path.Combine(Root, "App/Routes.cs"),
            ["class Routes {", .. Enumerable.Range(0, 60).Select(i =>
                $"[Microsoft.AspNetCore.Mvc.HttpGet(\"many/screens/inventory/catalog/item/{i}\")] public int Route{i}() => {i};"), "}"]);
        using var writer = await RestoreAndOpenWriterAsync();
        await PublishInitialAsync(writer, token);

        using var output = new StringWriter();
        var exit = await CliApplication.RunAsync(["relations", "--impact", "Library.Read", "--json", "--root", Root],
            output, TextWriter.Null, token);
        Assert.True(exit == 0, output.ToString());
        var result = JsonElement.Parse(output.ToString());
        Assert.Equal(["Sales.Direct", "Sales.Integration", "Sales.Contract", "Sales.Eight"],
            result.GetProperty("affectedTests").Deserialize<string[]>()!);
        Assert.Equal(["GET /prices", "GET /orders"], result.GetProperty("affectedEndpoints").Deserialize<string[]>()!);
        Assert.Equal(["Guide.md"], result.GetProperty("affectedDocs").Deserialize<string[]>()!);
        Assert.False(result.GetProperty("truncated").GetBoolean());
        Assert.Equal(1,result.GetProperty("hops").GetProperty("Sales.Direct").GetInt32());
        Assert.Equal(8,result.GetProperty("hops").GetProperty("Sales.Eight").GetInt32());

        using var session = new IndexToolSession(options.IndexPath);
        var batch = JsonSerializer.SerializeToElement(new { workspaceUuid = options.WorkspaceUuid, mode = "impact",
            symbols = new[] { "Library/Library.cs", "Sales.Api.Unrelated" } });
        var combined = JsonElement.Parse(session.Query(Root, "relations", batch, token: token));
        Assert.Equal(["Sales.Contract", "Sales.Direct", "Sales.Eight", "Sales.Integration", "Sales.Unused"],
            combined.GetProperty("affectedTests").Deserialize<string[]>()!.Order());
        var limited = JsonSerializer.SerializeToElement(new { workspaceUuid = options.WorkspaceUuid,
            mode = "impact", symbol = "Library.Read", limit = 1 });
        var shortList = JsonElement.Parse(session.Query(Root, "relations", limited, token: token));
        Assert.True(shortList.GetProperty("truncated").GetBoolean());
        Assert.Equal("Sales.Direct", Assert.Single(shortList.GetProperty("affectedTests").EnumerateArray()).GetString());
        var sameClass = JsonSerializer.SerializeToElement(new { workspaceUuid = options.WorkspaceUuid,
            mode = "impact", symbols = new[] { "Sales.Direct.Read", "Sales.Direct.AlsoRead" }, limit = 1 });
        var distinct = JsonElement.Parse(session.Query(Root, "relations", sameClass, token: token));
        Assert.Equal("Sales.Direct", Assert.Single(distinct.GetProperty("affectedTests").EnumerateArray()).GetString());
        Assert.False(distinct.GetProperty("truncated").GetBoolean());
        var id = "#" + JsonElement.Parse(session.Query(Root, "locate", JsonSerializer.SerializeToElement(
            new { workspaceUuid = options.WorkspaceUuid, queries = new[] { "Sales.Direct.Read" }, includeTests = true }), true, token))
            .GetProperty("results")[0].GetProperty("sid").GetInt32();
        Assert.Contains("Sales.Direct", Tests(id));
        var hidden = JsonSerializer.SerializeToElement(new { workspaceUuid = options.WorkspaceUuid, symbol = id });
        Assert.Equal("SYMBOL_NOT_FOUND", Assert.Throws<IndexStoreException>(() =>
            session.Query(Root, "relations", hidden, token: token)).Code);
        Assert.Equal(["Sales.Inherited"], Tests("Sales.Base", "Sales.Derived.One"));
        Assert.Equal(["Sales.Inherited"], Tests("Sales.Derived.One", "Sales.Base"));
        Assert.DoesNotContain("Sales.Different", Tests("Sales.Handler"));
        Assert.Contains("Sales.Different", Tests("Sales.IRoot"));
        Assert.Contains("Sales.Different", Tests("Sales.Handler", "Sales.IRoot"));

        var crowded = JsonSerializer.SerializeToElement(new { workspaceUuid = options.WorkspaceUuid, mode = "impact",
            symbols = new[] { "App/Routes.cs", "Library.Read" } });
        var compact = session.Query(Root, "relations", crowded, token: token);
        Assert.True(System.Text.Encoding.UTF8.GetByteCount(compact) <= 2048);
        var preview = JsonElement.Parse(compact);
        Assert.True(preview.GetProperty("truncated").GetBoolean());
        var previewTests = preview.GetProperty("affectedTests").Deserialize<string[]>()!;
        Assert.Contains("Sales.Direct", previewTests);
        Assert.DoesNotContain("Sales.Eight", previewTests);
        Assert.NotEmpty(preview.GetProperty("affectedEndpoints").EnumerateArray());
        Assert.Equal(["Guide.md"], preview.GetProperty("affectedDocs").Deserialize<string[]>()!);

        File.Move(GuidePath, Path.Combine(Root, "Renamed.md"));
        using var executor = new CoordinatorExecutor(writer);
        var update = IncrementalSyncPlanner.Plan(new(options, false), token);
        (await executor.BuildAsync(update, token)).Publish(writer, token);
        var latest = JsonElement.Parse(session.Query(Root, "relations", batch, token: token));
        Assert.Equal(["Renamed.md"], latest.GetProperty("affectedDocs").Deserialize<string[]>()!);

        Assert.Equal(["Sales.Unused"], Tests("sales.api.unrelated"));
        File.WriteAllText(AppSourcePath, File.ReadAllText(AppSourcePath).Replace("public static int Unrelated() => 1;",
            "public static int Unrelated() => 1; public static int Unrelated(int value) => value;"));
        await PublishOnceAsync(writer, executor);
        Assert.Equal("SYMBOL_AMBIGUOUS", Assert.Throws<IndexStoreException>(() => Tests("Sales.Api.Unrelated")).Code);

        string[] Tests(params string[] symbols)
        {
            var query = JsonSerializer.SerializeToElement(new { workspaceUuid = options.WorkspaceUuid, mode = "impact", symbols });
            var impact = JsonElement.Parse(session.Query(Root, "relations", query, token: token));
            return impact.GetProperty("affectedTests").Deserialize<string[]>()!;
        }
    }
}
