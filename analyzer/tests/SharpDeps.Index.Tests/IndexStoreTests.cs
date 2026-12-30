namespace SharpDeps.Index.Tests;

using System.Buffers.Binary;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using CsCheck;

public sealed class IndexStoreTests
{
    private const string HttpGetCode = "namespace App; partial class Service { partial void Before(); [HttpGet(\" /café/{id} \"), HttpGet(\"\"), HttpGet] partial void Before() { } }\n";

    [Theory]
    [InlineData("signature")]
    [InlineData("intercepted_by")]
    public void ArchitectureChecksFindWeightedCyclesAcrossProjectsAndNamespacesAndInvalidateOnDelta(string relation)
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = new StoreFixture();
        var seed = fixture.Snapshot(1, "Service");
        var nodes = new List<HarnessNode> { seed.Graph.Nodes[0] };
        var symbols = new List<string>();
        foreach (var label in new[] { "A", "B", "C", "Outside", "Excluded" })
        {
            var project = HarnessIdentity.ProjectId(fixture.Workspace, label + ".csproj");
            var ns = HarnessIdentity.LogicalSymbolId(fixture.Workspace, project, "namespace", label);
            var type = HarnessIdentity.LogicalSymbolId(fixture.Workspace, project, "type", label + ".Service");
            nodes.Add(new(project, HarnessNodeKind.Project, label + "App", seed.Graph.WorkspaceId, null));
            nodes.Add(new(ns, HarnessNodeKind.Namespace, label, project, null, label));
            nodes.Add(new(type, HarnessNodeKind.Type, label + ".Service", ns, fixture.CodeLocation, label, "class"));
            symbols.Add(type);
        }
        var edges = new List<HarnessEdge>();
        Link(0, 1, "implements", 1);
        Link(0, 1, "calls", 2);
        Link(1, 2, relation, 2);
        Link(2, 0, "persists_entity", 3);
        Link(3, 0, "calls", 1);
        Link(0, 3, "contains", 1);
        Link(0, 3, "links_doc", 1);
        Link(2, 4, "calls", 1);
        Link(4, 0, "calls", 1);
        var graph = seed.Graph with { Nodes = nodes, SymbolOccurrences = [], Variants = [], Edges = edges, Markdown = null };
        var snapshot = new IndexSnapshot(graph, [seed.Files[0]], [],
            [new(symbols[4], "Excluded.Service", "", "", "", "src/App.cs") { IsTest = true }]);
        using var writer = fixture.Writer();
        writer.WriteFull(snapshot, token);
        using var pin = fixture.Reader();
        Assert.IsType<byte[]>(pin.Meta("scc_summary_v1"));
        Assert.Equal(2L, Incoming(pin, "A.Service"));
        Assert.Equal(2L, Incoming(pin, "B.Service"));
        Assert.Equal(0L, Incoming(pin, "Outside.Service"));
        var result = Check();
        Assert.Contains("cycle_project BApp -> CApp -> AApp -> BApp", result);
        Assert.Contains("cycle_namespace B -> C -> A -> B", result);
        Assert.Contains($"{relation} at src/App.cs:1 (x2)", result);
        Assert.EndsWith("issues: 2", result);
        using (var connection = IndexDatabase.Open(fixture.IndexPath, SqliteOpenMode.ReadWrite))
            IndexDatabase.Execute(connection, null, "DELETE FROM meta WHERE key='scc_summary_v1'");
        Assert.Equal(result, Check());
        var acyclic = graph with { Generation = 2, SnapshotId = "second", Edges = edges.Where(e => e.Kind != relation).ToArray() };
        writer.ApplyDelta(new(snapshot with { Graph = acyclic }, ["src/App.cs"]), token);
        Assert.Equal("issues: 0", Check());
        Assert.Equal(2, pin.ReadCycles(token).Length);
        using var current = fixture.Reader();
        Assert.IsType<byte[]>(current.Meta("scc_summary_v1"));
        Assert.Empty(current.ReadCycles(token));
        Assert.Equal(1L, Incoming(pin, "C.Service"));
        Assert.Equal(0L, Incoming(current, "C.Service"));

        static long Incoming(IndexReader reader, string name)
        {
            using var command = reader.Command("SELECT in_degree FROM symbols WHERE full_name=$name", ("$name",name));
            return (long)command.ExecuteScalar()!;
        }

        string Check() => IndexTools.Query(fixture.Root, fixture.IndexPath, "check_docs",
            JsonSerializer.SerializeToElement(new { workspaceUuid = fixture.Workspace, checks = new[] { "cycles" } }),
            cancellationToken: token);

