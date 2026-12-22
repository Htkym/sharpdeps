namespace SharpDeps.Mcp.Tests;

using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;

public sealed class FixedQueryReplayTests(ITestOutputHelper output)
{
    [Fact]
    public void UnavailableProcessCpuRemainsNullWithoutInvalidatingTheCapture()
    {
        using var unavailable = new System.Diagnostics.Process();
        var cpu = ReplayProcess.ReadCpuMilliseconds(unavailable);
        Assert.Null(cpu);
        var capture = new ReplayCapture([], [], 0, 1, cpu, 123);
        using var receipt = JsonDocument.Parse(JsonSerializer.Serialize(capture, FixedQueryReplay.Json));
        Assert.Equal(JsonValueKind.Null, receipt.RootElement.GetProperty("cpuMilliseconds").ValueKind);
        Assert.Equal(0, capture.ExitCode);
        Assert.Equal(1, capture.WallMilliseconds);
    }

    [Theory]
    [InlineData("different", "SharpDeps.Index.dll")]
    [InlineData("missing-cli", "SharpDeps.Analysis.Markdown.dll")]
    [InlineData("missing-mcp", "SharpDeps.Analysis.Markdown.dll")]
    [InlineData("missing-both", "SharpDeps.Analysis.Core.dll")]
    public async Task SharedEngineMismatchOrMissingDllRejectsBeforeStartingHosts(string fault, string name)
    {
        using var fixture = new ReplayFixture();
        var input = Input(fixture, [Case("must-not-run","read",new {targets=new[]{"Run"}})]);
        var cliDirectory = Path.Combine(fixture.Root, "payloads", "cli");
        var mcpDirectory = Path.Combine(fixture.Root, "payloads", "mcp");
        foreach (var payload in new[] { cliDirectory, mcpDirectory })
        {
            Directory.CreateDirectory(payload);
            foreach (var file in new[] { "SharpDeps.Cli.dll", "SharpDeps.Index.dll",
                "SharpDeps.Analysis.Contracts.dll", "SharpDeps.Analysis.Core.dll", "SharpDeps.Analysis.Markdown.dll" })
                File.WriteAllBytes(Path.Combine(payload, file), [1, 2, 3]);
        }
        File.WriteAllBytes(Path.Combine(mcpDirectory, "SharpDeps.Mcp.dll"), [1, 2, 3]);
        if (fault == "different")
            File.WriteAllBytes(Path.Combine(mcpDirectory, name), [1, 2, 4]);
        else
        {
            if (fault != "missing-cli")
                File.Delete(Path.Combine(mcpDirectory, name));
            if (fault != "missing-mcp")
                File.Delete(Path.Combine(cliDirectory, name));
        }
        var directory = ReceiptDirectory("engine-" + fault);
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => FixedQueryReplay.RunAsync(input with
        {
            CliDll = Path.Combine(cliDirectory, "SharpDeps.Cli.dll"),
            McpDll = Path.Combine(mcpDirectory, "SharpDeps.Mcp.dll")
        }, directory, deadline.Token));
        Assert.Contains("shared engine DLLs", error.Message, StringComparison.Ordinal);
        var identityBytes = File.ReadAllBytes(Path.Combine(directory, "identity.json"));
        using var identity = JsonDocument.Parse(identityBytes);
        var comparison = identity.RootElement.GetProperty("sharedEngine");
        Assert.Equal("rejected", comparison.GetProperty("status").GetString());
        var rejected = Assert.Single(comparison.GetProperty("files").EnumerateArray(), file => file.GetProperty("name").GetString() == name);
        Assert.Equal(fault == "different" ? "different" : "missing", rejected.GetProperty("status").GetString());
        if (fault == "different")
        {
            Assert.Equal(rejected.GetProperty("cliBytes").GetInt64(), rejected.GetProperty("mcpBytes").GetInt64());
            Assert.NotEqual(rejected.GetProperty("cliSha256").GetString(), rejected.GetProperty("mcpSha256").GetString());
        }
        else
            Assert.Equal(JsonValueKind.Null, rejected.GetProperty(fault == "missing-cli" ? "cliSha256" : "mcpSha256").ValueKind);
        if (fault == "missing-both")
            Assert.Equal(JsonValueKind.Null, rejected.GetProperty("cliSha256").ValueKind);
        Assert.True(File.Exists(Path.Combine(directory, "failure.json")));
        using var manifest = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(directory, "artifact-manifest.json")));
        var retainedIdentity = Assert.Single(manifest.RootElement.EnumerateArray(), file => file.GetProperty("path").GetString() == "identity.json");
        Assert.Equal(FixedQueryReplay.Hash(identityBytes), retainedIdentity.GetProperty("sha256").GetString());
        Assert.False(File.Exists(Path.Combine(directory, "mcp-argv.json")));
        Assert.False(Directory.Exists(Path.Combine(directory, "must-not-run")));
    }

    [Fact]
    public async Task MarkdownLocationsAndLinkTargetsAgreeAcrossCliAndMcp()
    {
        using var fixture = new ReplayFixture(documents: true);
        var results = await RunAsync(fixture, "markdown-v4", [
            Case("heading", "locate", new { queries = new[] { "設置" } }),
            Case("read", "read", new { targets = new[] { "Setup" } }),
            Case("check", "check_docs", new { })]);
        Assert.All(results, result => Assert.Equal(0, result.ExitCode));
        Assert.Contains("設置 & 😀", results[0].Payload);
        Assert.Contains("docs/usage.md:1-", results[0].Payload);
        Assert.Contains("docs/usage.md:8-", results[1].Payload);
        Assert.Contains("[missing](#Setup)", results[1].Payload);
        Assert.Contains("broken_link docs/usage.md:9 #Setup", results[2].Payload);
        Assert.Contains("issues: 1", results[2].Payload);
    }

    [Fact]
    public async Task GraphOperationsMatchAcrossProcessesAndReadWholeVerifiedDeclarations()
    {
        using var fixture = new ReplayFixture();
        var results = await RunAsync(fixture, "graph-v2", [
            Case("find", "locate", new { queries = new[] { "Run", "Utf16Le" }, limit = 4 }),
            Case("read", "read", new { targets = new[] { "Utf16Le" } }),
            Case("inspect", "inspect", new { queries = new[] { "Utf8" } }),
            Case("links", "relations", new { symbol = "Utf8", direction = "incoming" })]);
        Assert.All(results, r => Assert.Equal(0, r.ExitCode));
        Assert.Contains("Run", results[0].Payload);
        Assert.Contains("class Utf16Le", results[1].Payload);
        Assert.Contains("Utf8", results[2].Payload);
        Assert.Contains("facets", results[3].Payload);
        var denied = Assert.Single(await RunAsync(fixture, "untrusted",
            [Case("read", "read", new { targets = new[] { "Utf8" } })], false));
        Assert.True(denied.IsError);
        Assert.Contains("WORKSPACE_UNTRUSTED", denied.Payload);
    }

    private static ReplayCase Case(string id,string op,object args) => new(id,op,JsonSerializer.SerializeToElement(args));

    [Theory]
    [InlineData("stdout", "run")]
    [InlineData("stderr", "run")]
    [InlineData("stdout", "finish")]
    [InlineData("stderr", "finish")]
    [InlineData("stdout", "readline")]
    [InlineData("stderr", "readline")]
    public async Task OutputLimitFaultReclaimsChildWithoutWaitingForOuterDeadline(string channel, string waitMode)
    {
        var directory = ReceiptDirectory("output-limit-" + channel);
        Directory.CreateDirectory(directory);
        var marker = Path.Combine(directory, "child.pid");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var clock = System.Diagnostics.Stopwatch.StartNew();
        string[] arguments = [typeof(FixedQueryReplay).Assembly.Location,
            waitMode == "readline" ? "--replay-output-limit-probe-immediate" : "--replay-output-limit-probe", channel, marker];
        if (waitMode == "run")
        {
            await Assert.ThrowsAsync<InvalidDataException>(() => ReplayProcess.RunAsync(directory,
                FixedQueryReplay.Dotnet, arguments, deadline.Token));
        }
        else
        {
            await using (var process = new ReplayProcess(directory, FixedQueryReplay.Dotnet, arguments))
            {
                if (waitMode == "finish")
                {
                    await Assert.ThrowsAsync<InvalidDataException>(() => process.FinishAsync(deadline.Token));
                }
                else
                {
                    await Assert.ThrowsAsync<InvalidDataException>(() => process.ReadLineAsync(deadline.Token));
                }
            }
        }
        Assert.False(deadline.IsCancellationRequested);
        var processId = int.Parse(File.ReadAllText(marker), System.Globalization.CultureInfo.InvariantCulture);
        try
        {
            using var child = System.Diagnostics.Process.GetProcessById(processId);
            Assert.True(child.HasExited);
        }
        catch (ArgumentException)
        {
            // The owned process has already been reaped by the operating system.
        }
        FixedQueryReplay.WriteJson(Path.Combine(directory, "receipt.json"), new
        {
            channel,
            waitMode,
            processId,
            childReclaimed = true,
            captureLimitBytes = 16 * 1024 * 1024,
            attemptedBytes = 17 * 1024 * 1024,
            wallMilliseconds = clock.Elapsed.TotalMilliseconds,
            outerDeadlineReached = deadline.IsCancellationRequested
        });
        FixedQueryReplay.WriteManifest(directory);
        output.WriteLine("Output limit receipt: {0}", directory);
    }

    [Fact]
    public async Task NonExitingShutdownIsBoundedAndNeverReportedAsSuccessfulDrain()
    {
        var directory = ReceiptDirectory("non-exiting-shutdown");
        Directory.CreateDirectory(directory);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var process = new ReplayProcess(directory, FixedQueryReplay.Dotnet,
            [typeof(FixedQueryReplay).Assembly.Location, "--replay-non-exiting-probe"]);
        Assert.Equal("ready", Encoding.UTF8.GetString(await process.ReadLineAsync(deadline.Token)).Trim());
        var shutdown = await process.ShutdownAsync(TimeSpan.FromMilliseconds(100)).WaitAsync(deadline.Token);
        Assert.False(shutdown.Graceful);
        Assert.True(shutdown.Killed);
        Assert.True(shutdown.ProcessExited);
        Assert.False(shutdown.OwnedProcessesDrained);
        Assert.NotNull(shutdown.Error);
        Assert.Null(shutdown.Capture);
        Assert.False(deadline.IsCancellationRequested);
        FixedQueryReplay.WriteJson(Path.Combine(directory, "shutdown.json"), shutdown);
        FixedQueryReplay.WriteManifest(directory);
        output.WriteLine("Non-exiting shutdown receipts: {0}", directory);
    }

    [Fact]
    public async Task ProcessExitDrainsTrailingStdoutBeforeWaiting()
    {
        var directory = ReceiptDirectory("drain-probe");
        Directory.CreateDirectory(directory);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var process = new ReplayProcess(directory, FixedQueryReplay.Dotnet,
            [typeof(FixedQueryReplay).Assembly.Location, "--replay-drain-probe"]);
        var capture = await process.FinishAsync(deadline.Token);
        Assert.Equal(0, capture.ExitCode);
        Assert.Equal(2 * 1024 * 1024, capture.Stdout.Length);
        Assert.All(capture.Stdout, value => Assert.Equal((byte)'R', value));
        Assert.Empty(capture.Stderr);
        File.WriteAllBytes(Path.Combine(directory, "probe.stdout"), capture.Stdout);
        FixedQueryReplay.WriteJson(Path.Combine(directory, "receipt.json"), new
        {
            capture.ExitCode,
            stdoutBytes = capture.Stdout.Length,
            stdoutSha256 = FixedQueryReplay.Hash(capture.Stdout),
            capture.WallMilliseconds,
            capture.CpuMilliseconds,
            requirement = "A child writing trailing stdout larger than a pipe buffer must exit without waiting for the outer deadline."
        });
        FixedQueryReplay.WriteManifest(directory);
        output.WriteLine("Drain probe receipt: {0}", directory);
    }

    private async Task<IReadOnlyList<ReplayObservation>> RunAsync(ReplayFixture fixture, string label,
        IReadOnlyList<ReplayCase> cases, bool trusted = true)
    {
        var directory = ReceiptDirectory(label);
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var result = await FixedQueryReplay.RunAsync(Input(fixture, cases, trusted), directory, deadline.Token);
        using var identity = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(directory, "identity.json")));
        Assert.Equal("identical", identity.RootElement.GetProperty("sharedEngine").GetProperty("status").GetString());
        output.WriteLine("Replay receipts: {0}", directory);
        return result;
    }

    private static string ReceiptDirectory(string label)
        => Path.Combine(Environment.GetEnvironmentVariable("SHARPDEPS_REPLAY_ARTIFACT_ROOT")
            ?? Path.Combine(Path.GetTempPath(), "sharpdeps-fixed-query-receipts"), label + "-" + Guid.NewGuid().ToString("N"));

    private static ReplayInput Input(ReplayFixture fixture, IReadOnlyList<ReplayCase> cases, bool trusted = true)
    {
        var repository = Environment.GetEnvironmentVariable("SHARPDEPS_REPLAY_REPOSITORY_ROOT");
        if (repository is null)
        {
            var analyzer = new DirectoryInfo(AppContext.BaseDirectory);
            while (analyzer is not null && !File.Exists(Path.Combine(analyzer.FullName, "SharpDeps.Analyzer.slnx")))
                analyzer = analyzer.Parent;
            Assert.NotNull(analyzer);
            repository = analyzer.Parent!.FullName;
        }
        Assert.True(Path.IsPathFullyQualified(repository));
        Assert.True(File.Exists(Path.Combine(repository, "analyzer", "SharpDeps.Analyzer.slnx")));
        // The test project's executable references copy complete same-build hosts here, including isolated artifact builds.
        var cli = Path.Combine(AppContext.BaseDirectory, "SharpDeps.Cli.dll");
        var mcp = cli;
        Assert.True(File.Exists(cli), cli);
        Assert.True(File.Exists(mcp), mcp);
        return new(fixture.Root, cli, mcp, repository, cases, trusted);
    }
}
