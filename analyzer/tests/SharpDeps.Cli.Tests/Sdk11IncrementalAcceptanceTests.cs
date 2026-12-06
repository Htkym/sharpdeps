namespace SharpDeps.Cli.Tests;

using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Security.Cryptography;
using System.Xml.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using SharpDeps.Index;
using SharpDeps.Query;
using Xunit;

public sealed class Sdk11IncrementalAcceptanceTests(ITestOutputHelper output)
{
    public sealed class Sdk10Oracle(ITestOutputHelper output)
    {
        [Fact]
        [Trait("ControlledSdkOracle", "true")]
        public Task Sdk100404() => VerifyPackageReuse("10.0.404", set: false, output);
    }

    public sealed class Sdk10PackageSetOracle(ITestOutputHelper output)
    {
        [Fact]
        [Trait("ControlledSdkOracle", "true")]
        public Task Sdk100404PackageSet() => VerifyPackageReuse("10.0.404", set: true, output);
    }

    public sealed class Sdk11PackageOracle(ITestOutputHelper output)
    {
        [Fact]
        [Trait("ControlledSdkOracle", "true")]
        public Task Sdk110100Net10Package() => VerifyPackageReuse("11.0.100", set: false, output);
    }

    public sealed class Sdk11PackageSetOracle(ITestOutputHelper output)
    {
        [Fact]
        [Trait("ControlledSdkOracle", "true")]
        public Task Sdk110100Net10PackageSet() => VerifyPackageReuse("11.0.100", set: true, output);
    }

    public sealed class Sdk11Net11PackageOracle(ITestOutputHelper output)
    {
        [Fact]
        [Trait("ControlledSdkOracle", "true")]
        public async Task Sdk110100Net11PackageRejected()
        {
            using var fixture = new Fixture("11.0.100", "net11.0", writeProjects: false, controlled: true);
            var options = fixture.AddPackages("net11.0", set: false);
            await fixture.Restore(options.Target, lockFile: true);
            var prime = await fixture.Run("prime-package-cache", options: options);
            var baseline = await fixture.Run("package-baseline", prime.Snapshot, options);
            Assert.DoesNotContain(baseline.Snapshot.Files, f => f.Reuse is not null);
            Assert.Equal(0, Count(baseline, "cli.compilerErrors"));
            await PackageStep(fixture, options, "package-unchanged", baseline, 0, output);
        }
    }

