namespace SharpDeps.Mcp;

using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using ModelContextProtocol.Protocol;

public sealed partial class McpQueryAdapter
{
    private static IEnumerable<Tool> SymbolTools()
    {
        var ids = Strings(32, 128);
        var scope = new JsonObject { ["projectId"] = Text(128), ["variantId"] = Text(128) };
        yield return MakeTool("lookup", "Locate exact C# declarations with query or batch C# names with queries. at gives file:line in order. For Markdown use query=relative path, symbol=optional exact name. Bindings are [kind,certainty,origin,document line].",
            Schema(new() { ["query"] = Text(1024), ["queries"] = Strings(32, 1024), ["kind"] = JsonNode.Parse("""{"type":"string","enum":["Type","Member"]}"""),
                ["symbol"] = Text(1024), ["maxResults"] = Integer(100) }), true);
        yield return MakeTool("find_symbols", "Find code symbols and Markdown sections. Results are ranked separately for each term.",
            Schema(new() { ["query"] = Text(1024), ["queries"] = Strings(32, 1024), ["includeTests"] = Flag(),
                ["kinds"] = Strings(4, 16), ["pathPrefix"] = Text(1024), ["maxResultsPerQuery"] = Integer(100) }), true);
        var read = (JsonObject)scope.DeepClone();
        read["ids"] = ids.DeepClone();
        read["maxChars"] = Integer(1000000);
        yield return MakeTool("read_symbols", "Read hash-verified declarations or Markdown sections by saved ID. Requires source trust.",
            Schema(read, "ids"), true);
        scope["ids"] = ids;
        scope["direction"] = JsonNode.Parse("""{"type":"string","enum":["incoming","outgoing"]}""");
        scope["edgeKinds"] = Strings(32, 128);
        scope["includeTests"] = Flag();
        scope["includeCandidates"] = Flag();
        scope["maxResults"] = Integer(256);
        yield return MakeTool("relations", "Find one-hop code and document relations across projects.", Schema(scope, "ids"), true);
        yield return MakeTool("check_docs", "Report unresolved documentation references and broken links in the indexed generation.",
            Schema(new() { ["pathPrefix"] = Text(1024), ["checkUnlinkedPublicTypes"] = Flag() }), true);

        static JsonObject Text(int max) => new() { ["type"] = "string", ["minLength"] = 1, ["maxLength"] = max };
        static JsonObject Integer(int max) => new() { ["type"] = "integer", ["minimum"] = 1, ["maximum"] = max };
        static JsonObject Flag() => new() { ["type"] = "boolean" };
        static JsonObject Strings(int count, int size) => new() { ["type"] = "array", ["minItems"] = 1,
            ["maxItems"] = count, ["items"] = Text(size) };
        static JsonElement Schema(JsonObject properties, string? required = null)
        {
            var deadline = Integer(30000);
            deadline["default"] = 2000;
            properties["maxMilliseconds"] = deadline;
            var schema = new JsonObject { ["type"] = "object", ["properties"] = properties, ["additionalProperties"] = false };
            if (required is not null) schema["required"] = new JsonArray(required);
            return JsonSerializer.SerializeToElement(schema, McpGraphJson.Default.JsonObject);
        }
    }
    private static readonly IReadOnlyDictionary<string, JsonElement> GraphSchemas = SymbolTools()
        .ToDictionary(tool => tool.Name, tool => tool.InputSchema);

    private static void ValidateGraphArguments(string operation, JsonElement request)
    {
        var schema = GraphSchemas[operation];
        var fields = schema.GetProperty("properties");
        foreach (var argument in request.EnumerateObject())
            if (!fields.TryGetProperty(argument.Name, out var field) || !Matches(argument.Value, field)) throw Invalid();
        if (schema.TryGetProperty("required", out var required) &&
            required.EnumerateArray().Any(name => !request.TryGetProperty(name.GetString()!, out _))) throw Invalid();
        if (operation is ("lookup" or "find_symbols") && request.TryGetProperty("query", out _) == request.TryGetProperty("queries", out _)) throw Invalid();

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

[JsonSerializable(typeof(JsonObject))]
[JsonSerializable(typeof(IDictionary<string, JsonElement>))]
internal partial class McpGraphJson : JsonSerializerContext;
