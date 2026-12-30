using System.Diagnostics;
using Microsoft.Build.Construction;
using Microsoft.Build.Evaluation;
using Microsoft.Build.Evaluation.Context;
using Microsoft.Build.Execution;
using Microsoft.Build.Framework;
using Microsoft.CodeAnalysis.MSBuild;
using SharpDeps.Analysis.Core.Text;

namespace SharpDeps.Analysis.Roslyn;

internal static class DesignTimeSolution
{
    internal static readonly StringComparer PathComparer = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private static readonly SemaphoreSlim strictBuild = new(1, 1);

    internal sealed class Evaluation(ProjectCollection collection, string path, Dictionary<string, int> indices,
        ProjectInstance[] projects, TimeSpan[] durations) : IDisposable
    {
        internal ProjectCollection Collection => collection;
        internal Dictionary<string, int> Indices => indices;
        internal ProjectInstance[] Projects => projects;
        internal TimeSpan[] Durations => durations;
        private (string Path, byte[] Digest)[]? inputs;
        private int consumed;

        internal void TrackInputs(IEnumerable<string> files) =>
            inputs = files.Append(path).Distinct(PathComparer).Select(file => (file, Hash(file))).ToArray();

        private static byte[] Hash(string path)
        {
            using var stream = WorkspaceFile.OpenRead(path);
            return SHA256.HashData(stream);
        }

        internal bool TryUse(string target, IReadOnlyDictionary<string, string> properties) =>
            Interlocked.Exchange(ref consumed, 1) == 0 && PathComparer.Equals(path, target) && properties.All(p =>
                collection.GlobalProperties.TryGetValue(p.Key, out var value) && value == p.Value)
            && collection.GlobalProperties.ContainsKey("Platform") == properties.ContainsKey("Platform")
            && (inputs is null || inputs.All(input => input.Digest.AsSpan().SequenceEqual(Hash(input.Path))));
        public void Dispose() => collection.Dispose();
    }

