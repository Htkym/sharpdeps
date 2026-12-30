namespace SharpDeps.Cli.Tests;

public sealed partial class CliTests
{
    [Fact]
    public async Task PartialSyncExplainsTheCandidateWithoutPublishingStrictFailures()
    {
        using var fixture = new Fixture(false);
        var token = TestContext.Current.CancellationToken;
        File.WriteAllText(Path.Combine(fixture.Root, "App.csproj"),
            """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup></Project>""");
        var source = Path.Combine(fixture.Root, "Entry.cs");
        File.WriteAllText(source, "class Entry { object Call(dynamic value) => value.Run(); }");
        PinRegisteredSdk(fixture.Root);
        await OracleProcess.ExecuteAsync(fixture.Root, ["restore", "App.csproj", "-v:q"], token);
        string[] args = ["sync", "--trusted", "--root", fixture.Root];
        var saved = await Run(args);
        Assert.True(saved.Exit == 0, saved.Json);
        var published = JsonElement.Parse(saved.Json);
        Assert.Equal("Partial", published.GetProperty("coverage").GetString());
        var gap = Assert.Single(published.GetProperty("indexDiagnostic").GetProperty("causes").EnumerateArray());
        Assert.Equal("roslyn.dynamicReferences", gap.GetProperty("code").GetString());
        Assert.Equal(2, gap.GetProperty("count").GetInt32());
        Assert.Equal("App.csproj", gap.GetProperty("project").GetString());
        Assert.Equal("net11.0", gap.GetProperty("targetFramework").GetString());

        Assert.Equal("Entry.cs", gap.GetProperty("file").GetString());
        Assert.Equal("Run", gap.GetProperty("symbol").GetString());
        Assert.Equal(1, gap.GetProperty("line").GetInt32());
        var strict = await Run([.. args, "--require-complete"]);
        Assert.Equal(4, strict.Exit);
        Assert.Equal("CLI_SEMANTIC_LOAD_INCOMPLETE", Code(strict.Json));
        Assert.DoesNotContain("dotnet restore", strict.Json);
        var detail = JsonElement.Parse(strict.Json).GetProperty("indexDiagnostic");
        Assert.Equal("graph-incomplete", detail.GetProperty("reason").GetString());
        Assert.Equal("GRAPH_PROJECTION_INCOMPLETE", detail.GetProperty("category").GetString());
        Assert.Equal(gap.GetRawText(), Assert.Single(detail.GetProperty("causes").EnumerateArray()).GetRawText());

        File.WriteAllText(source, "#error PRIVATE_SOURCE_TEXT");
        var failed = await Run([.. args, "--require-complete"]);
        Assert.Equal(4, failed.Exit);
        Assert.Contains("CS1029", failed.Json);
        Assert.Contains("compilation-errors", failed.Json);
        Assert.Contains("COMPILE_ERRORS", failed.Json);
        Assert.DoesNotContain("PRIVATE_SOURCE_TEXT", failed.Json);
        Assert.DoesNotContain(Path.GetFileName(fixture.Root), failed.Json);
        using var current = IndexReader.Open(fixture.IndexPath, CliWorkspaceState.Open(fixture.Root, false).WorkspaceUuid, token);
        Assert.Equal(published.GetProperty("snapshotId").GetString(), current.ReadSummary().Snapshot);
    }

