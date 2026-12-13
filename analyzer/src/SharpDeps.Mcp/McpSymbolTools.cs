namespace SharpDeps.Mcp;

using System.Text.Json;

public sealed class McpArgumentException(string message) : ArgumentException("MCP_ARGUMENT_INVALID: " + message);

public sealed partial class McpQueryAdapter
{
    internal static readonly JsonElement Tools = JsonElement.Parse("""
        [
            {"name": "locate", "description": "Search repository code and Markdown for C# names, Razor routes or Japanese and English concepts. Returns file locations.",
             "inputSchema": {"type": "object", "properties": {
                "queries": {"type": "array", "minItems": 1, "maxItems": 16, "items": {"type": "string", "minLength": 1, "maxLength": 1024}},
                "scope": {"type": "string", "enum": ["all", "code", "docs"]},
                "includeTests": {"type": "boolean"},
                "limit": {"type": "integer", "minimum": 1, "maximum": 100}
            }, "additionalProperties": false, "required": ["queries"]}},
            {"name": "inspect", "description": "Find declarations, interface implementations, DI registrations, callers and linked docs by symbol name or #ID.",
             "inputSchema": {"type": "object", "properties": {
                "queries": {"type": "array", "minItems": 1, "maxItems": 4, "items": {"type": "string", "minLength": 1, "maxLength": 1024}},
                "includeBody": {"type": "boolean"},
                "includeTests": {"type": "boolean"},
                "maxChars": {"type": "integer", "minimum": 1, "maximum": 100000}
            }, "additionalProperties": false, "required": ["queries"]}},
            {"name": "relations", "description": "Trace calls, HTTP routes, SignalR and dependency injection. Set to for a shortest path between symbols.",
             "inputSchema": {"type": "object", "properties": {
                "symbol": {"type": "string", "minLength": 1, "maxLength": 1024},
                "direction": {"type": "string", "enum": ["both", "incoming", "outgoing"]},
                "edgeKinds": {"type": "array", "minItems": 1, "maxItems": 20, "items": {"type": "string", "enum": ["implements", "inherits", "overrides", "calls", "instantiates", "registers_scoped", "registers_singleton", "registers_transient", "registers_hosted", "registers_http_client", "maps_route", "calls_endpoint", "uses_hub_context", "renders_component", "injects_service", "documents_symbol", "mentions_symbol", "type_use", "member_access", "contains"]}},
                "depth": {"type": "integer", "minimum": 1, "maximum": 2},
                "to": {"type": "string", "minLength": 1, "maxLength": 1024},
                "includeTests": {"type": "boolean"},
                "limit": {"type": "integer", "minimum": 1, "maximum": 256}
            }, "additionalProperties": false, "required": ["symbol"]}},
            {"name": "read", "description": "Read names or #IDs in a trusted workspace.",
             "inputSchema": {"type": "object", "properties": {
                "targets": {"type": "array", "minItems": 1, "maxItems": 8, "items": {"type": "string", "minLength": 1, "maxLength": 1024}},
                "startLine": {"type": "integer", "minimum": 1, "maximum": 2147483647},
                "endLine": {"type": "integer", "minimum": 1, "maximum": 2147483647},
                "includeGenerated": {"type": "boolean"},
                "maxChars": {"type": "integer", "minimum": 1, "maximum": 100000}
            }, "additionalProperties": false, "required": ["targets"]}},
            {"name": "check_docs", "description": "Check Markdown links and symbols.",
             "inputSchema": {"type": "object", "properties": {
                "pathPrefix": {"type": "string", "minLength": 1, "maxLength": 1024},
                "checkUnlinkedPublicTypes": {"type": "boolean"}
            }, "additionalProperties": false}},
            {"name": "sync", "description": "Check freshness or run a trusted build.",
             "inputSchema": {"type": "object", "properties": {
                "full": {"type": "boolean"},
                "checkOnly": {"type": "boolean"}
            }, "additionalProperties": false}}
        ]
        """u8);

    private static readonly Dictionary<string,JsonElement> Schemas = Tools.EnumerateArray()
        .ToDictionary(t => t.GetProperty("name").GetString()!, t => t.GetProperty("inputSchema"));

    public static void ValidateArguments(string operation, JsonElement request)
    {
        if (!Schemas.TryGetValue(operation, out var schema))
            throw Invalid("Use locate, inspect, relations, read, check_docs or sync.");
        if (request.ValueKind != JsonValueKind.Object) throw Invalid("Expected an arguments object.");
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

        static McpArgumentException Invalid(string message) => new(message);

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
