namespace SharpDeps.Cli.Tests;

using SharpDeps.Index;
using Xunit;

public sealed partial class IncrementalSyncTests
{
    [Fact]
    public async Task EditingBaseBodyMovesInheritedInterfaceImplementationEvidence()
    {
        using var fixture = new Fixture();
        var token = TestContext.Current.CancellationToken;
        var source = Path.Combine(fixture.Root, "Library/Base.cs");
        File.WriteAllText(source, "public class Base { public int Get() => 1; public int Read() => 0; }");
        File.WriteAllText(Path.Combine(fixture.Root, "App/App.cs"),
            "public interface IService { int Read(); } public class Service : Base, IService { }");
        await fixture.Restore(token);
        var options = fixture.Options;
        using var writer = IndexWriter.Open(fixture.Root, options.IndexPath, options.WorkspaceUuid, true);
        var full = await CliIndexer.BuildForPublicationAsync(options, null, token);
        full.Publish(writer, token);
        using var reader = IndexReader.Open(options.IndexPath, options.WorkspaceUuid, token);
        var previous = reader.Snapshot(token);
        File.WriteAllText(source, File.ReadAllText(source).Replace("=> 1;", "=> 1234;\n"));
        var delta = await CliIndexer.BuildForPublicationAsync(options, previous, token);
        delta.Publish(writer, token);
        var cold = await CliIndexer.BuildAsync(options with { AllowSemanticReuse = false }, previous, token);
        var expected = cold.Graph.Edges.Where(e => e.Kind == "implements").Select(e => e.Evidence).ToArray();
        Assert.NotEmpty(expected);
        Assert.Equal(expected, delta.Snapshot.Graph.Edges.Where(e => e.Kind == "implements").Select(e => e.Evidence));
    }

    [Fact]
    public async Task EditingConsumerReusesGeneratedDependencyAndKeepsCompilerErrors()
    {
        using var fixture = new Fixture();
        var token = TestContext.Current.CancellationToken;
        await fixture.Restore(token);
        var options = fixture.Options;
        using var writer = IndexWriter.Open(fixture.Root, options.IndexPath, options.WorkspaceUuid, true);
        var full = await CliIndexer.BuildForPublicationAsync(options, null, token);
        full.Publish(writer, token);
        using var reader = IndexReader.Open(options.IndexPath, options.WorkspaceUuid, token);
        var previous = reader.Snapshot(token);
        File.WriteAllText(Path.Combine(fixture.Root, "App/App.cs"),
            """class App { public int Use() => Library.Pattern().IsMatch("ab") ? Library.Read() : Missing; }""");

        var delta = await CliIndexer.BuildForPublicationAsync(options, previous, token);
        Assert.Equal("tier1a-local", delta.SyncMode);
        Assert.Contains(delta.Snapshot.Graph.Diagnostics!, d => d.Code == "cli.projectCollectorsReused" && d.Count == 1);
        Assert.Contains(delta.Snapshot.Graph.Diagnostics!, d => d.Code == "cli.compilerErrors" && d.Count == 1);
        delta.Publish(writer, token);

        var oracle = options with { IndexPath = Path.Combine(fixture.Root, ".sharpdeps", "oracle.sqlite"), AllowSemanticReuse = false };
        var cold = await CliIndexer.BuildForPublicationAsync(oracle, previous, token);
        using var independent = IndexWriter.Open(fixture.Root, oracle.IndexPath, options.WorkspaceUuid, true);
        independent.WriteFull(cold.Snapshot, token, cold.VerifySelection);
        Assert.Equal(cold.Snapshot.StoredGeneratedBodies, delta.Snapshot.StoredGeneratedBodies);
        Assert.Equal(ReadGraph(oracle.IndexPath), ReadGraph(options.IndexPath));
    }
}
