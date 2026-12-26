namespace SharpDeps.Cli.Tests;

public sealed partial class CliTests
{
    [Fact(DisplayName = "Compact CLI results use the same symbol IDs as JSON and enforce source trust")]
    public async Task GraphCommands()
    {
        using var fixture = new Fixture();
        var found = await Run("locate", "--root", fixture.Root, "Service");
        Assert.Equal(0, found.Exit);
        var item = JsonElement.Parse(found.Json).GetProperty("results")[0];
        var id = "#" + item.GetProperty("sid").GetInt32();
        using var text = new StringWriter();
        Assert.Equal(0, await CliApplication.RunAsync(["inspect", "--root", fixture.Root, id], text,
            TextWriter.Null, TestContext.Current.CancellationToken));
        Assert.Contains(id, text.ToString());
        Assert.DoesNotContain("public class Service", text.ToString());
        Assert.Equal(5, (await Run("read", "--root", fixture.Root, id)).Exit);
        var source = await Run("read", "--root", fixture.Root, "--trusted", id);
        Assert.Equal(0, source.Exit);
        Assert.Contains("public class Service", source.Json);
        var relations = await Run("relations", "--root", fixture.Root, id, "--direction", "incoming", "--depth", "2");
        Assert.Equal(0, relations.Exit);
        var status = await Run("sync", "--root", fixture.Root, "--check");
        Assert.Equal(0, status.Exit);
        Assert.True(JsonElement.Parse(status.Json).GetProperty("dbBytes").GetInt64() > 0);
    }

    [Theory(DisplayName = "Invalid query arguments fail before opening the workspace")]
    [InlineData("locate", "--scope", "anywhere")]
    [InlineData("inspect", "--max-chars", "0")]
    [InlineData("relations", "--edge-kind", "unknown")]
    [InlineData("relations", "--depth", "3")]
    [InlineData("read", "--start-line", "-1")]
    public async Task InvalidContract(string command, string option, string value)
    {
        var result = await Run(command, "--root", Path.Combine(Path.GetTempPath(), "missing-symbol-index"),
            "Service", option, value);
        Assert.Equal(2, result.Exit);
        Assert.DoesNotContain("INDEX_MISSING", result.Json);
    }

    [Fact(DisplayName = "A Git worktree shares the main snapshot until sync and validates the reverse pointer")]
    public async Task WorktreePointers()
    {
        using var main = new Fixture();
        using var worktree = new Fixture(seed: false);
        var git = Directory.CreateDirectory(Path.Combine(main.Root, ".git", "worktrees", "feature")).FullName;
        var pointer = Path.Combine(worktree.Root, ".git");
        File.WriteAllText(pointer, $"gitdir: {git}\n");
        File.WriteAllText(Path.Combine(git, "commondir"), "../..\n");
        File.WriteAllText(Path.Combine(git, "gitdir"), pointer + "\n");
        var subdirectory = Directory.CreateDirectory(Path.Combine(worktree.Root, "src")).FullName;
        Assert.Equal(worktree.Root, CliWorkspace.FindRoot(subdirectory));
        var status = await Run("sync", "--check", "--root", worktree.Root);
        Assert.Equal(0, status.Exit);
        Assert.Contains("worktree-readonly", status.Json);
        Assert.Equal("WORKSPACE_UNTRUSTED", Code((await Run("sync", "--root", worktree.Root)).Json));
        Assert.Equal("WORKTREE_WATCH_REQUIRES_LOCAL_INDEX", Code((await Run("watch", "--trusted", "--root", worktree.Root)).Json));
        var local = CliWorkspace.Resolve(CliArguments.Parse(["sync", "--trusted", "--local-index", "--root", worktree.Root]));
        Assert.False(local.WorktreeReadonly);
        Assert.True(CliPaths.SamePath(worktree.IndexPath, local.IndexPath));
        Assert.False(File.Exists(worktree.IndexPath));
        File.WriteAllText(Path.Combine(git, "gitdir"), Path.Combine(main.Root, ".git"));
        Assert.Equal("WORKTREE_INVALID", Code((await Run("sync", "--check", "--root", worktree.Root)).Json));
    }

