namespace SharpDeps.Cli.Tests;

public sealed partial class IncrementalSyncTests
{
    [Theory]
    [InlineData("public static int Threshold => 5;", "Library.Threshold", "reads", "default", 0)]
    [InlineData("public int Threshold => 5;", "new Library().Threshold", "reads", "error", 1)]
    [InlineData("public static int Threshold() => 5;", "Library.Threshold()", "calls", "none", 0, true)]
    public async Task InsertedMemberPreservesShiftedSitesAndBindsLaterConsumers(
        string declaration, string use, string edgeKind, string severity, int expectedErrors, bool largeGraph = false)
    {
        var project = Path.ChangeExtension(LibrarySourcePath, ".csproj");
        File.WriteAllText(project, File.ReadAllText(project).Replace("</PropertyGroup>",
            "<GenerateDocumentationFile>true</GenerateDocumentationFile></PropertyGroup>"));
        File.WriteAllText(Path.Combine(Root, ".editorconfig"),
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
        File.WriteAllText(LibrarySourcePath, initial);
        File.WriteAllText(GuidePath, "# Guide\n");
        if (largeGraph)
            File.WriteAllText(Path.Combine(Root, "App/Catalog.cs"), "internal class Catalog {" +
                string.Concat(Enumerable.Range(1, 1024).Select(i => $"public int Entry{i} => {i};")) + "}");
        await Restore(token);
        using var writer = OpenWriter();
        using var executor = new CoordinatorExecutor(writer);
        var full = await PublishInitialAsync(writer, token);
        var updated = initial.Replace("public static int Read()", declaration + "\n    public static int Read()");
        File.WriteAllText(LibrarySourcePath, updated);
        var delta = await BuildUpdateAsync(executor);
        Assert.Equal("tier1b-cascade", delta.SyncMode);
        delta.Publish(writer, token);
        delta.AdoptCommittedState?.Invoke();
        delta.DiscardPreparedState?.Invoke();
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = options.IndexPath, Pooling = false }.ToString());
        db.Open();
        using var query = db.CreateCommand();
        query.CommandText = "SELECT sid FROM symbols WHERE full_name='Library.Threshold'";
        var newMemberId = Assert.IsType<long>(query.ExecuteScalar());
        if (largeGraph)
        {
            using var cached = db.CreateCommand();
            cached.CommandText = "SELECT count(*) FROM meta WHERE key IN ('csr_rows','csr_base','csr_tests')";
            Assert.Equal(3L, cached.ExecuteScalar());
            string Members() => IndexTools.Query(Root, options.IndexPath, "relations",
                System.Text.Json.JsonSerializer.SerializeToElement(new { workspaceUuid = options.WorkspaceUuid,
                    symbol = "Library", direction = "outgoing", edgeKinds = new[] { "contains" } }), false, token);
            Assert.Contains("Library.Threshold", Members());
            cached.CommandText = "UPDATE symbols SET is_test=1-is_test WHERE full_name='Library.Threshold'";
            Assert.Equal(1, cached.ExecuteNonQuery());
            Assert.DoesNotContain("Library.Threshold", Members());
            Assert.Equal(1, cached.ExecuteNonQuery());
            Assert.Contains("Library.Threshold", Members());
        }

