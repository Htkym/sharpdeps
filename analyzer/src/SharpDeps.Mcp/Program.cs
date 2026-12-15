namespace SharpDeps.Mcp;

using System.Buffers;
using System.Diagnostics;
using System.Reflection;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

public sealed partial class McpHost
{
    internal const string Instructions = """
        読み取り専用の環境でも、このサーバーから接続先のリポジトリを検索できます。
        Search the repository directly with these tools, even when shell commands are unavailable or the working directory is empty.
        Start with locate for keywords, paths, routes or documentation. Use inspect for known symbols and service registrations.
        Pass a returned #ID to inspect, read or relations. Use read for source lines, check_docs for links and sync with checkOnly for freshness.
        Cite repository-relative paths. Builds require permission.
        """;

    internal const int IdleMilliseconds = 8000;
    private const string Modern = "2026-07-28";
    private static readonly string Version = Assembly.GetEntryAssembly()!
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion.Split('+')[0];
    private static readonly JsonElement Empty = JsonElement.Parse("{}"u8);
    private readonly ArrayBufferWriter<byte> buffer = new(4096);
    private readonly Stream output;
    private bool modernSession;

    private Func<bool, ProcessStartInfo>? Launch { get; init; }
    private bool? WorkerMode { get; init; }
    private int Parent { get; init; }

    internal McpHost(Stream output) => this.output = output;

    public static Task<int> RunAsync(McpQueryAdapter adapter, CancellationToken token)
        => RunAsync(adapter, token, null);

    internal static async Task<int> RunAsync(McpQueryAdapter? adapter, CancellationToken token,
        Func<bool, ProcessStartInfo>? launch, bool? workerMode = null, int parent = 0)
    {
        using var input = new BoundedMcpInput(Console.OpenStandardInput());
        using var output = Console.OpenStandardOutput();
        var host = new McpHost(output) { Launch = launch, WorkerMode = workerMode, Parent = parent };
        await host.ServeAsync(input, adapter, token);
        return input.Session?.ExitCode(host.modernSession) ?? 0;
    }

