namespace SharpDeps.Cli.Tests;

using System.Buffers.Binary;
using System.IO.Compression;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SharpDeps.Index;
using Xunit;

[Collection("markdown-index")]
public sealed class PackageDeflateAcceptanceTests
{
    private const string Id = "Newtonsoft.Json";
    private const string Version = "13.0.3";
    private const string ArchiveName = "newtonsoft.json.13.0.3.nupkg";

    [Fact]
    public Task MatchesFullRebuild() => ComparePublishedBuildsAsync(invalid: false);

    [Fact]
    public Task InvalidReuseFallsBack() => ComparePublishedBuildsAsync(invalid: true);

    [Theory]
    [InlineData(-1, 0)]
    [InlineData(1, 0)]
    [InlineData(0, -1)]
    [InlineData(0, 1)]
    public void RejectsWrongExpandedSizeOrEnd(int expandedDelta, int compressedDelta)
    {
        Assert.True(Validate(FixtureArchive()));
        Assert.False(Validate(FixtureArchive(expandedDelta, compressedDelta)));
    }

    [Fact]
    public void HonorsReadBudget()
    {
        var files = FixtureArchive();
        Assert.True(Validate(files));
        var budget = InputBudget(TestContext.Current.CancellationToken);
        var reserveBytes = budget.GetType().GetMethod("ReserveBytes", BindingFlags.Instance | BindingFlags.NonPublic)!;
        for (var i = 0; i < 3; i++)
            reserveBytes.Invoke(budget, [64L * 1024 * 1024]);
        reserveBytes.Invoke(budget, [64L * 1024 * 1024 - 1]);
        var failure = Assert.Throws<TargetInvocationException>(() => Validate(files, budget));
        Assert.Equal("Package set cumulative byte budget exceeded.", Assert.IsType<IOException>(failure.InnerException).Message);
    }

    [Fact]
    public void HonorsCancellation()
    {
        var files = FixtureArchive();
        using var cancellation = new CancellationTokenSource();
        var budget = InputBudget(cancellation.Token);
        cancellation.Cancel();
        var failure = Assert.Throws<TargetInvocationException>(() => Validate(files, budget));
        Assert.Equal(cancellation.Token, Assert.IsType<OperationCanceledException>(failure.InnerException).CancellationToken);
    }

    private static async Task ComparePublishedBuildsAsync(bool invalid)
    {
        var token = TestContext.Current.CancellationToken;
        var run = Directory.CreateTempSubdirectory("sd-package-");
        try
        {
            var workspace = Directory.CreateDirectory(Path.Combine(run.FullName, "workspace")).FullName;
            var packages = Path.Combine(run.FullName, "packages");
            var project = Path.Combine(workspace, "App.csproj");
            File.WriteAllText(project, $"""
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>
                  <ItemGroup><PackageReference Include="{Id}" Version="[{Version}]" /></ItemGroup>
                </Project>
                """);
            File.WriteAllText(Path.Combine(workspace, "global.json"), """{"sdk":{"version":"11.0.100","rollForward":"disable"}}""");
            var source = Path.Combine(workspace, "App.cs");
            File.WriteAllText(source, "public sealed class PackageConsumer { public string Value => Newtonsoft.Json.JsonConvert.SerializeObject(1); }");
            await OracleProcess.ExecuteAsync(workspace,
                ["restore", project, "--source", "https://api.nuget.org/v3/index.json", "-p:NuGetAudit=false"], token, packages);
            var package = Path.Combine(packages, Id.ToLowerInvariant(), Version);
            var files = Directory.EnumerateFiles(package, "*", SearchOption.AllDirectories).ToDictionary(
                path => Path.GetRelativePath(package, path).Replace('\\', '/'), File.ReadAllBytes, StringComparer.OrdinalIgnoreCase);
            Assert.True(Validate(files));
            var state = CliWorkspaceState.Open(workspace, create: true);
            var options = new CliIndexOptions(workspace, project, Path.Combine(workspace, ".sharpdeps", "incremental.sqlite"), state.WorkspaceUuid);
            using var writer = IndexWriter.Open(workspace, options.IndexPath, options.WorkspaceUuid, true);
            var baseline = await CliIndexer.BuildForPublicationAsync(options, null, token);
            writer.Commit(IndexStage.Create(baseline.Snapshot), token, baseline.VerifySelection);
            File.WriteAllText(source, "public sealed class PackageConsumer { public string Updated => Newtonsoft.Json.JsonConvert.SerializeObject(2); }");
            if (invalid)
            {
                var archive = files[ArchiveName].ToArray();
                var nameLength = BinaryPrimitives.ReadUInt16LittleEndian(archive.AsSpan(26));
                archive[30 + nameLength] |= 6;
                SetArchive(files, archive, signed: true);
                foreach (var name in new[] { ArchiveName, ArchiveName + ".sha512" })
                    File.WriteAllBytes(Path.Combine(package, name), files[name]);
                Assert.IsType<InvalidDataException>(Assert.Throws<TargetInvocationException>(() => Validate(files)).InnerException);
            }
            var update = await CliIndexer.BuildForPublicationAsync(options with { AllowSemanticReuse = true }, baseline.Snapshot, token);
            writer.Commit(IndexStage.Create(update.Snapshot), token, update.VerifySelection);
            var fullOptions = options with { IndexPath = Path.Combine(workspace, ".sharpdeps", "full.sqlite") };
            using var fullWriter = IndexWriter.Open(workspace, fullOptions.IndexPath, options.WorkspaceUuid, true);
            var full = await CliIndexer.BuildForPublicationAsync(fullOptions, baseline.Snapshot, token);
            fullWriter.Commit(IndexStage.Create(full.Snapshot), token, full.VerifySelection);
            using var updated = IndexReader.Open(options.IndexPath, options.WorkspaceUuid);
            using var rebuilt = IndexReader.Open(fullOptions.IndexPath, options.WorkspaceUuid);
            var observation = Observe(updated);
            Assert.Equal(baseline.Snapshot.Graph.Generation + 1, observation.Snapshot.Graph.Generation);
            Assert.Contains(observation.Snapshot.Graph.Nodes, node => node.Name.Contains("Updated", StringComparison.Ordinal));
            if (invalid)
                Assert.DoesNotContain(observation.Snapshot.Graph.Diagnostics ?? [], d => d.Code == "cli.semanticGraphReused");
            var differences = FullBuildOracle.Differences(Observe(rebuilt), observation);
            Assert.True(differences.Count == 0, string.Join(Environment.NewLine, differences.Take(15)));
        }
        finally { run.Delete(recursive: true); }
    }

