namespace SharpDeps.Mcp.Tests;

using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using SharpDeps.Analysis.Contracts.Harness;
using SharpDeps.Analysis.Core.Identity;
using SharpDeps.Cli;
using SharpDeps.Index;
using SharpDeps.Query;
using Xunit;

public sealed class McpFlowTests(ITestOutputHelper output)
{
    [Fact]
    public async Task SymbolToolsReturnOneCanonicalJsonPayloadAndKeepSourceTrust()
    {
        using var fixture = new Fixture();
        await using var trusted = new McpQueryAdapter(new(fixture.Root, Trusted: true));
        foreach (var (operation, input, args) in new (string, object, string[])[] {
            ("lookup", new {query = "Service"}, ["--term", "Service"]),
            ("find_symbols", new {query = "Service"}, ["--term", "Service"]),
            ("read_symbols", new {ids = new[] {fixture.Symbol}}, ["--ids", fixture.Symbol]),
            ("relations", new {ids = new[] {fixture.Occurrence}}, ["--ids", fixture.Occurrence]),
            ("check_docs", new {}, []) })
        {
            using var cli = new StringWriter();
            var exit = await CliApplication.RunAsync([operation.Replace('_','-'), "--root", fixture.Root, "--trusted", ..args],
                cli, TextWriter.Null, TestContext.Current.CancellationToken);
            Assert.Equal(0, exit);
            var reply = await trusted.CallAsync(new() {Name = operation,
                Arguments = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(JsonSerializer.Serialize(input))});
            Assert.False(reply.IsError);
            Assert.Equal(cli.ToString().TrimEnd(), Assert.IsType<TextContentBlock>(Assert.Single(reply.Content)).Text);
        }
        await using var untrusted = new McpQueryAdapter(new(fixture.Root));
        var denied = await untrusted.CallAsync(new() { Name = "read_symbols", Arguments = new Dictionary<string, JsonElement>
            { ["ids"] = JsonSerializer.SerializeToElement(new[] {fixture.Symbol}) } });
        Assert.True(denied.IsError);
        Assert.Contains("WORKSPACE_UNTRUSTED", Assert.IsType<TextContentBlock>(Assert.Single(denied.Content)).Text);
    }

