namespace SharpDeps.Analysis.Tests;

using System.Runtime.CompilerServices;
using System.Text.Json;
using SharpDeps.Analysis.Contracts.Harness;
using SharpDeps.Index;
using Xunit;

public sealed class ExtensionIndexerAcceptanceTests(ExtensionIndexerAcceptanceTests.SavedIndex index)
    : IClassFixture<ExtensionIndexerAcceptanceTests.SavedIndex>
{
    [Fact]
    public async Task FindsExtensionIndexerReadsAndWrites()
    {
        var extension = index.FindIndexer("public T this[T key]");
        index.AssertAccess(extension, "reads", "ReadExtension", "bag[key]");
        index.AssertAccess(extension, "writes", "WriteExtension", "bag[key]");
        await index.AssertCallersAsync("BagExtensions.this[]", "ReadExtension", "WriteExtension");
    }

    [Fact]
    public async Task LeavesOrdinaryArrayAndUnresolvedAccessUnbound()
    {
        var ordinary = index.FindIndexer("public int this[int key]");
        index.AssertAccess(ordinary, "reads", "ReadOrdinary", "ordinary[key]");
        await index.AssertCallersAsync("Ordinary.this[]", "ReadOrdinary");
        Assert.Empty(index.Accesses("ReadArray"));
        Assert.Empty(index.Accesses("ReadUnresolved"));
    }

    public sealed class SavedIndex : IAsyncLifetime
    {
        private const string SourceName = "Indexers.cs";
        private readonly string scratch = Directory.CreateTempSubdirectory("sd-idx-").FullName;
        private string Workspace => Path.Combine(scratch, "fixture");
        private string Cli => Path.Combine(scratch, "cli", "SharpDeps.Cli.dll");
        private string source = null!;
        private IndexSnapshot snapshot = null!;
        private string sourceId = null!;

        public async ValueTask InitializeAsync()
        {
            var repository = RepositoryRoot();
            Directory.CreateDirectory(Workspace);
            foreach (var name in new[] { "Fixture.csproj", SourceName })
                File.Copy(Path.Combine(repository, "tests", "fixtures", "csharp15-extension-indexers", name),
                    Path.Combine(Workspace, name));
            File.Copy(Path.Combine(repository, "global.json"), Path.Combine(Workspace, "global.json"));

            await RunAsync(repository, "build", "analyzer/src/SharpDeps.Cli/SharpDeps.Cli.csproj", "-c", "Release",
                "-m:1", "--artifacts-path", Path.Combine(scratch, "build"), "-o", Path.GetDirectoryName(Cli)!);
            await RunAsync(Workspace, "restore", "Fixture.csproj", "-p:NuGetAudit=false");
            await InvokeAsync("sync", "--target", "Fixture.csproj", "--trusted", "--quiet");
            var folder = Path.Combine(Workspace, ".sharpdeps");
            var state = JsonElement.Parse(File.ReadAllText(Path.Combine(folder, "workspace.json")));
            using var reader = IndexReader.Open(Path.Combine(folder, "index.sqlite"), state.GetProperty("workspaceUuid").GetGuid());
            snapshot = reader.Snapshot();
            sourceId = Assert.Single(snapshot.Files, file => file.RelativePath == SourceName).SourceId;
            source = File.ReadAllText(Path.Combine(Workspace, SourceName));
        }

        public ValueTask DisposeAsync()
        {
            Directory.Delete(scratch, recursive: true);
            return ValueTask.CompletedTask;
        }

        internal HarnessNode FindIndexer(string declaration)
        {
            var start = source.IndexOf(declaration, StringComparison.Ordinal);
            Assert.True(start >= 0);
            var declarationSite = Assert.Single(snapshot.Graph.SymbolOccurrences, occurrence =>
                occurrence.Location?.SourceId == sourceId && occurrence.Location.RawSpan?.Start == start);
            return Assert.Single(snapshot.Graph.Nodes, node =>
                node.Id == declarationSite.LogicalSymbolId && node.Name == "this[]");
        }

        internal IEnumerable<HarnessEdge> Accesses(string method)
        {
            var caller = Assert.Single(snapshot.Graph.Nodes, node => node.Name == method);
            return snapshot.Graph.Edges.Where(edge => edge.SourceNodeId == caller.Id && edge.Kind is "reads" or "writes");
        }

        internal void AssertAccess(HarnessNode indexer, string kind, string method, string access)
        {
            var edge = Assert.Single(Accesses(method));
            Assert.Equal(kind, edge.Kind);
            Assert.Equal(HarnessCertainty.Resolved, edge.Certainty);
            Assert.Equal(indexer.Id, edge.TargetNodeId);
            Assert.Equal(sourceId, edge.Evidence!.SourceId);
            var start = source.IndexOf(access, source.IndexOf(method + "(", StringComparison.Ordinal), StringComparison.Ordinal);
            Assert.Equal(new HarnessRawSpan(start, access.Length), edge.Evidence.RawSpan);
        }

        internal async Task AssertCallersAsync(string name, params string[] methods)
        {
            var matches = await InvokeAsync("locate", "this");
            var item = Assert.Single(matches.GetProperty("results").EnumerateArray(),
                row => row.GetProperty("fullName").GetString() == name);
            var id = "#" + item.GetProperty("sid").GetInt32();
            var reply = await InvokeAsync("relations", id, "--direction", "incoming", "--edge-kind", "member_access");
            var lines = reply.GetProperty("text").GetString()!.Split('\n')
                .Where(line => line.StartsWith("<- member_access ", StringComparison.Ordinal)).ToArray();
            Assert.Equal(methods.Length, lines.Length);
            foreach (var method in methods)
            {
                var start = source.IndexOf(method + "(", StringComparison.Ordinal);
                var number = source[..start].Count(c => c == '\n') + 1;
                Assert.Contains(lines, line => line.Contains($"Uses.{method} [#", StringComparison.Ordinal)
                    && line.TrimEnd().EndsWith($"at {SourceName}:{number}", StringComparison.Ordinal));
            }
        }

        private async Task<JsonElement> InvokeAsync(params string[] args)
        {
            var text = await RunAsync(Workspace, [Cli, .. args, "--root", Workspace, "--json"]);
            var reply = JsonElement.Parse(text);
            Assert.Equal(1, reply.GetProperty("epoch").GetInt32());
            return reply;
        }

        private static string RepositoryRoot([CallerFilePath] string sourcePath = "")
            => Environment.GetEnvironmentVariable("SHARPDEPS_TEST_REPOSITORY_ROOT")
                ?? Path.GetFullPath(Path.Combine(Path.GetDirectoryName(sourcePath)!, "..", "..", ".."));

        private static Task<string> RunAsync(string directory, params string[] arguments)
            => TestDotnet.RunAsync(directory, TimeSpan.FromMinutes(4), arguments);
    }
}
