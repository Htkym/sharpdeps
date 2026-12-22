using System.Diagnostics;
using SharpDeps.Analysis.Roslyn;
using SharpDeps.Analysis.Core.Identity;
using Xunit;

namespace SharpDeps.Analysis.Tests;

[Collection("semantic")]
public sealed class SolutionFilterTargetTests
{
    [Theory]
    [InlineData("net11.0", "not available")]
    [InlineData("net10.0", "conflict")]
    public async Task RejectsMissingFrameworksAndIncompatibleReferences(string framework, string reason)
    {
        var root = TestPaths.Fixture("semantic-baseline");
        var domain = Identity.ProjectLogicalId(Identity.WorkspaceRootId(root), "src/Domain/Domain.csproj");
        var options = new SemanticLoadOptions(Path.Combine(root, "SemanticBaseline.sln"),
            ProjectVariants: [new(domain, framework)]);
        Assert.True(SemanticEnvironment.TryRegister(TestPaths.RepositoryRoot, out var failure), failure);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            SemanticLoader.LoadAsync(options, TestContext.Current.CancellationToken));
        Assert.Contains(reason, error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task SiblingFilterUsesParentSourceRootAndRequestedTargetFramework()
    {
        var root = Directory.CreateTempSubdirectory("semantic-slnf-").FullName;
        try
        {
            var solution = Directory.CreateDirectory(Path.Combine(root, "solution")).FullName;
            var caller = Directory.CreateDirectory(Path.Combine(solution, "Caller")).FullName;
            var filters = Directory.CreateDirectory(Path.Combine(root, "filters")).FullName;
            File.Copy(Path.Combine(TestPaths.RepositoryRoot, "global.json"), Path.Combine(solution, "global.json"));
            File.WriteAllText(Path.Combine(caller, "Caller.csproj"), """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFrameworks>net10.0;net11.0</TargetFrameworks></PropertyGroup>
                </Project>
                """);
            File.WriteAllText(Path.Combine(caller, "Caller.cs"), "public class Caller { }");
            File.WriteAllText(Path.Combine(solution, "Target.sln"), """
                Microsoft Visual Studio Solution File, Format Version 12.00
                Project("{FAE04EC0-301F-11D3-BF4B-00C04F79EFBC}") = "Caller", "Caller\Caller.csproj", "{E740BFDB-CFC0-49C5-9CC2-5D7DE7BAD1D6}"
                EndProject
                Global
                    GlobalSection(SolutionConfigurationPlatforms) = preSolution
                        Debug|Any CPU = Debug|Any CPU
                    EndGlobalSection
                    GlobalSection(ProjectConfigurationPlatforms) = postSolution
                        {E740BFDB-CFC0-49C5-9CC2-5D7DE7BAD1D6}.Debug|Any CPU.ActiveCfg = Debug|Any CPU
                        {E740BFDB-CFC0-49C5-9CC2-5D7DE7BAD1D6}.Debug|Any CPU.Build.0 = Debug|Any CPU
                    EndGlobalSection
                EndGlobal
                """);
            var filter = Path.Combine(filters, "Target.slnf");
            File.WriteAllText(filter, """{"solution":{"path":"../solution/Target.sln","projects":["Caller/Caller.csproj"]}}""");
            var rootId = Identity.WorkspaceRootId(solution);
            var projectLogicalId = Identity.ProjectLogicalId(rootId, "Caller/Caller.csproj");
            await RunDotnetAsync(solution, "restore", "Target.sln");
            Assert.True(SemanticEnvironment.TryRegister(TestPaths.RepositoryRoot, out var reason), reason);
            var load = await SemanticLoader.LoadAsync(new(filter,
                ProjectVariants: [new(projectLogicalId, "net10.0")]), TestContext.Current.CancellationToken);
            var variant = Assert.Single(load.Report.Variants);
            Assert.Equal("net10.0", variant.TargetFramework);
            Assert.Equal(Path.Combine(caller, "Caller.csproj"), variant.ProjectPath);
            Assert.Contains(load.Compilations[variant.VariantKey].SyntaxTrees,
                tree => tree.FilePath == Path.Combine(caller, "Caller.cs"));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static async Task RunDotnetAsync(string directory, params string[] arguments)
    {
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
            {
                WorkingDirectory = directory,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            }
        };
        foreach (var argument in arguments)
            process.StartInfo.ArgumentList.Add(argument);
        process.Start();
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(2));
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();
            throw;
        }
        Assert.True(process.ExitCode == 0, $"dotnet exited {process.ExitCode}:\n{await output}\n{await error}");
    }
}
