namespace SharpDeps.Cli.Tests;

using SharpDeps.Mcp;

public sealed partial class IncrementalSyncTests
{
    [Fact]
    public async Task PolicyCompilesOnlyTheRequestedExamplesWithoutRunningCodeAndMapsDiagnosticsToMarkdown()
    {
        var project = Path.Combine(Root, "Library/Library.csproj");
        File.WriteAllText(project, """
            <Project Sdk="Microsoft.NET.Sdk"><PropertyGroup>
              <TargetFrameworks>net10.0;net11.0</TargetFrameworks>
              <ImplicitUsings>enable</ImplicitUsings>
            </PropertyGroup></Project>
            """);
        File.WriteAllText(LibrarySourcePath, """
            global using Alias = System.Text.StringBuilder;
            public static class Library
            {
                public const int Number = 0;
                public static int Read() => 42;
            #if NET11_0
                public static int Next() => 43;
            #endif
            }
            namespace Core { public static class Sender {
            #if NET11_0
                public static int Use() => Adapter.Facade.Forward();
            #endif
            } }
            namespace Adapter { public static class Facade {
            #if NET10_0
                public static int Forward() => Data.Store.Load();
            #else
                public static int Forward() => 42;
            #endif
            } }
            namespace Data { public static class Store { public static int Load() => 42; } }
            """);
        var marker = Path.Combine(Root, "executed.txt");
        File.WriteAllText(GuidePath, $$"""
            # Use Library.Read

            Library.Read is also available.

            ~~~csharp
            File.WriteAllText(@"{{marker}}", new Alias("executed").ToString());
            _ = Library.Read();
            ~~~

            ## New API

            > ~~~cs
            > _ = Library.Next();
            > #if NET10_0
            > #error private diagnostic marker
            > #endif
            > ~~~

            ~~~js
            Library.DoesNotExist();
            ~~~
            """.ReplaceLineEndings("\r\n"));
        using var writer = await RestoreAndOpenWriterAsync();
        await PublishInitialAsync(writer, token);
        object Settings(string tfm) => new { examples = new { project = "Library/Library.csproj", tfm } };
        var errors = await RunPolicy(Settings("net10.0"), 1);
        Assert.Equal(2, errors.GetProperty("examplesChecked").GetInt32());
        var issue = Assert.Single(errors.GetProperty("findings").EnumerateArray(), row => row.GetProperty("code").GetString() == "CS0117");
        Assert.Equal("VerifiedStatic", issue.GetProperty("resolutionKind").GetString());
        Assert.Contains("CS1029", errors.GetRawText());
        Assert.DoesNotContain("private diagnostic marker", errors.GetRawText());
        Assert.Equal("New API", issue.GetProperty("heading").GetString());
        var span = issue.GetProperty("evidenceSpan");
        Assert.Equal("Guide.md", span.GetProperty("filePath").GetString());
        Assert.Equal("net10.0", span.GetProperty("tfm").GetString());
        Assert.Equal(13, span.GetProperty("startLine").GetInt32());
        Assert.Equal(13, span.GetProperty("endLine").GetInt32());
        var clean = await RunPolicy(Settings("net11.0"), 0);
        Assert.Equal(0, clean.GetProperty("newViolations").GetInt32());
        Assert.Empty(clean.GetProperty("findings").EnumerateArray());
        Assert.DoesNotContain(marker, clean.GetRawText());
        Assert.False(File.Exists(marker));
        var missing = await RunPolicy(Settings("net9.0"), 4);
        Assert.Contains("unavailable-variant", missing.GetProperty("completeness").GetProperty("partialReasons").GetRawText());
        Assert.Equal(0, missing.GetProperty("examplesChecked").GetInt32());
        await RunPolicy(new { forbid = new[] { new { scope = "namespace", from = "Core", to = "Data", transitive = true } } }, 0);
    }

