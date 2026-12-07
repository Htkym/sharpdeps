namespace SharpDeps.Index.Tests;

using System.Buffers.Binary;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using SharpDeps.Analysis.Contracts.Harness;
using SharpDeps.Analysis.Core.Identity;
using Xunit;

public sealed class IndexStoreTests
{
    private const string HttpGetCode = "namespace App; partial class Service { partial void Before(); [HttpGet(\" /café/{id} \"), HttpGet(\"\"), HttpGet] partial void Before() { } }\n";

    [Fact]
    public void DocChecksCountEveryMalformedLinkAndBoundDetails()
    {
        using var fixture = new StoreFixture();
        var snapshot = fixture.Snapshot(1,"Before");
        var section = snapshot.Graph.Nodes.Single(n => n.Id == fixture.SectionId);
        var links = Enumerable.Range(0,257).Select(i =>
            new HarnessNode("link-" + i,HarnessNodeKind.LinkTarget,$"bad%00-{i:D3}.md",null,section.Location)).ToArray();
        var edges = links.Select(link => new HarnessEdge("edge-" + link.Id,section.Id,link.Id,null,null,null,
            "markdown-link",HarnessCertainty.Candidate,"markdown",section.Location)).ToArray();
        using var writer = fixture.Writer();
        writer.Commit(IndexStage.Create(snapshot with { Graph = snapshot.Graph with
            { Nodes=[..snapshot.Graph.Nodes,..links],Edges=[..snapshot.Graph.Edges,..edges] } }));
        using var reader = fixture.Reader();
        var reply = reader.QueryGraph("check_docs",JsonSerializer.SerializeToElement(new {}),fixture.Root,false);
        Assert.True(reply.GetProperty("truncated").GetBoolean());
        Assert.Equal(257,reply.GetProperty("counts").GetProperty("brokenLinks").GetInt32());
        var details = reply.GetProperty("brokenLinks");
        Assert.Equal(256,details.GetArrayLength());
        Assert.Equal("invalid-path",details[0].GetProperty("reason").GetString());
        Assert.Equal("bad%00-000.md",details[0].GetProperty("target").GetString());
    }

    [Fact]
    public void LookupRetainsExactDeclarationAndDocumentEvidenceWithinPinnedBudget()
    {
        using var fixture = new StoreFixture();
        var snapshot = fixture.Snapshot(1, "Before");
        var graph = snapshot.Graph;
        var evidence = graph.Edges.Single().Evidence;
        var unresolved = new HarnessNode("missing", HarnessNodeKind.SymbolMention, "App.Missing", fixture.SectionId, evidence);
        var issue = new HarnessEdge("issue", fixture.SectionId, unresolved.Id, null, null, null, "metadata",
            HarnessCertainty.Unresolved, "sharpdeps-markdown/1", evidence, "ExplicitMetadata");
        using var writer = fixture.Writer();
        var token = TestContext.Current.CancellationToken;
        writer.Commit(IndexStage.Create(snapshot with { Graph = graph with
            { Nodes = [..graph.Nodes, unresolved], Edges = [..graph.Edges, issue] } }), token);
        using var reader = fixture.Reader();
        JsonElement Lookup(object input) => reader.QueryGraph("lookup", JsonSerializer.SerializeToElement(input), fixture.Root, false, token);

        Assert.Equal("src/App.cs:1", Lookup(new { query = "Before" }).GetProperty("at").GetString());
        var batch = Lookup(new { queries = new[] { "Before", "before", "App.Before" }, kind = "Member" }).GetProperty("at");
        Assert.Equal("src/App.cs:1", batch[0].GetString());
        Assert.Equal(JsonValueKind.Null, batch[1].ValueKind);
        Assert.Equal(batch[0].GetString(), batch[2].GetString());
        Assert.Equal(JsonValueKind.Null, Lookup(new { query = "Before", kind = "Type" }).GetProperty("at").ValueKind);
        var document = Lookup(new { query = "readme.md" });
        Assert.Equal("Partial", document.GetProperty("coverage").GetString());
        var match = Assert.Single(document.GetProperty("matches").EnumerateArray());
        var binding = Assert.Single(match.GetProperty("bindings").EnumerateArray());
        Assert.Equal("mentions_symbol", binding[0].GetString());
        Assert.Equal("Candidate", binding[1].GetString());
        Assert.Equal("explicit-metadata", binding[2].GetString());
        Assert.Equal(3, binding[3].GetInt32());
        Assert.Equal("src/App.cs", match.GetProperty("path").GetString());
        var missing = Assert.Single(document.GetProperty("unresolved").EnumerateArray());
        Assert.Equal("no-matching-symbol", missing.GetProperty("reason").GetString());
        Assert.Equal(3, missing.GetProperty("line").GetInt32());
        Assert.False(document.TryGetProperty("truncated", out _));
        Assert.True(Lookup(new {query = "readme.md", maxResults = 1}).GetProperty("truncated").GetBoolean());
        Assert.False(Lookup(new {query = "readme.md", symbol = "App.Before"}).TryGetProperty("unresolved", out _));
        Assert.Single(Lookup(new {query = "readme.md", symbol = "Missing"}).GetProperty("unresolved").EnumerateArray());
        Assert.Equal("document-not-indexed", Lookup(new {query = "absent.md"}).GetProperty("missing").GetString());
        AssertCode("ARGUMENT_INVALID", () => Lookup(new {query = "Before", symbol = "Before"}));
        writer.Commit(IndexStage.Create(fixture.Snapshot(2,"After")), token);
        Assert.Equal(1, Lookup(new {query = "App.Before"}).GetProperty("generation").GetInt32());
    }

    [Fact]
    public void LookupPreservesKindAndAmbiguityWhenOneResultIsRequested()
    {
        using var fixture = new StoreFixture();
        var snapshot = fixture.Snapshot(1, "Before");
        var type = new HarnessNode(HarnessIdentity.LogicalSymbolId(fixture.Workspace,fixture.ProjectId,"type","T:Other.Before"),
            HarnessNodeKind.Type, "Other.Before", fixture.ProjectId, null);
        var token = TestContext.Current.CancellationToken;
        using var writer = fixture.Writer();
        writer.Commit(IndexStage.Create(snapshot with { Graph = snapshot.Graph with { Nodes = [..snapshot.Graph.Nodes, type] } }), token);
        using var reader = fixture.Reader();
        JsonElement At(object input) => reader.QueryGraph("lookup", JsonSerializer.SerializeToElement(input), fixture.Root, false, token).GetProperty("at");
        var catalog = Assert.IsType<IndexReader.ExactNameCatalog>(reader.BuildExactNameCatalog(token));
        Assert.False(catalog.TryQueryExactNames(JsonSerializer.SerializeToElement(new {query="Before"}),out _,token));
        Assert.False(catalog.TryQueryExactNames(JsonSerializer.SerializeToElement(new {query="Before",kind="Type"}),out _,token));
        Assert.True(catalog.TryQueryExactNames(JsonSerializer.SerializeToElement(new {query="Before",kind="Member"}),out _,token));
        var ambiguous = At(new {query = "Before"});
        Assert.Equal(new[] { "App.Before", "Other.Before" },
            ambiguous.GetProperty("matches").EnumerateArray().Select(m => m.GetProperty("name").GetString()));
        var limited = At(new {query = "Before", maxResults = 1});
        Assert.True(limited.GetProperty("truncated").GetBoolean());
        Assert.Equal("Member", Assert.Single(limited.GetProperty("matches").EnumerateArray()).GetProperty("kind").GetString());
        var unlocated = Assert.Single(At(new {query = "Before", kind = "Type"}).GetProperty("matches").EnumerateArray());
        Assert.Equal(JsonValueKind.Null, unlocated.GetProperty("path").ValueKind);
        Assert.Equal(JsonValueKind.Null, unlocated.GetProperty("line").ValueKind);
        Assert.Equal("src/App.cs:1", At(new {query = "Before", kind = "Member"}).GetString());
    }

    [Theory]
    [InlineData("Unicodeß😀")]
    [InlineData("Before")]
    public void PersistedLookupMatchesSqlWithUnicodeAndFallsBackForUnsupportedQueries(string name)
    {
        using var fixture = new StoreFixture();
        var token = TestContext.Current.CancellationToken;
        using var writer = fixture.Writer();
        writer.Commit(IndexStage.Create(fixture.Snapshot(1,name)), token);
        using var reader = fixture.Reader();
        var catalog = Assert.IsType<IndexReader.ExactNameCatalog>(reader.BuildExactNameCatalog(token));
        foreach (var request in new[] { JsonSerializer.SerializeToElement(new {query=name}),
            JsonSerializer.SerializeToElement(new {queries=new[] { "App."+name, name, name },kind="Member",maxResults=1}) })
        {
            Assert.True(catalog.TryQueryExactNames(request,out var result,token));
            Assert.Equal(reader.QueryGraph("lookup",request,fixture.Root,false,token).GetRawText(),result.GetRawText());
        }
        foreach (var json in new[] { "{}", "{\"query\":\"missing\"}", "{\"query\":\"readme.md\"}", "{\"query\":\"Before\",\"maxMilliseconds\":0}",
            "{\"query\":\"Before\",\"kind\":\"Type\"}", "{\"query\":\"Before\",\"query\":\"Before\"}", "{\"query\":\"Before\",\"unknown\":true}" })
            Assert.False(catalog.TryQueryExactNames(JsonElement.Parse(json),out _,token));
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        Assert.Throws<OperationCanceledException>(() => catalog.TryQueryExactNames(JsonElement.Parse("{}"),out _,stop.Token));
        Assert.Throws<OperationCanceledException>(() => reader.BuildExactNameCatalog(stop.Token));
    }

    [Fact]
    public void CatalogDefersDistinctPartialDeclarationLinesToSql()
    {
        const string code = "namespace App;\npartial class Before { }\npartial class Before { }";
        using var fixture = new StoreFixture(code:code);
        var token = TestContext.Current.CancellationToken;
        var snapshot = fixture.Snapshot(1,"Before");
        var occurrence = snapshot.Graph.SymbolOccurrences.Single();
        var declarations = new[] { code.IndexOf("partial",StringComparison.Ordinal), code.LastIndexOf("partial",StringComparison.Ordinal) }
            .Select(offset => fixture.CodeLocation with { RawSpan = new(offset,7) }).ToArray();
        using var writer = fixture.Writer();
        writer.Commit(IndexStage.Create(snapshot with { Graph = snapshot.Graph with
            { SymbolOccurrences = [occurrence with { Location = declarations[0], Declarations = declarations }] } }),token);
        using var reader = fixture.Reader();
        var input = JsonSerializer.SerializeToElement(new { query = "Before" });
        var catalog = Assert.IsType<IndexReader.ExactNameCatalog>(reader.BuildExactNameCatalog(token));
        Assert.False(catalog.TryQueryExactNames(input,out _,token));
        var matches = reader.QueryGraph("lookup",input,fixture.Root,false,token).GetProperty("at").GetProperty("matches");
        Assert.Equal(new[]{2,3}, matches.EnumerateArray().Select(r => r.GetProperty("line").GetInt32()));
    }

    [Theory]
    [InlineData("DROP TABLE graph_exact_catalog")]
    [InlineData("UPDATE graph_exact_catalog SET hash=zeroblob(32)")]
    [InlineData("UPDATE graph_exact_catalog SET hash=printf('%032d',1)")]
    [InlineData("UPDATE graph_exact_catalog SET payload='invalid blob data'")]
    [InlineData("UPDATE graph_locations SET start_line=2 WHERE logical_id IN (SELECT id FROM graph_symbols WHERE kind='Member')")]
    [InlineData("UPDATE graph_symbols SET full_name='After' WHERE kind='Member'")]
    [InlineData("INSERT INTO graph_locations SELECT * FROM graph_locations LIMIT 1")]
    [InlineData("DELETE FROM graph_symbols WHERE kind='Member'")]
    public void MissingCorruptOrInvalidatedCatalogFallsBackToSql(string change)
    {
        using var fixture = new StoreFixture();
        var token = TestContext.Current.CancellationToken;
        using var writer = fixture.Writer();
        writer.Commit(IndexStage.Create(fixture.Snapshot(1,"Before")), token);
        using (var pinned = fixture.Reader()) Assert.NotNull(pinned.BuildExactNameCatalog(token));
        using (var connection = IndexDatabase.Open(fixture.IndexPath,false)) IndexDatabase.Execute(connection,null,change);
        using var reader = fixture.Reader();
        Assert.Null(reader.BuildExactNameCatalog(token));
        var response = reader.QueryGraph("lookup",JsonSerializer.SerializeToElement(new { query="Before" }),fixture.Root,false,token);
        Assert.Equal(1,response.GetProperty("generation").GetInt64());
    }

