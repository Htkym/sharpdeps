namespace SharpDeps.Analysis.Roslyn;

using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Text;
using SharpDeps.Analysis.Core.Diagnostics;
using SharpDeps.Analysis.Roslyn.Evidence;
using SharpDeps.Analysis.Roslyn.Symbols;

internal sealed record ReferenceRecipe(string Path, string[] Aliases, bool EmbedInteropTypes);

internal sealed record CompilerSettings(
    int WarningLevel, ReportDiagnostic General, bool ReportSuppressed,
    KeyValuePair<string, ReportDiagnostic>[] Diagnostics, KeyValuePair<string, string>[] Features)
{
    internal static CompilerSettings Capture(CSharpParseOptions parse, CSharpCompilationOptions compile)
        => new(compile.WarningLevel, compile.GeneralDiagnosticOption, compile.ReportSuppressedDiagnostics,
            compile.SpecificDiagnosticOptions.OrderBy(item => item.Key, StringComparer.Ordinal).ToArray(),
            parse.Features.OrderBy(item => item.Key, StringComparer.Ordinal).ToArray());
}

internal sealed record ProjectBuildRecipe(ProjectVariantInfo Variant, string AssemblyName, string? Output,
    LanguageVersion LanguageVersion, DocumentationMode DocumentationMode, string[] Defines,
    OutputKind OutputKind, NullableContextOptions Nullable, bool Unsafe, bool Checked, OptimizationLevel Optimization,
    Platform Platform, string? Main, string[] Usings, string[] Sources, string[] Additional, string[] Configs,
    string[] Analyzers, ReferenceRecipe[] References, ReferenceRecipe[] ProjectReferences)
{
    internal const string RegexIdentity = "System.Text.RegularExpressions.Generator/System.Text.RegularExpressions.Generator.RegexGenerator";
    internal const string RazorIdentity = "Microsoft.CodeAnalysis.Razor.Compiler/Microsoft.NET.Sdk.Razor.SourceGenerators.RazorSourceGenerator";
    public SourceHashAlgorithm ChecksumAlgorithm { get; init; } = SourceHashAlgorithm.Sha256;
    public bool SupportsLiteralReuse { get; init; }
    public string? GeneratorBaseDirectory { get; init; }
    public string? GeneratorDeclarations { get; init; }
    public byte[]? BindingFilter { get; init; }
    public CompilerSettings? Settings { get; init; }

    internal ProjectBuildRecipe WithSyntaxInputs(Compilation compilation,
        IReadOnlyCollection<GeneratedSourceDocumentInfo> generated, CancellationToken token)
    {
        var edit = ProjectBuildRecipeCache.EditFor(compilation);
        var filter = CaptureBindings(compilation, generated, edit?.Body.SyntaxTree, token);
        var reusable = Additional.Any(path => path.EndsWith(".razor", StringComparison.OrdinalIgnoreCase)) ||
            filter != null && generated.Count > 0 && generated.All(d => d.GeneratorIdentity == RegexIdentity);
        return this with
        {
            GeneratorDeclarations = reusable ? (edit is null ? null : GeneratorDeclarations) ?? DeclarationHash(compilation, token) : null,
            BindingFilter = filter
        };
    }

    private byte[]? CaptureBindings(Compilation compilation, IReadOnlyCollection<GeneratedSourceDocumentInfo> generated,
        SyntaxTree? edited, CancellationToken token)
    {
        const string interop = "Microsoft.Interop.LibraryImportGenerator/Microsoft.Interop.LibraryImportGenerator";
        if (!SupportsLiteralReuse || Variant.ErrorDiagnosticCount != 0 ||
            generated.Count != Variant.GeneratedDocumentCount ||
            generated.Any(d => d.GeneratorIdentity is not (interop or RegexIdentity))) return null;

        var names = new HashSet<string>(StringComparer.Ordinal);
        var imports = false;
        var prior = edited is not null ? BindingFilter : null;
        foreach (var tree in prior is null ? compilation.SyntaxTrees : [edited!])
        {
            var root = tree.GetCompilationUnitRoot(token);
            if (root.ContainsDiagnostics || root.Members.Any(m => m is GlobalStatementSyntax)) return null;
            foreach (var node in root.DescendantNodes(n => n is not (BlockSyntax or ArrowExpressionClauseSyntax)))
                if (node is BaseTypeSyntax or UsingDirectiveSyntax)
                    foreach (var part in node.DescendantTokens().Where(t => t.IsKind(SyntaxKind.IdentifierToken)))
                        names.Add(":" + part.ValueText);
            foreach (var identifier in root.DescendantTokens(descendIntoTrivia: true))
            {
                if (!identifier.IsKind(SyntaxKind.IdentifierToken)) continue;
                var name = identifier.ValueText;
                var key = name.EndsWith("Attribute", StringComparison.Ordinal) ? name[..^9] : name;
                if (key is "LibraryImport")
                {
                    if (identifier.Parent?.FirstAncestorOrSelf<AttributeSyntax>()?.Parent?.Parent is not MethodDeclarationSyntax method ||
                        compilation.GetSemanticModel(tree).GetDeclaredSymbol(method, token) is not IMethodSymbol symbol ||
                        !BuiltinImport(symbol, compilation)) return null;
                    imports = true;
                }
                if (key is "GeneratedComInterface" or "GeneratedComClass" or "JSImport" or "JSExport" or "VirtualMethodIndex"
                    or "JsonSerializable" or "OptionsValidator" or "LoggerMessage" or "AddValidation") return null;
                names.Add(name);
            }
        }
        if (generated.Any(d => d.GeneratorIdentity == interop) && !imports) return null;
        var bits = prior?.ToArray() ?? new byte[Math.Clamp(names.Count * 2, 64, 16384)];
        foreach (var name in names) CheckBinding(bits, name, add: true);
        return bits;
    }

    private static bool BuiltinImport(IMethodSymbol method, Compilation compilation)
    {
        var core = compilation.GetSpecialType(SpecialType.System_Object).ContainingAssembly;
        return Builtin(method.ReturnType) && method.Parameters.All(p => Builtin(p.Type) && p.GetAttributes().All(a =>
                a.AttributeClass?.ToDisplayString() == "System.Runtime.InteropServices.MarshalAsAttribute" &&
                a.NamedArguments.Length == 0))
            && method.GetReturnTypeAttributes().Length == 0
            && method.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() == "System.Runtime.InteropServices.LibraryImportAttribute"
                && a.NamedArguments.All(pair => pair.Key is "EntryPoint" or "SetLastError"));

        bool Builtin(ITypeSymbol type) => SymbolEqualityComparer.Default.Equals(type.ContainingAssembly, core)
            && (type.SpecialType is SpecialType.System_Int32 or SpecialType.System_String or SpecialType.System_IntPtr
                or SpecialType.System_UIntPtr || type is INamedTypeSymbol { TypeArguments: [{ SpecialType: SpecialType.System_Byte }] } span
                && SymbolEqualityComparer.Default.Equals(span.OriginalDefinition, compilation.GetTypeByMetadataName("System.Span`1")));
    }

    internal static bool CheckBinding(byte[] bits, string name, bool add = false)
    {
        uint hash = 2166136261;
        foreach (var ch in name) hash = unchecked((hash ^ ch) * 16777619);
        var step = (hash >> 16) | 1;
        for (var i = 0; i < 5; i++, hash = unchecked(hash + step))
        {
            var index = (int)(hash % (bits.Length * 8));
            var mask = (byte)(1 << (index & 7));
            if (add) bits[index >> 3] |= mask;
            else if ((bits[index >> 3] & mask) == 0) return false;
        }
        return true;
    }

    internal static bool CanIgnoreBody(SyntaxNode body) => !body.ContainsDirectives &&
        !body.DescendantNodes().Any(n => n is AttributeListSyntax or SimpleNameSyntax { Identifier.ValueText: "AddValidation" });

    internal string? DeclarationHash(Compilation compilation, CancellationToken token)
    {
        var paths = Sources.ToHashSet(StringComparer.Ordinal);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var tree in compilation.SyntaxTrees.Where(t => paths.Contains(t.FilePath)))
        {
            var root = tree.GetRoot(token);
            if (root.ContainsDiagnostics) return null;
            var text = tree.GetText(token).ToString();
            var inspectBodies = root.ContainsDirectives || !Ascii.IsValid(text) || text.AsSpan().ContainsAny('[', '\\') ||
                text.Contains("AddValidation", StringComparison.Ordinal);
            var start = 0;
            foreach (var method in root.DescendantNodes(n => n is not MethodDeclarationSyntax).OfType<MethodDeclarationSyntax>())
            {
                var body = (SyntaxNode?)method.Body ?? method.ExpressionBody;
                if (body is null || inspectBodies && !CanIgnoreBody(body)) continue;
                Append(text[start..body.SpanStart]);
                start = body.Span.End;
            }
            Append(text[start..]);
        }
        return Convert.ToHexString(hash.GetHashAndReset());

        void Append(string part)
        {
            hash.AppendData(BitConverter.GetBytes(part.Length));
            hash.AppendData(Encoding.UTF8.GetBytes(part));
        }
    }

    public static ProjectBuildRecipe Capture(Project project, ProjectVariantInfo variant, SemanticLoadOptions options)
    {
        var parse = (CSharpParseOptions)project.ParseOptions!;
        var compile = (CSharpCompilationOptions)project.CompilationOptions!;
        return new(variant, project.AssemblyName!, project.OutputFilePath, parse.SpecifiedLanguageVersion,
            parse.DocumentationMode, parse.PreprocessorSymbolNames.ToArray(), compile.OutputKind,
            compile.NullableContextOptions, compile.AllowUnsafe, compile.CheckOverflow, compile.OptimizationLevel,
            compile.Platform, compile.MainTypeName, compile.Usings.ToArray(),
            project.Documents.Select(d => d.FilePath!).ToArray(),
            project.AdditionalDocuments.Select(d => d.FilePath!).ToArray(),
            project.AnalyzerConfigDocuments.Select(d => d.FilePath!).ToArray(),
            project.AnalyzerReferences.Select(r => r.FullPath!).Where(File.Exists).Distinct().ToArray(),
            project.MetadataReferences.OfType<PortableExecutableReference>().Select(r =>
                new ReferenceRecipe(r.FilePath!, r.Properties.Aliases.ToArray(), r.Properties.EmbedInteropTypes)).ToArray(),
            project.ProjectReferences.Select(r => new ReferenceRecipe(SemanticLoader.VariantKeyFor(
                project.Solution.GetProject(r.ProjectId)!, options), r.Aliases.ToArray(), r.EmbedInteropTypes)).ToArray())
        {
            SupportsLiteralReuse = ProjectBuildRecipeCache.SupportsLiteralReuse(project),
            Settings = CompilerSettings.Capture(parse, compile),
            GeneratorBaseDirectory = project.CompilationOutputInfo.GeneratedFilesOutputDirectory
                ?? Path.GetDirectoryName(project.CompilationOutputInfo.AssemblyPath)
        };
    }

    [System.Text.Json.Serialization.JsonIgnore]
    public IEnumerable<string> Dependencies => References.Select(r => r.Path).Concat(Analyzers).Concat(Configs)
        .Append(Path.Combine(Path.GetDirectoryName(Variant.ProjectPath)!, "obj", "project.assets.json"));
}

