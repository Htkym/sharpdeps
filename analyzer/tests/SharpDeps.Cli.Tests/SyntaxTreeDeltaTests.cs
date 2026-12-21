namespace SharpDeps.Cli.Tests;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using SharpDeps.Analysis.Core.Diagnostics;
using SharpDeps.Index;
using System.Text.Json;
using Xunit;

public sealed partial class IncrementalSyncTests
{
    [Fact]
    public async Task JavaScriptChangesRefreshTheExportAndRemoveTheOldInteropCall()
    {
        using var fixture = new Fixture();
        var token = TestContext.Current.CancellationToken;
        var options = fixture.Options;
        File.WriteAllText(Path.Combine(fixture.Root, "App/App.cs"), """
            namespace Microsoft.JSInterop {
                public interface IJSRuntime { void InvokeAsync<T>(string identifier); }
            }
            class App {
                void Show(Microsoft.JSInterop.IJSRuntime js) => js.InvokeAsync<int>("refresh");
            }
            """);
        var web = Directory.CreateDirectory(Path.Combine(fixture.Root, "App/wwwroot/modules"));
        var path = Path.Combine(web.FullName, "screens.js");
        File.WriteAllText(path, "export function refresh() {}");
        File.WriteAllText(Path.Combine(fixture.Root, "ignored.js"), "export function refresh() {}");
        await fixture.Restore(token);
        using var writer = IndexWriter.Open(fixture.Root, options.IndexPath, options.WorkspaceUuid, true);
        var initial = await CliIndexer.BuildForPublicationAsync(options, null, token);
        initial.Publish(writer, token);
        Assert.Single(initial.Snapshot.Graph.Edges, e => e.Kind == "calls_js");
        File.WriteAllText(path, "export function refreshLater() {}");
        using var executor = new CoordinatorExecutor(writer);
        var delta = await executor.BuildAsync(IncrementalSyncPlanner.Plan(new(options, false), token), token);
        try
        {
            Assert.Contains(delta.Snapshot.Graph.Diagnostics!, d => d is { Code: "cli.projectCollectorsExtracted", Count: 0 });
            delta.Publish(writer, token);
            delta.AdoptCommittedState!();
        }
        finally { delta.DiscardPreparedState!(); }
        using var reader = IndexReader.Open(options.IndexPath, options.WorkspaceUuid, token);
        Assert.DoesNotContain(reader.Snapshot(token).Graph.Edges, e => e.Kind == "calls_js");
        Assert.NotEmpty(reader.Search("refreshLater", token: token));
    }

