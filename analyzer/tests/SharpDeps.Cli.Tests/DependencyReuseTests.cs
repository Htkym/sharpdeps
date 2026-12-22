namespace SharpDeps.Cli.Tests;

public sealed partial class IncrementalSyncTests
{
    [Fact]
    public async Task EditingBaseBodyMovesInheritedInterfaceImplementationEvidence()
    {
        var source = Path.Combine(Root, "Library/Base.cs");
        File.WriteAllText(source, "public class Base { public int Get() => 1; public int Read() => 0; }");
        File.WriteAllText(AppSourcePath,
            "public interface IService { int Read(); } public class Service : Base, IService { }");
        await Restore(token);
        using var writer = OpenWriter();
        await PublishInitialAsync(writer, token);
        using var reader = OpenReader(token);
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
        await Restore(token);
        using var writer = OpenWriter();
        await PublishInitialAsync(writer, token);
        using var reader = OpenReader(token);
        var previous = reader.Snapshot(token);
        File.WriteAllText(AppSourcePath,
            """class App { public int Use() => Library.Pattern().IsMatch("ab") ? Library.Read() : Missing; }""");

        var delta = await CliIndexer.BuildForPublicationAsync(options, previous, token);
        Assert.Equal("tier1a-local", delta.SyncMode);
        Assert.Contains(delta.Snapshot.Graph.Diagnostics!, d => d.Code == "cli.projectCollectorsReused" && d.Count == 1);
        Assert.Contains(delta.Snapshot.Graph.Diagnostics!, d => d.Code == "cli.compilerErrors" && d.Count == 1);
        delta.Publish(writer, token);

        var cold = await CliIndexer.BuildForPublicationAsync(oracle, previous, token);
        using var independent = IndexWriter.Open(Root, oracle.IndexPath, options.WorkspaceUuid, true);
        independent.WriteFull(cold.Snapshot, token, cold.VerifySelection);
        Assert.Equal(cold.Snapshot.StoredGeneratedBodies, delta.Snapshot.StoredGeneratedBodies);
        Assert.Equal(ReadGraph(oracle.IndexPath), ReadGraph(options.IndexPath));
    }
}
