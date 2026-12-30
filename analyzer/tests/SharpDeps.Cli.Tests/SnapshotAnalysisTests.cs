namespace SharpDeps.Cli.Tests;

public sealed partial class IncrementalSyncTests
{
    private async Task<JsonElement> Analyze(params string[] args)
    {
        using var output = new StringWriter();
        var status = await CliApplication.RunAsync([.. args, "--trusted", "--root", Root, "--json"], output, TextWriter.Null, token);
        Assert.True(status == 0, output.ToString());
        return JsonElement.Parse(output.ToString());
    }

    [Fact]
    public async Task SnapshotAnalysisComparesContractsAndCallsAcrossSavedGenerations()
    {
        File.WriteAllText(Path.Combine(Root, "Guide.md"), "# Clients\n\nCall `Library.Read` to load a value.\n");
        File.WriteAllText(LibrarySourcePath, """
            public static class Library {
                public static int Read(int n = 1) => n;
                public static int Other() => 2;
            }
            """);
        var project = Path.ChangeExtension(AppSourcePath, ".csproj");
        File.WriteAllText(project, File.ReadAllText(project).Replace("</ItemGroup>",
            """<FrameworkReference Include="Microsoft.AspNetCore.App" /></ItemGroup>"""));
        File.WriteAllText(AppSourcePath, """
            using Microsoft.AspNetCore.Builder;
            using Microsoft.AspNetCore.Routing;
            using Microsoft.AspNetCore.SignalR;
            using Microsoft.Extensions.DependencyInjection;
            public class A {}
            public class B : A {}
            public class Updates : Hub {}
            class App {
                int Use() => Library.Read();
                object Make() => new A();
                void Configure(IServiceCollection services, IEndpointRouteBuilder app) {
                    services.AddScoped<A, B>();
                    app.MapPost("/before", (IHubContext<Updates> hub) => hub.Clients.All.SendAsync("ok"));
                }
            }
            namespace Core { class Orders { void Use() => Data.Store.Run(); public static void Notify() {} } }
            namespace Data { class Store { public static void Run() {} } }
            """);
        using var writer = await RestoreAndOpenWriterAsync();
        await PublishInitialAsync(writer, token);
        var route = await Analyze("context-pack", "/before", "--edge-kind", "uses_hub_context");
        var evidence = route.GetProperty("items").EnumerateArray().ToArray();
        var hub = Assert.Single(evidence, row => row.GetProperty("kind").GetString() == "hub");
        Assert.Equal("uses_hub_context", hub.GetProperty("edgeKind").GetString());
        Assert.Contains("class Updates : Hub", hub.GetProperty("text").GetString());
        Assert.DoesNotContain(evidence, row => row.GetProperty("kind").GetString() == "maps_route");
        var heading = Assert.Single((await Analyze("locate", "Clients")).GetProperty("results").EnumerateArray(),
            item => item.GetProperty("kind").GetString() == "section");
        var section = await Analyze("context-pack", "#" + heading.GetProperty("sid").GetInt32());
        Assert.Equal((await Analyze("context-pack", "Guide.md#clients")).GetProperty("items").GetRawText(),
            section.GetProperty("items").GetRawText());
        var file = (await Analyze("locate", "Library/Library.cs")).GetProperty("results")[0];
        var byFile = await Analyze("impact", "#" + file.GetProperty("sid").GetInt32());
        Assert.Equal((await Analyze("impact", "Library/Library.cs")).GetProperty("items").GetRawText(),
            byFile.GetProperty("items").GetRawText());
        var document = await Analyze("read", "Guide.md");
        Assert.Contains("Call", document.GetProperty("text").GetString());
        var links = await Analyze("context-pack", "Library.Read", "--edge-kind", "mentions_symbol");
        var mention = Assert.Single(links.GetProperty("items").EnumerateArray(), i => i.GetProperty("kind").GetString() == "document");
        Assert.Equal("mentions_symbol", mention.GetProperty("edgeKind").GetString());
        Assert.DoesNotContain(links.GetProperty("items").EnumerateArray(), i => i.GetProperty("kind").GetString() == "calls");
        await Analyze("snapshot", "before");
        using var executor = new CoordinatorExecutor(writer);
        File.WriteAllText(LibrarySourcePath, "\n\n" + File.ReadAllText(LibrarySourcePath));
        await PublishOnceAsync(writer, executor);
        Assert.Empty((await Analyze("diff", "--from", "before")).GetProperty("changes").EnumerateArray());
        File.WriteAllText(LibrarySourcePath, File.ReadAllText(LibrarySourcePath).Replace("n = 1", "n = 2"));
        File.WriteAllText(AppSourcePath, File.ReadAllText(AppSourcePath).Replace("Library.Read", "Library.Other")
            .Replace("new A", "new B").Replace("AddScoped", "AddSingleton").Replace("/before", "/after")
            .Replace("Run() {}", "Run() { Core.Orders.Notify(); }"));
        await PublishOnceAsync(writer, executor);
        await Analyze("snapshot", "after");
        File.Delete(AppSourcePath);
        var diff = await Analyze("diff", "--from", "before", "--to", "after");
        var changes = diff.GetProperty("changes").EnumerateArray().ToArray();
        Assert.Contains(changes, c => c.GetProperty("change").GetString() == "defaultChanged");
        Assert.Contains(changes, c => c.GetProperty("change").GetString() == "removed" && c.GetProperty("kind").GetString() == "calls"
            && c.GetProperty("target").GetString() == "Library.Read");
        Assert.Contains(changes, c => c.GetProperty("change").GetString() == "added" && c.GetProperty("kind").GetString() == "calls"
            && c.GetProperty("target").GetString() == "Library.Other");
        Assert.Contains(changes, c => c.GetProperty("kind").GetString() == "constructs" && c.GetProperty("change").GetString() == "added");
        var deltas = changes.Select(c => (c.GetProperty("kind").GetString(), c.GetProperty("change").GetString(),
            c.TryGetProperty("target", out var target) ? target.GetString() : null)).ToArray();
        Assert.Contains(("registers_scoped", "removed", "B"), deltas);
        Assert.Contains(("registers_singleton", "added", "B"), deltas);
        Assert.Contains(("maps_route", "removed", "POST /before"), deltas);
        Assert.Contains(("maps_route", "added", "POST /after"), deltas);
        Assert.Contains(("namespaceCycle", "added", null), deltas);
        Assert.Contains(diff.GetProperty("relatedDocuments").EnumerateArray(), row =>
            row.GetProperty("resolutionKind").GetString() == "HeuristicCandidate" &&
            row.GetProperty("evidenceSpan").GetProperty("filePath").GetString() == "Guide.md" &&
            row.GetProperty("evidenceSpan").GetProperty("startLine").GetInt32() == 3);
        Assert.Equal("saved", diff.GetProperty("completeness").GetProperty("freshness").GetString());
    }

