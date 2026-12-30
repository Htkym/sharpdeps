namespace SharpDeps.Mcp;

using System.Buffers;
using System.Reflection;
using System.Text.Encodings.Web;
using System.Text.Json;

public sealed partial class McpHost
{
    internal const string Instructions = """
        Start with one relations(mode="context_pack",symbol=...) for a symbol, route, file, heading or current #ID. For HTTP to SignalR, the client alone includes handlers and hubs. Cite evidenceSpan path:line and text. Read only missing lines. Use sync checkOnly for freshness. Ask before builds.
        """;

    private const string Modern = "2026-07-28";
    private static readonly string Version = (Assembly.GetEntryAssembly() ?? typeof(McpHost).Assembly)
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion.Split('+')[0];
    private static readonly JsonElement Empty = JsonElement.Parse("{}"u8);
    private readonly ArrayBufferWriter<byte> buffer = new(4096);
    private readonly Stream output;
    private readonly Task? preparation;
    internal bool ModernSession { get; private set; }
    private sealed record Call(Task Task, CancellationTokenSource Cancellation);

    internal McpHost(Stream output, Task? preparation = null, bool modernSession = false)
    {
        this.output = output;
        this.preparation = preparation;
        ModernSession = modernSession;
    }

    internal static async Task<int> RunAsync(McpQueryAdapter adapter, CancellationToken token,
        Func<(ReadOnlyMemory<byte>, bool)>? receive, Task? preparation = null)
    {
        var (pending, modernSession) = receive?.Invoke() ?? default;
        using var input = Console.OpenStandardInput();
        using var output = Console.OpenStandardOutput();
        var host = new McpHost(output, preparation, modernSession);
        await host.ServeAsync(input, adapter, token, pending);
        return 0;
    }

    internal async Task<ReadOnlyMemory<byte>> InitializeAsync(Stream input, CancellationToken token)
    {
        var reader = new BoundedMcpInput(input, default);
        await ReadCallAsync(reader, null, token, stopAfterList: true);
        return reader.Pending;
    }

    internal async Task<ReadOnlyMemory<byte>> ServeStartupAsync(Stream input, ReadOnlyMemory<byte> prefix,
        Func<bool> ready, Func<JsonElement, CancellationToken, (string Text, bool Error)> impact, CancellationToken token)
    {
        var reader = new BoundedMcpInput(input, prefix);
        while (!ready() && await ReadCallAsync(reader, null, token, stopWhenReady: ready) is { } call)
        {
            if (ready() || call.Name != "relations" || Text(call.Arguments, "mode") != "impact"
                || call.Arguments.TryGetProperty("gitDiff", out _)) return reader.Pending;
            try { McpQueryAdapter.ValidateArguments(call.Name, call.Arguments); }
            catch (McpArgumentException) { return reader.Pending; }
            if (reader.ReadAhead(token) is not { } next) return reader.Pending;
            using var query = CancellationTokenSource.CreateLinkedTokenSource(token);
            var task = Task.Run(() => impact(call.Arguments, query.Token), query.Token);
            await Task.WhenAny(next, task);
            if (next.IsCompleted)
            {
                await query.CancelAsync();
                try { await task; }
                catch (OperationCanceledException) when (query.IsCancellationRequested) { }
                await next;
                return reader.Pending;
            }
            ToolReply(call.Id, call.Modern, await task, token);
            reader.ConsumeLine();
            if (await next == 0) return default;
        }
        return reader.Pending;
    }

    internal async Task<ReadOnlyMemory<byte>> DiscoverAsync(Stream input, Func<string, JsonElement, string?> preflight,
        CancellationToken token)
    {
        var reader = new BoundedMcpInput(input, default);
        while (await ReadCallAsync(reader, null, token) is { } call)
        {
            try
            {
                McpQueryAdapter.ValidateArguments(call.Name, call.Arguments);
                if (preflight(call.Name, call.Arguments) is not { } error) return reader.Pending;
                ToolReply(call.Id, call.Modern, (error, true), token);
            }
            catch (McpArgumentException error) { Error(call.Id, -32602, error.Message); }
        }
        return default;
    }

    private sealed record ToolCall(string Name, JsonElement Arguments, JsonElement Id, string Key, bool Modern);