    [Fact]
    public void SymbolPrefixesTreatSqlWildcardsLiterallyAndRetainSubstringMatches()
    {
        using var fixture = new StoreFixture();
        using var writer = fixture.Writer();
        writer.Commit(IndexStage.Create(fixture.Snapshot(1, "Pre_!%Value")));
        using var reader = fixture.Reader();
        var request = JsonSerializer.SerializeToElement(new { queries = new[] { "Pre_!%", "_!%", "alue", "%", "%absent", "_missing" }, maxResultsPerQuery = 1 });
        var results = reader.QueryGraph("find_symbols", request, fixture.Root, false).GetProperty("results");
        for (var i = 0; i < 4; i++)
            Assert.Equal(fixture.MemberId, Assert.Single(results[i].GetProperty("matches").EnumerateArray()).GetProperty("id").GetString());
        Assert.Empty(results[4].GetProperty("matches").EnumerateArray());
        Assert.Empty(results[5].GetProperty("matches").EnumerateArray());
    }

    [Fact]
    public void PhysicalRelationSitesKeepEveryVariantAndUnicodeSearchRanksQualifiedPrefixes()
    {
        using var fixture = new StoreFixture();
        var snapshot = fixture.Snapshot(1,"😀x");
        var graph = snapshot.Graph;
        var variant = graph.Variants.Single() with { Id=HarnessIdentity.VariantId(fixture.Workspace,fixture.ProjectId,"net9.0","Debug"),TargetFramework="net9.0" };
        var occurrence = graph.SymbolOccurrences.Single() with { VariantId=variant.Id,
            Id=HarnessIdentity.SymbolOccurrenceId(fixture.Workspace,fixture.MemberId,variant.Id) };
        var extra = new HarnessNode(HarnessIdentity.LogicalSymbolId(fixture.Workspace,fixture.ProjectId,"type","AApp.Some"),
            HarnessNodeKind.Type,"AApp.Some",fixture.ProjectId,null);
        var edge = graph.Edges.Single();
        using var writer = fixture.Writer();
        writer.Commit(IndexStage.Create(snapshot with { Graph = graph with { Nodes=[..graph.Nodes,extra],
            Variants=[..graph.Variants,variant],SymbolOccurrences=[..graph.SymbolOccurrences,occurrence],
            Edges=[edge,edge with { Id="second-variant",VariantId=variant.Id,TargetOccurrenceId=occurrence.Id }] } }));
        using var reader = fixture.Reader();
        var names = reader.QueryGraph("find_symbols",JsonSerializer.SerializeToElement(new { queries=new[] { "😀x","App" },maxResultsPerQuery=1 }),fixture.Root,false);
        foreach (var group in names.GetProperty("results").EnumerateArray())
            Assert.Equal(fixture.MemberId,group.GetProperty("matches")[0].GetProperty("id").GetString());
        Assert.True(names.GetProperty("results")[1].GetProperty("truncated").GetBoolean());
        var rel = reader.QueryGraph("relations",JsonSerializer.SerializeToElement(new
            { ids=new[]{fixture.MemberId},direction="incoming",includeCandidates=true,maxResults=1 }),fixture.Root,false);
        Assert.False(rel.GetProperty("results")[0].GetProperty("truncated").GetBoolean());
        var bindings = rel.GetProperty("results")[0].GetProperty("relations")[0].GetProperty("bindings");
        Assert.Equal(2,bindings.GetArrayLength());
        Assert.Contains(bindings.EnumerateArray(),binding => binding.GetProperty("variantId").GetString() == variant.Id);
        var physical = reader.QueryGraph("relations", JsonSerializer.SerializeToElement(new
            { ids = new[] { occurrence.Id }, direction = "incoming", includeCandidates = true }), fixture.Root, false);
        var selected = Assert.Single(physical.GetProperty("results")[0].GetProperty("relations").EnumerateArray());
        Assert.Equal(occurrence.Id, selected.GetProperty("targetOccurrenceId").GetString());
    }
    [Fact]
    public void GraphQueriesReadOnlySelectedLocationsAndPinCrossDocumentRelations()
    {
        using var fixture = new StoreFixture();
        using var writer = fixture.Writer();
        writer.Commit(IndexStage.Create(fixture.Snapshot(1,"Before")));
        using var reader = fixture.Reader();
        JsonElement Query(string operation,object request,bool trusted = false) =>
            reader.QueryGraph(operation,JsonSerializer.SerializeToElement(request),fixture.Root,trusted);
        var groups = Query("find_symbols",new { queries = new[] { "Bef", "設定" } }).GetProperty("results");
        Assert.Equal(fixture.MemberId,groups[0].GetProperty("matches")[0].GetProperty("id").GetString());
        Assert.Equal(fixture.SectionId,groups[1].GetProperty("matches")[0].GetProperty("id").GetString());
        var relations = Query("relations",new { ids = new[] { fixture.MemberId }, direction = "incoming", includeCandidates=true });
        var relation = Assert.Single(relations.GetProperty("results")[0].GetProperty("relations").EnumerateArray());
        Assert.Equal(fixture.SectionId,relation.GetProperty("sourceId").GetString());
        Assert.Equal(3,relation.GetProperty("startLine").GetInt32());
        foreach (var source in new[] { fixture.DocumentId, fixture.SectionId })
        {
            var outgoing = Query("relations", new { ids = new[] { source }, includeCandidates = true });
            var sameEdge = Assert.Single(outgoing.GetProperty("results")[0].GetProperty("relations").EnumerateArray());
            Assert.Equal(relation.GetRawText(), sameEdge.GetRawText());
        }
        var ids = new[] { fixture.SectionId };
        AssertCode("WORKSPACE_UNTRUSTED",() => Query("read_symbols",new { ids }));
        Assert.Equal(StoreFixture.Markdown,Query("read_symbols",new { ids },true).GetProperty("results")[0]
            .GetProperty("declarations")[0].GetProperty("text").GetString());
        Assert.Empty(Query("check_docs",new { }).GetProperty("brokenLinks").EnumerateArray());
        writer.Commit(IndexStage.Create(fixture.Snapshot(2,"After")));
        File.AppendAllText(fixture.CodePath,"// changed");
        Assert.Equal(1,Query("find_symbols",new { query="Before" }).GetProperty("generation").GetInt64());
        AssertCode("SOURCE_CHANGED_SINCE_SNAPSHOT",() => Query("read_symbols",new { ids=new[] { fixture.MemberId } },true));
    }
    [Fact]
    public void GeneratedReadMetadataPreservesTheStoredSnapshotContract()
    {
        using var fixture = new StoreFixture();
        var snapshot = fixture.Snapshot(1, "Before");
        var json = JsonSerializer.Serialize(snapshot, IndexStage.Json);
        Assert.Equal(json, JsonSerializer.Serialize(snapshot, IndexReadJsonContext.Default.IndexSnapshot));
        var restored = JsonSerializer.Deserialize(json, IndexReadJsonContext.Default.IndexSnapshot)!;
        IndexSnapshotValidator.Validate(restored);
        Assert.Equal(json, JsonSerializer.Serialize(restored, IndexStage.Json));
    }

    [Fact]
    public void Utf8RowsPreserveLargeEscapedAndNonAsciiValuesAcrossRowBoundaries()
    {
        using var fixture = new StoreFixture();
        var value = string.Concat(Enumerable.Repeat("設定😀\\\"二", 1200));
        var snapshot = fixture.Snapshot(1, "Before");
        snapshot = snapshot with { Graph = snapshot.Graph with
        {
            Nodes = snapshot.Graph.Nodes.Select(node => node.Id == fixture.MemberId ? node with { Name = value } : node).ToArray()
        } };
        using (var writer = fixture.Writer()) writer.Commit(IndexStage.Create(snapshot));
        using var reader = fixture.Reader();
        var saved = reader.Snapshot();
        Assert.Equal(value, Assert.Single(saved.Graph.Nodes, node => node.Id == fixture.MemberId).Name);
        Assert.Equal(JsonSerializer.Serialize(snapshot.Graph, HarnessGraphJsonContext.Default.HarnessGraphEnvelope),
            JsonSerializer.Serialize(saved.Graph, HarnessGraphJsonContext.Default.HarnessGraphEnvelope));
        Assert.Equal(fixture.MemberId, Assert.Single(reader.Search("Before")).NodeId);
    }

    [Theory]
    [InlineData("nodes", null)]
    [InlineData("nodes", "null")]
    [InlineData("nodes", "{}")]
    [InlineData("markdown", null)]
    [InlineData("generation", "null")]
    [InlineData("coverage", "99")]
    [InlineData("coverage", "\"partial\"")]
    [InlineData("diagnostics", "[]")]
    public void ProjectedHeaderPreservesRequiredFieldsAndEnumContract(string property, string? replacement)
    {
        using var fixture = new StoreFixture();
        var original = fixture.Snapshot(1, "Before").Graph with
        { Nodes = [], Variants = [], SymbolOccurrences = [], Edges = [], LegacyReferences = [] };
        var document = System.Text.Json.Nodes.JsonNode.Parse(JsonSerializer.Serialize(original, HarnessGraphJsonContext.Default.HarnessGraphEnvelope))!.AsObject();
        if (replacement is null) document.Remove(property);
        else document[property] = System.Text.Json.Nodes.JsonNode.Parse(replacement);
        var json = document.ToJsonString();
        var error = Record.Exception(() => HarnessGraphContract.Read(json));
        if (error is null)
            Assert.Equal(JsonSerializer.Serialize(HarnessGraphContract.Read(json), HarnessGraphJsonContext.Default.HarnessGraphEnvelope),
                JsonSerializer.Serialize(IndexGraphHeader.Read(json), HarnessGraphJsonContext.Default.HarnessGraphEnvelope));
        else Assert.Throws<JsonException>(() => IndexGraphHeader.Read(json));
    }

    [Theory]
    [InlineData("{}", false)]
    [InlineData("[42]", false)]
    [InlineData("null", false)]
    [InlineData("[42]", true)]
    public void ProjectedHeaderPreservesTypedChecksForDuplicateLegacyCollections(string value, bool last)
    {
        using var fixture = new StoreFixture();
        var original = fixture.Snapshot(1, "Before").Graph with
        { Nodes = [], Variants = [], SymbolOccurrences = [], Edges = [], LegacyReferences = [] };
        var json = JsonSerializer.Serialize(original, HarnessGraphJsonContext.Default.HarnessGraphEnvelope);
        const string empty = "\"nodes\": []";
        Assert.Contains(empty, json, StringComparison.Ordinal);
        var duplicate = "\"nodes\": " + value;
        json = json.Replace(empty, last ? empty + "," + duplicate : duplicate + "," + empty, StringComparison.Ordinal);
        var expected = Record.Exception(() => HarnessGraphContract.Read(json));
        if (expected is null)
            Assert.Equal(JsonSerializer.Serialize(HarnessGraphContract.Read(json), HarnessGraphJsonContext.Default.HarnessGraphEnvelope),
                JsonSerializer.Serialize(IndexGraphHeader.Read(json), HarnessGraphJsonContext.Default.HarnessGraphEnvelope));
        else Assert.Throws<JsonException>(() => IndexGraphHeader.Read(json));
    }

    [Fact]
    public void ValidatedLookupMapsReferenceOnlyTheFrozenPinnedSnapshot()
    {
        using var fixture = new StoreFixture();
        using var writer = fixture.Writer();
        writer.Commit(IndexStage.Create(fixture.Snapshot(1, "Before")));
        using var pinned = fixture.Reader();
        var saved = pinned.Snapshot();
        Assert.Same(saved.Graph.Nodes.Single(node => node.Id == fixture.MemberId), pinned.ValidatedNodes[fixture.MemberId]);
        foreach (var occurrence in saved.Graph.SymbolOccurrences)
        {
            Assert.Same(occurrence, pinned.ValidatedOccurrences[occurrence.Id]);
            Assert.Throws<NotSupportedException>(() => ((IList<HarnessLocation>)occurrence.Declarations!).Clear());
        }
        foreach (var file in saved.Files) Assert.Same(file, pinned.ValidatedFiles[file.SourceId]);
        Assert.Throws<NotSupportedException>(() => ((IDictionary<string, HarnessNode>)pinned.ValidatedNodes).Clear());
        writer.Commit(IndexStage.Create(fixture.Snapshot(2, "After")));
        using var current = fixture.Reader();
        Assert.Equal("Before", pinned.ValidatedNodes[fixture.MemberId].Name);
        _ = current.Snapshot();
        Assert.Equal("After", current.ValidatedNodes[fixture.MemberId].Name);
        Assert.Same(saved, pinned.Snapshot());
    }

