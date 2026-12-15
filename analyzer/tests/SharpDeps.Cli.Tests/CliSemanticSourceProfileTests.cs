namespace SharpDeps.Cli.Tests;

using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using Microsoft.CodeAnalysis.Text;
using SharpDeps.Analysis.Core.Text;
using SharpDeps.Analysis.Roslyn;
using Xunit;

public sealed class CliSemanticSourceProfileTests
{
    [Theory]
    [InlineData("utf8", false)]
    [InlineData("utf8", true)]
    [InlineData("utf16le", true)]
    [InlineData("utf16be", true)]
    public void CompilerBodyEncodingPreambleAndChecksumMustDescribeTheExactCapturedBytes(string name, bool bom)
    {
        Encoding encoding = name switch
        {
            "utf16le" => new UnicodeEncoding(false, true, true),
            "utf16be" => new UnicodeEncoding(true, true, true),
            _ => new UTF8Encoding(bom, true)
        };
        const string body = "// \U0001f642 日本語\r\npublic class Service { public int Run() => 1; }\r\n";
        var bytes = encoding.GetPreamble().Concat(encoding.GetBytes(body)).ToArray();
        var input = new SemanticSourceInput(SourceTextEncoding.Decode(bytes), Convert.ToHexString(SHA256.HashData(bytes)), name);
        foreach (var algorithm in new[] { SourceHashAlgorithm.Sha1, SourceHashAlgorithm.Sha256 })
        {
            using var stream = new MemoryStream(bytes);
            var compiler = SourceText.From(stream, new UTF8Encoding(false, true), algorithm, throwIfBinaryDetected: true);
            Assert.Equal(body, compiler.ToString());
            Assert.True(CliSemanticSourceProfile.Matches(compiler, input));
            var next = body.Replace("=> 1", "=> 2", StringComparison.Ordinal);
            var updated = SemanticSessionOwner.Replace(compiler, next, default);
            var nextBytes = encoding.GetPreamble().Concat(encoding.GetBytes(next)).ToArray();
            var nextInput = input with { Text = (bom ? "\uFEFF" : "") + next, RawHash = Convert.ToHexString(SHA256.HashData(nextBytes)) };
            Assert.True(CliSemanticSourceProfile.Matches(updated, nextInput));
            Assert.False(CliSemanticSourceProfile.Matches(updated, input));
            Assert.False(CliSemanticSourceProfile.Matches(compiler, input with { EncodingName = "unknown" }));
            Assert.False(CliSemanticSourceProfile.Matches(compiler, input with { RawHash = new string('0', 64) }));
            if (bom)
                Assert.False(CliSemanticSourceProfile.Matches(SourceText.From(input.Text, encoding, algorithm), input));
        }
    }

}
