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
            var find = reader.QueryGraph("find_symbols",System.Text.Json.JsonSerializer.SerializeToElement(new {query="Result"}),root.FullName,false,token);
            var union = Assert.Single(find.GetProperty("results")[0].GetProperty("matches").EnumerateArray(),
                item=>item.GetProperty("fullName").GetString()=="ReportFixture.Result");
            var location = Assert.Single(union.GetProperty("locations").EnumerateArray());
            Assert.Equal("Cases.cs",location.GetProperty("path").GetString());
            Assert.Equal(source.IndexOf(declaration,StringComparison.Ordinal),location.GetProperty("start").GetInt32());
            Assert.Equal(declaration.Length,location.GetProperty("length").GetInt32());
            var links = reader.QueryGraph("relations",System.Text.Json.JsonSerializer.SerializeToElement(new {
                ids=new[]{union.GetProperty("id").GetString()},edgeKinds=new[]{"signature"}}),root.FullName,false,token);
            foreach (var name in new[] {"Ok","Error"})
            {
                var target = Assert.Single(graph.Nodes,n=>n.Name=="ReportFixture."+name);
                var link = Assert.Single(links.GetProperty("results")[0].GetProperty("relations").EnumerateArray(),
                    item=>item.GetProperty("targetId").GetString()==target.Id);
                Assert.Equal("Cases.cs",link.GetProperty("path").GetString());
                var edge = Assert.Single(graph.Edges,e=>e.Id==link.GetProperty("id").GetString());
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
