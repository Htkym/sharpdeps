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

namespace SharpDeps.Analysis.Tests;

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
            var saved = reader.Snapshot(token).Graph;
            var union = Assert.Single(saved.Nodes, n => n.Name == "ReportFixture.Result");
            var location = Assert.Single(saved.SymbolOccurrences, o => o.LogicalSymbolId == union.Id).Location!;
            Assert.Equal(document.Id,location.SourceId);
            Assert.Equal(source.IndexOf(declaration,StringComparison.Ordinal),location.RawSpan!.Value.Start);
            Assert.Equal(declaration.Length,location.RawSpan.Value.Length);
            foreach (var name in new[] {"Ok","Error"})
            {
                var target = Assert.Single(saved.Nodes,n=>n.Name=="ReportFixture."+name);
                var edge = Assert.Single(saved.Edges,e=>e.SourceNodeId==union.Id && e.TargetNodeId==target.Id && e.Kind=="signature");
                Assert.Equal(document.Id,edge.Evidence!.SourceId);
                var span = edge.Evidence!.RawSpan!.Value;
                Assert.Equal(name,source.Substring(span.Start,span.Length));
            }
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }
}