internal sealed partial class ProjectBuildRecipeCache : IDisposable
{
    private readonly ConcurrentDictionary<string, Lazy<GeneratorLoader>> loaders = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, PortableExecutableReference> metadata = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, ProjectState> states = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Compilation> references = new(StringComparer.Ordinal);

    internal sealed record BodyEdit(string PreviousHash, SyntaxNode Previous, SyntaxNode Body, GeneratedSourceDocumentInfo[] Generated)
    {
        internal TextSpan Before => Previous.Span;
    }
    private static readonly ConditionalWeakTable<Compilation, BodyEdit> edits = new();
    internal static BodyEdit? EditFor(Compilation compilation) => edits.TryGetValue(compilation, out var edit) ? edit : null;

    internal sealed record Changes(IReadOnlySet<string> Paths, IReadOnlyDictionary<string, byte[]> PreviousApi,
        Func<string, GeneratedSourceDocumentInfo[]> SavedGenerated, Func<IReadOnlySet<string>, Task<string[]>> EvidenceOwners,
        Func<string, Task<HashSet<string>>> MemberNames, Func<string, OperationPartition?> Operations,
        (int Length, string Hash)? PreviousSource = null);

    internal async Task<(SemanticLoadResult Loaded, bool Cascade, Dictionary<string, byte[]> ApiHashes)> CompileAsync(
        ProjectBuildRecipe[] recipes, SemanticLoadOptions options, CancellationToken token, Changes? changes = null)
    {
        var paths = changes?.Paths ?? new HashSet<string>();
        var graph = recipes.ToDictionary(recipe => recipe.Variant.VariantKey, StringComparer.Ordinal);
        var direct = recipes.Where(r => changes is null || r.Sources.Concat(r.Additional).Any(paths.Contains))
            .Select(r => r.Variant.VariantKey).ToHashSet(StringComparer.Ordinal);
        if (paths.Any(path => !recipes.Any(r => r.Sources.Contains(path) || r.Additional.Contains(path))))
            throw new InvalidDataException("A changed source is outside the compiler recipe.");

        var dependencies = graph.ToDictionary(pair => pair.Key, pair => Closure(pair.Value, graph));
        var affected = graph.Keys.Where(id => direct.Contains(id) || dependencies[id].Overlaps(direct))
            .ToHashSet(StringComparer.Ordinal);
        foreach (var id in affected) references.TryRemove(id, out _);
        var assemblies = graph.ToDictionary(pair => pair.Key, pair =>
        {
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [pair.Value.AssemblyName] = pair.Key };
            foreach (var id in dependencies[pair.Key]) map[graph[id].AssemblyName] = id;
            return (IReadOnlyDictionary<string, string>)map;
        });
        var built = new ConcurrentDictionary<string, Compilation>(StringComparer.Ordinal);
        var directCompilations = new ConcurrentDictionary<string, Compilation>(StringComparer.Ordinal);
        var variants = new ConcurrentDictionary<string, ProjectVariantInfo>(StringComparer.Ordinal);
        var generated = new ConcurrentBag<GeneratedSourceDocumentInfo>();
        var limitations = new ConcurrentBag<ProbeLimitation>();
        var projectErrors = new ConcurrentBag<(string Project, string? Framework, Diagnostic[] Errors)>();
        var verifyGenerated = new HashSet<string>(StringComparer.Ordinal);
        var local = direct.Count == 1 && changes?.PreviousSource != null && paths.Count == 1 ? direct.Single() : null;
        var bodyOnly = false;
        await Compile(direct);
        Dictionary<string, byte[]> hashes = new(StringComparer.Ordinal);
        var cascadeRequired = false;
        if (changes is not null)
        {
            foreach (var key in direct)
            {
                using var timing = PhaseMetrics.Measure("semantic.api-hash");
                if (key == local && bodyOnly && variants[key].ErrorDiagnosticCount == 0)
                {
                    hashes[key] = changes.PreviousApi[key];
                    PhaseMetrics.Count("semantic.api-hash-reused", 1);
                }
                else hashes[key] = PublicApiHashBuilder.Compute(built[key], token);
            }
            var changed = direct.Where(key => !hashes[key].AsSpan()
                .SequenceEqual(changes.PreviousApi[key])).ToHashSet(StringComparer.Ordinal);
            cascadeRequired = changed.Count != 0;
            var cascade = graph.Keys.Where(id => dependencies[id].Overlaps(changed)).ToHashSet(StringComparer.Ordinal);
            HashSet<string>? skipped = null;
            if (changed.Count == 1 && direct.Count == 1 && cascade.Count > 0)
            {
                var key = changed.Single();
                var prior = changes.PreviousApi[key];
                var additions = variants[key].ErrorDiagnosticCount == 0
                    ? PublicApiHashBuilder.NewMembers(built[key], prior, await changes.MemberNames(key), token) : null;
                if (graph[key].Variant.ErrorDiagnosticCount == 0 &&
                    projectErrors.All(project => project.Errors.All(error => error.Id == "CS1573")) &&
                    (additions ?? TrailingParameter(built[key], changes, prior, token)) is { } names)
                {
                    var impacts = cascade.AsParallel().WithCancellation(token)
                        .ToDictionary(id => id, id => Impact(graph[id], names, changes.SavedGenerated(id), token));
                    var required = impacts.Where(p => p.Value != ApiImpact.None).Select(p => p.Key).ToHashSet(StringComparer.Ordinal);
                    skipped = cascade.Except(required).ToHashSet(StringComparer.Ordinal);
                    cascade.IntersectWith(required);
                    verifyGenerated.UnionWith(cascade.Where(id => impacts[id] != ApiImpact.Binding));
                    verifyGenerated.ExceptWith(await changes.EvidenceOwners(direct));
                }
            }
            var refreshed = direct.Concat(cascade).ToHashSet(StringComparer.Ordinal);
            var owners = await changes.EvidenceOwners(refreshed);
            if (owners.Any(id => !affected.Contains(id))) throw new InvalidDataException("Evidence outside the dependency graph.");
            cascade.UnionWith(owners);
            affected.IntersectWith(direct.Concat(cascade));
            if (cascade.Count != 0) await Compile(cascade);
            if (skipped is { Count: > 0 })
            {
                var boundary = skipped.Except(cascade).SelectMany(id => dependencies[id]).Where(cascade.Contains).Distinct();
                foreach (var id in boundary.Where(variants.ContainsKey))
                {
                    var hash = PublicApiHashBuilder.Compute(built[id], token);
                    var outputs = states[id].Outputs;
                    if (variants[id].ErrorDiagnosticCount != 0 || !hash.AsSpan().SequenceEqual(changes.PreviousApi[id]) ||
                        !OutputsMatch(outputs, changes.SavedGenerated(id)))
                        throw new InvalidDataException("A consumer changed beyond the verified API boundary.");
                    hashes[id] = hash;
                }
            }
        }
        if (!projectErrors.IsEmpty) SemanticLoader.AddCompilationErrors(projectErrors, limitations.Add);
        var profile = SemanticLoader.BuildProfile(recipes.OrderBy(r => r.Variant.ProjectName, StringComparer.Ordinal)
            .Select(r => new SemanticVariantInfo(r.Variant.ProjectName, r.Variant.ProjectPath, r.Variant.TargetFramework)).ToArray(), options);
        var report = new SemanticProbeReport("semantic-probe-1", DateTimeOffset.UtcNow.ToString("O"),
            SemanticEnvironment.Describe(Path.GetDirectoryName(options.TargetPath)!), options.TargetPath, options.Configuration, profile,
            variants.Values.OrderBy(v => v.ProjectName, StringComparer.Ordinal).ToArray(), [], [], limitations.ToArray(),
            new(variants.Count, variants.Count, variants.Count, 0, 0, 0));
        var extracted = variants.Keys.ToDictionary(id => id, id => built[id], StringComparer.Ordinal);
        var documents = generated.OrderBy(document => document.FilePath, StringComparer.Ordinal).ToArray();
        return (new(report, extracted, assemblies, documents), cascadeRequired, hashes);

