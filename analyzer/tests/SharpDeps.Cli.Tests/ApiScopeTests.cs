namespace SharpDeps.Cli.Tests;

using SharpDeps.Index;
using Xunit;

public sealed partial class IncrementalSyncTests
{
    [Fact]
    public async Task NewStaticPropertyOnlyRecompilesConsumersThatCanUseIt()
    {
        using var fixture = new Fixture();
        var token = TestContext.Current.CancellationToken;
        var library = Path.Combine(fixture.Root, "Library/Library.cs");
        var app = Path.Combine(fixture.Root, "App/App.cs");
        File.WriteAllText(app, """
            using System.Text.RegularExpressions;
            partial class App
            {
                [GeneratedRegex("abc")] private static partial Regex Pattern();
                public int Use() => Library.Read();
            }
            """);
        await fixture.Restore(token);
        var options = fixture.Options;
        using var writer = IndexWriter.Open(fixture.Root, options.IndexPath, options.WorkspaceUuid, true);
        var full = await CliIndexer.BuildForPublicationAsync(options, null, token);
        full.Publish(writer, token);
        File.AppendAllText(library, " public static partial class Library { public static int VersionNumber => 1; }");
        var delta = await CliIndexer.BuildForPublicationAsync(options, full.Snapshot, token);
        Assert.Equal("tier1b-cascade", delta.SyncMode);
        Assert.Contains(delta.Snapshot.Graph.Diagnostics!, d => d.Code == "cli.projectCollectorsReused" && d.Count == 1);
        delta.Publish(writer, token);
        var oracle = options with { IndexPath = Path.Combine(fixture.Root, ".sharpdeps", "oracle.sqlite"), AllowSemanticReuse = false };
        var cold = await CliIndexer.BuildForPublicationAsync(oracle, full.Snapshot, token);
        using var independent = IndexWriter.Open(fixture.Root, oracle.IndexPath, options.WorkspaceUuid, true);
        independent.WriteFull(cold.Snapshot, token, cold.VerifySelection);
        Assert.Equal(ReadGraph(oracle.IndexPath), ReadGraph(options.IndexPath));

        File.WriteAllText(app, "class App { public int Use() => Library.VersionNumber; }");
        var consumer = await CliIndexer.BuildForPublicationAsync(options, delta.Snapshot, token);
        consumer.Publish(writer, token);
        File.WriteAllText(library, File.ReadAllText(library).Replace("VersionNumber", "Replacement"));
        var removal = await CliIndexer.BuildForPublicationAsync(options, consumer.Snapshot, token);
        Assert.Contains(removal.Snapshot.Graph.Diagnostics!, d => d.Code == "cli.compilerErrors" && d.Count == 1);
        removal.Publish(writer, token);
    }
}
