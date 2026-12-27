namespace SharpDeps.Mcp;

using System.Text.Json;

public sealed class McpArgumentException(string message) : ArgumentException("MCP_ARGUMENT_INVALID: " + message);

public sealed partial class McpQueryAdapter
{
    internal static readonly JsonElement Tools = JsonElement.Parse("""
        [
            {"name": "locate", "title": "Search repository code and docs",
             "description": "名前が不明なら grep より先に使う。漢字1字、複合語、仕様用語、URL、ファイル名から Markdown と関連する C# 宣言を検索。Start here for concepts, routes or files. Returns paths, lines and #IDs.",
             "inputSchema": {"type": "object", "properties": {
                "queries": {"type": "array", "minItems": 1, "maxItems": 16, "items": {"type": "string", "minLength": 1, "maxLength": 1024}},
                "scope": {"type": "string", "enum": ["all", "code", "docs"], "description": "Defaults to all. docs may refresh the trusted Markdown index."},
                "includeTests": {"type": "boolean"},
                "limit": {"type": "integer", "minimum": 1, "maximum": 100}
            }, "additionalProperties": false, "required": ["queries"]}},
            {"name": "inspect", "title": "Inspect .NET symbols and dependencies",
             "description": "宣言・実装・呼び出し元。Inspect C# symbols or #IDs for combined Blazor .razor and .razor.cs declarations, impl_bridge with DI registration sites, calls_via_interface and linked Markdown. Use includeDiagnostics for saved changes.",
             "annotations": {"readOnlyHint": true},
             "inputSchema": {"type": "object", "properties": {
                "queries": {"type": "array", "minItems": 1, "maxItems": 8, "items": {"type": "string", "minLength": 1, "maxLength": 1024}},
                "includeBody": {"type": "boolean"},
                "includeDiagnostics": {"type": "boolean"},
                "includeTests": {"type": "boolean"},
                "maxChars": {"type": "integer", "minimum": 1, "maximum": 100000}
            }, "additionalProperties": false, "required": ["queries"]}},
            {"name": "relations", "description": "Filter neighbors with edgeKinds. Use symbol and to for shortest paths (8 hops). For affected tests, routes and docs use mode impact with symbols or trusted gitDiff.",
             "annotations": {"readOnlyHint": true},
             "inputSchema": {"type": "object", "properties": {
                "symbol": {"type": "string", "minLength": 1, "maxLength": 1024, "description": "Use symbol, symbols or gitDiff for impact."},
                "mode": {"type": "string", "enum": ["neighbors", "shortest_path", "impact"]},
                "gitDiff": {"type": "string", "minLength": 1, "maxLength": 256},
                "symbols": {"type": "array", "minItems": 1, "maxItems": 64, "items": {"type": "string", "minLength": 1, "maxLength": 1024}},
                "direction": {"type": "string", "enum": ["both", "incoming", "outgoing"]},
                "edgeKinds": {"type": "array", "minItems": 1, "maxItems": 27, "items": {"type": "string", "enum": ["implements", "inherits", "overrides", "calls", "instantiates", "registers_scoped", "registers_singleton", "registers_transient", "registers_hosted", "registers_http_client", "maps_route", "calls_endpoint", "uses_hub_context", "renders_component", "injects_service", "documents_symbol", "mentions_symbol", "type_use", "member_access", "contains", "signature", "attribute", "binds_options", "calls_js", "serializes_polymorphic", "persists_entity", "links_doc"]}},
                "depth": {"type": "integer", "minimum": 1, "maximum": 2},
                "to": {"type": "string", "minLength": 1, "maxLength": 1024},
                "includeTests": {"type": "boolean"},
                "limit": {"type": "integer", "minimum": 1, "maximum": 256}
            }, "additionalProperties": false}},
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
                "checks": {"type": "array", "minItems": 1, "maxItems": 4, "items": {"type": "string", "enum": ["docs", "cycles", "di", "routes"]}},
                "pathPrefix": {"type": "string", "minLength": 1, "maxLength": 1024},
                "excludePrefixes": {"type": "array", "minItems": 1, "maxItems": 64, "items": {"type": "string", "minLength": 1, "maxLength": 1024}},
                "checkUnlinkedPublicTypes": {"type": "boolean"}
            }, "additionalProperties": false}},
            {"name": "sync", "description": "Check freshness or run a trusted build.",
             "inputSchema": {"type": "object", "properties": {
                "full": {"type": "boolean"},
                "checkOnly": {"type": "boolean"}
            }, "additionalProperties": false}}
        ]
        """u8);

