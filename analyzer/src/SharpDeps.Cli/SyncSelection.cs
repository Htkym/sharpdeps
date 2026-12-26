namespace SharpDeps.Cli;

internal sealed partial record CoordinatorUpdate(CliIndexOptions Options, bool Full)
{
    internal CoordinatorResult? Noop { get; init; }

    internal CoordinatorUpdate RecheckInputs()
        => this with { Options = Options with { Plan = null, RecheckContentHashes = true }, Noop = null };

    private static string Discover(string root)
    {
        foreach (var pattern in new[] { "*.slnx", "*.sln", "*.csproj" })
        {
            var files = Directory.EnumerateFiles(root, pattern).Take(2).ToArray();
            if (files.Length == 1) return files[0];
            if (files.Length > 1) throw new CliFailure("TARGET_AMBIGUOUS", 2);
        }
        var candidates = Directory.EnumerateDirectories(root)
            .Where(path => !Path.GetFileName(path).StartsWith('.') && Path.GetFileName(path) is not ("node_modules" or "bin" or "obj"))
            .Where(path => (File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0)
            .SelectMany(path => Directory.EnumerateFiles(path, "*.slnx").Concat(Directory.EnumerateFiles(path, "*.sln")))
            .Take(2).ToArray();
        if (candidates.Length != 1)
            throw new CliFailure(candidates.Length == 0 ? "TARGET_INVALID" : "TARGET_AMBIGUOUS", 2);
        return candidates[0];
    }

    internal static CoordinatorUpdate Parse(CliArguments arguments, string root, string indexPath, Guid uuid)
    {
        if (arguments.Command is not ("sync" or "watch")
            || !arguments.Has("trusted"))
            throw new CliFailure("WORKSPACE_UNTRUSTED", 5);
        var target = CliPaths.InRoot(root, arguments.Get("target") ?? Discover(root));
        if (!File.Exists(target) || Path.GetExtension(target).ToLowerInvariant() is not (".sln" or ".slnx" or ".slnf" or ".csproj"))
            throw new CliFailure("TARGET_INVALID", 2);
        var projects = arguments.Many("project")?.Select(path => CliPaths.InRoot(root, path))
            .Order(StringComparer.Ordinal).ToArray();
        if (projects is not null && (projects.Length > 64 || projects.Distinct(StringComparer.OrdinalIgnoreCase).Count() != projects.Length
            || projects.Any(path => !File.Exists(path) || !path.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))))
            throw new CliFailure("PROJECT_SELECTION_INVALID", 2);
        var timeout = arguments.Number("timeout-seconds", CliIndexOptions.DefaultTimeoutSeconds, 0,
            CliIndexOptions.MaximumTimeoutSeconds);
        if (timeout == 0 && arguments.Command == "watch") throw new CliFailure("ARGUMENT_UNSUPPORTED", 2);
        return new(new(root, target, indexPath, uuid, arguments.Get("configuration") ?? "Debug", arguments.Get("platform"),
            projects, arguments.Get("tfm"), timeout,
            AllowSemanticReuse: !arguments.Has("full") && !arguments.Has("require-complete"))
        {
            MetricsDirectory = arguments.Get("metrics-directory"),
            RequireComplete = arguments.Has("require-complete"),
            AllowSyntaxFallback = !arguments.Has("require-complete")
        }, arguments.Has("full") || arguments.Has("require-complete"));
    }
}