    internal async Task ServeAsync(Stream input, McpQueryAdapter? adapter, CancellationToken token)
    {
        using var reader = new StreamReader(input, Encoding.UTF8, detectEncodingFromByteOrderMarks: false);
        using var session = CancellationTokenSource.CreateLinkedTokenSource(token);
        var calls = new Dictionary<string,(Task Task,CancellationTokenSource Cancellation)>();
        try
        {
            var count = 0L;
            modernSession = WorkerMode == true;
            if (Parent > 0)
                ((BoundedMcpInput)input).Session = new(Parent, Idle);
            bool Idle() => adapter!.Idle && calls.Values.All(call => call.Task.IsCompleted);

            while (true)
            {
                var next = reader.ReadLineAsync(session.Token).AsTask();
                while (Parent == 0 && WorkerMode.HasValue && count > 0 && !next.IsCompleted)
                {
                    try { await next.WaitAsync(TimeSpan.FromMilliseconds(IdleMilliseconds), session.Token); }
                    catch (TimeoutException)
                    {
                        if (!Idle()) continue;
                        var mode = modernSession ? "modern " : "legacy ";
                        await Console.Error.WriteLineAsync(mode + count.ToString(System.Globalization.CultureInfo.InvariantCulture));
                        break;
                    }
                }
                if (await next.WaitAsync(session.Token) is not { } line) break;
                count++;
                JsonElement request;
                try
                {
                    request = JsonElement.Parse(line, new() { AllowDuplicateProperties = false });
                    if (line.Contains("\\u", StringComparison.Ordinal)) ValidateEscapes(request);
                }
                catch (Exception error) when (error is JsonException or InvalidOperationException)
                {
                    Error(default, -32700, "Parse error");
                    continue;
                }

                if (request.ValueKind != JsonValueKind.Object || Text(request,"jsonrpc") != "2.0"
                    || Text(request,"method") is not { } method)
                {
                    Error(default, -32600, "Invalid request");
                    continue;
                }

                var args = request.TryGetProperty("params", out var parameters) ? parameters : Empty;
                if (!request.TryGetProperty("id", out var id))
                {
                    if (method == "notifications/cancelled" && args.ValueKind == JsonValueKind.Object
                        && args.TryGetProperty("requestId",out var cancelled) && Key(cancelled) is { } cancelKey)
                        calls.GetValueOrDefault(cancelKey).Cancellation?.Cancel();
                    continue;
                }
                if (Key(id) is not { } key)
                {
                    Error(default, -32600, "Request id must be a string or integer.");
                    continue;
                }
                if (args.ValueKind != JsonValueKind.Object)
                {
                    Error(id, -32602, "Expected a params object.");
                    continue;
                }

                var meta = args.TryGetProperty("_meta", out var value) ? value : Empty;
                var version = Text(meta, "io.modelcontextprotocol/protocolVersion");
                if (version != null && version != Modern)
                {
                    Error(id, -32022, "Unsupported protocol version", version);
                    continue;
                }
                if (version == null && (modernSession || method == "server/discover"))
                {
                    Error(id, -32602, "Include _meta.io.modelcontextprotocol/protocolVersion.");
                    continue;
                }
                var modern = version == Modern;
                if (modern && (!meta.TryGetProperty("io.modelcontextprotocol/clientCapabilities", out var caps)
                    || caps.ValueKind != JsonValueKind.Object))
                {
                    Error(id, -32602, "Include _meta.io.modelcontextprotocol/clientCapabilities.");
                    continue;
                }
                modernSession = modern;
                if (method == "tools/call")
                {
                    if (Launch != null)
                    {
                        await McpRelay.RunAsync(Launch, modern, line, reader, output, session.Token);
                        return;
                    }
                    await StartCall(args, id, key, modern);
                }
                else if (method == "tools/list")
                    Reply(id,modern,w =>
                    {
                        w.WritePropertyName("tools");
                        McpQueryAdapter.Tools.WriteTo(w);
                        if (modern) WriteCache(w);
                    });
                else if (method is "skills/list" or "skills/get" or "resources/read" or "resources/list"
                    or "resources/templates/list" or "resources/directory/read")
                    ServeSkill(method, args, id, modern);
                else if (method == "server/discover" || !modern && method == "initialize" && Text(args,"protocolVersion") != Modern)
                    Reply(id,modern,w =>
                    {
                        if (modern)
                        {
                            w.WriteStartArray("supportedVersions");
                            w.WriteStringValue(Modern);
                            w.WriteEndArray();
                            WriteCache(w);
                        }
                        else
                        {
                            w.WriteString("protocolVersion", Text(args,"protocolVersion") switch
                            {
                                "2024-11-05" or "2025-03-26" or "2025-06-18" => Text(args,"protocolVersion"),
                                _ => "2025-11-25"
                            });
                            WriteInfo(w,"serverInfo");
                        }
                        w.WriteStartObject("capabilities");
                        w.WriteStartObject("tools");
                        w.WriteBoolean("listChanged",false);
                        w.WriteEndObject();
                        w.WriteStartObject("resources");
                        w.WriteEndObject();
                        w.WriteStartObject("extensions");
                        w.WriteStartObject("io.modelcontextprotocol/skills");
                        w.WriteBoolean("directoryRead", true);
                        w.WriteEndObject();
                        w.WriteEndObject();
                        w.WriteEndObject();
                        w.WriteString("instructions",Instructions);
                    });
                else if (!modern && method == "ping")
                    Reply(id,false,_ => { });
                else
                    Error(id,-32601,"Method not found.");
            }
        }
        finally
        {
            await session.CancelAsync();
            try { await Task.WhenAll(calls.Values.Select(call => call.Task)); }
            finally { foreach (var call in calls.Values) call.Cancellation.Dispose(); }
        }

        async ValueTask StartCall(JsonElement args, JsonElement id, string key, bool modern)
        {
            if (Text(args, "name") is not { } name)
            {
                Error(id, -32602, "Expected a tool name.");
                return;
            }
            foreach (var completed in calls.Where(pair => pair.Value.Task.IsCompleted).ToArray())
            {
                calls.Remove(completed.Key);
                completed.Value.Cancellation.Dispose();
                await completed.Value.Task;
            }
            if (calls.Count >= 256 || calls.ContainsKey(key))
            {
                Error(id, -32600, "Too many pending calls or a duplicate request id.");
                return;
            }
            var cancellation = CancellationTokenSource.CreateLinkedTokenSource(session.Token);
            var arguments = args.TryGetProperty("arguments",out var supplied) ? supplied : Empty;
            var task = Task.Run(async () =>
            {
                try
                {
                    var result = await adapter!.CallAsync(name,arguments,cancellation.Token);
                    Reply(id,modern,w =>
                    {
                        w.WriteStartArray("content");
                        w.WriteStartObject();
                        w.WriteString("type","text");
                        w.WriteString("text",result.Text);
                        w.WriteEndObject();
                        w.WriteEndArray();
                        w.WriteBoolean("isError",result.Error);
                    },cancellation.Token);
                }
                catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
                catch (McpArgumentException error) { Error(id,-32602,error.Message, token:cancellation.Token); }
                catch (Exception error) when (error is not OutOfMemoryException)
                { Error(id,-32603,"Tool call failed.", token:cancellation.Token); }
            });
            calls.Add(key, (task,cancellation));
        }
    }

