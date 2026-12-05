namespace SharpDeps.Cli.Tests;

using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Security.Cryptography;
using System.Xml.Linq;
using SharpDeps.Index;
using SharpDeps.Query;
using Xunit;

public sealed class Sdk11IncrementalAcceptanceTests(ITestOutputHelper output)
{
    public sealed class Sdk10Oracle
    {
        [Fact]
        [Trait("ControlledSdkOracle", "true")]
        public async Task Sdk100404()
        {
            using var fixture = new Fixture("10.0.404", "net10.0", writeProjects: false, controlled: true);
            fixture.AddPackage();
            await fixture.Restore("App.csproj", lockFile: true);
            var options = fixture.Options with { Target = Path.Combine(fixture.Root, "App.csproj") };
            var prime = await fixture.Run("prime-package-cache", options: options);
            var baseline = await fixture.Run("package-baseline", prime.Snapshot, options);
            var proof = baseline.Snapshot.Files.SingleOrDefault(f => f.Reuse is not null)?.Reuse;
            Assert.True(proof is not null, fixture.ProofDiagnostic("package-baseline"));
            Assert.Equal("10.0.404", Path.GetFileName(proof.SdkPath));
            Assert.Equal(0, Count(baseline, "cli.compilerErrors"));
            var updated = await fixture.Run("package-unchanged", baseline.Snapshot, options);
            Assert.Equal(1, Count(updated, "cli.semanticGraphReused"));
            AssertEquivalent(baseline, updated);
        }
    }

    public sealed class Sdk11Oracle(ITestOutputHelper output)
    {
        [Fact]
        [Trait("ControlledSdkOracle", "true")]
        public async Task Sdk110100()
        {
            const string sdk = "11.0.100";
            const string tfm = "net11.0";

            using var fixture = new Fixture(sdk, tfm, controlled: true);
            await fixture.Restore();
            var baseline = await fixture.Run("baseline", options: fixture.Options with
            {
                AllowSemanticReuse = false
            });
            var proof = baseline.Snapshot.Files.SingleOrDefault(f => f.Reuse is not null)?.Reuse;
            Assert.True(proof is not null, fixture.ProofDiagnostic("baseline"));
            Assert.Equal(sdk, Path.GetFileName(proof.SdkPath));
            Assert.Equal(2, baseline.Snapshot.Graph.Variants.Count);
            Assert.All(baseline.Snapshot.Graph.Variants, variant => Assert.Equal(tfm, variant.TargetFramework));
            output.WriteLine($"SDK {proof.SdkPath}; TFM {tfm}; dependency hash {proof.DependencyHash}");
            var updated = await fixture.Run("unchanged", baseline.Snapshot);
            Assert.True(Count(updated, "cli.semanticGraphReused") == 1, fixture.ProofDiagnostic("unchanged"));
            AssertEquivalent(baseline, updated);
        }
    }

    public sealed class LegacyIndex
    {
        [Fact]
        public async Task Reads051ThenUpdates()
        {
            using var fixture = new Fixture("10.0.404", "net10.0", writeProjects: false);
            var legacy = Path.Combine(RepositoryRoot(), "tests", "fixtures", "incremental-sdk11");
            using var provenance = JsonDocument.Parse(File.ReadAllText(Path.Combine(legacy, "provenance.json")));
            var uuid = provenance.RootElement.GetProperty("workspaceUuid").GetGuid();
            var target = Path.Combine(fixture.Root, "Legacy.csproj");
            foreach (var suffix in new[] { "", "-wal", "-shm" })
                File.Copy(Path.Combine(legacy, "index-0.5.1.sqlite" + suffix), fixture.Options.IndexPath + suffix);
            File.Copy(Path.Combine(legacy, "Legacy.csproj"), target);
            File.Copy(Path.Combine(legacy, "Legacy.cs"), Path.Combine(fixture.Root, "Legacy.cs"));
            fixture.Write(".sharpdeps/workspace.json", JsonSerializer.Serialize(
                new CliWorkspaceState(1, uuid, Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))), QueryJson.Options));

            var previous = await Find("LegacyService");
            Assert.NotNull(previous.Snapshot);
            Assert.Equal(1, previous.Snapshot.Generation);
            Assert.Contains(previous.Items, item => item.Name == "LegacyService");