    [Fact]
    public void PipelinedRowsRetainOrderAndRejectCorruptionInALaterBatch()
    {
        using var fixture = new StoreFixture();
        var snapshot = fixture.Snapshot(1, "Before");
        snapshot = snapshot with { Graph = snapshot.Graph with
        {
            Nodes = [.. snapshot.Graph.Nodes, .. Enumerable.Range(0, 4200).Select(i =>
                new HarnessNode("source-" + i, HarnessNodeKind.SourceFile, "Source " + i, snapshot.Graph.WorkspaceId, null))]
        } };
        using (var writer = fixture.Writer()) writer.Commit(IndexStage.Create(snapshot));
        using var pinned = fixture.Reader();
        Assert.Equal(snapshot.Graph.Nodes, pinned.Snapshot().Graph.Nodes);
        using (var connection = IndexDatabase.Open(fixture.IndexPath, readOnly: false))
            IndexDatabase.Execute(connection, null, "UPDATE nodes SET json='null' WHERE id='source-4199'");
        AssertCode("INDEX_INVALID_SNAPSHOT", () => { using var rejected = fixture.Reader(); _ = rejected.Snapshot(); });
        Assert.Equal(snapshot.Graph.Nodes, pinned.Snapshot().Graph.Nodes);
    }

    [Fact]
    public void Utf8RowsCannotJoinMalformedValuesIntoValidObjects()
    {
        using var fixture = new StoreFixture();
        var snapshot = fixture.Snapshot(1, "Before");
        using (var writer = fixture.Writer()) writer.Commit(IndexStage.Create(snapshot));
        var first = JsonSerializer.Serialize(snapshot.Graph.Nodes[0], IndexStage.Json);
        var second = JsonSerializer.Serialize(snapshot.Graph.Nodes[1], IndexStage.Json);
        // Combined these are two valid objects; neither database row is a valid JSON value.
        using (var connection = IndexDatabase.Open(fixture.IndexPath, readOnly: false))
        {
            IndexDatabase.Execute(connection, null, "UPDATE nodes SET json=$json WHERE id=$id",
                ("$json", first[..^1]), ("$id", snapshot.Graph.Nodes[0].Id));
            IndexDatabase.Execute(connection, null, "UPDATE nodes SET json=$json WHERE id=$id",
                ("$json", "\"ignored\":0}," + second), ("$id", snapshot.Graph.Nodes[1].Id));
        }
        Assert.Throws<JsonException>(() => { using var rejected = fixture.Reader(); _ = rejected.Snapshot(); });
    }

