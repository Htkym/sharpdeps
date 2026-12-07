namespace SharpDeps.Mcp.Tests;

using System.Diagnostics;
using System.Text.Json;
using Xunit;

public sealed class SlnfTargetTests
{
    [Fact]
    public async Task ExplicitFilterTargetIndexesAndUpdatesSelectedProjects()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(4));
        var token = deadline.Token;
        var temporaryPath = OperatingSystem.IsMacOS() ? "/private/tmp" : Path.GetTempPath();
        var root = Directory.CreateDirectory(Path.Combine(temporaryPath, "slnf-" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            var parent = Directory.CreateDirectory(Path.Combine(root, "solution")).FullName;
            var filters = Directory.CreateDirectory(Path.Combine(root, "filters")).FullName;
            File.WriteAllText(Path.Combine(parent, "global.json"), """{"sdk":{"version":"11.0.100","rollForward":"disable"}}""");
            File.WriteAllText(Path.Combine(filters, "global.json"), """{"sdk":{"version":"0.0.1","rollForward":"disable"}}""");
            WriteProject("Caller", "public sealed class Caller { public int SelectedCall() => Library.SelectedDependency(); }",
                """<ItemGroup><ProjectReference Include="../Library/Library.csproj" /></ItemGroup>""");
            WriteProject("Library", "public static class Library { public static int SelectedDependency() => 23; }");
            WriteProject("Outside", "public sealed class Outside { public int LaterSelection() => 42; }");
            File.WriteAllText(Path.Combine(parent, "App.slnx"),
                """<Solution><Project Path="Caller/Caller.csproj" /><Project Path="Library/Library.csproj" /><Project Path="Outside/Outside.csproj" /></Solution>""");
            SetFilter(@"Caller\Caller.csproj", @"Shared\Shared.shproj");
            File.WriteAllText(Path.Combine(parent, "NuGet.Config"), "<configuration><packageSources><clear /></packageSources></configuration>");
            using (var restore = Start(parent, "restore", "App.slnx", "--configfile", "NuGet.Config", "-p:NuGetAudit=false"))
            {
                var stdout = restore.StandardOutput.ReadToEndAsync(token);
                var stderr = restore.StandardError.ReadToEndAsync(token);
                try { await restore.WaitForExitAsync(token); }
                finally { await Stop(restore); }
                var output = (await stdout) + (await stderr);
                Assert.True(restore.ExitCode == 0, output);
            }

            using var process = Start(parent, typeof(McpQueryAdapter).Assembly.Location, "--root", root, "--trusted", "--allow-mutations");
            var errors = process.StandardError.ReadToEndAsync(token);
            try
            {
                await Send(new { jsonrpc = "2.0", id = 1, method = "initialize", @params = new
                {
                    protocolVersion = "2025-11-25", capabilities = new { }, clientInfo = new { name = "slnf-test", version = "1" }
                } });
                Assert.True((await Reply(1)).TryGetProperty("result", out _));
                await Send(new { jsonrpc = "2.0", method = "notifications/initialized" });

                var selection = new { target = "filters/App.slnf" };
                var firstGeneration = Generation(await Call(2, "index", selection));
                var call = Assert.Single(await Find(3, "SelectedCall")).GetProperty("id").GetString()!;
                var dependency = Assert.Single(await Find(4,"SelectedDependency")).GetProperty("id").GetString();
                var relations = await Call(11,"relations",new { ids=new[]{call},edgeKinds=new[]{"calls"} });
                var edges = JsonSerializer.Deserialize<JsonElement>(AssertSuccess(relations)).GetProperty("results")[0].GetProperty("relations");
                Assert.Contains(edges.EnumerateArray(), e=>e.GetProperty("targetId").GetString()==dependency);
                Assert.Empty(await Find(5,"LaterSelection"));

                var rejected = await Call(6, "update", new { selection.target, projects = new[] { "solution/Outside/Outside.csproj" } });
                Assert.True(rejected.GetProperty("isError").GetBoolean());
                Assert.Contains("CLI_PROJECT_OUTSIDE_FILTER", Message(rejected));
                Assert.Equal(call,Assert.Single(await Find(7,"SelectedCall")).GetProperty("id").GetString());

                SetFilter(@"Outside\Outside.csproj");
                Assert.Equal(firstGeneration + 1, Generation(await Call(8, "update", selection)));
                Assert.NotEmpty(await Find(9,"LaterSelection"));
                Assert.Empty(await Find(10,"SelectedCall"));
                process.StandardInput.Close();
                await process.WaitForExitAsync(token);
                Assert.True(process.ExitCode == 0, await errors);
            }
            finally
            {
                await Stop(process);
            }

            async Task Send(object message)
            {
                await process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(message).AsMemory(), token);
                await process.StandardInput.FlushAsync(token);
            }

            async Task<JsonElement> Reply(int id)
            {
                var line = await process.StandardOutput.ReadLineAsync(token);
                Assert.True(line is not null, line is null ? await errors : "");
                using var reply = JsonDocument.Parse(line!);
                Assert.Equal(id, reply.RootElement.GetProperty("id").GetInt32());
                return reply.RootElement.Clone();
            }

            async Task<JsonElement> Call(int id, string name, object arguments)
            {
                await Send(new { jsonrpc = "2.0", id, method = "tools/call", @params = new { name, arguments } });
                return (await Reply(id)).GetProperty("result");
            }

            async Task<JsonElement[]> Find(int id,string query)
            {
                var result = await Call(id,"find_symbols",new {query});
                return JsonSerializer.Deserialize<JsonElement>(AssertSuccess(result)).GetProperty("results")[0]
                    .GetProperty("matches").EnumerateArray().ToArray();
            }

            void SetFilter(params string[] projects) => File.WriteAllText(Path.Combine(filters, "App.slnf"),
                JsonSerializer.Serialize(new { solution = new { path = @"..\solution\App.slnx", projects } }),
                new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

            void WriteProject(string name, string code, string items = "")
            {
                var directory = Directory.CreateDirectory(Path.Combine(parent, name)).FullName;
                File.WriteAllText(Path.Combine(directory, name + ".csproj"),
                    $"""<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>{items}</Project>""");
                File.WriteAllText(Path.Combine(directory, name + ".cs"), code);
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static string AssertSuccess(JsonElement result)
    {
        Assert.False(result.GetProperty("isError").GetBoolean(), result.GetRawText());
        return Message(result);
    }

    private static long Generation(JsonElement result)
    {
        AssertSuccess(result);
        return result.GetProperty("structuredContent").GetProperty("result").GetProperty("generation").GetInt64();
    }

    private static async Task Stop(Process process)
    {
        if (process.HasExited) return;
        process.Kill(entireProcessTree: true);
        await process.WaitForExitAsync(CancellationToken.None);
    }

    private static string Message(JsonElement result) => result.GetProperty("content")[0].GetProperty("text").GetString()!;

    private static Process Start(string directory, params string[] arguments)
    {
        var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        {
            WorkingDirectory = directory, RedirectStandardInput = true, RedirectStandardOutput = true,
            RedirectStandardError = true, UseShellExecute = false
        };
        foreach (var key in start.Environment.Keys.Where(key =>
            key.StartsWith("MSBuild", StringComparison.OrdinalIgnoreCase)
            || key.StartsWith("DOTNET_MSBUILD_SDK_RESOLVER_", StringComparison.OrdinalIgnoreCase)).ToArray())
            start.Environment.Remove(key);
        start.Environment["MSBUILDDISABLENODEREUSE"] = "1";
        start.Environment["DOTNET_CLI_USE_MSBUILD_SERVER"] = "0";
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        return Process.Start(start)!;
    }
}
