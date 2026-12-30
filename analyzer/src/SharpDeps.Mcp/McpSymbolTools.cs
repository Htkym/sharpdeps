namespace SharpDeps.Mcp;

using System.Text.Json;

public sealed class McpArgumentException(string message) : ArgumentException("MCP_ARGUMENT_INVALID: " + message);

public sealed partial class McpQueryAdapter
{
    internal static readonly JsonElement Tools = JsonElement.Parse("""
        [
            {"name": "locate",
             "description": "Find concepts and unknown names. Use relations context_pack for exact headings or routes.",
             "inputSchema": {"type": "object", "properties": {
                "queries": {"type": "array", "minItems": 1, "maxItems": 16, "items": {"type": "string", "minLength": 1, "maxLength": 1024}},
                "scope": {"type": "string", "enum": ["all", "code", "docs"], "description": "Defaults to all. docs may refresh the trusted Markdown index."},
                "includeTests": {"type": "boolean"},
                "limit": {"type": "integer", "minimum": 1, "maximum": 100}
            }, "additionalProperties": false, "required": ["queries"]}},
            {"name": "inspect",
             "description": "宣言・実装・呼び出し元。Inspect C# or Blazor symbols, DI, calls_via_interface and linked docs.",
             "annotations": {"readOnlyHint": true},
             "inputSchema": {"type": "object", "properties": {
                "queries": {"type": "array", "minItems": 1, "maxItems": 8, "items": {"type": "string", "minLength": 1, "maxLength": 1024}},
                "includeBody": {"type": "boolean"},
                "includeDiagnostics": {"type": "boolean"},
                "includeTests": {"type": "boolean"},
                "maxChars": {"type": "integer", "minimum": 1, "maximum": 100000}
            }, "additionalProperties": false, "required": ["queries"]}},
            {"name": "relations", "description": "見出しやシンボルから根拠を一括取得。Trusted context_pack returns source, callers, DI, routes, tests, docs and gaps. change_impact omits code. Filter by edgeKinds. Use to for paths, impact for tests, diff for labels or TFM pairs.",
             "annotations": {"readOnlyHint": true},
             "inputSchema": {"type": "object", "properties": {
                "symbol": {"type": "string", "minLength": 1, "maxLength": 1024, "description": "Symbol, #ID or doc ID."},
                "mode": {"type": "string", "enum": ["neighbors", "shortest_path", "impact", "change_impact", "context_pack", "diff"]},
                "from": {"type":"string","maxLength":64},
                "tfm": {"type":"string","maxLength":96},
                "repos": {"type":"string","maxLength":128},
                "package": {"type":"string","maxLength":128},
                "project": {"type":"string","maxLength":1024},
                "candidate": {"type":"string","maxLength":1024},
                "history": {"type":"string","maxLength":512},
                "scope": {"type":"string","maxLength":1024},
                "trace": {"type":"string","maxLength":1024},
                "offset": {"type":"integer","minimum":0,"maximum":2147483647},
                "maxChars": {"type":"integer","minimum":1,"maximum":100000},
                "gitDiff": {"type": "string", "minLength": 1, "maxLength": 256},
                "symbols": {"type": "array", "minItems": 1, "maxItems": 64, "items": {"type": "string", "minLength": 1, "maxLength": 1024}},
                "direction": {"type": "string", "enum": ["both", "incoming", "outgoing"], "description":"neighbors or shortest_path only"},
                "edgeKinds": {"type": "array", "minItems": 1, "maxItems": 27, "items": {"type": "string", "enum": ["implements", "inherits", "overrides", "calls", "instantiates", "registers_scoped", "registers_singleton", "registers_transient", "registers_hosted", "registers_http_client", "maps_route", "calls_endpoint", "uses_hub_context", "renders_component", "injects_service", "documents_symbol", "mentions_symbol", "type_use", "member_access", "contains", "signature", "attribute", "binds_options", "calls_js", "serializes_polymorphic", "persists_entity", "links_doc", "intercepted_by"]}},
                "depth": {"type": "integer", "minimum": 1, "maximum": 2, "description":"neighbors only"},
                "to": {"type": "string", "minLength": 1, "maxLength": 1024},
                "includeTests": {"type": "boolean"},
                "limit": {"type": "integer", "minimum": 1, "maximum": 256}
            }, "additionalProperties": false}},
            {"name": "read", "description": "Read trusted source by symbol, #ID or file and line.",
             "annotations": {"readOnlyHint": true},
             "inputSchema": {"type": "object", "properties": {
                "targets": {"type": "array", "minItems": 1, "maxItems": 8, "items": {"type": "string", "minLength": 1, "maxLength": 1024}},
                "startLine": {"type": "integer", "minimum": 1, "maximum": 2147483647},
                "endLine": {"type": "integer", "minimum": 1, "maximum": 2147483647},
                "includeGenerated": {"type": "boolean"},
                "maxChars": {"type": "integer", "minimum": 1, "maximum": 100000}
            }, "additionalProperties": false, "required": ["targets"]}},
            {"name": "check_docs", "description": "Check Markdown or run a trusted policy.",
             "inputSchema": {"type": "object", "properties": {
                "checks": {"type": "array", "minItems": 1, "maxItems": 4, "items": {"type": "string", "enum": ["docs", "cycles", "di", "routes"]}},
                "pathPrefix": {"type": "string", "minLength": 1, "maxLength": 1024},
                "excludePrefixes": {"type": "array", "minItems": 1, "maxItems": 64, "items": {"type": "string", "minLength": 1, "maxLength": 1024}},
                "checkUnlinkedPublicTypes": {"type": "boolean"},
                "policy": {"type": "string", "maxLength": 1024}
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
        if (operation == "check_docs" && request.TryGetProperty("policy", out _) && request.EnumerateObject().Skip(1).Any())
            throw Invalid("Use policy alone or omit it to run the standard checks.");
        if (operation == "relations")
        {
            var mode = request.TryGetProperty("mode", out var m) ? m.GetString() : null;
            var to = request.TryGetProperty("to", out _);
            var symbol = request.TryGetProperty("symbol", out _);
            var symbols = request.TryGetProperty("symbols", out _);
            var git = request.TryGetProperty("gitDiff", out var reference);
            if (mode is "change_impact" or "context_pack" or "diff")
            {
                foreach (var field in request.EnumerateObject())
                {
                    var name = field.Name;
                    if (name is "mode" or "from" or "tfm" or "repos" or "package" or "project" or "candidate") continue;
                    if (mode == "diff" ? name is not ("to" or "limit")
                        : name is not ("symbol" or "maxChars" or "offset" or "limit" or "edgeKinds" or "history" or "scope" or "trace"))
                        throw Invalid($"Omit {name} for {mode}.");
                }
                if (request.TryGetProperty("history", out _) != request.TryGetProperty("scope", out _))
                    throw Invalid("Supply history and scope together.");
                if (mode == "diff" ? to && !request.TryGetProperty("from", out _) : !symbol)
                    throw Invalid(mode == "diff" ? "Use from with to." : $"Supply a symbol for {mode}.");
            }
            else if (request.EnumerateObject().Any(a => a.Name is "from" or "tfm" or "repos" or "package" or "maxChars" or "project" or "candidate" or "offset" or "history" or "scope" or "trace") ||
                request.TryGetProperty("edgeKinds", out var edges) && edges.EnumerateArray().Any(e => e.ValueEquals("intercepted_by")))
                throw Invalid("Use context_pack, change_impact or diff for comparison fields.");
            else if (mode == "impact")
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
