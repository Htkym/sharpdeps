namespace SharpDeps.Cli;

using Microsoft.Build.Construction;
using Microsoft.Build.Evaluation;
using Microsoft.Build.Exceptions;

internal static class CliOutputDirectories
{
    internal static (HashSet<string> Paths, bool Complete, HashSet<string> Imports) Evaluate(string root, string target, IReadOnlySet<string> selection,
        CliIndexOptions options, CancellationToken token)
    {
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var directories = new HashSet<string>(comparer);
        var imports = new HashSet<string>(comparer);
        var complete = true;
        Queue<string> projects;
        try
        {
            projects = new(selection.Count > 0 ? selection : target.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)
                ? [target] : SolutionFile.Parse(target).ProjectsInOrder.Select(project => NormalizeSeparator(project.AbsolutePath))
                    .Where(path => path.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)));
        }
        catch (InvalidProjectFileException) { return (directories, false, imports); }
        var seen = new HashSet<string>(comparer);
        var properties = new Dictionary<string, string> { ["Configuration"] = options.Configuration, ["DesignTimeBuild"] = "true" };
        if (options.Platform is { } platform) properties["Platform"] = platform;
        using var collection = new ProjectCollection(properties);
        while (projects.TryDequeue(out var path))
        {
            token.ThrowIfCancellationRequested();
            if (!seen.Add(path)) continue;
            if (!File.Exists(path)) { complete = false; continue; }
            path = CliPaths.InRoot(root, path);
            var project = Load(path, properties);
            if (project is null) continue;
            var frameworks = options.TargetFramework is { } selected ? new[] { selected }
                : project.GetPropertyValue("TargetFrameworks").Split(';', StringSplitOptions.RemoveEmptyEntries);
            Collect(project);
            foreach (var framework in frameworks)
            {
                var variant = new Dictionary<string, string>(properties) { ["TargetFramework"] = framework };
                if (Load(path, variant) is { } evaluated) Collect(evaluated);
            }
        }
        return (directories, complete, imports);

        Project? Load(string path, Dictionary<string, string> globals)
        {
            try { return collection.LoadProject(path, globals, null); }
            catch (InvalidProjectFileException) { complete = false; return null; }
        }

        void Collect(Project project)
        {
            foreach (var import in project.Imports)
            {
                var path = import.ImportedProject.FullPath;
                var relative = Path.GetRelativePath(root,path);
                if (IsCustomOutputRelativePath(relative) && !relative.Split(Path.DirectorySeparatorChar)
                    .Any(part => comparer.Equals(part,".git") || comparer.Equals(part,".sharpdeps")))
                    imports.Add(path);
            }
            foreach (var name in new[] { "BaseIntermediateOutputPath", "IntermediateOutputPath", "BaseOutputPath", "OutputPath", "ArtifactsPath" })
            {
                if (project.GetPropertyValue(name) is not { Length: > 0 } value) continue;
                var output = Path.TrimEndingDirectorySeparator(Path.GetFullPath(NormalizeSeparator(value), project.DirectoryPath));
                var relative = Path.GetRelativePath(root, output);
                if (IsCustomOutputRelativePath(relative))
                    directories.Add(output);
            }
            foreach (var reference in project.GetItems("ProjectReference"))
            {
                var path = Path.GetFullPath(NormalizeSeparator(reference.EvaluatedInclude), project.DirectoryPath);
                if (path.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)) projects.Enqueue(path);
            }
        }
    }

    internal static string NormalizeSeparator(string value, char separator = '\0')
    {
        var target = separator == '\0' ? Path.DirectorySeparatorChar : separator;
        return value.Replace('\\', target).Replace('/', target);
    }

    internal static bool IsCustomOutputRelativePath(string relative)
    {
        if (relative == "." || relative == ".." || Path.IsPathRooted(relative)
            || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            || relative.StartsWith("../", StringComparison.Ordinal)
            || relative.StartsWith("..\\", StringComparison.Ordinal))
            return false;
        return !relative.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries)
            .Any(p => p.Equals("obj", StringComparison.OrdinalIgnoreCase) || p.Equals("bin", StringComparison.OrdinalIgnoreCase));
    }
}
