namespace SharpDeps.Mcp;

using System.Text.Json;

public sealed class McpArgumentException(string message) : ArgumentException("MCP_ARGUMENT_INVALID: " + message);

public sealed partial class McpQueryAdapter
{
    internal static readonly JsonElement Tools = JsonElement.Parse("""
        [
            {"name": "locate", "title": "Search repository code and docs",
             "description": "リポジトリのコードと文書をシェルなしで検索。Search the connected .NET repository by keyword, symbol, file name or URL route, including Blazor and Razor components. Japanese Markdown matches can link to C# declarations. Returns paths, lines and #IDs.",
             "inputSchema": {"type": "object", "properties": {
                "queries": {"type": "array", "minItems": 1, "maxItems": 16, "items": {"type": "string", "minLength": 1, "maxLength": 1024}},
                "scope": {"type": "string", "enum": ["all", "code", "docs"], "description": "Defaults to all. docs may refresh the trusted Markdown index."},
                "includeTests": {"type": "boolean"},
                "limit": {"type": "integer", "minimum": 1, "maximum": 100}
            }, "additionalProperties": false, "required": ["queries"]}},
            {"name": "inspect", "title": "Inspect .NET symbols and dependencies",
             "description": "型やメソッドの宣言、実装、呼び出し元、DI 登録を調べます。Look up a C# symbol or #ID in the connected repository without shell access. For service interfaces, check implementations, dependency injection lifetimes and registration sites with file paths and line numbers.",
             "annotations": {"readOnlyHint": true},
             "inputSchema": {"type": "object", "properties": {
                "queries": {"type": "array", "minItems": 1, "maxItems": 4, "items": {"type": "string", "minLength": 1, "maxLength": 1024}},
                "includeBody": {"type": "boolean"},
                "includeTests": {"type": "boolean"},
                "maxChars": {"type": "integer", "minimum": 1, "maximum": 100000}
            }, "additionalProperties": false, "required": ["queries"]}},
            {"name": "relations", "description": "Trace the dependency graph in this repository. For a shortest path across methods, HTTP endpoints or SignalR hubs, pass symbol and to. For neighbors, use edgeKinds and depth (1 or 2).",
             "annotations": {"readOnlyHint": true},
             "inputSchema": {"type": "object", "properties": {
                "symbol": {"type": "string", "minLength": 1, "maxLength": 1024},
                "direction": {"type": "string", "enum": ["both", "incoming", "outgoing"]},
                "edgeKinds": {"type": "array", "minItems": 1, "maxItems": 20, "items": {"type": "string", "enum": ["implements", "inherits", "overrides", "calls", "instantiates", "registers_scoped", "registers_singleton", "registers_transient", "registers_hosted", "registers_http_client", "maps_route", "calls_endpoint", "uses_hub_context", "renders_component", "injects_service", "documents_symbol", "mentions_symbol", "type_use", "member_access", "contains"]}},
                "depth": {"type": "integer", "minimum": 1, "maximum": 2},
                "to": {"type": "string", "minLength": 1, "maxLength": 1024},
                "includeTests": {"type": "boolean"},
                "limit": {"type": "integer", "minimum": 1, "maximum": 256}
            }, "additionalProperties": false, "required": ["symbol"]}},
            {"name": "read", "description": "Read source code by symbol or #ID from the connected repository, with file paths and line numbers. Requires a trusted workspace.",
             "annotations": {"readOnlyHint": true},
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

    private static class Schema
    {
        internal static readonly Dictionary<string, JsonElement> Fields = Tools.EnumerateArray()
            .ToDictionary(t => t.GetProperty("name").GetString()!, t => t.GetProperty("inputSchema"));
    }

    public static void ValidateArguments(string operation, JsonElement request)
    {
        if (!Schema.Fields.TryGetValue(operation, out var schema))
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
