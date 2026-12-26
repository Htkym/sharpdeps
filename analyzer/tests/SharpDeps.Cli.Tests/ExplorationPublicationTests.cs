namespace SharpDeps.Cli.Tests;

[Collection("markdown-index")]
public sealed class ExplorationPublicationTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData("utf-8", false)]
    [InlineData("utf-8", true)]
    [InlineData("utf-16", true)]
    [InlineData("utf-16BE", true)]
    [Trait("Category", "Integration")]
    public async Task EncodedSourcesKeepRawIdentityAndSearchableSourceRanges(string name, bool bom)
    {
        using var fixture = new Fixture();
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var text = File.ReadAllText(fixture.SourcePath) + "// 日本語 😀\r\n";
        var encoding = Encoding.GetEncoding(name);
        var bytes = (bom ? encoding.GetPreamble() : []).Concat(encoding.GetBytes(text)).ToArray();
        File.WriteAllBytes(fixture.SourcePath, bytes);
        await fixture.Restore(deadline.Token);
        var output = new StringWriter();
        Assert.Equal(0, await CliApplication.RunAsync(["sync", "--root", fixture.Root, "--target", "App.csproj", "--trusted"],
            output, new StringWriter(), deadline.Token));
        using var reader = fixture.Open();
        var snapshot = reader.Snapshot();
        var file = Assert.Single(snapshot.Files, file => file.RelativePath == Fixture.OriginalPath);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(), file.ContentHash);
        Assert.Equal(bytes.LongLength, file.ByteLength);
        Assert.Equal(text.Length + (bom ? 1 : 0), file.Utf16Length);
        Assert.Equal(bytes, File.ReadAllBytes(fixture.SourcePath));
        var count = Member(snapshot, "count");
        Assert.Contains(reader.Search("count"), hit => hit.NodeId == count);
        Assert.Equal(Fixture.OriginalField, Assert.Single(fixture.Read(reader, count)).Text);
        var body = IndexTools.Query(fixture.Root, fixture.Options.IndexPath, "read", JsonSerializer.SerializeToElement(new
        {
            workspaceUuid = fixture.Options.WorkspaceUuid, trusted = true, targets = new[] { "count" }
        }));
        Assert.Contains(Fixture.OriginalField, body);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BinaryInputsAreRejectedBeforePublication(bool bom)
    {
        using var fixture = new Fixture();
        var bytes = bom ? Encoding.Unicode.GetPreamble().Concat(Encoding.Unicode.GetBytes("binary\0text")).ToArray()
            : Encoding.UTF8.GetBytes("binary\0text");
        File.WriteAllBytes(Path.Combine(fixture.Root, "binary.md"), bytes);
        var failure = await Assert.ThrowsAsync<CliIndexException>(() => CliIndexer.BuildAsync(fixture.Options, null));
        Assert.Equal("CLI_ENCODING_UNSUPPORTED", failure.Code);
        Assert.False(File.Exists(fixture.Options.IndexPath));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ExclusiveIndexAndUpdatePublishWithoutStartingAnOwner()
    {
        using var fixture = new Fixture();
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        await fixture.Restore(cancellation.Token);
        long generation = 0;
        foreach (var command in new[] { "full", "change" })
        {
            File.AppendAllText(fixture.SourcePath, "\n");
            var output = new StringWriter();
            var arguments = new[] { "sync", "--json", "--root", fixture.Root, "--target", "App.csproj",
                "--trusted", "--timeout-seconds", "0", "--quiet" };
            Assert.Equal(0, await CliApplication.RunAsync(arguments, output, new StringWriter(), cancellation.Token));
            using var response = System.Text.Json.JsonDocument.Parse(output.ToString());
            var result = response.RootElement;
            using var reader = fixture.Open();
            Assert.Equal(++generation, reader.Snapshot().Graph.Generation);
            Assert.Equal(generation, result.GetProperty("epoch").GetInt64());
            Assert.Null(CoordinatorProtocol.Discover(fixture.Root, fixture.Options.IndexPath, fixture.Options.WorkspaceUuid));
            using var cancelled = new CancellationTokenSource();
            var progress = new CancelOnExtractionWriter(cancelled);
            File.AppendAllText(fixture.SourcePath, "\n");
            Assert.Equal(130, await CliApplication.RunAsync(arguments.Where(argument => argument != "--quiet").ToArray(),
                new StringWriter(), progress, cancelled.Token));
            Assert.True(progress.Started);
            using var afterCancellation = fixture.Open();
            Assert.Equal(generation, afterCancellation.Snapshot().Graph.Generation);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task MeasuredOwnerPublishesWithoutAddingMetricsToTheProtocol()
    {
        using var fixture = new Fixture();
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        await fixture.Restore(cancellation.Token);
        var directory = Path.Combine(fixture.Root, ".sharpdeps", "metrics");
        string[]? responseFields = null;
        foreach (var command in new[] { "full", "change" })
        {
            File.AppendAllText(fixture.SourcePath, "\n");
            using var stdout = new StringWriter();
            Assert.Equal(0, await CliApplication.RunAsync(["sync", "--json", "--root", fixture.Root, "--target", "App.csproj",
                "--trusted", "--quiet", "--metrics-directory", directory], stdout, new StringWriter(), cancellation.Token));
            using var response = System.Text.Json.JsonDocument.Parse(stdout.ToString());
            var result = response.RootElement;
            var fields = result.EnumerateObject().Select(p => p.Name).ToArray();
            responseFields ??= fields;
            Assert.Equal(responseFields, fields);
            Assert.DoesNotContain(fields, name => name.Contains("metrics", StringComparison.OrdinalIgnoreCase));
            output.WriteLine($"{command}: updateMode={result.GetProperty("syncMode").GetString()}");
        }
        var paths = Directory.GetFiles(directory, "*.jsonl");
        Assert.Equal(2, paths.Length);
        foreach (var path in paths)
        {
            var events = File.ReadLines(path).Select(line =>
            {
                using var document = System.Text.Json.JsonDocument.Parse(line);
                return document.RootElement.GetProperty("payload").Clone();
            }).ToArray();
            Assert.Equal("completed", events.Last().GetProperty("outcome").GetString());
            foreach (var phase in new[] { "index.build", "writer.verify-before-transaction" })
                Assert.Contains(events, e => e.GetProperty("type").GetString() == "phase" && e.GetProperty("phase").GetString() == phase);
            output.WriteLine("raw-metrics-start");
            output.WriteLine(File.ReadAllText(path));
            output.WriteLine("raw-metrics-end");
        }
        // A refused diagnostics destination must not prevent the next durable update.
        using var refused = new StringWriter();
        File.AppendAllText(fixture.SourcePath, "\n");
        Assert.Equal(0, await CliApplication.RunAsync(["sync", "--root", fixture.Root, "--target", "App.csproj",
            "--trusted", "--quiet", "--metrics-directory", fixture.Root], refused, new StringWriter(), cancellation.Token));
        Assert.Equal(2, Directory.GetFiles(directory, "*.jsonl").Length);
        using var reader = fixture.Open();
        Assert.Equal(3, reader.Snapshot().Graph.Generation);
    }

    private sealed class CancelOnExtractionWriter(CancellationTokenSource cancellation) : StringWriter
    {
        internal bool Started { get; private set; }
        public override Task WriteLineAsync(string? value)
        {
            if (value?.StartsWith("sharpdeps: exclusive extraction started", StringComparison.Ordinal) == true)
            {
                Started = true;
                cancellation.Cancel();
            }
            return base.WriteLineAsync(value);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task HttpGetLiteralSurvivesPublicationWithItsOwnSpanAndDeclaringMethod()
    {
        using var fixture = new Fixture(aspNet: true);
        const string source = """
            using Microsoft.AspNetCore.Mvc;
            public sealed class Api
            {
                // 😀 The declaration does not prove that MVC exposes this method.
                [HttpGet("items/{id}")]
                public string Read(int id) => id.ToString();
            }
            """;
        File.WriteAllText(fixture.SourcePath, source, Fixture.Utf8);
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var (built, saved) = await fixture.Publish(deadline.Token);
        var edge = Assert.Single(saved.Graph.Edges, edge => edge.HttpGetDeclaration is not null);
        Assert.Equal("attribute", edge.Kind);
        Assert.Equal("roslyn-declaration", edge.Producer);
        Assert.Equal(HarnessCertainty.Resolved, edge.Certainty);
        Assert.Equal(Assert.Single(built.Graph.Edges, before => before.Id == edge.Id), edge);
        var owner = Assert.Single(saved.Graph.Nodes, node => node.Id == edge.SourceNodeId);
        Assert.Equal(HarnessNodeKind.Member, owner.Kind);
        Assert.Equal("Read", owner.Name);
        Assert.Equal(edge.VariantId, Assert.Single(saved.Graph.SymbolOccurrences,
            occurrence => occurrence.Id == edge.SourceOccurrenceId).VariantId);
        var declaration = edge.HttpGetDeclaration!;
        Assert.Equal(HarnessHttpGetDeclarationState.Saved, declaration.State);
        Assert.Equal("items/{id}", declaration.Template);
        var span = Assert.IsType<HarnessRawSpan>(declaration.TemplateSpan);
        Assert.Equal("\"items/{id}\"", source.Substring(span.Start, span.Length));
        Assert.Equal("HttpGet", source.Substring(edge.Evidence!.RawSpan!.Value.Start, edge.Evidence.RawSpan.Value.Length));
        Assert.True(span.Start >= edge.Evidence.RawSpan.Value.End);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(fixture.SourcePath))).ToLowerInvariant(),
            edge.Evidence.ContentHash);
        Assert.DoesNotContain("attribute ", fixture.Calls("Read", "incoming"));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ExtensionBindingSurvivesPublicationAsMetadataOnTheSameCall()
    {
        using var fixture = new Fixture();
        File.WriteAllText(fixture.SourcePath, """
            using System.Collections.Generic;
            public static class Extensions
            {
                public static R Convert<T, R>(this IEnumerable<T> items, R result) => result;
            }
            public class Service
            {
                public string Run(List<int> items) => items.Convert("saved"); // 😀
            }
            """, Fixture.Utf8);
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var (built, saved) = await fixture.Publish(deadline.Token);
        var edge = Assert.Single(saved.Graph.Edges, edge => edge.ExtensionBinding is not null);
        Assert.Equal("calls", edge.Kind);
        Assert.Equal(Assert.Single(built.Graph.Edges, before => before.Id == edge.Id), edge);
        Assert.Equal(HarnessExtensionBindingState.Saved, edge.ExtensionBinding!.State);
        Assert.Contains("List<int>", edge.ExtensionBinding.ReceiverTypeDisplay!, StringComparison.Ordinal);
        Assert.Contains("Convert<int, string>", edge.ExtensionBinding.ConstructedMethodDisplay!, StringComparison.Ordinal);
        Assert.Equal("items.Convert(\"saved\")", fixture.EvidenceText(saved, edge));
        Assert.Contains("Convert", fixture.Calls("Run", "outgoing"));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckCombinesSavedArchitectureEvidenceAndKeepsDocumentationDefaults()
    {
        using var fixture = new Fixture(aspNet: true);
        File.WriteAllText(fixture.SourcePath, """
            using Microsoft.AspNetCore.Components;
            using Microsoft.AspNetCore.Mvc;
            using Microsoft.Extensions.DependencyInjection;
            using Microsoft.Extensions.Options;
            namespace Orders
            {
                public interface IRequest { }
                public interface IKeyed { }
                public interface IMixed { }
                public interface IMissing { }
                public sealed class Service : IRequest, IKeyed, IMixed { }
                public sealed class Config { }
                public class Consumer
                {
                    public Consumer(IRequest request, IMixed mixed, IOptions<Config> options) { }
                    [Inject] public IMissing Missing { get; set; }
                    [Inject] public Microsoft.Test.IPlatform Platform { get; set; }
                    [HttpGet("api/orders")] public void Get() { }
                }
                public class Primary([FromKeyedServices("blue")] IKeyed service) { }
                public class WithFactory(IRequest request, IServiceScopeFactory factory) { }
                public class NotInjected { public void Run(IRequest value) { } }
                public class Startup
                {
                    public void Configure(IServiceCollection services)
                    {
                        services.AddScoped<IRequest>(_ => new Service());
                        services.AddKeyedScoped<IKeyed, Service>("blue");
                        services.AddScoped<IMixed, Service>();
                        services.AddSingleton<IMixed, Service>();
                        services.AddSingleton<Consumer>();
                        services.AddSingleton<Primary>();
                        services.AddSingleton<WithFactory>();
                        services.AddSingleton<NotInjected>();
                    }
                }
            }
            namespace Microsoft.Test { public interface IPlatform { } }
            """, Fixture.Utf8);
        File.WriteAllText(Path.Combine(fixture.Root, "guide.md"), "# Orders\n\n[missing](lost.md)\n", Fixture.Utf8);
        var token = TestContext.Current.CancellationToken;
        await fixture.Publish(token);
        var legacy = await Run("check-docs");
        Assert.Equal("broken_link guide.md:3 lost.md" + Environment.NewLine + "issues: 1", legacy);
        Assert.Equal(legacy, await Run("check", "--checks", "docs"));
        Assert.Equal(legacy, IndexTools.Query(fixture.Root, fixture.Options.IndexPath, "check_docs",
            JsonSerializer.SerializeToElement(new { workspaceUuid = fixture.Options.WorkspaceUuid }), cancellationToken: token));
        var di = await Run("check", "--checks", "di");
        Assert.Contains("di_captive_dependency Singleton Orders.Consumer [#", di);
        Assert.Contains("captures Scoped Orders.IRequest [#", di);
        Assert.Contains("di_captive_dependency Singleton Orders.Primary [#", di);
        Assert.Contains("captures Scoped Orders.IKeyed [#", di);
        Assert.Contains($"(registered at {Fixture.OriginalPath}:", di);
        Assert.Contains("di_unregistered_interface Unregistered interface Orders.IMissing [#", di);
        Assert.Contains($"injected at {Fixture.OriginalPath}:", di);
        Assert.EndsWith("issues: 3", di);
        var routes = await Run("check-docs", "--checks", "routes");
        Assert.Contains("unlinked_route GET /api/orders [#", routes);
        Assert.Contains("unlinked_options Orders.Config [#", routes);
        Assert.EndsWith("issues: 2", routes);
        var all = await Run("check");
        Assert.Equal(await Run("check-docs", "--checks", "docs,cycles", "--checks", "di,routes"), all);
        Assert.EndsWith("issues: 6", all);

        async Task<string> Run(params string[] args)
        {
            using var result = new StringWriter();
            var exit = await CliApplication.RunAsync([..args, "--root", fixture.Root, "--json"], result, TextWriter.Null, token);
            Assert.True(exit == 0, result.ToString());
            return JsonElement.Parse(result.ToString()).GetProperty("text").GetString()!;
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ScopedRegistrationRolesSurvivePublicationWithoutBecomingCalls()
    {
        using var fixture = new Fixture(aspNet: true);
        const string site = "services.AddScoped<IWork, Worker>()";
        File.WriteAllText(fixture.SourcePath, """
            using Microsoft.Extensions.DependencyInjection;
            public interface IWork { }
            public sealed class Worker : IWork { }
            public sealed class Startup
            {
                public void Configure(IServiceCollection services) { services.AddScoped<IWork, Worker>(); } // 😀
            }
            """, new UTF8Encoding(true, true));
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var (built, saved) = await fixture.Publish(deadline.Token);
        var edge = Assert.Single(saved.Graph.Edges, e => e.Producer == "roslyn-di-registration");
        Assert.Equal("registers_scoped", edge.Kind);
        Assert.Equal("IWork", saved.Graph.Nodes.Single(node => node.Id == edge.SourceNodeId).Name);
        Assert.Equal("Worker", saved.Graph.Nodes.Single(node => node.Id == edge.TargetNodeId).Name);
        Assert.Equal(Assert.Single(built.Graph.Edges, before => before.Id == edge.Id), edge);
        Assert.Equal(HarnessCertainty.Resolved, edge.Certainty);
        Assert.Equal(site, fixture.EvidenceText(saved, edge));
        Assert.Equal(edge.VariantId, saved.Graph.SymbolOccurrences.Single(o => o.Id == edge.TargetOccurrenceId).VariantId);
        Assert.DoesNotContain("registers_scoped ", fixture.Calls("Worker", "incoming"));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task DeclarationMemberFactsSurvivePublicationAndRemainSeparateFromCalls()
    {
        using var fixture = new Fixture();
        File.WriteAllText(fixture.SourcePath, """
            namespace Demo;
            public interface IWork { int Run(); }
            public abstract class Base { public abstract int Run(); }
            public sealed class Cell : Base, IWork
            {
                public override int Run() => 1; // 😀
                int IWork.Run() => 2;
            }
            """, Fixture.Utf8);
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var (built, saved) = await fixture.Publish(deadline.Token);
        var overridden = Assert.Single(saved.Graph.Edges, edge => edge.Kind == "overrides");
        var implemented = Assert.Single(saved.Graph.Edges, edge => edge.Kind == "implements"
            && saved.Graph.Nodes.Any(node => node.Id == edge.TargetNodeId && node.Kind == HarnessNodeKind.Member));
        foreach (var edge in new[] { overridden, implemented })
        {
            Assert.Equal(Assert.Single(built.Graph.Edges, before => before.Id == edge.Id), edge);
            Assert.Equal(HarnessCertainty.Resolved, edge.Certainty);
            Assert.Equal("roslyn-declaration", edge.Producer);
            Assert.Equal("userSource", edge.Origin);
            Assert.Equal(edge.VariantId, Assert.Single(saved.Graph.SymbolOccurrences,
                occurrence => occurrence.Id == edge.SourceOccurrenceId).VariantId);
            Assert.Equal(edge.VariantId, Assert.Single(saved.Graph.SymbolOccurrences,
                occurrence => occurrence.Id == edge.TargetOccurrenceId).VariantId);
            Assert.Equal(edge.Kind == "overrides" ? "Run" : "IWork.", fixture.EvidenceText(saved, edge));
            Assert.Equal(HarnessNodeKind.Member, Assert.Single(saved.Graph.Nodes, node => node.Id == edge.TargetNodeId).Kind);
        }
        var calls = fixture.Calls("Demo.Cell.Run", "incoming");
        Assert.DoesNotContain("overrides ", calls);
        Assert.DoesNotContain("implements ", calls);

        var output = new StringWriter();
        var exit = await CliApplication.RunAsync(["relations", "--root", fixture.Root, "--symbol", "Demo.Cell.Run",
            "--edge-kind","overrides"],output,TextWriter.Null,deadline.Token);
        Assert.Equal(0,exit);
        Assert.Contains("overrides",output.ToString());

    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RoslynPublicationAndSavedSearchFollowTypedStateThroughEditRenameAndDelete()
    {
        using var fixture = new Fixture();
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(4));
        await fixture.Restore(deadline.Token);
        using var writer = IndexWriter.Open(fixture.Root, fixture.Options.IndexPath, fixture.Options.WorkspaceUuid, true);
        var initial = await Publish(null);
        using var originalPin = fixture.Open();
        var original = originalPin.Snapshot();
        var count = Member(original, "count");
        var changed = Member(original, "Changed");
        var retired = Member(original, "Retired");
        AssertRange(originalPin, count, Fixture.OriginalField, Fixture.OriginalPath);
        AssertRange(originalPin, changed, Fixture.OriginalEvent, Fixture.OriginalPath);

        Assert.DoesNotContain(original.Graph.Nodes.Where(node => node.Kind is HarnessNodeKind.Type or HarnessNodeKind.Member),
            node => node.Name.Contains(Fixture.SearchTerm, StringComparison.OrdinalIgnoreCase)
                || (node.Signature?.Contains(Fixture.SearchTerm, StringComparison.OrdinalIgnoreCase) ?? false));
        Assert.Contains(originalPin.Search(Fixture.SearchTerm), hit => hit.NodeId == count);
        fixture.Write(Fixture.EditedField, Fixture.EditedEvent, "Updated");
        var edited = await Publish(initial);
        using var editedPin = fixture.Open();
        var editedSnapshot = editedPin.Snapshot();
        Assert.Equal(count, Member(editedSnapshot, "count"));
        Assert.DoesNotContain(editedSnapshot.Graph.Nodes, node => node.Id == changed || node.Id == retired);
        var updated = Member(editedSnapshot, "Updated");
        AssertRange(editedPin, count, Fixture.EditedField, Fixture.OriginalPath);
        AssertRange(editedPin, updated, Fixture.EditedEvent, Fixture.OriginalPath);

        File.Move(fixture.SourcePath, Path.Combine(fixture.Root, Fixture.RenamedPath));
        var renamed = await Publish(edited);
        using var renamedPin = fixture.Open();
        var renamedSnapshot = renamedPin.Snapshot();
        Assert.DoesNotContain(renamedSnapshot.Files, file => !file.Deleted && file.RelativePath == Fixture.OriginalPath);
        Assert.Equal(count, Member(renamedSnapshot, "count"));
        AssertRange(renamedPin, count, Fixture.EditedField, Fixture.RenamedPath);
        AssertRange(renamedPin, updated, Fixture.EditedEvent, Fixture.RenamedPath);
        Assert.DoesNotContain(renamedPin.Search(Fixture.SearchTerm), hit => hit.NodeId == count || hit.NodeId == updated);
        Assert.Throws<FileNotFoundException>(() => fixture.Read(editedPin, count));

        File.Delete(Path.Combine(fixture.Root, Fixture.RenamedPath));
        var deleted = await Publish(renamed);
        using var deletedPin = fixture.Open();
        Assert.DoesNotContain(deletedPin.Snapshot().Files, file => !file.Deleted
            && file.RelativePath is Fixture.OriginalPath or Fixture.RenamedPath);
        Assert.DoesNotContain(deletedPin.Snapshot().Graph.Nodes, node => node.Id == count || node.Id == updated);
        Assert.Empty(fixture.Read(deletedPin, count));
        Assert.Throws<FileNotFoundException>(() => fixture.Read(renamedPin, count));
        Assert.Equal(1, originalPin.Snapshot().Graph.Generation);
        Assert.Equal(2, editedPin.Snapshot().Graph.Generation);
        Assert.Equal(3, renamedPin.Snapshot().Graph.Generation);
        Assert.Equal(4, deleted.Graph.Generation);

        async Task<IndexSnapshot> Publish(IndexSnapshot? previous)
        {
            var build = await CliIndexer.BuildForPublicationAsync(fixture.Options, previous, deadline.Token);
            Assert.Equal(previous is null ? 1 : previous.Graph.Generation + 1, build.Snapshot.Graph.Generation);
            Assert.Equal(HarnessCoverage.CompleteWithinScope, build.Snapshot.Graph.Coverage);
            writer.WriteFull(build.Snapshot, deadline.Token, build.VerifySelection);
            return build.Snapshot;
        }

        void AssertRange(IndexReader reader,string id,string expected,string path)
        {
            var declaration = Assert.Single(fixture.Read(reader, id));
            Assert.Equal(expected,declaration.Text);
            Assert.Equal(path,declaration.Path);
        }
    }

    private static string Member(IndexSnapshot snapshot, string name)
        => Assert.Single(snapshot.Graph.Nodes, node => node.Kind == HarnessNodeKind.Member && node.Name == name).Id;

    private sealed class Fixture : IDisposable
    {
        public static readonly UTF8Encoding Utf8 = new(false, true);
        private static readonly string Base = OperatingSystem.IsMacOS()
            ? "/private/tmp/sharpdeps-exploration-publication" : Path.Combine(Path.GetTempPath(), "sharpdeps-exploration-publication");
        public const string SearchTerm = "DiscoveryEvidence", OriginalPath = SearchTerm + ".cs", RenamedPath = "MovedEvidence.cs";
        public const string OriginalField = "public int count = 1, total = 2;";
        public const string EditedField = "public int count = 7, total = 8;";
        public const string OriginalEvent = "public event System.Action Changed, Retired;";
        public const string EditedEvent = "public event System.Action Updated;";
        public string Root { get; } = Path.Combine(Base, Guid.NewGuid().ToString("N"));
        public string SourcePath => Path.Combine(Root, OriginalPath);
        private string RestoreConfig => Root + ".restore.config";
        public CliIndexOptions Options { get; }

        public Fixture(bool aspNet = false)
        {
            Directory.CreateDirectory(Root);
            CliTests.PinRegisteredSdk(Root);
            var reference = aspNet ? "<ItemGroup><FrameworkReference Include=\"Microsoft.AspNetCore.App\" /></ItemGroup>" : "";
            File.WriteAllText(Path.Combine(Root, "App.csproj"),
                $"<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>{reference}</Project>", Utf8);
            File.WriteAllText(Path.Combine(Root, "Anchor.cs"), "public sealed class Anchor { }", Utf8);
            File.WriteAllText(RestoreConfig, "<configuration><packageSources><clear /></packageSources></configuration>", Utf8);
            Write(OriginalField, OriginalEvent, "Changed");
            var state = CliWorkspaceState.Open(Root, create: true);
            Options = new(Root, Path.Combine(Root, "App.csproj"), Path.Combine(Root, ".sharpdeps", "index.sqlite"),
                state.WorkspaceUuid, AllowSemanticReuse: true);
        }

        public void Write(string field, string declaredEvent, string eventName)
            => File.WriteAllText(SourcePath, "namespace Demo;\r\npublic sealed class Cell\r\n{\r\n"
                + field + "\r\n" + declaredEvent + "\r\npublic void Raise() => " + eventName + "?.Invoke();\r\n}\r\n", Utf8);

        public IndexReader Open() => IndexReader.Open(Options.IndexPath, Options.WorkspaceUuid);
        public string Calls(string symbol, string direction)
            => IndexTools.Query(Root, Options.IndexPath, "relations", JsonSerializer.SerializeToElement(new
            {
                workspaceUuid = Options.WorkspaceUuid, symbol, direction, edgeKinds = new[] { "calls" }
            }));

        public (string Text, string Path)[] Read(IndexReader reader, string id)
        {
            var snapshot = reader.Snapshot();
            return snapshot.Graph.SymbolOccurrences.Where(o => o.LogicalSymbolId == id)
                .SelectMany(o => o.Declarations ?? []).Select(location =>
                {
                    var file = snapshot.Files.Single(f => f.SourceId == location.SourceId);
                    var text = SharpDeps.Analysis.Core.Text.SourceTextEncoding.Decode(File.ReadAllBytes(Path.Combine(Root, file.RelativePath)));
                    var span = location.RawSpan!.Value;
                    return (text.Substring(span.Start, span.Length), file.RelativePath);
                }).ToArray();
        }

        public async Task<(IndexSnapshot Built, IndexSnapshot Saved)> Publish(CancellationToken token)
        {
            await Restore(token);
            var built = await CliIndexer.BuildForPublicationAsync(Options, null, token);
            using var writer = IndexWriter.Open(Root, Options.IndexPath, Options.WorkspaceUuid, true);
            built.Publish(writer, token);
            using var reader = Open();
            return (built.Snapshot, reader.Snapshot(token));
        }

        public string EvidenceText(IndexSnapshot saved, HarnessEdge edge)
        {
            var file = Assert.Single(saved.Files, file => file.SourceId == edge.Evidence!.SourceId);
            var bytes = File.ReadAllBytes(Path.Combine(Root, file.RelativePath));
            Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(bytes)), edge.Evidence!.ContentHash);
            var span = edge.Evidence.RawSpan!.Value;
            return Utf8.GetString(bytes).Substring(span.Start, span.Length);
        }

        public async Task Restore(CancellationToken token)
        {
            var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
            { WorkingDirectory = Root, UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true };
            start.Environment["MSBUILDDISABLENODEREUSE"] = "1";
            start.Environment["DOTNET_CLI_USE_MSBUILD_SERVER"] = "0";
            foreach (var argument in new[] { "restore", Options.Target, "--configfile", RestoreConfig, "--verbosity", "quiet" })
                start.ArgumentList.Add(argument);
            using var process = Process.Start(start) ?? throw new InvalidOperationException("Offline fixture restore did not start.");
            var output = process.StandardOutput.ReadToEndAsync();
            var errors = process.StandardError.ReadToEndAsync();
            try { await process.WaitForExitAsync(token); }
            finally { if (!process.HasExited) { process.Kill(entireProcessTree: true); await process.WaitForExitAsync(); } }
            Assert.True(process.ExitCode == 0, await output + await errors);
        }

        public void Dispose()
        {
            if (Path.GetDirectoryName(Path.GetFullPath(Root)) != Path.TrimEndingDirectorySeparator(Path.GetFullPath(Base))
                || Path.GetDirectoryName(Path.GetFullPath(RestoreConfig)) != Path.TrimEndingDirectorySeparator(Path.GetFullPath(Base)))
                throw new InvalidOperationException("Fixture cleanup escaped its temporary directory.");
            if (Directory.Exists(Root)) Directory.Delete(Root, recursive: true);
            File.Delete(RestoreConfig);
        }
    }
}
