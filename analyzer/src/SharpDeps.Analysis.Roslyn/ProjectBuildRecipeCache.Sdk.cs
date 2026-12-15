namespace SharpDeps.Analysis.Roslyn;

using System.Collections.Immutable;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Text;
using SharpDeps.Analysis.Core.Diagnostics;

internal sealed partial class ProjectBuildRecipeCache
{
    private static int initialized;
    private Task? preparation;
    private GeneratorLoader? sdkLoader;
    private HashSet<string>? sdkAnalyzers;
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
                metadata.Clear();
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
        var razor = Path.Combine(sdk, "Sdks", "Microsoft.NET.Sdk.Razor", "source-generators");
        var paths = packs.Select(dir => Path.Combine(dir, "analyzers", "dotnet", "cs")).Prepend(razor)
            .SelectMany(dir => Directory.EnumerateFiles(dir, "*.dll")).Where(BuiltIn).ToHashSet(StringComparer.Ordinal);
        var framework = "net" + Environment.Version.ToString(2);
        var assemblies = packs.SelectMany(dir => Directory.EnumerateFiles(Path.Combine(dir, "ref", framework), "*.dll")).ToArray();
        var directories = new HashSet<string>(StringComparer.Ordinal);
        var stamps = paths.Concat(assemblies).Select(path =>
        {
            token.ThrowIfCancellationRequested();
            var file = new FileInfo(path);
            if ((file.Attributes & FileAttributes.ReparsePoint) != 0) throw new IOException();
            for (var directory = file.Directory; directory != null && directories.Add(directory.FullName); directory = directory.Parent)
                if ((directory.Attributes & FileAttributes.ReparsePoint) != 0) throw new IOException();
            return (path, file.Length, file.LastWriteTimeUtc);
        }).ToArray();
        var shared = SharedRazorLoader(paths.ToArray());
        if (shared is null) return;
        paths.Remove(shared.Compiler);
        paths.Remove(shared.Utilities);
        shared.Loader.AddDependencyLocation(shared.Compiler);
        shared.Loader.AddDependencyLocation(shared.Utilities);
        var loader = sdkLoader = new GeneratorLoader(collectible: false);
        foreach (var path in paths) loader.AddDependencyLocation(path);
        var generators = paths.Select(path => new AnalyzerFileReference(path, loader))
            .Append(new AnalyzerFileReference(shared.Compiler, shared.Loader))
            .SelectMany(reference => reference.GetGenerators(LanguageNames.CSharp))
            .Where(g => KnownSdkGenerator(g) || g.GetGeneratorType().FullName == "Microsoft.NET.Sdk.Razor.SourceGenerators.RazorSourceGenerator")
            .ToArray();
        var references = assemblies.Select(path => metadata.GetOrAdd(path, static p => MetadataReference.CreateFromFile(p))).ToArray();
        var parse = CSharpParseOptions.Default;
        const string source = """
            using Microsoft.AspNetCore.Builder;
            using Microsoft.AspNetCore.Routing;
            sealed class View : Microsoft.AspNetCore.Components.ComponentBase
            {
                [Microsoft.AspNetCore.Components.Parameter]
                public string? Title { get; set; }
            }
            static class Routes
            {
                public static void Configure(IEndpointRouteBuilder app) => app.MapGet("/", () => "");
            }
            """;
        var input = new Input(Path.Combine(root, "Component.razor"),
            SourceText.From("<h1>@Title</h1>\n@code { string Title => \"\"; }", Encoding.UTF8));
        var config = new SdkOptions(root, input);
        var compilation = CSharpCompilation.Create("Startup",
            [CSharpSyntaxTree.ParseText(source, parse, cancellationToken: token)], references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
        var groups = generators.GroupBy(g => g.GetGeneratorType().Name switch
        {
            "RazorSourceGenerator" => "razor",
            "ValidationsGenerator" => "validation",
            _ => "other"
        });
        Parallel.ForEach(groups, new ParallelOptions { CancellationToken = token }, group =>
        {
            CSharpGeneratorDriver.Create(group, [input], parse, config)
                .RunGeneratorsAndUpdateCompilation(compilation, out var generated, out _, token);
            if (group.Key == "other") _ = SemanticLoader.WithSemanticModelCache(generated).GetDiagnostics(token);
        });
        sdkFiles = stamps;
        sdkAnalyzers = paths;
        PhaseMetrics.Decision("semantic.preparation", "sdk");

        static bool BuiltIn(string file)
        {
            var name = AssemblyName.GetAssemblyName(file);
            return name.Name == Path.GetFileNameWithoutExtension(file) && name.Version?.Major == 11 &&
                Convert.ToHexString(name.GetPublicKeyToken() ?? []) switch
            {
                "ADB9793829DDAE60" => name.Name is "Microsoft.Extensions.Logging.Generators" or "Microsoft.Extensions.Options.SourceGeneration"
                    or "Microsoft.Extensions.Validation.ValidationsGenerator" or "Microsoft.AspNetCore.App.SourceGenerators"
                    or "Microsoft.AspNetCore.Razor.Utilities.Shared" or "Microsoft.CodeAnalysis.Razor.Compiler",
                "B03F5F7F11D50A3A" => name.Name is "Microsoft.Interop.SourceGeneration" or "Microsoft.Interop.ComInterfaceGenerator"
                    or "Microsoft.Interop.JavaScript.JSImportGenerator" or "Microsoft.Interop.LibraryImportGenerator"
                    or "System.Text.RegularExpressions.Generator",
                "CC7B13FFCD2DDD51" => name.Name == "System.Text.Json.SourceGeneration",
                _ => false
            };
        }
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
            sdkAnalyzers = null;
            metadata.Clear();
            break;
        }
    }

    private sealed class SdkOptions(string root, AdditionalText input) : AnalyzerConfigOptionsProvider
    {
        public override AnalyzerConfigOptions GlobalOptions { get; } = new Configs.Options(
            ImmutableDictionary.Create<string, string>(StringComparer.OrdinalIgnoreCase)
                .Add("build_property.RootNamespace", "Startup")
                .Add("build_property.ProjectDir", root + Path.DirectorySeparatorChar)
                .Add("build_property.RazorLangVersion", Environment.Version.ToString(2)));
        private readonly AnalyzerConfigOptions file = new Configs.Options(
            ImmutableDictionary.Create<string, string>(StringComparer.OrdinalIgnoreCase)
                .Add("build_metadata.AdditionalFiles.TargetPath", Convert.ToBase64String(Encoding.UTF8.GetBytes(Path.GetFileName(input.Path)))));
        public override AnalyzerConfigOptions GetOptions(SyntaxTree tree) => GlobalOptions;
        public override AnalyzerConfigOptions GetOptions(AdditionalText textFile) => file;
    }
}
