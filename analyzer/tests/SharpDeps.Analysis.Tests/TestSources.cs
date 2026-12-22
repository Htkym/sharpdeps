using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.Extensions.DependencyInjection;
using SharpDeps.Analysis.Core.Identity;
using SharpDeps.Analysis.Roslyn.Symbols;
using Xunit;

namespace SharpDeps.Analysis.Tests;

internal sealed class TestSources : IDisposable
{
    public string Root { get; } = Directory.CreateTempSubdirectory("sd-analysis-").FullName;

    public void Dispose() => Directory.Delete(Root, recursive: true);

    public SourceDocumentRegistry Registry() => new(Identity.WorkspaceRootId(Root), Root);

    public string Write(string path, string text)
    {
        var fullPath = Path.Combine(Root, path);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        File.WriteAllText(fullPath, text);
        return fullPath;
    }

    public SyntaxTree Parse(string path, string text)
        => CSharpSyntaxTree.ParseText(text, path: Write(path, text), cancellationToken: TestContext.Current.CancellationToken);

    public static MetadataReference[] PlatformReferences(bool includeDi = false)
    {
        var paths = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries).AsEnumerable();
        if (includeDi)
            paths = paths.Append(typeof(ServiceCollectionServiceExtensions).Assembly.Location);
        return paths.Distinct(StringComparer.OrdinalIgnoreCase).Select(path => MetadataReference.CreateFromFile(path)).ToArray();
    }

    public static CSharpCompilation Compile(SyntaxTree[] trees, IEnumerable<MetadataReference>? references = null,
        string assembly = "Sample", bool allowErrors = false)
    {
        var token = TestContext.Current.CancellationToken;
        var topLevel = trees.Any(tree => tree.GetRoot(token).ChildNodes().Any(node => node is GlobalStatementSyntax));
        var compilation = CSharpCompilation.Create(assembly, trees, references ?? PlatformReferences(),
            new CSharpCompilationOptions(topLevel ? OutputKind.ConsoleApplication : OutputKind.DynamicallyLinkedLibrary));
        if (!allowErrors)
        {
            var errors = compilation.GetDiagnostics(token).Where(d => d.Severity == DiagnosticSeverity.Error).ToArray();
            Assert.True(errors.Length == 0, string.Join(Environment.NewLine, errors.Select(error => error.ToString())));
        }
        return compilation;
    }

    public (SymbolIndexInput Input, SourceDocumentRegistry Documents, SymbolIndex Index, SymbolResolver Resolver)
        Analyze((string Path, string Text)[] files, bool allowErrors = false, bool includeDi = false,
            string assembly = "Sample", string variant = "var_sample")
    {
        var trees = files.Select(file => Parse(file.Path, file.Text)).ToArray();
        var input = new SymbolIndexInput(variant, assembly, Compile(trees, PlatformReferences(includeDi), assembly, allowErrors));
        var documents = Registry();
        var index = SymbolIndexBuilder.Build(documents, [input], TestContext.Current.CancellationToken);
        var resolver = new SymbolResolver(new Dictionary<string, IReadOnlyDictionary<string, string>>
        {
            [variant] = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [assembly] = variant }
        });
        return (input, documents, index, resolver);
    }
}