    internal static Evaluation? TryEvaluate(IReadOnlyDictionary<string, string> properties, string path,
        CancellationToken token, Func<string, string>? validatePath = null, ProjectCollection.ProjectAddedEventHandler? capture = null)
    {
        ProjectCollection? collection = null;
        try
        {
            var single = path.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase);
            string[] paths = single ? [path] : SolutionFile.Parse(path).ProjectsInOrder
                .Where(project => project.ProjectType != SolutionProjectType.SolutionFolder)
                .Select(project => project.AbsolutePath).ToArray();
            if (paths.Length == 0 || paths.Any(p => !p.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)))
                return null;
            var globals = new Dictionary<string, string>(properties, StringComparer.OrdinalIgnoreCase)
            {
                ["DesignTimeBuild"] = "true",
                ["BuildingProject"] = "false",
                ["SkipCompilerExecution"] = "true",
                ["ProvideCommandLineArgs"] = "true",
                ["BuildProjectReferences"] = "false",
                ["NonExistentFile"] = @"__NonExistentSubDir__\__NonExistentFile__",
                ["ShouldUnsetParentConfigurationAndPlatform"] = "false",
                ["ContinueOnError"] = "ErrorAndContinue"
            };
            if (!single) globals["SolutionDir"] = Path.GetDirectoryName(path) + Path.DirectorySeparatorChar;
            if (validatePath is not null) paths = paths.Select(validatePath).ToArray();
            var current = collection = new ProjectCollection(globals);
            if (capture != null) current.ProjectAdded += capture;
            var context = EvaluationContext.Create(EvaluationContext.SharingPolicy.Shared);
            var indices = paths.Select((file, index) => (file, index)).ToDictionary(p => p.file, p => p.index, PathComparer);
            var projects = new ProjectInstance[paths.Length];
            var durations = new TimeSpan[paths.Length];
            var parallel = new ParallelOptions
            {
                CancellationToken = token,
                MaxDegreeOfParallelism = Math.Min(paths.Length, Environment.ProcessorCount)
            };
            Parallel.For(0, paths.Length, parallel, i =>
            {
                var start = Stopwatch.GetTimestamp();
                var xml = ProjectRootElement.Open(paths[i], current);
                if (xml.UsingTasks.Count != 0 || xml.Targets.Count != 0)
                    throw new InvalidDataException();
                projects[i] = ProjectInstance.FromProjectRootElement(xml, new()
                { ProjectCollection = current, GlobalProperties = globals, EvaluationContext = context });
                durations[i] = Stopwatch.GetElapsedTime(start);
            });
            if (capture != null) current.ProjectAdded -= capture;
            if (projects.Any(p => !p.GetPropertyValue("UsingMicrosoftNETSdk").Equals("true", StringComparison.OrdinalIgnoreCase)
                || p.GetPropertyValue("TargetFramework").Length == 0 || p.GetPropertyValue("TargetFrameworks").Length > 0
                || p.GetPropertyValue("TargetFrameworkIdentifier") is not (".NETCoreApp" or ".NETStandard")
                || p.Targets.ContainsKey("DesignTimeMarkupCompilation")
                || p.GetItems("ProjectReference").Any(r => !indices.ContainsKey(r.GetMetadataValue("FullPath")) || !SimpleReference(r))))
                return null;
            if (projects.Select(p => Path.GetFullPath(p.GetPropertyValue("IntermediateOutputPath"), p.Directory))
                .Distinct(PathComparer).Count() != projects.Length)
                return null;
            var evaluation = new Evaluation(collection, path, indices, projects, durations);
            collection = null;
            return evaluation;
        }
        catch (Exception error) when (error is not (OperationCanceledException or OutOfMemoryException))
        {
            token.ThrowIfCancellationRequested();
            return null;
        }
        finally { collection?.Dispose(); }
    }

    internal sealed record Command(string Project, string Target, string? ReferenceOutput, string RootNamespace,
        string[] Arguments, int[] References)
    {
        internal string Directory => Path.GetDirectoryName(Project)!;
        internal string Name => Path.GetFileNameWithoutExtension(Project);

        internal static void CheckInputs(IEnumerable<string?> paths)
        {
            var seen = new HashSet<string>(PathComparer);
            if (paths.Any(path => path == null || !seen.Add(path))) throw new InvalidDataException();
        }

        internal CSharpCompilationOptions Compilation(CSharpCompilationOptions options) =>
            options.WithSourceReferenceResolver(new SourceFileResolver([], Directory))
                .WithAssemblyIdentityComparer(DesktopAssemblyIdentityComparer.Default);

        internal static CSharpParseOptions Parsing(CSharpParseOptions options) =>
            options.DocumentationMode == DocumentationMode.None ? options.WithDocumentationMode(DocumentationMode.Parse) : options;
    }

    internal static async Task<Command[]?> TryBuildAsync(IReadOnlyDictionary<string, string> properties, string path,
        SemanticLoadMetrics? progress, CancellationToken token, Evaluation? prepared = null)
    {
        await strictBuild.WaitAsync(token).ConfigureAwait(false);
        try
        {
            using var created = prepared is null ? TryEvaluate(properties, path, token) : null;
            var evaluation = prepared ?? created;
            if (evaluation is null || !evaluation.TryUse(path, properties)) return null;
            if (prepared is not null) PhaseMetrics.Decision("semantic.evaluation", "reused");
            if (progress is not null)
                foreach (var elapsed in evaluation.Durations) progress.Report(ProjectLoadOperation.Evaluate, elapsed);
            var projects = evaluation.Projects;
            var commands = new Command[projects.Length];
            var logger = new BuildDiagnostics();
            using var manager = new BuildManager();
            manager.BeginBuild(new BuildParameters(evaluation.Collection)
            {
                OnlyLogCriticalEvents = true,
                MaxNodeCount = Math.Min(projects.Length, Environment.ProcessorCount),
                MultiThreaded = true,
                EnableNodeReuse = false,
                Loggers = [logger]
            });
            try
            {
                using var registration = token.Register(manager.CancelAllSubmissions);
                await Task.WhenAll(Enumerable.Range(0, projects.Length).Select(Submit)).ConfigureAwait(false);

                async Task Submit(int i)
                {
                    token.ThrowIfCancellationRequested();
                    var start = Stopwatch.GetTimestamp();
                    var pending = manager.PendBuildRequest(new BuildRequestData(projects[i], ["Compile", "CoreCompile"], null,
                        BuildRequestDataFlags.ProvideProjectStateAfterBuild));
                    var ready = new TaskCompletionSource<BuildResult?>(TaskCreationOptions.RunContinuationsAsynchronously);
                    pending.ExecuteAsync(done => ready.SetResult(done.BuildResult), null);
                    var result = await ready.Task.ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();
                    progress?.Report(ProjectLoadOperation.Build, Stopwatch.GetElapsedTime(start));
                    if (result?.OverallResult != BuildResultCode.Success || result.ProjectStateAfterBuild is not { } project)
                        throw new InvalidDataException();
                    start = Stopwatch.GetTimestamp();
                    var links = project.GetItems("ProjectReference");
                    if (links.Any(r => !SimpleReference(r)))
                        throw new InvalidDataException();
                    var references = links.Select(r => evaluation.Indices[r.GetMetadataValue("FullPath")]).Distinct().ToArray();
                    commands[i] = Capture(project, references);
                    progress?.Report(ProjectLoadOperation.Resolve, Stopwatch.GetElapsedTime(start));
                }
            }
            finally { manager.EndBuild(); }
            if (logger.Reported) return null;

            return commands;
        }
        catch (Exception error) when (error is not (OperationCanceledException or OutOfMemoryException))
        {
            token.ThrowIfCancellationRequested();
            PhaseMetrics.Decision("semantic.design-time", "workspace");
            return null;
        }
        finally { strictBuild.Release(); }
    }

    internal static Solution? TryOpen(Command[] commands, MSBuildWorkspace workspace, CancellationToken token)
    {
        try
        {
            var infos = new ProjectInfo[commands.Length];
            Parallel.For(0, commands.Length, new ParallelOptions { CancellationToken = token },
                i => infos[i] = CreateInfo(commands[i], workspace));
            var solution = workspace.CurrentSolution;
            foreach (var info in infos) solution = solution.AddProject(info);
            for (var i = 0; i < infos.Length; i++)
                solution = solution.WithProjectReferences(infos[i].Id, commands[i].References.Select(index => new ProjectReference(infos[index].Id)));
            PhaseMetrics.Decision("semantic.design-time", "in-process");
            return solution;
        }
        catch (Exception error) when (error is not (OperationCanceledException or OutOfMemoryException))
        {
            token.ThrowIfCancellationRequested();
            PhaseMetrics.Decision("semantic.design-time", "workspace");
            return null;
        }
    }

    private static bool SimpleReference(ProjectItemInstance link)
        => link.GetMetadataValue("Aliases").Length == 0
            && !link.GetMetadataValue("ReferenceOutputAssembly").Equals("false", StringComparison.OrdinalIgnoreCase)
            && !link.GetMetadataValue("EmbedInteropTypes").Equals("true", StringComparison.OrdinalIgnoreCase);

    private static Command Capture(ProjectInstance project, int[] references)
    {
        var outputs = project.GetItems("ReferencePathWithRefAssemblies")
            .Where(item => item.GetMetadataValue("ReferenceSourceTarget") == "ProjectReference")
            .Select(item => item.EvaluatedInclude).ToHashSet(PathComparer);
        var arguments = project.GetItems("CscCommandLineArgs")
            .Select(item => item.EvaluatedInclude)
            .Where(a => !a.StartsWith("/reference:", StringComparison.OrdinalIgnoreCase)
                || !outputs.Contains(a["/reference:".Length..].Trim('"'))).ToArray();
        if (arguments.Length == 0) throw new InvalidDataException();
        return new(project.FullPath, project.GetPropertyValue("TargetPath"),
            project.GetPropertyValue("TargetRefPath") is { Length: > 0 } output ? output : null,
            project.GetPropertyValue("RootNamespace"), arguments, references);
    }

    private static ProjectInfo CreateInfo(Command command, Workspace workspace)
    {
        var info = CommandLineProject.CreateProjectInfo(command.Name,
            LanguageNames.CSharp, command.Arguments, command.Directory, workspace);
        Command.CheckInputs(info.Documents.Concat(info.AdditionalDocuments).Concat(info.AnalyzerConfigDocuments).Select(d => d.FilePath));
        return info.WithFilePath(command.Project)
            .WithParseOptions(Command.Parsing((CSharpParseOptions)info.ParseOptions!))
            .WithCompilationOptions(command.Compilation((CSharpCompilationOptions)info.CompilationOptions!))
            .WithDefaultNamespace(command.RootNamespace)
            .WithOutputFilePath(command.Target)
            .WithOutputRefFilePath(command.ReferenceOutput);
    }

    private sealed class BuildDiagnostics : ILogger
    {
        public LoggerVerbosity Verbosity { get; set; } = LoggerVerbosity.Quiet;
        public string? Parameters { get; set; }
        public bool Reported { get; private set; }
        public void Initialize(IEventSource eventSource)
        {
            eventSource.ErrorRaised += (_, _) => Reported = true;
            eventSource.WarningRaised += (_, _) => Reported = true;
        }
        public void Shutdown() { }
    }
}