    private static async Task VerifyPackageReuse(string sdk, bool set, ITestOutputHelper output, bool expectReuse = true)
    {
        using var fixture = new Fixture(sdk, "net10.0", writeProjects: false, controlled: true);
        var options = fixture.AddPackages("net10.0", set);
        await RestorePackageVersion("1.0.0");
        var prime = await fixture.Run("prime-package-cache", options: options);
        var baseline = await fixture.Run("package-baseline", prime.Snapshot, options);
        if (expectReuse)
        {
            var proof = baseline.Snapshot.Files.SingleOrDefault(f => f.Reuse is not null)?.Reuse;
            Assert.True(proof is not null, fixture.ProofDiagnostic("package-baseline"));
            Assert.Equal(sdk, Path.GetFileName(proof.SdkPath));
            output.WriteLine($"SDK {proof.SdkPath}; package set {set}; dependency hash {proof.DependencyHash}");
        }
        else
        {
            AssertPackageFullExtraction(baseline);
        }
        Assert.Equal(0, Count(baseline, "cli.compilerErrors"));
        var unchanged = await PackageStep(fixture, options, "package-unchanged", baseline, expectReuse ? 1 : 0, output,
            requireFullExtraction: !expectReuse);

        var assembly = fixture.PackageAssembly(Fixture.ProofPackage, "1.0.0");
        var bytes = File.ReadAllBytes(assembly);
        var written = File.GetLastWriteTimeUtc(assembly);
        File.WriteAllBytes(assembly, Fixture.CompileAssembly(Fixture.ProofPackage, "public static class OtherApi { public static int Value => 0; }"));
        File.SetLastWriteTimeUtc(assembly, written);
        Assert.False(bytes.AsSpan().SequenceEqual(File.ReadAllBytes(assembly)));
        Assert.Equal(written, File.GetLastWriteTimeUtc(assembly));
        output.WriteLine($"Replaced {assembly} with different bytes at {written:O}");
        var changed = await PackageStep(fixture, options, "package-bytes", unchanged, 0, output,
            requireFullExtraction: !expectReuse);
        Assert.True(Count(changed, "cli.compilerErrors") > 0);
        File.WriteAllBytes(assembly, bytes);
        File.SetLastWriteTimeUtc(assembly, written);

        fixture.UpgradePackage("net10.0", set);
        await RestorePackageVersion("2.0.0");
        await fixture.Run("prime-package-version", options: options with { IndexPath = fixture.Index("prime-package-version") });
        var upgraded = await PackageStep(fixture, options, "package-version", unchanged, 0, output,
            requireFullExtraction: !expectReuse);
        Assert.Equal(0, Count(upgraded, "cli.compilerErrors"));

        async Task RestorePackageVersion(string version)
        {
            await fixture.Restore(options.Target, lockFile: true);
            if (expectReuse)
                return;
            await fixture.Restore(options.Target, lockFile: true, lockedMode: true);
            var lockPath = Path.Combine(fixture.Root, "packages.lock.json");
            using var packageLock = JsonDocument.Parse(File.ReadAllText(lockPath));
            var resolved = packageLock.RootElement.GetProperty("dependencies").GetProperty("net10.0")
                .GetProperty(Fixture.ProofPackage).GetProperty("resolved").GetString();
            Assert.Equal(version, resolved);
            Assert.True(File.Exists(fixture.PackageAssembly(Fixture.ProofPackage, version)));
            output.WriteLine($"SDK {sdk}; locked restore of {Fixture.ProofPackage} {version} at {lockPath}");
        }
    }

    private static async Task<OracleObservation> PackageStep(Fixture fixture, CliIndexOptions options, string step,
        OracleObservation previous, int reused, ITestOutputHelper output, bool requireFullExtraction = false)
    {
        var updated = await fixture.Run(step, previous.Snapshot, options with { IndexPath = fixture.Index(step) });
        var fresh = await fixture.Run(step + "-fresh", previous.Snapshot, options with
        {
            IndexPath = fixture.Index(step + "-fresh"),
            AllowSemanticReuse = false
        });
        Assert.True(Count(updated, "cli.semanticGraphReused") == reused, fixture.ProofDiagnostic(step));
        Assert.Equal(0, Count(fresh, "cli.semanticGraphReused"));
        Assert.True(fresh.Snapshot.Files.Any(f => f.Reuse is not null) == updated.Snapshot.Files.Any(f => f.Reuse is not null),
            fixture.ProofDiagnostic(step) + Environment.NewLine + fixture.ProofDiagnostic(step + "-fresh"));
        if (requireFullExtraction)
        {
            AssertPackageFullExtraction(updated);
            AssertPackageFullExtraction(fresh);
        }
        AssertEquivalent(fresh, updated);
        output.WriteLine($"{step}: reuse {reused}; compiler errors {Count(updated, "cli.compilerErrors")}; full difference count 0");
        return updated;
    }

    private static void AssertPackageFullExtraction(OracleObservation observation)
    {
        Assert.DoesNotContain(observation.Snapshot.Files, file => file.Reuse is not null);
        Assert.Equal(0, Count(observation, "cli.semanticGraphReused"));
        Assert.Equal(0, Count(observation, "cli.projectCollectorsReused"));
        Assert.Equal(1, Count(observation, "cli.projectCollectorsExtracted"));
        Assert.Equal("net10.0", Assert.Single(observation.Snapshot.Graph.Variants).TargetFramework);
        Assert.Contains(observation.Snapshot.Files, file => file.RelativePath == "Service.cs");
    }