    [Fact]
    public async Task BodyEditReusesUnchangedTreesButPrivateOverloadRebindsUnchangedCallSite()
    {
        using var fixture = new Fixture();
        var token = TestContext.Current.CancellationToken;
        var file = Path.Combine(fixture.Root, "App/App.cs");
        const string source = "partial class App { static int Pick(int value) => System.Math.Max(value, 1); }";
        File.WriteAllText(file, source);
        File.WriteAllText(Path.Combine(fixture.Root, "App/Stable.cs"), "#warning notice\npublic class Stable { }");
        var other = Path.Combine(fixture.Root, "App/Caller.cs");
        File.WriteAllText(other, """
            using System.Linq;
            using Microsoft.AspNetCore.SignalR;
            namespace Microsoft.AspNetCore.SignalR { interface IHubContext<T> { } }
            partial class App
            {
                int Read(short s, int[] values) => Pick(s) + values.First();
                int Invoke(dynamic other) => other.Read();
                object Hub() => typeof(IHubContext<App>);
            }
            """);
        await fixture.Restore(token);
        var options = fixture.Options;
        using var writer = IndexWriter.Open(fixture.Root, options.IndexPath, options.WorkspaceUuid, true);
        (await CliIndexer.BuildForPublicationAsync(options, null, token)).Publish(writer, token);

        await Verify(file, source.Replace("Max", "Min"), true, true);
        await Verify(other, File.ReadAllText(other).Replace("First", "Last"), true, false);
        await Verify(other, File.ReadAllText(other).Replace("IHubContext<App>", "IHubContext<int>"), true, false);
        await Verify(file, source.Replace("}", "static int Pick(short value) => value; }"), false, false);

        async Task Verify(string edited, string text, bool operations, bool declarations)
        {
            File.WriteAllText(edited, text);
            using var reader = IndexReader.Open(options.IndexPath, options.WorkspaceUuid, token);
            var previous = reader.Snapshot(token);
            var metrics = Path.Combine(fixture.Root, ".sharpdeps", Guid.NewGuid().ToString("N"));
            CliIndexBuild delta;
            using (var run = PhaseMetrics.Start(metrics, "fixture")!)
            {
                delta = await CliIndexer.BuildForPublicationAsync(options, previous, token);
                run.Complete();
            }
            var counts = PositiveCounters(metrics);
            Assert.Equal(operations, counts.Contains("operations.trees-reused"));
            Assert.Equal(operations, counts.Contains("semantic.api-hash-reused"));
            Assert.Equal(declarations, counts.Contains("declarations.projects-reused"));
            delta.Publish(writer, token);
            using var actual = IndexReader.Open(options.IndexPath, options.WorkspaceUuid, token);
            var cold = await CliIndexer.BuildForPublicationAsync(options with { AllowSemanticReuse = false },
                previous, token, null, () => Guid.ParseExact(delta.Snapshot.Graph.SnapshotId, "N"));
            Assert.Equal(cold.Snapshot.Projects.OrderBy(p => p.Path).Select(p => Convert.ToHexString(p.ApiHash)),
                actual.Snapshot(token).Projects.OrderBy(p => p.Path).Select(p => Convert.ToHexString(p.ApiHash)));
            var differences = FullBuildOracle.Differences(new(cold.Snapshot, [], [], Environment.ProcessId),
                new(actual.Snapshot(token), [], [], Environment.ProcessId));
            Assert.True(differences.Count == 0, string.Join(Environment.NewLine, differences.Take(10)));
        }
    }

    [Fact]
    public async Task EditingFactoryBodyRebindsRegistrationInAnotherTree()
    {
        using var fixture = new Fixture();
        var token = TestContext.Current.CancellationToken;
        var app = Path.Combine(fixture.Root, "App");
        File.WriteAllText(Path.Combine(app, "App.csproj"), """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>
              <ItemGroup><FrameworkReference Include="Microsoft.AspNetCore.App" /></ItemGroup>
            </Project>
            """);
        File.WriteAllText(Path.Combine(app, "App.cs"), """
            using Microsoft.Extensions.DependencyInjection;
            interface IService { }
            class First : IService { }
            class Other : IService { }
            class Startup
            {
                void Configure(IServiceCollection services) => services.AddScoped<IService>(Factory.Create);
            }
            """);
        var file = Path.Combine(app, "Factory.cs");
        const string factory = "class Factory { public static IService Create(System.IServiceProvider p) => new First(); }";
        File.WriteAllText(file, factory);
        await fixture.Restore(token);
        var options = fixture.Options;
        using var writer = IndexWriter.Open(fixture.Root, options.IndexPath, options.WorkspaceUuid, true);
        var full = await CliIndexer.BuildForPublicationAsync(options, null, token);
        full.Publish(writer, token);
        Assert.Equal("First", Implementation(full.Snapshot));
        File.WriteAllText(file, factory.Replace("First", "Other"));
        using var reader = IndexReader.Open(options.IndexPath, options.WorkspaceUuid, token);
        var update = await CliIndexer.BuildForPublicationAsync(options, reader.Snapshot(token), token);
        Assert.Equal("tier1a-local", update.SyncMode);
        update.Publish(writer, token);
        using var latest = IndexReader.Open(options.IndexPath, options.WorkspaceUuid, token);
        Assert.Equal("Other", Implementation(latest.Snapshot(token)));

        static string Implementation(IndexSnapshot snapshot)
        {
            var registration = Assert.Single(snapshot.Graph.Edges, e => e.Kind == "registers_scoped");
            return snapshot.Graph.Nodes.Single(n => n.Id == registration.TargetNodeId).Name;
        }
    }

