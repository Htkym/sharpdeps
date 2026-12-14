namespace SharpDeps.Cli.Tests;

using Microsoft.Data.Sqlite;
using SharpDeps.Index;
using Xunit;

public sealed partial class IncrementalSyncTests
{
    [Fact]
    public async Task NewStaticPropertyCanMakeAnEscapedReferenceAmbiguous()
    {
        using var fixture = new Fixture();
        var token = TestContext.Current.CancellationToken;
        var library = Path.Combine(fixture.Root, "Library/Library.cs");
        File.AppendAllText(library, " public static partial class Item { }");
        File.WriteAllText(Path.Combine(fixture.Root, "App/App.cs"), """
            using static Item;
            using static Fallback;
            static class Fallback { public const int \u0056ersionNumber = 0; }
            class App { public int Read() => \u0056ersionNumber; }
            """);
        await fixture.Restore(token);
        var options = fixture.Options;
        using var writer = IndexWriter.Open(fixture.Root, options.IndexPath, options.WorkspaceUuid, true);
        var full = await CliIndexer.BuildForPublicationAsync(options, null, token);
        full.Publish(writer, token);
        Assert.DoesNotContain(full.Snapshot.Graph.Diagnostics!, d => d.Code == "cli.compilerErrors");
        File.AppendAllText(library, " public static partial class Item { public static int VersionNumber => 1; }");
        var changed = await CliIndexer.BuildForPublicationAsync(options, full.Snapshot, token);
        Assert.Contains(changed.Snapshot.Graph.Diagnostics!, d => d.Code == "cli.compilerErrors" && d.Count == 1);
    }

    [Fact]
    public async Task NewStaticPropertyOnlyRecompilesConsumersThatCanUseIt()
    {
        using var fixture = new Fixture();
        var token = TestContext.Current.CancellationToken;
        var library = Path.Combine(fixture.Root, "Library/Library.cs");
        var app = Path.Combine(fixture.Root, "App/App.cs");
        var project = Path.ChangeExtension(app, ".csproj");
        File.WriteAllText(project, File.ReadAllText(project).Replace("</PropertyGroup>",
            "<AllowUnsafeBlocks>true</AllowUnsafeBlocks></PropertyGroup>"));
        File.WriteAllText(app, """
            using System.Runtime.InteropServices;
            using System.Text.RegularExpressions;
            partial class App
            {
                [LibraryImport("sample")] private static partial int ReadValue([MarshalAs(UnmanagedType.LPStr)] string name, System.Span<byte> data);
                [GeneratedRegex("abc")] private static partial Regex Pattern();
                public int Use() => Library.Read();
            }
            """);
        File.AppendAllText(library, " public partial class Item { }");
        File.AppendAllText(app, " partial class App { public Item Value = new Item(); }");
        await fixture.Restore(token);
        var options = fixture.Options;
        using var writer = IndexWriter.Open(fixture.Root, options.IndexPath, options.WorkspaceUuid, true);
        var full = await CliIndexer.BuildForPublicationAsync(options, null, token);
        full.Publish(writer, token);
        using var storage = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = options.IndexPath, Pooling = false
        }.ToString());
        storage.Open();
        using var query = storage.CreateCommand();
        query.CommandText = "SELECT key FROM meta WHERE key GLOB 'rel:*'";
        string[] Partitions()
        {
            using var reader = query.ExecuteReader();
            var keys = new List<string>();
            while (reader.Read()) keys.Add(reader.GetString(0));
            return keys.ToArray();
        }
        var before = Partitions();
        File.AppendAllText(library, " public partial class Item { public static int VersionNumber => 1; }");
        using var executor = new CoordinatorExecutor(writer);
        var delta = await executor.BuildAsync(IncrementalSyncPlanner.Plan(new(options, false), token), token);
        Assert.Equal("tier1b-cascade", delta.SyncMode);
        Assert.Contains(delta.Snapshot.Graph.Diagnostics!, d => d.Code == "cli.projectCollectorsReused" && d.Count == 1);
        delta.Publish(writer, token);
        delta.AdoptCommittedState!();
        delta.DiscardPreparedState!();
        var oracle = options with { IndexPath = Path.Combine(fixture.Root, ".sharpdeps", "oracle.sqlite"), AllowSemanticReuse = false };
        var cold = await CliIndexer.BuildForPublicationAsync(oracle, full.Snapshot, token);
        using var independent = IndexWriter.Open(fixture.Root, oracle.IndexPath, options.WorkspaceUuid, true);
        independent.WriteFull(cold.Snapshot, token, cold.VerifySelection);
        Assert.Equal(ReadGraph(oracle.IndexPath), ReadGraph(options.IndexPath));
        Assert.NotEmpty(before.Intersect(Partitions()));
        using (var reopened = IndexReader.Open(options.IndexPath, options.WorkspaceUuid, token))
            Assert.Equal(cold.Snapshot.Graph.Edges.OrderBy(e => e.Id, StringComparer.Ordinal),
                reopened.Snapshot(token).Graph.Edges);

        File.WriteAllText(app, "class App { public int Use() => Item.VersionNumber; }");
        var consumer = await CliIndexer.BuildForPublicationAsync(options, delta.Snapshot, token);
        consumer.Publish(writer, token);
        File.WriteAllText(library, File.ReadAllText(library).Replace("VersionNumber", "Replacement"));
        var removal = await executor.BuildAsync(IncrementalSyncPlanner.Plan(new(options, false), token), token);
        Assert.Contains(removal.Snapshot.Graph.Diagnostics!, d => d.Code == "cli.compilerErrors" && d.Count == 1);
        removal.Publish(writer, token);
        removal.DiscardPreparedState!();
        using var actual = IndexReader.Open(options.IndexPath, options.WorkspaceUuid, token);
        Assert.Empty(actual.Search("VersionNumber", token: token));
        Assert.NotEmpty(actual.Search("Replacement", token: token));
        query.CommandText = "UPDATE meta SET value=zeroblob(length(value)) WHERE key=(SELECT min(key) FROM meta WHERE key GLOB 'rel:*')";
        Assert.Equal(1, query.ExecuteNonQuery());
        using var corrupt = IndexReader.Open(options.IndexPath, options.WorkspaceUuid, token);
        Assert.Equal("INDEX_INVALID_SNAPSHOT", Assert.Throws<IndexStoreException>(() => corrupt.Snapshot(token)).Code);
        Assert.NotEmpty(actual.Snapshot(token).Graph.Edges);
    }
}
