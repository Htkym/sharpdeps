namespace SharpDeps.Query.Tests;

using System.Security.Cryptography;
using System.Text;
using SharpDeps.Analysis.Contracts.Harness;
using SharpDeps.Analysis.Core.Identity;
using SharpDeps.Index;
using Xunit;

public sealed class QueryCursorTests : IDisposable
{
    private const string Source = "class Service { }\n";
    private static readonly string[] Files = ["ServiceA.cs", "ServiceB.cs"];
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("sharpdeps-cursor-");
    private readonly Guid workspace = Guid.NewGuid();
    private readonly IndexWriter writer;
    private readonly IndexReader reader;
    private readonly QueryService query;
    private readonly QueryRequest request = new("first", QueryKind.Search, Term: "Service", PageSize: 1,
        Budget: new(MaxMilliseconds: 30_000));
    private readonly QueryReply first;
    private readonly string cursor;
    private string IndexPath => Path.Combine(root.FullName, ".sharpdeps", "index.sqlite");

    public QueryCursorTests()
    {
        foreach (var file in Files) File.WriteAllText(Path.Combine(root.FullName, file), Source);
        writer = IndexWriter.Open(root.FullName, IndexPath, workspace, isTrusted: true);
        Commit(1);
        reader = IndexReader.Open(IndexPath, workspace);
        query = new(new PinnedQueryIndex(reader));
        first = query.Execute(request);
        Assert.True(first.Succeeded);
        cursor = Assert.IsType<string>(first.Envelope.NextCursor);
    }

    [Fact]
    public void AdvancesWithValidCursor()
    {
        var next = query.Execute(request with { RequestId = "next", Cursor = cursor });
        Assert.True(next.Succeeded);
        Assert.NotEqual(Assert.Single(first.Envelope.Items).Id, Assert.Single(next.Envelope.Items).Id);
        Assert.Null(next.Envelope.NextCursor);
    }

    [Fact]
    public void RejectsOversizeCursor()
        => AssertError(query.Execute(request with { Cursor = new string(' ', 4096) + cursor }), "INVALID_CURSOR");

    [Fact]
    public void RejectsBadSignature()
    {
        var start = cursor.IndexOf('.') + 1;
        var tag = Convert.FromBase64String(cursor[start..]);
        tag[0] ^= 1;
        AssertError(query.Execute(request with { Cursor = cursor[..start] + Convert.ToBase64String(tag) }), "INVALID_CURSOR");
    }

    [Fact]
    public void RejectsExpiredGeneration()
    {
        Commit(2);
        using var latest = IndexReader.Open(IndexPath, workspace);
        var latestQuery = new QueryService(new PinnedQueryIndex(latest));
        Assert.Equal(2, latestQuery.Execute(request).Envelope.Snapshot.Generation);
        AssertError(latestQuery.Execute(request with { Cursor = cursor }), "CURSOR_SNAPSHOT_EXPIRED");
        Assert.True(query.Execute(request with { Cursor = cursor }).Succeeded);
    }

    [Fact]
    public void RejectsChangedFilter()
        => AssertError(query.Execute(request with { Cursor = cursor, Term = "Other" }), "CURSOR_FILTER_CHANGED");

    private static void AssertError(QueryReply reply, string code)
    {
        Assert.False(reply.Succeeded);
        Assert.Equal(code, Assert.Single(reply.Envelope.Errors).Code);
    }

    private void Commit(long generation)
    {
        var workspaceId = HarnessIdentity.WorkspaceId(workspace);
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Source))).ToLowerInvariant();
        var nodes = Files.Select(file => new HarnessNode("file-" + file, HarnessNodeKind.SourceFile, file, workspaceId,
            new(file, null, hash, new(0, Source.Length))));
        var graph = new HarnessGraphEnvelope(HarnessGraphContract.Format, HarnessGraphContract.SchemaVersion,
            HarnessGraphContract.IdentityVersion, workspaceId, "snapshot-" + generation, generation,
            HarnessCoverage.CompleteWithinScope, [],
            [new(workspaceId, HarnessNodeKind.Workspace, "Fixture", null, null), .. nodes], [], [], [], null);
        var snapshot = new IndexSnapshot(graph,
            Files.Select(file => new IndexFile(file, file, "source", hash, Source.Length, Source.Length)).ToArray(), [], [],
            Files.Select(file => new IndexSearchText("file-" + file, file, "", "", "", file)).ToArray());
        writer.Commit(IndexStage.Create(snapshot));
    }

    public void Dispose()
    {
        reader.Dispose();
        writer.Dispose();
        root.Delete(recursive: true);
    }
}
