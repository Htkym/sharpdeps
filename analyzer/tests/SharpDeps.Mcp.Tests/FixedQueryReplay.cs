namespace SharpDeps.Mcp.Tests;

using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using SharpDeps.Analysis.Contracts.Harness;
using SharpDeps.Analysis.Core.Text;
using SharpDeps.Index;
using SharpDeps.Query;
using Xunit.Runner.InProc.SystemConsole;

internal sealed record ReplayCase(string Id, string Operation, JsonElement Arguments);
internal sealed record ReplayInput(string Root, string CliDll, string McpDll, string RepositoryRoot,
    IReadOnlyList<ReplayCase> Cases, bool Trusted = true, string Index = ".sharpdeps/index.sqlite");
internal sealed record ReplayObservation(string Id, JsonElement Payload, int ExitCode, bool IsError,
    int ResponseBytes, double CliWallMilliseconds, double McpWallMilliseconds);

internal static class FixedQueryReplay
{
    internal static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true };
    internal static string Dotnet => Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet";
    private static readonly UTF8Encoding Utf8 = new(false, true);

    public static async Task<int> Main(string[] args)
    {
        if (args is ["--replay-non-exiting-probe"])
        {
            await Console.Out.WriteLineAsync("ready");
            await Console.Out.FlushAsync();
            await Console.In.ReadToEndAsync();
            await Task.Delay(Timeout.InfiniteTimeSpan);
            return 0;
        }
        if (args is [var mode, var channel, var marker]
            && (mode is "--replay-output-limit-probe" or "--replay-output-limit-probe-immediate")
            && channel is "stdout" or "stderr")
        {
            if (mode == "--replay-output-limit-probe")
            {
                await Console.In.ReadToEndAsync();
            }
            File.WriteAllText(marker, Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
            using var output = channel == "stdout" ? Console.OpenStandardOutput() : Console.OpenStandardError();
            var bytes = new byte[17 * 1024 * 1024];
            await output.WriteAsync(bytes);
            await output.FlushAsync();
            return 0;
        }
        if (args is ["--replay-drain-probe"])
        {
            await Console.In.ReadToEndAsync();
            using var output = Console.OpenStandardOutput();
            var bytes = new byte[2 * 1024 * 1024];
            Array.Fill(bytes, (byte)'R');
            await output.WriteAsync(bytes);
            await output.FlushAsync();
            return 0;
        }
        if (args is not ["--fixed-query-replay", var inputPath, var outputPath])
        {
            return await ConsoleRunner.Run(args);
        }
        try
        {
            var input = JsonSerializer.Deserialize<ReplayInput>(File.ReadAllText(inputPath), Json)
                ?? throw new InvalidDataException("Replay manifest is missing.");
            using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(10));
            await RunAsync(input, outputPath, deadline.Token);
            return 0;
        }
        catch (Exception error)
        {
            await Console.Error.WriteLineAsync(error.ToString());
            return 1;
        }
    }

    internal static async Task<IReadOnlyList<ReplayObservation>> RunAsync(ReplayInput input, string directory,
        CancellationToken token)
    {
        if (Directory.Exists(directory))
        {
            throw new IOException("Use a new receipt directory; existing receipts are never overwritten.");
        }
        Directory.CreateDirectory(directory);
        try
        {
            return await RunCoreAsync(input, directory, token);
        }
        catch (Exception error)
        {
            WriteJson(Path.Combine(directory, "failure.json"), new { error = error.ToString() });
            WriteManifest(directory);
            throw;
        }
    }

    private static async Task<IReadOnlyList<ReplayObservation>> RunCoreAsync(ReplayInput input, string directory,
        CancellationToken token)
    {
        WriteJson(Path.Combine(directory, "input.json"), input);
        var indexPath = Path.GetFullPath(Path.Combine(input.Root, input.Index));
        using var state = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(input.Root, ".sharpdeps", "workspace.json")));
        var uuid = state.RootElement.GetProperty("workspaceUuid").GetGuid();
        IndexSnapshot snapshot;
        using (var reader = IndexReader.Open(indexPath, uuid, token))
        {
            snapshot = reader.Snapshot();
        }
        var originalIndexHash = Hash(File.ReadAllBytes(indexPath));
        var snapshotBytes = JsonSerializer.SerializeToUtf8Bytes(snapshot, QueryJson.Options);
        File.WriteAllBytes(Path.Combine(directory, "snapshot.json"), snapshotBytes);
        var git = await ReplayProcess.RunAsync(input.RepositoryRoot, "git", ["rev-parse", "HEAD", "HEAD^{tree}"], token);
        var status = await ReplayProcess.RunAsync(input.RepositoryRoot, "git", ["status", "--porcelain=v1"], token);
        Require(git.ExitCode == 0 && status.ExitCode == 0, "Repository identity could not be verified.");
        File.WriteAllBytes(Path.Combine(directory, "source-git.txt"), git.Stdout);
        File.WriteAllBytes(Path.Combine(directory, "source-status.txt"), status.Stdout);
        var sdk = await ReplayProcess.RunAsync(Environment.GetEnvironmentVariable("SHARPDEPS_REPLAY_SDK_HOME")
            ?? input.RepositoryRoot, Dotnet, ["--version"], token);
        Require(sdk.ExitCode == 0, "SDK identity could not be captured.");
        File.WriteAllBytes(Path.Combine(directory, "sdk-version.stdout"), sdk.Stdout);
        var hosts = new[] { input.CliDll, input.McpDll };
        var payloads = hosts.Select(path => new
        {
            entrypoint = Path.GetFullPath(path),
            files = Directory.GetFiles(Path.GetDirectoryName(path)!, "*", SearchOption.AllDirectories)
                .Order(StringComparer.Ordinal).Select(file => new
                {
                    path = Path.GetRelativePath(Path.GetDirectoryName(path)!, file),
                    bytes = new FileInfo(file).Length,
                    sha256 = Hash(File.ReadAllBytes(file))
                }).ToArray()
        }).ToArray();
        var requiredEngine = new[] { "SharpDeps.Cli.dll", "SharpDeps.Index.dll", "SharpDeps.Query.dll",
            "SharpDeps.Analysis.Contracts.dll", "SharpDeps.Analysis.Core.dll" };
        var sharedEngine = requiredEngine.Concat(payloads.SelectMany(payload => payload.files)
                .Select(file => file.path).Where(path => Path.GetFileName(path) == path
                    && path.StartsWith("SharpDeps.Analysis.", StringComparison.Ordinal) && path.EndsWith(".dll", StringComparison.Ordinal)))
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).Select(name =>
            {
                var cliFile = payloads[0].files.SingleOrDefault(file => file.path == name);
                var mcpFile = payloads[1].files.SingleOrDefault(file => file.path == name);
                return new
                {
                    name,
                    cliBytes = cliFile?.bytes,
                    mcpBytes = mcpFile?.bytes,
                    cliSha256 = cliFile?.sha256,
                    mcpSha256 = mcpFile?.sha256,
                    status = cliFile is null || mcpFile is null ? "missing"
                        : cliFile.bytes == mcpFile.bytes && cliFile.sha256 == mcpFile.sha256 ? "identical" : "different"
                };
            }).ToArray();
        WriteJson(Path.Combine(directory, "identity.json"), new
        {
            repositoryRoot = input.RepositoryRoot,
            commitAndTree = Utf8.GetString(git.Stdout).Trim().Split('\n'),
            dirtyStatusSha256 = Hash(status.Stdout),
            sourceIsClean = status.Stdout.Length == 0,
            snapshot = new
            {
                snapshot.Graph.WorkspaceId,
                snapshot.Graph.SnapshotId,
                snapshot.Graph.Generation,
                snapshot.Graph.Coverage,
                canonicalPayloadSha256 = Hash(snapshotBytes),
                indexPath,
                databaseSha256 = originalIndexHash
            },
            sourceManifest = snapshot.Files,
            variants = snapshot.Graph.Variants,
            workspaceStateSha256 = Hash(File.ReadAllBytes(Path.Combine(input.Root, ".sharpdeps", "workspace.json"))),
            sdk = Utf8.GetString(sdk.Stdout).Trim(),
            runtime = System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription,
            operatingSystem = System.Runtime.InteropServices.RuntimeInformation.OSDescription,
            processors = Environment.ProcessorCount,
            payloads,
            sharedEngine = new { status = sharedEngine.All(file => file.status == "identical") ? "identical" : "rejected", files = sharedEngine },
            settings = new[] { "global.json", "NuGet.Config", "analyzer/Directory.Build.props", "analyzer/Directory.Packages.props" }
                .Select(name => Path.Combine(input.RepositoryRoot, name)).Where(File.Exists)
                .Select(path => new { path, sha256 = Hash(File.ReadAllBytes(path)) }).ToArray(),
            queryContract = "v2"
        });
        Require(sharedEngine.All(file => file.status == "identical"),
            "CLI/MCP shared engine DLLs are missing or different; identity.json retains the payload comparison. No query host was started.");
        var hostArguments = new List<string> { input.McpDll, "--root", input.Root, "--index", input.Index };
        if (input.Trusted)
        {
            hostArguments.Add("--trusted");
        }
        WriteJson(Path.Combine(directory, "mcp-argv.json"), new { executable = Dotnet, arguments = hostArguments });
        await using var mcp = new ReplayProcess(input.Root, Dotnet, hostArguments);
        var sequence = 0;
        var observations = new List<ReplayObservation>();
        ReplayShutdown shutdown;
        try
        {
            await RpcAsync("initialize", new
            {
                protocolVersion = "2025-11-25",
                capabilities = new { },
                clientInfo = new { name = "sharpdeps-fixed-query-replay", version = "1" }
            }, "initialize");
            await NotifyAsync("notifications/initialized", new { }, "initialized");
            var listed = await RpcAsync("tools/list", new { }, "tools-list");
            using (var tools = JsonDocument.Parse(listed.Bytes))
            {
                var names = tools.RootElement.GetProperty("result").GetProperty("tools").EnumerateArray()
                    .Select(tool => tool.GetProperty("name").GetString()).ToHashSet(StringComparer.Ordinal);
                Require(names.SetEquals(["lookup","find_symbols","read_symbols","relations","check_docs"]), "Expected the read-only graph tools.");
            }
            foreach (var item in input.Cases)
            {
                Require(Regex.IsMatch(item.Id, "^[a-z0-9][a-z0-9-]{0,79}$", RegexOptions.CultureInvariant)
                    && input.Cases.Count(value => value.Id == item.Id) == 1, "Case IDs must be unique safe filenames.");
                var caseDirectory = Directory.CreateDirectory(Path.Combine(directory,item.Id)).FullName;
                var argv = Arguments(input,item);
                WriteJson(Path.Combine(caseDirectory,"cli-argv.json"),argv);
                var cli = await ReplayProcess.RunAsync(input.Root,Dotnet,argv,token);
                File.WriteAllBytes(Path.Combine(caseDirectory,"cli.stdout"),cli.Stdout);
                File.WriteAllBytes(Path.Combine(caseDirectory,"cli.stderr"),cli.Stderr);
                var rpc = await RpcAsync("tools/call",new { name=item.Operation,arguments=item.Arguments },item.Id+"/mcp");
                using var response = JsonDocument.Parse(rpc.Bytes);
                var result = response.RootElement.GetProperty("result");
                Require(!result.TryGetProperty("structuredContent",out _),"Read-only tool duplicated its result.");
                var text = result.GetProperty("content")[0].GetProperty("text").GetString()!;
                var isError = result.TryGetProperty("isError",out var flag) && flag.GetBoolean();
                var cliText = Utf8.GetString(cli.Stdout).TrimEnd('\r','\n');
                Require(cliText == text && isError == (cli.ExitCode != 0), "CLI/MCP payloads differ for " + item.Id);
                var observation = new ReplayObservation(item.Id,JsonSerializer.Deserialize<JsonElement>(text),
                    cli.ExitCode,isError,rpc.Bytes.Length,cli.WallMilliseconds,rpc.WallMilliseconds);
                observations.Add(observation);
                WriteJson(Path.Combine(caseDirectory,"receipt.json"),new { observation, cli.CpuMilliseconds,
                    mcpCpuMilliseconds=rpc.CpuMilliseconds, cliPid=cli.ProcessId, mcpPid=mcp.Id });
            }
        }
        finally
        {
            shutdown = await mcp.ShutdownAsync(TimeSpan.FromSeconds(45));
            WriteJson(Path.Combine(directory,"mcp-shutdown.json"),shutdown);
        }
        Require(shutdown.Graceful && shutdown.OwnedProcessesDrained && shutdown.Capture is not null,
            "MCP did not shut down with confirmed stream drain.");
        var host = shutdown.Capture!;
        File.WriteAllBytes(Path.Combine(directory,"mcp.stderr"),host.Stderr);
        File.WriteAllBytes(Path.Combine(directory,"mcp.trailing.stdout"),host.Stdout);
        Require(host.ExitCode == 0 && host.Stderr.Length == 0 && host.Stdout.Length == 0,"Unexpected MCP process exit or output.");
        Require(Hash(File.ReadAllBytes(indexPath)) == originalIndexHash,"The saved database changed during replay.");
        WriteJson(Path.Combine(directory,"summary.json"),new { cases=observations,indexUnchanged=true });
        WriteManifest(directory);
        return observations;

        async Task<(byte[] Bytes, double WallMilliseconds, double? CpuMilliseconds)> RpcAsync(string method, object parameters, string label)
        {
            var id = ++sequence;
            var request = Utf8.GetBytes(JsonSerializer.Serialize(new { jsonrpc = "2.0", id, method, @params = parameters }) + "\n");
            File.WriteAllBytes(Path.Combine(directory, label + ".request.json"), request);
            var clock = Stopwatch.StartNew();
            var cpu = mcp.CpuMilliseconds;
            await mcp.SendAsync(request, token);
            var bytes = await mcp.ReadLineAsync(token);
            File.WriteAllBytes(Path.Combine(directory, label + ".response.json"), bytes);
            using var response = JsonDocument.Parse(bytes);
            Require(response.RootElement.GetProperty("jsonrpc").GetString() == "2.0"
                && response.RootElement.GetProperty("id").GetInt32() == id, "Unexpected JSON-RPC stdout or response identity.");
            return (bytes, clock.Elapsed.TotalMilliseconds, mcp.CpuMilliseconds - cpu);
        }
        async Task NotifyAsync(string method, object parameters, string label)
        {
            var bytes = Utf8.GetBytes(JsonSerializer.Serialize(new { jsonrpc = "2.0", method, @params = parameters }) + "\n");
            File.WriteAllBytes(Path.Combine(directory, label + ".request.json"), bytes);
            await mcp.SendAsync(bytes, token);
        }
    }

    private static List<string> Arguments(ReplayInput input, ReplayCase item)
    {
        if (item.Operation is not ("lookup" or "find_symbols" or "read_symbols" or "relations" or "check_docs"))
            throw new InvalidDataException("Unknown graph operation.");
        var arguments = new List<string>{input.CliDll,item.Operation.Replace('_','-'),"--root",input.Root,"--index",input.Index};
        if (input.Trusted) arguments.Add("--trusted");
        foreach (var property in item.Arguments.EnumerateObject())
        {
            var flag = property.Name switch
            {
                "query" => "term", "queries" => "query-term", "kinds" => "node-kind", "variantId" => "variant",
                "edgeKinds" => "edge-kind", _ => JsonNamingPolicy.KebabCaseLower.ConvertName(property.Name)
            };
            if (property.Name == "ids")
                arguments.AddRange(["--ids",string.Join(',',property.Value.EnumerateArray().Select(v=>v.GetString()))]);
            else if (property.Value.ValueKind == JsonValueKind.Array)
                foreach (var value in property.Value.EnumerateArray()) arguments.AddRange(["--"+flag,value.GetString()!]);
            else arguments.AddRange(["--"+flag,property.Value.ValueKind == JsonValueKind.String
                ? property.Value.GetString()! : property.Value.GetRawText()]);
        }
        return arguments;
    }

    internal static void WriteJson(string path, object value) => File.WriteAllText(path, JsonSerializer.Serialize(value, Json), Utf8);
    internal static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    internal static void WriteManifest(string directory) => WriteJson(Path.Combine(directory, "artifact-manifest.json"),
        Directory.GetFiles(directory, "*", SearchOption.AllDirectories).Where(path => Path.GetFileName(path) != "artifact-manifest.json")
            .Order(StringComparer.Ordinal).Select(path => new
            {
                path = Path.GetRelativePath(directory, path),
                bytes = new FileInfo(path).Length,
                sha256 = Hash(File.ReadAllBytes(path))
            }).ToArray());
    private static void Require(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidDataException(message);
        }
    }
}