            fixture.Write("Legacy.cs", "public class UpdatedService { public int Value => 2; }");
            await fixture.Restore("Legacy.csproj");
            using var update = JsonDocument.Parse(await RunCli("update", "--target", "Legacy.csproj", "--trusted", "--timeout-seconds", "0"));
            var generation = previous.Snapshot.Generation + 1;
            Assert.Equal(generation, update.RootElement.GetProperty("result").GetProperty("generation").GetInt64());
            var current = await Find("UpdatedService");
            Assert.NotNull(current.Snapshot);
            Assert.Equal(generation, current.Snapshot.Generation);
            Assert.Contains(current.Items, item => item.Name == "UpdatedService");
            Assert.DoesNotContain((await Find("LegacyService")).Items, item => item.Name == "LegacyService");

            async Task<SymbolQueryEnvelope> Find(string term)
            {
                var result = JsonSerializer.Deserialize<SymbolQueryEnvelope>(
                    await RunCli("find-symbols", "--term", term, "--max-milliseconds", "30000"), QueryJson.Options);
                return Assert.IsType<SymbolQueryEnvelope>(result);
            }

            async Task<string> RunCli(string command, params string[] args)
            {
                var result = Path.Combine(fixture.Root, ".sharpdeps", "cli-result.json");
                await OracleProcess.ExecuteAsync(fixture.Root,
                    [typeof(OracleProcess).Assembly.Location, "--oracle-cli", result, command, "--root", fixture.Root, .. args],
                    fixture.Token);
                return File.ReadAllText(result);
            }
        }

        private static string RepositoryRoot([CallerFilePath] string source = "")
            => Environment.GetEnvironmentVariable("SHARPDEPS_TEST_REPOSITORY_ROOT")
                ?? Path.GetFullPath(Path.Combine(Path.GetDirectoryName(source)
                    ?? throw new InvalidOperationException("The test source path has no directory."), "..", "..", ".."));
    }

    [Fact]
    public async Task MatchesFreshIndexAfterSourceAndReferenceEdits()
    {
        var net10 = VerifyEdits("10.0.404", "net10.0");
        if (Directory.GetParent(SdkProfileTestData.InstalledSdk("11.0.100")) is { } sdkRoot
            && sdkRoot.EnumerateDirectories("11.*").Any())
            await Task.WhenAll(net10, VerifyEdits("11.0.100", "net11.0"));
        else
        {
            output.WriteLine("net11.0 equivalence was not run: no .NET 11 SDK is installed.");
            await net10;
        }
    }

    private async Task VerifyEdits(string sdk, string tfm)
    {
        using var fixture = new Fixture(sdk, tfm, preferExactSdk: true);
        fixture.Write("Directory.Build.props", "<Project><Import Project=\"Compiler.props\" /></Project>");
        fixture.Write("Compiler.props", "<Project><PropertyGroup><DefineConstants>FEATURE_A</DefineConstants></PropertyGroup></Project>");
        fixture.Write("B/Shared.cs", """
            public class Shared { public int Value => 1; }
            #if FEATURE_A
            public class BeforeImport {}
            #else
            public class AfterImport {}
            #endif
            """);
        await fixture.Restore();
        var previous = await fixture.Run("baseline");
        var proof = Assert.Single(previous.Snapshot.Files, f => f.RelativePath == "Fixture.slnx").Reuse;
        var incremental = tfm == "net10.0" && (proof?.Projects is not null
            || OperatingSystem.IsWindows() && Directory.Exists(SdkProfileTestData.InstalledSdk(sdk)));
        if (incremental)
            Assert.True(proof?.Projects is not null, fixture.ProofDiagnostic("baseline"));
        if (tfm == "net11.0")
            Assert.Null(proof?.Projects);

        fixture.Write("A/Service.cs", "\npublic class Service { public int Run() => new Shared().Value + 1; }");
        previous = await CheckUpdate("source", previous, incremental ? 1 : 0);
        fixture.Write("A/A.csproj", Fixture.Project(tfm, reference: false));
        fixture.Write("A/Service.cs", "public class Service { public int Run() => 2; }");
        await fixture.Restore();
        fixture.Write("Compiler.props", "<Project><PropertyGroup><DefineConstants>FEATURE_B</DefineConstants></PropertyGroup></Project>");
        var afterImport = await CheckUpdate("reference-and-import", previous, 0);
        Assert.NotEmpty(afterImport.Fts["AfterImport"]);
        Assert.Empty(afterImport.Fts["BeforeImport"]);

        async Task<OracleObservation> CheckUpdate(string step, OracleObservation before, int expectedReused)
        {
            var updated = await fixture.Run(step, before.Snapshot);
            var fresh = await fixture.Run(step + "-fresh", before.Snapshot, fixture.Options with
            {
                IndexPath = Path.Combine(fixture.Root, ".sharpdeps", step + "-fresh.sqlite"),
                AllowSemanticReuse = false
            });
            Assert.Equal(before.Snapshot.Graph.Generation + 1, updated.Snapshot.Graph.Generation);
            Assert.Equal(0, Count(updated, "cli.semanticGraphReused"));
            Assert.Equal(expectedReused, Count(updated, "cli.projectCollectorsReused"));
            Assert.Equal(2 - expectedReused, Count(updated, "cli.projectCollectorsExtracted"));
            if (expectedReused == 1)
            {
                var shared = Assert.Single(before.Snapshot.Files, file => file.RelativePath == "B/Shared.cs");
                var projects = Assert.IsType<IndexProjectReuse>(proof?.Projects);
                var owner = Assert.Single(projects.Variants, variant => variant.SourceIds.Contains(shared.SourceId));
                Assert.Contains(updated.Snapshot.Graph.Diagnostics ?? [], d => d.Code == "cli.projectReused." + owner.VariantId);
            }
            output.WriteLine($"{tfm} {step}: {expectedReused} project collectors reused");
            AssertEquivalent(fresh, updated);
            return updated;
        }
    }

    public sealed class Publication
    {
        [Fact]
        public async Task KeepsPriorGenerationOnFailure()
        {
            using var fixture = new Fixture("10.0.404", "net10.0");
            fixture.Write("Directory.Build.targets", "<Project />");
            await fixture.Restore();
            var baseline = await fixture.Run("baseline");
            Assert.DoesNotContain(baseline.Snapshot.Files, f => f.Reuse is not null);
            var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Run("failure", baseline.Snapshot,
                beforeCommit: new("A/Service.cs", "public class ChangedDuringPublication {}")));
            Assert.Equal("SOURCE_CHANGED_SINCE_STAGING", fixture.FailureCode("failure", failure));
            using var reader = IndexReader.Open(fixture.Options.IndexPath, fixture.Options.WorkspaceUuid, fixture.Token);
            Assert.Equal(baseline.Snapshot.Graph.Generation, reader.Snapshot().Graph.Generation);
            Assert.Equal(baseline.Snapshot.Graph.SnapshotId, reader.Snapshot().Graph.SnapshotId);
            Assert.NotEmpty(reader.Search("Service", 20));
        }

        [Fact]
        public async Task LimitedIndexFreshnessStaysUnverified()
        {
            using var fixture = new Fixture("10.0.404", "net10.0");
            await fixture.Restore();
            var limited = await fixture.Run("limited", options: fixture.Options with
            {
                ProjectPaths = [Path.Combine(fixture.Root, "B", "B.csproj")]
            });
            Assert.Equal("unverified", new QueryWorkspace(fixture.Root).Verify(limited.Snapshot, fixture.Token).State);
        }
    }

    private static int Count(OracleObservation observation, string code)
        => observation.Snapshot.Graph.Diagnostics?.SingleOrDefault(d => d.Code == code)?.Count ?? 0;

    private static void AssertEquivalent(OracleObservation fresh, OracleObservation updated)
    {
        Assert.NotEqual(fresh.ProcessId, updated.ProcessId);
        var differences = FullBuildOracle.Differences(fresh, updated);
        Assert.True(differences.Count == 0, string.Join(Environment.NewLine, differences.Take(20)));
    }

    private sealed class Fixture : IDisposable
    {
        private readonly string directory = Path.Combine(Path.GetTempPath(), "sdk11-oracle", Guid.NewGuid().ToString("N"));
        private readonly string? exactSdk;
        internal string Root { get; }
        internal CliIndexOptions Options { get; }
        internal CancellationToken Token => TestContext.Current.CancellationToken;

        internal Fixture(string sdk, string tfm, bool writeProjects = true, bool controlled = false, bool preferExactSdk = false)
        {
            exactSdk = controlled ? sdk : null;
            Root = Path.Combine(directory, "workspace");
            Options = new(Root, Path.Combine(Root, "Fixture.slnx"), Path.Combine(Root, ".sharpdeps", "index.sqlite"),
                Guid.NewGuid(), AllowSemanticReuse: true);
            if (controlled || preferExactSdk && Directory.Exists(SdkProfileTestData.InstalledSdk(sdk)))
                Write("global.json", JsonSerializer.Serialize(new { sdk = new { version = sdk, rollForward = "disable" } }));
            else
                Directory.CreateDirectory(Root);
            Directory.CreateDirectory(Path.Combine(Root, ".sharpdeps"));
            if (writeProjects)
            {
                Write("Fixture.slnx", "<Solution><Project Path=\"A/A.csproj\"/><Project Path=\"B/B.csproj\"/></Solution>");
                Write("A/A.csproj", Project(tfm, reference: true));
                Write("B/B.csproj", Project(tfm, reference: false));
                Write("A/Service.cs", "public class Service { public int Run() => new Shared().Value; }");
                Write("B/Shared.cs", "public class Shared { public int Value => 1; }");
            }
            File.WriteAllText(Path.Combine(directory, "restore.config"), "<configuration><packageSources><clear /></packageSources></configuration>");
        }

        internal static string Project(string tfm, bool reference)
            => $"<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>{tfm}</TargetFramework>"
                + "<EnableNETAnalyzers>false</EnableNETAnalyzers></PropertyGroup>"
                + (reference ? "<ItemGroup><ProjectReference Include=\"../B/B.csproj\" /></ItemGroup>" : "") + "</Project>";

        internal void AddPackage()
        {
            Write("App.csproj", SdkProfileTestData.Project);
            Write("Service.cs", "public class Service { public int Run() => ProofPackage.PackageApi.Value; }");
            const string archive = "proof.package.1.0.0.nupkg";
            var feed = Directory.CreateDirectory(Path.Combine(directory, "feed")).FullName;
            File.WriteAllBytes(Path.Combine(feed, archive), SdkProfileTestData.PackageFiles()[archive]);
            File.WriteAllText(Path.Combine(directory, "restore.config"), new XElement("configuration",
                new XElement("packageSources", new XElement("clear"),
                    new XElement("add", new XAttribute("key", "fixture"), new XAttribute("value", feed)))).ToString());
        }

        internal Task Restore(string target = "Fixture.slnx", bool lockFile = false) => OracleProcess.ExecuteAsync(Root,
            ["restore", target, "--configfile", Path.Combine(directory, "restore.config"), "--verbosity", "quiet",
                $"-p:RestorePackagesWithLockFile={lockFile}", "-p:NuGetAudit=false"],
            Token, packageRoot: Path.Combine(directory, "packages"));

        internal Task<OracleObservation> Run(string label, IndexSnapshot? previous = null, CliIndexOptions? options = null,
            OracleFileMutation? beforeCommit = null) => OracleProcess.RunAsync(new(options ?? Options, previous, ["Service", "Shared", "BeforeImport", "AfterImport"])
            {
                BeforeCommit = beforeCommit,
                ExactSdkVersion = exactSdk
            }, directory, label, Token);

        internal string? FailureCode(string label, Exception error)
        {
            var path = Path.Combine(directory, label + ".result.failure.json");
            Assert.True(File.Exists(path), error.ToString());
            using var failure = JsonDocument.Parse(File.ReadAllText(path));
            return failure.RootElement.GetProperty("code").GetString();
        }

        internal string ProofDiagnostic(string label)
            => File.ReadAllText(Path.Combine(directory, label + ".result.proof-diagnostic.json"));

        internal void Write(string relative, string text)
        {
            var path = Path.Combine(Root, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path) ?? Root);
            File.WriteAllText(path, text);
        }

        public void Dispose() => Directory.Delete(directory, recursive: true);
    }
}
