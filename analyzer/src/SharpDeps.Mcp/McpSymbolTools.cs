namespace SharpDeps.Mcp;

using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;

public sealed partial class McpQueryAdapter
{
    private static readonly Dictionary<string, Tool> Tools = SymbolTools().ToDictionary(t => t.Name);

    private static IEnumerable<Tool> SymbolTools()
    {
        yield return Tool("locate", "Find names, concepts or routes.", new()
        {
            ["queries"] = Strings(16), ["scope"] = Choice("all", "code", "docs"),
            ["includeTests"] = Flag(), ["limit"] = Integer(100)
        }, "queries");
        yield return Tool("inspect", "Outline, implementation bridge, callers and docs.", new()
        {
            ["queries"] = Strings(4), ["includeBody"] = Flag(), ["includeTests"] = Flag(), ["maxChars"] = Integer(100000)
        }, "queries");
        yield return Tool("relations", "Expand edges or find shortest paths to a symbol.", new()
        {
            ["symbol"] = Text(), ["direction"] = Choice("both", "incoming", "outgoing"),
            ["edgeKinds"] = Strings(20, Choice("implements", "inherits", "overrides", "calls", "instantiates",
                "registers_scoped", "registers_singleton", "registers_transient", "registers_hosted",
                "registers_http_client", "maps_route", "calls_endpoint", "uses_hub_context", "renders_component",
                "injects_service", "documents_symbol", "mentions_symbol", "type_use", "member_access", "contains")),
            ["depth"] = Integer(2), ["to"] = Text(), ["includeTests"] = Flag(), ["limit"] = Integer(256)
        }, "symbol");
        yield return Tool("read", "Read names or #IDs in a trusted workspace.", new()
        {
            ["targets"] = Strings(8), ["startLine"] = Integer(int.MaxValue), ["endLine"] = Integer(int.MaxValue),
            ["includeGenerated"] = Flag(), ["maxChars"] = Integer(100000)
        }, "targets");
        yield return Tool("check_docs", "Check Markdown links and symbols.", new()
        {
            ["pathPrefix"] = Text(), ["checkUnlinkedPublicTypes"] = Flag()
        });
        yield return Tool("sync", "Check freshness or run a trusted build.", new()
        {
            ["full"] = Flag(), ["checkOnly"] = Flag()
        });

        static JsonObject Text() => new() { ["type"] = "string", ["minLength"] = 1, ["maxLength"] = 1024 };
        static JsonObject Choice(params string[] choices) => new() { ["type"] = "string", ["enum"] = JsonSerializer.SerializeToNode(choices) };
        static JsonObject Integer(int max) => new() { ["type"] = "integer", ["minimum"] = 1, ["maximum"] = max };
        static JsonObject Flag() => new() { ["type"] = "boolean" };
        static JsonObject Strings(int max, JsonObject? item = null) => new()
        {
            ["type"] = "array", ["minItems"] = 1, ["maxItems"] = max, ["items"] = item ?? Text()
        };
        static Tool Tool(string name, string description, JsonObject properties, string? required = null)
        {
            var schema = new JsonObject { ["type"] = "object", ["properties"] = properties, ["additionalProperties"] = false };
            if (required is not null) schema["required"] = new JsonArray(required);
            return new Tool { Name = name, Description = description, InputSchema = JsonSerializer.SerializeToElement(schema) };
        }
    }

    public static void ValidateArguments(string operation, JsonElement request)
    {
        if (!Tools.TryGetValue(operation, out var tool))
            throw Invalid("Use locate, inspect, relations, read, check_docs or sync.");
        var schema = tool.InputSchema;
        var fields = schema.GetProperty("properties");
        foreach (var argument in request.EnumerateObject())
        {
            if (!fields.TryGetProperty(argument.Name, out var field))
                throw Invalid($"Allowed {operation} fields: {string.Join(", ", fields.EnumerateObject().Select(p => p.Name))}.");
            if (!Matches(argument.Value, field))
                throw Invalid($"{operation}.{argument.Name} must match {field}.");
        }
        if (schema.TryGetProperty("required", out var required) && !request.TryGetProperty(required[0].GetString()!, out _))
            throw Invalid($"{operation} requires {required[0]}.");
        if (request.TryGetProperty("startLine", out var start) && request.TryGetProperty("endLine", out var end)
            && start.GetInt32() > end.GetInt32())
            throw Invalid("startLine must be at most endLine.");
        if (request.TryGetProperty("full", out var full) && full.GetBoolean()
            && request.TryGetProperty("checkOnly", out var check) && check.GetBoolean())
            throw Invalid("Choose either full or checkOnly.");

        static McpProtocolException Invalid(string message) => new("MCP_ARGUMENT_INVALID: " + message, McpErrorCode.InvalidParams);

        static bool Matches(JsonElement value, JsonElement field) => field.GetProperty("type").GetString() switch
        {
            "string" => value.ValueKind == JsonValueKind.String && value.GetString() is { } text &&
                !string.IsNullOrWhiteSpace(text) && !text.Any(char.IsControl) &&
                (!field.TryGetProperty("maxLength", out var length) || text.Length <= length.GetInt32()) &&
                (!field.TryGetProperty("enum", out var choices) || choices.EnumerateArray().Any(choice => choice.GetString() == text)),
            "integer" => value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number) &&
                number >= field.GetProperty("minimum").GetInt32() && number <= field.GetProperty("maximum").GetInt32(),
            "boolean" => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
            "array" => value.ValueKind == JsonValueKind.Array && value.GetArrayLength() >= 1 &&
                value.GetArrayLength() <= field.GetProperty("maxItems").GetInt32() &&
                value.EnumerateArray().All(item => Matches(item, field.GetProperty("items"))),
            _ => false
        };
    }
}
