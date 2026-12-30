namespace SharpDeps.Cli;

using System.Globalization;

internal sealed partial class CliArguments
{
    private readonly Dictionary<string, List<string>> values = new(StringComparer.Ordinal);
    private static readonly HashSet<string> Switches = new(StringComparer.Ordinal)
    {
        "trusted", "quiet", "json", "allow-mutations", "local-index", "full", "check", "upgrade", "require-complete",
        "impact", "map", "serve-query", "include-tests", "include-generated", "include-body", "include-diagnostics", "check-unlinked-public-types"
    };
    private static readonly HashSet<string> Repeated = new(StringComparer.Ordinal) { "project", "edge-kind", "query", "checks", "exclude-prefix", "repo" };
    private static readonly string[] Index =
        ["target", "configuration", "platform", "project", "tfm", "timeout-seconds", "metrics-directory", "local-index"];
    public string Command { get; private set; } = "help";
    public string RequestId => Get("request-id") ?? "cli";
    public bool Has(string name) => values.ContainsKey(name);
    public string? Get(string name) => values.TryGetValue(name, out var list) ? list[0] : null;
    public string Require(string name) => Get(name) ?? throw new CliFailure("ARGUMENT_REQUIRED", 2);
    public IReadOnlyList<string>? Many(string name) => values.TryGetValue(name, out var list) ? list : null;
    public int Number(string name, int fallback, int min, int max)
    {
        if (!Has(name)) return fallback;
        var value = OptionalNumber(name)!.Value;
        if (value < min || value > max)
            throw new CliFailure("ARGUMENT_INVALID", 2);
        return value;
    }

    private int? OptionalNumber(string name)
    {
        if (!Has(name)) return null;
        if (!int.TryParse(Get(name), NumberStyles.None, CultureInfo.InvariantCulture, out var value))
            throw new CliFailure("ARGUMENT_INVALID", 2);
        return value;
    }

    internal static void ValidateValue(string value)
    {
        if (value.StartsWith("--", StringComparison.Ordinal)) throw new CliFailure("ARGUMENT_REQUIRED", 2);
        if (value.Length > 8192 || value.Length == 0 || value.Any(char.IsControl)) throw new CliFailure("ARGUMENT_INVALID", 2);
    }

    internal static void ValidateRequestId(string value)
    {
        if (value.Length > 64 || string.IsNullOrWhiteSpace(value)) throw new CliFailure("ARGUMENT_INVALID", 2);
    }

    public static CliArguments Parse(string[] args)
    {
        var parsed = new CliArguments();
        if (args.Length == 0 || args is ["--help"] or ["-h"]) return parsed;
        if (args.Length > 200) throw new CliFailure("ARGUMENT_INVALID", 2);
        parsed.Command = args[0].ToLowerInvariant();
        var allowed = new HashSet<string>(StringComparer.Ordinal) { "root", "index", "trusted", "quiet", "request-id" };
        if (parsed.Command != "mcp") allowed.Add("json");
        allowed.UnionWith(parsed.Command switch
        {
            "help" or "doctor" => [],
            "sync" => [.. Index, "full", "check", "upgrade", "require-complete"],
            "watch" => Index,
            "mcp" => ["allow-mutations", "repo"],
            "snapshot" => ["label"],
            "diff" => ["from", "to", "tfm", "limit", "package", "candidate", "repo", "repos", "project"],
            "impact" or "context-pack" or "context_pack" => ["symbol", "from", "tfm", "max-chars", "offset", "repo", "repos", "package", "candidate",
                "history", "scope", "trace", "project", "limit", "edge-kind"],
            "locate" => ["query", "scope", "include-tests", "limit"],
            "inspect" => ["query", "include-body", "include-tests", "include-diagnostics", "max-chars"],
            "relations" => ["impact", "git-diff", "map", "serve-query", "symbol", "direction", "edge-kind", "depth", "to", "include-tests", "limit"],
            "read" => ["target", "start-line", "end-line", "include-generated", "max-chars"],
            "check" or "check-docs" => ["checks", "path-prefix", "exclude-prefix", "check-unlinked-public-types", "policy"],
            _ => throw new CliFailure("COMMAND_UNKNOWN", 2)
        });
        for (var i = 1; i < args.Length; i++)
        {
            var argument = args[i];
            string name, value;
            if (argument.StartsWith("--", StringComparison.Ordinal))
            {
                name = argument[2..];
                if (!allowed.Contains(name)) throw new CliFailure("ARGUMENT_UNKNOWN", 2);
                if (Switches.Contains(name)) value = "true";
                else if (name == "git-diff" && (i + 1 == args.Length || args[i+1].StartsWith("--",StringComparison.Ordinal)))
                    value = "HEAD";
                else
                {
                    if (++i >= args.Length) throw new CliFailure("ARGUMENT_REQUIRED", 2);
                    value = args[i];
                }
            }
            else
            {
                name = parsed.Command switch
                {
                    "locate" or "inspect" => "query",
                    "relations" or "impact" or "context-pack" or "context_pack" => "symbol",
                    "snapshot" => "label",
                    "read" => "target",
                    _ => throw new CliFailure("ARGUMENT_INVALID", 2)
                };
                value = argument;
            }
            ValidateValue(value);
            if (!parsed.values.TryGetValue(name, out var list)) parsed.values.Add(name, list = []);
            else if (!Repeated.Contains(name) && !(parsed.Command == "read" && name == "target")
                && !(name == "symbol" && args.Contains("--impact")))
                throw new CliFailure("ARGUMENT_DUPLICATE", 2);
            list.Add(value);
        }
        ValidateRequestId(parsed.RequestId);
        if (parsed.Has("git-diff") && !parsed.Has("impact")) throw new CliFailure("ARGUMENT_INVALID", 2);
        if (parsed.Has("serve-query") && parsed.values.Keys.Any(key =>
            key is not ("serve-query" or "root" or "index" or "trusted")))
            throw new CliFailure("ARGUMENT_INVALID", 2);
        if (parsed.Has("map") && (!parsed.Has("json") || parsed.values.Keys.Any(key =>
            key is not ("map" or "json" or "root" or "index" or "quiet" or "request-id"))))
            throw new CliFailure("ARGUMENT_INVALID", 2);
        if (parsed.Command is "sync" or "watch" && parsed.Has("tfm") && !parsed.Has("project")) throw new CliFailure("PROJECT_SELECTION_REQUIRED", 2);
        if (parsed.Has("check") && (parsed.Has("upgrade") || parsed.Has("require-complete") || parsed.Has("full") || Index.Any(o => o != "local-index" && parsed.Has(o))))
            throw new CliFailure("ARGUMENT_INVALID", 2);
        if (parsed.Has("policy") && (parsed.Has("checks") || parsed.Has("path-prefix") ||
            parsed.Has("exclude-prefix") || parsed.Has("check-unlinked-public-types"))) throw new CliFailure("ARGUMENT_INVALID", 2);
        if ((parsed.Has("allow-mutations") || parsed.Has("repo")) && !parsed.Has("trusted")) throw new CliFailure("WORKSPACE_UNTRUSTED", 5);
        return parsed;
    }
}
