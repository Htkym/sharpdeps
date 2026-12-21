namespace SharpDeps.Cli.Tests;

using SharpDeps.Analysis.Core.Diagnostics;
using Xunit;

public sealed partial class IncrementalSyncTests
{
    [Fact]
    public async Task NewCompilerRestoresPromotedWarningsWhenGeneratedTreesAreReused()
    {
        using var fixture = new Fixture();
        var token = TestContext.Current.CancellationToken;
        var app = Path.Combine(fixture.Root, "App");
        var file = Path.Combine(app, "App.cs");
        File.WriteAllText(Path.Combine(app, ".editorconfig"), "root = true\n[Fields.cs]\ndotnet_diagnostic.CS0414.severity = error\n");
        File.WriteAllText(Path.Combine(app, "Fields.cs"), """
            using System.Text.RegularExpressions;
            partial class App
            {
                private int number = 42;
                [GeneratedRegex("ab")] public static partial Regex Pattern();
            }
            """);
        File.WriteAllText(file, "partial class App { int Read() => number; }");
        await fixture.Restore(token);
        var original = (await CliIndexer.BuildForPublicationAsync(fixture.Options, null, token)).Snapshot;
        File.WriteAllText(file, "partial class App { int Read() => 0; }");
        var metrics = Path.Combine(fixture.Root, ".sharpdeps", "warnings");
        CliIndexBuild build;
        using (var run = PhaseMetrics.Start(metrics, "fresh")!)
        {
            build = await CliIndexer.BuildForPublicationAsync(fixture.Options, original, token);
            run.Complete();
        }
        Assert.Contains("semantic.generated-reused", PositiveCounters(metrics));
        Assert.Contains(build.Snapshot.Graph.Diagnostics!, d => d is { Code: "cli.compilerErrors", Count: 1 });
    }

    [Fact]
    public async Task NewCompilerChecksAllEditedBodiesAndPreservesCrossFileErrors()
    {
        using var fixture = new Fixture();
        var token = TestContext.Current.CancellationToken;
        var app = Path.Combine(fixture.Root, "App");
        var file = Path.Combine(app, "App.cs");
        File.WriteAllText(Path.Combine(app, "Caller.cs"), "class Caller { int Read() => new App().Second(); }");
        File.WriteAllText(file, Code("1", "2"));
        await fixture.Restore(token);
        var original = (await CliIndexer.BuildForPublicationAsync(fixture.Options, null, token)).Snapshot;
        await Check(Code("Library.Read()", "First() + 1"), 0, true);
        await Check(Code("unknown", "false"), 2, true);
        await Check(Code("1", ""), 1, false);
        await Check(Code("1", "2").Replace("public int Second", "private int Second", StringComparison.Ordinal), 1, false);

        async Task Check(string source, int errors, bool scoped)
        {
            File.WriteAllText(file, source);
            var metrics = Path.Combine(fixture.Root, ".sharpdeps", Guid.NewGuid().ToString("N"));
            CliIndexBuild build;
            using (var run = PhaseMetrics.Start(metrics, "fresh")!)
            {
                build = await CliIndexer.BuildForPublicationAsync(fixture.Options, original, token);
                run.Complete();
            }
            Assert.Equal(scoped, PositiveCounters(metrics).Contains("semantic.file-diagnostics"));
            Assert.Equal(errors, build.Snapshot.Graph.Diagnostics?.SingleOrDefault(d => d.Code == "cli.compilerErrors")?.Count ?? 0);
        }

        static string Code(string a, string b) => $"class App {{ int First() => {a}; public int Second() => {b}; }}";
    }
}