    [Fact]
    public async Task RepeatedBodyEditsOnlyRebindTheEditedMethodAndRebaseSubsequentEvidence()
    {
        using var fixture = new Fixture();
        using var session = new CliSemanticSession();
        var token = TestContext.Current.CancellationToken;
        var file = Path.Combine(fixture.Root, "App/App.cs");
        var options = fixture.Options;
        using var writer = IndexWriter.Open(fixture.Root, options.IndexPath, options.WorkspaceUuid, true);
        File.WriteAllText(file, Code("First()"));
        await fixture.Restore(token);
        var full = await CliIndexer.BuildForPublicationAsync(options, null, token, null, session: session);
        full.Publish(writer, token);
        session.Adopt(full.Snapshot.Graph.Generation, full.SyncMode);
        foreach (var body in new[] { "First().Trim()", "First().Trim().ToUpperInvariant()", "((dynamic)First()).Trim()", "string.Empty", "First()\n        .ToLower()", "First()         .ToLower()" })
        {
            File.WriteAllText(file, Code(body));
            using var reader = IndexReader.Open(options.IndexPath, options.WorkspaceUuid, token);
            var previous = reader.Snapshot(token);
            var metrics = Path.Combine(fixture.Root, ".sharpdeps", Guid.NewGuid().ToString("N"));
            CliIndexBuild update;
            using (var run = PhaseMetrics.Start(metrics, "method")!)
            {
                update = await CliIndexer.BuildForPublicationAsync(options, previous, token, null, session: session);
                run.Complete();
            }
            update.Publish(writer, token);
            session.Adopt(update.Snapshot.Graph.Generation, update.SyncMode);
            if (previous.Graph.Generation > 1)
            {
                var counts = PositiveCounters(metrics);
                Assert.Contains("semantic.method-diagnostics", counts);
                Assert.Contains("operations.bodies-reused", counts);
            }
            using var latest = IndexReader.Open(options.IndexPath, options.WorkspaceUuid, token);
            var cold = await CliIndexer.BuildForPublicationAsync(options with { AllowSemanticReuse = false },
                previous, token, null, () => Guid.ParseExact(update.Snapshot.Graph.SnapshotId, "N"));
            var actual = latest.Snapshot(token);
            var differences = FullBuildOracle.Differences(new(cold.Snapshot, [], [], Environment.ProcessId),
                new(actual, [], [], Environment.ProcessId));
            var saved = CliProjectReuse.Read(actual, token);
            foreach (var (key, expected) in CliProjectReuse.Read(cold.Snapshot, token))
                Assert.Equal(expected.Extraction.Operations!.Trees.Select(t => (t.Primary, t.Additional, t.Stats)),
                    saved[key].Extraction.Operations!.Trees.Select(t => (t.Primary, t.Additional, t.Stats)));
            Assert.True(differences.Count == 0, string.Join(Environment.NewLine, differences.Take(10)));
        }

        static string Code(string body) => $$"""
            using System.Linq;
            class App
            {
                string First() => "prefix".TrimStart();
                string Edit() => {{body}};
                string Last(string[] words) => words.First().TrimEnd();
                object Read(dynamic item) => item.Value;
            }
            """;
    }

