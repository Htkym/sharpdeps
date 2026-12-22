namespace SharpDeps.Cli.Tests;

public sealed partial class IncrementalSyncTests
{
    [Fact]
    public async Task RazorLabelEditsMatchColdSourceAndEvidenceAndRecompileExpressions()
    {
        var app = CreateRazorApp();
        File.WriteAllText(Path.Combine(app, "App.cs"), """namespace App; public class Store { } public partial class Page { void Save() {} }""");
        var actions = Path.Combine(app, "Actions.cs");
        const string source = """
            #nullable enable
            namespace App;
            class Actions
            {
                string Format(string text) => Echo(text);
                static string Echo(string value) => value;
            }
            """;
        File.WriteAllText(actions, source);
        var markup = Path.Combine(app, "Page.razor");
        void Edit(string value, string ending = "\r\n") => File.WriteAllText(markup, ($$"""
            @page "/editor"
            @inject Store Drafts
            @using Microsoft.AspNetCore.Components.Web

            <button title="戻る" @onclick="Save">{{value}}</button>

            """).ReplaceLineEndings(ending));
        Edit("保存", "\n");
        await Restore(token);
        using var writer = OpenWriter();
        var initial = await PublishInitialAsync(writer, token);
        using var executor = new CoordinatorExecutor(writer);
        Edit("変更を保存");
        await Verify(0);
        File.WriteAllText(actions, source.Replace("Echo(text)", "Echo(text.Trim())"));
        await Verify(1, addedCall: "Trim");
        File.WriteAllText(actions, source.Replace("Echo(text)", """Echo(text + "!")"""));
        var metrics = Path.Combine(Root, ".sharpdeps", "after-label");
        using (var run = PhaseMetrics.Start(metrics, "fixture")!)
        {
            await Verify(1);
            run.Complete();
        }
        Assert.Contains("operations.trees-reused", PositiveCounters(metrics));
        foreach (var (label, extracted) in new[] { ("更新", 0), ("戻る", 0), ("送信", 1), ("OK", 1), ("@Library.Read()", 1) })
        {
            Edit(label);
            await Verify(extracted);
        }

        async Task Verify(int count, string? addedCall = null)
        {
            var delta = await BuildUpdateAsync(executor);
            Assert.Equal("tier1a-local", delta.SyncMode);
            Assert.Contains(delta.Snapshot.Graph.Diagnostics!, d => d.Code == "cli.projectCollectorsExtracted" && d.Count == count);
            if (addedCall != null)
                Assert.Contains(delta.Snapshot.Graph.Diagnostics!, d => d is { Code: "cli.projectCollectorsReused", Count: 1 });
            delta.Publish(writer, token);
            delta.AdoptCommittedState?.Invoke();
            delta.DiscardPreparedState?.Invoke();
            using var actual = OpenReader(token);
            var cold = await CliIndexer.BuildForPublicationAsync(options with { AllowSemanticReuse = false },
                initial.Snapshot, token, null, () => Guid.ParseExact(delta.Snapshot.Graph.SnapshotId, "N"));
            var compared = actual.Snapshot(token);
            if (addedCall != null)
                Assert.Contains(compared.Graph.Nodes, node => node.Name.Contains(addedCall, StringComparison.Ordinal));
            Assert.Equal(cold.Snapshot.StoredGeneratedBodies.OrderBy(b => b.SourceId),
                compared.StoredGeneratedBodies.OrderBy(b => b.SourceId));
            AssertEquivalent(cold.Snapshot, compared, 10);
        }
    }
}