    public sealed class LinuxNet10Oracle(ITestOutputHelper output)
    {
        [Fact]
        [Trait("ControlledSdkOracle", "true")]
        public async Task ExactNet10GraphAndPackageFallback()
        {
            Assert.True(OperatingSystem.IsLinux());
            await VerifyExactSdkGraphReuseAsync("10.0.404", "net10.0", output);
            await VerifyPackageReuse("10.0.404", set: false, output, expectReuse: false);
        }
    }

    public sealed class Sdk11Oracle(ITestOutputHelper output)
    {
        [Fact]
        [Trait("ControlledSdkOracle", "true")]
        public Task Sdk110100() => VerifyExactSdkGraphReuseAsync("11.0.100", "net11.0", output);
    }

    private static async Task VerifyExactSdkGraphReuseAsync(string sdk, string tfm, ITestOutputHelper output)
    {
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
        Assert.Equal(0, Count(baseline, "cli.compilerErrors"));
        Assert.Equal(0, Count(baseline, "cli.semanticGraphReused"));
        output.WriteLine($"SDK {proof.SdkPath}; TFM {tfm}; dependency hash {proof.DependencyHash}");
        var updated = await fixture.Run("unchanged", baseline.Snapshot);
        Assert.True(Count(updated, "cli.semanticGraphReused") == 1, fixture.ProofDiagnostic("unchanged"));
        AssertEquivalent(baseline, updated);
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
    public Task MatchesFreshIndexAfterSourceAndReferenceEdits() => VerifyEdits("10.0.404", "net10.0", output);

    public sealed class Net11Edits(ITestOutputHelper output)
    {
        [Fact]
        public Task MatchesFreshIndexAfterSourceAndReferenceEdits()
        {
            if (!(Directory.GetParent(SdkProfileTestData.InstalledSdk("11.0.100")) is { Exists: true } sdkRoot
                && sdkRoot.EnumerateDirectories("11.*").Any()))
                Assert.Skip("net11.0 equivalence needs an installed .NET 11 SDK.");
            return VerifyEdits("11.0.100", "net11.0", output);
        }
    }

    private static async Task VerifyEdits(string sdk, string tfm, ITestOutputHelper output)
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
            || OperatingSystem.IsWindows() && RuntimeInformation.ProcessArchitecture == Architecture.X64
                && Directory.Exists(SdkProfileTestData.InstalledSdk(sdk)));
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

        internal const string ProofPackage = "Proof.Package";
        internal const string SecondPackage = "Second.Package";

        internal CliIndexOptions AddPackages(string tfm, bool set)
        {
            var feed = Directory.CreateDirectory(Path.Combine(directory, "feed")).FullName;
            File.WriteAllText(Path.Combine(directory, "restore.config"), new XElement("configuration",
                new XElement("packageSources", new XElement("clear"),
                    new XElement("add", new XAttribute("key", "fixture"), new XAttribute("value", feed)))).ToString());
            Publish(ProofPackage, "1.0.0");
            if (!set)
            {
                WritePackageProject("App.csproj", tfm, ProofPackage, "1.0.0", reference: null);
                Write("Service.cs", "public class Service { public int Run() => ProofPackage.PackageApi.Value; }");
                return Options with { Target = Path.Combine(Root, "App.csproj") };
            }
            Publish(SecondPackage, "1.0.0");
            WritePackageProject("Lib/Lib.csproj", tfm, ProofPackage, "1.0.0", reference: null);
            WritePackageProject("App/App.csproj", tfm, SecondPackage, "1.0.0", reference: "../Lib/Lib.csproj");
            Write("Lib/Library.cs", "public class Library { public int Value => ProofPackage.PackageApi.Value; }");
            Write("App/Service.cs", "public class Service { public int Run() => new Library().Value + SecondPackage.PackageApi.Value; }");
            return Options with { Target = Path.Combine(Root, "App", "App.csproj") };
        }