        void Link(int from, int to, string kind, int hits)
        {
            for (var i = 0; i < hits; i++)
                edges.Add(new($"edge-{edges.Count}", symbols[from], symbols[to], null, null, null,
                    kind, HarnessCertainty.Resolved, "fixture", fixture.CodeLocation));
        }
    }

    [Fact]
    public void StatusRechecksTheCurrentWorktreeAndCommittedInputsInOneSession()
    {
        var token = TestContext.Current.CancellationToken;
        using var main = new StoreFixture();
        using var other = new StoreFixture(main.Workspace, main.Document, StoreFixture.Code.Replace("Before", "Second"));
        var stamp = File.GetLastWriteTimeUtc(main.CodePath);
        File.SetLastWriteTimeUtc(other.CodePath, stamp);
        var original = main.Snapshot(1, "Before");
        using var writer = main.Writer();
        writer.WriteFull(original with
        {
            Files = [original.Files[0] with { MtimeNs = (stamp.Ticks - DateTime.UnixEpoch.Ticks) * 100 }, original.Files[1]]
        }, token);
        using var session = new IndexToolSession(main.IndexPath);
        Assert.Empty(Dirty(main));
        Assert.Equal(["src/App.cs"], Dirty(other));
        Assert.Empty(Dirty(main));
        File.AppendAllText(main.CodePath, " ");
        Assert.Equal(["src/App.cs"], Dirty(main));
        File.Copy(other.CodePath, main.CodePath, true);
        writer.WriteFull(other.Snapshot(2, "Second"), token);
        Assert.Empty(Dirty(main));
        Assert.Empty(Dirty(other));

        string[] Dirty(StoreFixture tree)
        {
            var request = JsonSerializer.SerializeToElement(new { workspaceUuid = main.Workspace, worktreeReadonly = tree != main });
            using var result = JsonDocument.Parse(session.Query(tree.Root, "status", request, true, token));
            return result.RootElement.GetProperty("dirty").Deserialize<string[]>()!;
        }
    }

    [Fact]
    public void SavedSymbolsKeepForwardParentReferencesAndCustomIdentities()
    {
        using var fixture = new StoreFixture();
        var token = TestContext.Current.CancellationToken;
        var snapshot = fixture.Snapshot(1, "Before");
        var graph = snapshot.Graph;
        var variant = graph.Variants.Single();
        var parent = HarnessIdentity.LogicalSymbolId(fixture.Workspace, variant.ProjectId, "type", "App.Service");
        var nodes = graph.Nodes.Take(2).ToList();
        var declarations = new List<HarnessSymbolOccurrence>();
        for (var i = 0; i < 512; i++)
        {
            var signature = $"Run{i}()";
            var id = HarnessIdentity.LogicalSymbolId(fixture.Workspace, variant.ProjectId, "method", signature);
            nodes.Add(new(id, HarnessNodeKind.Member, $"Run{i}", parent, null, i == 1 ? "Custom()" : signature, "method"));
            Declare(id);
        }
        nodes.Add(new(parent, HarnessNodeKind.Type, "App.Service", variant.ProjectId, null, "App.Service", "class"));
        Declare(parent);
        graph = graph with { Nodes = nodes, SymbolOccurrences = declarations, Edges = [], Markdown = null };
        var saved = new IndexSnapshot(graph, [], [], []);
        var actual = SavedEvidence.Decode(SavedEvidence.Encode(saved, token), token).Graph;
        Assert.Equal(graph.Nodes, actual.Nodes);
        Assert.Equal(graph.SymbolOccurrences, actual.SymbolOccurrences);

        void Declare(string id) => declarations.Add(new(HarnessIdentity.SymbolOccurrenceId(fixture.Workspace, id, variant.Id),
            id, variant.Id, fixture.CodeLocation));
    }

    [Fact]
    public void EdgeIdsMustBeUniqueAcrossTheWholeSnapshotRegardlessOfOrder()
    {
        using var fixture = new StoreFixture();
        var token = TestContext.Current.CancellationToken;
        var saved = fixture.Snapshot(1, "Service");
        var template = Assert.Single(saved.Graph.Edges);
        var ordered = Enumerable.Range(0, 2048).Select(i => template with { Id = $"edge-{i:D4}" }).ToArray();
        void Validate(HarnessEdge[] edges) =>
            IndexSnapshotValidator.Validate(saved with { Graph = saved.Graph with { Edges = edges } }, token);

        Validate(ordered);
        Gen.Int[1, ordered.Length - 1].Sample(offset =>
        {
            var edges = ordered[offset..].Concat(ordered[..offset]).ToArray();
            Validate(edges);
            edges[^1] = edges[0];
            AssertCode("INDEX_INVALID_SNAPSHOT", () => Validate(edges));
        }, iter: 12, threads: 1);
        ordered[1] = ordered[0];
        AssertCode("INDEX_INVALID_SNAPSHOT", () => Validate(ordered));
    }

    [Fact]
    public void SchemaSixReadsPreviousSymbolKeysAndRejectsDuplicateMappingsAndUnsupportedAliases()
    {
        const string previous = "H+sAAMB3Gr/kD7LrMDosTfLaNOx/mY+m7XGDB+IHxa6FIKCEUwDCd/68/g7ZVVVhZh1AJfz2Gvf312YyzUTE/ODn9fq/D1E9w9pcdsZuNVrJsaqpy7k8reTyAEznKWJq0FijuGv6GNFn8PP6HT9H7SnIKV761izY6iiJnEjYsHSPtZHu4qN5K9jhWZdL60gJI+IHf9x5lCKiagbU2po7EzEzEw==";
        const string duplicate = "H+0AAGCn/T5RkF2H0WHJr03D7jIfTdvjBg/kCe/xuhaCgBJOAQjv+Dz+Nt5FRExVm5kVgrdvPz/vhWAbAQDxgq/j+39uLLKH1jF1j1VLVMo+i4rzPj2VcnqYqYydWUVNYnZyl/Teo43A1/Hbf7bSki0HO7UlSbbEjdJyWJp2TfeYy9KdvVevZCs8y3SuzZJDAfCKjzM3ImYRVbNSanXHGwIgIgI=";
        const string aliases = "HwgBAGCnolZoR+/tOHc8liRbNn+fO0i2QwoJCwnrWNdCEFDKKQDhJ3yvfzPuRETCzEVEEoGPy/ZjGxAcgRACwATP9frfZyRaKufWeakjp5qjW09MiktX5+hdqwhTWxCZWKh2i6rkalZLq/Bc33bOqTiKN9RYBnmUQSrRxZu4sLGr1j7EVVEta44yqnrqirmIY+UQYIKv3ecYEYmYRVLKWRVCgAnutr3sgsdxjvfr5/e6weMcx2Zt9AAQAA==";
        IndexSnapshot Read(string fixture) => SavedEvidence.Decode(Convert.FromBase64String(fixture), TestContext.Current.CancellationToken);

        var graph = Read(previous).Graph;
        Assert.Equal("sample", graph.SnapshotId);
        Assert.Single(graph.SymbolOccurrences);
        AssertCode("INDEX_INVALID_SNAPSHOT", () => Read(duplicate));
        AssertCode("INDEX_SCHEMA_UPGRADE_REQUIRED", () => Read(aliases));
    }

    [Fact]
    public void SchemaSixRejectsLegacyJsonEvidence()
    {
        using var fixture = new StoreFixture();
        var legacy = JsonSerializer.SerializeToUtf8Bytes(fixture.Snapshot(3, "Service"), JsonSerializerOptions.Web);
        AssertCode("INDEX_INVALID_SNAPSHOT", () =>
            SavedEvidence.Decode(IndexDatabase.Compress(legacy), TestContext.Current.CancellationToken));
    }

    [Fact]
    public void StagedRecipesSurviveBufferReuseAndReplacementBeforePublication()
    {
        using var fixture = new StoreFixture();
        var buffer = "first recipe"u8.ToArray();
        var first = new IndexProject("A", "A.csproj", "net11.0", [], [], new byte[32], buffer.AsSpan());
        "next"u8.CopyTo(buffer);
        var second = first with { Name = "B", Path = "B.csproj", BuildCache = buffer[..4] };
        var snapshot = fixture.Snapshot(1, "Before") with { Projects = [first, second] };
        using (var writer = fixture.Writer()) writer.WriteFull(snapshot, TestContext.Current.CancellationToken);
        using var reader = fixture.Reader();
        var projects = reader.Snapshot().Projects;
        Assert.Equal("first recipe"u8.ToArray(), projects[0].BuildCache);
        Assert.Equal("next"u8.ToArray(), projects[1].BuildCache);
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
        using (var writer = fixture.Writer()) writer.WriteFull(snapshot, TestContext.Current.CancellationToken);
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
        using (var writer = fixture.Writer()) writer.WriteFull(snapshot, TestContext.Current.CancellationToken);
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
    public void FilesystemRootWorkspaceCommitsAnOwnedInput()
    {
        using var fixture = new StoreFixture();
        var root = Path.GetPathRoot(fixture.Root)!;
        var relative = Path.GetRelativePath(root, fixture.CodePath).Replace('\\', '/');
        var bytes = File.ReadAllBytes(fixture.CodePath);
        var workspace = HarnessIdentity.WorkspaceId(fixture.Workspace);
        var graph = new HarnessGraphEnvelope(HarnessGraphContract.Format, HarnessGraphContract.SchemaVersion,
            HarnessGraphContract.IdentityVersion, workspace, "root-workspace", 1, HarnessCoverage.Partial,
            [], [new(workspace, HarnessNodeKind.Workspace, "Workspace", null, null)], [], [], null);
        var snapshot = new IndexSnapshot(graph, [new("owned-input", relative, "code",
            Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(), bytes.Length, StoreFixture.Code.Length)], [], []);
        using (var writer = IndexWriter.Open(root, fixture.IndexPath, fixture.Workspace, isTrusted: true))
            writer.WriteFull(snapshot, TestContext.Current.CancellationToken);
        using var reader = fixture.Reader();
        Assert.Equal(relative, Assert.Single(reader.Snapshot().Files).RelativePath);
    }

    [Fact]
    public void FrozenStagingSurvivesProducerMutationReopenAndBackupWithDurableEvidence()
    {
        using var fixture = new StoreFixture();
        var snapshot = fixture.Snapshot(1, "Before");
        snapshot = snapshot with { Files = snapshot.Files.Select((file, i) => i == 0
            ? file with { Kind = "source" } : file).ToArray() };
        var inputManifestHash = SyncInputs.ComputeManifestHash(snapshot.Files);
        var reuseCatalog = new[] { new IndexReuseSymbol(fixture.MemberId, "App.Service.Before", "Before",
            "M:App.Service.Before", "src/App.csproj", null, snapshot.Graph.Variants[0].Id, fixture.CodeLocation.SourceId) };
        snapshot = snapshot with { Catalog = reuseCatalog };
        var mutableFiles = snapshot.Files.ToArray();
        var mutableNodes = snapshot.Graph.Nodes.ToArray();
        var mutableSections = snapshot.Documents[0].Sections.ToArray();
        var mutableSearch = snapshot.SearchText.ToArray();
        snapshot = snapshot with
        {
            Files = mutableFiles, Graph = snapshot.Graph with { Nodes = mutableNodes },
            Documents = [snapshot.Documents[0] with { Sections = mutableSections }],
            SearchText = mutableSearch
        };
        using (var writer = fixture.Writer())
        {
            writer.WriteFull(snapshot, TestContext.Current.CancellationToken, () =>
            {
                mutableFiles[0] = mutableFiles[0] with { ContentHash = new string('0', 64) };
                reuseCatalog[0] = reuseCatalog[0] with { FullName = "mutated-after-staging" };
                mutableNodes[0] = mutableNodes[0] with { Name = "mutated-after-staging" };
                mutableSections[0] = mutableSections[0] with { Token = "mutated-token" };
                mutableSearch[0] = mutableSearch[0] with { Name = "mutated-search" };
            });
            writer.BackupTo(fixture.BackupPath, isTrusted: true);
        }

        // Reopening has no dependency on the producer's objects or an in-memory identity cache.
        using var reader = fixture.Reader();
        var saved = reader.Snapshot();
        ReadOnly(saved.Graph.Variants); ReadOnly(saved.Graph.Nodes); ReadOnly(saved.Graph.SymbolOccurrences);
        ReadOnly(saved.Graph.SymbolOccurrences[0].Declarations!); ReadOnly(saved.Graph.Edges);
        ReadOnly(saved.Graph.Diagnostics!);
        ReadOnly(saved.Files); ReadOnly(saved.Documents); ReadOnly(saved.Documents[0].Sections);
        ReadOnly(saved.SearchText); ReadOnly(saved.StoredGeneratedBodies); ReadOnly(saved.StoredPackageBodies);
        Assert.Equal(HarnessIdentity.WorkspaceId(fixture.Workspace), saved.Graph.WorkspaceId);
        Assert.Equal(inputManifestHash, reader.ManifestHash);
        Assert.Equal("App.Service.Before", Assert.Single(saved.Catalog).FullName);
        Assert.Equal("Workspace", Assert.Single(saved.Graph.Nodes, n => n.Kind == HarnessNodeKind.Workspace).Name);
        var document = Assert.Single(saved.Documents);
        Assert.Equal(fixture.Document, document.DocumentUuid);
        Assert.Equal("persisted:intro", Assert.Single(document.Sections).Token);
        Assert.Contains(saved.Graph.Nodes, n => n.Id == fixture.SectionId);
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
        Assert.Equal(inputManifestHash, backup.ManifestHash);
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
        var dependency = Path.Combine(fixture.Root, "obj", "project.assets.json");
        void Publish(int epoch, string name) => writer.WriteFull(fixture.Snapshot(epoch, name) with
        {
            ExternalInputs = new Dictionary<string,long> { [dependency] = epoch }
        });
        Publish(1, "Before");
        using var oldReader = fixture.Reader();
        Assert.Equal(1, oldReader.Snapshot().Graph.Generation);
        Publish(2, "After");

        Assert.Equal(1, oldReader.Snapshot().Graph.Generation);
        Assert.Equal(fixture.MemberId, Assert.Single(oldReader.Search("Before")).NodeId);
        Assert.Empty(oldReader.Search("After"));
        using var current = fixture.Reader();
        var saved = current.Snapshot();
        Assert.Equal(2, saved.Graph.Generation);
        Assert.Equal(2, saved.ExternalInputs[dependency]);
        Assert.Equal(1, oldReader.ExternalInputs[dependency]);
        Assert.Equal("snapshot-2", saved.Graph.SnapshotId);
        Assert.Equal("After", Assert.Single(saved.Graph.Nodes, n => n.Id == fixture.MemberId).Name);
        Assert.Equal(fixture.MemberId, Assert.Single(current.Search("After")).NodeId);
        Assert.Empty(current.Search("Before"));
    }

    [Fact]
    public async Task AResidentWriterCanCheckpointAfterTheOldestReaderLeaves()
    {
        using var fixture = new StoreFixture();
        var token = TestContext.Current.CancellationToken;
        using var writer = fixture.Writer();
        var generation = 1;
        writer.WriteFull(fixture.Snapshot(generation, "Before"), token);
        using var probe = IndexDatabase.Open(fixture.IndexPath, SqliteOpenMode.ReadWrite);
        using (var pinned = fixture.Reader())
        {
            var initial = PendingPages();
            while (PendingPages() - initial < 1000 && generation < 128)
                writer.WriteFull(fixture.Snapshot(++generation, "After"), token);
            await writer.ScheduleCheckpointAsync();
            var retained = PendingPages();
            Assert.True(retained >= 1000, $"Expected the reader to retain the new frames. Initial {initial}, retained {retained}.");
            Assert.NotEmpty(pinned.Search("Before", token: token));
        }
        await writer.ScheduleCheckpointAsync();
        Assert.Equal(0, PendingPages());
        using var current = fixture.Reader();
        Assert.Equal(generation, current.Generation);
        Assert.NotEmpty(current.Search("After", token: token));

        int PendingPages()
        {
            using var command = IndexDatabase.Command(probe, null, "PRAGMA wal_checkpoint(NOOP)");
            using var result = command.ExecuteReader();
            Assert.True(result.Read());
            return result.GetInt32(1) - result.GetInt32(2);
        }
    }

    [Fact]
    public void WrongWorkspaceWriterCannotCheckpointAnInterruptedOwnersWal()
    {
        using var fixture = new StoreFixture();
        using (var writer = fixture.Writer())
            writer.WriteFull(fixture.Snapshot(1, "Before"), TestContext.Current.CancellationToken);
        var path = fixture.BackupPath;
        using (var db = IndexDatabase.Open(fixture.IndexPath, SqliteOpenMode.ReadWrite))
        {
            IndexDatabase.Execute(db, null, "PRAGMA wal_autocheckpoint=0; INSERT INTO meta VALUES('marker', 'uncheckpointed');");
            File.Copy(fixture.IndexPath, path);
            File.Copy(fixture.IndexPath + "-wal", path + "-wal");
        }
        var original = File.ReadAllBytes(path);
        var wal = File.ReadAllBytes(path + "-wal");
        Assert.NotEmpty(wal);
        AssertCode("INDEX_WORKSPACE_MISMATCH", () =>
        {
            using var unexpected = IndexWriter.Open(fixture.Root, path, Guid.NewGuid(), true);
        });
        Assert.Equal(original, File.ReadAllBytes(path));
        Assert.Equal(wal, File.ReadAllBytes(path + "-wal"));
        using var recovered = IndexDatabase.Open(path, SqliteOpenMode.ReadOnly);
        Assert.Equal("uncheckpointed", IndexDatabase.Scalar(recovered, null, "SELECT value FROM meta WHERE key='marker'"));
    }

    [Fact]
    public void PublisherTruncatesUnusedWalAndPreservesPinnedReaders()
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = new StoreFixture();
        var wal = fixture.IndexPath + "-wal";
        using (var first = fixture.Writer()) first.WriteFull(fixture.Snapshot(1, "Before"), token);
        Assert.True(!File.Exists(wal) || new FileInfo(wal).Length == 0);
        using (var pinned = IndexReader.Open(fixture.IndexPath, fixture.Workspace, token))
        {
            using (var second = fixture.Writer())
            {
                using (var mode = pinned.Command("PRAGMA auto_vacuum"))
                    Assert.Equal(2L, mode.ExecuteScalar());
                Assert.True(!File.Exists(wal) || new FileInfo(wal).Length == 0);
                second.WriteFull(fixture.Snapshot(2, "After"), token);
            }
            Assert.True(new FileInfo(wal).Length > 0);
            Assert.Equal(1, pinned.ReadSummary().Generation);
            using var current = IndexReader.Open(fixture.IndexPath, fixture.Workspace, token);
            Assert.Equal(2, current.ReadSummary().Generation);
        }
        using (var third = fixture.Writer()) third.WriteFull(fixture.Snapshot(3, "Latest"), token);
        Assert.True(!File.Exists(wal) || new FileInfo(wal).Length == 0);
        using var latest = IndexReader.Open(fixture.IndexPath, fixture.Workspace, token);
        Assert.Equal(3, latest.ReadSummary().Generation);
    }

    [Fact]
    public void PublicationAllowsOpenEditorsButRejectsAnIdenticalLinkedReplacement()
    {
        using var fixture = new StoreFixture();
        using var writer = fixture.Writer();
        var token = TestContext.Current.CancellationToken;
        using var editor = File.OpenHandle(fixture.CodePath, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
        writer.WriteFull(fixture.Snapshot(1, "Before"), token);
        var pending = fixture.Snapshot(2, "After");
        writer.BeforePublish = () =>
        {
            var moved = fixture.CodePath + ".saved";
            File.Move(fixture.CodePath, moved);
            File.CreateSymbolicLink(fixture.CodePath, moved);
        };
        AssertCode("INDEX_INVALID_PATH", () => writer.WriteFull(pending, token));
        using var reader = fixture.Reader();
        Assert.Equal(1, reader.Generation);
        Assert.Empty(reader.Search("After", token: token));
    }

    [Fact]
    public void CancellationAndChangedSourceAtThePublishBoundaryRollbackRowsFtsAndGeneration()
    {
        using var fixture = new StoreFixture();
        using var writer = fixture.Writer();
        var baseline = fixture.Snapshot(1, "Before");
        writer.WriteFull(baseline, TestContext.Current.CancellationToken);
        var pending = fixture.Snapshot(2, "After");
        using var cancellation = new CancellationTokenSource();
        writer.BeforePublish = cancellation.Cancel;
        Assert.Throws<OperationCanceledException>(() => writer.WriteFull(pending, cancellation.Token));
        AssertBaseline();

        writer.BeforePublish = () => File.WriteAllText(fixture.CodePath, "changed after FTS insert", StoreFixture.Utf8);
        AssertCode("SOURCE_CHANGED_SINCE_STAGING", () => writer.WriteFull(pending));
        AssertBaseline();
        writer.BeforePublish = null;
        File.WriteAllText(fixture.CodePath, StoreFixture.Code, StoreFixture.Utf8);
        // Added inputs are not in the staged manifest. The extraction owner's selection guard must
        // still roll back the already-inserted rows/FTS before a new generation becomes visible.
        var lateInput = Path.Combine(fixture.Root, "Late.cs");
        writer.BeforePublish = () => File.WriteAllText(lateInput, "public class Late {}", StoreFixture.Utf8);
        AssertCode("SOURCE_CHANGED_SINCE_STAGING", () => writer.WriteFull(pending, verifySelection: () =>
        {
            if (File.Exists(lateInput))
                throw new IndexStoreException("SOURCE_CHANGED_SINCE_STAGING", "Input membership changed.");
        }));
        AssertBaseline();
        writer.BeforePublish = null;
        File.Delete(lateInput);
        writer.WriteFull(pending, TestContext.Current.CancellationToken);
        using var committed = fixture.Reader();
        Assert.Equal(2, committed.Snapshot().Graph.Generation);
        Assert.Equal(fixture.MemberId, Assert.Single(committed.Search("After")).NodeId);

        void AssertBaseline()
        {
            using var reader = fixture.Reader();
            Assert.Equal("snapshot-1", reader.Snapshot().Graph.SnapshotId);
            Assert.Equal(SyncInputs.ComputeManifestHash(baseline.Files), reader.ManifestHash);
            Assert.Equal(fixture.MemberId, Assert.Single(reader.Search("Before")).NodeId);
            Assert.Empty(reader.Search("After"));
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SyncRejectsIncompleteAndTrailingManifestData(bool truncate)
    {
        using var fixture = new StoreFixture();
        var token = TestContext.Current.CancellationToken;
        using (var writer = fixture.Writer()) writer.WriteFull(fixture.Snapshot(1, "Before"), token);
        using (var db = IndexDatabase.Open(fixture.IndexPath, SqliteOpenMode.ReadWrite))
        {
            var blob = (byte[])IndexDatabase.Scalar(db, null, "SELECT value FROM meta WHERE key='manifest_files'")!;
            var data = IndexDatabase.Expand(blob);
            Array.Resize(ref data, data.Length + (truncate ? -1 : 1));
            IndexDatabase.Execute(db, null, "UPDATE meta SET value=$data WHERE key='manifest_files'",
                ("$data", IndexDatabase.Compress(data)));
        }
        AssertCode("INDEX_INVALID_SNAPSHOT", () => SyncInputs.Load(fixture.IndexPath, fixture.Workspace, token));
    }

    [Fact]
    public void SyncAndQueryRejectNoncanonicalSchemaMetadata()
    {
        using var fixture = new StoreFixture();
        using (var writer = fixture.Writer())
            writer.WriteFull(fixture.Snapshot(1, "Before"), TestContext.Current.CancellationToken);
        using (var db = IndexDatabase.Open(fixture.IndexPath, SqliteOpenMode.ReadWriteCreate))
            IndexDatabase.Execute(db, null, "UPDATE meta SET value='5invalid' WHERE key='schema_version'");
        AssertCode("INDEX_SCHEMA_UNSUPPORTED", () => SyncInputs.Load(fixture.IndexPath, fixture.Workspace));
        AssertCode("INDEX_SCHEMA_UNSUPPORTED", () => fixture.Reader());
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
            writer.WriteFull(fixture.Snapshot(1, "Before"), TestContext.Current.CancellationToken);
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
        Assert.Equal(names, fixture.FileNames().Where(p => !p.EndsWith("index.sqlite-shm") && !p.EndsWith("index.sqlite-wal")));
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
    public void SearchFindsJapaneseSubstringsAndRanksNamesAndSignaturesAheadOfBodyText()
    {
        using var fixture = new StoreFixture();
        var signatureOnly = HarnessIdentity.LogicalSymbolId(fixture.Workspace, fixture.ProjectId, "method", "M:App.UseService");
        var snapshot = RankedSnapshot(fixture, 1);
        using (var writer = fixture.Writer()) writer.WriteFull(snapshot, TestContext.Current.CancellationToken);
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
        var token = TestContext.Current.CancellationToken;
        using var fresh = new StoreFixture();
        using var longHistory = new StoreFixture(fresh.Workspace, fresh.Document);
        using var shortHistory = new StoreFixture(fresh.Workspace, fresh.Document);
        using var freshWriter = fresh.Writer();
        using var longWriter = longHistory.Writer();
        using var shortWriter = shortHistory.Writer();
        for (var generation = 1; generation <= 4; generation++)
        {
            var historical = longHistory.Snapshot(generation, "Archived");
            longWriter.WriteFull(historical with
            {
                SearchText = historical.SearchText.Select(row => row with
                { Body = string.Join(' ', Enumerable.Repeat("Service", 1024)) }).ToArray()
            }, token);
        }
        shortWriter.WriteFull(shortHistory.Snapshot(1, "Unrelated"), token);
        // The same graph IDs and current search corpus are stored after zero, four and one older generations.
        var current = RankedSnapshot(fresh, 10);
        freshWriter.WriteFull(current, token);
        longWriter.WriteFull(current, token);
        shortWriter.WriteFull(current, token);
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
        longWriter.WriteFull(RankedSnapshot(longHistory, 11), token);
        using var latest = longHistory.Reader();
        Assert.Equal(11, latest.Snapshot().Graph.Generation);
        Assert.Equal(expected, latest.Search("Service").ToArray());
        Assert.Equal(expected, pinned.Search("Service").ToArray());
        Assert.Equal(expected, sameGenerationNewReader.Search("Service").ToArray());
    }

    [Fact(DisplayName = "Mixed identifiers, routes and Japanese substrings survive FTS delta updates")]
    public void TokenizerRecall()
    {
        using var fixture = new StoreFixture();
        var token = TestContext.Current.CancellationToken;
        using var writer = fixture.Writer();
        var generation = 0;
        Gen.Int[0,7].Array[8].Sample(input =>
        {
            var text = string.Concat(input.Select(n => "保存枠配信編集画"[n]));
            var snapshot = fixture.Snapshot(++generation, "BrowserDefinitionDraftService");
            snapshot = snapshot with
            {
                SearchText = [snapshot.SearchText[0],snapshot.SearchText[1] with { Body = text + " /api/v1/displays BrowserDefinitionDraftService fetchURL_data 取り込み プレビュー画面" }]
            };
            if (generation == 1) writer.WriteFull(snapshot,token);
            else writer.ApplyDelta(new(snapshot,["readme.md"]),token);
            using var reader = fixture.Reader();
            foreach (var term in new[] {"Browser","DraftService","definition","/api/v1/displays","v1","displays","fetch","URL","data","取込","プレビ","ビュー画","画"}
                .Concat(Enumerable.Range(0,text.Length).SelectMany(start => Enumerable.Range(1,text.Length-start)
                    .Select(length => text.Substring(start,length)))))
                Assert.Contains(reader.Search(term,token:token),h => h.NodeId == fixture.SectionId);
        }, iter: 12, threads: 1);
    }

    [Fact]
    public void GraphReadsTestFlagsFromThePinnedSnapshotAndFallsBackWhenCacheIsMissing()
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = new StoreFixture();
        using var writer = fixture.Writer();
        writer.WriteFull(fixture.Snapshot(1, "Before"), token);
        using var pinned = fixture.Reader();
        int source;
        using (var db = IndexDatabase.Open(fixture.IndexPath, SqliteOpenMode.ReadWriteCreate))
        {
            source = Convert.ToInt32(IndexDatabase.Scalar(db, null, "SELECT src_sid FROM edges LIMIT 1"));
            IndexDatabase.Execute(db, null, "UPDATE symbols SET is_test=1 WHERE sid=$id", ("$id", source));
            IndexDatabase.Execute(db, null, "DELETE FROM meta WHERE key='csr_rows'");
        }

        using var latest = fixture.Reader();
        var cached = CsrGraphCache.Load(pinned, token);
        var rebuilt = CsrGraphCache.Load(latest, token);
        Assert.False(cached.IsTest(source));
        Assert.True(rebuilt.IsTest(source));
        var edges = cached.Adjacent(source, "outgoing").ToArray();
        Assert.NotEmpty(edges);
        Assert.Equal(edges, rebuilt.Adjacent(source, "outgoing"));
    }

    [Fact]
    public void PreparedImpactRechecksWorkspaceAndLabelsAfterAnExternalSameEpochCommit()
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = new StoreFixture();
        using var writer = fixture.Writer();
        writer.WriteFull(fixture.Snapshot(1,"Before"),token);
        using var session = new IndexToolSession(fixture.IndexPath);
        session.Prepare(fixture.Workspace,token);
        var request = JsonSerializer.SerializeToElement(new { workspaceUuid = fixture.Workspace, mode = "impact", symbol = "Before" });
        string[] Documents() => JsonElement.Parse(session.Query(fixture.Root,"relations",request,token: token))
            .GetProperty("affectedDocs").Deserialize<string[]>()!;
        Assert.Equal(["readme.md"],Documents());
        using var other = IndexDatabase.Open(fixture.IndexPath,SqliteOpenMode.ReadWrite);
        IndexDatabase.Execute(other,null,"UPDATE files SET path='設計 & 手順.md' WHERE path='readme.md'");
        Assert.Equal(["設計 & 手順.md"],Documents());
        AssertCode("INDEX_WORKSPACE_MISMATCH",() => session.Prepare(Guid.NewGuid(),token));
    }

    [Fact]
    public void SessionTracksSameEpochCodeChangesAndDocumentTombstonesAgainstOnePackedBase()
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = new StoreFixture();
        using var writer = fixture.Writer();
        var snapshot = fixture.Snapshot(1,"Before");
        var mention = snapshot.Graph.Edges[0];
        var call = mention with { Id = "self", Kind = "calls", SourceNodeId = fixture.MemberId,
            SourceOccurrenceId = mention.TargetOccurrenceId, Producer = "roslyn-operation",
            Certainty = HarnessCertainty.Resolved, Origin = "userSource", Evidence = fixture.CodeLocation };
        writer.WriteFull(snapshot with { Graph = snapshot.Graph with { Edges = [mention,call] } },token);
        using var db = IndexDatabase.Open(fixture.IndexPath, SqliteOpenMode.ReadWriteCreate);
        using var session = new IndexToolSession(fixture.IndexPath);
        var query = JsonSerializer.SerializeToElement(new { workspaceUuid = fixture.Workspace, symbol = "Before" });
        string Read() => session.Query(fixture.Root,"relations",query, token: token);
        byte[] Packed() => (byte[])IndexDatabase.Scalar(db,null,"SELECT value FROM meta WHERE key='csr_rows'")!;
        var original = Packed();
        Assert.Equal(IndexDatabase.Scalar(db,null,"SELECT count(*) FROM edges"),(long)BitConverter.ToInt32(original));
        Assert.Contains("mentions_symbol?", Read());
        IndexDatabase.Execute(db,null,"""
            INSERT INTO edges SELECT 7000000,dst_sid,kind_id,site_file_id,first_line,1,1 FROM edges;
            DELETE FROM edges WHERE src_sid=7000000;
            """);
        Assert.Equal(0L, IndexDatabase.Scalar(db,null,"SELECT count(*) FROM csr_overrides"));
        IndexDatabase.Execute(db,null,"UPDATE edges SET hit_count=9001,first_line=7 WHERE kind_id=4; DELETE FROM edges WHERE kind_id=17");
        var updated = Read();
        Assert.Contains("App.cs:7 (x9001)",updated);
        Assert.DoesNotContain("mentions_symbol",updated);
        IndexDatabase.Execute(db,null,"UPDATE edges SET kind_id=5,certainty=2 WHERE kind_id=4");
        var changedKind = Read();
        Assert.Contains("instantiates?", changedKind);
        Assert.DoesNotContain("calls",changedKind);
        IndexDatabase.Execute(db,null,"DELETE FROM edges WHERE kind_id=5");
        Assert.DoesNotContain("instantiates",Read());
        Assert.Equal(original,Packed());
        IndexDatabase.Execute(db,null,"DELETE FROM exact_catalog");
        Assert.Equal("INDEX_INVALID_SNAPSHOT", Assert.Throws<IndexStoreException>(() => Read()).Code);
        writer.WriteFull(fixture.Snapshot(2,"After"),token);
        Assert.Equal(0L,IndexDatabase.Scalar(db,null,"SELECT count(*) FROM csr_overrides"));
    }

    [Fact]
    public void SparseReplacementsPreserveBothAdjacencyOrdersAndOverflowCounts()
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = new StoreFixture();
        using var writer = fixture.Writer();
        writer.WriteFull(fixture.Snapshot(1,"Before"),token);
        using var db = IndexDatabase.Open(fixture.IndexPath, SqliteOpenMode.ReadWriteCreate);
        IndexDatabase.Execute(db,null,"DELETE FROM edges");
        Gen.Int[0, 143].Array[30].Sample(input =>
        {
            var edges = input.Take(18).Distinct().Select(n => new CsrGraphCache.Edge(n / 12 + 1,n % 12 + 1,4,
                n % 2 == 0 ? n + 1 : n + 4096,n % 2 + 1)).ToArray();
            var expected = edges.ToDictionary(e => (e.Source,e.Target,e.Kind));
            using (var transaction = db.BeginTransaction())
            {
                IndexDatabase.Execute(db,transaction,"DELETE FROM csr_overrides; UPDATE meta SET value=$data WHERE key='csr_rows'",("$data",Pack(edges)));
                foreach (var (index,n) in input.Skip(18).Index())
                {
                    var edge = index < 4 ? edges[index % edges.Length] with { Hits = index % 2 == 0 ? 0 : 7012 }
                        : new CsrGraphCache.Edge(n / 12 + 1,n % 12 + 13,(index % 4) switch { 0 => 1, 1 => 3, 2 => 11, _ => 20 });
                    IndexDatabase.Execute(db,transaction,"INSERT OR REPLACE INTO csr_overrides VALUES($s,$t,$k,$h,$c)",
                        ("$s",edge.Source),("$t",edge.Target),("$k",edge.Kind),("$h",edge.Hits),("$c",edge.Certainty));
                    expected[(edge.Source,edge.Target,edge.Kind)] = edge;
                }
                transaction.Commit();
            }
            using var reader = fixture.Reader();
            var graph = CsrGraphCache.Load(reader,token);
            var live = expected.Values.Where(e => e.Hits > 0).OrderBy(e => e.Source).ThenBy(e => e.Target).ThenBy(e => e.Kind).ToArray();
            var compacted = new CsrGraphCache(Pack(live), token);
            foreach (var sid in Enumerable.Range(1,24))
            {
                var expectedImpact = new List<int>();
                var actualImpact = new List<int>();
                compacted.Impact([sid], expectedImpact.Add, token);
                graph.Impact([sid], actualImpact.Add, token);
                Assert.Equal(expectedImpact, actualImpact);
                Assert.Equal(live.Where(e => e.Source == sid), graph.Adjacent(sid,"outgoing"));
                Assert.Equal(live.Where(e => e.Target == sid), graph.Adjacent(sid,"incoming"));
            }
        }, iter: 20, threads: 1);
    }

    private static byte[] Pack(CsrGraphCache.Edge[] edges) => CsrGraphCache.PackOrdered(edges.Length,
        edges.OrderBy(e => e.Source).ThenBy(e => e.Target).ThenBy(e => e.Kind));

    [Fact]
    public void CachedReachabilityMatchesEightHopWalkWithAndWithoutOverrides()
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = new StoreFixture();
        using var writer = fixture.Writer();
        writer.WriteFull(fixture.Snapshot(1,"Before"),token);
        using var db = IndexDatabase.Open(fixture.IndexPath, SqliteOpenMode.ReadWrite);
        Gen.Int[0, 575].Array[48].Sample(input =>
        {
            var edges = input.Take(40).Select(n => new CsrGraphCache.Edge(n / 48 + 1,n / 4 % 12 + 1,
                new[] {1,4,11,20}[n % 4])).Distinct().ToArray();
            var targets = new ImpactTargets([0,1,2,3,0,0,0,0,0,0,0,0,0],[(0,"Test"),(1,"Route"),(2,"Doc")]);
            var data = Pack(edges);
            var saved = CsrGraphCache.BuildIndex(data,[0,0],targets,1,token);
            var live = edges.ToDictionary(e => e.Key);
            using (var transaction = db.BeginTransaction())
            {
                IndexDatabase.Execute(db,transaction,"""
                    DELETE FROM csr_overrides;
                    UPDATE meta SET value=$data WHERE key='csr_rows';
                    UPDATE meta SET value=$saved WHERE key='csr_index_v2';
                    """, ("$data",data),("$saved",saved));
                foreach (var n in input.Skip(40).Take(input[0] % 3 == 0 ? 0 : 8))
                {
                    var e = n % 2 == 0 ? edges[n % edges.Length] with { Hits = 0 } : new CsrGraphCache.Edge(n / 48 + 1, n / 4 % 12 + 1,4);
                    IndexDatabase.Execute(db,transaction,"INSERT OR REPLACE INTO csr_overrides VALUES($s,$t,$k,$h,1)",
                        ("$s",e.Source),("$t",e.Target),("$k",e.Kind),("$h",e.Hits));
                    live[e.Key] = e;
                }
                transaction.Commit();
            }
            using var reader = fixture.Reader();
            var cached = CsrGraphCache.Load(reader,token);
            var unpruned = new CsrGraphCache(Pack(live.Values.Where(e => e.Hits != 0).ToArray()),token);
            for (var seed = 1; seed <= 12; seed++)
            {
                var expected = new List<(int,int)>();
                var actual = new List<(int,int)>();
                var target = seed % 3 + 1;
                unpruned.Impact([seed],(id,depth,_) => { if (id == target) expected.Add((id,depth)); },token);
                cached.Impact([seed],(id,depth,_) => { if (id == target) actual.Add((id,depth)); },token,
                    () => (byte)(32 << (target - 1)));
                Assert.Equal(expected, actual);
            }
        }, iter: 60, threads: 1);
    }

    [Fact]
    public void LongerResolvedPathDoesNotUpgradeTheCertaintyOfAShorterCandidate()
    {
        var token = TestContext.Current.CancellationToken;
        var graph = new CsrGraphCache(Pack([new(2,1,4),new(3,1,4,1,2),new(3,2,4),new(4,3,4)]),token);
        var visits = new Dictionary<int,(int,bool)>();
        graph.Impact([1],(id,depth,resolved) => visits.Add(id,(depth,resolved)),token);
        Assert.Equal((1,false),visits[3]);
        Assert.Equal((2,false),visits[4]);
    }

    [Fact]
    public void ResolvedPathAtTheSameDistanceAlsoResolvesContainedMembers()
    {
        var token = TestContext.Current.CancellationToken;
        var graph = new CsrGraphCache(Pack([new(2,1,4),new(3,1,4),new(4,2,2,1,2),new(4,3,2),new(4,5,20)]),token);
        var visits = new Dictionary<int,(int,bool)>();
        graph.Impact([1],(id,depth,resolved) => visits.Add(id,(depth,resolved)),token);
        Assert.Equal((2,true),visits[5]);
    }

    [Fact]
    public void DuplicateIncomingOffsetInvalidatesTheOptionalCache()
    {
        var token = TestContext.Current.CancellationToken;
        var rows = Pack([new(2,1,4),new(3,1,4)]);
        var index = CsrGraphCache.BuildIndex(rows,[0],new([0,0,0,1],[(0,"Test")]),1,token);
        var flags = new System.Collections.BitArray(4);
        Assert.NotNull(CsrGraphCache.TryLoad(rows,index,flags,1,token));
        Assert.Null(CsrGraphCache.TryLoad(rows,index,flags,2,token));
        Assert.Null(CsrGraphCache.TryLoad(rows,index[..^1],flags,1,token));
        var start = 24 + 2 * 5 * sizeof(int);
        index.AsSpan(start,sizeof(int)).CopyTo(index.AsSpan(start+sizeof(int)));
        Assert.Null(CsrGraphCache.TryLoad(rows,index,flags,1,token));
    }

    [Fact]
    public void InterruptedAndOverlappingImpactQueriesDoNotShareVisitedNodes()
    {
        var token = TestContext.Current.CancellationToken;
        var graph = new CsrGraphCache(Pack([new(2,1,4), new(3,2,4)]), token);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var nested = new List<int>();
        Assert.Throws<OperationCanceledException>(() => graph.Impact([1], _ =>
        {
            graph.Impact([2], nested.Add, token);
            stop.Cancel();
        }, stop.Token));
        Assert.Equal([2,3], nested);
        var next = new List<int>();
        graph.Impact([1], next.Add, token);
        Assert.Equal([1,2,3], next);
    }

    [Fact]
    public void DirectPathAfterImplementationReachesMembersAndPropagatesToTheContainingTypeOnce()
    {
        var token = TestContext.Current.CancellationToken;
        var graph = new CsrGraphCache(Pack([
            new(1,2,1), new(3,1,4), new(2,3,4), new(2,2,1), new(2,4,20),
            new(5,2,1), new(6,2,3), new(7,2,20), new(8,7,1)
        ]), token);
        var reached = new List<int>();
        graph.Impact([1], reached.Add, token);
        Assert.Equal([1,2,3,7,4,5,6,8], reached);
    }

    [Fact(DisplayName = "Shortest paths and reverse impact agree with directed breadth-first distances")]
    public void DirectedDistances()
    {
        var token = TestContext.Current.CancellationToken;
        Gen.Int[0,143].Array[26].Sample(input =>
        {
            var edges = input.Select(n => new CsrGraphCache.Edge(n/12+1,n%12+1,4)).ToArray();
            var graph = new CsrGraphCache(Pack(edges), token);
            var queue = new Queue<int>();
            var distance = new Dictionary<int,int> { [1] = 0 };
            queue.Enqueue(1);
            while (queue.TryDequeue(out var from))
                foreach (var n in input.Where(n => n/12+1 == from))
                    if (distance.TryAdd(n%12+1,distance[from]+1)) queue.Enqueue(n%12+1);
            for (var target = 1; target <= 12; target++)
            {
                var expected = distance.GetValueOrDefault(target,-1);
                var affected = false;
                graph.Impact([target], id => affected |= id == 1, token);
                Assert.Equal(expected is >= 0 and <= 8, affected);
                var paths = graph.Shortest(1,target,"outgoing",_ => true,token).ToArray();
                Assert.Equal(expected > 8 ? -1 : expected,paths.FirstOrDefault()?.Length ?? -1);
                foreach (var path in paths)
                {
                    Assert.Equal(expected,path.Length);
                    var node = 1;
                    foreach (var step in path) { Assert.Equal(node,step.Source); node = step.Target; }
                    Assert.Equal(target,node);
                }
            }
        }, iter: 100);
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
            snapshot with { Graph = graph with { Nodes = graph.Nodes.Select(n => n.Id == fixture.MemberId
                ? n with { ParentId = n.Id } : n).ToArray() } },
            snapshot with { SearchText = [snapshot.SearchText[0] with { Body = null! }] },
            snapshot with { Catalog = [new(fixture.MemberId, "App.Service.Before", "Before", null, null, null, null, "markdown-v1")] },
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
            using var owner = Process.GetCurrentProcess();
            Assert.Equal(owner.StartTime.ToUniversalTime().ToString("o"), recovered.LeaseStartUtc);
            recovered.WriteFull(fixture.Snapshot(1, "Recovered"), TestContext.Current.CancellationToken);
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
    public void GeneratedBodyRoundTripsAndNewIndexesUseSchema6()
    {
        using var fixture = new StoreFixture();
        var snapshot = WithGeneratedBody(fixture.Snapshot(1, "Before"), "public class Generated { } // café 😀\n");
        using (var writer = fixture.Writer())
        {
            Assert.Equal(6, writer.SchemaVersion);
            writer.WriteFull(snapshot, TestContext.Current.CancellationToken);
        }
        using var reader = fixture.Reader();
        var saved = reader.Snapshot();
        Assert.Equal(Assert.Single(snapshot.StoredGeneratedBodies), Assert.Single(saved.StoredGeneratedBodies));
        Assert.Equal(Assert.Single(snapshot.Files, file => file.Kind == IndexFileKinds.GeneratedSource),
            Assert.Single(saved.Files, file => file.Kind == IndexFileKinds.GeneratedSource));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    public void OlderIndexesRequireExplicitRebuildOnBothReadAndWrite(int schema)
    {
        using var fixture = new StoreFixture();
        Directory.CreateDirectory(Path.GetDirectoryName(fixture.IndexPath)!);
        using (var connection = IndexDatabase.Open(fixture.IndexPath, SqliteOpenMode.ReadWriteCreate))
        {
            IndexDatabase.Execute(connection, null, "PRAGMA journal_mode=WAL;");
            IndexDatabase.Create(connection, HarnessIdentity.WorkspaceId(fixture.Workspace), schema);
        }
        var header = File.ReadAllBytes(fixture.IndexPath);
        AssertCode("INDEX_SCHEMA_UPGRADE_REQUIRED", () => fixture.Writer());
        AssertCode("INDEX_SCHEMA_UPGRADE_REQUIRED", () => fixture.Reader());
        Assert.Equal(header,File.ReadAllBytes(fixture.IndexPath));
        File.WriteAllBytes(fixture.IndexPath + "-wal",[1,2,3]);
        File.WriteAllBytes(fixture.IndexPath + "-shm",[4,5,6]);
        using (var abandoned = IndexWriter.Open(fixture.Root, fixture.IndexPath, fixture.Workspace,true,null,true))
        {
            Assert.Equal(6,abandoned.SchemaVersion);
            AssertCode("INDEX_BUSY", () => fixture.Writer());
        }
        Assert.Equal(header,File.ReadAllBytes(fixture.IndexPath));
        Assert.Equal(new byte[]{1,2,3},File.ReadAllBytes(fixture.IndexPath + "-wal"));
        Assert.Equal(new byte[]{4,5,6},File.ReadAllBytes(fixture.IndexPath + "-shm"));
    }

    [Fact]
    public void ForeignDatabasesWithAnOlderUserVersionAreNotSharpDepsUpgradeCandidates()
    {
        using var fixture = new StoreFixture();
        Directory.CreateDirectory(Path.GetDirectoryName(fixture.IndexPath)!);
        using var db = IndexDatabase.Open(fixture.IndexPath,SqliteOpenMode.ReadWriteCreate);
        IndexDatabase.Execute(db,null,"PRAGMA user_version=5");
        AssertCode("INDEX_SCHEMA_UNSUPPORTED", () => IndexDatabase.InspectHeader(fixture.IndexPath));
        AssertCode("INDEX_SCHEMA_UNSUPPORTED", () => IndexWriter.Open(fixture.Root,fixture.IndexPath,fixture.Workspace,true,null,true));
        AssertCode("INDEX_SCHEMA_UNSUPPORTED", () => IndexDatabase.CheckIdentity(db,null,null));
    }

    [Theory]
    [InlineData(false, "INDEX_GENERATED_BODY_INVALID")]
    [InlineData(true, "INDEX_PACKAGE_BODY_INVALID")]
    public void StoredBodyValidationReportsStructuralErrorsBeforeIntegrityErrors(bool package, string code)
    {
        using var fixture = new StoreFixture();
        var token = TestContext.Current.CancellationToken;
        var snapshot = WithStoredBody(fixture.Snapshot(1, "Before"), "設定 🎮", package);
        var body = snapshot.Files[^1];
        IndexSnapshot WithFile(IndexFile replacement) => snapshot with { Files = [.. snapshot.Files.SkipLast(1), replacement] };
        var changed = WithFile(body with { ContentHash = new string('0', 64) });
        AssertCode(code, () => IndexSnapshotValidator.Validate(changed,token));
        AssertCode(code, () => IndexSnapshotValidator.Validate(WithFile(body with { Utf16Length = (int)body.ByteLength }),token));
        AssertCode("INDEX_INVALID_SNAPSHOT", () => IndexSnapshotValidator.Validate(changed with { Documents = [] },token));
        AssertCode("INDEX_INVALID_SNAPSHOT", () => IndexSnapshotValidator.Validate(changed with { GeneratedBodies = [], PackageBodies = [] },token));
        AssertCode("INDEX_INVALID_SNAPSHOT", () => IndexSnapshotValidator.Validate(WithFile(body with { Utf16Length = null }),token));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FailedCommitPreservesTheCommittedStoredBody(bool package)
    {
        using var fixture = new StoreFixture();
        using var writer = fixture.Writer();
        var original = WithStoredBody(fixture.Snapshot(1, "Before"), "public class Original { }\n", package);
        writer.WriteFull(original, TestContext.Current.CancellationToken);
        var pending = WithStoredBody(fixture.Snapshot(2, "After"), "public class Replacement { }\n", package);
        writer.BeforePublish = () => throw new InvalidOperationException("Injected publication failure.");
        var error = Assert.Throws<InvalidOperationException>(() => writer.WriteFull(pending, TestContext.Current.CancellationToken));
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
                new("2.0.0-preview.3", "1.0.0", "lithosharp-markdown/1", Hash("options")),
                [new("fixture-candidate", 1)]);
            return new(graph,
                [Manifest("src/App.cs", "code", _code), Manifest("readme.md", "markdown", Markdown)],
                [new(Document, "readme.md", "guide", Hash(Markdown), "scope", "2.0.0-preview.3", "1.0.0",
                    "lithosharp-markdown/1", Hash("options"), [new("section-local", "persisted:intro", "1:設定", Hash(Markdown))])],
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