    [Fact]
    public async Task SnapshotAnalysisPreservesUncertaintyAndDeterministicBudget()
    {
        File.WriteAllText(AppSourcePath, """
            file class App {
                int Use() => Library.Read();
                int Other() { int Work() => 0; return Work(); }
                void Late(dynamic obj) => obj.Read();
            }
            """);
        using var writer = await RestoreAndOpenWriterAsync();
        await PublishInitialAsync(writer, token);
        var local = await Analyze("impact", "App.Other.Work");
        Assert.DoesNotContain(Root.Replace('\\', '/'), local.GetRawText());
        var report = await Analyze("context-pack", "Library.Read");
        Assert.Equal(report.GetRawText(), (await Analyze("context-pack", "Library.Read")).GetRawText());
        var items = report.GetProperty("items").EnumerateArray().ToArray();
        Assert.Equal("declaration", items[0].GetProperty("kind").GetString());
        Assert.Contains(items, i => i.GetProperty("resolutionKind").GetString() == "VerifiedStatic" &&
            i.GetProperty("evidenceSpan").GetProperty("filePath").GetString() == "App/App.cs" &&
            i.GetProperty("evidenceSpan").GetProperty("startLine").GetInt32() == 2);
        Assert.Contains(items, i => i.GetProperty("resolutionKind").GetString() == "HeuristicCandidate");
        var one = await Analyze("context-pack", "Library.Read", "--max-chars", (items[0].GetRawText().Length + 2).ToString());
        Assert.Equal(1, one.GetProperty("completeness").GetProperty("nextOffset").GetInt32());
        Assert.Equal(items[0].GetRawText(), Assert.Single(one.GetProperty("items").EnumerateArray()).GetRawText());
        var rest = await Analyze("context-pack", "Library.Read", "--offset", "1");
        Assert.Equal(items.Skip(1).Select(i => i.GetProperty("evidenceSpan").GetRawText()),
            rest.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("evidenceSpan").GetRawText()));
        File.AppendAllText(AppSourcePath, "\n");
        var tiny = await Analyze("context-pack", "Library.Read", "--max-chars", "1");
        var coverage = tiny.GetProperty("completeness");
        Assert.Equal("stale", coverage.GetProperty("freshness").GetString());
        Assert.NotEmpty(coverage.GetProperty("partialReasons").EnumerateArray());
        Assert.True(coverage.GetProperty("truncatedCounts").GetProperty("items").GetInt32() > 0);
        Assert.Empty(tiny.GetProperty("items").EnumerateArray());
    }

    [Fact]
    public async Task SnapshotAnalysisKeepsGeneratedAndTfmOriginsSeparate()
    {
        var path = Path.Combine(Root, "Library/Library.csproj");
        File.WriteAllText(path, File.ReadAllText(path).Replace("<TargetFramework>net11.0</TargetFramework>",
            "<TargetFrameworks>net10.0;net11.0</TargetFrameworks>"));
        File.AppendAllText(LibrarySourcePath, "\n#if NET11_0\npublic class NewApi { }\n#endif\n");
        using var writer = await RestoreAndOpenWriterAsync();
        await PublishInitialAsync(writer, token);
        var diff = await Analyze("diff", "--tfm", "net10.0..net11.0");
        Assert.Contains(diff.GetProperty("changes").EnumerateArray(), c =>
            c.GetProperty("symbol").GetString() == "NewApi" && c.GetProperty("change").GetString() == "added");
        var report = await Analyze("impact", "Library.Pattern", "--tfm", "net11.0");
        var generated = report.GetProperty("items").EnumerateArray().First(i =>
            i.GetProperty("resolutionKind").GetString() == "GeneratedMapped" &&
            i.GetProperty("evidenceSpan").GetProperty("filePath").GetString()!.StartsWith("generated/") &&
            i.GetRawText().Contains("RegexGenerator"));
        Assert.DoesNotContain("net10.0", report.GetProperty("items").GetRawText());

        var file = generated.GetProperty("evidenceSpan").GetProperty("filePath").GetString()!;
        var preview = await Preview(file, "--trusted");
        var text = preview.GetProperty("generatedSource").GetString()!;
        Assert.Contains("Pattern", text);
        Assert.Equal(preview.GetProperty("contentHash").GetString(),
            Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text))));
        Assert.Equal("WORKSPACE_UNTRUSTED", (await Preview(file)).GetProperty("errors")[0].GetProperty("code").GetString());
        Assert.Equal("QUERY_ARGUMENT_INVALID", (await Preview("Library/Library.cs", "--trusted"))
            .GetProperty("errors")[0].GetProperty("code").GetString());

        async Task<JsonElement> Preview(string name, params string[] options)
        {
            var request = new { requestId = "preview", kind = "GeneratedSource", path = name, scope = new { variantIds = Array.Empty<string>() } };
            using var input = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(JsonSerializer.Serialize(request) + "\n"));
            using var output = new StringWriter();
            var host = CliArguments.Parse(["relations", "--serve-query", "--root", Root, .. options]);
            await CliApplication.ServeQueryAsync(host, input, output, token);
            return JsonElement.Parse(output.ToString());
        }
    }
}
