namespace SharpDeps.Cli.Tests;

using SharpDeps.Index;
using Xunit;

public sealed partial class CliTests
{
    [Fact]
    public async Task InterruptedFirstWorktreePublicationIsRetryableButAnotherDatabaseIsNotReplaced()
    {
        using var main = new Fixture(false);
        using var work = new Fixture(false);
        const string project = """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup></Project>""";
        foreach (var folder in new[] { main.Root, work.Root })
            File.WriteAllText(Path.Combine(folder,"App.csproj"), project);
        await OracleProcess.ExecuteAsync(main.Root,["restore","App.csproj","-v:q"],TestContext.Current.CancellationToken);
        Assert.Equal(0,(await Run("sync","--root",main.Root,"--trusted")).Exit);
        var uuid = CliWorkspaceState.Open(main.Root,false).WorkspaceUuid;
        var workspace = new CliWorkspace(work.Root, main.IndexPath, true);
        var path = workspace.OverlayPath!;
        var args = CliArguments.Parse(["sync","--root",work.Root,"--trusted"]);
        Task Sync() => CliIndexer.SyncWorktree(workspace,args,TestContext.Current.CancellationToken);
        using (IndexWriter.Open(work.Root,path,uuid,true)) { }
        await Sync();
        using (var reader = IndexReader.Open(path, uuid))
            Assert.Equal(2,reader.Generation);

        Assert.False(File.Exists(path + "-wal") && new FileInfo(path + "-wal").Length > 0);
        File.Copy(main.IndexPath,path,true);
        var bytes = File.ReadAllBytes(path);
        var error = await Assert.ThrowsAsync<IndexStoreException>(Sync);
        Assert.Equal("INDEX_INVALID_SNAPSHOT",error.Code);
        Assert.Equal(bytes,File.ReadAllBytes(path));
    }
}