    [Fact]
    public async Task RepeatedSavedQueriesSeeFileReplacementWorkspaceChangesAndUncheckpointedWrites()
    {
        using var fixture = new Fixture();
        using var other = new Fixture();
        await using var host = new McpQueryAdapter(new(fixture.Root));
        var request = new CallToolRequestParams { Name = "find_symbols",
            Arguments = new Dictionary<string, JsonElement> { ["query"] = JsonSerializer.SerializeToElement("Service") } };
        async Task<string> Answer()
        {
            var result = await host.CallAsync(request, TestContext.Current.CancellationToken);
            return Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text;
        }
        var first = await Answer();
        Assert.Contains(fixture.Symbol, first);
        Assert.Equal(first, await Answer());
        Assert.Equal(first, await Answer());

        foreach (var suffix in new[] { "", "-wal", "-shm" })
        {
            var file = fixture.IndexPath + suffix;
            File.Copy(file, file + ".replacement");
            File.Move(file + ".replacement", file, overwrite: true);
            Assert.Equal(first, await Answer());
            using (File.Open(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
            File.Move(file, file + ".old");
            try { Assert.Contains(suffix == "" ? "INDEX_NOT_FOUND" : "INDEX_RECOVERY_REQUIRED", await Answer()); }
            finally { File.Move(file + ".old", file); }
            Assert.Equal(first, await Answer());
        }

        File.Move(fixture.IndexPath, fixture.IndexPath + ".saved");
        File.Copy(other.IndexPath, fixture.IndexPath);
        try { Assert.Contains("INDEX_WORKSPACE_MISMATCH", await Answer()); }
        finally { File.Move(fixture.IndexPath + ".saved", fixture.IndexPath, true); }
        Assert.Equal(first, await Answer());

        var config = Path.Combine(fixture.Root, ".sharpdeps", "workspace.json");
        var previous = File.ReadAllText(config);
        var modified = File.GetLastWriteTimeUtc(config);
        File.WriteAllText(config, previous.Replace(fixture.Workspace.ToString(), Guid.Empty.ToString(), StringComparison.OrdinalIgnoreCase));
        File.SetLastWriteTimeUtc(config, modified);
        try { Assert.Contains("WORKSPACE_STATE_INVALID", await Answer()); }
        finally { File.WriteAllText(config, previous); }
        Assert.Equal(first, await Answer());
        Assert.Equal(first, await Answer());

        using var writer = new Microsoft.Data.Sqlite.SqliteConnection(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
            { DataSource = fixture.IndexPath, Pooling = false }.ToString());
        writer.Open();
        using var change = writer.CreateCommand();
        change.CommandText = "PRAGMA wal_autocheckpoint=0; UPDATE graph_symbols SET name='Changed' WHERE id=$id;";
        change.Parameters.AddWithValue("$id", fixture.Symbol);
        change.ExecuteNonQuery();
        Assert.True(new FileInfo(fixture.IndexPath + "-wal").Length > 0);
        Assert.Contains("Changed", await Answer());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NewLookupNamesInAWarmHostFollowTheCurrentPinnedProjection(bool largeWalIndex)
    {
        using var fixture = new Fixture(httpGetLiterals: Enumerable.Range(0, 12).Select(i => "route" + i).ToArray());
        await using var warmHost = new McpQueryAdapter(new(fixture.Root));
        async Task<string> Lookup(McpQueryAdapter host, string name)
        {
            var reply = await host.CallAsync(new() { Name = "lookup", Arguments = new Dictionary<string, JsonElement>
                { ["query"] = JsonSerializer.SerializeToElement(name), ["kind"] = JsonSerializer.SerializeToElement("Member") } },
                TestContext.Current.CancellationToken);
            Assert.False(reply.IsError);
            return Assert.IsType<TextContentBlock>(Assert.Single(reply.Content)).Text;
        }
        var expected = new List<string>();
        for (var i = 0; i < 8; i++)
        {
            await using var freshHost = new McpQueryAdapter(new(fixture.Root));
            expected.Add(await Lookup(freshHost, "Lookup" + i));
            Assert.Contains("App.cs:", expected[i]);
        }
        if (largeWalIndex)
        {
            using var walIndex = new FileStream(fixture.IndexPath + "-shm", FileMode.Open, FileAccess.Write, FileShare.None);
            walIndex.SetLength(4 * 1024 * 1024);
        }
        for (var i = 0; i < expected.Count; i++)
            Assert.Equal(expected[i], await Lookup(warmHost, "Lookup" + i));

        using var writer = new Microsoft.Data.Sqlite.SqliteConnection(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
            { DataSource = fixture.IndexPath, Pooling = false }.ToString());
        writer.Open();
        using var edit = writer.CreateCommand();
        edit.CommandText = """
            PRAGMA wal_autocheckpoint=0;
            UPDATE graph_locations SET start_line=777
            WHERE logical_id IN (SELECT id FROM graph_symbols WHERE name='Lookup9');
            """;
        edit.ExecuteNonQuery();
        Assert.Contains("App.cs:777", await Lookup(warmHost, "Lookup9"));
    }

    public static bool WindowsFileGuards => OperatingSystem.IsWindows();

    [Fact(Skip = "Windows file-oplock regression", SkipUnless = nameof(WindowsFileGuards))]
    public void SparseLargeIndexAdmitsNovelNamesAndVerifiesRepeatedSqlAgainstTheOrdinaryReader()
    {
        using var fixture = new Fixture(httpGetLiterals: Enumerable.Range(0, 12).Select(i => "route" + i).ToArray());
        using (var file = File.Open(fixture.IndexPath, FileMode.Open, FileAccess.Write, FileShare.None))
        {
            Assert.True(SetSparse(file.SafeFileHandle, 0x900c4, 0, 0, 0, 0, out _, 0));
            file.SetLength((1L << 30) + 65536);
        }
        var token = TestContext.Current.CancellationToken;
        using var host = new WarmGraphQuery();
        var reads = 0;
        JsonElement Query(string operation, object args)
        {
            var input = JsonSerializer.SerializeToElement(args);
            return host.Query(fixture.IndexPath, fixture.Root, operation, input, () =>
            {
                reads++;
                using var reader = IndexReader.Open(fixture.IndexPath, fixture.Workspace, token);
                return reader.QueryGraph(operation, input, fixture.Root, trusted: false, token);
            }, token);
        }
        Query("lookup", new { query = "Missing0" });
        Query("lookup", new { queries = new[] { "Lookup0", "Missing1" } });
        Query("lookup", new { query = "Missing2" });
        Query("lookup", new { query = "Lookup1", kind = "Member" });
        var afterCalibration = reads;
        var novel = Query("lookup", new { query = "Lookup2", kind = "Member" });
        Assert.Contains("App.cs:", novel.GetProperty("at").GetString());
        Assert.Equal(afterCalibration, reads);

        var term = new { query = "Service", maxResultsPerQuery = 1 };
        var canonical = Query("find_symbols", term);
        var afterFirst = reads;
        Assert.True(JsonElement.DeepEquals(canonical, Query("find_symbols", term)));
        Assert.True(JsonElement.DeepEquals(canonical, Query("find_symbols", term)));
        Assert.Equal(afterFirst, reads);

        var shm = fixture.IndexPath + "-shm";
        var original = File.ReadAllBytes(shm);
        using (var edit = File.Open(shm, FileMode.Open, FileAccess.Write, FileShare.ReadWrite))
        {
            edit.Position = 12;
            edit.WriteByte(0);
        }
        try
        {
            Query("find_symbols", term);
            Assert.True(reads > afterFirst);
        }
        finally { File.WriteAllBytes(shm, original); }

        var updateQuery = new { query = "Service", maxResultsPerQuery = 2 };
        Query("find_symbols", updateQuery);
        var replaced = fixture.IndexPath + ".replacement";
        File.WriteAllText(replaced, "replacement");
        using var writer = new Microsoft.Data.Sqlite.SqliteConnection(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
            { DataSource = fixture.IndexPath, Pooling = false }.ToString());
        bool committed = false, replaceWasBlocked = false;
        host.DuringGuardedRead = () =>
        {
            host.DuringGuardedRead = null;
            try { File.Move(replaced, fixture.IndexPath, overwrite: true); }
            catch (IOException) { replaceWasBlocked = true; }
            catch (UnauthorizedAccessException) { replaceWasBlocked = true; }
            writer.Open();
            using var edit = writer.CreateCommand();
            edit.CommandText = "PRAGMA wal_autocheckpoint=0; UPDATE graph_symbols SET name='ChangedWhileReading' WHERE id=$id";
            edit.Parameters.AddWithValue("$id", fixture.Symbol);
            edit.ExecuteNonQuery();
            committed = true;
        };
        var refreshed = Query("find_symbols", updateQuery);
        Assert.True(committed);
        Assert.True(replaceWasBlocked);
        Assert.Contains("ChangedWhileReading", refreshed.GetRawText());
        writer.Close();
        File.Move(replaced, fixture.IndexPath, overwrite: true);
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", EntryPoint = "DeviceIoControl", SetLastError = true)]
    private static extern bool SetSparse(Microsoft.Win32.SafeHandles.SafeFileHandle file, uint code, nint input,
        int inputBytes, nint output, int outputBytes, out int returned, nint overlapped);

    [Fact]
    public async Task IdleReplacementCanRaceWarmHostShutdown()
    {
        using var fixture = new Fixture();
        var token = TestContext.Current.CancellationToken;
        var request = new CallToolRequestParams { Name = "check_docs" };
        for (var i = 0; i < 8; i++)
        {
            await using var host = new McpQueryAdapter(new(fixture.Root));
            for (var j = 0; j < 3; j++) Assert.False((await host.CallAsync(request, token)).IsError);
            var replacement = fixture.IndexPath + ".replacement";
            File.Copy(fixture.IndexPath, replacement);
            using var start = new ManualResetEventSlim();
            var replace = Task.Run(() => { start.Wait(token); File.Move(replacement, fixture.IndexPath, true); }, token);
            start.Set();
            await host.DisposeAsync();
            await replace.WaitAsync(TimeSpan.FromSeconds(10), token);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task ActualStdioSdkLifecycleReturnsOnlyRpcAndClosesOnEof(bool allowMutations, bool modern)
    {
        const string discoveryVersion = "2026-07-28";
        using var fixture = new Fixture();
        var analyzer = new DirectoryInfo(AppContext.BaseDirectory);
        while (analyzer is not null && !File.Exists(Path.Combine(analyzer.FullName, "SharpDeps.Analyzer.slnx"))) analyzer = analyzer.Parent;
        Assert.NotNull(analyzer);
        var configuration = Directory.GetParent(Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory))!.Name;
        var dll = Path.Combine(analyzer.FullName, "src", "SharpDeps.Mcp", "bin", configuration, "net11.0", "SharpDeps.Mcp.dll");
        Assert.True(File.Exists(dll));
        var executable = Environment.GetEnvironmentVariable("SHARPDEPS_MCP_TEST_EXECUTABLE");
        var start = new ProcessStartInfo(executable ?? Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        { UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
        if (executable is null) start.ArgumentList.Add(dll);
        foreach (var argument in new[] { "--root", fixture.Root, "--trusted" }) start.ArgumentList.Add(argument);
        if (allowMutations)
        {
            start.ArgumentList.Add("--allow-mutations");
            SelectFixtureSdk(start);
            try { await PrepareScopedProjectsAsync(fixture.Root, analyzer.Parent!.FullName); }
            catch (Exception error) { output.WriteLine("Scoped fixture setup: {0}", error); throw; }
        }
        using var process = Process.Start(start)!;
        var stderr = process.StandardError.ReadToEndAsync();
        var cancellationReplySeen = false;
        try
        {
            if (modern)
            {
                await Send("""{"jsonrpc":"2.0","id":1,"method":"server/discover"}""");
                using var discovered = await Reply(1);
                var result = discovered.RootElement.GetProperty("result");
                Assert.Contains(result.GetProperty("supportedVersions").EnumerateArray(),
                    version => version.GetString() == discoveryVersion);
                Assert.True(result.GetProperty("capabilities").TryGetProperty("tools", out _));
                AssertInstructions(result);
            }
            else
            {
                await Send("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-11-25","capabilities":{},"clientInfo":{"name":"sharpdeps-test","version":"1"}}}""");
                using (var ready = await Reply(1))
                {
                    var initialized = ready.RootElement.GetProperty("result");
                    Assert.Equal("2025-11-25", initialized.GetProperty("protocolVersion").GetString());
                    AssertInstructions(initialized);
                }
                await Send("""{"jsonrpc":"2.0","method":"notifications/initialized"}""");
            }
            await Send("""{"jsonrpc":"2.0","id":2,"method":"tools/list"}""");
            using (var listed = await Reply(2))
            {
                var tools = listed.RootElement.GetProperty("result").GetProperty("tools").EnumerateArray().ToArray();
                Assert.Equal(allowMutations ? 7 : 5, tools.Length);
                foreach (var name in new[] { "lookup", "find_symbols", "read_symbols", "relations", "check_docs" })
                    Assert.Single(tools,t => t.GetProperty("name").GetString() == name);
            }
            await Call(8,"find_symbols",new { query = new { unexpected = "nested" } });
            using (var rejected = await Reply(8)) Assert.Equal(-32602,rejected.RootElement.GetProperty("error").GetProperty("code").GetInt32());
            await Call(3,"find_symbols",new { query = "Service" });
            using (var found = await Reply(3)) Assert.NotEmpty(Matches(found));
            var selection = new { target = "Playback.slnx", projects = new[] { "App.csproj", "Playback/Services.csproj" },
                configuration = "Release", targetFramework = "net10.0" };
            await Call(4, "index", selection);
            using (var indexed = await Reply(4))
            {
                if (allowMutations) AssertMutation(indexed, "index");
                else Assert.Equal(-32602, indexed.RootElement.GetProperty("error").GetProperty("code").GetInt32());
            }
            if (allowMutations)
            {
                await Call(24,"find_symbols",new { query="HandlePlayback" });
                using var handler = await Reply(24);
                var id = Matches(handler)[0].GetProperty("id").GetString();
                await Call(25,"read_symbols",new { ids=new[] {id} });
                using (var body = await Reply(25)) Assert.Contains("HandlePlayback",Payload(body).GetRawText());
                await Call(26,"relations",new { ids=new[] {id},edgeKinds=new[] {"calls"} });
                using (var edges = await Reply(26)) Assert.Contains("calls",Payload(edges).GetRawText());
                File.AppendAllText(Path.Combine(fixture.Root, "App.cs"), " public sealed class Added { }");
                await Call(5, "update", selection);
                using (var updated = await Reply(5)) AssertMutation(updated, "update");
                await Call(6,"find_symbols",new { query="Added" });
                using (var saved=await Reply(6)) Assert.NotEmpty(Matches(saved));
                var leasePath = fixture.IndexPath + ".writer.lock";
                var ownerPath = fixture.IndexPath + ".owner.json";
                var priorOwner = ReadOwner(ownerPath);
                Assert.False(WriterLeaseHeld(leasePath));
                File.WriteAllLines(Path.Combine(fixture.Root, "Playback", "Pending.cs"), Enumerable.Range(0, 5000)
                    .Select(i => $"public sealed class PendingMutation{i} {{ }}"));
                await Call(27, "update", selection);
                var wait = Stopwatch.StartNew();
                while (ReadOwner(ownerPath) == priorOwner && wait.Elapsed < TimeSpan.FromSeconds(30) && !process.HasExited)
                    await Task.Delay(20);
                Assert.NotEqual(priorOwner, ReadOwner(ownerPath));
                Assert.True(WriterLeaseHeld(leasePath));
                await Send("""{"jsonrpc":"2.0","method":"notifications/cancelled","params":{"requestId":27,"reason":"stdio lifecycle test"}}""");
                await Send("""{"jsonrpc":"2.0","id":28,"method":"tools/list"}""");
                using (var live = await Reply(28))
                    Assert.Equal(7, live.RootElement.GetProperty("result").GetProperty("tools").GetArrayLength());
                wait.Restart();
                while (WriterLeaseHeld(leasePath) && wait.Elapsed < TimeSpan.FromSeconds(30) && !process.HasExited)
                    await Task.Delay(20);
                Assert.False(WriterLeaseHeld(leasePath));
                await Call(29,"find_symbols",new { query="Added" });
                using (var committed=await Reply(29)) Assert.NotEmpty(Matches(committed));
                using var latest = IndexReader.Open(fixture.IndexPath,fixture.Workspace);
                var generation = latest.Snapshot().Graph.Generation;
                Assert.InRange(generation,3,4);
                await Call(30,"find_symbols",new { query="PendingMutation0" });
                using var pending = await Reply(30);
                Assert.Equal(generation == 3,Matches(pending).Length == 0);
            }
            process.StandardInput.Close();
            var trailing = process.StandardOutput.ReadToEndAsync();
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            foreach (var line in (await trailing.WaitAsync(TimeSpan.FromSeconds(10))).Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                using var reply = JsonDocument.Parse(line);
                AssertCancellation(reply.RootElement);
            }
            Assert.Equal(0, process.ExitCode);
            Assert.True(string.IsNullOrWhiteSpace(await stderr));
        }
        catch (Exception error)
        {
            output.WriteLine("MCP stdio flow failed before cleanup: {0}", error);
            throw;
        }
        finally
        {
            // This test created this exact Process handle; a timed-out fixture must not leave its host running.
            if (!process.HasExited) { process.Kill(entireProcessTree: true); await process.WaitForExitAsync(); }
            try
            {
                var diagnostic = await stderr.WaitAsync(TimeSpan.FromSeconds(10));
                if (!string.IsNullOrWhiteSpace(diagnostic))
                    output.WriteLine("MCP fixture stderr: {0}", diagnostic);
            }
            catch (TimeoutException)
            {
                output.WriteLine("MCP fixture stderr did not close within 10 seconds after host exit.");
            }
        }
        async Task Send(string line)
        {
            if (modern)
            {
                var message = JsonNode.Parse(line)!.AsObject();
                var parameters = message["params"] as JsonObject;
                if (parameters is null)
                    message["params"] = parameters = new JsonObject();
                parameters["_meta"] = new JsonObject
                {
                    ["io.modelcontextprotocol/protocolVersion"] = discoveryVersion,
                    ["io.modelcontextprotocol/clientInfo"] = new JsonObject { ["name"] = "sharpdeps-test", ["version"] = "1" },
                    ["io.modelcontextprotocol/clientCapabilities"] = new JsonObject()
                };
                line = message.ToJsonString();
            }
            await process.StandardInput.WriteLineAsync(line);
            await process.StandardInput.FlushAsync();
        }
        Task Call(int id, string name, object arguments) => Send(JsonSerializer.Serialize(new {
            jsonrpc = "2.0", id, method = "tools/call", @params = new { name, arguments }
        }));
        async Task<JsonDocument> Reply(int id)
        {
            while (true)
            {
                var line = await process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(90));
                Assert.NotNull(line);
                var reply = JsonDocument.Parse(line);
                if (reply.RootElement.GetProperty("id").GetInt32() == id)
                {
                    Assert.Equal("2.0", reply.RootElement.GetProperty("jsonrpc").GetString());
                    return reply;
                }
                using (reply) AssertCancellation(reply.RootElement);
            }
        }
        void AssertCancellation(JsonElement reply)
        {
            Assert.True(allowMutations && !modern && !cancellationReplySeen, reply.GetRawText());
            Assert.Equal("2.0", reply.GetProperty("jsonrpc").GetString());
            Assert.Equal(27, reply.GetProperty("id").GetInt32());
            if (reply.TryGetProperty("error", out var error))
                Assert.Equal(-32800, error.GetProperty("code").GetInt32());
            else
                Assert.Contains(reply.GetProperty("result").GetProperty("structuredContent").GetProperty("errors").EnumerateArray(),
                    item => item.GetProperty("code").GetString() == "CANCELLED");
            cancellationReplySeen = true;
        }
        static string ReadOwner(string path)
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        }
        static bool WriterLeaseHeld(string path)
        {
            try { using var lease = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None); return false; }
            catch (IOException error) when ((error.HResult & 0xffff) is 11 or 32 or 35) { return true; }
        }
        static JsonElement Payload(JsonDocument reply)
        {
            var result = reply.RootElement.GetProperty("result");
            Assert.False(result.GetProperty("isError").GetBoolean(),result.GetRawText());
            return JsonSerializer.Deserialize<JsonElement>(result.GetProperty("content")[0].GetProperty("text").GetString()!);
        }
        static JsonElement[] Matches(JsonDocument reply) =>
            Payload(reply).GetProperty("results")[0].GetProperty("matches").EnumerateArray().ToArray();
        static void AssertInstructions(JsonElement result)
        {
            var instructions = result.GetProperty("instructions").GetString();
            Assert.Contains("check_docs",instructions);
            Assert.DoesNotContain("split-v1",instructions);
        }
        static void AssertMutation(JsonDocument reply, string command)
        {
            var result = reply.RootElement.GetProperty("result");
            Assert.False(result.GetProperty("isError").GetBoolean(), result.GetRawText());
            var content = result.GetProperty("structuredContent");
            Assert.Equal(command, content.GetProperty("command").GetString());
            Assert.Empty(content.GetProperty("errors").EnumerateArray());
        }
    }

    private static async Task PrepareScopedProjectsAsync(string root, string repository)
    {
        void Write(string path, string text) => File.WriteAllText(Path.Combine(root, path), text);
        Directory.CreateDirectory(Path.Combine(root, "Playback"));
        Directory.CreateDirectory(Path.Combine(root, ".nuget"));
        using (var cache = File.Create(Path.Combine(root, ".nuget", "unused.nupkg")))
            cache.SetLength(257L * 1024 * 1024);
        Write("Playback.slnx", """<Solution><Project Path="App.csproj" /><Project Path="Playback/Services.csproj" /></Solution>""");
        Write("Playback/Services.csproj", """
            <Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>
            """);
        Write("Playback/PlayService.cs", "public static class PlayService { public static int ReadPlayback() => 7; }");
        Write("QueryHandler.cs", """
            public sealed class QueryHandler
            {
                public int HandlePlayback() => PlayService.ReadPlayback();
            }
            """);
        Write("App.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework><EnableDefaultCompileItems>false</EnableDefaultCompileItems></PropertyGroup>
              <ItemGroup><Compile Include="App.cs;QueryHandler.cs" /><ProjectReference Include="Playback/Services.csproj" /></ItemGroup>
            </Project>
            """);
        File.Copy(Path.Combine(repository, "tests", "fixtures", "semantic-baseline", "global.json"), Path.Combine(root, "global.json"));
        Write("NuGet.Config", "<configuration><packageSources><clear /></packageSources></configuration>");
        var start = new ProcessStartInfo(FixedQueryReplay.Dotnet) { WorkingDirectory = root, UseShellExecute = false,
            CreateNoWindow = true, ArgumentList = { "restore", "App.csproj", "--configfile", "NuGet.Config", "--disable-build-servers", "-m:1",
            "-flp:logfile=restore.log;verbosity=minimal" } };
        SelectFixtureSdk(start);
        using var restore = Process.Start(start)!;
        try { await restore.WaitForExitAsync().WaitAsync(TimeSpan.FromMinutes(2)); }
        finally
        {
            if (!restore.HasExited) { restore.Kill(entireProcessTree: true); await restore.WaitForExitAsync(); }
        }
        Assert.True(restore.ExitCode == 0, File.ReadAllText(Path.Combine(root, "restore.log")));
    }

    // dotnet test may have selected a different SDK than the fixture's global.json.
    private static void SelectFixtureSdk(ProcessStartInfo start)
    {
        foreach (var key in start.Environment.Keys.Where(key => key.StartsWith("MSBuild", StringComparison.OrdinalIgnoreCase)
            || key.StartsWith("DOTNET_MSBUILD_SDK_RESOLVER_", StringComparison.OrdinalIgnoreCase)).ToArray())
            start.Environment.Remove(key);
        start.Environment["MSBUILDDISABLENODEREUSE"] = "1";
        start.Environment["DOTNET_CLI_USE_MSBUILD_SERVER"] = "0";
    }

    private sealed class Fixture : IDisposable
    {
        private static readonly string Base = OperatingSystem.IsMacOS()
            ? "/private/tmp/sharpdeps-mcp-fixtures" : Path.Combine(Path.GetTempPath(), "sharpdeps-mcp-fixtures");
        public string Root { get; } = Path.Combine(Base, Guid.NewGuid().ToString("N"));
        public Guid Workspace { get; } = Guid.NewGuid();
        public string IndexPath => Path.Combine(Root, ".sharpdeps", "index.sqlite");
        public const string Code = "public sealed class Service { public int Value => 7; }\n";
        public const string HttpGetBody = "=> 7;";
        public string SavedText { get; }
        public string SourceHash { get; }
        public string? RelatedText { get; }
        public string Project => HarnessIdentity.ProjectId(Workspace, "App.csproj");
        public string Variant => HarnessIdentity.VariantId(Workspace, Project, "net10.0", "Debug");
        public string Symbol { get; }
        public string Occurrence { get; }
        public IReadOnlyDictionary<string, string> HttpGetOccurrences { get; }
        public Fixture(bool addScopes = false, string? code = null, IReadOnlyList<string>? httpGetLiterals = null, bool related = false)
        {
            var httpGetOccurrences = new Dictionary<string, string>(StringComparer.Ordinal);
            HttpGetOccurrences = httpGetOccurrences;
            var sites = new List<(string Template, int NameStart, HarnessRawSpan Literal, string MemberName, HarnessRawSpan Declaration)>();
            if (httpGetLiterals is not null)
            {
                Assert.Null(code);
                var source = new StringBuilder("public sealed class Service {\n");
                foreach (var template in httpGetLiterals)
                {
                    var declarationStart = source.Length + 4;
                    var memberName = "Lookup" + sites.Count;
                    source.Append("    [");
                    var nameStart = source.Length;
                    source.Append("HttpGet(");
                    var literalStart = source.Length;
                    var raw = JsonSerializer.Serialize(template);
                    source.Append(raw).Append(")]\n");
                    source.Append("    public int ").Append(memberName).Append("() ").Append(HttpGetBody);
                    sites.Add((template, nameStart, new(literalStart, raw.Length), memberName,
                        new(declarationStart, source.Length - declarationStart)));
                    source.Append('\n');
                }
                code = source.Append("}\n").ToString();
            }
            code ??= related ? "public sealed class Service { public int Run() => Helper.Value(); }\n" : Code;
            SavedText = code.TrimEnd('\r', '\n');
            SourceHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(code))).ToLowerInvariant();
            Directory.CreateDirectory(Path.GetDirectoryName(IndexPath)!);
            File.WriteAllText(Path.Combine(Root, ".sharpdeps", "workspace.json"), JsonSerializer.Serialize(
                new { schemaVersion = 1, workspaceUuid = Workspace, cursorKey = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)) }));
            File.WriteAllText(Path.Combine(Root, "App.cs"), code, new UTF8Encoding(false));
            var location = new HarnessLocation("App.cs", null, SourceHash, new(0, SavedText.Length));
            var workspace = HarnessIdentity.WorkspaceId(Workspace);
            var project = HarnessIdentity.ProjectId(Workspace, "App.csproj");
            var variant = HarnessIdentity.VariantId(Workspace, project, "net10.0", "Debug");
            Symbol = HarnessIdentity.LogicalSymbolId(Workspace, project, "type", "T:Service");
            Occurrence = HarnessIdentity.SymbolOccurrenceId(Workspace, Symbol, variant);
            var variants = new List<HarnessVariant> { new(variant, project, "net10.0", "Debug", null, null, null) };
            var occurrences = new List<HarnessSymbolOccurrence>
            { new(Occurrence, Symbol, variant, location, [location]) };
            var nodes = new List<HarnessNode>
            {
                new(workspace, HarnessNodeKind.Workspace, "Workspace", null, null),
                new(project, HarnessNodeKind.Project, "App", workspace, null),
                new(Symbol, HarnessNodeKind.Type, "Service", project, null)
            };
            var edges = new List<HarnessEdge>();
            var search = new List<IndexSearchText> { new(Symbol, "Service", "Service", "", "", "App.cs") };
            var files = new List<IndexFile> { new("App.cs", "App.cs", "source", SourceHash, Encoding.UTF8.GetByteCount(code), code.Length) };
            if (related)
            {
                RelatedText = "public static int Value() { /* " + new string('x', 3000) + " */ return 7; }";
                var helperText = "public static class Helper { " + RelatedText + " }\n";
                var helperHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(helperText))).ToLowerInvariant();
                File.WriteAllText(Path.Combine(Root, "Helper.cs"), helperText, new UTF8Encoding(false));
                var helper = HarnessIdentity.LogicalSymbolId(Workspace, project, "type", "T:Helper");
                var caller = HarnessIdentity.LogicalSymbolId(Workspace, project, "method", "M:Service.Run");
                var callee = HarnessIdentity.LogicalSymbolId(Workspace, project, "method", "M:Helper.Value");
                var callerOccurrence = HarnessIdentity.SymbolOccurrenceId(Workspace, caller, variant);
                var calleeOccurrence = HarnessIdentity.SymbolOccurrenceId(Workspace, callee, variant);
                var callerStart = code.IndexOf("public int Run", StringComparison.Ordinal);
                var callerLocation = location with { RawSpan = new(callerStart, code.IndexOf(';', callerStart) + 1 - callerStart) };
                var calleeLocation = new HarnessLocation("Helper.cs", null, helperHash,
                    new(helperText.IndexOf(RelatedText, StringComparison.Ordinal), RelatedText.Length));
                nodes.Add(new(helper, HarnessNodeKind.Type, "Helper", project, null));
                nodes.Add(new(caller, HarnessNodeKind.Member, "Run", Symbol, null, "M:Service.Run"));
                nodes.Add(new(callee, HarnessNodeKind.Member, "Value", helper, null, "M:Helper.Value"));
                occurrences.Add(new(callerOccurrence, caller, variant, callerLocation, [callerLocation]));
                occurrences.Add(new(calleeOccurrence, callee, variant, calleeLocation, [calleeLocation]));
                edges.Add(new("service-calls-helper", caller, callee, callerOccurrence, calleeOccurrence,
                    variant, "calls", HarnessCertainty.Resolved, "roslyn-call", callerLocation, "userSource"));
                files.Add(new("Helper.cs", "Helper.cs", "source", helperHash, Encoding.UTF8.GetByteCount(helperText), helperText.Length));
            }

            if (sites.Count != 0)
            {
                var attribute = HarnessIdentity.ExternalSymbolId(Workspace,
                    "Microsoft.AspNetCore.Mvc.Core, Version=10.0.0.0, Culture=neutral, PublicKeyToken=adb9793829ddae60",
                    "type", "T:Microsoft.AspNetCore.Mvc.HttpGetAttribute");
                nodes.Add(new(attribute, HarnessNodeKind.ExternalSymbol, "HttpGetAttribute", workspace, null));
                for (var index = 0; index < sites.Count; index++)
                {
                    var site = sites[index];
                    var signature = "M:Service." + site.MemberName;
                    var member = HarnessIdentity.LogicalSymbolId(Workspace, project, "method", signature);
                    var occurrence = HarnessIdentity.SymbolOccurrenceId(Workspace, member, variant);
                    var memberLocation = location with { RawSpan = site.Declaration };
                    occurrences.Add(new(occurrence, member, variant, memberLocation, [memberLocation]));
                    nodes.Add(new(member, HarnessNodeKind.Member, site.MemberName, Symbol, null, signature));
                    httpGetOccurrences.Add(site.Template, occurrence);
                    edges.Add(new("http-get-" + index, member, attribute, occurrence, null, variant,
                        "attribute", HarnessCertainty.Resolved, "roslyn-declaration", location with { RawSpan = new(site.NameStart, 7) }, "userSource")
                    {
                        HttpGetDeclaration = new(HarnessHttpGetDeclarationState.Saved, site.Template, site.Literal)
                    });
                    search.Add(new(member, site.MemberName, "int Service." + site.MemberName + "()", "", "", "App.cs"));
                }
            }
            if (addScopes)
            {
                var alternate = HarnessIdentity.VariantId(Workspace, project, "net10.0", "Release");
                variants.Add(new(alternate, project, "net10.0", "Release", null, null, null));
                occurrences.Add(new(HarnessIdentity.SymbolOccurrenceId(Workspace, Symbol, alternate), Symbol, alternate, location, [location]));
            }
            var graph = new HarnessGraphEnvelope(HarnessGraphContract.Format, HarnessGraphContract.SchemaVersion,
                HarnessGraphContract.IdentityVersion, workspace, "mcp-fixture", 1, HarnessCoverage.Partial,
                variants, nodes, occurrences, edges, [], null);
            using var writer = IndexWriter.Open(Root, IndexPath, Workspace, isTrusted: true);
            writer.Commit(IndexStage.Create(new IndexSnapshot(graph, files, [], [], search)));
        }
        public void Dispose()
        {
            var prefix = Path.GetFullPath(Base) + Path.DirectorySeparatorChar;
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (!Path.GetFullPath(Root).StartsWith(prefix, comparison)) throw new InvalidOperationException("Fixture cleanup escaped its dedicated root.");
            Directory.Delete(Root, recursive: true);
        }
    }
}
