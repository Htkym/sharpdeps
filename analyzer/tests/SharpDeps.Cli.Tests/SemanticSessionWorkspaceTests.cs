namespace SharpDeps.Cli.Tests;

using System.Security.Cryptography;
using System.Text;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;
using SharpDeps.Analysis.Roslyn;
using Xunit;

public sealed class SemanticSessionWorkspaceTests
{
    [Theory]
    [InlineData(SourceHashAlgorithm.Sha1)]
    [InlineData(SourceHashAlgorithm.Sha256)]
    public void ReplacementsPreserveCompilerTextEncodingAndChecksum(SourceHashAlgorithm algorithm)
    {
        var token = TestContext.Current.CancellationToken;
        var path = Path.GetTempFileName();
        try
        {
            var tree = CSharpSyntaxTree.ParseText("", path: path, cancellationToken: token);
            foreach (var encoding in new Encoding[] { new UTF8Encoding(false), new UTF8Encoding(true),
                         new UnicodeEncoding(false, true), new UnicodeEncoding(true, true) })
            foreach (var value in new[] { "日本語", "日本語🙂" })
            {
                var code = $"class Sample {{ string Value() => \"{value}\"; }}";
                var bytes = encoding.GetPreamble().Concat(encoding.GetBytes(code)).ToArray();
                File.WriteAllBytes(path, bytes);
                tree = ProjectBuildRecipeCache.Update(tree, algorithm, token);
                var source = tree.GetText(token);
                Assert.Equal(code, source.ToString());
                Assert.Equal(encoding.WebName, source.Encoding!.WebName);
                Assert.Equal(encoding.GetPreamble(), source.Encoding.GetPreamble());
                Assert.Equal(algorithm, source.ChecksumAlgorithm);
                Assert.Equal(algorithm == SourceHashAlgorithm.Sha1 ? SHA1.HashData(bytes) : SHA256.HashData(bytes),
                    source.GetChecksum().ToArray());
            }
        }
        finally { File.Delete(path); }
    }
}