    [Fact]
    public async Task PolicySeparatesDirectAndTransitiveReferencesAndFreezesOnlyTheOriginalViolations()
    {
        var library = Path.Combine(Root, "Library/Library.csproj");
        Directory.CreateDirectory(Path.Combine(Root, "Data"));
        File.Copy(library, Path.Combine(Root, "Data/Data.csproj"));
        File.WriteAllText(library, File.ReadAllText(library).Replace("</Project>",
            """<ItemGroup><ProjectReference Include="../Data/Data.csproj" /></ItemGroup></Project>"""), Encoding.UTF8);
        File.WriteAllText(options.Target, File.ReadAllText(options.Target).Replace("</Solution>",
            """<Project Path="Data/Data.csproj" /></Solution>"""));
        File.WriteAllText(AppSourcePath, """
            namespace Domain { public class A { public int Read() => Bridge.B.Read(); } }
            namespace Bridge { public class B { public static int Read() => Infrastructure.C.Read(); } }
            namespace Infrastructure { public class C { public static int Read() => Library.Read(); public static int Read(int x) => x; } }
            namespace DomainExtra { public class D { public int Bad() => Infrastructure.C.Read(); } }
            """);
        using var writer = await RestoreAndOpenWriterAsync();
        await PublishInitialAsync(writer, token);
        object ProjectRules(bool transitive) => new { forbid = new[] { new { scope = "project", from = "App", to = "Data", transitive } } };
        await RunPolicy(ProjectRules(false), 0);
        var dependencies = await RunPolicy(ProjectRules(true), 1);
        var dependency = Assert.Single(dependencies.GetProperty("findings").EnumerateArray());
        Assert.Equal("transitive", dependency.GetProperty("dependency").GetString());
        Assert.Equal("Library/Library.csproj", dependency.GetProperty("via")[0].GetProperty("filePath").GetString());
        object Rules(bool transitive, params string[] baseline) => new
        {
            forbid = new object[]
            {
                new { scope = "namespace", from = "Domain", to = "Infrastructure", transitive },
                new { scope = "project", from = "App", to = "Library" }
            },
            baseline
        };
        var direct = await RunPolicy(Rules(false), 1);
        var project = Assert.Single(direct.GetProperty("findings").EnumerateArray());
        Assert.Equal("project", project.GetProperty("scope").GetString());
        Assert.Equal("direct", project.GetProperty("dependency").GetString());
        var first = await RunPolicy(Rules(true), 1);
        var chain = Assert.Single(first.GetProperty("findings").EnumerateArray(),
            item => item.GetProperty("dependency").GetString() == "transitive");
        Assert.Equal(new[] { "Domain", "Bridge", "Infrastructure" }, chain.GetProperty("path").EnumerateArray().Select(s => s.GetString()));
        var baseline = first.GetProperty("findings").EnumerateArray().Select(v => v.GetProperty("key").GetString()!).ToArray();
        var accepted = await RunPolicy(Rules(true, baseline), 0);
        Assert.All(accepted.GetProperty("findings").EnumerateArray(), item => Assert.True(item.GetProperty("baseline").GetBoolean()));
        File.WriteAllText(AppSourcePath, "\n\n" + File.ReadAllText(AppSourcePath) + """

            namespace Domain { public class Extra { public int Added() => Infrastructure.C.Read(); } }
            """);
        var stale = await RunPolicy(Rules(true, baseline), 4);
        Assert.Equal("stale", stale.GetProperty("completeness").GetProperty("freshness").GetString());
        using var executor = new CoordinatorExecutor(writer);
        await PublishOnceAsync(writer, executor);
        var changed = await RunPolicy(Rules(true, baseline), 1);
        var findings = changed.GetProperty("findings").EnumerateArray().ToArray();
        Assert.Equal(2, findings.Count(f => f.GetProperty("baseline").GetBoolean()));
        Assert.Contains(findings, f => !f.GetProperty("baseline").GetBoolean()
            && f.GetProperty("dependency").GetString() == "direct"
            && f.GetProperty("evidenceSpan").GetProperty("filePath").GetString() == "App/App.cs");
        var frozen = findings.Select(f => f.GetProperty("key").GetString()!).ToArray();
        File.WriteAllText(AppSourcePath, File.ReadAllText(AppSourcePath).Replace("Added() => Infrastructure.C.Read()",
            "Added() => Infrastructure.C.Read() + Infrastructure.C.Read(1)"));
        await PublishOnceAsync(writer, executor);
        var overload = await RunPolicy(Rules(true, frozen), 1);
        Assert.Equal(1, overload.GetProperty("newViolations").GetInt32());
        Assert.Contains(overload.GetProperty("findings").EnumerateArray(), item => !item.GetProperty("baseline").GetBoolean()
            && item.GetProperty("target").GetString() == "M:Infrastructure.C.Read(System.Int32)");
        File.AppendAllText(Path.Combine(Root, "Library/obj/project.assets.json"), "\n");
        var changedAssets = await RunPolicy(ProjectRules(true), 4);
        Assert.Equal("stale", changedAssets.GetProperty("completeness").GetProperty("freshness").GetString());
    }