    [Fact]
    public async Task RemovingLastFieldReadPreservesPromotedDiagnosticOutsideTheEditedMethod()
    {
        using var fixture = new Fixture();
        using var session = new CliSemanticSession();
        var token = TestContext.Current.CancellationToken;
        var app = Path.Combine(fixture.Root, "App");
        var file = Path.Combine(app, "App.cs");
        File.WriteAllText(Path.Combine(app, ".editorconfig"), "root = true\n[*.cs]\ndotnet_diagnostic.CS0414.severity = error\n");
        File.WriteAllText(Path.Combine(app, "Fields.cs"), "partial class App { private int number = 42; }");
        File.WriteAllText(file, "partial class App { int Read() => number; }");
        await fixture.Restore(token);
        IndexSnapshot? previous = null;
        foreach (var expression in new[] { "number", "number + 1", "0" })
        {
            File.WriteAllText(file, $"partial class App {{ int Read() => {expression}; }}");
            var build = await CliIndexer.BuildForPublicationAsync(fixture.Options, previous, token, null, session: session);
            previous = build.Snapshot;
            session.Adopt(previous.Graph.Generation, build.SyncMode);
            Assert.Equal(expression == "0" ? 1 : 0,
                previous.Graph.Diagnostics?.SingleOrDefault(d => d.Code == "cli.compilerErrors")?.Count ?? 0);
        }
    }

    [Fact]
    public async Task UnknownGeneratorObservesBodyChangesEvenWithNoPriorOutputs()
    {
        using var fixture = new Fixture();
        using var session = new CliSemanticSession();
        var token = TestContext.Current.CancellationToken;
        var app = Path.Combine(fixture.Root, "App");
        var analyzer = Path.Combine(AppContext.BaseDirectory, "BodyGenerator.dll");
        var source = """
            using System;
            using System.Linq;
            using Microsoft.CodeAnalysis;
            [Generator]
            public sealed class BodyGenerator : IIncrementalGenerator
            {
                public void Initialize(IncrementalGeneratorInitializationContext context)
                {
                    context.RegisterSourceOutput(context.CompilationProvider, (output, compilation) =>
                    {
                        if (compilation.SyntaxTrees.Any(t => t.GetText(output.CancellationToken).ToString().Contains("=> 2;", StringComparison.Ordinal)))
                            output.AddSource("Derived.g.cs", "public class DerivedFromBody { }");
                    });
                }
            }
            """;
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator);
        var generator = CSharpCompilation.Create("BodyGenerator", [CSharpSyntaxTree.ParseText(source, cancellationToken: token)],
            references.Select(path => MetadataReference.CreateFromFile(path)), new(OutputKind.DynamicallyLinkedLibrary));
        Assert.True(generator.Emit(analyzer, cancellationToken: token).Success);
        var project = Path.Combine(app, "App.csproj");
        File.WriteAllText(project, File.ReadAllText(project).Replace("</Project>",
            $"""<ItemGroup><Analyzer Include="{System.Security.SecurityElement.Escape(analyzer)}"/></ItemGroup></Project>"""));
        await fixture.Restore(token);
        IndexSnapshot? previous = null;
        foreach (var value in new[] { 0, 1, 2, 3 })
        {
            File.WriteAllText(Path.Combine(app, "App.cs"), $"class App {{ int Read() => {value}; }}");
            var build = await CliIndexer.BuildForPublicationAsync(fixture.Options, previous, token, null, session: session);
            previous = build.Snapshot;
            session.Adopt(previous.Graph.Generation, build.SyncMode);
            Assert.Equal(value == 2, previous.StoredGeneratedBodies.Any(d => d.Body.Contains("DerivedFromBody", StringComparison.Ordinal)));
        }
    }

    private static HashSet<string> PositiveCounters(string metrics)
        => File.ReadLines(Assert.Single(Directory.GetFiles(metrics, "*.jsonl")))
            .Select(line => JsonElement.Parse(line).GetProperty("payload"))
            .Where(p => p.TryGetProperty("name", out _) && p.TryGetProperty("value", out var value)
                && value.ValueKind == JsonValueKind.Number && value.GetInt64() > 0)
            .Select(p => p.GetProperty("name").GetString()!).ToHashSet();
}
