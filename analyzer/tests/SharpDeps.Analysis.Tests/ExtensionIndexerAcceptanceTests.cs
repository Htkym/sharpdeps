namespace SharpDeps.Analysis.Tests;

using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Xunit;

public sealed class ExtensionIndexerAcceptanceTests(ExtensionIndexerAcceptanceTests.SavedIndex index)
    : IClassFixture<ExtensionIndexerAcceptanceTests.SavedIndex>
{
    [Fact]
    public async Task FindsExtensionIndexerReadsAndWrites()
    {
        var extension = await index.FindIndexerAsync("public T this[T key]");
        var relations = await index.RelationsAsync(extension, "incoming");
        Assert.Collection(relations.OrderBy(Kind),
            read => index.AssertAccess(read, "reads", "ReadExtension", "bag[key]", extension),
            write => index.AssertAccess(write, "writes", "WriteExtension", "bag[key]", extension));
    }

    [Fact]
    public async Task LeavesOrdinaryArrayAndUnresolvedAccessUnbound()
    {
        var ordinary = await index.FindIndexerAsync("public int this[int key]");
        index.AssertAccess(Assert.Single(await index.RelationsAsync(ordinary, "incoming")),
            "reads", "ReadOrdinary", "ordinary[key]", ordinary);

        foreach (var name in new[] { "ReadArray", "ReadUnresolved" })
        {
            var caller = await index.FindAsync(name);
            Assert.Empty(await index.RelationsAsync(Assert.Single(caller), "outgoing"));
        }
    }

    private static string Kind(JsonElement relation) => relation.GetProperty("kind").GetString()!;

    public sealed class SavedIndex : IAsyncLifetime
    {
        private const string SourceName = "Indexers.cs";
        private readonly string scratch = Directory.CreateTempSubdirectory("sd-idx-").FullName;
        private string Workspace => Path.Combine(scratch, "fixture");
        private string Cli => Path.Combine(scratch, "cli", "SharpDeps.Cli.dll");
        private string Source => File.ReadAllText(Path.Combine(Workspace, SourceName));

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
            var result = await InvokeAsync("index", "--target", "Fixture.csproj", "--trusted", "--quiet");
            Assert.Equal(1, result.GetProperty("result").GetProperty("generation").GetInt32());
        }

        public ValueTask DisposeAsync()
        {
            Directory.Delete(scratch, recursive: true);
            return ValueTask.CompletedTask;
        }

        internal async Task<JsonElement> FindIndexerAsync(string declaration)
        {
            var indexers = await FindAsync("this");
            var start = Source.IndexOf(declaration, StringComparison.Ordinal);
            Assert.True(start >= 0);
            var item = Assert.Single(indexers, row => row.GetProperty("declarations").EnumerateArray().Any(location =>
                location.GetProperty("path").GetString() == SourceName
                && location.GetProperty("span").GetProperty("start").GetInt32() == start));
            Assert.Equal("this[]", item.GetProperty("name").GetString());
            return item;
        }

        internal async Task<JsonElement[]> FindAsync(string term)
        {
            var reply = await InvokeAsync("find-symbols", "--term", term, "--max-milliseconds", "30000");
            Assert.Equal(1, reply.GetProperty("snapshot").GetProperty("generation").GetInt32());
            return reply.GetProperty("items").EnumerateArray().ToArray();
        }

        internal async Task<JsonElement[]> RelationsAsync(JsonElement item, string direction)
        {
            var reply = await InvokeAsync("relations", "--ids", item.GetProperty("selector").GetString()!,
                "--project-id", item.GetProperty("projectId").GetString()!, "--variant", item.GetProperty("variantId").GetString()!,
                "--direction", direction, "--edge-kind", "reads", "--edge-kind", "writes", "--max-milliseconds", "30000");
            Assert.Equal(1, reply.GetProperty("snapshot").GetProperty("generation").GetInt32());
            var result = Assert.Single(reply.GetProperty("items").EnumerateArray());
            Assert.Equal("relations", result.GetProperty("outcome").GetString());
            return result.GetProperty("relations").EnumerateArray().ToArray();
        }

        internal void AssertAccess(JsonElement relation, string kind, string method, string access, JsonElement indexer)
        {
            var source = Source;
            var methodStart = source.IndexOf(method + "(", StringComparison.Ordinal);
            Assert.True(methodStart >= 0);
            var accessStart = source.IndexOf(access, methodStart, StringComparison.Ordinal);
            Assert.True(accessStart >= 0);
            Assert.Equal(kind, Kind(relation));
            Assert.Equal(method, relation.GetProperty("sourceName").GetString());
            Assert.Equal(indexer.GetProperty("selector").GetString(), relation.GetProperty("targetSelector").GetString());
            var evidence = relation.GetProperty("evidence");
            var declaration = Assert.Single(indexer.GetProperty("declarations").EnumerateArray());
            Assert.Equal(declaration.GetProperty("sourceId").GetString(), evidence.GetProperty("sourceId").GetString());
            Assert.Equal(declaration.GetProperty("contentHash").GetString(), evidence.GetProperty("contentHash").GetString());
            var span = evidence.GetProperty("rawSpan");
            Assert.Equal(accessStart, span.GetProperty("start").GetInt32());
            Assert.Equal(access.Length, span.GetProperty("length").GetInt32());
        }

        private async Task<JsonElement> InvokeAsync(params string[] args)
        {
            var text = await RunAsync(Workspace, [Cli, .. args, "--root", Workspace]);
            using var json = JsonDocument.Parse(text);
            Assert.Empty(json.RootElement.GetProperty("errors").EnumerateArray());
            return json.RootElement.Clone();
        }

        private static string RepositoryRoot([CallerFilePath] string sourcePath = "")
            => Environment.GetEnvironmentVariable("SHARPDEPS_TEST_REPOSITORY_ROOT")
                ?? Path.GetFullPath(Path.Combine(Path.GetDirectoryName(sourcePath)!, "..", "..", ".."));

        private static async Task<string> RunAsync(string directory, params string[] arguments)
        {
            var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
            {
                WorkingDirectory = directory,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            };
            foreach (var argument in arguments) start.ArgumentList.Add(argument);
            using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start dotnet.");
            var output = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEndAsync();
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(4));
            try
            {
                await process.WaitForExitAsync(timeout.Token);
            }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested)
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync();
                throw new TimeoutException($"dotnet {string.Join(' ', arguments)} timed out.");
            }
            var stdout = await output;
            var stderr = await error;
            Assert.True(process.ExitCode == 0, $"dotnet {string.Join(' ', arguments)} exited {process.ExitCode}:\n{stdout}\n{stderr}");
            return stdout;
        }
    }
}
