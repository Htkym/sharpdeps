namespace SharpDeps.Cli;

using System.Globalization;
using SharpDeps.Analysis.Contracts.Harness;
using SharpDeps.Query;

internal sealed partial class CliArguments
{
    private readonly Dictionary<string, List<string>> values = new(StringComparer.Ordinal);
    private static readonly HashSet<string> Switches = new(StringComparer.Ordinal)
    { "trusted", "quiet", "require-complete", "watch", "dry-run" };
    private static readonly HashSet<string> Repeated = new(StringComparer.Ordinal) { "project", "variant", "edge-kind", "query-term", "node-kind" };
    private static readonly HashSet<string> Common = new(StringComparer.Ordinal) { "root", "index", "trusted", "quiet", "request-id" };
    private static readonly HashSet<string> Installation = new(StringComparer.Ordinal)
    { "client", "config-file", "instructions-file", "mcp-command", "dry-run" };
    private static readonly HashSet<string> Index = new(StringComparer.Ordinal)
    { "target", "configuration", "platform", "project", "tfm", "timeout-seconds", "metrics-directory" };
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
        if (parsed.Command is not ("index" or "update" or "serve" or "coordinator-status" or "status" or "doctor" or "help" or "install" or "uninstall" or "agent-export" or "agent-remove" or "prompt-context"
            or "lookup" or "find-symbols" or "read-symbols" or "relations" or "check-docs")) throw new CliFailure("COMMAND_UNKNOWN", 2);
        var allowed = new HashSet<string>(Common, StringComparer.Ordinal);
        if (parsed.Command is "agent-export" or "agent-remove") allowed.UnionWith(["client", "output-dir", "mcp-command", "dry-run"]);
        else if (parsed.Command is "install" or "uninstall") allowed.UnionWith(Installation);
        else if (parsed.Command is "index" or "update") allowed.UnionWith(Index);
        else if (parsed.Command == "serve")
        {
            allowed.UnionWith(Index);
            allowed.UnionWith(["watch", "watch-resync-seconds"]);
        }
        else if (parsed.Command is "lookup" or "find-symbols" or "read-symbols" or "relations" or "check-docs")
        {
            allowed.Add("max-milliseconds");
            allowed.UnionWith(parsed.Command switch
            {
                "lookup" => ["term", "query-term", "kind", "symbol", "max-results"],
                "find-symbols" => ["term", "query-term", "node-kind", "path-prefix", "include-tests", "max-results-per-query"],
                "read-symbols" => ["ids", "project-id", "variant", "max-chars"],
                "relations" => ["ids", "project-id", "variant", "direction", "edge-kind", "include-tests", "include-candidates", "max-results"],
                _ => new[] { "path-prefix", "check-unlinked-public-types" }
            });
        }
        else if (parsed.Command == "status") allowed.UnionWith(["freshness", "require-complete", "max-milliseconds", "metrics-directory"]);
        for (var i = 1; i < args.Length; i++)
        {
            var argument = args[i];
            if (!argument.StartsWith("--", StringComparison.Ordinal)) throw new CliFailure("ARGUMENT_INVALID", 2);
            var name = argument[2..];
            if (!allowed.Contains(name)) throw new CliFailure("ARGUMENT_UNKNOWN", 2);
            var value = "true";
            var implicitFlag = name is "include-candidates" or "check-unlinked-public-types"
                && (i + 1 == args.Length || args[i + 1].StartsWith("--", StringComparison.Ordinal));
            if (!Switches.Contains(name) && !implicitFlag)
            {
                if (++i >= args.Length) throw new CliFailure("ARGUMENT_REQUIRED", 2);
                value = args[i];
                ValidateValue(value);
            }
            if (!parsed.values.TryGetValue(name, out var list)) parsed.values.Add(name, list = []);
            else if (!Repeated.Contains(name)) throw new CliFailure("ARGUMENT_DUPLICATE", 2);
            list.Add(value);
        }
        ValidateRequestId(parsed.RequestId);
        if (parsed.Has("tfm") && !parsed.Has("project")) throw new CliFailure("PROJECT_SELECTION_REQUIRED", 2);
        if (parsed.Command == "serve" && !parsed.Has("watch")
            && (Index.Any(parsed.Has) || parsed.Has("watch-resync-seconds")))
            throw new CliFailure("ARGUMENT_UNSUPPORTED", 2);
        if (parsed.Has("watch"))
        {
            _ = parsed.Require("target");
            _ = parsed.Number("watch-resync-seconds", 30, 1, 3600);
        }
        return parsed;
    }

    public QueryRequest StatusRequest()
    {
        var freshness = Get("freshness") switch
        {
            null or "allow-stale" => QueryFreshnessPolicy.AllowStale,
            "require-fresh" => QueryFreshnessPolicy.RequireFresh,
            "refresh" => QueryFreshnessPolicy.Refresh,
            _ => throw new CliFailure("ARGUMENT_INVALID", 2)
        };
        var milliseconds = Number("max-milliseconds", 1000, 0, 30000);
        if (milliseconds is > 0 and < 10) throw new CliFailure("ARGUMENT_INVALID", 2);
        return new(RequestId, QueryKind.Status, Freshness: freshness,
            RequireComplete: Has("require-complete"), Budget: new QueryBudget(MaxMilliseconds: milliseconds));
    }
}
