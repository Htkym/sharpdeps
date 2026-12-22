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
        using var sources = new TestSources();
        var (input, documents, index, resolver) = sources.Analyze([("Cases.cs", source)], assembly: "Fixture", variant: "fixture");
        var operations = new OperationDependencyCollector(resolver, documents, index, "fixture").Collect([input], token);
        var evidence = new DeclarationDependencyCollector(resolver, documents, index, "fixture")
            .Collect([input], token).Concat(operations.Evidence).ToArray();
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

    private static void AssertTypes(SymbolIndex snapshot)
    {
        Assert.Equal(new[] { ("Caller", "class"), ("Error", "record"), ("Extensions", "class"), ("Ok", "record"), ("Plain", "struct"),
            ("Result", "union"), ("Transform", "delegate") },
            snapshot.Types.OrderBy(type => type.Name, StringComparer.Ordinal)
                .Select(type => (type.Name, type.Kind)));
    }
}
