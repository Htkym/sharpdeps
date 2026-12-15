namespace SharpDeps.Cli.Tests;

using Microsoft.Data.Sqlite;
using SharpDeps.Index;
using Xunit;

public sealed partial class IncrementalSyncTests
{
    [Theory]
    [InlineData("public static int Threshold => 5;", "Library.Threshold", "reads", "default", 0)]
    [InlineData("public int Threshold => 5;", "new Library().Threshold", "reads", "error", 1)]
    [InlineData("public static int Threshold() => 5;", "Library.Threshold()", "calls", "none", 0)]
    public async Task InsertedMemberPreservesShiftedSitesAndBindsLaterConsumers(
        string declaration, string use, string edgeKind, string severity, int expectedErrors)
    {
        using var fixture = new Fixture();
        var token = TestContext.Current.CancellationToken;
        var options = fixture.Options;
        var library = Path.Combine(fixture.Root, "Library/Library.cs");
        var guide = Path.Combine(fixture.Root, "Guide.md");
        var project = Path.ChangeExtension(library, ".csproj");
        File.WriteAllText(project, File.ReadAllText(project).Replace("</PropertyGroup>",
            "<GenerateDocumentationFile>true</GenerateDocumentationFile></PropertyGroup>"));
        File.WriteAllText(Path.Combine(fixture.Root, ".editorconfig"),
            $"root = true\n[*.cs]\ndotnet_diagnostic.CS1591.severity = {severity}\n");
        const string documentation = "/// <inheritdoc />";
        var initial = $$"""
            {{documentation}}
            public class Library
            {
                {{documentation}}
                public static int Number => 0;
                {{documentation}}
                public static int Read() => System.Math.Abs(Number);
            }
            """;
        File.WriteAllText(library, initial);
        File.WriteAllText(guide, "# Guide\n");
        await fixture.Restore(token);
        using var writer = IndexWriter.Open(fixture.Root, options.IndexPath, options.WorkspaceUuid, true);
        using var executor = new CoordinatorExecutor(writer);
        var full = await CliIndexer.BuildForPublicationAsync(options, null, token);
        full.Publish(writer, token);
        var updated = initial.Replace("public static int Read()", declaration + "\n    public static int Read()");
        File.WriteAllText(library, updated);
        var delta = await executor.BuildAsync(IncrementalSyncPlanner.Plan(new(options, false), token), token);
        Assert.Equal("tier1b-cascade", delta.SyncMode);
        delta.Publish(writer, token);
        delta.AdoptCommittedState?.Invoke();
        delta.DiscardPreparedState?.Invoke();
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = options.IndexPath, Pooling = false }.ToString());
        db.Open();
        using var query = db.CreateCommand();
        query.CommandText = "SELECT count(*) FROM meta WHERE key='member_insertion'";
        Assert.Equal(1L, query.ExecuteScalar());

        var oracle = options with { IndexPath = Path.Combine(fixture.Root, ".sharpdeps", "oracle.sqlite"), AllowSemanticReuse = false };
        var cold = await CliIndexer.BuildForPublicationAsync(oracle, full.Snapshot, token);
        using var independent = IndexWriter.Open(fixture.Root, oracle.IndexPath, options.WorkspaceUuid, true);
        independent.WriteFull(cold.Snapshot, token, cold.VerifySelection);
        Assert.Equal(ReadGraph(oracle.IndexPath), ReadGraph(options.IndexPath));
        using (var actual = IndexReader.Open(options.IndexPath, options.WorkspaceUuid, token))
        using (var expected = IndexReader.Open(oracle.IndexPath, options.WorkspaceUuid, token))
        {
            var saved = actual.Snapshot(token);
            var rebuilt = expected.Snapshot(token);
            Assert.Equal(expectedErrors, rebuilt.Graph.Diagnostics!.SingleOrDefault(d => d.Code == "cli.compilerErrors")?.Count ?? 0);
            Assert.Equal(rebuilt.Graph.Diagnostics!.Where(d => d.Code is "cli.compilerErrors" or "cli.loaderLimitations"),
                saved.Graph.Diagnostics!.Where(d => d.Code is "cli.compilerErrors" or "cli.loaderLimitations"));
            Assert.Equal(rebuilt.Graph.Edges, saved.Graph.Edges);
            Assert.Equal(rebuilt.Graph.Nodes, saved.Graph.Nodes);
            Assert.Equal(rebuilt.Graph.SymbolOccurrences.SelectMany(o => o.Declarations ?? []),
                saved.Graph.SymbolOccurrences.SelectMany(o => o.Declarations ?? []));
            Assert.Equal(rebuilt.Projects.Select(p => p.ApiHash), saved.Projects.Select(p => p.ApiHash));
            Assert.Equal(expected.Search("Threshold", token: token), actual.Search("Threshold", token: token));
        }
        var inserted = delta.Snapshot.Graph.Nodes.Single(n => n.Name == "Threshold");
        var occurrence = delta.Snapshot.Graph.SymbolOccurrences.Single(o => o.LogicalSymbolId == inserted.Id);
        File.AppendAllText(guide, "\n## Setting Threshold\n\nRead Threshold in Library.\n");
        var appended = await executor.BuildAsync(IncrementalSyncPlanner.Plan(new(options, false), token), token);
        try
        {
            Assert.NotNull(appended.AppendedText);
            appended.Publish(writer, token);
            appended.AdoptCommittedState?.Invoke();
        }
        finally { appended.DiscardPreparedState?.Invoke(); }
        using (var reader = IndexReader.Open(options.IndexPath, options.WorkspaceUuid, token))
        {
            Assert.Equal(2, reader.Snapshot(token).Graph.Edges.Count(e =>
                e.TargetNodeId == inserted.Id && e.Kind == "mentions_symbol"));
            Assert.NotEmpty(reader.Search("Setting", token: token));
            using var hits = db.CreateCommand();
            hits.CommandText = """
                SELECT e.hit_count FROM edges e
                JOIN symbols target ON e.dst_sid=target.sid
                JOIN symbols source ON e.src_sid=source.sid
                WHERE e.kind_id=17 AND target.name='Threshold' AND source.name='Setting Threshold'
                """;
            Assert.Equal(2L, hits.ExecuteScalar());
        }
        File.WriteAllText(guide, "---\nsharpdeps:\n  symbols:\n    - fullName: Library.Threshold\n      variant: "
            + occurrence.VariantId + "\n---\n\n# Guide\n\nLibrary.Threshold\n");
        var markdown = await executor.BuildAsync(IncrementalSyncPlanner.Plan(new(options, false), token), token);
        markdown.Publish(writer, token);
        markdown.AdoptCommittedState!();
        markdown.DiscardPreparedState!();
        using (var reader = IndexReader.Open(options.IndexPath, options.WorkspaceUuid, token))
        {
            var graph = reader.Snapshot(token).Graph;
            var property = graph.Nodes.Single(n => n.Name == "Threshold" && n.Kind == SharpDeps.Analysis.Contracts.Harness.HarnessNodeKind.Member);
            Assert.Contains(graph.Edges, edge => edge.TargetNodeId == property.Id && edge.Kind == "mentions_symbol");
            Assert.Contains(graph.Edges, edge => edge.TargetNodeId == property.Id && edge.TargetOccurrenceId == occurrence.Id
                && edge.Kind == "documents_symbol");
        }
        File.WriteAllText(Path.Combine(fixture.Root, "App/App.cs"), "class App { public int Use() => " + use + "; }");
        var consumer = await executor.BuildAsync(IncrementalSyncPlanner.Plan(new(options, false), token), token);
        consumer.Publish(writer, token);
        consumer.DiscardPreparedState!();
        Assert.Equal(0L, query.ExecuteScalar());
        using var final = IndexReader.Open(options.IndexPath, options.WorkspaceUuid, token);
        var result = final.Snapshot(token).Graph;
        Assert.Equal(expectedErrors, result.Diagnostics!.SingleOrDefault(d => d.Code == "cli.compilerErrors")?.Count ?? 0);
        Assert.Contains(result.Edges, e => e.Kind == edgeKind && result.Nodes.Any(n => n.Id == e.TargetNodeId && n.Name == "Threshold"));
    }

    [Fact]
    public async Task InsertedMethodConflictingWithAnExistingAccessorReportsTheCompilerError()
    {
        using var fixture = new Fixture();
        var token = TestContext.Current.CancellationToken;
        var library = Path.Combine(fixture.Root, "Library/Library.cs");
        var source = """
            public class Library
            {
                public static int Number => 0;
                public static int Read() => Number;
            }
            """;
        File.WriteAllText(Path.Combine(fixture.Root, "Guide.md"), "# Guide\n");
        File.WriteAllText(library, source);
        await fixture.Restore(token);
        var options = fixture.Options;
        using var writer = IndexWriter.Open(fixture.Root, options.IndexPath, options.WorkspaceUuid, true);
        (await CliIndexer.BuildForPublicationAsync(options, null, token)).Publish(writer, token);

        File.WriteAllText(library, source.Replace("public static int Read()", "public static int get_Number() => 4;\n    public static int Read()"));
        using var executor = new CoordinatorExecutor(writer);
        var delta = await executor.BuildAsync(IncrementalSyncPlanner.Plan(new(options, false), token), token);
        try
        {
            Assert.Contains(delta.Snapshot.Graph.Diagnostics!, d => d.Code == "cli.compilerErrors" && d.Count == 1);
        }
        finally { delta.DiscardPreparedState?.Invoke(); }
    }

    [Theory]
    [InlineData("public static bool Check(int id) => Library.IsReady(id);", 0)]
    [InlineData("public static System.Func<int, bool> Check => Library.IsReady;", 1)]
    public async Task TrailingOptionalParameterRebindsConsumersAndPreservesUnrelatedVariants(string usage, int errors)
    {
        using var fixture = new Fixture();
        var token = TestContext.Current.CancellationToken;
        var options = fixture.Options;
        var library = Path.Combine(fixture.Root, "Library/Library.cs");
        var client = Directory.CreateDirectory(Path.Combine(fixture.Root, "Client")).FullName;
        File.WriteAllText(Path.Combine(client, "Client.csproj"), File.ReadAllText(Path.Combine(fixture.Root, "App/App.csproj"))
            .Replace("../Library/Library.csproj", "../App/App.csproj"));
        File.WriteAllText(options.Target, File.ReadAllText(options.Target).Replace("</Solution>",
            """<Project Path="Client/Client.csproj"/></Solution>"""));
        File.WriteAllText(Path.Combine(client, "Client.cs"), "class Client { public bool Use() => App.Check(1); }");
        File.WriteAllText(Path.Combine(fixture.Root, "App/App.cs"), "public static class App { " + usage + " }");
        const string source = "public static class Library { public static bool IsReady(int id) => id > 0; }";
        File.WriteAllText(library, source);
        await fixture.Restore(token);
        using var writer = IndexWriter.Open(fixture.Root, options.IndexPath, options.WorkspaceUuid, true);
        var full = await CliIndexer.BuildForPublicationAsync(options, null, token);
        full.Publish(writer, token);
        Assert.DoesNotContain(full.Snapshot.Graph.Diagnostics!, d => d.Code == "cli.compilerErrors");

        File.WriteAllText(library, source.Replace("int id", "int id, bool force = false"));
        using var executor = new CoordinatorExecutor(writer);
        var delta = await executor.BuildAsync(IncrementalSyncPlanner.Plan(new(options, false), token), token);
        try
        {
            if (errors == 0)
            {
                Assert.Equal("tier1b-cascade", delta.SyncMode);
                Assert.Contains(delta.Snapshot.Graph.Diagnostics!, d => d.Code == "cli.projectCollectorsReused" && d.Count == 1);
            }
            delta.Publish(writer, token);
        }
        finally { delta.DiscardPreparedState?.Invoke(); }

        var oracle = options with { IndexPath = Path.Combine(fixture.Root, ".sharpdeps", "oracle.sqlite"), AllowSemanticReuse = false };
        var cold = await CliIndexer.BuildForPublicationAsync(oracle, full.Snapshot, token);
        using var independent = IndexWriter.Open(fixture.Root, oracle.IndexPath, options.WorkspaceUuid, true);
        independent.WriteFull(cold.Snapshot, token, cold.VerifySelection);
        Assert.Equal(ReadGraph(oracle.IndexPath), ReadGraph(options.IndexPath));
        using var actual = IndexReader.Open(options.IndexPath, options.WorkspaceUuid, token);
        using var expected = IndexReader.Open(oracle.IndexPath, options.WorkspaceUuid, token);
        var graph = actual.Snapshot(token).Graph;
        Assert.Equal(errors, graph.Diagnostics!.SingleOrDefault(d => d.Code == "cli.compilerErrors")?.Count ?? 0);
        Assert.Equal(expected.Snapshot(token).Graph.Edges, graph.Edges);
    }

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
