namespace SharpDeps.Index.Tests;

using System.Security.Cryptography;
using System.Text.Json;
using CsCheck;

public sealed class SyncInputsTests
{
    [Fact]
    public void ManifestHashMatchesTheSchemaSixJsonIncludingEscapesAndLongPaths()
    {
        string[] paths = ["a.cs", "src/é/資料.cs", "a+'\"&<>\\\n.md", "😀.cs", new string('z', 1024)];
        Check([]);
        Gen.Int[0, paths.Length - 1].Array[12].Sample(input =>
        {
            var files = input.Select((value, i) => new IndexFile($"{paths[value]}:{i}", paths[value],
                i % 2 == 0 ? "source" : "markdown", new string('a', 64), long.MaxValue - i,
                i % 3 == 0 ? null : int.MaxValue - i, i % 5 == 0) { MtimeNs = i }).ToArray();
            Check(files);
            Check(files.OrderBy(f => f.SourceId, StringComparer.Ordinal).ToArray());
        }, iter: 64);

        static void Check(IndexFile[] files)
        {
            var json = JsonSerializer.SerializeToUtf8Bytes(files.OrderBy(f => f.SourceId, StringComparer.Ordinal)
                .Select(f => new { sourceId = f.SourceId, relativePath = f.RelativePath, kind = f.Kind,
                    contentHash = f.ContentHash, byteLength = f.ByteLength, utf16Length = f.Utf16Length,
                    deleted = f.Deleted, mtimeNs = 0 }));
            Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(json)), SyncInputs.ComputeManifestHash(files));
        }
    }
}
