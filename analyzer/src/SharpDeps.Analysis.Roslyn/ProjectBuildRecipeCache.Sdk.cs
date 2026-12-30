namespace SharpDeps.Analysis.Roslyn;

using System.Runtime.InteropServices;

internal sealed partial class ProjectBuildRecipeCache
{
    private static int initialized;
    private Task? preparation;
    private (string Path, long Size, DateTime Write)[]? sdkFiles;

    internal void PrepareSdk(CancellationToken token)
    {
        if (!(OperatingSystem.IsWindows() || OperatingSystem.IsLinux()) || Environment.ProcessorCount < 4 ||
            SemanticEnvironment.RegisteredSdkPath is not { } sdk || Interlocked.Exchange(ref initialized, 1) != 0) return;
        preparation = Task.Run(() =>
        {
            try { PrepareSdk(sdk, token); }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                ClearMetadata();
                PhaseMetrics.Decision("semantic.preparation", "unavailable");
            }
        });
    }

    private void PrepareSdk(string sdk, CancellationToken token)
    {
        var root = Path.GetFullPath("../../..", RuntimeEnvironment.GetRuntimeDirectory());
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var compiler = Path.Combine(sdk, "DotnetTools", "dotnet-format");
        if (!string.Equals(Path.GetDirectoryName(sdk), Path.Combine(root, "sdk"), comparison) ||
            !string.Equals(Path.GetDirectoryName(typeof(CSharpCompilation).Assembly.Location), compiler, comparison))
            return;
        var version = Environment.Version.ToString();
        var packs = new[] { "Microsoft.NETCore.App.Ref", "Microsoft.AspNetCore.App.Ref" }
            .Select(name => Path.Combine(root, "packs", name, version)).ToArray();
        var framework = "net" + Environment.Version.ToString(2);
        var assemblies = packs.SelectMany(dir => Directory.EnumerateFiles(Path.Combine(dir, "ref", framework), "*.dll")).ToArray();
        var directories = new HashSet<string>(StringComparer.Ordinal);
        var stamps = assemblies.Select(path =>
        {
            token.ThrowIfCancellationRequested();
            var file = new FileInfo(path);
            if ((file.Attributes & FileAttributes.ReparsePoint) != 0) throw new IOException();
            for (var directory = file.Directory; directory != null && directories.Add(directory.FullName); directory = directory.Parent)
                if ((directory.Attributes & FileAttributes.ReparsePoint) != 0) throw new IOException();
            return (path, file.Length, file.LastWriteTimeUtc);
        }).ToArray();
        foreach (var path in assemblies)
        {
            token.ThrowIfCancellationRequested();
            PrepareReference(path);
        }
        sdkFiles = stamps;
        PhaseMetrics.Decision("semantic.preparation", "sdk");
    }

    private async Task FinishPreparation()
    {
        if (preparation == null) return;
        await preparation;
        if (sdkFiles == null) return;
        foreach (var (path, size, write) in sdkFiles)
        {
            var file = new FileInfo(path);
            if (file.Exists && file.Length == size && file.LastWriteTimeUtc == write &&
                (file.Attributes & FileAttributes.ReparsePoint) == 0) continue;
            ClearMetadata();
            break;
        }
    }
}
