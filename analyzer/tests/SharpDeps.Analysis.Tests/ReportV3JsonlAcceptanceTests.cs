namespace SharpDeps.Analysis.Tests;

using System.Diagnostics;
using System.Text;
using System.Text.Json;
using SharpDeps.Analysis.Contracts;
using SharpDeps.Analysis.Core.Identity;
using SharpDeps.Analysis.Quick;
using SharpDeps.Analysis.Roslyn;
using SharpDeps.Analysis.Roslyn.Evidence;
using SharpDeps.Analysis.Roslyn.Symbols;
using Xunit;

[Collection("semantic")]
public sealed class ReportV3JsonlAcceptanceTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("sd-jsonl-").FullName;
    private static readonly DateTimeOffset Timestamp = DateTimeOffset.UnixEpoch;

    [Fact]
    public async Task QuickAndSemanticUseByteOffsets()
    {
        var token = TestContext.Current.CancellationToken;
        var target = CreateFixture();
        var fixtureOutput = Environment.GetEnvironmentVariable("HARNESS_UNIT") == "jsonl-streaming"
            && Environment.GetEnvironmentVariable("HARNESS_EVIDENCE_DIR") is { Length: > 0 } evidenceDirectory
            ? Path.Combine(evidenceDirectory, "csharp-fixtures")
            : root;
        var quickDir = Directory.CreateDirectory(Path.Combine(fixtureOutput, "quick")).FullName;
        var semanticDir = Directory.CreateDirectory(Path.Combine(fixtureOutput, "semantic")).FullName;
        var workspaceId = Identity.WorkspaceRootId(root);
        var quickCollector = new QuickSourceIndexCollector(workspaceId, root);
        var quick = await QuickAnalyzer.AnalyzeAsync(target, 40, 80, quickCollector, token);
        await QuickV2Mapper.PublishAsync(quick, quickCollector.Build(), Timestamp, quickDir, null, token);

        var dotnet = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        {
            WorkingDirectory = root,
            UseShellExecute = false,
            ArgumentList = { "restore", target, "-p:NuGetAudit=false" }
        };
        using var restore = Process.Start(dotnet)!;
        await restore.WaitForExitAsync(token);
        Assert.Equal(0, restore.ExitCode);
        Assert.True(SemanticEnvironment.TryRegister(root, out var reason), reason);
        var load = await SemanticLoader.LoadAsync(new SemanticLoadOptions(target), token);
        var inputs = load.Report.Variants.Where(variant => load.Compilations.ContainsKey(variant.VariantKey))
            .Select(variant => new SymbolIndexInput(variant.VariantKey, variant.ProjectName, load.Compilations[variant.VariantKey])).ToArray();
        Assert.Single(inputs);
        var documents = new SourceDocumentRegistry(workspaceId, root);
        var symbols = SymbolIndexBuilder.Build(documents, inputs, token);
        var resolver = new SymbolResolver(load.DefiningVariantByAssembly);
        var profileHash = load.Report.Profile.ProfileHash;
        var evidence = new DeclarationDependencyCollector(resolver, documents, symbols, profileHash).Collect(inputs, token);
        var operations = new OperationDependencyCollector(resolver, documents, symbols, profileHash).Collect(inputs, token);
        await SemanticReportWriter.PublishAsync(load, symbols, evidence.Concat(operations.Evidence).ToArray(), operations.Stats,
            Timestamp, target, semanticDir, null, null, token);

        foreach (var directory in new[] { quickDir, semanticDir })
        {
            var report = ReadReport(directory);
            var usage = Assert.IsType<EvidenceIndex>(report.EvidenceIndex);
            var declarations = Assert.IsType<DeclarationIndex>(report.DeclarationIndex);
            Assert.True(usage.Relations.Count >= 3);
            Assert.True(declarations.Types.Count >= 3);
            Assert.All(declarations.Types, entry => Assert.Equal(2, entry.Count));
            CheckGroups(directory, usage.FileName, usage.ByteLength,
                usage.Relations.Select(entry => (entry.RelationId, entry.StartByte, entry.Count)), "relationId");
            Assert.Contains("部分.cs", Encoding.UTF8.GetString(File.ReadAllBytes(Path.Combine(directory, declarations.FileName))));
            CheckGroups(directory, declarations.FileName, declarations.ByteLength,
                declarations.Types.Select(entry => (entry.TypeId, entry.StartByte, entry.Count)), "typeId");
        }

        var emptyQuick = Directory.CreateDirectory(Path.Combine(fixtureOutput, "quick-empty")).FullName;
        var emptySemantic = Directory.CreateDirectory(Path.Combine(fixtureOutput, "semantic-empty")).FullName;
        await QuickV2Mapper.PublishAsync(quick, new QuickSourceIndex([], [], [], [], [], []),
            Timestamp, emptyQuick, null, token);
        await SemanticReportWriter.PublishAsync(load, symbols with { Namespaces = [], Types = [], Members = [], Documents = [] },
            [], operations.Stats, Timestamp, target, emptySemantic, null, null, token);
        foreach (var directory in new[] { emptyQuick, emptySemantic })
        {
            var report = ReadReport(directory);
            var usage = Assert.IsType<EvidenceIndex>(report.EvidenceIndex);
            Assert.Empty(usage.Relations);
            Assert.Equal(0L, usage.ByteLength);
            Assert.Equal(0L, new FileInfo(Path.Combine(directory, usage.FileName)).Length);
            Assert.Null(report.DeclarationIndex);
            Assert.Empty(Directory.GetFiles(directory, "declarations-*.ndjson"));
        }
    }

    [Fact]
    public async Task FlushesDestinationAtGroupBoundaries()
    {
        var token = TestContext.Current.CancellationToken;
        using var destination = new FlushTrackingStream();
        var first = Marker();
        var index = Assert.IsType<DeclarationIndex>(await ReportJsonl.WriteDeclarationsAsync(destination,
            "declarations.ndjson", [first, first with { DeclarationIndex = 1 }, first with { TypeId = "other" }], token));

        Assert.Equal(2, index.Types.Count);
        Assert.Equal(new[] { index.Types[1].StartByte, index.ByteLength }, destination.FlushPositions);
        Assert.Equal(destination.Length, index.ByteLength);
    }

    [Fact]
    public async Task FailureAndCancellationKeepPriorReport()
    {
        var token = TestContext.Current.CancellationToken;
        var target = CreateFixture();
        var collector = new QuickSourceIndexCollector(Identity.WorkspaceRootId(root), root);
        var quick = await QuickAnalyzer.AnalyzeAsync(target, 40, 80, collector, token);
        var directory = Directory.CreateDirectory(Path.Combine(root, "out")).FullName;
        var snapshot = await QuickV2Mapper.PublishAsync(quick, collector.Build(), Timestamp, directory, null, token);
        var prior = Directory.GetFiles(directory).ToDictionary(path => path, File.ReadAllBytes, StringComparer.Ordinal);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);

        await Assert.ThrowsAsync<IOException>(() => ReportJsonl.PublishAsync(directory, snapshot, [], Failing(), token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ReportJsonl.PublishAsync(directory, snapshot,
            [], Cancelled(cancellation), cancellation.Token));
        Assert.Equal(prior.Keys.Order(StringComparer.Ordinal), Directory.GetFiles(directory).Order(StringComparer.Ordinal));
        foreach (var (path, contents) in prior) Assert.Equal(contents, File.ReadAllBytes(path));
    }

    private string CreateFixture()
    {
        var target = Path.Combine(root, "Fixture.csproj");
        File.WriteAllText(Path.Combine(root, "global.json"), """{"sdk":{"version":"11.0.100","rollForward":"disable"}}""");
        File.WriteAllText(target, """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup></Project>""");
        File.WriteAllText(Path.Combine(root, "型.cs"), """
            namespace Sample;
            public partial class Base {}
            public partial class Parent {}
            public partial class 子 : Base {}
            public partial class Other : Parent {}
            public partial class Third : Parent {}
            """);
        File.WriteAllText(Path.Combine(root, "部分.cs"), """
            namespace Sample;
            public partial class Base {}
            public partial class Parent {}
            public partial class 子 { public Parent Build() => new Parent(); }
            public partial class Other {}
            public partial class Third {}
            """);
        return target;
    }

    private static AnalysisSnapshot ReadReport(string directory)
        => JsonSerializer.Deserialize(File.ReadAllBytes(Path.Combine(directory, "report-v3.json")),
            CodeMapJsonContext.Default.AnalysisSnapshot)!;

    private static void CheckGroups(string directory, string fileName, long length,
        IEnumerable<(string Id, long Start, int Count)> groups, string property)
    {
        var bytes = File.ReadAllBytes(Path.Combine(directory, fileName));
        Assert.Equal(length, bytes.LongLength);
        var position = 0;
        foreach (var (id, start, count) in groups)
        {
            Assert.Equal(start, position);
            Assert.True(count > 0);
            for (var i = 0; i < count; i++)
            {
                var end = Array.IndexOf(bytes, (byte)'\n', position);
                Assert.True(end > position);
                using var record = JsonDocument.Parse(bytes.AsMemory(position, end - position));
                Assert.Equal(id, record.RootElement.GetProperty(property).GetString());
                position = end + 1;
            }
        }
        Assert.Equal(bytes.Length, position);
    }

    private static IEnumerable<DeclarationRecord> Failing()
    {
        yield return Marker();
        throw new IOException("Injected sidecar write failure.");
    }

    private static IEnumerable<DeclarationRecord> Cancelled(CancellationTokenSource cancellation)
    {
        yield return Marker();
        cancellation.Cancel();
    }

    private static DeclarationRecord Marker() => new("type", "variant", "document", "Test.cs", new(0, 1, 0, 0, 0, 1), 0, false);

    private sealed class FlushTrackingStream : MemoryStream
    {
        public List<long> FlushPositions { get; } = [];

        public override Task FlushAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            FlushPositions.Add(Position);
            return Task.CompletedTask;
        }
    }

    public void Dispose() => Directory.Delete(root, recursive: true);
}
