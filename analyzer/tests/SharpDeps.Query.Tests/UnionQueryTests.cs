using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using SharpDeps.Analysis.Contracts.Harness;
using SharpDeps.Analysis.Core.Identity;
using SharpDeps.Analysis.Roslyn;
using SharpDeps.Analysis.Roslyn.Evidence;
using SharpDeps.Analysis.Roslyn.Symbols;
using SharpDeps.Index;
using Xunit;

namespace SharpDeps.Query.Tests;

public sealed class UnionQueryTests
{
    [Fact]
    public void SavedSymbolsKeepQualifiedNamesAndBothExactUnionCaseSpans()
    {
        const string declaration = "public union Result(Ok, Error);";
        const string source = "namespace ReportFixture;\npublic sealed record Ok(int Value);\npublic sealed record Error(string Message);\n"
            + declaration;
        var token = TestContext.Current.CancellationToken;
        var root = Directory.CreateTempSubdirectory("sharpdeps-union-query-");
        try
        {
            var sourcePath = Path.Combine(root.FullName, "Cases.cs");
            File.WriteAllText(sourcePath, source);
            var tree = CSharpSyntaxTree.ParseText(source, path: sourcePath, cancellationToken: token);
            var platform = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator);
            var compilation = CSharpCompilation.Create("Fixture", [tree], platform.Select(p => MetadataReference.CreateFromFile(p)),
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
            Assert.DoesNotContain(compilation.GetDiagnostics(token), diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
            SymbolIndexInput[] inputs = [new("fixture", "Fixture", compilation)];
            var documents = new SourceDocumentRegistry(Identity.WorkspaceRootId(root.FullName), root.FullName);
            var index = SymbolIndexBuilder.Build(documents, inputs, token);
            var resolver = new SymbolResolver(new Dictionary<string, IReadOnlyDictionary<string, string>>
            {
                ["fixture"] = new Dictionary<string, string> { ["Fixture"] = "fixture" }
            });
            var evidence = new DeclarationDependencyCollector(resolver, documents, index, "fixture").CollectWithHarness(inputs, token);
            var workspace = Guid.NewGuid();
            var project = HarnessIdentity.ProjectId(workspace, "Fixture.csproj");
            var graph = HarnessGraphProjector.Project(workspace, "union-fixture", 1, HarnessCoverage.CompleteWithinScope,
                [new("fixture", project, "Fixture", "net11.0", "Debug")], index,
                evidence.HarnessEvidence ?? evidence.Evidence, new(0, 0, 0, 0), token);
            var document = Assert.Single(index.Documents);
            var snapshot = new IndexSnapshot(graph,
                [new(document.Id, document.RelativePath, "source", document.ContentHash, Encoding.UTF8.GetByteCount(source), source.Length)],
                [], [], graph.Nodes.Select(node => new IndexSearchText(node.Id, node.Name, node.Signature ?? "", "", "", "")).ToArray());
            var indexPath = Path.Combine(root.FullName, ".sharpdeps", "index.sqlite");
            using (var writer = IndexWriter.Open(root.FullName, indexPath, workspace, isTrusted: true))
                writer.Commit(IndexStage.Create(snapshot), token);
            using var reader = IndexReader.Open(indexPath, workspace, token);
            var service = new ExplorationService(new PinnedQueryIndex(reader, token));
            var find = service.ExecuteSymbols(new(SymbolQueryOperation.FindSymbols, Query: "Result"), token);
            Assert.True(find.Succeeded, find.Json);
            var union = Assert.Single(find.Envelope.Items, item => item.Name == "ReportFixture.Result");
            var savedDeclaration = Assert.Single(union.Declarations);
            var start = source.IndexOf(declaration, StringComparison.Ordinal);
            Assert.Equal("Cases.cs", savedDeclaration.Path);
            Assert.Equal((start, declaration.Length), (savedDeclaration.Span.Start, savedDeclaration.Span.Length));
            var links = service.ExecuteSymbols(new(SymbolQueryOperation.Relations, Selectors: [union.Selector],
                ProjectId: union.ProjectId, VariantId: union.VariantId), token);
            Assert.True(links.Succeeded, links.Json);
            var relations = Assert.Single(links.Envelope.Items).Relations;
            foreach (var name in new[] { "Ok", "Error" })
            {
                var relation = Assert.Single(relations, link => link.TargetName == $"ReportFixture.{name}" && link.Kind == "signature");
                Assert.Equal("ReportFixture.Result", relation.SourceName);
                Assert.Equal(savedDeclaration.SourceId, relation.Evidence!.SourceId);
                var span = Assert.IsType<HarnessRawSpan>(relation.Evidence.RawSpan);
                Assert.Equal((source.IndexOf(name, start, StringComparison.Ordinal), name.Length), (span.Start, span.Length));
            }
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }
}