        var cold = await CliIndexer.BuildForPublicationAsync(oracle, full.Snapshot, token);
        using var independent = IndexWriter.Open(Root, oracle.IndexPath, options.WorkspaceUuid, true);
        independent.WriteFull(cold.Snapshot, token, cold.VerifySelection);
        Assert.Equal(ReadGraph(oracle.IndexPath), ReadGraph(options.IndexPath));
        using (var actual = OpenReader(token))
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
        File.AppendAllText(GuidePath, "\n## Setting Threshold\n\nRead Threshold in Library.\n");
        var appended = await BuildUpdateAsync(executor);
        try
        {
            Assert.Equal("markdown-delta", appended.SyncMode);
            appended.Publish(writer, token);
            appended.AdoptCommittedState?.Invoke();
        }
        finally { appended.DiscardPreparedState?.Invoke(); }
        using (var reader = OpenReader(token))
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
        File.WriteAllText(GuidePath, "---\nsharpdeps:\n  symbols:\n    - fullName: Library.Threshold\n      variant: "
            + occurrence.VariantId + "\n---\n\n# Guide\n\nLibrary.Threshold\n");
        await PublishAndAdoptAsync(writer, executor);
        using (var reader = OpenReader(token))
        {
            var graph = reader.Snapshot(token).Graph;
            var property = graph.Nodes.Single(n => n.Name == "Threshold" && n.Kind == SharpDeps.Analysis.Contracts.Harness.HarnessNodeKind.Member);
            Assert.Contains(graph.Edges, edge => edge.TargetNodeId == property.Id && edge.Kind == "mentions_symbol");
            Assert.Contains(graph.Edges, edge => edge.TargetNodeId == property.Id && edge.TargetOccurrenceId == occurrence.Id
                && edge.Kind == "documents_symbol");
        }
        File.WriteAllText(AppSourcePath, "class App { public int Use() => " + use + "; }");
        var consumer = await BuildUpdateAsync(executor);
        consumer.Publish(writer, token);
        consumer.DiscardPreparedState!();
        Assert.Equal(newMemberId, query.ExecuteScalar());
        using var final = OpenReader(token);
        var result = final.Snapshot(token).Graph;
        Assert.Equal(expectedErrors, result.Diagnostics!.SingleOrDefault(d => d.Code == "cli.compilerErrors")?.Count ?? 0);
        Assert.Contains(result.Edges, e => e.Kind == edgeKind && result.Nodes.Any(n => n.Id == e.TargetNodeId && n.Name == "Threshold"));
    }

    [Fact]
    public async Task InsertedMethodConflictingWithAnExistingAccessorReportsTheCompilerError()
    {
        var source = """
            public class Library
            {
                public static int Number => 0;
                public static int Read() => Number;
            }
            """;
        File.WriteAllText(GuidePath, "# Guide\n");
        File.WriteAllText(LibrarySourcePath, source);
        await Restore(token);
        using var writer = OpenWriter();
        await PublishInitialAsync(writer, token);

        File.WriteAllText(LibrarySourcePath, source.Replace("public static int Read()", "public static int get_Number() => 4;\n    public static int Read()"));
        using var executor = new CoordinatorExecutor(writer);
        var delta = await BuildUpdateAsync(executor);
        try
        {
            Assert.Contains(delta.Snapshot.Graph.Diagnostics!, d => d.Code == "cli.compilerErrors" && d.Count == 1);
        }
        finally { delta.DiscardPreparedState?.Invoke(); }
    }

    [Theory]
    [InlineData("public static bool Check(int id) => Library.IsReady(id);", false, 0)]
    [InlineData("public static bool Check(int id) => Library.IsReady(id);", true, 0)]
    [InlineData("public static System.Func<int, bool> Check => Library.IsReady;", false, 1)]
    [InlineData("public static bool Check(int id) => IsReady(id);", false, 1, true)]
    public async Task TrailingOptionalParameterRebindsConsumersAndPreservesUnrelatedVariants(
        string usage, bool linked, int errors, bool imports = false)
    {
        if (imports)
        {
            var other = Directory.CreateDirectory(Path.Combine(Root, "Other")).FullName;
            File.Copy(Path.ChangeExtension(LibrarySourcePath, ".csproj"), Path.Combine(other, "Other.csproj"));
            File.WriteAllText(Path.Combine(other, "Other.cs"), "public static class Other { public static bool IsReady(int id, int mode = 0) => id > mode; }");
            var app = Path.Combine(Root, "App/App.csproj");
            File.WriteAllText(app, File.ReadAllText(app).Replace("</ItemGroup>", """<ProjectReference Include="../Other/Other.csproj"/></ItemGroup>"""));
            File.WriteAllText(options.Target, File.ReadAllText(options.Target).Replace("</Solution>", """<Project Path="Other/Other.csproj"/></Solution>"""));
        }
        else AddClient();
        var prefix = imports ? "using static Library; using static Other; " : "";
        File.WriteAllText(AppSourcePath, prefix + "public static class App { " + usage + " }");
        if (!linked) File.WriteAllText(GuidePath, "# Guide\n");
        const string source = "public static class Library { public static bool IsReady(int id) => System.Math.Abs(id) > 0; public static bool Valid() => IsReady(1); }";
        File.WriteAllText(LibrarySourcePath, source);
        await Restore(token);
        using var writer = OpenWriter();
        var full = await PublishInitialAsync(writer, token);
        Assert.DoesNotContain(full.Snapshot.Graph.Diagnostics!, d => d.Code == "cli.compilerErrors");

        File.WriteAllText(LibrarySourcePath, source.Replace("int id", "int id, bool force = false"));
        using var executor = new CoordinatorExecutor(writer);
        await PublishOnceAsync(writer, executor, delta =>
        {
            if (errors == 0)
            {
                Assert.Equal("tier1b-cascade", delta.SyncMode);
                Assert.Contains(delta.Snapshot.Graph.Diagnostics!, d => d.Code == "cli.projectCollectorsReused" && d.Count == 2);
            }
        });

        var cold = await CliIndexer.BuildForPublicationAsync(oracle, full.Snapshot, token);
        using var independent = IndexWriter.Open(Root, oracle.IndexPath, options.WorkspaceUuid, true);
        independent.WriteFull(cold.Snapshot, token, cold.VerifySelection);
        Assert.Equal(ReadGraph(oracle.IndexPath), ReadGraph(options.IndexPath));
        using var actual = OpenReader(token);
        using var expected = IndexReader.Open(oracle.IndexPath, options.WorkspaceUuid, token);
        var saved = actual.Snapshot(token);
        var rebuilt = expected.Snapshot(token);
        var graph = saved.Graph;
        Assert.Equal(errors, graph.Diagnostics!.SingleOrDefault(d => d.Code == "cli.compilerErrors")?.Count ?? 0);
        Assert.Equal(rebuilt.Graph.Edges, graph.Edges);
        Assert.Equal(rebuilt.Graph.Nodes, graph.Nodes);
        Assert.Equal(rebuilt.Catalog, saved.Catalog);
        Assert.Equal(rebuilt.SearchText.OrderBy(t => t.NodeId), saved.SearchText.OrderBy(t => t.NodeId));
        if (linked || errors != 0) return;
        File.AppendAllText(GuidePath, "\n## Status\n\nLibrary.IsReady\n");
        var markdown = await BuildUpdateAsync(executor);
        markdown.Publish(writer, token);
        using var updated = OpenReader(token);
        var method = Assert.Single(graph.Nodes, n => n.Name == "IsReady");
        Assert.Contains(updated.Snapshot(token).Graph.Edges, edge => edge.TargetNodeId == method.Id && edge.Kind == "mentions_symbol");
    }

    [Theory]
    [InlineData("App.Check(1)", 0)]
    [InlineData("App.Save(() => new(1, revision: 2))", 1)]
    [InlineData("App.Save(() => new(1, 2, 3))", 1)]
    public async Task OptionalConstructorArgumentPreservesCallsAndChecksTargetTypedOverloads(string call, int errors)
    {
        AddClient();
        const string original = "public class Item { public Item(int id, int? hint = null) {} }";
        File.WriteAllText(LibrarySourcePath, original);
        File.WriteAllText(GuidePath, "# Guide");
        File.WriteAllText(AppSourcePath, """
            public class Other { public Other(int id, int? revision, int? extra = null) {} }
            public static class App
            {
                public static Item Make() => new(1, 2);
                public static bool Check(int id) => new Item(id) is not null;
                public static bool Save(System.Func<Item> x) => true;
                public static bool Save(System.Func<Other> x) => false;
            }
            """);
        File.WriteAllText(Path.Combine(Root, "Client/Client.cs"), $"class Client {{ bool Use() => {call}; }}");
        await Restore(token);
        using var writer = OpenWriter();
        var initial = await PublishInitialAsync(writer, token);
        Assert.DoesNotContain(initial.Snapshot.Graph.Diagnostics!, d => d.Code == "cli.compilerErrors");
        File.WriteAllText(LibrarySourcePath, original.Replace("hint = null", "hint = null, int? revision = null"));
        using var executor = new CoordinatorExecutor(writer);
        await PublishOnceAsync(writer, executor, delta =>
        {
            Assert.Equal("tier1b-cascade", delta.SyncMode);
            if (errors == 0)
                Assert.Contains(delta.Snapshot.Graph.Diagnostics!, d => d is { Code: "cli.projectCollectorsReused", Count: 2 });
        });
        using var actual = OpenReader(token);
        var saved = actual.Snapshot(token);
        Assert.Equal(errors, saved.Graph.Diagnostics!.SingleOrDefault(d => d.Code == "cli.compilerErrors")?.Count ?? 0);
        var full = await CliIndexer.BuildForPublicationAsync(options with { AllowSemanticReuse = false },
            initial.Snapshot, token, null, () => Guid.ParseExact(saved.Graph.SnapshotId, "N"));
        AssertEquivalent(full.Snapshot, saved, 10);
    }

    private void AddClient()
    {
        var client = Directory.CreateDirectory(Path.Combine(Root, "Client")).FullName;
        File.WriteAllText(Path.Combine(client, "Client.csproj"), File.ReadAllText(Path.Combine(Root, "App/App.csproj"))
            .Replace("../Library/Library.csproj", "../App/App.csproj"));
        File.WriteAllText(options.Target, File.ReadAllText(options.Target).Replace("</Solution>",
            """<Project Path="Client/Client.csproj"/></Solution>"""));
        File.WriteAllText(Path.Combine(client, "Client.cs"), "class Client { public bool Use() => App.Check(1); }");
    }

    [Theory]
    [InlineData("Select", "from x in Library select x > id", "")]
    [InlineData("IsReady", "Library.IsReady(x => x > id)", "public delegate void ReadyCallback(int id);")]
    public async Task CallsAndDeclarationsSurviveOptionalParameterAndSubsequentUnrelatedEdit(
        string name, string use, string next)
    {
        AddClient();
        File.WriteAllText(GuidePath, "# Guide");
        var library = "public static class Library { public static bool " + name + "(System.Func<int, bool> match) => match(1); } " + next;
        File.WriteAllText(LibrarySourcePath, library);
        File.WriteAllText(AppSourcePath,
            "public static class App { public static bool Check(int id) => " + use + "; }");
        await Restore(token);
        using var writer = OpenWriter();
        await PublishInitialAsync(writer, token);
        File.WriteAllText(LibrarySourcePath, library.Replace("match)", "match, bool force = false)"));
        await PublishEdit();
        File.WriteAllText(Path.Combine(Root, "Client/Client.cs"), "class Client { public bool Use() => !App.Check(1); }");
        await PublishEdit();
        using var reader = OpenReader(token);
        var graph = reader.Snapshot(token).Graph;
        var check = Assert.Single(graph.Nodes, n => n.Name == "Check");
        var method = Assert.Single(graph.Nodes, n => n.Name == name);
        Assert.Contains(graph.Edges, e => e.Kind == "calls" && e.SourceNodeId == check.Id && e.TargetNodeId == method.Id);
        if (next.Length != 0)
        {
            var callback = Assert.Single(graph.Nodes, n => n.Name == "ReadyCallback");
            var declaration = Assert.Single(graph.SymbolOccurrences, s => s.LogicalSymbolId == callback.Id);
            var span = declaration.Location!.RawSpan!.Value;
            Assert.Equal(next, File.ReadAllText(LibrarySourcePath).Substring(span.Start, span.Length));
        }

        async Task PublishEdit()
        {
            using var executor = new CoordinatorExecutor(writer);
            await PublishOnceAsync(writer, executor);
        }
    }

    [Fact]
    public async Task NewStaticPropertyCanMakeAnEscapedReferenceAmbiguous()
    {
        File.AppendAllText(LibrarySourcePath, " public static partial class Item { }");
        File.WriteAllText(AppSourcePath, """
            using static Item;
            using static Fallback;
            static class Fallback { public const int \u0056ersionNumber = 0; }
            class App { public int Read() => \u0056ersionNumber; }
            """);
        await Restore(token);
        using var writer = OpenWriter();
        var full = await PublishInitialAsync(writer, token);
        Assert.DoesNotContain(full.Snapshot.Graph.Diagnostics!, d => d.Code == "cli.compilerErrors");
        File.AppendAllText(LibrarySourcePath, " public static partial class Item { public static int VersionNumber => 1; }");
        var changed = await CliIndexer.BuildForPublicationAsync(options, full.Snapshot, token);
        Assert.Contains(changed.Snapshot.Graph.Diagnostics!, d => d.Code == "cli.compilerErrors" && d.Count == 1);
    }

    [Fact]
    public async Task NewStaticPropertyOnlyRecompilesConsumersThatCanUseIt()
    {
        var project = Path.ChangeExtension(AppSourcePath, ".csproj");
        File.WriteAllText(project, File.ReadAllText(project).Replace("</PropertyGroup>",
            "<AllowUnsafeBlocks>true</AllowUnsafeBlocks></PropertyGroup>"));
        File.WriteAllText(AppSourcePath, """
            using System.Runtime.InteropServices;
            using System.Text.RegularExpressions;
            partial class App
            {
                [LibraryImport("sample")] private static partial int ReadValue([MarshalAs(UnmanagedType.LPStr)] string name, System.Span<byte> data);
                [GeneratedRegex("abc")] private static partial Regex Pattern();
                public int Use() => Library.Read();
            }
            """);
        File.AppendAllText(LibrarySourcePath, " public partial class Item { }");
        File.AppendAllText(AppSourcePath, " partial class App { public Item Value = new Item(); }");
        await Restore(token);
        using var writer = OpenWriter();
        var full = await PublishInitialAsync(writer, token);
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
        File.AppendAllText(LibrarySourcePath, " public partial class Item { public static int VersionNumber => 1; }");
        using var executor = new CoordinatorExecutor(writer);
        var delta = await PublishAndAdoptAsync(writer, executor, build =>
        {
            Assert.Equal("tier1b-cascade", build.SyncMode);
            Assert.Contains(build.Snapshot.Graph.Diagnostics!, d => d.Code == "cli.projectCollectorsReused" && d.Count == 1);
        });
        var cold = await CliIndexer.BuildForPublicationAsync(oracle, full.Snapshot, token);
        using var independent = IndexWriter.Open(Root, oracle.IndexPath, options.WorkspaceUuid, true);
        independent.WriteFull(cold.Snapshot, token, cold.VerifySelection);
        Assert.Equal(ReadGraph(oracle.IndexPath), ReadGraph(options.IndexPath));
        Assert.NotEmpty(before.Intersect(Partitions()));
        using (var reopened = OpenReader(token))
            Assert.Equal(cold.Snapshot.Graph.Edges.OrderBy(e => e.Id, StringComparer.Ordinal),
                reopened.Snapshot(token).Graph.Edges);

        File.WriteAllText(AppSourcePath, "class App { public int Use() => Item.VersionNumber; }");
        var consumer = await CliIndexer.BuildForPublicationAsync(options, delta.Snapshot, token);
        consumer.Publish(writer, token);
        File.WriteAllText(LibrarySourcePath, File.ReadAllText(LibrarySourcePath).Replace("VersionNumber", "Replacement"));
        var removal = await BuildUpdateAsync(executor);
        Assert.Contains(removal.Snapshot.Graph.Diagnostics!, d => d.Code == "cli.compilerErrors" && d.Count == 1);
        removal.Publish(writer, token);
        removal.DiscardPreparedState!();
        using var actual = OpenReader(token);
        Assert.Empty(actual.Search("VersionNumber", token: token));
        Assert.NotEmpty(actual.Search("Replacement", token: token));
        query.CommandText = "UPDATE meta SET value=zeroblob(length(value)) WHERE key=(SELECT min(key) FROM meta WHERE key GLOB 'rel:*')";
        Assert.Equal(1, query.ExecuteNonQuery());
        using var corrupt = OpenReader(token);
        Assert.Equal("INDEX_INVALID_SNAPSHOT", Assert.Throws<IndexStoreException>(() => corrupt.Snapshot(token)).Code);
        Assert.NotEmpty(actual.Snapshot(token).Graph.Edges);
    }
}