    private async ValueTask<ToolCall?> ReadCallAsync(BoundedMcpInput reader, Action<string>? cancel, CancellationToken token,
        bool stopAfterList = false, Func<bool>? stopWhenReady = null)
    {
        while (await reader.ReadLineAsync(token) is { } line)
        {
            if (stopWhenReady?.Invoke() == true) return null;
            JsonElement request;
            try
            {
                request = JsonElement.Parse(line.Span, new() { AllowDuplicateProperties = false });
                if (line.Span.IndexOf("\\u"u8) >= 0) ValidateEscapes(request);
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
                    cancel?.Invoke(cancelKey);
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
            if (version == null && (ModernSession || method == "server/discover"))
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
            ModernSession = modern;
            if (method == "tools/call")
            {
                if (Text(args, "name") is not { } name)
                {
                    Error(id, -32602, "Expected a tool name.");
                    continue;
                }
                var arguments = args.TryGetProperty("arguments", out var supplied) ? supplied : Empty;
                return new(name, arguments, id, key, modern);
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
            if (stopAfterList && method == "tools/list")
            {
                reader.ConsumeLine();
                return null;
            }
        }
        return null;
    }

    internal async Task ServeAsync(Stream input, McpQueryAdapter? adapter, CancellationToken token,
        ReadOnlyMemory<byte> pending = default, bool drain = false)
    {
        var reader = new BoundedMcpInput(input, pending);
        using var session = CancellationTokenSource.CreateLinkedTokenSource(token);
        var calls = new Dictionary<string,Call>();
        void Cancel(string key) => calls.GetValueOrDefault(key)?.Cancellation.Cancel();
        try
        {
            while (await ReadCallAsync(reader, Cancel, session.Token) is { } call)
                StartCall(call.Name, call.Arguments, call.Id, call.Key, call.Modern);
        }
        finally
        {
            if (!drain) await session.CancelAsync();
            try { await Task.WhenAll(calls.Values.Select(call => call.Task)); }
            finally { foreach (var call in calls.Values) call.Cancellation.Dispose(); }
        }

        void StartCall(string name, JsonElement arguments, JsonElement id, string key, bool modern)
        {
            foreach (var completed in calls)
            {
                if (!completed.Value.Task.IsCompleted) continue;
                calls.Remove(completed.Key);
                completed.Value.Cancellation.Dispose();
                completed.Value.Task.GetAwaiter().GetResult();
            }
            if (calls.Count >= 256 || calls.ContainsKey(key))
            {
                Error(id, -32600, "Too many pending calls or a duplicate request id.");
                return;
            }
            var cancellation = CancellationTokenSource.CreateLinkedTokenSource(session.Token);
            var task = ExecuteAsync(adapter!, name, arguments, id, modern, cancellation.Token);
            calls.Add(key, new(task,cancellation));
        }
    }

    internal static Task PrepareImpactAsync(McpQueryAdapter adapter, string symbol, CancellationToken token)
    {
        var arguments = $$"""{"mode":"impact","symbol":"{{JsonEncodedText.Encode(symbol)}}"}""";
        var request = System.Text.Encoding.UTF8.GetBytes(
            """{"jsonrpc":"2.0","id":0,"method":"tools/call","params":{"name":"relations","arguments":""" + arguments + "}}\n");
        return new McpHost(Stream.Null).ServeAsync(Stream.Null, adapter, token, request, drain: true);
    }

    private Task ExecuteAsync(McpQueryAdapter adapter, string name, JsonElement arguments, JsonElement id, bool modern,
        CancellationToken token) => Task.Run(async () =>
    {
        try
        {
            if (preparation != null && name == "relations" && Text(arguments, "mode") == "impact")
                await preparation.WaitAsync(token);
            var result = await adapter.DispatchAsync(name,arguments,token);
            ToolReply(id, modern, result, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (McpArgumentException error) { Error(id,-32602,error.Message, token:token); }
        catch (Exception error) when (error is not OutOfMemoryException)
        { Error(id,-32603,"Tool call failed.", token:token); }
    });

    private void ToolReply(JsonElement id, bool modern, (string Text, bool Error) result, CancellationToken token) =>
        Reply(id,modern,w =>
        {
            w.WriteStartArray("content");
            w.WriteStartObject();
            w.WriteString("type","text");
            w.WriteString("text",result.Text);
            w.WriteEndObject();
            w.WriteEndArray();
            w.WriteBoolean("isError",result.Error);
        },token);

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