    public static void ValidateArguments(string operation, JsonElement request)
    {
        JsonElement schema = default;
        foreach (var tool in Tools.EnumerateArray())
        {
            if (!tool.GetProperty("name").ValueEquals(operation)) continue;
            schema = tool.GetProperty("inputSchema");
            break;
        }
        if (schema.ValueKind == JsonValueKind.Undefined)
            throw Invalid("Use locate, inspect, relations, read, check_docs or sync.");
        if (request.ValueKind != JsonValueKind.Object) throw Invalid("Expected an arguments object.");
        var fields = schema.GetProperty("properties");
        var impactFields = true;
        foreach (var argument in request.EnumerateObject())
        {
            var name = argument.Name;
            if (name is not ("mode" or "symbol" or "symbols" or "gitDiff" or "limit")) impactFields = false;
            if (!fields.TryGetProperty(name, out var field))
                throw Invalid($"Allowed {operation} fields: {string.Join(", ", fields.EnumerateObject().Select(p => p.Name))}.");
            if (!Matches(argument.Value, field))
                throw Invalid($"{operation}.{argument.Name} must match {field}.");
        }
        if (schema.TryGetProperty("required", out var required) && !request.TryGetProperty(required[0].GetString()!, out _))
            throw Invalid($"{operation} requires {required[0]}.");
        if (operation == "relations")
        {
            var mode = request.TryGetProperty("mode", out var m) ? m.GetString() : null;
            var to = request.TryGetProperty("to", out _);
            var symbol = request.TryGetProperty("symbol", out _);
            var symbols = request.TryGetProperty("symbols", out _);
            var git = request.TryGetProperty("gitDiff", out var reference);
            if (mode == "impact")
            {
                if ((symbol ? 1 : 0) + (symbols ? 1 : 0) + (git ? 1 : 0) != 1 || !impactFields ||
                    git && reference.GetString()!.StartsWith('-'))
                    throw Invalid("Use one of symbol, symbols or gitDiff and an optional limit. Git refs cannot start with '-'.");
            }
            else if (!symbol || symbols || git || mode == "shortest_path" && !to || mode == "neighbors" && to)
                throw Invalid("Use symbol for neighbors or symbol and to for shortest_path.");
        }
        if (request.TryGetProperty("startLine", out var start) && request.TryGetProperty("endLine", out var end)
            && start.GetInt32() > end.GetInt32())
            throw Invalid("startLine must be at most endLine.");
        if (request.TryGetProperty("full", out var full) && full.GetBoolean()
            && request.TryGetProperty("checkOnly", out var check) && check.GetBoolean())
            throw Invalid("Choose either full or checkOnly.");

        static McpArgumentException Invalid(string message) => new(message);

        static bool Matches(JsonElement value, JsonElement field)
        {
            switch (field.GetProperty("type").GetString())
            {
                case "string":
                    if (value.ValueKind != JsonValueKind.String || value.GetString() is not { } text ||
                        string.IsNullOrWhiteSpace(text) || field.TryGetProperty("maxLength", out var length) && text.Length > length.GetInt32())
                        return false;
                    foreach (var ch in text) if (char.IsControl(ch)) return false;
                    if (!field.TryGetProperty("enum", out var choices)) return true;
                    foreach (var choice in choices.EnumerateArray()) if (choice.ValueEquals(text)) return true;
                    return false;
                case "integer": return value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number) &&
                    number >= field.GetProperty("minimum").GetInt32() && number <= field.GetProperty("maximum").GetInt32();
                case "boolean": return value.ValueKind is JsonValueKind.True or JsonValueKind.False;
                case "array":
                    if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() < 1 ||
                        value.GetArrayLength() > field.GetProperty("maxItems").GetInt32()) return false;
                    var items = field.GetProperty("items");
                    foreach (var item in value.EnumerateArray()) if (!Matches(item, items)) return false;
                    return true;
                default: return false;
            }
        }
    }
}