    private static OracleObservation Observe(IndexReader reader)
        => new(reader.Snapshot(), new() { ["PackageConsumer"] = reader.Search("PackageConsumer", 100).ToArray() },
            [], Environment.ProcessId);

    private static object InputBudget(CancellationToken token)
        => PackageSetV2Tests.Nested("PackageSetInputBudget", new CliReuseProof.ProofBudget(token));

    private static bool Validate(Dictionary<string, byte[]> files, object? budget = null)
        => (bool)SdkProfileTestData.Invoke("ValidatePackageSetArchive", files,
            PackageSetV2Tests.Nested("PackageSpec", "App.csproj", Id, Version), budget ?? InputBudget(default),
            PackageSetV2Tests.Nested("PackageSetPassBudget"), null)!;

    private static Dictionary<string, byte[]> FixtureArchive(int expandedDelta = 0, int compressedDelta = 0)
    {
        const string name = "[Content_Types].xml";
        var payload = Enumerable.Range(0, 24_000).Select(i => (byte)i).ToArray();
        using var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        using (var entry = zip.CreateEntry(name, CompressionLevel.Optimal).Open())
            entry.Write(payload);
        var archive = stream.ToArray();
        var central = (int)BinaryPrimitives.ReadUInt32LittleEndian(archive.AsSpan(archive.Length - 6));
        if (compressedDelta != 0)
        {
            var changed = new byte[archive.Length + compressedDelta];
            archive.AsSpan(0, central + Math.Min(compressedDelta, 0)).CopyTo(changed);
            archive.AsSpan(central).CopyTo(changed.AsSpan(central + compressedDelta));
            archive = changed;
            central += compressedDelta;
            var length = BinaryPrimitives.ReadUInt32LittleEndian(archive.AsSpan(18));
            Write(18, (int)length + compressedDelta);
            Write(central + 20, (int)length + compressedDelta);
            Write(archive.Length - 6, central);
        }
        Write(22, payload.Length + expandedDelta);
        Write(central + 24, payload.Length + expandedDelta);
        var files = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        SetArchive(files, archive);
        return files;

        void Write(int offset, int value) => BinaryPrimitives.WriteUInt32LittleEndian(archive.AsSpan(offset), (uint)value);
    }

    private static void SetArchive(Dictionary<string, byte[]> files, byte[] archive, bool signed = false)
    {
        var digest = Convert.ToBase64String(SHA512.HashData(archive));
        files[ArchiveName] = archive;
        files[ArchiveName + ".sha512"] = Encoding.UTF8.GetBytes(digest);
        if (!signed)
            files[".nupkg.metadata"] = JsonSerializer.SerializeToUtf8Bytes(new { version = 2, contentHash = digest });
    }
}