        async Task Compile(IEnumerable<string> selected)
        {
            var pending = selected.SelectMany(id => dependencies[id].Append(id)).Except(built.Keys).ToHashSet();
            var checking = changes is null && pending.Count > 1 ? new ConcurrentBag<Task>() : null;
            try
            {
                while (pending.Count != 0)
                {
                    var wave = pending.Where(id => !dependencies[id].Overlaps(pending)).ToArray();
                    if (wave.Length == 0) throw new InvalidDataException("Cyclic compiler recipe.");
                    await Parallel.ForEachAsync(wave, token, CompileProject);
                    pending.ExceptWith(wave);
                }
            }
            finally
            {
                if (checking is not null) await Task.WhenAll(checking);
            }

            ValueTask CompileProject(string id, CancellationToken cancellation)
            {
                var recipe = graph[id];
                ProjectState? state = null;
                BodyEdit? edit = null;
                Compilation compilation;
                string[] indirect;
                GeneratedSourceResult[] outputs;
                using (PhaseMetrics.Measure("semantic.compilation-get"))
                {
                    var refs = recipe.ProjectReferences.Select(r => directCompilations[r.Path]
                        .ToMetadataReference([.. r.Aliases], r.EmbedInteropTypes)).ToArray();
                    if (!affected.Contains(id))
                    {
                        compilation = references.GetOrAdd(id, _ =>
                            FromSaved(recipe, refs, changes!.SavedGenerated, cancellation));
                    }
                    else
                    {
                        if (states.TryGetValue(id, out state) && changes is not null && direct.Contains(id)
                            && paths.Count == 1 && !dependencies[id].Overlaps(direct))
                            edit = state.TryEdit(recipe, changes, refs, cancellation);
                        if (edit is null)
                        {
                            if (state is null || state.Retained.Length != 0)
                                states[id] = state = Create(recipe, paths, dependencies[id].Overlaps(direct) ? null : changes?.SavedGenerated, cancellation);
                            state.Compile(paths, refs, cancellation);
                        }
                        references[id] = compilation = state!.Latest;
                    }
                    directCompilations[id] = compilation;
                    indirect = dependencies[id].Except(recipe.ProjectReferences.Select(r => r.Path)).ToArray();
                    if (indirect.Length != 0)
                        compilation = compilation.AddReferences(indirect.Select(key => built[key].ToMetadataReference()));
                    if (changes is null)
                        compilation = SemanticLoader.WithSemanticModelCache(compilation);
                    if (edit is not null) edits.Add(compilation, edit);
                    built[id] = compilation;
                    if (state is null) return ValueTask.CompletedTask;
                    outputs = edit is null ? state.Outputs : [];
                    if (verifyGenerated.Contains(id) && !dependencies[id].Any(d => !direct.Contains(d) && variants.ContainsKey(d))
                        && state.Retained.Length == 0 && OutputsMatch(outputs, changes!.SavedGenerated(id)))
                        return ValueTask.CompletedTask;
                }
                if (checking is null) Diagnose();
                else checking.Add(Task.Run(Diagnose, token));
                return ValueTask.CompletedTask;

                void Diagnose()
                {
                    using var diagnosis = PhaseMetrics.Measure("semantic.diagnostics");
                    token.ThrowIfCancellationRequested();
                    var retained = edit?.Generated ?? state.Retained;
                    var tree = edit?.Body.SyntaxTree;
                    if (id == local)
                    {
                        tree ??= BodyTree(recipe, outputs.Length + retained.Length, compilation, changes!.Operations(id), paths.Single(), token);
                        if (tree is not null && outputs.Length != 0 && !OutputsMatch(outputs, changes!.SavedGenerated(id))) tree = null;
                        bodyOnly = tree != null;
                    }
                    var scoped = tree is not null && compilation.Options.GeneralDiagnosticOption != ReportDiagnostic.Error
                        && !DiagnosticOptions.PromotesWarnings(compilation.Options.SpecificDiagnosticOptions)
                        && compilation.Options.SyntaxTreeOptionsProvider is null or DiagnosticOptions { Promoted: false };
                    var diagnostics = scoped
                        ? compilation.GetSemanticModel(tree!).GetMethodBodyDiagnostics(edit?.Body.Parent!.Span, token)
                        : compilation.GetDiagnostics(token);
                    if (scoped) PhaseMetrics.Count(edit is null ? "semantic.file-diagnostics" : "semantic.method-diagnostics", 1);
                    var errors = diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ToArray();
                    if (errors.Length > 0)
                        projectErrors.Add((recipe.Variant.ProjectName, recipe.Variant.TargetFramework, errors));
                    foreach (var document in retained) generated.Add(document);
                    var issues = new List<ProbeLimitation>();
                    foreach (var output in outputs)
                        generated.Add(SemanticLoader.DescribeGeneratedDocument(output.SourceText.ToString(), output.HintName,
                            output.SyntaxTree.FilePath, id, recipe.Variant.ProjectName, issues));
                    foreach (var issue in issues) limitations.Add(issue);
                    if (indirect.Length != 0)
                        limitations.Add(new("semantic.transitiveReferencesAdded", "Transitive project references.", indirect.Length));
                    variants[id] = recipe.Variant with
                    {
                        GeneratedDocumentCount = outputs.Length + retained.Length,
                        AddedTransitiveReferences = indirect.Length,
                        ErrorDiagnosticCount = errors.Length,
                        FirstCompilerErrorCode = errors.FirstOrDefault()?.Id
                    };
                }
            }
        }
    }

    internal static HashSet<string> Closure(ProjectBuildRecipe recipe, IReadOnlyDictionary<string, ProjectBuildRecipe> graph)
    {
        var queue = new Queue<string>(recipe.ProjectReferences.Select(r => r.Path));
        var seen = new HashSet<string>(StringComparer.Ordinal);
        while (queue.TryDequeue(out var id))
            if (seen.Add(id))
                foreach (var reference in graph[id].ProjectReferences) queue.Enqueue(reference.Path);
        return seen;
    }

    private CSharpCompilation FromSaved(ProjectBuildRecipe recipe, IEnumerable<MetadataReference> refs,
        Func<string, GeneratedSourceDocumentInfo[]> savedGenerated, CancellationToken cancellation)
    {
        var generatedSources = savedGenerated(recipe.Variant.VariantKey);
        if (generatedSources.Length != recipe.Variant.GeneratedDocumentCount ||
            generatedSources.Any(source => source.VariantKey != recipe.Variant.VariantKey || source.Text is null ||
                string.IsNullOrEmpty(source.FilePath) || source.ContentHash !=
                    Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(source.Text)))))
            throw new InvalidDataException("Invalid cached generator output.");
        var source = CreateCompilation(recipe, cancellation, out var parse).AddReferences(refs);
        return source.AddSyntaxTrees(generatedSources.Select(d =>
            CSharpSyntaxTree.ParseText(d.Text!, parse, d.FilePath!, Encoding.UTF8, cancellation)));
    }

    internal CSharpCompilation CompileDeclarations(IReadOnlyDictionary<string, ProjectBuildRecipe> graph,
        string owner, Func<string, GeneratedSourceDocumentInfo[]> savedGenerated, CancellationToken token)
    {
        var dependencies = Closure(graph[owner], graph);
        var pending = new HashSet<string>(dependencies) { owner };
        var built = new ConcurrentDictionary<string, CSharpCompilation>(StringComparer.Ordinal);
        while (pending.Count != 0)
        {
            var wave = pending.Where(k => !graph[k].ProjectReferences.Any(r => pending.Contains(r.Path))).ToArray();
            if (wave.Length == 0) throw new InvalidDataException("Cyclic compiler recipe.");
            Parallel.ForEach(wave, new ParallelOptions { CancellationToken = token }, key =>
            {
                var refs = graph[key].ProjectReferences.Select(r =>
                    built[r.Path].ToMetadataReference([.. r.Aliases], r.EmbedInteropTypes));
                built[key] = FromSaved(graph[key], refs, savedGenerated, token);
            });
            pending.ExceptWith(wave);
        }
        var compilation = built[owner].AddReferences(dependencies.Except(graph[owner].ProjectReferences.Select(r => r.Path))
            .Select(id => built[id].ToMetadataReference()));
        return WithDiagnosticOptions(compilation, graph[owner], token, out _);
    }

    internal static bool BodyOnly(ProjectBuildRecipe recipe, ProjectVariantInfo current, Compilation compilation,
        OperationPartition? prior, string path, CancellationToken token)
        => current.ErrorDiagnosticCount == 0 &&
            BodyTree(recipe, current.GeneratedDocumentCount, compilation, prior, path, token) is not null;

    private static SyntaxTree? BodyTree(ProjectBuildRecipe recipe, int generatedCount, Compilation compilation,
        OperationPartition? prior, string path, CancellationToken token)
    {
        if (prior == null || recipe.Variant.ErrorDiagnosticCount != 0 ||
            recipe.Variant.GeneratedDocumentCount != generatedCount || recipe.Additional.Contains(path)) return null;
        var index = Array.IndexOf(recipe.Sources, path);
        return (uint)index < (uint)prior.Trees.Length && prior.Trees[index].DeclarationHash is { Length: 32 } saved &&
            compilation.SyntaxTrees.ElementAtOrDefault(index) is { } tree && tree.FilePath == path &&
            saved.AsSpan().SequenceEqual(OperationDependencyCollector.DeclarationHash(tree, token)) ? tree : null;
    }

    private static bool OutputsMatch(GeneratedSourceResult[] outputs, GeneratedSourceDocumentInfo[] saved)
    {
        if (outputs.Length != saved.Length) return false;
        var byPath = saved.ToDictionary(d => d.FilePath!, StringComparer.Ordinal);
        return outputs.All(output => byPath.Remove(output.SyntaxTree.FilePath, out var prior) &&
            prior.HintName == output.HintName && prior.Text == output.SourceText.ToString());
    }

    private static PublicApiHashBuilder.AddedMembers? TrailingParameter(Compilation compilation,
        Changes changes, byte[] previousApi, CancellationToken token)
    {
        if (changes.PreviousSource is not { } prior || changes.Paths.Count != 1 ||
            compilation.SyntaxTrees.SingleOrDefault(t => changes.Paths.Contains(t.FilePath)) is not { } tree) return null;
        var edit = OptionalParameterEdit.Find(tree, prior.Length, prior.Hash, token);
        return edit?.Verify(compilation.GetSemanticModel(tree), previousApi, token) is { } method
            ? new(new(StringComparer.Ordinal) { method.Name }, new(StringComparer.Ordinal)) : null;
    }

    private enum ApiImpact { None, Generation, Binding }

    private static ApiImpact Impact(ProjectBuildRecipe recipe, PublicApiHashBuilder.AddedMembers names,
        GeneratedSourceDocumentInfo[] generated, CancellationToken token)
    {
        if (recipe.Variant.ErrorDiagnosticCount != 0 || generated.Length != recipe.Variant.GeneratedDocumentCount ||
            recipe.Usings.Any(u => names.Members.Any(u.Contains) || names.BaseTypes.Any(u.Contains)))
            return ApiImpact.Binding;
        if (recipe.BindingFilter is { Length: >= 64 and <= 16384 } bits &&
            !names.Members.Any(n => ProjectBuildRecipe.CheckBinding(bits, n)) &&
            !names.BaseTypes.Any(n => ProjectBuildRecipe.CheckBinding(bits, ":" + n))) return ApiImpact.None;
        var generate = !recipe.SupportsLiteralReuse;
        var parse = new CSharpParseOptions(recipe.LanguageVersion, recipe.DocumentationMode, preprocessorSymbols: recipe.Defines);
        foreach (var source in generated)
        {
            if (source.GeneratorIdentity != ProjectBuildRecipe.RegexIdentity) generate = true;
            if (source.Text == null || ReferencesChange(CSharpSyntaxTree.ParseText(source.Text, parse, cancellationToken: token)))
                return ApiImpact.Binding;
        }
        foreach (var path in recipe.Sources)
            if (ReferencesChange(CSharpSyntaxTree.ParseText(Read(path, recipe.ChecksumAlgorithm, token), parse, path, token)))
                return ApiImpact.Binding;
        return generate ? ApiImpact.Generation : ApiImpact.None;

        bool ReferencesChange(SyntaxTree tree)
        {
            var root = tree.GetCompilationUnitRoot(token);
            if (root.ContainsDiagnostics) return true;
            if (root.Members.Any(member => member is GlobalStatementSyntax)) generate = true;
            foreach (var identifier in root.DescendantTokens(descendIntoTrivia: true))
            {
                if (!identifier.IsKind(SyntaxKind.IdentifierToken)) continue;
                var name = identifier.ValueText;
                if (names.Members.Contains(name) || names.BaseTypes.Contains(name) &&
                    identifier.Parent!.AncestorsAndSelf().Any(n => n is BaseTypeSyntax or UsingDirectiveSyntax)) return true;
                var key = name.EndsWith("Attribute", StringComparison.Ordinal) ? name[..^9] : name;
                if (key is "LibraryImport" or "GeneratedComInterface" or "GeneratedComClass" or "JSImport" or "JSExport"
                    or "VirtualMethodIndex" or "JsonSerializable" or "OptionsValidator" or "LoggerMessage" or "AddValidation")
                    generate = true;
            }
            return false;
        }
    }

    private CSharpCompilation CreateCompilation(ProjectBuildRecipe recipe, CancellationToken token, out CSharpParseOptions parseOptions)
    {
        var invocation = invocations?[recipe.Variant.VariantKey];
        var settings = recipe.Settings;
        var parse = parseOptions = invocation?.Parse ?? new CSharpParseOptions(
            recipe.LanguageVersion, recipe.DocumentationMode, preprocessorSymbols: recipe.Defines).WithFeatures(settings?.Features);
        var options = invocation?.Options ?? new CSharpCompilationOptions(recipe.OutputKind, mainTypeName: recipe.Main, usings: recipe.Usings,
            optimizationLevel: recipe.Optimization, checkOverflow: recipe.Checked, allowUnsafe: recipe.Unsafe,
            platform: recipe.Platform, nullableContextOptions: recipe.Nullable,
            warningLevel: settings?.WarningLevel ?? 4, generalDiagnosticOption: settings?.General ?? ReportDiagnostic.Default,
            specificDiagnosticOptions: settings?.Diagnostics, reportSuppressedDiagnostics: settings?.ReportSuppressed ?? false);
        var trees = new SyntaxTree[recipe.Sources.Length];
        var references = new PortableExecutableReference[recipe.References.Length];
        void Load(int i)
        {
            token.ThrowIfCancellationRequested();
            if (i < trees.Length)
            {
                var path = recipe.Sources[i];
                trees[i] = CSharpSyntaxTree.ParseText(Read(path, recipe.ChecksumAlgorithm, token), parse, path, token);
                return;
            }
            i -= trees.Length;
            var r = recipe.References[i];
            references[i] = metadata.GetOrAdd(r.Path, static path => MetadataReference.CreateFromFile(path))
                .WithAliases(r.Aliases).WithEmbedInteropTypes(r.EmbedInteropTypes);
        }
        var count = trees.Length + references.Length;
        if (trees.Length < 32)
            for (var i = 0; i < count; i++) Load(i);
        else
            Parallel.For(0, count, new ParallelOptions { CancellationToken = token }, Load);
        return CSharpCompilation.Create(recipe.AssemblyName, trees, references, options);
    }

    private static CSharpCompilation WithDiagnosticOptions(CSharpCompilation compilation, ProjectBuildRecipe recipe,
        CancellationToken token, out AnalyzerConfigSet configs)
    {
        configs = AnalyzerConfigSet.Create(recipe.Configs.Select(path => AnalyzerConfig.Parse(Read(path, recipe.ChecksumAlgorithm, token), path)).ToImmutableArray());
        return compilation.WithOptions(compilation.Options.WithSyntaxTreeOptionsProvider(new DiagnosticOptions(configs, recipe.Sources)));
    }

    private ProjectState Create(ProjectBuildRecipe recipe, IReadOnlySet<string> paths,
        Func<string, GeneratedSourceDocumentInfo[]>? savedGenerated, CancellationToken token)
    {
        var compilation = CreateCompilation(recipe, token, out var parse);

        GeneratedSourceDocumentInfo[] retained = [];
        var analyzersToRun = recipe.Analyzers;
        if (savedGenerated is not null && recipe.GeneratorDeclarations is not null
            && paths.All(path => recipe.Sources.Contains(path) && !recipe.Additional.Contains(path))
            && recipe.GeneratorDeclarations == recipe.DeclarationHash(compilation, token))
        {
            retained = savedGenerated(recipe.Variant.VariantKey);
            if (retained.Length > 0 && CanRetain(recipe, retained))
            {
                PhaseMetrics.Count("semantic.generated-reused", retained.Length);
                if (recipe.Configs.Any(path => !OnlyBuildAndStyleSettings(Read(path, recipe.ChecksumAlgorithm, token))))
                    compilation = WithDiagnosticOptions(compilation, recipe, token, out _);
                return new(compilation, null, [], retained, recipe.ChecksumAlgorithm);
            }
            if (SdkRazorCompiler(recipe.Analyzers) is not { } razor ||
                retained.Any(d => d.GeneratorIdentity != ProjectBuildRecipe.RazorIdentity))
                retained = [];
            else if (retained.Length > 0)
            {
                analyzersToRun = recipe.Analyzers.Where(a => a != razor).ToArray();
            }
        }
        compilation = WithDiagnosticOptions(compilation, recipe, token, out var configs);
        var shared = SharedRazorLoader(analyzersToRun);
        GeneratorLoader LoaderFor(string path)
        {
            if (sdkAnalyzers?.Contains(path) == true) return sdkLoader!;
            if (shared is not null && (path == shared.Compiler || path == shared.Utilities))
                return shared.Loader;
            return loaders.GetOrAdd(Path.GetDirectoryName(path)!,
                static _ => new Lazy<GeneratorLoader>(() => new GeneratorLoader())).Value;
        }
        foreach (var path in analyzersToRun)
            LoaderFor(path).AddDependencyLocation(path);
        var analyzers = analyzersToRun.Select(path => new AnalyzerFileReference(path, LoaderFor(path)));
        var generators = new List<ISourceGenerator>();
        var supportsLiteralReuse = invocations is not null;
        foreach (var analyzer in analyzers)
        {
            analyzer.AnalyzerLoadFailed += (_, failure) =>
            {
                if (failure.ErrorCode != AnalyzerLoadFailureEventArgs.FailureErrorCode.NoAnalyzers)
                    throw new InvalidDataException("Unable to load a cached generator.", failure.Exception);
            };
            var loaded = analyzer.GetGenerators(LanguageNames.CSharp);
            supportsLiteralReuse = supportsLiteralReuse && loaded.All(g => KnownGenerator(g, analyzer.FullPath));
            generators.AddRange(loaded);
        }
        var additional = recipe.Additional.Select(path => (AdditionalText)new Input(path, Read(path, recipe.ChecksumAlgorithm, token))).ToArray();
        var driver = CSharpGeneratorDriver.Create(generators, additional, parse, new Configs(configs),
            new GeneratorDriverOptions(IncrementalGeneratorOutputKind.None, false, recipe.GeneratorBaseDirectory));
        return new(compilation, driver, additional, retained, recipe.ChecksumAlgorithm)
        {
            SupportsLiteralReuse = supportsLiteralReuse
        };
    }

    private static bool OnlyBuildAndStyleSettings(SourceText config)
    {
        foreach (var line in config.ToString().AsSpan().EnumerateLines())
        {
            var entry = line.Trim();
            if (!entry.IsEmpty && entry[0] != '[' && !entry.SequenceEqual("is_global = true") &&
                !entry.StartsWith("build_property.") && !entry.StartsWith("build_metadata.") &&
                !entry.StartsWith("csharp_style_") && !entry.StartsWith("dotnet_style_")) return false;
        }
        return true;
    }

    private static bool CanRetain(ProjectBuildRecipe recipe, GeneratedSourceDocumentInfo[] generated) =>
        recipe.SupportsLiteralReuse && generated.Length == recipe.Variant.GeneratedDocumentCount
        && generated.All(d => d.GeneratorIdentity is ProjectBuildRecipe.RegexIdentity or ProjectBuildRecipe.RazorIdentity);

    internal static bool SupportsLiteralReuse(Project project)
    {
        foreach (var reference in project.AnalyzerReferences)
        {
            if (reference is not AnalyzerFileReference file || !File.Exists(file.FullPath)) return false;
            var failed = false;
            void Check(object? sender, AnalyzerLoadFailureEventArgs error)
            {
                if (error.ErrorCode != AnalyzerLoadFailureEventArgs.FailureErrorCode.NoAnalyzers)
                    failed = true;
            }

            file.AnalyzerLoadFailed += Check;
            try
            {
                if (!file.GetGenerators(LanguageNames.CSharp).All(g => KnownGenerator(g, file.FullPath)) || failed)
                    return false;
            }
            finally { file.AnalyzerLoadFailed -= Check; }
        }
        return true;
    }

    private static bool KnownGenerator(ISourceGenerator generator, string path)
        => KnownSdkGenerator(generator) ||
            generator.GetGeneratorType().FullName == "Microsoft.NET.Sdk.Razor.SourceGenerators.RazorSourceGenerator"
            && SdkRazorCompiler([path]) == path;

    private static bool KnownSdkGenerator(ISourceGenerator generator)
    {
        var type = generator.GetGeneratorType();
        var name = type.Assembly.GetName();
        if (name.Version?.Major is not (10 or 11)) return false;
        return Convert.ToHexString(name.GetPublicKeyToken() ?? []) switch
        {
            "ADB9793829DDAE60" => type.FullName is "Microsoft.Extensions.Logging.Generators.LoggerMessageGenerator"
                or "Microsoft.Extensions.Options.Generators.OptionsValidatorGenerator"
                or "Microsoft.AspNetCore.SourceGenerators.PublicProgramSourceGenerator"
                or "Microsoft.Extensions.Validation.ValidationsGenerator",
            "B03F5F7F11D50A3A" => type.FullName is "Microsoft.Interop.ComClassGenerator"
                or "Microsoft.Interop.ComInterfaceGenerator" or "Microsoft.Interop.VtableIndexStubGenerator"
                or "Microsoft.Interop.JavaScript.JSExportGenerator" or "Microsoft.Interop.JavaScript.JSImportGenerator"
                or "Microsoft.Interop.LibraryImportGenerator" or "System.Text.RegularExpressions.Generator.RegexGenerator",
            "CC7B13FFCD2DDD51" => type.FullName == "System.Text.Json.SourceGeneration.JsonSourceGenerator",
            _ => false
        };
    }

    internal static string? SdkRazorCompiler(string[] analyzers)
    {
        var path = analyzers.FirstOrDefault(p => Path.GetFileName(p) == "Microsoft.CodeAnalysis.Razor.Compiler.dll");
        if (path == null || !path.Replace('\\', '/').EndsWith("/Sdks/Microsoft.NET.Sdk.Razor/source-generators/Microsoft.CodeAnalysis.Razor.Compiler.dll", StringComparison.Ordinal))
            return null;
        var sdk = Path.GetFullPath("../../..", Path.GetDirectoryName(path)!);
        var packs = Path.GetFullPath("../../packs", sdk);
        if (analyzers.Any(a => !a.StartsWith(sdk + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            && !a.StartsWith(packs + Path.DirectorySeparatorChar, StringComparison.Ordinal)))
            return null;
        var name = AssemblyName.GetAssemblyName(path);
        return name.Version?.Major == 11 && Convert.ToHexString(name.GetPublicKeyToken() ?? []) == "ADB9793829DDAE60" ? path : null;
    }

    internal static SourceText Read(string path, SourceHashAlgorithm algorithm, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1);
        var length = input.Length;
        if (length > 32 * 1024) return SourceText.From(input, checksumAlgorithm: algorithm);
        var buffer = new byte[(int)length];
        input.ReadExactly(buffer);
        if (input.Length != length) throw new IOException("Compiler input changed while reading.");
        if (buffer is [0 or 0xFE or 0xFF, ..])
            return SourceText.From(new MemoryStream(buffer), checksumAlgorithm: algorithm);
        return SourceText.From(buffer, buffer.Length, checksumAlgorithm: algorithm);
    }

    internal static SyntaxTree Update(SyntaxTree tree, SourceHashAlgorithm algorithm, CancellationToken token)
    {
        var previous = tree.GetText(token);
        var next = Read(tree.FilePath, algorithm, token);
        if (previous.ChecksumAlgorithm == algorithm && previous.Encoding is { } before && next.Encoding is { } after
            && before.WebName == after.WebName && before.Preamble.SequenceEqual(after.Preamble))
        {
            var oldText = previous.ToString().AsSpan();
            var text = next.ToString().AsSpan();
            var start = oldText.CommonPrefixLength(text);
            var suffix = 0;
            while (suffix < Math.Min(oldText.Length, text.Length) - start && oldText[^(suffix + 1)] == text[^(suffix + 1)])
                suffix++;
            var change = new TextChange(TextSpan.FromBounds(start, oldText.Length - suffix), text[start..^suffix].ToString());
            var updated = previous.WithChanges(change);
            if (updated.GetChecksum().AsSpan().SequenceEqual(next.GetChecksum().AsSpan())) next = updated;
        }
        return tree.WithChangedText(next);
    }

    private sealed class ProjectState(CSharpCompilation compilation, GeneratorDriver? driver, AdditionalText[] additional,
        GeneratedSourceDocumentInfo[] retained, SourceHashAlgorithm algorithm)
    {
        internal GeneratedSourceDocumentInfo[] Retained => retained;
        internal bool SupportsLiteralReuse { get; init; }
        private bool initial = true;
        internal GeneratedSourceResult[] Outputs => driver?.GetRunResult().Results.SelectMany(r => r.GeneratedSources).ToArray() ?? [];

        internal Compilation Latest { get; private set; } = null!;

        internal BodyEdit? TryEdit(ProjectBuildRecipe recipe, Changes changes, CompilationReference[] references,
            CancellationToken token)
        {
            if (!recipe.SupportsLiteralReuse || recipe.Variant.ErrorDiagnosticCount != 0 ||
                changes.PreviousSource is not { } saved || recipe.Additional.Any(changes.Paths.Contains)) return null;
            var path = changes.Paths.Single();
            var index = Array.IndexOf(recipe.Sources, path);
            if (index < 0 || compilation.SyntaxTrees.ElementAtOrDefault(index) is not { } tree || tree.FilePath != path)
                return null;
            var prior = tree.GetText(token);
            if (prior.Length + (prior.Encoding?.GetPreamble().Length > 0 ? 1 : 0) != saved.Length
                || prior.ChecksumAlgorithm != SourceHashAlgorithm.Sha256
                || Convert.ToHexStringLower(prior.GetChecksum().AsSpan()) != saved.Hash) return null;
            var dependencies = Latest.References.OfType<CompilationReference>().ToArray();
            if (dependencies.Length != references.Length || !dependencies.Zip(references).All(p =>
                    ReferenceEquals(p.First.Compilation, p.Second.Compilation) && p.First.Properties == p.Second.Properties))
                return null;
            var generated = changes.SavedGenerated(recipe.Variant.VariantKey);
            if (!CanRetain(recipe, generated) || !(retained.Length > 0 ? retained.SequenceEqual(generated)
                : OutputsMatch(Outputs, generated))) return null;

            var updated = Update(tree, algorithm, token);
            var ranges = updated.GetText(token).GetChangeRanges(prior);
            if (ranges is not [var change] || Body(tree, change.Span) is not { } before
                || Body(updated, new(change.Span.Start, change.NewLength)) is not { } after
                || before.SpanStart != after.SpanStart || before.RawKind != after.RawKind
                || before.Span.Length + change.NewLength - change.Span.Length != after.Span.Length) return null;
            compilation = compilation.ReplaceSyntaxTree(tree, updated);
            Latest = Latest.ReplaceSyntaxTree(tree, updated);
            PhaseMetrics.Count("semantic.generated-reused", generated.Length);
            PhaseMetrics.Count("semantic.trees-replaced", 1);
            return new(saved.Hash, before, after, generated);

            SyntaxNode? Body(SyntaxTree source, TextSpan span)
            {
                var root = source.GetRoot(token);
                if (root.ContainsDiagnostics || root.FindNode(span).FirstAncestorOrSelf<MethodDeclarationSyntax>() is not { } method)
                    return null;
                var body = (SyntaxNode?)method.Body ?? method.ExpressionBody;
                return body is not null && body.Span.Contains(span) && ProjectBuildRecipe.CanIgnoreBody(body) ? body : null;
            }
        }

        internal void Compile(IReadOnlySet<string> paths, IEnumerable<MetadataReference> references, CancellationToken token)
        {
            if (!initial)
            {
                foreach (var tree in compilation.SyntaxTrees.Where(t => paths.Contains(t.FilePath)))
                    compilation = compilation.ReplaceSyntaxTree(tree, Update(tree, algorithm, token));
                for (var i = 0; i < additional.Length; i++)
                {
                    var current = additional[i];
                    if (!paths.Contains(current.Path)) continue;
                    additional[i] = new Input(current.Path, Read(current.Path, algorithm, token));
                    driver = driver!.ReplaceAdditionalText(current, additional[i]);
                }
            }
            initial = false;
            Compilation result = compilation.AddReferences(references);
            if (driver is not null)
            {
                driver = driver.RunGeneratorsAndUpdateCompilation(result, out result, out _, token);
                if (driver.GetRunResult().Results.Any(r => r.Exception != null))
                    throw new InvalidDataException("Source generation failed.");
            }
            Latest = retained.Length == 0 ? result : result.AddSyntaxTrees(retained.Select(d =>
                CSharpSyntaxTree.ParseText(d.Text!, (CSharpParseOptions)compilation.SyntaxTrees.First().Options,
                    d.FilePath!, Encoding.UTF8, token)));
        }
    }

    private sealed class Input(string path, SourceText text) : AdditionalText
    {
        public override string Path => path;
        public override SourceText GetText(CancellationToken cancellationToken = default) => text;
    }

    private sealed class DiagnosticOptions(AnalyzerConfigSet configs, string[] sources) : SyntaxTreeOptionsProvider
    {
        private sealed class SourceOptions(AnalyzerConfigOptionsResult result)
        {
            internal GeneratedKind Generated { get; } = ReadGeneratedKind(result);
            internal ImmutableDictionary<string, ReportDiagnostic> TreeOptions { get; } = result.TreeOptions;
        }

        private readonly Dictionary<string, SourceOptions> files = sources.ToDictionary(
            path => path, path => new SourceOptions(configs.GetOptionsForSourcePath(path)), StringComparer.Ordinal);

        internal static bool PromotesWarnings(ImmutableDictionary<string, ReportDiagnostic> values)
            => values.Any(p => p.Value == ReportDiagnostic.Error && p.Key.StartsWith("CS", StringComparison.OrdinalIgnoreCase)
                && p.Key is not ("CS0168" or "CS0219"));

        internal bool Promoted => PromotesWarnings(configs.GlobalConfigOptions.TreeOptions)
            || files.Values.Any(file => PromotesWarnings(file.TreeOptions));

        public override GeneratedKind IsGenerated(SyntaxTree tree, CancellationToken cancellationToken)
            => files.TryGetValue(tree.FilePath, out var options)
                ? options.Generated
                : ReadGeneratedKind(configs.GetOptionsForSourcePath(tree.FilePath));

        private static GeneratedKind ReadGeneratedKind(AnalyzerConfigOptionsResult options)
            => options.AnalyzerOptions.TryGetValue("generated_code", out var value) && bool.TryParse(value, out var generated)
                ? generated ? GeneratedKind.MarkedGenerated : GeneratedKind.NotGenerated
                : GeneratedKind.Unknown;

        public override bool TryGetDiagnosticValue(SyntaxTree tree, string diagnosticId, CancellationToken cancellationToken,
            out ReportDiagnostic severity)
        {
            severity = ReportDiagnostic.Default;
            return files.TryGetValue(tree.FilePath, out var options) && options.TreeOptions.TryGetValue(diagnosticId, out severity);
        }

        public override bool TryGetGlobalDiagnosticValue(string diagnosticId, CancellationToken cancellationToken,
            out ReportDiagnostic severity)
            => configs.GlobalConfigOptions.TreeOptions.TryGetValue(diagnosticId, out severity);
    }

    private sealed class Configs(AnalyzerConfigSet configs) : AnalyzerConfigOptionsProvider
    {
        public override AnalyzerConfigOptions GlobalOptions { get; } = new Options(configs.GlobalConfigOptions.AnalyzerOptions);
        public override AnalyzerConfigOptions GetOptions(SyntaxTree tree) => For(tree.FilePath);
        public override AnalyzerConfigOptions GetOptions(AdditionalText textFile) => For(textFile.Path);
        private AnalyzerConfigOptions For(string path) => new Options(configs.GetOptionsForSourcePath(path).AnalyzerOptions);

        internal sealed class Options(ImmutableDictionary<string, string> values) : AnalyzerConfigOptions
        {
            public override IEnumerable<string> Keys => values.Keys;
            public override bool TryGetValue(string key, [NotNullWhen(true)] out string? value) => values.TryGetValue(key, out value);
        }
    }

    public void Dispose()
    {
        preparation?.GetAwaiter().GetResult();
        foreach (var loader in loaders.Values)
            if (loader.IsValueCreated) loader.Value.Unload();
    }

    private sealed record RazorSdk(string Compiler, string Utilities, DateTime CompilerStamp, DateTime UtilitiesStamp)
    {
        internal GeneratorLoader Loader => Resident.Value;
        private static readonly Lazy<GeneratorLoader> Resident = new(() => new GeneratorLoader(collectible: false));
    }

    private static RazorSdk? pinnedRazor;

    private static RazorSdk? SharedRazorLoader(string[] analyzers)
    {
        if (SdkRazorCompiler(analyzers) is not { } compiler) return null;
        var utilities = Path.Combine(Path.GetDirectoryName(compiler)!, "Microsoft.AspNetCore.Razor.Utilities.Shared.dll");
        if (!analyzers.Contains(utilities, StringComparer.Ordinal)) return null;
        var sdk = new RazorSdk(compiler, utilities, File.GetLastWriteTimeUtc(compiler), File.GetLastWriteTimeUtc(utilities));
        var pinned = Interlocked.CompareExchange(ref pinnedRazor, sdk, null);
        return pinned == null || pinned == sdk ? sdk : null;
    }

    private sealed class GeneratorLoader(bool collectible = true) : AssemblyLoadContext(isCollectible: collectible), IAnalyzerAssemblyLoader
    {
        private readonly ConcurrentDictionary<string, string> paths = new(StringComparer.OrdinalIgnoreCase);

        public void AddDependencyLocation(string path) => paths[Path.GetFileNameWithoutExtension(path)] = path;
        public Assembly LoadFromPath(string path) => LoadFromAssemblyPath(path);
        protected override Assembly? Load(AssemblyName name)
            => name.Name is { } key && !key.StartsWith("Microsoft.CodeAnalysis", StringComparison.Ordinal)
                && paths.TryGetValue(key, out var path) ? LoadFromAssemblyPath(path) : null;
    }
}
