namespace SharpDeps.Cli;

using Microsoft.Build.Construction;
using Microsoft.Build.Evaluation;
using Microsoft.Build.Exceptions;

internal static class CliOutputDirectories
{
    internal static DesignTimeSolution.Evaluation? TryPrepare(string root, string target, CliIndexOptions options,
        CancellationToken token)
    {
        if (!SemanticEnvironment.SupportsThreadedBuild || options.TargetFramework is not null) return null;
        var properties = Properties(options);
        var roots = new System.Collections.Concurrent.ConcurrentDictionary<string, ProjectRootElement>(DesignTimeSolution.PathComparer);
        var evaluation = DesignTimeSolution.TryEvaluate(properties, target, token, path => CliPaths.InRoot(root, path),
            (_, added) => roots[added.ProjectRootElement.FullPath] = added.ProjectRootElement);
        if (evaluation is null) return null;
        var keep = false;
        try
        {
            var additional = evaluation.Collection.GlobalProperties.Keys.Except(properties.Keys, StringComparer.OrdinalIgnoreCase).ToArray();
            var files = new HashSet<string>(DesignTimeSolution.PathComparer);
            foreach (var project in evaluation.Projects)
            {
                var sdk = Path.TrimEndingDirectorySeparator(project.GetPropertyValue("MSBuildToolsPath"));
                if (!Path.IsPathFullyQualified(sdk)) return null;
                var manifests = Path.GetFullPath("../../sdk-manifests", sdk);
                var packs = Path.GetFullPath("../../packs", sdk);
                var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                foreach (var file in project.ImportPaths.Prepend(project.FullPath))
                {
                    if (file.StartsWith(sdk + Path.DirectorySeparatorChar, comparison)
                        || file.StartsWith(manifests + Path.DirectorySeparatorChar, comparison)
                        || file.StartsWith(packs + Path.DirectorySeparatorChar, comparison))
                        continue;
                    if (!files.Add(file)) continue;
                    var xml = roots.GetValueOrDefault(file) ?? ProjectRootElement.TryOpen(file, evaluation.Collection);
                    if (xml == null || xml.Targets.Count != 0 || xml.UsingTasks.Count != 0) return null;
                    var source = xml.RawXml;
                    if (additional.Any(name => source.Contains(name, StringComparison.OrdinalIgnoreCase)))
                        return null;
                }
            }
            evaluation.TrackInputs(files);
            keep = true;
            return evaluation;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return null;
        }
        finally
        {
            if (!keep) evaluation.Dispose();
        }
    }

    private static Dictionary<string, string> Properties(CliIndexOptions options)
    {
        var properties = new Dictionary<string, string> { ["Configuration"] = options.Configuration, ["DesignTimeBuild"] = "true" };
        if (options.Platform is { } platform) properties["Platform"] = platform;
        return properties;
    }

    internal static (HashSet<string> Paths, bool Complete, HashSet<string> Imports) Evaluate(string root, string target, IReadOnlySet<string> selection,
        CliIndexOptions options, CancellationToken token, DesignTimeSolution.Evaluation? prepared = null)
    {
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var directories = new HashSet<string>(comparer);
        var imports = new HashSet<string>(comparer);
        var complete = true;
        Queue<string> projects = new();
        if (prepared is not null)
        {
            foreach (var project in prepared.Projects)
                CollectOutputs(project.Directory, project.ImportPaths, project.GetPropertyValue);
            return (directories, true, imports);
        }
        try
        {
            projects = new(selection.Count > 0 ? selection : target.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)
                ? [target] : SolutionFile.Parse(target).ProjectsInOrder.Select(project => NormalizeSeparator(project.AbsolutePath))
                    .Where(path => path.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)));
        }
        catch (InvalidProjectFileException) { return (directories, false, imports); }
        var seen = new HashSet<string>(comparer);
        var properties = Properties(options);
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
            CollectOutputs(project.DirectoryPath, project.Imports.Select(import => import.ImportedProject.FullPath), project.GetPropertyValue);
            foreach (var reference in project.GetItems("ProjectReference"))
            {
                var path = Path.GetFullPath(NormalizeSeparator(reference.EvaluatedInclude), project.DirectoryPath);
                if (path.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)) projects.Enqueue(path);
            }
        }

        void CollectOutputs(string directory, IEnumerable<string> paths, Func<string, string> getProperty)
        {
            foreach (var path in paths)
            {
                var relative = Path.GetRelativePath(root,path);
                if (IsCustomOutputRelativePath(relative) && !relative.Split(Path.DirectorySeparatorChar)
                    .Any(part => comparer.Equals(part,".git") || comparer.Equals(part,".sharpdeps")))
                    imports.Add(path);
            }
            foreach (var name in new[] { "BaseIntermediateOutputPath", "IntermediateOutputPath", "BaseOutputPath", "OutputPath", "ArtifactsPath" })
            {
                if (getProperty(name) is not { Length: > 0 } value) continue;
                var output = Path.TrimEndingDirectorySeparator(Path.GetFullPath(NormalizeSeparator(value), directory));
                var relative = Path.GetRelativePath(root, output);
                if (IsCustomOutputRelativePath(relative))
                    directories.Add(output);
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
