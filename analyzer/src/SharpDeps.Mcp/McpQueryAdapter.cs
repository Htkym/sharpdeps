namespace SharpDeps.Mcp;

using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using SharpDeps.Cli;
using SharpDeps.Query;

public sealed record McpHostOptions(string Root, string Index = ".sharpdeps/index.sqlite", bool Trusted = false, bool AllowMutations = false)
{
    public string? MetricsDirectory { get; init; }

    public static McpHostOptions Parse(string[] args)
    {
        string? root = null, index = null, metrics = null;
        var trusted = false; var mutations = false;
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--trusted" when !trusted: trusted = true; break;
                case "--allow-mutations" when !mutations: mutations = true; break;
                case "--root" when root is null: root = Value(); break;
                case "--index" when index is null: index = Value(); break;
                case "--metrics-directory" when metrics is null: metrics = Value(); break;
                default: throw new ArgumentException("MCP_HOST_ARGUMENT_INVALID");
            }
            string Value()
            {
                if (++i >= args.Length || args[i].Length is 0 or > 4096 || args[i].StartsWith("--", StringComparison.Ordinal)
                    || args[i].Any(char.IsControl)) throw new ArgumentException("MCP_HOST_ARGUMENT_INVALID");
                return args[i];
            }
        }
        if (root is null || !Path.IsPathFullyQualified(root) || mutations && !trusted)
            throw new ArgumentException("MCP_HOST_ARGUMENT_INVALID");
        return new(root, index ?? ".sharpdeps/index.sqlite", trusted, mutations) { MetricsDirectory = metrics };
    }
}

/// <summary>Delegates to the existing CLI/Query contract; never starts its own watcher or writer.</summary>
public sealed partial class McpQueryAdapter(McpHostOptions host) : IAsyncDisposable
{
    private readonly WarmGraphQuery warm = new();
    private readonly SemaphoreSlim slots = new(4, 4);
    private static readonly JsonElement MutationSchema = JsonDocument.Parse("""
        {
          "type":"object",
          "description":"Use target and optional selection fields, or use arguments by itself. The host fixes the workspace, index and trust.",
          "properties":{
            "target":{"type":"string","minLength":1,"maxLength":8192,"description":"Required for typed input. Path to a .sln, .slnx, .slnf or .csproj inside the host root."},
            "projects":{"type":"array","minItems":1,"maxItems":64,"items":{"type":"string","minLength":1,"maxLength":8192},"description":"Select .csproj paths inside the host root for a scoped index. Scoped freshness is unverified. Omit projects to index the target's default scope. .slnf targets are always scoped to the filter and required references; explicit projects must belong to the filter."},
            "configuration":{"type":"string","minLength":1,"maxLength":8192,"default":"Debug"},
            "platform":{"type":"string","minLength":1,"maxLength":8192},
            "targetFramework":{"type":"string","minLength":1,"maxLength":8192,"description":"Requested TFM, for example net10.0."},
            "arguments":{"type":"array","items":{"type":"string","maxLength":8192},"maxItems":192,"description":"CLI indexing flags and values. Omit root/index/trusted/quiet and metrics-directory."}
          },
          "examples":[{"target":"App.slnx","projects":["Api/Api.csproj","Services/Services.csproj"],"configuration":"Release"}],
          "additionalProperties":false
        }
        """).RootElement.Clone();

    public IList<Tool> ListTools()
    {
        var tools = SymbolTools().ToList();
        if (host.AllowMutations && host.Trusted)
            foreach (var name in new[] { "index", "update" })
                tools.Add(MakeTool(name, $"{(name == "index" ? "Create or replace a saved index" : "Update an existing saved index")} for the target. Select projects to bound extraction in a large workspace. May execute MSBuild/generators. Requires explicit authorization.", MutationSchema, readOnly: false));
        return tools;
    }

    private static Tool MakeTool(string name, string description, JsonElement schema, bool readOnly) => new()
    {
        Name = name, Description = description, InputSchema = schema,
        Annotations = new() { ReadOnlyHint = readOnly, DestructiveHint = !readOnly, OpenWorldHint = !readOnly }
    };