    [Fact]
    public async Task UnrestoredProjectIsSearchableAndPromotesAfterRestore()
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = new Fixture(false);
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory != null && !Directory.Exists(Path.Combine(directory.FullName,"tests","fixtures"))) directory = directory.Parent;
        var source = Path.Combine(directory!.FullName,"tests","fixtures","semantic-unrestored");
        foreach (var file in new[] { "Unrestored.csproj","Serializer.cs","SemanticUnrestored.sln" })
            File.Copy(Path.Combine(source,file),Path.Combine(fixture.Root,file));
        File.WriteAllText(Path.Combine(fixture.Root,"Guide.md"),"---\nsharpdeps:\n  symbols:\n    - documentationId: T:Unrestored.Serializer\n---\n# Usage");
        File.WriteAllText(Path.Combine(fixture.Root,"Client.cs"),"namespace Unrestored; public class Client { public Serializer? Store { get; set; } }");
        PinRegisteredSdk(fixture.Root);
        Task<(int Exit,string Json,string Progress)> Sync(params string[] args)
            => Run(["sync","--trusted","--root",fixture.Root,"--target","Unrestored.csproj",..args]);
        var first = await Sync();
        Assert.True(first.Exit == 0,first.Json);
        var partial = JsonElement.Parse(first.Json);
        Assert.Equal("Partial",partial.GetProperty("coverage").GetString());
        Assert.Contains("cli.fallbackSyntaxOnly",first.Json);
        var lookup = await Run("locate","Serializer","--root",fixture.Root);
        Assert.Contains("Serializer.cs",lookup.Json);
        Assert.Contains("Guide.md",(await Run("locate","Usage","--scope","docs","--root",fixture.Root)).Json);
        Assert.Contains("Serializer",(await Run("relations","Client.Store","--edge-kind","signature","--root",fixture.Root)).Json);
        var strict = await Sync("--require-complete");
        Assert.Equal(4, strict.Exit);
        Assert.Equal("CLI_RESTORE_REQUIRED", Code(strict.Json));
        Assert.Contains("restore-required", strict.Json);
        Assert.Equal("RESTORE_REQUIRED", JsonElement.Parse(strict.Json).GetProperty("indexDiagnostic").GetProperty("category").GetString());
        var uuid = CliWorkspaceState.Open(fixture.Root,false).WorkspaceUuid;
        using (var saved = IndexReader.Open(fixture.IndexPath,uuid,token)) Assert.Equal(1,saved.Generation);
        await OracleProcess.ExecuteAsync(fixture.Root,["restore","Unrestored.csproj","-v:q"],token);
        var second = await Sync();
        Assert.True(second.Exit == 0,second.Json);
        using var current = IndexReader.Open(fixture.IndexPath,uuid,token);
        Assert.Equal(2,current.Generation);
        Assert.True(current.ReadSummary().Coverage == HarnessCoverage.CompleteWithinScope,
            JsonSerializer.Serialize(current.Snapshot(token).Graph.Diagnostics));
        Assert.DoesNotContain(current.Snapshot(token).Graph.Diagnostics!,d => d.Code == "cli.fallbackSyntaxOnly");
    }

    [Fact]
    public async Task SelectedProjectWithCustomAssetsDoesNotFallBackOrIncludeChildProjects()
    {
        using var fixture = new Fixture(false);
        var token = TestContext.Current.CancellationToken;
        const string name = "LongProjectName.csproj";
        File.WriteAllText(Path.Combine(fixture.Root,"Directory.Build.props"),
            "<Project><PropertyGroup><BaseIntermediateOutputPath>.custom/</BaseIntermediateOutputPath></PropertyGroup></Project>");
        File.WriteAllText(Path.Combine(fixture.Root,name),
            """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup><ItemGroup><Compile Remove="sub/**" /></ItemGroup></Project>""");
        File.WriteAllText(Path.Combine(fixture.Root,"Main.cs"),"public class MainType {}");
        var child = Directory.CreateDirectory(Path.Combine(fixture.Root,"sub")).FullName;
        File.Copy(Path.Combine(fixture.Root,name),Path.Combine(child,"B.csproj"));
        File.WriteAllText(Path.Combine(child,"Other.cs"),"public class NestedType {}");
        PinRegisteredSdk(fixture.Root);
        var args = new[] {"sync","--trusted","--root",fixture.Root,"--target",name,"--project",name};
        var first = await Run(args);
        Assert.Contains("cli.fallbackSyntaxOnly",first.Json);
        Assert.DoesNotContain("Other.cs",(await Run("locate","NestedType","--root",fixture.Root)).Json);
        await OracleProcess.ExecuteAsync(fixture.Root,["restore",name,"-v:q"],token);
        Assert.True(File.Exists(Path.Combine(fixture.Root,".custom","project.assets.json")));
        var complete = await Run([..args,"--require-complete"]);
        Assert.True(complete.Exit == 0,complete.Json);
        Assert.Contains("CompleteWithinScope",complete.Json);
    }

    [Fact]
    public async Task UpgradeArchivesOnlyRecognizedOlderSchemas()
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = new Fixture();
        File.WriteAllText(Path.Combine(fixture.Root,"App.csproj"),
            """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup></Project>""");
        PinRegisteredSdk(fixture.Root);
        await OracleProcess.ExecuteAsync(fixture.Root,["restore","App.csproj","-v:q"],token);
        using (var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource=fixture.IndexPath, Pooling=false }.ToString()))
        {
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = "PRAGMA user_version=5; PRAGMA wal_checkpoint(TRUNCATE)";
            command.ExecuteNonQuery();
        }
        var bytes = File.ReadAllBytes(fixture.IndexPath);
        var blocked = await Run("sync","--trusted","--root",fixture.Root);
        Assert.Equal("INDEX_SCHEMA_UPGRADE_REQUIRED",Code(blocked.Json));
        Assert.Equal(bytes,File.ReadAllBytes(fixture.IndexPath));
        var upgraded = await Run("sync","--trusted","--upgrade","--root",fixture.Root);
        Assert.True(upgraded.Exit == 0,upgraded.Json);
        var archive = Assert.Single(Directory.GetDirectories(Path.Combine(fixture.Root,".sharpdeps","archive"),"schema-5-*"));
        Assert.Equal(bytes,File.ReadAllBytes(Path.Combine(archive,"index.sqlite")));
        using var current = IndexReader.Open(fixture.IndexPath,fixture.Uuid,token);
        Assert.Equal(6,current.SchemaVersion);
        Assert.Equal(1,current.Generation);
    }
}
