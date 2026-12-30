namespace SharpDeps.Cli;

using System.Reflection;
using System.Runtime.Loader;

internal static class SdkRoslyn
{
    private static readonly Lazy<string?> DirectoryPath = new(Find);
    internal static bool Available => DirectoryPath.Value != null;

    [System.Runtime.CompilerServices.ModuleInitializer]
    internal static void Register() => AssemblyLoadContext.Default.Resolving += Resolve;

    private sealed class PackageContext : AssemblyLoadContext
    {
        internal static readonly PackageContext Instance = new();
        protected override Assembly? Load(AssemblyName name) => LoadSdkLibrary(this, name);
    }

    private static Assembly? LoadSdkLibrary(AssemblyLoadContext context, AssemblyName name)
    {
        if ((name.Name is "NuGet.Frameworks" or "NuGet.Packaging" or "NuGet.Common" or "NuGet.Configuration" or "NuGet.Versioning"
                && name.Version?.Major == 8 || name.Name == "Newtonsoft.Json" && name.Version?.Major == 13
                || name.Name == "System.Security.Cryptography.Pkcs" && name.Version?.Major == 11)
            && DirectoryPath.Value is { } tools)
        {
            var path = Path.GetFullPath("../../" + name.Name + ".dll", tools);
            return File.Exists(path) ? context.LoadFromAssemblyPath(path) : null;
        }
        return null;
    }

    private static Assembly? Resolve(AssemblyLoadContext context, AssemblyName name)
    {
        if (LoadSdkLibrary(name.Name is "NuGet.Packaging" or "NuGet.Frameworks" ? PackageContext.Instance : context, name) is { } library)
            return library;
        if (name.Name is not ("Humanizer" or "Microsoft.VisualStudio.SolutionPersistence"
            or "Microsoft.Extensions.DependencyInjection" or "Microsoft.Extensions.Logging"
            or "System.Composition.AttributedModel" or "System.Composition.Convention" or "System.Composition.Hosting"
            or "System.Composition.Runtime" or "System.Composition.TypedParts"
            or "Microsoft.CodeAnalysis" or "Microsoft.CodeAnalysis.CSharp"
            or "Microsoft.CodeAnalysis.Workspaces" or "Microsoft.CodeAnalysis.CSharp.Workspaces"
            or "Microsoft.CodeAnalysis.ExternalAccess.RazorCompiler" or "Microsoft.CodeAnalysis.Workspaces.MSBuild"
            or "Microsoft.CodeAnalysis.Workspaces.MSBuild.Contracts") || DirectoryPath.Value is not { } directory)
            return null;
        return context.LoadFromAssemblyPath(Path.Combine(directory, name.Name + ".dll"));
    }

    internal static string? ToolsPath => DirectoryPath.Value;

    internal static IEnumerable<string> InstalledSdks()
    {
        string?[] roots =
        [
            Path.GetDirectoryName(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH")),
            Path.GetFullPath("../../..", RuntimeEnvironment.GetRuntimeDirectory()),
            Environment.GetEnvironmentVariable("DOTNET_ROOT")
        ];
        foreach (var root in roots)
        {
            if (string.IsNullOrEmpty(root) || !Path.IsPathFullyQualified(root)) continue;
            var sdk = Path.Combine(root, "sdk");
            if (!Directory.Exists(sdk)) continue;
            foreach (var version in Directory.EnumerateDirectories(sdk, "11.0.???").OrderDescending(StringComparer.Ordinal))
            {
                if (!Version.TryParse(Path.GetFileName(version), out _)) continue;
                yield return version;
            }
        }
    }

    private static string? Find() => InstalledSdks().Select(sdk => Path.Combine(sdk,"DotnetTools","dotnet-format"))
        .FirstOrDefault(path => File.Exists(Path.Combine(path,"Microsoft.CodeAnalysis.Workspaces.MSBuild.dll")));
}
