namespace SharpDeps.Cli.Tests;

using System.IO.Compression;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using Microsoft.CodeAnalysis;
using SharpDeps.Mcp;

public sealed partial class IncrementalSyncTests
{
    [Fact]
    public async Task SnapshotAnalysisUsesOnlyBoundOverloadsFromTheResolvedPackage()
    {
        var feed = Directory.CreateDirectory(Path.Combine(Root, ".feed")).FullName;
        string Package(string version, int defaultValue, string overload)
        {
            var path = Path.Combine(feed, $"Tools.{version}.nupkg");
            using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
            using (var writer = new StreamWriter(zip.CreateEntry("Tools.nuspec").Open()))
                writer.Write($"<package><metadata><id>Tools</id><version>{version}</version><authors>SharpDeps</authors><description>Test</description></metadata></package>");
            var syntax = CSharpSyntaxTree.ParseText($$"""
                namespace Tools;
                public readonly record struct Result(int Count);
                public static class Parser
                {
                    public static int Read(int value = {{defaultValue}}) => value;
                    public static int Read({{overload}} text) => 2;
                    public static Result Read(bool flag) => new Result(0);
                }
                """, cancellationToken: token);
            var packs = Path.GetFullPath("../../../packs/Microsoft.NETCore.App.Ref", RuntimeEnvironment.GetRuntimeDirectory());
            var runtime = Directory.EnumerateDirectories(packs, "11.0.*").Order(StringComparer.Ordinal).Last();
            var package = CSharpCompilation.Create("ToolModel", [syntax],
                [MetadataReference.CreateFromFile(Path.Combine(runtime, "ref/net11.0/System.Runtime.dll")),
                    MetadataReference.CreateFromFile(Path.Combine(runtime, "ref/net11.0/System.Collections.dll"))],
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
            using var output = zip.CreateEntry("lib/net11.0/ToolModel.dll").Open();
            var result = package.Emit(output, cancellationToken: token);
            Assert.True(result.Success, string.Join('\n', result.Diagnostics));
            return Path.GetRelativePath(Root, path);
        }
        var original = Package("1.0.0", 1, "string");
        var after = Package("2.0.0", 2, "char[]");
        File.WriteAllText(Path.Combine(Root, "App/App.csproj"), """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>
              <ItemGroup><PackageReference Include="Tools" Version="1.0.0" /></ItemGroup>
            </Project>
            """);
        File.WriteAllText(AppSourcePath, """
            using Tools;
            class App
            {
                int First() => Parser.Read();
                int Second() => Parser.Read("x");
                Result Third() => Parser.Read(false);
            }
            """);
        await OracleProcess.ExecuteAsync(Root, ["restore", options.Target, "--source", feed, "-p:NuGetAudit=false"], token,
            Path.Combine(Root, ".cache"));
        using var writer = OpenWriter();
        await PublishInitialAsync(writer, token);
        var identical = await Analyze("diff", "--package", "Tools", "--candidate", original);
        Assert.Empty(identical.GetProperty("changes").EnumerateArray());
        Assert.True(identical.GetProperty("completeness").GetProperty("unresolved").GetArrayLength() == 0, identical.GetRawText());
        var updated = await Analyze("diff", "--package", "Tools", "--candidate", after);
        var changes = updated.GetProperty("changes").EnumerateArray().ToArray();
        Assert.Equal(2, changes.Length);
        Assert.Contains(changes, row => row.GetProperty("change").GetString() == "removed" &&
            row.GetProperty("sourceCompatibility").GetString() == "review" &&
            row.GetProperty("binaryCompatibility").GetString() == "breaking");
        Assert.Contains(changes, row => row.GetProperty("change").GetString() == "defaultChanged" &&
            row.GetProperty("binaryCompatibility").GetString() == "compatible");
        Assert.All(changes, row =>
        {
            Assert.Equal("1.0.0", row.GetProperty("currentResolved").GetProperty("resolvedVersion").GetString());
            Assert.Equal("2.0.0", row.GetProperty("candidateApi").GetProperty("resolvedVersion").GetString());
        });
        Assert.Equal(["App.First", "App.Second"], updated.GetProperty("usages").EnumerateArray()
            .Select(i => i.GetProperty("symbol").GetString()).Order());
        var impact = await Analyze("context-pack", "M:Tools.Parser.Read(System.String)", "--package", "Tools", "--candidate", after);
        var items = impact.GetProperty("items");
        var call = Assert.Single(items.EnumerateArray(), item =>
            item.GetProperty("kind").GetString() == "calls" && item.GetProperty("symbol").GetString() == "App.Second");
        var index = call.GetProperty("changeIndex").GetInt32();
        Assert.Equal("removed", items[index].GetProperty("change").GetProperty("change").GetString());
        Assert.False(call.TryGetProperty("change", out _));
        var continued = await Analyze("context-pack", "M:Tools.Parser.Read(System.String)", "--package", "Tools",
            "--candidate", after, "--offset", "1");
        var resumed = continued.GetProperty("items")[0];
        Assert.Equal("App.Second", resumed.GetProperty("symbol").GetString());
        Assert.Equal("removed", resumed.GetProperty("change").GetProperty("change").GetString());
        Assert.DoesNotContain("App.First", impact.GetRawText());
        using var error = new StringWriter();
        Assert.Equal(2, await CliApplication.RunAsync(["impact", "M:Tools.Parser.Typo", "--package", "Tools", "--candidate",
            after, "--trusted", "--root", Root, "--json"], error, TextWriter.Null, token));
        Assert.Contains("SYMBOL_NOT_FOUND", error.ToString());
    }

    [Fact]
    public async Task SnapshotAnalysisFollowsPlatformCasingWithoutAcceptingDifferentReferenceBytes()
    {
        using var writer = await RestoreAndOpenWriterAsync();
        await PublishInitialAsync(writer, token);
        using var reader = IndexReader.Open(options.IndexPath, options.WorkspaceUuid, token);
        var snapshot = reader.Snapshot(token);
        var saved = snapshot.Projects.First();
        var recipe = ProjectCache.Headers(saved.BuildCache, token).Single().Recipe;
        var reference = recipe.References.First(r => r.Path.EndsWith("System.Runtime.dll", StringComparison.OrdinalIgnoreCase));
        var path = reference.Path.ToUpperInvariant();
        if (path == reference.Path) path = reference.Path.ToLowerInvariant();
        var variant = recipe with { References = [reference with { Path = path }] };
        var references = new PackageReferences();

        if (OperatingSystem.IsWindows())
            Assert.Single(references.Bind(Root, saved, variant, snapshot.ExternalInputs, token).References);
        else
            Assert.Throws<CliFailure>(() => references.Bind(Root, saved, variant, snapshot.ExternalInputs, token));

        var direct = recipe with { References = [reference] };
        var original = Assert.Single(references.Bind(Root, saved, direct, snapshot.ExternalInputs, token).References);
        var alias = recipe with { References = [reference with { Aliases = ["second"] }] };
        var aliased = Assert.Single(references.Bind(Root, saved, alias, snapshot.ExternalInputs, token).References);
        Assert.Equal(["second"], aliased.Properties.Aliases);
        Assert.Equal(reference.Aliases, original.Properties.Aliases);
        var forged = saved with { References = [new(reference.Path, 0, new string('0', 64), new FileInfo(reference.Path).Length)] };
        var rejected = Assert.Throws<CliFailure>(() => references.Bind(Root, forged, direct, snapshot.ExternalInputs, token));
        Assert.Equal("PACKAGE_REFERENCE_UNVERIFIED", rejected.Code);
    }

    [Fact]
    public void CompactEvidenceReferencesStayWithinTheCurrentResponse()
    {
        var analysis = new ImpactAnalysis([], [], [], TestContext.Current.CancellationToken);
        var span = new EvidenceSpan("local", "App/Orders.cs", 1, 1, "net11.0", new string('a', 64));
        var caller = new ImpactItem("calls", "App.保存", ResolutionKind.VerifiedStatic, span, Signature: "List<string> \"a\"");
        ImpactItem[] rows = [caller, caller with { EvidenceSpan = span with { StartLine = 2, EndLine = 2 } },
            caller with { EvidenceSpan = span with { Repo = "other" } }];
        JsonElement Page(int offset, bool compact) => JsonSerializer.SerializeToElement(
            analysis.Pack(rows, false, 16000, offset, 3, new(), compact), CliApplication.Json);
        var first = Page(0, true);
        var repeated = first[1].GetProperty("evidenceSpan");
        Assert.Equal(0, repeated.GetProperty("fileIndex").GetInt32());
        Assert.Equal(0, repeated.GetProperty("keyIndex").GetInt32());
        Assert.Equal(2, repeated.GetProperty("startLine").GetInt32());
        Assert.False(repeated.TryGetProperty("filePath", out _));
        Assert.False(repeated.TryGetProperty("canonicalKey", out _));
        Assert.Equal(span.FilePath, first[2].GetProperty("evidenceSpan").GetProperty("filePath").GetString());
        Assert.Equal(Page(0, false)[1].GetRawText(), Page(1, true)[0].GetRawText());
        var expected = JsonSerializer.Serialize(rows[..2], CliApplication.Json);
        string Limit(int budget) => JsonSerializer.Serialize(analysis.Pack(rows, false, budget, 0, 3, new()), CliApplication.Json);
        Assert.Equal(expected, Limit(expected.Length));
        Assert.Single(JsonElement.Parse(Limit(expected.Length - 1)).EnumerateArray());
    }

    [Fact]
    public async Task SnapshotAnalysisKeepsRepositoryOrderAndDetectsSameStampEditsInCachedConsumers()
    {
        using var first = new IncrementalSyncTests();
        using var second = new IncrementalSyncTests();
        foreach (var fixture in new[] { this, first, second })
        {
            using var writer = await fixture.RestoreAndOpenWriterAsync();
            await fixture.PublishInitialAsync(writer, token);
        }
        var host = CliArguments.Parse(["mcp", "--root", Root, "--trusted", "--repo", "z=" + first.Root, "--repo", "a=" + second.Root]);
        using var session = new AnalysisSession(host, CliWorkspace.Resolve(host));
        var request = CliArguments.Parse(["context-pack", "Library.Read", "--json"]);
        var saved = session.Run(request, token);
        Assert.Equal(saved, session.Run(request, token));
        var path = second.LibrarySourcePath;
        var stamp = File.GetLastWriteTimeUtc(path);
        second.WriteLibrary("1", 0);
        File.SetLastWriteTimeUtc(path, stamp);
        var changed = JsonElement.Parse(session.Run(request, token));
        var generations = changed.GetProperty("generations").EnumerateArray().ToArray();
        Assert.Equal(["local", "z", "a"], generations.Select(g => g.GetProperty("repo").GetString()));
        Assert.Equal(["fresh", "fresh", "stale"], generations.Select(g => g.GetProperty("freshness").GetString()));
        Assert.Contains("a:stale:Library/Library.cs",
            changed.GetProperty("completeness").GetProperty("unresolved").EnumerateArray().Select(i => i.GetString()));
    }

    [Fact]
    public async Task SnapshotAnalysisPinsGenerationsAndKeepsWarningsOutsideTheBudget()
    {
        File.WriteAllText(AppSourcePath, "class App { public void Run(int x) { } public void Run(string x) { } }");
        using var writer = await RestoreAndOpenWriterAsync();
        await PublishInitialAsync(writer, token);
        using var error = new StringWriter();
        Assert.Equal(2, await CliApplication.RunAsync(["context-pack", "App.Run", "--root", Root, "--trusted", "--json"],
            error, TextWriter.Null, token));
        var choices = JsonElement.Parse(error.ToString()).GetProperty("errors")[0].GetProperty("choices");
        Assert.Equal(2, choices.GetArrayLength());
        var key = choices[0].GetProperty("canonicalKey").GetString()!;
        var bound = await Analyze("context-pack", key, "--repos", "unknown", "--max-chars", "1");
        Assert.Contains("unknown:repository-not-registered", bound.GetProperty("completeness").GetRawText());
        var host = CliArguments.Parse(["mcp", "--root", Root, "--trusted"]);
        var context = CliWorkspace.Resolve(host);
        using var session = new AnalysisSession(host, context);
        var saved = new Lazy<AnalysisSession>(() => session);
        var request = JsonSerializer.SerializeToElement(new { mode = "context_pack", symbol = key });
        await using var adapter = new McpQueryAdapter((tool, input, cancel) =>
            CliApplication.CallAsync(host, context, tool, input, cancel, analysis: saved));
        var first = await adapter.CallAsync("relations", request, token);
        Assert.False(first.Error, first.Text);
        Assert.Equal((await Analyze("context-pack", key)).GetRawText(), first.Text);
        var resolved = new List<string>();
        foreach (var method in (await Analyze("locate", "App.Run")).GetProperty("results").EnumerateArray())
        {
            var reply = await adapter.CallAsync("relations", JsonSerializer.SerializeToElement(
                new { mode = "context_pack", symbol = "#" + method.GetProperty("sid").GetInt32() }), token);
            Assert.False(reply.Error, reply.Text);
            var declaration = Assert.Single(JsonElement.Parse(reply.Text).GetProperty("items").EnumerateArray());
            resolved.Add(declaration.GetProperty("evidenceSpan").GetProperty("canonicalKey").GetString()!);
        }
        Assert.Equal(choices.EnumerateArray().Select(c => c.GetProperty("canonicalKey").GetString()!).Order(), resolved.Order());
        var narrowed = await adapter.CallAsync("relations", JsonSerializer.SerializeToElement(
            new { mode = "context_pack", symbol = "Library.Read", edgeKinds = new[] { "calls" }, limit = 1 }), token);
        Assert.False(narrowed.Error, narrowed.Text);
        Assert.Single(JsonElement.Parse(narrowed.Text).GetProperty("items").EnumerateArray());
        var diff = await adapter.CallAsync("relations", JsonElement.Parse("""{"mode":"diff","tfm":"net10.0..net11.0"}"""), token);
        Assert.False(diff.Error, diff.Text);
        Assert.Equal(first.Text, (await adapter.CallAsync("relations", request, token)).Text);
        File.WriteAllText(Path.Combine(Root, "App/New.cs"), """
            class Added { void Entry() { new App().Run(1); new App().Run("text"); } }
            """);
        Assert.Contains("local:new:App/New.cs", (await adapter.CallAsync("relations", request, token)).Text);
        using var executor = new CoordinatorExecutor(writer);
        await PublishOnceAsync(writer, executor);
        var next = await adapter.CallAsync("relations", request, token);
        Assert.False(next.Error, next.Text);
        Assert.Contains("Added.Entry", next.Text);
        var page = await adapter.CallAsync("relations", JsonSerializer.SerializeToElement(
            new { mode = "change_impact", symbol = key, offset = 1, limit = 1 }), token);
        var caller = Assert.Single(JsonElement.Parse(page.Text).GetProperty("items").EnumerateArray());
        Assert.Equal("Added.Entry", caller.GetProperty("symbol").GetString());
        Assert.False(caller.TryGetProperty("text", out _));
        var untrusted = CliArguments.Parse(["mcp", "--root", Root]);
        var denied = await CliApplication.CallAsync(untrusted, context, "relations", request, token);
        Assert.True(denied.Error);
        Assert.Contains("WORKSPACE_UNTRUSTED", denied.Text);
        await Assert.ThrowsAsync<McpArgumentException>(() => adapter.CallAsync("relations",
            JsonElement.Parse("""{"mode":"context_pack","symbol":"App","repo":"outside=/tmp"}"""), token).AsTask());
    }

    [Fact]
    public async Task SnapshotLabelsKeepTheirOriginalGitIdentityAcrossTheFirstCommit()
    {
        Task Git(params string[] args) => CliMarkdownInputTests.RunGit(Root, args);
        File.WriteAllText(Path.Combine(Root, ".gitignore"), ".sharpdeps/\nbin/\nobj/\n");
        await Git("init", "-q");
        await Git("add", ".");
        using var writer = OpenWriter();
        await PublishInitialAsync(writer, token);
        var original = await Analyze("snapshot", "local");
        Assert.False(original.TryGetProperty("commit", out _));
        await Git("-c", "user.name=Fixture", "-c", "user.email=test@example.invalid", "-c", "commit.gpgsign=false", "commit", "-qm", "base");
        var committed = await Analyze("snapshot", "base");
        Assert.Equal(original.GetProperty("snapshotId").GetString(), committed.GetProperty("snapshotId").GetString());
        Assert.Equal(GitDiffSeedExtractor.Git(Root, token, "rev-parse", "HEAD").Trim(), committed.GetProperty("commit").GetString());
        using var output = new StringWriter();
        Assert.Equal(2, await CliApplication.RunAsync(["snapshot", "local", "--root", Root, "--trusted", "--json"],
            output, TextWriter.Null, token));
        Assert.Contains("SNAPSHOT_ALREADY_EXISTS", output.ToString());
    }

    [Fact]
    public async Task SnapshotAnalysisRejectsOtherBuildsAndKeepsUnobservedStaticCallers()
    {
        Task Git(params string[] args) => CliMarkdownInputTests.RunGit(Root, args);
        async Task Save(string message)
        {
            await Git("add", ".");
            await Git("-c", "user.name=Fixture", "-c", "user.email=test@example.invalid", "-c", "commit.gpgsign=false", "commit", "-qm", message);
        }
        File.WriteAllText(Path.Combine(Root, ".gitignore"), ".sharpdeps/\nbin/\nobj/\n");
        await Git("init", "-q");
        await Save("base");
        File.WriteAllText(AppSourcePath, "class App { int Use() => Library.Read(); int Other() => Library.Read(); }");
        WriteLibrary("2", 0);
        await Save("related");
        File.AppendAllText(AppSourcePath, "\n");
        File.AppendAllText(LibrarySourcePath, "\n");
        for (var i = 0; i < 35; i++) File.WriteAllText(Path.Combine(Root, $"Change{i}.md"), "# Bulk");
        await Save("bulk");
        await Restore(token);
        await OracleProcess.ExecuteAsync(Root, ["build", options.Target, "--no-restore", "-v:q"], token);
        using var writer = OpenWriter();
        await PublishInitialAsync(writer, token);
        var commit = GitDiffSeedExtractor.Git(Root, token, "rev-parse", "HEAD").Trim();
        const string assembly = "App/bin/Debug/net11.0/App.dll";
        using var image = new PEReader(File.OpenRead(Path.Combine(Root, assembly)));
        var metadata = image.GetMetadataReader();
        var id = metadata.GetGuid(metadata.GetModuleDefinition().Mvid);
        const string trace = ".sharpdeps/observed.json";
        void Write(Guid mvid, string binary = assembly) => File.WriteAllText(Path.Combine(Root, trace), JsonSerializer.Serialize(new
        {
            source = "EventPipe", scope = "smoke", project = "App/App.csproj", tfm = "net11.0", assembly = binary, commit, mvid,
            observations = new[] { new { symbol = "M:App.Use", samples = 3 } }
        }));
        Write(id);
        var report = await Analyze("impact", "Library.Read", "--history", "HEAD~2..HEAD", "--scope", ".", "--trace", trace);
        var host = CliArguments.Parse(["mcp", "--root", Root, "--trusted"]);
        await using var adapter = new McpQueryAdapter((tool, input, cancel) =>
            CliApplication.CallAsync(host, CliWorkspace.Resolve(host), tool, input, cancel));
        await Assert.ThrowsAsync<McpArgumentException>(() => adapter.CallAsync("relations", JsonSerializer.SerializeToElement(new
        {
            mode = "change_impact", symbol = "Library.Read", history = "HEAD~2..HEAD", scope = ".", trace
        }), token).AsTask());
        var scoped = await Analyze("impact", "Library.Read", "--history", "HEAD~2..HEAD", "--scope", "Library/");
        Assert.DoesNotContain(scoped.GetProperty("items").EnumerateArray(), i => i.GetProperty("kind").GetString() == "history");
        var items = report.GetProperty("items").EnumerateArray().ToArray();
        Assert.Contains(items, item => item.GetProperty("kind").GetString() == "observation" &&
            item.GetProperty("symbol").GetString() == "App.Use" && item.GetProperty("observations").GetInt32() == 3);
        Assert.Contains(items, item => item.GetProperty("kind").GetString() == "calls" &&
            item.GetProperty("symbol").GetString() == "App.Other");
        var history = Assert.Single(items, item => item.GetProperty("kind").GetString() == "history");
        Assert.Equal("App/App.cs", history.GetProperty("symbol").GetString());
        Assert.Equal(1, history.GetProperty("commits").GetArrayLength());
        const string other = ".sharpdeps/App.dll";
        File.Copy(Path.Combine(Root, assembly), Path.Combine(Root, other));
        Write(id, other);
        Assert.Equal(4, await CliApplication.RunAsync(["impact", "Library.Read", "--trace", trace, "--root", Root, "--trusted"],
            TextWriter.Null, TextWriter.Null, token));
        Write(Guid.NewGuid());
        using var output = new StringWriter();
        Assert.Equal(4, await CliApplication.RunAsync(["impact", "Library.Read", "--trace", trace, "--root", Root, "--trusted"],
            output, TextWriter.Null, token));
        Assert.Contains("TRACE_BUILD_MISMATCH", output.ToString());

        Write(id);
        File.WriteAllText(Path.Combine(Root, "App/Untracked.cs"), "class Untracked { }");
        using var executor = new CoordinatorExecutor(writer);
        await PublishOnceAsync(writer, executor);
        Assert.Equal(4, await CliApplication.RunAsync(["impact", "Library.Read", "--trace", trace, "--root", Root, "--trusted"],
            TextWriter.Null, TextWriter.Null, token));
    }
}