    private static void ValidateEscapes(JsonElement value)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.String:
                _ = value.GetString();
                break;
            case JsonValueKind.Array:
                foreach (var item in value.EnumerateArray()) ValidateEscapes(item);
                break;
            case JsonValueKind.Object:
                foreach (var item in value.EnumerateObject())
                {
                    _ = item.Name;
                    ValidateEscapes(item.Value);
                }
                break;
        }
    }

    private static string? Text(JsonElement obj,string key) => obj.ValueKind == JsonValueKind.Object &&
        obj.TryGetProperty(key,out var field) && field.ValueKind == JsonValueKind.String ? field.GetString() : null;

    private static string? Key(JsonElement id) => id.ValueKind switch
    {
        JsonValueKind.Number when id.TryGetInt64(out _) => id.GetRawText(),
        JsonValueKind.String => ":" + id.GetString(),
        _ => null
    };

    private static void WriteInfo(Utf8JsonWriter writer,string key)
    {
        writer.WriteStartObject(key);
        writer.WriteString("name","sharpdeps");
        writer.WriteString("title","SharpDeps .NET repository search");
        writer.WriteString("version",Version);
        writer.WriteEndObject();
    }

    private static void WriteCache(Utf8JsonWriter writer)
    {
        writer.WriteNumber("ttlMs",0);
        writer.WriteString("cacheScope","private");
    }

    private void Error(JsonElement id,int code,string message,string? requested = null,CancellationToken token = default) =>
        Reply(id,false,w =>
        {
            w.WriteNumber("code",code);
            w.WriteString("message",message);
            if (requested != null)
            {
                w.WriteStartObject("data");
                w.WriteString("requested",requested);
                w.WriteStartArray("supported");
                w.WriteStringValue(Modern);
                w.WriteEndArray();
                w.WriteEndObject();
            }
        },token,error:true);

    private void Reply(JsonElement id,bool modern,Action<Utf8JsonWriter> write,CancellationToken token = default,bool error = false)
    {
        lock (buffer)
        {
            if (token.IsCancellationRequested) return;
            buffer.ResetWrittenCount();
            using var writer = new Utf8JsonWriter(buffer,new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
            writer.WriteStartObject();
            writer.WriteString("jsonrpc","2.0");
            writer.WritePropertyName("id");
            if (id.ValueKind == JsonValueKind.Undefined) writer.WriteNullValue(); else id.WriteTo(writer);
            writer.WriteStartObject(error ? "error" : "result");
            write(writer);
            if (modern)
            {
                writer.WriteString("resultType","complete");
                writer.WriteStartObject("_meta");
                WriteInfo(writer,"io.modelcontextprotocol/serverInfo");
                writer.WriteEndObject();
            }
            writer.WriteEndObject();
            writer.WriteEndObject();
            writer.Flush();
            buffer.GetSpan(1)[0] = (byte)'\n';
            buffer.Advance(1);
            output.Write(buffer.WrittenSpan);
            output.Flush();
        }
    }
}