    public async ValueTask<CallToolResult> CallAsync(CallToolRequestParams request, CancellationToken token = default)
    {
        var mutation = request.Name is "index" or "update";
        if (request.Name is not ("lookup" or "check_docs" or "find_symbols" or "read_symbols" or "relations") && !(host.Trusted && host.AllowMutations && mutation))
            throw new McpProtocolException("MCP_TOOL_UNKNOWN", McpErrorCode.InvalidParams);
        List<string>? arguments = null;
        if (mutation)
        {
            arguments = [request.Name, "--root", host.Root, "--index", host.Index, "--quiet"];
            if (host.Trusted) arguments.Add("--trusted");
            AddMutationArguments(request, arguments);
            if (host.MetricsDirectory is { } directory)
                arguments.AddRange(["--metrics-directory", directory]);
        }
        if (!await slots.WaitAsync(0, token))
            throw new McpProtocolException("MCP_BUSY", McpErrorCode.InternalError);
        try
        {
            if (mutation)
            {
                var (exit, json) = await CliMutationProcess.RunAsync(arguments!.ToArray(), token);
                using var document = JsonDocument.Parse(json);
                return new()
                {
                    Content = [new TextContentBlock { Text = json }],
                    StructuredContent = document.RootElement.Clone(), IsError = exit != 0
                };
            }
            var input = JsonSerializer.SerializeToElement(request.Arguments ?? new Dictionary<string, JsonElement>(), McpGraphJson.Default.IDictionaryStringJsonElement);
            ValidateGraphArguments(request.Name, input);
            var result = CliApplication.GraphQuery(request.Name, input, host.Root, host.Index, host.Trusted, token,
                OperatingSystem.IsWindows() && request.Name is ("lookup" or "find_symbols" or "relations" or "check_docs") ?
                    (path, root, read, deadline) => warm.Query(path, root, request.Name, input, read, deadline) : null);
            return new() { Content = [new TextContentBlock { Text = result.Json.GetRawText() }],
                IsError = result.ExitCode != 0 && !(request.Name == "check_docs" && result.ExitCode == 1) };
        }
        finally { slots.Release(); }
    }

    private static void AddMutationArguments(CallToolRequestParams request, List<string> arguments)
    {
        if (request.Arguments is not { Count: > 0 } properties) return;
        if (properties.TryGetValue("arguments", out var values))
        {
            if (properties.Count != 1 || values.ValueKind != JsonValueKind.Array || values.GetArrayLength() > 192) throw Invalid();
            foreach (var value in values.EnumerateArray())
            {
                if (value.ValueKind != JsonValueKind.String || value.GetString() is not { } text
                    || text.Length is 0 or > 8192 || text.Any(char.IsControl)
                    || text is "--root" or "--index" or "--trusted" or "--quiet" or "--metrics-directory") throw Invalid();
                arguments.Add(text);
            }
            return;
        }

        if (!properties.ContainsKey("target")) throw Invalid();
        foreach (var (name, value) in properties)
        {
            if (name == "projects")
            {
                if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() is < 1 or > 64) throw Invalid();
                foreach (var project in value.EnumerateArray()) AddValue("--project", project);
                continue;
            }
            AddValue(name switch
            {
                "target" => "--target",
                "configuration" => "--configuration",
                "platform" => "--platform",
                "targetFramework" => "--tfm",
                _ => throw Invalid()
            }, value);
        }

        void AddValue(string option, JsonElement value)
        {
            if (value.ValueKind != JsonValueKind.String || value.GetString() is not { } text || string.IsNullOrWhiteSpace(text))
                throw Invalid();
            try { CliArguments.ValidateValue(text); }
            catch (CliFailure) { throw Invalid(); }
            arguments.Add(option);
            arguments.Add(text);
        }
    }

    private static McpProtocolException Invalid() => new("MCP_ARGUMENT_INVALID", McpErrorCode.InvalidParams);

    public ValueTask DisposeAsync()
    {
        warm.Dispose();
        slots.Dispose();
        return ValueTask.CompletedTask;
    }
}
