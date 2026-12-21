using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using SharpDeps.Analysis.Core.Identity;
using SharpDeps.Analysis.Roslyn.Evidence;
using SharpDeps.Analysis.Roslyn.Symbols;
using Xunit;

namespace SharpDeps.Analysis.Tests;

public sealed class UnionEvidenceTests
{
    [Fact]
    public void CollectsNamedTypesAndBothSemanticCaseSpans()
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
            var path = Path.Combine(root.FullName, "Cases.cs");
            File.WriteAllText(path, source);
            var rootId = Identity.WorkspaceRootId(root.FullName);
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
            var operations = new OperationDependencyCollector(resolver, documents, index, "fixture").Collect(inputs, token);
            var evidence = new DeclarationDependencyCollector(resolver, documents, index, "fixture")
                .Collect(inputs, token).Concat(operations.Evidence).ToArray();
            AssertTypes(index);
            var union = Assert.Single(index.Types, type => type.Name == "Result");
            var records = evidence.Select(item => item.Evidence).ToArray();
            var external = evidence.Where(row => row.TargetIsExternal)
                .Select(row => Assert.IsType<HarnessTargetSymbol>(row.TargetSymbol))
                .Select(symbol => (symbol.LegacyTypeId, symbol.TypeName)).Distinct().ToArray();
            var typeIds = index.Types.Select(type => type.Id).Concat(external.Select(t => t.LegacyTypeId)).ToHashSet();
            Assert.All(records, record =>
            {
                Assert.Contains(record.SourceEntityId, typeIds);
                Assert.Contains(record.TargetEntityId, typeIds);
            });
            var extensions = Assert.Single(index.Types, type => type.Name == "Extensions");
            var caller = Assert.Single(index.Types, type => type.Name == "Caller");
            Assert.All(external, type => Assert.Contains(type.TypeName, new[] { "global::System.Int32", "global::System.String" }));
            var externalType = Assert.Single(external, entry => entry.TypeName == "global::System.String");
            Assert.Contains(records, record => record.SourceEntityId == extensions.Id && record.TargetEntityId == externalType.LegacyTypeId);
            Assert.Contains(records, record => record.SourceEntityId == caller.Id && record.TargetEntityId == extensions.Id
                && record.Kind == "calls");
            var size = Assert.Single(index.Members, member => member.TypeId == extensions.Id && member.Name == "Size");
            Assert.Contains(operations.Evidence, item => item.CanonicalSourceMemberId == size.Id);
            Assert.Contains(operations.Evidence, item => item.CanonicalTargetMemberId == size.Id);
            var statement = source.IndexOf("public union Result(", StringComparison.Ordinal);
            foreach (var name in new[] { "Ok", "Error" })
            {
                var type = Assert.Single(index.Types, type => type.Name == name);
                var record = Assert.Single(records, entry => entry.SourceEntityId == union.Id && entry.TargetEntityId == type.Id
                    && entry.Kind == "signature");
                Assert.Equal((source.IndexOf(name, statement, StringComparison.Ordinal), name.Length),
                    (record.PhysicalSpan!.Start, record.PhysicalSpan.Length));
                Assert.Contains(index.Documents, document => document.Id == record.DocumentId && document.RelativePath == "Cases.cs");
            }
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    private static void AssertTypes(SymbolIndex snapshot)
    {
        Assert.Equal(new[] { ("Caller", "class"), ("Error", "record"), ("Extensions", "class"), ("Ok", "record"), ("Plain", "struct"),
            ("Result", "union"), ("Transform", "delegate") },
            snapshot.Types.Where(type => type.IsExternal is not true).OrderBy(type => type.Name, StringComparer.Ordinal)
                .Select(type => (type.Name, type.Kind)));
    }
}
