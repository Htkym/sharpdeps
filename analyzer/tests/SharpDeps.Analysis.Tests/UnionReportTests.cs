using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using SharpDeps.Analysis.Contracts;
using SharpDeps.Analysis.Core.Identity;
using SharpDeps.Analysis.Quick;
using SharpDeps.Analysis.Roslyn;
using SharpDeps.Analysis.Roslyn.Evidence;
using SharpDeps.Analysis.Roslyn.Symbols;
using Xunit;

namespace SharpDeps.Analysis.Tests;

public sealed class UnionReportTests
{
    [Fact]
    public async Task PublishesNamedTypesAndBothSemanticCaseSpans()
    {
        const string source = """
            namespace ReportFixture;
            public sealed record Ok(int Value);
            public sealed record Error(string Message);
            public union Result(Ok, Error);
            public struct Plain { }
            public delegate int Transform(int value);
            public static class Extensions
            {
                extension(string text)
                {
                    public int Size() => text.Length;
                }
            }
            public static class Caller
            {
                public static int Call() => "x".Size();
            }
            """;
        var token = TestContext.Current.CancellationToken;
        var root = Directory.CreateTempSubdirectory("sharpdeps-union-");
        try
        {
            var target = Path.Combine(root.FullName, "Fixture.csproj");
            var path = Path.Combine(root.FullName, "Cases.cs");
            File.WriteAllText(target, """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup></Project>""");
            File.WriteAllText(path, source);
            var rootId = Identity.WorkspaceRootId(root.FullName);
            var quickCollector = new QuickSourceIndexCollector(rootId, root.FullName);
            var quick = await QuickAnalyzer.AnalyzeAsync(target, 60, 200, quickCollector, token);
            AssertTypes(QuickV2Mapper.Map(quick, quickCollector.Build(), DateTimeOffset.UnixEpoch).Snapshot);

            var tree = CSharpSyntaxTree.ParseText(source, path: path, cancellationToken: token);
            var platform = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator);
            var compilation = CSharpCompilation.Create("Fixture", [tree], platform.Select(p => MetadataReference.CreateFromFile(p)),
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
            Assert.DoesNotContain(compilation.GetDiagnostics(token), diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
            SymbolIndexInput[] inputs = [new("fixture", "Fixture", compilation)];
            var documents = new SourceDocumentRegistry(rootId, root.FullName);
            var index = SymbolIndexBuilder.Build(documents, inputs, token);
            IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> scope =
                new Dictionary<string, IReadOnlyDictionary<string, string>> { ["fixture"] = new Dictionary<string, string> { ["Fixture"] = "fixture" } };
            var resolver = new SymbolResolver(scope);
            var external = new ExternalTypeRegistry();
            var operations = new OperationDependencyCollector(resolver, documents, index, "fixture", external).Collect(inputs, token);
            var evidence = new DeclarationDependencyCollector(resolver, documents, index, "fixture", external)
                .Collect(inputs, token).Concat(operations.Evidence).ToArray();
            var probe = new SemanticProbeReport("1", "", new(null, null, null, null, null, null, null, null, null, []),
                target, "Debug", new("Debug", null, "fixture", [new("Fixture", target, "net11.0")]),
                [new("Fixture", target, "net11.0", "Debug", "fixture", "loaded", 1, ["Cases.cs"], false, 0, null, 0, 0, true, 0, null)],
                [], [], [], new(1, 1, 1, 0, 0, 0));
            var load = new SemanticLoadResult(probe, new Dictionary<string, Compilation> { ["fixture"] = compilation }, scope, []);
            var report = SemanticReportWriter.Write(load, index, evidence, operations.Stats, DateTimeOffset.UnixEpoch, target,
                externalTypes: external.Entries);
            AssertTypes(report.Snapshot);
            var union = Assert.Single(report.Snapshot.Types, type => type.Name == "Result");
            var records = report.EvidenceNdjson.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(line => JsonSerializer.Deserialize(line, EvidenceJsonContext.Default.EvidenceRecord)!).ToArray();
            var typeIds = report.Snapshot.Types.Select(type => type.Id).ToHashSet();
            Assert.All(report.Snapshot.Relations, relation =>
            {
                Assert.Contains(relation.SourceEntityId, typeIds);
                Assert.Contains(relation.TargetEntityId, typeIds);
            });
            Assert.All(records, record =>
            {
                Assert.Contains(record.SourceEntityId, typeIds);
                Assert.Contains(record.TargetEntityId, typeIds);
            });
            var extensions = Assert.Single(report.Snapshot.Types, type => type.Name == "Extensions");
            var caller = Assert.Single(report.Snapshot.Types, type => type.Name == "Caller");
            Assert.All(report.Snapshot.Types.Where(type => type.IsExternal is true),
                type => Assert.Contains(type.FullName, new[] { "int", "string" }));
            var externalType = Assert.Single(report.Snapshot.Types, type => type.IsExternal is true && type.FullName == "string");
            Assert.Contains(records, record => record.SourceEntityId == extensions.Id && record.TargetEntityId == externalType.Id);
            Assert.Contains(records, record => record.SourceEntityId == caller.Id && record.TargetEntityId == extensions.Id
                && record.Kind == "calls");
            var indexedExtension = Assert.Single(index.Types, type => type.Name == "Extensions");
            var size = Assert.Single(index.Members, member => member.TypeId == indexedExtension.Id && member.Name == "Size");
            Assert.Contains(operations.Evidence, item => item.CanonicalSourceMemberId == size.Id);
            Assert.Contains(operations.Evidence, item => item.CanonicalTargetMemberId == size.Id);
            var statement = source.IndexOf("public union Result(", StringComparison.Ordinal);
            foreach (var name in new[] { "Ok", "Error" })
            {
                var type = Assert.Single(report.Snapshot.Types, type => type.Name == name);
                var record = Assert.Single(records, entry => entry.SourceEntityId == union.Id && entry.TargetEntityId == type.Id
                    && entry.Kind == "signature");
                Assert.Equal((source.IndexOf(name, statement, StringComparison.Ordinal), name.Length),
                    (record.PhysicalSpan!.Start, record.PhysicalSpan.Length));
                Assert.Contains(report.Snapshot.SourceManifest, document => document.Id == record.DocumentId && document.RelativePath == "Cases.cs");
            }
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    private static void AssertTypes(AnalysisSnapshot snapshot)
    {
        Assert.Equal(3, snapshot.SchemaVersion);
        Assert.Equal(new[] { ("Caller", "class"), ("Error", "record"), ("Extensions", "class"), ("Ok", "record"), ("Plain", "struct"),
            ("Result", "union"), ("Transform", "delegate") },
            snapshot.Types.Where(type => type.IsExternal is not true).OrderBy(type => type.Name, StringComparer.Ordinal)
                .Select(type => (type.Name, type.Kind)));
    }
}