    [Fact]
    public async Task WorktreeOverlayMergesSearchAndBothDirectionsAndRejectsAnotherBase()
    {
        var token = TestContext.Current.CancellationToken;
        using var main = new Fixture(false);
        using var branch = new Fixture(false);
        Task Git(params string[] args) => CliMarkdownInputTests.RunGit(main.Root,args);
        File.WriteAllText(Path.Combine(main.Root,".gitignore"), ".sharpdeps/\nbin/\nobj/\n");
        File.WriteAllText(Path.Combine(main.Root,"App.csproj"), """
            <Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup></Project>
            """);
        File.WriteAllText(Path.Combine(main.Root,"App.cs"),"class App { public int Run() => Store.Get(); }");
        File.WriteAllText(Path.Combine(main.Root,"Store.cs"),"static class Store { public static int Get() => 1; }");
        File.WriteAllText(Path.Combine(main.Root,"Old.cs"),"class ObsoleteWidget { }");
        var pair = Path.Combine(main.Root,"Pair.cs");
        var originalPair = "class Pair {\n public int Old() => 1;\n public int Keep() => 2;\n}";
        File.WriteAllText(pair, originalPair);
        await Git("init","-q");
        await Git("add",".");
        await Git("-c","user.name=Fixture","-c","user.email=test@example.invalid","-c","commit.gpgsign=false","commit","-qm","Seed");
        await Git("worktree","add","--detach",branch.Root);
        if (OperatingSystem.IsWindows())
            foreach (var file in Directory.EnumerateFiles(Path.Combine(main.Root,".git","objects"),"*",SearchOption.AllDirectories))
                File.SetAttributes(file,FileAttributes.Normal);
        await OracleProcess.ExecuteAsync(main.Root,["restore","App.csproj","-v:q"],token);
        Assert.Equal(0,(await Run("sync","--trusted","--root",main.Root)).Exit);
        var store = Path.Combine(main.Root,"Store.cs");
        var code = File.ReadAllText(store);
        File.WriteAllText(store,code.Replace("=> 1","=> 2"));
        var local = await Run("relations","--impact","--git-diff","--root",main.Root);
        Assert.True(local.Exit == 0,local.Json);
        var impact = JsonElement.Parse(local.Json);
        Assert.Equal("local", impact.GetProperty("changeScope").GetString());
        Assert.Contains("Store.Get [#",Assert.Single(impact.GetProperty("seeds").EnumerateArray()).GetString());
        File.WriteAllText(store,code.Replace("static class Store","public static class Store"));
        var api = await Run("relations","--impact","--git-diff","HEAD","--root",main.Root);
        Assert.Equal("cascade",JsonElement.Parse(api.Json).GetProperty("changeScope").GetString());
        Assert.NotEqual(0,(await Run("relations","--impact","--git-diff","-p","--root",main.Root)).Exit);
        File.WriteAllText(store,code);
        File.WriteAllText(pair,"class Pair {\n public int Keep() => 3;\n}");
        var replacement = await Run("relations","--impact","--git-diff","HEAD","--root",main.Root);
        var changed = JsonElement.Parse(replacement.Json).GetProperty("seeds").EnumerateArray().Select(s => s.GetString()).ToArray();
        Assert.Contains(changed,name => name!.StartsWith("Pair.Old [#"));
        Assert.Contains(changed,name => name!.StartsWith("Pair.Keep [#"));
        File.WriteAllText(pair,originalPair);
        var before = File.ReadAllBytes(main.IndexPath);
        async Task<JsonElement> Query(params string[] args)
        {
            var result = await Run([.. args,"--root",branch.Root]);
            Assert.True(result.Exit == 0,result.Json);
            return JsonElement.Parse(result.Json);
        }
        var host = CliArguments.Parse(["mcp", "--trusted", "--root", branch.Root]);
        var workspace = CliWorkspace.Resolve(host);
        var overlay = workspace.OverlayPath!;
        using var session = new IndexToolSession(workspace.IndexPath, overlay);
        var request = JsonElement.Parse("""{"symbol":"Store.Get","direction":"incoming"}""");
        async Task<string> Incoming()
        {
            var cached = await CliApplication.CallAsync(host, workspace, "relations", request, token, session);
            Assert.Equal(await CliApplication.CallAsync(host, workspace, "relations", request, token), cached);
            return cached.Text;
        }
        Assert.DoesNotContain("QueueReader", await Incoming());
        File.WriteAllText(Path.Combine(branch.Root,"QueueReader.cs"),"class QueueReader { public int Load() => Store.Get(); }");
        var updated = await Query("sync","--trusted");
        Assert.Equal("worktree-overlay",updated.GetProperty("syncMode").GetString());
        Assert.False(File.Exists(branch.IndexPath));
        Assert.True(new FileInfo(overlay).Length < 2_000_000);
        Assert.Contains("QueueReader.Load", await Incoming());
        var diff = await Query("relations","--impact","--git-diff","HEAD");
        Assert.Equal("worktree-overlay",diff.GetProperty("mode").GetString());
        Assert.Contains(diff.GetProperty("seeds").EnumerateArray(),s => s.GetString()!.Contains("QueueReader.Load"));
        var found = await Query("locate","Queue");
        Assert.Contains("QueueReader",found.GetProperty("text").GetString());
        Assert.Contains("QueueReader.Load",(await Query("relations","Store.Get","--direction","incoming")).GetProperty("text").GetString());
        Assert.Contains("Store.Get",(await Query("relations","QueueReader.Load")).GetProperty("text").GetString());
        using (var database = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = overlay, Pooling = false }.ToString()))
        {
            database.Open();
            using var command = database.CreateCommand();
            command.CommandText = "UPDATE symbols SET full_name='Updated.Load' WHERE name='Load'";
            Assert.Equal(1, command.ExecuteNonQuery());
            Assert.Contains("Updated.Load", await Incoming());
            command.CommandText = "PRAGMA wal_checkpoint(TRUNCATE)";
            Assert.Equal(0L, command.ExecuteScalar());
        }
        if (!OperatingSystem.IsWindows())
        {
            var retired = overlay + ".retired";
            File.Move(overlay, retired);
            Assert.DoesNotContain("QueueReader", await Incoming());
            File.Move(retired, overlay);
            Assert.Contains("Updated.Load", await Incoming());
        }
        File.WriteAllText(Path.Combine(branch.Root,"App.cs"),"class App { public int Run() => new QueueReader().Load(); }");
        File.Delete(Path.Combine(branch.Root,"Old.cs"));
        await Query("sync","--trusted");
        Assert.Empty((await Query("locate","ObsoleteWidget")).GetProperty("results").EnumerateArray());
        var callers = (await Query("relations","Store.Get","--direction","incoming")).GetProperty("text").GetString();
        Assert.DoesNotContain("App.Run",callers);
        Assert.Contains("QueueReader.Load", await Incoming());
        Assert.DoesNotContain("App.Run", await Incoming());
        Assert.Contains("QueueReader.Load",callers);
        Assert.Contains("QueueReader.Load",(await Query("relations","App.Run")).GetProperty("text").GetString());
        var map = await Query("relations","--map");
        Assert.Contains(map.GetProperty("nodes").EnumerateArray(),n => n.GetProperty("name").GetString() == "QueueReader");
        Assert.DoesNotContain(map.GetProperty("nodes").EnumerateArray(),n => n.GetProperty("name").GetString() == "ObsoleteWidget");
        Assert.Equal(before, File.ReadAllBytes(main.IndexPath));
        File.AppendAllText(Path.Combine(main.Root,"Store.cs"),"\nclass Next {}");
        Assert.Equal(0,(await Run("sync","--trusted","--root",main.Root)).Exit);
        Assert.Equal("WORKTREE_BASE_CHANGED",Code((await Run("locate","App","--root",branch.Root)).Json));
        Assert.Contains("WORKTREE_BASE_CHANGED", await Incoming());
        await Query("sync","--trusted");
        Assert.Empty((await Query("locate","Next")).GetProperty("results").EnumerateArray());
        Assert.Contains("QueueReader.Load", await Incoming());
    }
}
