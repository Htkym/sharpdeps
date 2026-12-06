namespace SharpDeps.Cli.Tests;

using System.Buffers.Binary;
using System.IO.Compression;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Xml.Linq;
using SharpDeps.Index;
using Xunit;

[Collection("markdown-index")]
public sealed class PackageDeflateAcceptanceTests
{
    private const string Id = "Second.Package";
    private const string Version = "1.0.0";
    private const string ArchiveName = "second.package.1.0.0.nupkg";
    private const int ExpandedLength = 24_000;
    private const long MiB = 1024 * 1024;

    [WindowsPackageSetFact]
    public Task MatchesFullRebuild() => ComparePublishedBuildsAsync(Fault.None);

    [WindowsPackageSetFact]
    public Task InvalidReuseFallsBack() => ComparePublishedBuildsAsync(Fault.TrailingByte);

    [WindowsPackageSetFact]
    public Task ChangedDeflatedFileFallsBack() => ComparePublishedBuildsAsync(Fault.ChangedDeflatedFile);

    [WindowsPackageSetFact]
    public Task ChangedStoredFileFallsBack() => ComparePublishedBuildsAsync(Fault.ChangedStoredFile);

    [WindowsPackageSetFact]
    public async Task RestoredNewtonsoftValidates()
    {
        const string id = "Newtonsoft.Json";
        const string version = "13.0.3";
        var token = TestContext.Current.CancellationToken;
        using var run = new TempFixture();
        var workspace = Directory.CreateDirectory(Path.Combine(run.Root, "workspace")).FullName;
        var packages = Path.Combine(run.Root, "packages");
        var project = Path.Combine(workspace, "App.csproj");
        File.WriteAllText(project, $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
              <ItemGroup><PackageReference Include="{id}" Version="[{version}]" /></ItemGroup>
            </Project>
            """);
        PinSdk(workspace);
        await OracleProcess.ExecuteAsync(workspace,
            ["restore", project, "--source", "https://api.nuget.org/v3/index.json", "-p:NuGetAudit=false"], token, packages);
        var files = RestoredFiles(Path.Combine(packages, id.ToLowerInvariant(), version));
        var archive = files[id.ToLowerInvariant() + "." + version + ".nupkg"];
        Assert.True(Validate(files, id: id, version: version));
        foreach (var (name, method) in new[] { (".signature.p7s", 0), ("lib/net6.0/Newtonsoft.Json.dll", 8) })
        {
            Assert.Equal(method, EntryMethod(archive, name));
            var original = files[name];
            var changed = original.ToArray();
            changed[changed.Length / 2] ^= 1;
            files[name] = changed;
            Assert.False(Validate(files, id: id, version: version));
            files[name] = original;
            Assert.True(Validate(files, id: id, version: version));
        }
    }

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
    public async Task HonorsReadBudget()
    {
        var files = FixtureArchive();
        var token = TestContext.Current.CancellationToken;
        Assert.True(Validate(files, ReserveReadBudget(ExpandedLength, token)));
        var failure = Assert.Throws<TargetInvocationException>(() => Validate(files, ReserveReadBudget(ExpandedLength - 1, token)));
        Assert.Equal("Package set cumulative byte budget exceeded.", Assert.IsType<IOException>(failure.InnerException).Message);

        var expired = InputBudget(token);
        await Task.Delay(TimeSpan.FromMilliseconds(5100), token);
        var timeout = Assert.Throws<IOException>(() => DecodeFixture(files, expired));
        Assert.Equal("Package set time budget exceeded.", timeout.Message);
    }

    [Fact]
    public void HonorsCancellation()
    {
        var files = FixtureArchive();
        using var cancellation = new CancellationTokenSource();
        var budget = InputBudget(cancellation.Token);
        Assert.True(DecodeFixture(files, budget));
        cancellation.Cancel();
        var failure = Assert.Throws<OperationCanceledException>(() => DecodeFixture(files, budget));
        Assert.Equal(cancellation.Token, failure.CancellationToken);
    }

    private static async Task ComparePublishedBuildsAsync(Fault fault)
    {
        var token = TestContext.Current.CancellationToken;
        using var run = new TempFixture();
        var workspace = Directory.CreateDirectory(Path.Combine(run.Root, "workspace")).FullName;
        var feed = Directory.CreateDirectory(Path.Combine(run.Root, "feed")).FullName;
        var packages = Path.Combine(run.Root, "packages");
        var config = Path.Combine(run.Root, "restore.config");
        var project = Path.Combine(workspace, "App.csproj");
        File.WriteAllText(config, new XElement("configuration", new XElement("packageSources", new XElement("clear"),
            new XElement("add", new XAttribute("key", "fixture"), new XAttribute("value", feed)))).ToString());
        File.WriteAllText(project, """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework><EnableNETAnalyzers>false</EnableNETAnalyzers></PropertyGroup>
              <ItemGroup>
                <PackageReference Include="Proof.Package" Version="1.0.0" />
                <PackageReference Include="Second.Package" Version="1.0.0" />
              </ItemGroup>
            </Project>
            """);
        PinSdk(workspace);
        File.WriteAllText(Path.Combine(workspace, "App.cs"), "public sealed class PackageConsumer { public int Value => ProofPackage.PackageApi.Value + Second.Api.Value; }");
        File.WriteAllBytes(Path.Combine(feed, "proof.package.1.0.0.nupkg"), SdkProfileTestData.PackageFiles()["proof.package.1.0.0.nupkg"]);
        var stored = fault == Fault.ChangedStoredFile;
        var archive = PackageSetV2Tests.CreatePackageFiles(Id, "namespace Second; public static class Api { public static int Value => 42; }",
            stored ? CompressionLevel.NoCompression : CompressionLevel.Optimal)[ArchiveName];
        File.WriteAllBytes(Path.Combine(feed, ArchiveName), fault == Fault.TrailingByte ? WithLastEntrySizeDeltas(archive, 0, 1) : archive);
        await OracleProcess.ExecuteAsync(workspace,
            ["restore", project, "--configfile", config, "-p:RestorePackagesWithLockFile=true", "-p:NuGetAudit=false"], token, packages);
        if (fault is Fault.ChangedDeflatedFile or Fault.ChangedStoredFile)
        {
            var restored = Path.Combine(packages, Id.ToLowerInvariant(), Version);
            var nuspec = Id.ToLowerInvariant() + ".nuspec";
            var files = RestoredFiles(restored);
            Assert.Equal(stored ? 0 : 8, EntryMethod(files[ArchiveName], nuspec));
            Assert.True(Validate(files));
            var changed = files[nuspec];
            changed[changed.AsSpan().IndexOf("Closed"u8)] = (byte)'D';
            File.WriteAllBytes(Path.Combine(restored, nuspec), changed);
            Assert.False(Validate(RestoredFiles(restored)));
        }

        var state = CliWorkspaceState.Open(workspace, create: true);
        var options = new CliIndexOptions(workspace, project, Path.Combine(workspace, ".sharpdeps", "incremental.sqlite"), state.WorkspaceUuid);
        var prime = await Run(options, null, "prime");
        var baseline = await Run(options, prime.Snapshot, "baseline");
        if (fault == Fault.None)
        {
            var proof = baseline.Snapshot.Files.Single(file => file.RelativePath == "App.csproj").Reuse;
            Assert.True(proof is not null, Diagnostic("baseline"));
            Assert.Equal(WindowsPackageSetFactAttribute.Sdk, Path.GetFileName(proof.SdkPath));
        }
        File.WriteAllText(Path.Combine(workspace, "guide.md"), "# Guide\n`PackageConsumer.Value`\n");
        var update = await Run(options with { AllowSemanticReuse = true }, baseline.Snapshot, "update");
        var full = await Run(options with { IndexPath = Path.Combine(workspace, ".sharpdeps", "full.sqlite") }, baseline.Snapshot, "full");
        var reuse = Count(update, "cli.semanticGraphReused");
        Assert.True(reuse == (fault == Fault.None ? 1 : 0), $"Semantic graph reuse: {reuse}. {Diagnostic("update")}");
        if (fault != Fault.None)
            Assert.DoesNotContain(update.Snapshot.Files, file => file.Reuse is not null);
        Assert.NotEqual(update.ProcessId, full.ProcessId);
        Assert.Equal(baseline.Snapshot.Graph.Generation + 1, update.Snapshot.Graph.Generation);
        Assert.Equal(0, Count(update, "cli.compilerErrors"));
        Assert.NotEmpty(update.Fts["PackageConsumer"]);
        var differences = FullBuildOracle.Differences(full, update);
        Assert.True(differences.Count == 0, string.Join(Environment.NewLine, differences.Take(15)));

        Task<OracleObservation> Run(CliIndexOptions selected, IndexSnapshot? previous, string label)
            => OracleProcess.RunAsync(new(selected, previous, ["PackageConsumer", "Guide"])
            {
                ExactSdkVersion = WindowsPackageSetFactAttribute.Sdk
            }, run.Root, label, token);
        string Diagnostic(string label) => File.ReadAllText(Path.Combine(run.Root, label + ".result.proof-diagnostic.json"));
    }

    private static int Count(OracleObservation observation, string code)
        => observation.Snapshot.Graph.Diagnostics?.SingleOrDefault(d => d.Code == code)?.Count ?? 0;

    private static object InputBudget(CancellationToken token)
        => PackageSetV2Tests.Nested("PackageSetInputBudget", new CliReuseProof.ProofBudget(token));

    private static object ReserveReadBudget(long remaining, CancellationToken token)
    {
        var budget = InputBudget(token);
        var reserve = budget.GetType().GetMethod("ReserveBytes", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(reserve);
        for (var i = 0; i < 3; i++)
            reserve.Invoke(budget, [64 * MiB]);
        reserve.Invoke(budget, [64 * MiB - remaining]);
        return budget;
    }

    private delegate bool Decode<TBudget>(ReadOnlySpan<byte> compressed, long expanded, byte[]? bytes, Span<byte> scratch, TBudget budget);

    private static bool DecodeFixture(Dictionary<string, byte[]> files, object budget)
    {
        var method = typeof(CliReuseProof).GetMethod("PackageSetDeflateMatches", BindingFlags.Static | BindingFlags.NonPublic);
        Assert.NotNull(method);
        var decode = method.CreateDelegate(typeof(Decode<>).MakeGenericType(budget.GetType()));
        var compressed = typeof(PackageDeflateAcceptanceTests).GetMethod(nameof(DecodeCompressed), BindingFlags.Static | BindingFlags.NonPublic);
        Assert.NotNull(compressed);
        var run = compressed.MakeGenericMethod(budget.GetType()).CreateDelegate<Func<Delegate, byte[], object, bool>>();
        return run(decode, files[ArchiveName], budget);
    }

    private static bool DecodeCompressed<TBudget>(Delegate decode, byte[] archive, object budget)
    {
        var data = 30 + BinaryPrimitives.ReadUInt16LittleEndian(archive.AsSpan(26));
        var length = BinaryPrimitives.ReadInt32LittleEndian(archive.AsSpan(18));
        return ((Decode<TBudget>)decode)(archive.AsSpan(data, length), ExpandedLength, null, stackalloc byte[8192], (TBudget)budget);
    }

    private static bool Validate(Dictionary<string, byte[]> files, object? budget = null, string id = Id, string version = Version)
        => Assert.IsType<bool>(SdkProfileTestData.Invoke("ValidatePackageSetArchive", files,
            PackageSetV2Tests.Nested("PackageSpec", "App.csproj", id, version), budget ?? InputBudget(default),
            PackageSetV2Tests.Nested("PackageSetPassBudget"), null));

    private static void PinSdk(string workspace)
        => File.WriteAllText(Path.Combine(workspace, "global.json"), JsonSerializer.Serialize(new
        {
            sdk = new { version = WindowsPackageSetFactAttribute.Sdk, rollForward = "disable" }
        }));

    private static Dictionary<string, byte[]> RestoredFiles(string package)
        => Directory.EnumerateFiles(package, "*", SearchOption.AllDirectories).ToDictionary(
            path => Path.GetRelativePath(package, path).Replace('\\', '/'), File.ReadAllBytes, StringComparer.OrdinalIgnoreCase);

    private static int EntryMethod(byte[] archive, string name)
    {
        var cursor = BinaryPrimitives.ReadInt32LittleEndian(archive.AsSpan(archive.Length - 6));
        while (true)
        {
            var length = BinaryPrimitives.ReadUInt16LittleEndian(archive.AsSpan(cursor + 28));
            if (SdkProfileTestData.Utf8.GetString(archive, cursor + 46, length) == name)
                return BinaryPrimitives.ReadUInt16LittleEndian(archive.AsSpan(cursor + 10));
            cursor += 46 + length;
        }
    }

    private static Dictionary<string, byte[]> FixtureArchive(int expandedDelta = 0, int compressedDelta = 0)
    {
        var payload = Enumerable.Range(0, ExpandedLength).Select(i => (byte)i).ToArray();
        using var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        using (var entry = zip.CreateEntry("[Content_Types].xml", CompressionLevel.Optimal).Open())
            entry.Write(payload);
        var archive = WithLastEntrySizeDeltas(stream.ToArray(), expandedDelta, compressedDelta);
        var digest = Convert.ToBase64String(SHA512.HashData(archive));
        return new(StringComparer.OrdinalIgnoreCase)
        {
            [ArchiveName] = archive,
            [ArchiveName + ".sha512"] = SdkProfileTestData.Utf8.GetBytes(digest),
            [".nupkg.metadata"] = JsonSerializer.SerializeToUtf8Bytes(new { version = 2, contentHash = digest })
        };
    }

    private static byte[] WithLastEntrySizeDeltas(byte[] archive, int expandedDelta, int compressedDelta)
    {
        var central = Read(archive.Length - 6);
        var last = central;
        var count = BinaryPrimitives.ReadUInt16LittleEndian(archive.AsSpan(archive.Length - 12));
        for (var i = 1; i < count; i++)
            last += 46 + BinaryPrimitives.ReadUInt16LittleEndian(archive.AsSpan(last + 28));
        var local = Read(last + 42);
        var compressed = Read(local + 18);
        var expanded = Read(local + 22);
        Assert.Equal(8, BinaryPrimitives.ReadUInt16LittleEndian(archive.AsSpan(local + 8)));
        Assert.Equal(central, local + 30 + BinaryPrimitives.ReadUInt16LittleEndian(archive.AsSpan(local + 26)) + compressed);
        var changed = new byte[archive.Length + compressedDelta];
        archive.AsSpan(0, central + Math.Min(compressedDelta, 0)).CopyTo(changed);
        archive.AsSpan(central).CopyTo(changed.AsSpan(central + compressedDelta));
        Write(local + 18, compressed + compressedDelta);
        Write(local + 22, expanded + expandedDelta);
        Write(last + compressedDelta + 20, compressed + compressedDelta);
        Write(last + compressedDelta + 24, expanded + expandedDelta);
        Write(changed.Length - 6, central + compressedDelta);
        return changed;

        int Read(int offset) => BinaryPrimitives.ReadInt32LittleEndian(archive.AsSpan(offset));
        void Write(int offset, int value) => BinaryPrimitives.WriteInt32LittleEndian(changed.AsSpan(offset), value);
    }

    private enum Fault { None, TrailingByte, ChangedDeflatedFile, ChangedStoredFile }

    private sealed class TempFixture : IDisposable
    {
        internal string Root { get; } = SdkProfileTestData.NewRoot("sd-package");
        public void Dispose() => Directory.Delete(Root, recursive: true);
    }

    private sealed class WindowsPackageSetFactAttribute : FactAttribute
    {
        internal const string Sdk = "10.0.404";
        public WindowsPackageSetFactAttribute()
        {
            if (!OperatingSystem.IsWindows() || !Directory.Exists(SdkProfileTestData.InstalledSdk(Sdk)))
                Skip = $"The audited SDK {Sdk} package-set proof requires Windows and that exact SDK.";
        }
    }
}
