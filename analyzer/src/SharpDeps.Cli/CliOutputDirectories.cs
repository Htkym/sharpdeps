namespace SharpDeps.Cli;

using Microsoft.Build.Construction;
using Microsoft.Build.Evaluation;

internal static class CliOutputDirectories
{
    internal static HashSet<string> Evaluate(string root, string target, IReadOnlySet<string> selection,
        CliIndexOptions options, CancellationToken token)
    {
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var directories = new HashSet<string>(comparer);
        var projects = new Queue<string>(selection.Count > 0 ? selection : target.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)
            ? [target] : SolutionFile.Parse(target).ProjectsInOrder.Select(project => project.AbsolutePath)
                .Where(path => path.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)));
        var seen = new HashSet<string>(comparer);
        var properties = new Dictionary<string, string> { ["Configuration"] = options.Configuration, ["DesignTimeBuild"] = "true" };
        if (options.Platform is { } platform) properties["Platform"] = platform;
        using var collection = new ProjectCollection(properties);
        while (projects.TryDequeue(out var path))
        {
            token.ThrowIfCancellationRequested();
            if (!seen.Add(path)) continue;
            if (!File.Exists(path)) continue;
            path = CliPaths.InRoot(root, path);
            var project = collection.LoadProject(path);
            var frameworks = options.TargetFramework is { } selected ? new[] { selected }
                : project.GetPropertyValue("TargetFrameworks").Split(';', StringSplitOptions.RemoveEmptyEntries);
            Collect(project);
            foreach (var framework in frameworks)
            {
                var variant = new Dictionary<string, string>(properties) { ["TargetFramework"] = framework };
                Collect(collection.LoadProject(path, variant, null));
            }
        }
        return directories;

        void Collect(Project project)
        {
            foreach (var name in new[] { "BaseIntermediateOutputPath", "IntermediateOutputPath", "BaseOutputPath", "OutputPath", "ArtifactsPath" })
            {
                if (project.GetPropertyValue(name) is not { Length: > 0 } value) continue;
                var output = Path.TrimEndingDirectorySeparator(Path.GetFullPath(value, project.DirectoryPath));
                var relative = Path.GetRelativePath(root, output);
                if (relative == "." || relative == ".." || Path.IsPathRooted(relative)
                    || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)) continue;
                if (!relative.Split(Path.DirectorySeparatorChar).Any(p => comparer.Equals(p, "obj") || comparer.Equals(p, "bin")))
                    directories.Add(output);
            }
            foreach (var reference in project.GetItems("ProjectReference"))
            {
                var path = Path.GetFullPath(reference.EvaluatedInclude, project.DirectoryPath);
                if (path.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)) projects.Enqueue(path);
            }
        }
    }
}