        internal void UpgradePackage(string tfm, bool set)
        {
            var id = set ? SecondPackage : ProofPackage;
            Publish(id, "2.0.0");
            if (set)
            {
                WritePackageProject("App/App.csproj", tfm, id, "2.0.0", reference: "../Lib/Lib.csproj");
                Write("App/Service.cs", "public class Service { public int Run() => new Library().Value + SecondPackage.PackageApi.Next; }");
            }
            else
            {
                WritePackageProject("App.csproj", tfm, id, "2.0.0", reference: null);
                Write("Service.cs", "public class Service { public int Run() => ProofPackage.PackageApi.Next; }");
            }
        }

        internal string PackageAssembly(string id, string version)
            => Path.Combine(directory, "packages", id.ToLowerInvariant(), version, "lib", "net10.0", id + ".dll");

        internal string Index(string label) => Path.Combine(Root, ".sharpdeps", label + ".sqlite");

        internal static byte[] CompileAssembly(string id, string declarations)
        {
            var compilation = CSharpCompilation.Create(id,
                [CSharpSyntaxTree.ParseText($"namespace {id.Replace(".", "", StringComparison.Ordinal)}; {declarations}",
                    encoding: SdkProfileTestData.Utf8)],
                [MetadataReference.CreateFromFile(typeof(object).Assembly.Location)],
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, optimizationLevel: OptimizationLevel.Release, deterministic: true));
            using var image = new MemoryStream();
            var emitted = compilation.Emit(image);
            if (!emitted.Success)
                throw new InvalidOperationException(string.Join("\n", emitted.Diagnostics));
            return image.ToArray();
        }

        private void Publish(string id, string version)
        {
            var api = version == "1.0.0"
                ? "public static class PackageApi { public static int Value => 1; }"
                : "public static class PackageApi { public static int Value => 2; public static int Next => 3; }";
            var files = new Dictionary<string, byte[]>(StringComparer.Ordinal)
            {
                [id.ToLowerInvariant() + ".nuspec"] = SdkProfileTestData.Utf8.GetBytes(new XElement("package",
                    new XElement("metadata", new XElement("id", id), new XElement("version", version),
                        new XElement("authors", "SharpDeps fixture"), new XElement("description", "Closed DLL fixture"))).ToString()),
                ["lib/net10.0/" + id + ".dll"] = CompileAssembly(id, api)
            };
            using var archive = File.Create(Path.Combine(directory, "feed", $"{id.ToLowerInvariant()}.{version}.nupkg"));
            using var zip = new ZipArchive(archive, ZipArchiveMode.Create);
            foreach (var (name, bytes) in files)
            {
                using var entry = zip.CreateEntry(name).Open();
                entry.Write(bytes);
            }
        }

        private void WritePackageProject(string relative, string tfm, string id, string version, string? reference)
            => Write(relative, new XElement("Project", new XAttribute("Sdk", "Microsoft.NET.Sdk"),
                new XElement("PropertyGroup", new XElement("TargetFramework", tfm), new XElement("EnableNETAnalyzers", "false"),
                    new XElement("GitRepositoryConfigurationScope", "local")),
                new XElement("ItemGroup", new XElement("PackageReference", new XAttribute("Include", id), new XAttribute("Version", version)),
                    reference is null ? null : new XElement("ProjectReference", new XAttribute("Include", reference)))).ToString());

        internal Task Restore(string target = "Fixture.slnx", bool lockFile = false, bool lockedMode = false) => OracleProcess.ExecuteAsync(Root,
            ["restore", target, "--configfile", Path.Combine(directory, "restore.config"), "--verbosity", "quiet",
                $"-p:RestorePackagesWithLockFile={lockFile}", $"-p:RestoreLockedMode={lockedMode}", "-p:NuGetAudit=false"],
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