    [Fact]
    public async Task PolicyDoesNotAttributeCompositionRootRegistrationsToTheInterfaceNamespace()
    {
        File.WriteAllText(Path.Combine(Root, "App/App.csproj"), """
            <Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>
            <ItemGroup><FrameworkReference Include="Microsoft.AspNetCore.App" /></ItemGroup></Project>
            """);
        File.WriteAllText(AppSourcePath, """
            using Microsoft.Extensions.DependencyInjection;
            namespace Domain { public interface IStore { } }
            namespace Infrastructure { public class Store : Domain.IStore { } }
            namespace Composition { class Startup {
                void Register(IServiceCollection services) => services.AddScoped<Domain.IStore, Infrastructure.Store>();
            } }
            """);
        using var writer = await RestoreAndOpenWriterAsync();
        await PublishInitialAsync(writer, token);
        await RunPolicy(new { forbid = new[] { new { scope = "namespace", from = "Domain", to = "Infrastructure" } } }, 0);
    }

    [Fact]
    public async Task PolicyRejectsOutsidePathsUntrustedReadsAndMixedModesThroughCliAndMcp()
    {
        using var writer = await RestoreAndOpenWriterAsync();
        await PublishInitialAsync(writer, token);
        const string policy = "policy.json";
        var host = CliArguments.Parse(["mcp", "--root", Root, "--trusted"]);
        var workspace = CliWorkspace.Resolve(host);
        await using var adapter = new McpQueryAdapter((name, input, ct) => CliApplication.CallAsync(host, workspace, name, input, ct));
        var request = JsonSerializer.SerializeToElement(new { policy });
        var blocked = await CliApplication.CallAsync(CliArguments.Parse(["mcp"]), workspace, "check_docs", request, token);
        Assert.True(blocked.Error);
        Assert.Contains("WORKSPACE_UNTRUSTED", blocked.Text);
        var outside = await adapter.CallAsync("check_docs", JsonSerializer.SerializeToElement(new { policy = "../outside.json" }), token);
        Assert.True(outside.Error);
        Assert.Contains("PATH_OUTSIDE_ROOT", outside.Text);
        var mixed = JsonSerializer.SerializeToElement(new { policy, checks = new[] { "docs" } });
        await Assert.ThrowsAsync<McpArgumentException>(() => adapter.CallAsync("check_docs", mixed, token).AsTask());
        var bad = await RunPolicy(new { examples = new { project = "../outside.csproj", tfm = "net11.0" } }, 5);
        Assert.Contains("PATH_OUTSIDE_ROOT", bad.GetRawText());
        var invalid = await RunPolicy(new { ban = "not a policy" }, 2);
        Assert.Contains("POLICY_INVALID", invalid.GetRawText());
        var result = await RunPolicy(new { forbid = new[] { new { scope = "project", from = "Library", to = "App" } } }, 0);
        var ok = await adapter.CallAsync("check_docs", request, token);
        Assert.False(ok.Error, ok.Text);
        Assert.Equal(result.GetRawText(), ok.Text);
        using var output = new StringWriter();
        Assert.Equal(2, await CliApplication.RunAsync(["check-docs", "--root", Root, "--trusted", "--policy", policy, "--path-prefix", "docs"],
            output, TextWriter.Null, token));
    }

    private async Task<JsonElement> RunPolicy(object settings, int expectedExit)
    {
        File.WriteAllText(Path.Combine(Root, "policy.json"), JsonSerializer.Serialize(settings));
        using var output = new StringWriter();
        var exit = await CliApplication.RunAsync(["check", "--root", Root, "--trusted", "--policy", "policy.json", "--json"],
            output, TextWriter.Null, token);
        Assert.True(expectedExit == exit, $"expected {expectedExit}, got {exit} {output}");
        return JsonElement.Parse(output.ToString());
    }
}
