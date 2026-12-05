namespace SharpDeps.Index.Tests;

using SharpDeps.Analysis.Contracts.Harness;
using SharpDeps.Analysis.Core.Identity;
using Xunit;

public sealed class IndexTextAcceptanceTests
{
    [Fact]
    public void RejectsInvalidUtf16NulAndOverlongText()
    {
        var workspace = HarnessIdentity.WorkspaceId(Guid.Parse("75427887-b968-46c5-9057-da123acdb04b"));
        IndexSnapshot Snapshot(string name) => new(new(HarnessGraphContract.Format, HarnessGraphContract.SchemaVersion,
            HarnessGraphContract.IdentityVersion, workspace, "text-validation", 1, HarnessCoverage.CompleteWithinScope,
            [], [new(workspace, HarnessNodeKind.Workspace, name, null, null)], [], [], [], null), [], [], [], []);

        var token = TestContext.Current.CancellationToken;
        var limit = IndexSnapshotValidator.MaximumSearchFieldUtf16;
        foreach (var value in new[] { "ASCII", "設定", "𠮷野", new string('日', limit - 2) + "𠮷" })
            IndexSnapshotValidator.Validate(Snapshot(value), token);
        foreach (var value in new[] { "\uD842", "\uDFB7", "\uD842x\uDFB7" })
        {
            var error = Assert.Throws<IndexStoreException>(() => IndexSnapshotValidator.Validate(Snapshot(value), token));
            Assert.Equal("INDEX_INVALID_SNAPSHOT", error.Code);
            Assert.Contains("invalid UTF-16", error.Message);
        }
        foreach (var value in new[] { "𠮷\0野", new string('日', limit - 1) + "𠮷" })
        {
            var error = Assert.Throws<IndexStoreException>(() => IndexSnapshotValidator.Validate(Snapshot(value), token));
            Assert.Equal("INDEX_INVALID_SNAPSHOT", error.Code);
            Assert.Contains("bounded without NUL", error.Message);
        }
    }
}