    [Theory]
    [InlineData(63)]
    [InlineData(64)]
    public void BatchedRowsPreservePerRowDepthAllowance(int depth)
    {
        using var fixture = new StoreFixture();
        var snapshot = fixture.Snapshot(1, "Before");
        using (var writer = fixture.Writer()) writer.Commit(IndexStage.Create(snapshot));
        var node = snapshot.Graph.Nodes.Single(node => node.Id == fixture.MemberId);
        var json = JsonSerializer.Serialize(node, IndexStage.Json);
        json = json[..^1] + ",\"ignored\":" + new string('[', depth) + "0" + new string(']', depth) + "}";
        var info = (System.Text.Json.Serialization.Metadata.JsonTypeInfo<HarnessNode>)IndexReadJsonContext.Default.GetTypeInfo(typeof(HarnessNode))!;
        using (var connection = IndexDatabase.Open(fixture.IndexPath, readOnly: false))
            IndexDatabase.Execute(connection, null, "UPDATE nodes SET json=$json WHERE id=$id", ("$json", json), ("$id", node.Id));
        if (depth == 63)
        {
            var expected = JsonSerializer.Deserialize(json, info);
            using var reader = fixture.Reader();
            Assert.Equal(expected, reader.Snapshot().Graph.Nodes.Single(node => node.Id == fixture.MemberId));
        }
        else
        {
            Assert.Throws<JsonException>(() => JsonSerializer.Deserialize(json, info));
            Assert.Throws<JsonException>(() => { using var rejected = fixture.Reader(); _ = rejected.Snapshot(); });
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SavedNullRowsAreRejectedBeforePublishingAReader(bool unrelated)
    {
        using var fixture = new StoreFixture();
        using var writer = fixture.Writer();
        var snapshot = fixture.Snapshot(1, "Before");
        const string unrelatedId = "unrelated-source";
        if (unrelated) snapshot = snapshot with { Graph = snapshot.Graph with
        {
            Nodes = [.. snapshot.Graph.Nodes, new HarnessNode(unrelatedId, HarnessNodeKind.SourceFile,
                "Unrelated", snapshot.Graph.WorkspaceId, null)]
        } };
        writer.Commit(IndexStage.Create(snapshot));
        using (var connection = IndexDatabase.Open(fixture.IndexPath, readOnly: false))
            IndexDatabase.Execute(connection, null, "UPDATE nodes SET json='null' WHERE id=$id", ("$id", unrelated ? unrelatedId : fixture.MemberId));
        AssertCode("INDEX_INVALID_SNAPSHOT", () => { using var rejected = fixture.Reader(); _ = rejected.Snapshot(); });
    }

    [Theory]
    [InlineData(4, "UTF-8")]
    [InlineData(4, "UTF-16le")]
    [InlineData(4, "UTF-16be")]
    public void LegacyFullEnvelopeAndCompactGenerationPreserveCompleteSnapshotsAndReaderPins(int schema, string encoding)
    {
        using var fixture = new StoreFixture();
        Directory.CreateDirectory(Path.GetDirectoryName(fixture.IndexPath)!);
        using (var connection = IndexDatabase.Open(fixture.IndexPath, readOnly: false))
        {
            Assert.Contains(encoding, new[] { "UTF-8", "UTF-16le", "UTF-16be" });
            IndexDatabase.Execute(connection, null, $"PRAGMA encoding='{encoding}';");
            IndexDatabase.Execute(connection, null, "PRAGMA journal_mode=WAL;");
            IndexDatabase.Create(connection, HarnessIdentity.WorkspaceId(fixture.Workspace), schema);
            Assert.Equal(encoding, (string?)IndexDatabase.Scalar(connection, null, "PRAGMA encoding;"));
        }
        using var writer = fixture.Writer();
        var before = Expected(fixture.Snapshot(1, "Before"));
        var beforeStage = IndexStage.Create(before);
        writer.Commit(beforeStage);
        using (var connection = IndexDatabase.Open(fixture.IndexPath, readOnly: false))
        {
            IndexDatabase.Execute(connection, null, "UPDATE generations SET graph_json=$json WHERE generation=1",
                ("$json", JsonSerializer.Serialize(before.Graph, HarnessGraphJsonContext.Default.HarnessGraphEnvelope)));
        }
        using var pinned = fixture.Reader();
        var beforeJson = JsonSerializer.Serialize(before, IndexStage.Json);
        Assert.Equal(beforeJson, JsonSerializer.Serialize(pinned.Snapshot(), IndexStage.Json));
        Assert.Equal(beforeStage.ManifestHash, pinned.ManifestHash);
        var beforeHits = pinned.Search("Before").ToArray();
        Assert.Equal(fixture.MemberId, Assert.Single(beforeHits).NodeId);

        var after = Expected(fixture.Snapshot(2, "After"));
        var afterStage = IndexStage.Create(after);
        writer.Commit(afterStage);
        using var current = fixture.Reader();
        Assert.Equal(JsonSerializer.Serialize(after, IndexStage.Json), JsonSerializer.Serialize(current.Snapshot(), IndexStage.Json));
        Assert.Equal(afterStage.ManifestHash, current.ManifestHash);
        Assert.Equal(beforeJson, JsonSerializer.Serialize(pinned.Snapshot(), IndexStage.Json));
        Assert.Equal(beforeStage.ManifestHash, pinned.ManifestHash);
        Assert.Equal(beforeHits, pinned.Search("Before").ToArray());
        Assert.Empty(pinned.Search("After"));
        Assert.Empty(current.Search("Before"));
        Assert.Equal(fixture.MemberId, Assert.Single(current.Search("After")).NodeId);
        using (var connection = IndexDatabase.Open(fixture.IndexPath, readOnly: true))
        {
            Assert.Equal(schema, Convert.ToInt32(IndexDatabase.Scalar(connection, null, "PRAGMA user_version")));
            using var legacy = JsonDocument.Parse((string)IndexDatabase.Scalar(connection, null, "SELECT graph_json FROM generations WHERE generation=1")!);
            using var compact = JsonDocument.Parse((string)IndexDatabase.Scalar(connection, null, "SELECT graph_json FROM generations WHERE generation=2")!);
            foreach (var name in new[] { "variants", "nodes", "symbolOccurrences", "edges", "legacyReferences" })
            {
                Assert.True(legacy.RootElement.GetProperty(name).GetArrayLength() > 0);
                Assert.Equal(JsonValueKind.Array, compact.RootElement.GetProperty(name).ValueKind);
                Assert.Equal(0, compact.RootElement.GetProperty(name).GetArrayLength());
            }
        }

        static IndexSnapshot Expected(IndexSnapshot snapshot) => snapshot with
        {
            SearchText = snapshot.SearchText.OrderBy(text => text.NodeId, StringComparer.Ordinal).ToArray(),
            GeneratedBodies = snapshot.StoredGeneratedBodies,
            PackageBodies = snapshot.StoredPackageBodies
        };
    }

    [Fact]
    public void HttpGetDeclarationRoundTripsThroughSqliteWithLiteralProvenanceAndLegacyNull()
    {
        using var fixture = new StoreFixture(code: HttpGetCode);
        var snapshot = HttpGetSnapshot(fixture);
        var attribute = snapshot.Graph.Edges[0];
        var saved = attribute.HttpGetDeclaration!;
        var emptyStart = HttpGetCode.IndexOf("HttpGet(\"\")", StringComparison.Ordinal);
        var omittedStart = HttpGetCode.LastIndexOf("HttpGet", StringComparison.Ordinal);
        var empty = new HarnessHttpGetDeclaration(HarnessHttpGetDeclarationState.Saved, "",
            new(HttpGetCode.IndexOf("\"\"", StringComparison.Ordinal), 2));
        var omitted = new HarnessHttpGetDeclaration(HarnessHttpGetDeclarationState.Omitted, OmissionReason: "no-template");
        snapshot = snapshot with { Graph = snapshot.Graph with { Edges =
        [
            attribute with { Id = "http-get-saved" },
            attribute with { Id = "http-get-empty", Evidence = attribute.Evidence! with { RawSpan = new(emptyStart, 7) }, HttpGetDeclaration = empty },
            attribute with { Id = "http-get-omitted", Evidence = attribute.Evidence! with { RawSpan = new(omittedStart, 7) }, HttpGetDeclaration = omitted },
            attribute with { Id = "legacy-attribute", HttpGetDeclaration = null }
        ] } };
        using (var writer = fixture.Writer()) writer.Commit(IndexStage.Create(snapshot));
        using var reader = fixture.Reader();
        var edges = reader.Snapshot().Graph.Edges.ToDictionary(edge => edge.Id, StringComparer.Ordinal);
        Assert.Equal(saved, edges["http-get-saved"].HttpGetDeclaration);
        Assert.Equal(" /café/{id} ", edges["http-get-saved"].HttpGetDeclaration!.Template);
        Assert.Equal(empty, edges["http-get-empty"].HttpGetDeclaration);
        Assert.Equal(omitted, edges["http-get-omitted"].HttpGetDeclaration);
        Assert.Null(edges["legacy-attribute"].HttpGetDeclaration);
        Assert.All(edges.Values, edge =>
        {
            Assert.Equal(attribute.SourceNodeId, edge.SourceNodeId);
            Assert.Equal(attribute.SourceOccurrenceId, edge.SourceOccurrenceId);
            Assert.Equal(attribute.TargetNodeId, edge.TargetNodeId);
            Assert.Null(edge.TargetOccurrenceId);
            Assert.Equal(attribute.VariantId, edge.VariantId);
            Assert.Equal(attribute.Evidence!.ContentHash, edge.Evidence!.ContentHash);
        });
        var occurrence = Assert.Single(reader.Snapshot().Graph.SymbolOccurrences);
        var literal = saved.TemplateSpan!.Value;
        Assert.True(literal.Start > occurrence.Location!.RawSpan!.Value.End);
        Assert.Contains(occurrence.Declarations!, location => location.SourceId == attribute.Evidence!.SourceId
            && location.RawSpan is { } range && range.Start <= attribute.Evidence.RawSpan!.Value.Start
            && range.End >= literal.End);
    }

    [Fact]
    public void SnapshotValidationRejectsPartialUnsafeOrForeignHttpGetDeclarationMetadata()
    {
        using var fixture = new StoreFixture(code: HttpGetCode);
        var snapshot = HttpGetSnapshot(fixture);
        var attribute = snapshot.Graph.Edges[0];
        var saved = attribute.HttpGetDeclaration!;
        foreach (var declaration in new[]
        {
            saved with { Template = null },
            saved with { TemplateSpan = null },
            saved with { OmissionReason = "no-template" },
            saved with { Template = "unsafe\ntext" },
            saved with { Template = "\uD800" },
            saved with { Template = new string('x', HarnessHttpGetDeclaration.MaximumTemplateUtf16 + 1) },
            saved with { TemplateSpan = new(saved.TemplateSpan!.Value.Start, 0) },
            saved with { TemplateSpan = new(attribute.Evidence!.RawSpan!.Value.Start, 1) },
            saved with { TemplateSpan = new(HttpGetCode.Length - 2, 1) },
            saved with { TemplateSpan = new(HttpGetCode.Length, 1) },
            saved with { TemplateSpan = new(saved.TemplateSpan!.Value.Start, HarnessHttpGetDeclaration.MaximumLiteralSpanUtf16 + 1) },
            saved with { State = (HarnessHttpGetDeclarationState)123 },
            new(HarnessHttpGetDeclarationState.Omitted, Template: "partial", OmissionReason: "nonliteral-template"),
            new(HarnessHttpGetDeclarationState.Omitted, TemplateSpan: new(0, 1), OmissionReason: "semantic-unavailable"),
            new(HarnessHttpGetDeclarationState.Omitted),
            new(HarnessHttpGetDeclarationState.Omitted, OmissionReason: "unknown-reason")
        }) Reject(attribute with { HttpGetDeclaration = declaration });
        var foreign = snapshot.Graph.Nodes.Single(node => node.Kind == HarnessNodeKind.Document).Location!;
        foreach (var edge in new[]
        {
            attribute with { Kind = "calls" },
            attribute with { Certainty = HarnessCertainty.Candidate },
            attribute with { Producer = "roslyn-operation" },
            attribute with { SourceOccurrenceId = null },
            attribute with { TargetNodeId = fixture.MemberId },
            attribute with { Evidence = null },
            attribute with { Evidence = attribute.Evidence! with { RawSpan = null } },
            attribute with { Evidence = attribute.Evidence! with { RawSpan = new(0, 0) } },
            attribute with { Evidence = attribute.Evidence! with { ContentHash = null } },
            attribute with { Evidence = attribute.Evidence! with { SourceVersion = "other-version" } },
            attribute with { Evidence = foreign with { RawSpan = new(0, 1) },
                HttpGetDeclaration = saved with { TemplateSpan = new(2, 1) } }
        }) Reject(edge);
        var maximum = saved with { Template = new string('x', HarnessHttpGetDeclaration.MaximumTemplateUtf16) };
        var atLimit = Enumerable.Range(0, HarnessHttpGetDeclaration.MaximumSnapshotTemplateUtf16 / maximum.Template!.Length)
            .Select(i => attribute with { Id = "http-get-" + i, HttpGetDeclaration = maximum }).ToArray();
        IndexSnapshotValidator.Validate(snapshot with { Graph = snapshot.Graph with { Edges = atLimit } });
        AssertCode("INDEX_INVALID_SNAPSHOT", () => IndexSnapshotValidator.Validate(snapshot with { Graph = snapshot.Graph with
        { Edges = atLimit.Append(attribute with { Id = "http-get-over-budget", HttpGetDeclaration = saved with { Template = "x" } }).ToArray() } }));
        Assert.False(File.Exists(fixture.IndexPath));

        void Reject(HarnessEdge edge) => AssertCode("INDEX_INVALID_SNAPSHOT",
            () => IndexSnapshotValidator.Validate(snapshot with { Graph = snapshot.Graph with { Edges = [edge] } }));
    }

    [Fact]
    public void ExtensionBindingMetadataRoundTripsThroughSqliteWithoutRequiringItOnLegacyCalls()
    {
        using var fixture = new StoreFixture();
        var snapshot = fixture.Snapshot(1, "Before");
        var saved = new HarnessExtensionBinding(HarnessExtensionBindingState.Saved,
            "global::Demo.Receivér", "global::Demo.Extensions.Project<global::System.String>(global::Demo.Receivér)");
        var omitted = new HarnessExtensionBinding(HarnessExtensionBindingState.Omitted, OmissionReason: "metadata-budget");
        var call = ExtensionCall(fixture, snapshot, saved);
        snapshot = snapshot with { Graph = snapshot.Graph with { Edges =
        [
            call with { Id = "extension-saved" },
            call with { Id = "extension-omitted", ExtensionBinding = omitted },
            call with { Id = "legacy-call", ExtensionBinding = null }
        ] } };
        using (var writer = fixture.Writer()) writer.Commit(IndexStage.Create(snapshot));
        using var reader = fixture.Reader();
        var edges = reader.Snapshot().Graph.Edges.ToDictionary(edge => edge.Id, StringComparer.Ordinal);
        Assert.Equal(saved, edges["extension-saved"].ExtensionBinding);
        Assert.Equal(omitted, edges["extension-omitted"].ExtensionBinding);
        Assert.Null(edges["legacy-call"].ExtensionBinding);
        Assert.All(edges.Values, edge =>
        {
            Assert.Equal(call.SourceOccurrenceId, edge.SourceOccurrenceId);
            Assert.Equal(call.TargetOccurrenceId, edge.TargetOccurrenceId);
            Assert.Equal(call.Evidence, edge.Evidence);
        });
    }

    [Fact]
    public void SnapshotValidationRejectsPartialUnsafeOrUnboundExtensionBindingMetadata()
    {
        using var fixture = new StoreFixture();
        var snapshot = fixture.Snapshot(1, "Before");
        var saved = new HarnessExtensionBinding(HarnessExtensionBindingState.Saved, "Receiver", "Extensions.Project<Argument>(Receiver)");
        var call = ExtensionCall(fixture, snapshot, saved);
        var invalidBindings = new[]
        {
            saved with { ReceiverTypeDisplay = null },
            saved with { ConstructedMethodDisplay = null },
            saved with { OmissionReason = "metadata-budget" },
            saved with { ReceiverTypeDisplay = new string('x', HarnessExtensionBinding.MaximumReceiverDisplayUtf16 + 1) },
            saved with { ConstructedMethodDisplay = new string('x', HarnessExtensionBinding.MaximumMethodDisplayUtf16 + 1) },
            saved with { ReceiverTypeDisplay = "Receiver\nforged-output" },
            saved with { ConstructedMethodDisplay = "Method\0forged-output" },
            saved with { ReceiverTypeDisplay = "\uD800" },
            saved with { State = (HarnessExtensionBindingState)123 },
            new(HarnessExtensionBindingState.Omitted, ReceiverTypeDisplay: "partial", OmissionReason: "unsupported-type"),
            new(HarnessExtensionBindingState.Omitted),
            new(HarnessExtensionBindingState.Omitted, OmissionReason: "unknown-reason")
        };
        foreach (var binding in invalidBindings)
            Reject(call with { ExtensionBinding = binding });
        foreach (var edge in new[]
        {
            call with { Kind = "references_member" },
            call with { Certainty = HarnessCertainty.Candidate },
            call with { Producer = "other-producer" },
            call with { SourceOccurrenceId = null },
            call with { TargetOccurrenceId = null },
            call with { Evidence = null },
            call with { Evidence = call.Evidence! with { RawSpan = null } },
            call with { Evidence = call.Evidence! with { ContentHash = null } }
        }) Reject(edge);
        Assert.False(File.Exists(fixture.IndexPath));

        void Reject(HarnessEdge edge) => AssertCode("INDEX_INVALID_SNAPSHOT",
            () => IndexSnapshotValidator.Validate(snapshot with { Graph = snapshot.Graph with { Edges = [edge] } }));
    }

    [Fact]
    public void HeaderProjectionStillRejectsIncompleteStoredGraphCollections()
    {
        using var fixture = new StoreFixture();
        using (var writer = fixture.Writer()) writer.Commit(IndexStage.Create(fixture.Snapshot(1, "Before")));
        using (var connection = IndexDatabase.Open(fixture.IndexPath, readOnly: false))
            IndexDatabase.Execute(connection, null, "UPDATE generations SET graph_json=json_set(graph_json,'$.nodes',NULL)");
        Assert.Throws<System.Text.Json.JsonException>(() => { using var reader = fixture.Reader(); });
    }

    [Fact]
    public void FilesystemRootWorkspaceCommitsAnOwnedInput()
    {
        using var fixture = new StoreFixture();
        var root = Path.GetPathRoot(fixture.Root)!;
        var relative = Path.GetRelativePath(root, fixture.CodePath).Replace('\\', '/');
        var bytes = File.ReadAllBytes(fixture.CodePath);
        var workspace = HarnessIdentity.WorkspaceId(fixture.Workspace);
        var graph = new HarnessGraphEnvelope(HarnessGraphContract.Format, HarnessGraphContract.SchemaVersion,
            HarnessGraphContract.IdentityVersion, workspace, "root-workspace", 1, HarnessCoverage.Partial,
            [], [new(workspace, HarnessNodeKind.Workspace, "Workspace", null, null)], [], [], [], null);
        var snapshot = new IndexSnapshot(graph, [new("owned-input", relative, "code",
            Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(), bytes.Length, StoreFixture.Code.Length)], [], [], []);
        using (var writer = IndexWriter.Open(root, fixture.IndexPath, fixture.Workspace, isTrusted: true))
            writer.Commit(IndexStage.Create(snapshot));
        using var reader = fixture.Reader();
        Assert.Equal(relative, Assert.Single(reader.Snapshot().Files).RelativePath);
    }

    [Theory]
    [InlineData("search")]
    [InlineData("catalog")]
    [InlineData("project-proof")]
    public void IndependentTextBudgetsAcceptTheirBoundaryAndRejectOverflow(string kind)
    {
        using var fixture = new StoreFixture();
        var original = fixture.Snapshot(1, "Before");
        var maximum = kind switch
        {
            "search" => IndexSnapshotValidator.MaximumSearchTextUtf16,
            "catalog" => IndexSnapshotValidator.MaximumReuseCatalogUtf16,
            _ => IndexSnapshotValidator.MaximumProjectProofUtf16
        };
        foreach (var delta in new[] { -1, 0, 1 })
        {
            var snapshot = original;
            var length = maximum + delta;
            if (kind == "search")
            {
                var nodes = new List<HarnessNode>();
                var rows = new List<IndexSearchText>();
                while (length > 0)
                {
                    var id = HarnessIdentity.LogicalSymbolId(fixture.Workspace, fixture.ProjectId, "method", "M:App.Budget" + rows.Count);
                    nodes.Add(new(id, HarnessNodeKind.Member, "Budget", fixture.ProjectId, null));
                    var size = Math.Min(length, IndexSnapshotValidator.MaximumSearchFieldUtf16);
                    rows.Add(new(id, "", "", "", new string('x', size), ""));
                    length -= size;
                }
                snapshot = snapshot with { Graph = snapshot.Graph with { Nodes = [.. snapshot.Graph.Nodes, .. nodes] }, SearchText = rows };
            }
            else
            {
                var catalog = new List<IndexReuseSymbol>();
                if (kind == "catalog")
                {
                    while (length > 0)
                    {
                        var size = Math.Min(length - 1, IndexSnapshotValidator.MaximumSearchFieldUtf16 - 1);
                        if (length <= IndexSnapshotValidator.MaximumSearchFieldUtf16 + 1)
                            size = length - 1;
                        catalog.Add(new(fixture.MemberId, new string('x', size), "x", null, null, null, null, null));
                        length -= size + 1;
                    }
                }
                var reuse = new IndexReuseProof("test-owner/1", new string('a', 64), new string('b', 64),
                    new string('c', 64), new string('d', 64), "unused-sdk-path", catalog);
                if (kind == "project-proof")
                {
                    using var document = JsonDocument.Parse("{\"p\":\"" + new string('x', length - 8) + "\"}");
                    reuse = reuse with { Projects = new("test-projects/1", new string('e', 64),
                        [new("project-key", snapshot.Graph.Variants[0].Id, fixture.ProjectId,
                            [fixture.CodeLocation.SourceId], [], document.RootElement.Clone())]) };
                }
                snapshot = snapshot with { Files = snapshot.Files.Select((file, i) => i == 0
                    ? file with { Kind = "source", Reuse = reuse } : file).ToArray() };
            }
            if (delta > 0)
                AssertCode("INDEX_INVALID_SNAPSHOT", () => IndexSnapshotValidator.Validate(snapshot));
            else
                IndexSnapshotValidator.Validate(snapshot);
        }
    }

    [Fact]
    public void FrozenStagingSurvivesProducerMutationReopenAndBackupWithDurableEvidence()
    {
        using var fixture = new StoreFixture();
        var snapshot = fixture.Snapshot(1, "Before");
        snapshot = snapshot with { Files = snapshot.Files.Select((file, i) => i == 0
            ? file with { Kind = "source" } : file).ToArray() };
        var inputManifestHash = IndexStage.Create(snapshot).ManifestHash;
        var reuseCatalog = new[] { new IndexReuseSymbol(fixture.MemberId, "App.Service.Before", "Before",
            "M:App.Service.Before", "src/App.csproj", null, snapshot.Graph.Variants[0].Id, fixture.CodeLocation.SourceId) };
        var reuse = new IndexReuseProof("test-owner/1", new string('a', 64), new string('b', 64),
            new string('c', 64), new string('d', 64), "unused-sdk-path", reuseCatalog)
        {
            Projects = new("test-projects/1", new string('e', 64),
                [new("project-key", snapshot.Graph.Variants[0].Id, fixture.ProjectId,
                    [fixture.CodeLocation.SourceId], [], JsonSerializer.SerializeToElement(new { retained = "exact data" }))])
        };
        snapshot = snapshot with { Files = snapshot.Files.Select((file, i) => i == 0
            ? file with { Reuse = reuse } : file).ToArray() };
        var mutableNodes = snapshot.Graph.Nodes.ToArray();
        var mutableSections = snapshot.Documents[0].Sections.ToArray();
        var mutableSearch = snapshot.SearchText.ToArray();
        snapshot = snapshot with
        {
            Graph = snapshot.Graph with { Nodes = mutableNodes },
            Documents = [snapshot.Documents[0] with { Sections = mutableSections }],
            SearchText = mutableSearch
        };
        var stage = IndexStage.Create(snapshot);
        Assert.Equal(inputManifestHash, stage.ManifestHash); // Optional optimization metadata does not change schema-1 input hashes.
        reuseCatalog[0] = reuseCatalog[0] with { FullName = "mutated-after-staging" };
        mutableNodes[0] = mutableNodes[0] with { Name = "mutated-after-staging" };
        mutableSections[0] = mutableSections[0] with { Token = "mutated-token" };
        mutableSearch[0] = mutableSearch[0] with { Name = "mutated-search" };
        using (var writer = fixture.Writer())
        {
            writer.Commit(stage);
            writer.BackupTo(fixture.BackupPath, isTrusted: true);
        }

        // Reopening has no dependency on the producer's objects or an in-memory identity cache.
        using var reader = fixture.Reader();
        var saved = reader.Snapshot();
        ReadOnly(saved.Graph.Variants); ReadOnly(saved.Graph.Nodes); ReadOnly(saved.Graph.SymbolOccurrences);
        ReadOnly(saved.Graph.SymbolOccurrences[0].Declarations!); ReadOnly(saved.Graph.Edges);
        ReadOnly(saved.Graph.LegacyReferences); ReadOnly(saved.Graph.Diagnostics!);
        ReadOnly(saved.Files); ReadOnly(saved.Documents); ReadOnly(saved.Documents[0].Sections);
        ReadOnly(saved.Aliases); ReadOnly(saved.SearchText); ReadOnly(saved.StoredGeneratedBodies); ReadOnly(saved.StoredPackageBodies);
        var savedReuse = Assert.Single(saved.Files, f => f.Reuse is not null).Reuse!;
        ReadOnly(savedReuse.Catalog); ReadOnly(savedReuse.Projects!.Variants);
        var savedProject = Assert.Single(savedReuse.Projects.Variants);
        ReadOnly(savedProject.SourceIds); ReadOnly(savedProject.References);
        Assert.Equal(reuse.Projects.Variants[0].Data.GetRawText(), savedProject.Data.GetRawText());
        Assert.Equal(HarnessIdentity.WorkspaceId(fixture.Workspace), saved.Graph.WorkspaceId);
        Assert.Equal(stage.ManifestHash, reader.ManifestHash);
        Assert.Equal("App.Service.Before", Assert.Single(Assert.Single(saved.Files, f => f.Reuse is not null).Reuse!.Catalog).FullName);
        Assert.Equal("Workspace", Assert.Single(saved.Graph.Nodes, n => n.Kind == HarnessNodeKind.Workspace).Name);
        var document = Assert.Single(saved.Documents);
        Assert.Equal(fixture.Document, document.DocumentUuid);
        Assert.Equal("persisted:intro", Assert.Single(document.Sections).Token);
        Assert.Contains(saved.Graph.Nodes, n => n.Id == fixture.SectionId);
        Assert.Equal(snapshot.Aliases[0], Assert.Single(saved.Aliases));
        var mention = Assert.Single(saved.Graph.Nodes, n => n.Kind == HarnessNodeKind.SymbolMention);
        var evidence = Assert.Single(saved.Graph.Edges);
        Assert.Equal(mention.Id, evidence.SourceNodeId);
        Assert.Equal(fixture.MemberId, evidence.TargetNodeId);
        Assert.Equal(HarnessCertainty.Candidate, evidence.Certainty);
        Assert.Equal(snapshot.Graph.Edges[0].Evidence, evidence.Evidence);
        Assert.Equal("explicit-metadata", evidence.Origin);
        Assert.Equal(fixture.MemberId, Assert.Single(reader.Search("Before")).NodeId);
        Assert.Empty(reader.Search("mutated-search"));
        using var backup = IndexReader.Open(fixture.BackupPath, fixture.Workspace);
        Assert.Equal(saved.Graph.SnapshotId, backup.Snapshot().Graph.SnapshotId);
        Assert.Equal(stage.ManifestHash, backup.ManifestHash);
        Assert.Equal(fixture.SectionId, Assert.Single(backup.Search("設定")).NodeId);

        static void ReadOnly<T>(IReadOnlyList<T> collection)
        {
            var mutable = Assert.IsAssignableFrom<IList<T>>(collection);
            Assert.True(mutable.IsReadOnly);
            Assert.Throws<NotSupportedException>(mutable.Clear);
        }
    }

    [Fact]
    public void AnOpenReaderKeepsOneGenerationWhileNewReadersObserveCommittedRowsAndFts()
    {
        using var fixture = new StoreFixture();
        using var writer = fixture.Writer();
        writer.Commit(IndexStage.Create(fixture.Snapshot(1, "Before")));
        using var oldReader = fixture.Reader();
        Assert.Equal(1, oldReader.Snapshot().Graph.Generation);
        writer.Commit(IndexStage.Create(fixture.Snapshot(2, "After")));

        Assert.Equal(1, oldReader.Snapshot().Graph.Generation);
        Assert.Equal(fixture.MemberId, Assert.Single(oldReader.Search("Before")).NodeId);
        Assert.Empty(oldReader.Search("After"));
        using var current = fixture.Reader();
        var saved = current.Snapshot();
        Assert.Equal(2, saved.Graph.Generation);
        Assert.Equal("snapshot-2", saved.Graph.SnapshotId);
        Assert.Equal("After", Assert.Single(saved.Graph.Nodes, n => n.Id == fixture.MemberId).Name);
        Assert.Equal(fixture.MemberId, Assert.Single(current.Search("After")).NodeId);
        Assert.Empty(current.Search("Before"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RetainedSessionRevalidatesSameIdSqlChangesAndRecoversWithoutReturningStaleData(bool physicalProof)
    {
        using var fixture = new StoreFixture();
        using var writer = fixture.Writer();
        writer.Commit(IndexStage.Create(fixture.Snapshot(1, "Before")));
        using var session = new IndexReadSession(fixture.IndexPath, fixture.Workspace, (_, _) => physicalProof);
        IndexSnapshot original;
        using (var first = session.Acquire()) original = first.Snapshot();
        using (var unchanged = session.Acquire())
        {
            if (physicalProof) Assert.Same(original, unchanged.Snapshot());
            else Assert.NotSame(original, unchanged.Snapshot());
        }

        var changedJson = RewriteSavedMember(fixture, original, "Mutated");
        using (var changed = session.Acquire())
        {
            var snapshot = changed.Snapshot();
            Assert.NotSame(original, snapshot);
            Assert.Equal(original.Graph.SnapshotId, snapshot.Graph.SnapshotId);
            Assert.Equal(original.Graph.Generation, snapshot.Graph.Generation);
            Assert.Equal("Mutated", snapshot.Graph.Nodes.Single(node => node.Id == fixture.MemberId).Name);
            Assert.Equal(fixture.MemberId, Assert.Single(changed.Search("Mutated")).NodeId);
            Assert.Empty(changed.Search("Before"));
        }
        using (var external = IndexDatabase.Open(fixture.IndexPath, readOnly: false))
            IndexDatabase.Execute(external, null, "UPDATE nodes SET json='null' WHERE generation=1 AND id=$id", ("$id", fixture.MemberId));
        AssertCode("INDEX_INVALID_SNAPSHOT", () => { using var rejected = session.Acquire(); });
        using (var external = IndexDatabase.Open(fixture.IndexPath, readOnly: false))
            IndexDatabase.Execute(external, null, "UPDATE nodes SET json=$json WHERE generation=1 AND id=$id",
                ("$json", changedJson), ("$id", fixture.MemberId));
        using var recovered = session.Acquire();
        Assert.Equal("Mutated", recovered.Snapshot().Graph.Nodes.Single(node => node.Id == fixture.MemberId).Name);
        Assert.Equal(fixture.MemberId, Assert.Single(recovered.Search("Mutated")).NodeId);
        Assert.Equal("Before", original.Graph.Nodes.Single(node => node.Id == fixture.MemberId).Name);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RetainedSessionPinsAgainWhenAWriterCommitsBetweenProbeAndPin(bool sameGeneration)
    {
        using var fixture = new StoreFixture();
        using var writer = fixture.Writer();
        writer.Commit(IndexStage.Create(fixture.Snapshot(1, "Before")));
        var commitAtPin = false;
        var committed = false;
        using var session = new IndexReadSession(fixture.IndexPath, fixture.Workspace, (_, _) => true)
        {
            BeforePin = () =>
            {
                if (!commitAtPin) return;
                commitAtPin = false;
                if (sameGeneration) RewriteSavedMember(fixture, fixture.Snapshot(1, "Before"), "After");
                else writer.Commit(IndexStage.Create(fixture.Snapshot(2, "After")));
                committed = true;
            }
        };
        using (var initial = session.Acquire()) Assert.Equal(1, initial.Snapshot().Graph.Generation);
        commitAtPin = true;
        using var current = session.Acquire();
        Assert.True(committed);
        Assert.Equal(sameGeneration ? 1 : 2, current.Snapshot().Graph.Generation);
        Assert.Equal("After", current.Snapshot().Graph.Nodes.Single(node => node.Id == fixture.MemberId).Name);
        Assert.Equal(fixture.MemberId, Assert.Single(current.Search("After")).NodeId);
        Assert.Empty(current.Search("Before"));
    }

    [Fact]
    public void RetainedSessionKeepsGraphAndFtsOnTheLeaseGenerationAcrossAConcurrentCommit()
    {
        using var fixture = new StoreFixture();
        using var writer = fixture.Writer();
        writer.Commit(IndexStage.Create(fixture.Snapshot(1, "Before")));
        using var session = new IndexReadSession(fixture.IndexPath, fixture.Workspace);
        IndexSnapshot warm;
        using (var initial = session.Acquire()) warm = initial.Snapshot();
        using (var pinned = session.Acquire())
        {
            var pinnedSnapshot = pinned.Snapshot();
            // Reference equality identifies actual validated reuse. Windows support alone does not
            // guarantee native proof; a freshly validated snapshot is a legitimate fallback.
            var reusedValidatedSnapshot = ReferenceEquals(warm, pinnedSnapshot);
            Assert.True(!reusedValidatedSnapshot || IndexPhysicalIdentity.Supported);
            Assert.Equal(warm.Graph.SnapshotId, pinnedSnapshot.Graph.SnapshotId);
            Assert.Equal(warm.Graph.Generation, pinnedSnapshot.Graph.Generation);
            writer.Commit(IndexStage.Create(fixture.Snapshot(2, "After")));
            Assert.Equal(1, pinned.Snapshot().Graph.Generation);
            Assert.Equal("Before", pinned.Snapshot().Graph.Nodes.Single(node => node.Id == fixture.MemberId).Name);
            Assert.Equal(fixture.MemberId, Assert.Single(pinned.Search("Before")).NodeId);
            Assert.Empty(pinned.Search("After"));
        }
        using var current = session.Acquire();
        Assert.Equal(2, current.Snapshot().Graph.Generation);
        Assert.Equal(fixture.MemberId, Assert.Single(current.Search("After")).NodeId);
        Assert.Empty(current.Search("Before"));
    }

    [Fact]
    public void PublisherTruncatesUnusedWalAndPreservesPinnedReaders()
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = new StoreFixture();
        var wal = fixture.IndexPath + "-wal";
        using (var first = fixture.Writer()) first.Commit(IndexStage.Create(fixture.Snapshot(1, "Before")), token);
        Assert.Equal(0, new FileInfo(wal).Length);
        using (var pinned = IndexReader.Open(fixture.IndexPath, fixture.Workspace, token))
        {
            using (var second = fixture.Writer()) second.Commit(IndexStage.Create(fixture.Snapshot(2, "After")), token);
            Assert.True(new FileInfo(wal).Length > 0);
            Assert.Equal(1, pinned.ReadSummary().Generation);
            using var current = IndexReader.Open(fixture.IndexPath, fixture.Workspace, token);
            Assert.Equal(2, current.ReadSummary().Generation);
        }
        using (var third = fixture.Writer()) third.Commit(IndexStage.Create(fixture.Snapshot(3, "Latest")), token);
        Assert.Equal(0, new FileInfo(wal).Length);
        using var latest = IndexReader.Open(fixture.IndexPath, fixture.Workspace, token);
        Assert.Equal(3, latest.ReadSummary().Generation);
    }

    [Fact]
    public void AnIdleRetainedSessionDoesNotBlockWalCheckpointing()
    {
        using var fixture = new StoreFixture();
        using var writer = fixture.Writer();
        writer.Commit(IndexStage.Create(fixture.Snapshot(1, "Before")));
        using var session = new IndexReadSession(fixture.IndexPath, fixture.Workspace, (_, _) => true);
        using (var lease = session.Acquire()) Assert.Equal(1, lease.Snapshot().Graph.Generation);
        writer.Commit(IndexStage.Create(fixture.Snapshot(2, "After")));
        using (var checkpoint = IndexDatabase.Open(fixture.IndexPath, readOnly: false))
        {
            IndexDatabase.Execute(checkpoint, null, "PRAGMA busy_timeout=0;");
            using var command = IndexDatabase.Command(checkpoint, null, "PRAGMA wal_checkpoint(TRUNCATE);");
            using var result = command.ExecuteReader();
            Assert.True(result.Read());
            Assert.Equal(0, result.GetInt64(0));
            Assert.Equal(result.GetInt64(1), result.GetInt64(2));
        }
        using var current = session.Acquire();
        Assert.Equal(2, current.Snapshot().Graph.Generation);
        Assert.Equal(fixture.MemberId, Assert.Single(current.Search("After")).NodeId);
    }

    [Fact]
    public void EqualSizeAndTimestampDoNotProveNativeIdentityOrPermitStalePathFallback()
    {
        using var original = new StoreFixture();
        using var replacement = new StoreFixture(original.Workspace, original.Document);
        using (var writer = original.Writer()) writer.Commit(IndexStage.Create(original.Snapshot(1, "Before")));
        using (var writer = replacement.Writer()) writer.Commit(IndexStage.Create(replacement.Snapshot(1, "Beforz")));
        foreach (var path in new[] { original.IndexPath, replacement.IndexPath })
        {
            using var connection = IndexDatabase.Open(path, readOnly: false);
            IndexDatabase.Execute(connection, null, "PRAGMA wal_checkpoint(TRUNCATE);");
        }
        var stamp = new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(original.IndexPath, stamp);
        File.SetLastWriteTimeUtc(replacement.IndexPath, stamp);
        Assert.Equal(new FileInfo(original.IndexPath).Length, new FileInfo(replacement.IndexPath).Length);
        Assert.Equal(File.GetLastWriteTimeUtc(original.IndexPath), File.GetLastWriteTimeUtc(replacement.IndexPath));
        using (var connection = IndexDatabase.Open(original.IndexPath, readOnly: true))
        {
            if (IndexPhysicalIdentity.Supported)
                Assert.True(IndexPhysicalIdentity.IsCurrent(connection, original.IndexPath));
            else
                Assert.False(IndexPhysicalIdentity.IsCurrent(connection, original.IndexPath));
            Assert.False(IndexPhysicalIdentity.IsCurrent(connection, replacement.IndexPath));
        }

        using var session = new IndexReadSession(original.IndexPath, original.Workspace, (_, _) => false);
        IndexSnapshot before;
        using (var first = session.Acquire()) before = first.Snapshot();
        // Unsupported proof must reopen the current path; metadata equality cannot retain the old file.
        foreach (var suffix in new[] { "", "-wal", "-shm" })
            File.Move(replacement.IndexPath + suffix, original.IndexPath + suffix, overwrite: true);
        Assert.Equal(stamp, File.GetLastWriteTimeUtc(original.IndexPath));
        using var current = session.Acquire();
        Assert.NotSame(before, current.Snapshot());
        Assert.Equal(before.Graph.SnapshotId, current.Snapshot().Graph.SnapshotId);
        Assert.Equal(before.Graph.Generation, current.Snapshot().Graph.Generation);
        Assert.Equal("Beforz", current.Snapshot().Graph.Nodes.Single(node => node.Id == original.MemberId).Name);
        Assert.Equal(original.MemberId, Assert.Single(current.Search("Beforz")).NodeId);
        Assert.Empty(current.Search("Before"));
    }

    [Fact]
    public async Task CancellingOneSessionLeaseWaiterLeavesTheActiveLeaseAndNextAcquireUsable()
    {
        using var fixture = new StoreFixture();
        using var writer = fixture.Writer();
        writer.Commit(IndexStage.Create(fixture.Snapshot(1, "Before")));
        using var session = new IndexReadSession(fixture.IndexPath, fixture.Workspace, (_, _) => true);
        var active = session.Acquire();
        using var cancellation = new CancellationTokenSource();
        var waiting = Task.Run(() =>
        {
            using var unexpected = session.Acquire(cancellation.Token);
            return unexpected.Snapshot().Graph.Generation;
        });
        cancellation.Cancel();
        try
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            {
                await waiting.WaitAsync(TimeSpan.FromSeconds(10));
            });
            Assert.Equal(1, active.Snapshot().Graph.Generation);
            Assert.Equal(fixture.MemberId, Assert.Single(active.Search("Before")).NodeId);
        }
        finally { active.Dispose(); }
        using var next = session.Acquire();
        Assert.Equal(1, next.Snapshot().Graph.Generation);
        Assert.Equal(fixture.MemberId, Assert.Single(next.Search("Before")).NodeId);
    }

    [Fact]
    public void CancellationAndChangedSourceAtThePublishBoundaryRollbackRowsFtsAndGeneration()
    {
        using var fixture = new StoreFixture();
        using var writer = fixture.Writer();
        var baseline = IndexStage.Create(fixture.Snapshot(1, "Before"));
        writer.Commit(baseline);
        var pending = IndexStage.Create(fixture.Snapshot(2, "After"));
        using var cancellation = new CancellationTokenSource();
        writer.BeforePublish = cancellation.Cancel;
        Assert.Throws<OperationCanceledException>(() => writer.Commit(pending, cancellation.Token));
        AssertBaseline();

        writer.BeforePublish = () => File.WriteAllText(fixture.CodePath, "changed after FTS insert", StoreFixture.Utf8);
        AssertCode("SOURCE_CHANGED_SINCE_STAGING", () => writer.Commit(pending));
        AssertBaseline();
        writer.BeforePublish = null;
        File.WriteAllText(fixture.CodePath, StoreFixture.Code, StoreFixture.Utf8);
        // Added inputs are not in the staged manifest. The extraction owner's selection guard must
        // still roll back the already-inserted rows/FTS before a new generation becomes visible.
        var lateInput = Path.Combine(fixture.Root, "Late.cs");
        writer.BeforePublish = () => File.WriteAllText(lateInput, "public class Late {}", StoreFixture.Utf8);
        AssertCode("SOURCE_CHANGED_SINCE_STAGING", () => writer.Commit(pending, verifySelection: () =>
        {
            if (File.Exists(lateInput))
                throw new IndexStoreException("SOURCE_CHANGED_SINCE_STAGING", "Input membership changed.");
        }));
        AssertBaseline();
        writer.BeforePublish = null;
        File.Delete(lateInput);
        writer.Commit(pending); // Failed publication does not poison the writer or reserve generation 2.
        using var committed = fixture.Reader();
        Assert.Equal(2, committed.Snapshot().Graph.Generation);
        Assert.Equal(fixture.MemberId, Assert.Single(committed.Search("After")).NodeId);

        void AssertBaseline()
        {
            using var reader = fixture.Reader();
            Assert.Equal("snapshot-1", reader.Snapshot().Graph.SnapshotId);
            Assert.Equal(baseline.ManifestHash, reader.ManifestHash);
            Assert.Equal(fixture.MemberId, Assert.Single(reader.Search("Before")).NodeId);
            Assert.Empty(reader.Search("After"));
        }
    }

    [Fact]
    public void SavedReadsAndTrustOrSchemaRejectionsLeaveExistingSourceAndDatabaseIntact()
    {
        using var fixture = new StoreFixture();
        var beforeUntrusted = fixture.FileNames();
        AssertCode("INDEX_NOT_FOUND", () => { using var unexpected = fixture.Reader(); });
        AssertCode("INDEX_UNTRUSTED", () =>
        {
            using var unexpected = IndexWriter.Open(fixture.Root, fixture.IndexPath, fixture.Workspace, isTrusted: false);
        });
        Assert.Equal(beforeUntrusted, fixture.FileNames());
        using (var writer = fixture.Writer())
        {
            writer.Commit(IndexStage.Create(fixture.Snapshot(1, "Before")));
            AssertCode("INDEX_UNTRUSTED", () => writer.BackupTo(fixture.BackupPath, isTrusted: false));
            Assert.False(File.Exists(fixture.BackupPath));
        }
        var database = File.ReadAllBytes(fixture.IndexPath);
        var source = File.ReadAllBytes(fixture.CodePath);
        var names = fixture.FileNames();
        using (var reader = fixture.Reader())
        {
            Assert.Equal(1, reader.Snapshot().Graph.Generation);
            Assert.NotEmpty(reader.Search("設定"));
            Assert.NotEmpty(reader.ManifestHash);
        }
        Assert.Equal(database, File.ReadAllBytes(fixture.IndexPath));
        Assert.Equal(source, File.ReadAllBytes(fixture.CodePath));
        Assert.Equal(names, fixture.FileNames());
        AssertCode("INDEX_WORKSPACE_MISMATCH", () =>
        {
            using var unexpected = IndexReader.Open(fixture.IndexPath, Guid.NewGuid());
        });

        // A future writer sets SQLite user_version; checkpoint it so the read-only header probe sees it.
        using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = fixture.IndexPath, Mode = SqliteOpenMode.ReadWrite, Pooling = false }.ToString()))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA user_version=99; PRAGMA wal_checkpoint(FULL);";
            command.ExecuteNonQuery();
        }
        var futureDatabase = File.ReadAllBytes(fixture.IndexPath);
        Assert.Equal(99, BinaryPrimitives.ReadInt32BigEndian(futureDatabase.AsSpan(60, 4)));
        var futureNames = fixture.FileNames();
        AssertCode("INDEX_SCHEMA_UNSUPPORTED", () => { using var unexpected = fixture.Reader(); });
        AssertCode("INDEX_SCHEMA_UNSUPPORTED", () => { using var unexpected = fixture.Writer(); });
        Assert.Equal(futureDatabase, File.ReadAllBytes(fixture.IndexPath));
        Assert.Equal(source, File.ReadAllBytes(fixture.CodePath));
        Assert.Equal(futureNames, fixture.FileNames());
    }

    [Fact]
    public void MissingSharedMemoryRejectsWithoutRecoveringAnUncheckpointedFutureSchema()
    {
        using var fixture = new StoreFixture();
        using (var writer = fixture.Writer())
            writer.Commit(IndexStage.Create(fixture.Snapshot(1, "Before")));
        using (var pinnedReader = fixture.Reader())
        {
            using var futureWriter = IndexDatabase.Open(fixture.IndexPath, readOnly: false);
            IndexDatabase.Execute(futureWriter, null, "PRAGMA user_version=99;");
            Assert.Equal(1, pinnedReader.Snapshot().Graph.Generation);
        }
        // The pinned reader prevented close-time checkpoint. Its readonly close preserves the WAL.
        Assert.Equal(IndexDatabase.CurrentSchemaVersion, BinaryPrimitives.ReadInt32BigEndian(File.ReadAllBytes(fixture.IndexPath).AsSpan(60, 4)));
        File.Delete(fixture.IndexPath + "-shm");
        var database = File.ReadAllBytes(fixture.IndexPath);
        var wal = File.ReadAllBytes(fixture.IndexPath + "-wal");
        AssertCode("INDEX_RECOVERY_REQUIRED", () => { using var unexpected = fixture.Writer(); });
        AssertCode("INDEX_RECOVERY_REQUIRED", () => { using var unexpected = fixture.Reader(); });
        Assert.False(File.Exists(fixture.IndexPath + "-shm"));
        Assert.Equal(database, File.ReadAllBytes(fixture.IndexPath));
        Assert.Equal(wal, File.ReadAllBytes(fixture.IndexPath + "-wal"));
    }

    [Fact]
    public void SearchFindsJapaneseSubstringsAndRanksNamesAndSignaturesAheadOfBodyText()
    {
        using var fixture = new StoreFixture();
        var signatureOnly = HarnessIdentity.LogicalSymbolId(fixture.Workspace, fixture.ProjectId, "method", "M:App.UseService");
        var snapshot = RankedSnapshot(fixture, 1);
        using (var writer = fixture.Writer()) writer.Commit(IndexStage.Create(snapshot));
        using var reader = fixture.Reader();
        Assert.Equal(fixture.SectionId, Assert.Single(reader.Search("定の手")).NodeId);
        var hits = reader.Search("Service");
        Assert.Equal(new[] { fixture.MemberId, signatureOnly, fixture.SectionId }, hits.Select(h => h.NodeId));
        Assert.Equal(fixture.MemberId, Assert.Single(reader.Search("Service", limit: 1)).NodeId);
        Assert.Equal(signatureOnly, Assert.Single(reader.Search("Configure")).NodeId);
        Assert.Empty(reader.Search("no-such-name"));
    }

    [Fact]
    public void IdenticalGenerationRanksDoNotDependOnHistoryAndPinnedReadersKeepTheSameScores()
    {
        using var fresh = new StoreFixture();
        using var longHistory = new StoreFixture(fresh.Workspace, fresh.Document);
        using var shortHistory = new StoreFixture(fresh.Workspace, fresh.Document);
        using var freshWriter = fresh.Writer();
        using var longWriter = longHistory.Writer();
        using var shortWriter = shortHistory.Writer();
        for (var generation = 1; generation <= 4; generation++)
        {
            var historical = longHistory.Snapshot(generation, "Archived");
            longWriter.Commit(IndexStage.Create(historical with
            {
                SearchText = historical.SearchText.Select(row => row with
                { Body = string.Join(' ', Enumerable.Repeat("Service", 1024)) }).ToArray()
            }));
        }
        shortWriter.Commit(IndexStage.Create(shortHistory.Snapshot(1, "Unrelated")));
        // The same graph IDs and current search corpus are stored after zero, four and one older generations.
        var current = RankedSnapshot(fresh, 10);
        freshWriter.Commit(IndexStage.Create(current));
        longWriter.Commit(IndexStage.Create(current));
        shortWriter.Commit(IndexStage.Create(current));
        using var baseline = fresh.Reader();
        var expected = baseline.Search("Service").ToArray();
        Assert.Equal(new[] { fresh.MemberId,
            HarnessIdentity.LogicalSymbolId(fresh.Workspace, fresh.ProjectId, "method", "M:App.UseService"), fresh.SectionId },
            expected.Select(hit => hit.NodeId));
        Assert.All(expected, hit =>
        {
            Assert.Equal("fts5-unicode61", hit.MatchMethod);
            Assert.True(double.IsFinite(hit.Rank) && hit.Rank < 0);
        });
        using var pinned = longHistory.Reader();
        using var sameGenerationNewReader = longHistory.Reader();
        using var otherHistory = shortHistory.Reader();
        Assert.Equal(expected, pinned.Search("Service").ToArray());
        Assert.Equal(expected, sameGenerationNewReader.Search("Service").ToArray());
        Assert.Equal(expected, otherHistory.Search("Service").ToArray());
        Assert.Equal(10, pinned.Snapshot().Graph.Generation);
        Assert.Equal(10, sameGenerationNewReader.Snapshot().Graph.Generation);

        // Adding another corpus cannot change the score/order of either pinned generation-10 reader.
        longWriter.Commit(IndexStage.Create(RankedSnapshot(longHistory, 11)));
        using var latest = longHistory.Reader();
        Assert.Equal(11, latest.Snapshot().Graph.Generation);
        Assert.Equal(expected, latest.Search("Service").ToArray());
        Assert.Equal(expected, pinned.Search("Service").ToArray());
        Assert.Equal(expected, sameGenerationNewReader.Search("Service").ToArray());
    }

    private static IndexSnapshot RankedSnapshot(StoreFixture fixture, long generation)
    {
        var snapshot = fixture.Snapshot(generation, "Service");
        var signatureOnly = HarnessIdentity.LogicalSymbolId(fixture.Workspace, fixture.ProjectId, "method", "M:App.UseService");
        return snapshot with
        {
            Graph = snapshot.Graph with { Nodes = snapshot.Graph.Nodes.Concat(
                [new HarnessNode(signatureOnly, HarnessNodeKind.Member, "Use", fixture.ProjectId, fixture.CodeLocation,
                    "App.Service Configure()")]).ToArray() },
            SearchText = [snapshot.SearchText[0], snapshot.SearchText[1] with { Body = "Service の設定の手順を説明する。" },
                new(signatureOnly, "Use", "App.Service Configure()", "", "", "src/App.cs")]
        };
    }

    [Fact]
    public void SnapshotValidationRejectsDanglingReferencesInvalidIdentityHashesAndOutOfRangeEvidence()
    {
        using var fixture = new StoreFixture();
        var snapshot = fixture.Snapshot(1, "Before");
        var graph = snapshot.Graph;
        var invalid = new[]
        {
            snapshot with { Graph = graph with { Edges = [graph.Edges[0] with { TargetNodeId = "missing-target" }] } },
            snapshot with { Graph = graph with { SymbolOccurrences = [graph.SymbolOccurrences[0] with { VariantId = "missing-variant" }] } },
            snapshot with { Graph = graph with { Nodes = graph.Nodes.Select(n => n.Id == fixture.MemberId
                ? n with { Location = fixture.CodeLocation with { ContentHash = new string('0', 64) } } : n).ToArray() } },
            snapshot with { Graph = graph with { Edges = [graph.Edges[0] with { Evidence = graph.Edges[0].Evidence! with
                { RawSpan = new(0, StoreFixture.Markdown.Length + 1) } }] } },
            snapshot with { Documents = [snapshot.Documents[0] with { Sections = [snapshot.Documents[0].Sections[0] with { Token = "other-token" }] }] },
            snapshot with { Files = [snapshot.Files[0] with { ContentHash = "not-sha256" }, snapshot.Files[1]] },
            snapshot with { SearchText = [snapshot.SearchText[0] with { NodeId = "missing-search-node" }] }
        };
        foreach (var rejected in invalid)
            AssertCode("INDEX_INVALID_SNAPSHOT", () => IndexSnapshotValidator.Validate(rejected));
        Assert.False(File.Exists(fixture.IndexPath)); // Pure staging never creates a database.
    }

    [Fact]
    public async Task WriterLockIsExclusiveAcrossProcessesAndReleasedWhenItsOwnerIsTerminated()
    {
        using var fixture = new StoreFixture { WaitForCleanupSharingRelease = true };
        var probe = Path.Combine(AppContext.BaseDirectory, "WriterLockProbe", "WriterLockProbe.dll");
        Assert.True(File.Exists(probe), "The build must copy the writer-lock probe beside the test assembly.");
        var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        start.ArgumentList.Add(probe);
        start.ArgumentList.Add(fixture.Root);
        start.ArgumentList.Add(fixture.IndexPath);
        start.ArgumentList.Add(fixture.Workspace.ToString("D"));
        using var process = Process.Start(start)!;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        try
        {
            Assert.Equal("writer-ready", await process.StandardOutput.ReadLineAsync(timeout.Token));
            AssertCode("INDEX_BUSY", () => { using var unexpected = fixture.Writer(); });
            process.Kill(entireProcessTree: false); // Only the child PID this test started is owned.
            await process.WaitForExitAsync(timeout.Token);
            // TerminateProcess is asynchronous; process exit can precede final kernel handle cleanup.
            // The live-owner assertion above must still fail immediately. Recovery waits only for that owned lease.
            IndexWriter recoveredWriter;
            while (true)
            {
                timeout.Token.ThrowIfCancellationRequested();
                try { recoveredWriter = fixture.Writer(); break; }
                catch (IndexStoreException error) when (error.Code == "INDEX_BUSY")
                { await Task.Delay(25, timeout.Token); }
            }
            using var recovered = recoveredWriter;
            recovered.Commit(IndexStage.Create(fixture.Snapshot(1, "Recovered")));
            using var reader = fixture.Reader();
            Assert.Equal(fixture.MemberId, Assert.Single(reader.Search("Recovered")).NodeId);
        }
        catch (Exception error)
        {
            Console.Error.WriteLine("Writer-lock probe failure before fixture cleanup: " + error);
            if (error is SqliteException sqlite)
                Console.Error.WriteLine($"SQLite recovery failure: primary={sqlite.SqliteErrorCode}, extended={sqlite.SqliteExtendedErrorCode}.");
            throw;
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: false);
                using var cleanupTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await process.WaitForExitAsync(cleanupTimeout.Token);
            }
        }
    }

    [Fact]
    public void GeneratedBodyRoundTripsAndNewIndexesUseSchema4()
    {
        using var fixture = new StoreFixture();
        var snapshot = WithGeneratedBody(fixture.Snapshot(1, "Before"), "public class Generated { } // café 😀\n");
        using (var writer = fixture.Writer())
        {
            Assert.Equal(4, writer.SchemaVersion);
            writer.Commit(IndexStage.Create(snapshot));
        }
        using var reader = fixture.Reader();
        var saved = reader.Snapshot();
        Assert.Equal(Assert.Single(snapshot.StoredGeneratedBodies), Assert.Single(saved.StoredGeneratedBodies));
        Assert.Equal(Assert.Single(snapshot.Files, file => file.Kind == IndexFileKinds.GeneratedSource),
            Assert.Single(saved.Files, file => file.Kind == IndexFileKinds.GeneratedSource));
    }

    [Theory]
    [InlineData(4)]
    public void ExistingSchemaAddsParentLookupOnlyWithSuccessfulPublicationAndPreservesNodeOrder(int schema)
    {
        using var fixture = new StoreFixture();
        Directory.CreateDirectory(Path.GetDirectoryName(fixture.IndexPath)!);
        using (var connection = IndexDatabase.Open(fixture.IndexPath, readOnly: false))
        {
            IndexDatabase.Execute(connection, null, "PRAGMA journal_mode=WAL;");
            IndexDatabase.Create(connection, HarnessIdentity.WorkspaceId(fixture.Workspace), schema);
        }
        using var writer = fixture.Writer();
        var snapshot = fixture.Snapshot(1, "Before");
        // Production IDs can place children before their parents; storage must retain that order.
        snapshot = snapshot with { Graph = snapshot.Graph with
        {
            Nodes = snapshot.Graph.Nodes.OrderBy(node => node.Id, StringComparer.Ordinal).ToArray()
        } };
        var stage = IndexStage.Create(snapshot);
        writer.BeforePublish = () => throw new InvalidOperationException("Injected publication failure.");
        Assert.Throws<InvalidOperationException>(() => writer.Commit(stage));
        AssertStorage(0, 0);

        writer.BeforePublish = null;
        writer.Commit(stage);
        AssertStorage(1, 1);
        using var reader = fixture.Reader();
        Assert.Equal(snapshot.Graph.Nodes, reader.Snapshot().Graph.Nodes);
        Assert.Equal(stage.ManifestHash, reader.ManifestHash);
        Assert.Equal(fixture.MemberId, Assert.Single(reader.Search("Before")).NodeId);

        void AssertStorage(long generations, long parentIndexes)
        {
            using var connection = IndexDatabase.Open(fixture.IndexPath, readOnly: true);
            Assert.Equal(generations, (long)IndexDatabase.Scalar(connection, null, "SELECT COUNT(*) FROM generations")!);
            Assert.Equal(parentIndexes, (long)IndexDatabase.Scalar(connection, null,
                "SELECT COUNT(*) FROM sqlite_schema WHERE type='index' AND name='nodes_parent'")!);
            Assert.Equal(schema, Convert.ToInt32(IndexDatabase.Scalar(connection, null, "PRAGMA user_version")));
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void OlderIndexesRequireExplicitRebuildOnBothReadAndWrite(int schema)
    {
        using var fixture = new StoreFixture();
        Directory.CreateDirectory(Path.GetDirectoryName(fixture.IndexPath)!);
        using (var connection = IndexDatabase.Open(fixture.IndexPath, readOnly: false))
        {
            IndexDatabase.Execute(connection, null, "PRAGMA journal_mode=WAL;");
            IndexDatabase.Create(connection, HarnessIdentity.WorkspaceId(fixture.Workspace), schema);
        }
        var header = File.ReadAllBytes(fixture.IndexPath);
        AssertCode("INDEX_SCHEMA_UPGRADE_REQUIRED", () => fixture.Writer());
        AssertCode("INDEX_SCHEMA_UPGRADE_REQUIRED", () => fixture.Reader());
        Assert.Equal(header,File.ReadAllBytes(fixture.IndexPath));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FailedCommitPreservesTheCommittedStoredBody(bool package)
    {
        using var fixture = new StoreFixture();
        using var writer = fixture.Writer();
        var original = WithStoredBody(fixture.Snapshot(1, "Before"), "public class Original { }\n", package);
        writer.Commit(IndexStage.Create(original));
        var pending = WithStoredBody(fixture.Snapshot(2, "After"), "public class Replacement { }\n", package);
        writer.BeforePublish = () => throw new InvalidOperationException("Injected publication failure.");
        var error = Assert.Throws<InvalidOperationException>(() => writer.Commit(IndexStage.Create(pending)));
        Assert.Equal("Injected publication failure.", error.Message);

        using var reader = fixture.Reader();
        var saved = reader.Snapshot();
        Assert.Equal(1, saved.Graph.Generation);
        Assert.Equal(original.StoredGeneratedBodies, saved.StoredGeneratedBodies);
        Assert.Equal(original.StoredPackageBodies, saved.StoredPackageBodies);
        Assert.Equal(original.Files, saved.Files);
    }

    private static IndexSnapshot WithStoredBody(IndexSnapshot snapshot, string text, bool package)
    {
        var generated = WithGeneratedBody(snapshot, text);
        return !package ? generated : generated with
        {
            Files = generated.Files.Select(f => f.Kind == IndexFileKinds.GeneratedSource
                ? f with { Kind = IndexFileKinds.PackageSource } : f).ToArray(),
            GeneratedBodies = [], PackageBodies = generated.StoredGeneratedBodies.Select(b => new IndexPackageBody(b.SourceId, b.Body)).ToArray()
        };
    }

    private static IndexSnapshot WithGeneratedBody(IndexSnapshot snapshot, string text)
    {
        const string path = "generated/App/net10.0_Debug/Generator/Generated.g.cs";
        var bytes = StoreFixture.Utf8.GetBytes(text);
        var file = new IndexFile(path, path, IndexFileKinds.GeneratedSource,
            Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(), bytes.Length, text.Length);
        return snapshot with { Files = [.. snapshot.Files, file], GeneratedBodies = [new(path, text)] };
    }

    private static IndexSnapshot HttpGetSnapshot(StoreFixture fixture)
    {
        var snapshot = fixture.Snapshot(1, "Before");
        var target = HarnessIdentity.ExternalSymbolId(fixture.Workspace,
            "Microsoft.AspNetCore.Mvc.Core, Version=10.0.0.0, Culture=neutral, PublicKeyToken=adb9793829ddae60",
            "type", "T:Microsoft.AspNetCore.Mvc.HttpGetAttribute");
        var nameStart = HttpGetCode.IndexOf("HttpGet", StringComparison.Ordinal);
        var literalStart = HttpGetCode.IndexOf('"');
        var primaryStart = HttpGetCode.IndexOf("partial void", StringComparison.Ordinal);
        var primary = fixture.CodeLocation with { RawSpan = new(primaryStart, HttpGetCode.IndexOf(';', primaryStart) + 1 - primaryStart) };
        var start = HttpGetCode.IndexOf('[');
        var end = HttpGetCode.LastIndexOf('}', HttpGetCode.LastIndexOf('}') - 1) + 1;
        var declaration = fixture.CodeLocation with { RawSpan = new(start, end - start) };
        var occurrence = snapshot.Graph.SymbolOccurrences[0] with { Location = primary, Declarations = [primary, declaration] };
        var attribute = snapshot.Graph.Edges[0] with
        {
            SourceNodeId = fixture.MemberId, SourceOccurrenceId = occurrence.Id, TargetNodeId = target, TargetOccurrenceId = null,
            Kind = "attribute", Certainty = HarnessCertainty.Resolved, Producer = "roslyn-declaration", Origin = "userSource",
            Evidence = fixture.CodeLocation with { RawSpan = new(nameStart, 7) },
            HttpGetDeclaration = new(HarnessHttpGetDeclarationState.Saved, " /café/{id} ", new(literalStart, "\" /café/{id} \"".Length))
        };
        return snapshot with { Graph = snapshot.Graph with
        {
            Nodes = snapshot.Graph.Nodes.Append(new(target, HarnessNodeKind.ExternalSymbol, "HttpGetAttribute", null, null)).ToArray(),
            SymbolOccurrences = [occurrence], Edges = [attribute]
        } };
    }

    private static HarnessEdge ExtensionCall(StoreFixture fixture, IndexSnapshot snapshot, HarnessExtensionBinding binding)
        => snapshot.Graph.Edges[0] with
        {
            SourceNodeId = fixture.MemberId, SourceOccurrenceId = snapshot.Graph.SymbolOccurrences[0].Id,
            Kind = "calls", Certainty = HarnessCertainty.Resolved, Producer = "roslyn-operation",
            Evidence = fixture.CodeLocation, Origin = "userSource", ExtensionBinding = binding
        };

    private static string RewriteSavedMember(StoreFixture fixture, IndexSnapshot snapshot, string memberName)
    {
        var node = snapshot.Graph.Nodes.Single(node => node.Id == fixture.MemberId) with
        { Name = memberName, Signature = memberName + "()" };
        var json = JsonSerializer.Serialize(node, IndexStage.Json);
        using var external = IndexDatabase.Open(fixture.IndexPath, readOnly: false);
        using var transaction = external.BeginTransaction();
        IndexDatabase.Execute(external, transaction, "UPDATE nodes SET json=$json WHERE generation=$g AND id=$id",
            ("$json", json), ("$g", snapshot.Graph.Generation), ("$id", fixture.MemberId));
        IndexDatabase.Execute(external, transaction,
            "UPDATE search_text SET name=$name,signature=$signature WHERE generation=$g AND node_id=$id",
            ("$name", memberName), ("$signature", node.Signature), ("$g", snapshot.Graph.Generation), ("$id", fixture.MemberId));
        var searchTable = IndexDatabase.SearchTable(snapshot.Graph.Generation);
        IndexDatabase.Execute(external, transaction, $"INSERT INTO {searchTable}({searchTable}) VALUES('rebuild')");
        transaction.Commit();
        return json;
    }

    private static void AssertCode(string expected, Action action)
        => Assert.Equal(expected, Assert.Throws<IndexStoreException>(action).Code);

    private sealed class StoreFixture : IDisposable
    {
        public static readonly UTF8Encoding Utf8 = new(false, true);
        private static readonly string FixtureBase = Path.Combine(
            OperatingSystem.IsMacOS() ? "/private/tmp" : Path.GetTempPath(), "sharpdeps-index-store-tests");
        public const string Code = "namespace App; class Service { public void Before() { } }\n";
        private readonly string _code;
        public const string Markdown = "# 設定\r\n\r\n😀 Service の設定の手順を説明する。\r\n";
        public Guid Workspace { get; }
        public Guid Document { get; }
        public bool WaitForCleanupSharingRelease { get; init; }
        public string Root { get; } = Path.GetFullPath(Path.Combine(FixtureBase, Guid.NewGuid().ToString("N")));
        public string IndexPath => Path.Combine(Root, ".sharpdeps", "index.sqlite");
        public string BackupPath => Path.Combine(Root, "backup", "index.sqlite");
        public string CodePath => Path.Combine(Root, "src", "App.cs");
        public string ProjectId => HarnessIdentity.ProjectId(Workspace, "src/App.csproj");
        public string MemberId => HarnessIdentity.LogicalSymbolId(Workspace, ProjectId, "method", "M:App.Service.Before");
        public string DocumentId => HarnessIdentity.DocumentId(Workspace, Document);
        public string SectionId => HarnessIdentity.SectionId(Workspace, DocumentId, "persisted:intro");
        public HarnessLocation CodeLocation => new("src/App.cs", "code-v1", Hash(_code), new(0, _code.Length));

        public StoreFixture(Guid? workspace = null, Guid? document = null, string? code = null)
        {
            _code = code ?? Code;
            Workspace = workspace ?? Guid.NewGuid();
            Document = document ?? Guid.NewGuid();
            Directory.CreateDirectory(Path.GetDirectoryName(CodePath)!);
            Directory.CreateDirectory(Path.GetDirectoryName(BackupPath)!);
            File.WriteAllText(CodePath, _code, Utf8);
            File.WriteAllText(Path.Combine(Root, "readme.md"), Markdown, Utf8);
        }

        public IndexWriter Writer() => IndexWriter.Open(Root, IndexPath, Workspace, isTrusted: true);
        public IndexReader Reader() => IndexReader.Open(IndexPath, Workspace);
        public string[] FileNames() => Directory.GetFiles(Root, "*", SearchOption.AllDirectories)
            .Select(p => Path.GetRelativePath(Root, p)).Order(StringComparer.Ordinal).ToArray();

        public IndexSnapshot Snapshot(long generation, string memberName)
        {
            var workspaceId = HarnessIdentity.WorkspaceId(Workspace);
            var variant = HarnessIdentity.VariantId(Workspace, ProjectId, "net10.0", "Debug");
            var occurrence = HarnessIdentity.SymbolOccurrenceId(Workspace, MemberId, variant);
            var markdownLocation = new HarnessLocation("readme.md", "markdown-v1", Hash(Markdown), new(0, Markdown.Length));
            var evidenceStart = Markdown.IndexOf("Service", StringComparison.Ordinal);
            var evidence = markdownLocation with { RawSpan = new(evidenceStart, "Service".Length) };
            var mentionId = "hmdf_" + Hash("mention");
            var graph = new HarnessGraphEnvelope(HarnessGraphContract.Format, HarnessGraphContract.SchemaVersion,
                HarnessGraphContract.IdentityVersion, workspaceId, "snapshot-" + generation, generation,
                HarnessCoverage.Partial, [new(variant, ProjectId, "net10.0", "Debug", null, null, Hash(_code))],
                [new(workspaceId, HarnessNodeKind.Workspace, "Workspace", null, null),
                    new(ProjectId, HarnessNodeKind.Project, "App", workspaceId, null),
                    new(MemberId, HarnessNodeKind.Member, memberName, ProjectId, CodeLocation, memberName + "()"),
                    new(DocumentId, HarnessNodeKind.Document, "readme.md", workspaceId, markdownLocation),
                    new(SectionId, HarnessNodeKind.Section, "設定", DocumentId, markdownLocation),
                    new(mentionId, HarnessNodeKind.SymbolMention, "Service", SectionId, evidence)],
                [new(occurrence, MemberId, variant, CodeLocation, [CodeLocation])],
                [new("hmdf_" + Hash("edge"), mentionId, MemberId, null, occurrence, variant,
                    "mentions_symbol", HarnessCertainty.Candidate, "sharpdeps-markdown/1", evidence, "explicit-metadata")],
                [new(2, "legacy-member", MemberId, occurrence)],
                new("2.0.0-preview.3", Hash("fixed-source"), "2.0.0-preview.3", "1.0.0", "lithosharp-markdown/1", Hash("options")),
                [new("fixture-candidate", 1)]);
            return new(graph,
                [Manifest("src/App.cs", "code", _code), Manifest("readme.md", "markdown", Markdown)],
                [new(Document, "readme.md", "guide", Hash(Markdown), "scope", "2.0.0-preview.3", "1.0.0",
                    "lithosharp-markdown/1", Hash("options"), [new("section-local", "persisted:intro", "1:設定", Hash(Markdown))])],
                [new("verified-move", "retired-section", SectionId, "verified-owner-move", HarnessCertainty.Resolved)],
                [new(MemberId, memberName, memberName + "()", "", "", "src/App.cs"),
                    new(SectionId, "", "", "設定", "設定の手順を説明する。", "readme.md")]);
        }

        private static IndexFile Manifest(string path, string kind, string text)
            => new(path, path, kind, Hash(text), Utf8.GetByteCount(text), text.Length);
        private static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Utf8.GetBytes(text))).ToLowerInvariant();

        public void Dispose()
        {
            // Delete only this fixture's verified, unique directory under the named run.
            var allowed = Path.GetFullPath(FixtureBase) + Path.DirectorySeparatorChar;
            var resolved = Path.GetFullPath(Root);
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (!resolved.StartsWith(allowed, comparison))
                throw new InvalidOperationException("Fixture cleanup escaped the designated run directory.");
            DeleteFixtureRoot(resolved, WaitForCleanupSharingRelease);
        }

        private static void DeleteFixtureRoot(string root, bool waitForSharingRelease)
        {
            try { Directory.Delete(root, recursive: true); }
            catch (IOException error) when (waitForSharingRelease && OperatingSystem.IsWindows() && IsSharingViolation(error))
            {
                var retryWindow = Stopwatch.StartNew();
                while (retryWindow.ElapsedMilliseconds < 250)
                {
                    try
                    {
                        Directory.Delete(root, recursive: true);
                        return;
                    }
                    catch (IOException retry) when (IsSharingViolation(retry))
                    {
                        Thread.Sleep(10);
                    }
                }
                throw;
            }
        }

        private static bool IsSharingViolation(IOException error) =>
            error.HResult == unchecked((int)0x80070020) || error.HResult == unchecked((int)0x80070021);
    }
}
