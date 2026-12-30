namespace SharpDeps.Analysis.Roslyn;

using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using Microsoft.CodeAnalysis.Diagnostics;
using SharpDeps.Analysis.Core.Text;
using SharpDeps.Analysis.Roslyn.Evidence;

internal sealed record ReferenceRecipe(string Path, string[] Aliases, bool EmbedInteropTypes);

internal sealed record CompilerSettings(
    int WarningLevel, ReportDiagnostic General, bool ReportSuppressed,
    KeyValuePair<string, ReportDiagnostic>[] Diagnostics, KeyValuePair<string, string>[] Features);

internal sealed record ProjectBuildRecipe(ProjectVariantInfo Variant, string AssemblyName, string? Output,
    LanguageVersion LanguageVersion, DocumentationMode DocumentationMode, string[] Defines,
    OutputKind OutputKind, NullableContextOptions Nullable, bool Unsafe, bool Checked, OptimizationLevel Optimization,
    Platform Platform, string? Main, string[] Usings, string[] Sources, string[] Additional, string[] Configs,
    string[] Analyzers, ReferenceRecipe[] References, ReferenceRecipe[] ProjectReferences)
{
    internal const string RegexIdentity = "System.Text.RegularExpressions.Generator/System.Text.RegularExpressions.Generator.RegexGenerator";
    internal const string RazorGenerator = "Microsoft.NET.Sdk.Razor.SourceGenerators.RazorSourceGenerator";
    internal const string RazorIdentity = "Microsoft.CodeAnalysis.Razor.Compiler/" + RazorGenerator;
    internal string Key => Variant.VariantKey;
    public SourceHashAlgorithm ChecksumAlgorithm { get; init; } = SourceHashAlgorithm.Sha256;
    public bool SupportsLiteralReuse { get; init; }
    public string? GeneratorBaseDirectory { get; init; }
    public string? GeneratorDeclarations { get; init; }
    public byte[]? BindingFilter { get; init; }
    public CompilerSettings? Settings { get; init; }

    internal CSharpParseOptions ParseOptions() => new(LanguageVersion, DocumentationMode, preprocessorSymbols: Defines);

    internal ProjectBuildRecipe(ProjectVariantInfo variant, string assembly, string? output,
        CSharpParseOptions parse, CSharpCompilationOptions compile, string[] sources, string[] additional,
        string[] configs, string[] analyzers, ReferenceRecipe[] references, ReferenceRecipe[] projects)
        : this(variant, assembly, output, parse.SpecifiedLanguageVersion, parse.DocumentationMode,
            parse.PreprocessorSymbolNames.ToArray(), compile.OutputKind, compile.NullableContextOptions, compile.AllowUnsafe,
            compile.CheckOverflow, compile.OptimizationLevel, compile.Platform, compile.MainTypeName, compile.Usings.ToArray(),
            sources, additional, configs, analyzers, references, projects)
        => Settings = new(compile.WarningLevel, compile.GeneralDiagnosticOption, compile.ReportSuppressedDiagnostics,
            compile.SpecificDiagnosticOptions.OrderBy(item => item.Key, StringComparer.Ordinal).ToArray(),
            parse.Features.OrderBy(item => item.Key, StringComparer.Ordinal).ToArray());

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

        var names = new HashSet<string>();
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
                if (GeneratorTrigger(name) is { } trigger)
                {
                    if (trigger != "LibraryImport") return null;
                    if (identifier.Parent?.FirstAncestorOrSelf<AttributeSyntax>()?.Parent?.Parent is not MethodDeclarationSyntax method ||
                        compilation.GetSemanticModel(tree).GetDeclaredSymbol(method, token) is not IMethodSymbol symbol ||
                        !BuiltinImport(symbol, compilation)) return null;
                    imports = true;
                }
                names.Add(name);
            }
        }
        if (generated.Any(d => d.GeneratorIdentity == interop) && !imports) return null;
        var bits = prior?.ToArray() ?? new byte[Math.Clamp(names.Count * 2, 64, 16384)];
        foreach (var name in names) SymbolNameFilter.Check(bits, name, add: true);
        return bits;
    }

    internal static string? GeneratorTrigger(string name)
    {
        var key = name.EndsWith("Attribute", StringComparison.Ordinal) ? name[..^9] : name;
        return key is "LibraryImport" or "GeneratedComInterface" or "GeneratedComClass" or "JSImport" or "JSExport"
            or "VirtualMethodIndex" or "JsonSerializable" or "OptionsValidator" or "LoggerMessage" or "AddValidation" ? key : null;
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

    internal SyntaxTree? SourceTree(Compilation compilation, string path, out int index)
    {
        index = Array.IndexOf(Sources, path);
        return index >= 0 && compilation.SyntaxTrees.ElementAtOrDefault(index) is { } tree && tree.FilePath == path ? tree : null;
    }

    internal static IEnumerable<SyntaxNode> MethodBodies(SyntaxNode root)
    {
        foreach (var method in root.DescendantNodes(n => n is not MethodDeclarationSyntax).OfType<MethodDeclarationSyntax>())
            if (((SyntaxNode?)method.Body ?? method.ExpressionBody) is { ContainsDirectives: false } body)
                yield return body;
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
            foreach (var body in MethodBodies(root))
            {
                if (inspectBodies && !CanIgnoreBody(body)) continue;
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
        return new(variant, project.AssemblyName!, project.OutputFilePath, parse, compile,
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
    private readonly ConcurrentDictionary<(string Path, long WriteTicks, long Length), Lazy<PortableExecutableReference>> metadata;
    private readonly ConcurrentDictionary<string, PortableExecutableReference> pinned = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, ProjectState> states = new();
    private readonly ConcurrentDictionary<string, Compilation> references = new();

    internal ProjectBuildRecipeCache() => metadata = new();
    private ProjectBuildRecipeCache(ProjectBuildRecipeCache source) => metadata = source.metadata;

    internal ProjectBuildRecipeCache ShareMetadata() => new(this);

    internal void PrepareReference(string path)
    {
        using var image = Reference(path).GetMetadata();
    }

    internal void PrepareBinding(string runtime, CancellationToken token)
    {
        var tree = CSharpSyntaxTree.ParseText("class Binding { string Format(object value) => value.ToString(); }",
            cancellationToken: token);
        var compilation = CSharpCompilation.Create("SharpDeps.Binding", [tree], [Reference(runtime)]);
        var model = compilation.GetSemanticModel(tree);
        _ = model.GetMethodBodyDiagnostics(cancellationToken: token);
        var call = tree.GetRoot(token).DescendantNodes().OfType<InvocationExpressionSyntax>().Single();
        _ = model.GetOperation(call, token);
    }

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
        var graph = recipes.ToDictionary(recipe => recipe.Key);
        var direct = recipes.Where(r => changes is null || r.Sources.Concat(r.Additional).Any(paths.Contains))
            .Select(r => r.Key).ToHashSet();
        if (paths.Any(path => !recipes.Any(r => r.Sources.Contains(path) || r.Additional.Contains(path))))
            throw new InvalidDataException("A changed source is outside the compiler recipe.");

        var dependencies = graph.ToDictionary(pair => pair.Key, pair => Reachable(pair.Value, graph));
        var bindings = graph.ToDictionary(pair => pair.Key, pair => Closure(pair.Value, graph, dependencies[pair.Key]));
        var affected = graph.Keys.Where(id => direct.Contains(id) || dependencies[id].Overlaps(direct))
            .ToHashSet();
        foreach (var id in affected) references.TryRemove(id, out _);
        var assemblies = graph.ToDictionary(pair => pair.Key, pair =>
        {
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [pair.Value.AssemblyName] = pair.Key };
            foreach (var id in bindings[pair.Key]) map[graph[id].AssemblyName] = id;
            return (IReadOnlyDictionary<string, string>)map;
        });
        var built = new ConcurrentDictionary<string, Compilation>();
        var variants = new ConcurrentDictionary<string, ProjectVariantInfo>();
        var generated = new ConcurrentBag<GeneratedSourceDocumentInfo>();
        var limitations = new ConcurrentBag<ProbeLimitation>();
        Action<ProbeLimitation> reportIssue = limitations.Add;
        var projectErrors = new ConcurrentBag<(string Project, string? Framework, Diagnostic[] Errors)>();
        var verifyGenerated = new HashSet<string>();
        var local = direct.Count == 1 && changes?.PreviousSource != null && paths.Count == 1 ? direct.Single() : null;
        var bodyOnly = false;
        await Compile(direct);
        Dictionary<string, byte[]> hashes = new();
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
                .SequenceEqual(changes.PreviousApi[key])).ToHashSet();
            cascadeRequired = changed.Count != 0;
            var cascade = graph.Keys.Where(id => dependencies[id].Overlaps(changed)).ToHashSet();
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
                    var required = impacts.Where(p => p.Value != ApiImpact.None).Select(p => p.Key).ToHashSet();
                    skipped = cascade.Except(required).ToHashSet();
                    cascade.IntersectWith(required);
                    verifyGenerated.UnionWith(cascade.Where(id => impacts[id] != ApiImpact.Binding));
                    verifyGenerated.ExceptWith(await changes.EvidenceOwners(direct));
                }
            }
            var refreshed = direct.Concat(cascade).ToHashSet();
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
        if (!projectErrors.IsEmpty) SemanticLoader.AddCompilationErrors(projectErrors, reportIssue);
        var profile = SemanticLoader.BuildProfile(recipes.OrderBy(r => r.Variant.ProjectName, StringComparer.Ordinal)
            .Select(r => new SemanticVariantInfo(r.Variant.ProjectName, r.Variant.ProjectPath, r.Variant.TargetFramework)).ToArray(), options);
        var report = new SemanticProbeReport(profile,
            variants.Values.OrderBy(v => v.ProjectName, StringComparer.Ordinal).ToArray(), [], [], limitations.ToArray(), 0);
        var extracted = variants.Keys.ToDictionary(id => id, id => built[id]);
        var documents = generated.OrderBy(document => document.FilePath, StringComparer.Ordinal).ToArray();
        return (new(report, extracted, assemblies, documents), cascadeRequired, hashes);

        async Task Compile(IEnumerable<string> selected)
        {
            var pending = selected.SelectMany(id => dependencies[id].Append(id)).Except(built.Keys).ToHashSet();
            var checking = changes is null && pending.Count > 1 ? new ConcurrentBag<Task>() : null;
            try
            {
                foreach (var wave in BuildOrder(graph, pending))
                    await Parallel.ForEachAsync(wave, token, CompileProject);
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
                    var refs = DirectReferences(recipe, references);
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
                    indirect = bindings[id].Except(recipe.ProjectReferences.Select(r => r.Path)).ToArray();
                    if (indirect.Length != 0)
                        compilation = compilation.AddReferences(indirect.Select(key => built[key].ToMetadataReference()));
                    if (changes is null)
                        compilation = SemanticLoader.WithSemanticModelCache(compilation);
                    if (edit is not null) edits.Add(compilation, edit);
                    built[id] = compilation;
                    if (state is null) return ValueTask.CompletedTask;
                    outputs = edit is null ? state.Outputs : [];
                    if (verifyGenerated.Contains(id) && !dependencies[id].Any(d => !direct.Contains(d) && variants.ContainsKey(d))
                        && state.GeneratorErrorCount == 0 && state.Retained.Length == 0 && OutputsMatch(outputs, changes!.SavedGenerated(id)))
                        return ValueTask.CompletedTask;
                }
                var canRegenerate = recipe.ProjectReferences.Length != 0 && !recipe.SupportsLiteralReuse && !state.SupportsLiteralReuse;
                if (checking is null || canRegenerate) Diagnose();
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
                    if (canRegenerate && errors.Any(SemanticLoader.MissingMember) &&
                        state.Regenerate(compilation, token) is { } regenerated)
                    {
                        references[id] = state.Latest;
                        built[id] = changes is null ? SemanticLoader.WithSemanticModelCache(regenerated) : regenerated;
                        outputs = state.Outputs;
                        errors = [];
                    }
                    if (errors.Length > 0)
                        projectErrors.Add((recipe.Variant.ProjectName, recipe.Variant.TargetFramework, errors));
                    foreach (var document in retained) generated.Add(document);
                    foreach (var output in outputs)
                        generated.Add(SemanticLoader.DescribeGeneratedDocument(output.SourceText.ToString(), output.HintName,
                            output.SyntaxTree.FilePath, id, recipe.Variant.ProjectName, reportIssue));
                    if (indirect.Length != 0)
                        limitations.Add(new("semantic.transitiveReferencesAdded", "Transitive project references.", indirect.Length));
                    variants[id] = recipe.Variant with
                    {
                        GeneratedDocumentCount = outputs.Length + retained.Length,
                        AddedTransitiveReferences = indirect.Length,
                        ErrorDiagnosticCount = errors.Length + state.GeneratorErrorCount,
                        GeneratorErrorCount = state.GeneratorErrorCount,
                        FirstGeneratorErrorCode = state.FirstGeneratorErrorCode,
                        GeneratorSite = state.GeneratorSite,
                        CompilerSite = DiagnosticSite.From(errors.FirstOrDefault()?.Location),
                        FirstCompilerErrorCode = errors.FirstOrDefault()?.Id
                    };
                }
            }
        }
    }

    private static HashSet<string> Reachable(ProjectBuildRecipe recipe, IReadOnlyDictionary<string, ProjectBuildRecipe> graph)
        => SemanticReferenceMap.Closure(recipe.ProjectReferences.Select(r => r.Path), id => graph[id].ProjectReferences.Select(r => r.Path));

    internal static HashSet<string> Closure(ProjectBuildRecipe recipe,
        IReadOnlyDictionary<string, ProjectBuildRecipe> graph, HashSet<string>? reachable = null)
        => SemanticReferenceMap.CompilerReferences(reachable ?? Reachable(recipe, graph), recipe.ProjectReferences.Select(r => r.Path).ToArray(),
            id => graph[id].Variant.ProjectPath);

    private CSharpCompilation FromSaved(ProjectBuildRecipe recipe, IEnumerable<MetadataReference> refs,
        Func<string, GeneratedSourceDocumentInfo[]> savedGenerated, CancellationToken cancellation)
    {
        var generatedSources = savedGenerated(recipe.Key);
        if (generatedSources.Length != recipe.Variant.GeneratedDocumentCount ||
            generatedSources.Any(source => source.VariantKey != recipe.Key || source.Text is null ||
                string.IsNullOrEmpty(source.FilePath) || source.ContentHash !=
                    Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(source.Text)))))
            throw new InvalidDataException("Invalid cached generator output.");
        var source = CreateCompilation(recipe, cancellation, out var parse).AddReferences(refs);
        return source.AddSyntaxTrees(generatedSources.Select(d =>
            CSharpSyntaxTree.ParseText(d.Text!, parse, d.FilePath!, Encoding.UTF8, cancellation)));
    }

    private static IEnumerable<string[]> BuildOrder(IReadOnlyDictionary<string, ProjectBuildRecipe> graph, HashSet<string> pending)
    {
        while (pending.Count != 0)
        {
            var wave = pending.Where(id => !graph[id].ProjectReferences.Any(r => pending.Contains(r.Path))).ToArray();
            if (wave.Length == 0) throw new InvalidDataException("Cyclic compiler recipe.");
            yield return wave;
            pending.ExceptWith(wave);
        }
    }

    private static CompilationReference[] DirectReferences(ProjectBuildRecipe recipe, IReadOnlyDictionary<string, Compilation> built)
        => recipe.ProjectReferences.Select(r => built[r.Path].ToMetadataReference([.. r.Aliases], r.EmbedInteropTypes)).ToArray();

    internal CSharpCompilation CompileDeclarations(IReadOnlyDictionary<string, ProjectBuildRecipe> graph,
        string owner, Func<string, GeneratedSourceDocumentInfo[]> savedGenerated, CancellationToken token)
    {
        var dependencies = Reachable(graph[owner], graph);
        var pending = new HashSet<string>(dependencies) { owner };
        var built = RestoreDeclarations(graph, pending, savedGenerated, token);
        var compilation = ((CSharpCompilation)built[owner]).AddReferences(Closure(graph[owner], graph, dependencies)
            .Except(graph[owner].ProjectReferences.Select(r => r.Path))
            .Select(id => built[id].ToMetadataReference()));
        return WithDiagnosticOptions(compilation, graph[owner], token, out _);
    }

    internal IReadOnlyDictionary<string, Compilation> RestoreDeclarations(IReadOnlyDictionary<string, ProjectBuildRecipe> graph,
        HashSet<string> pending, Func<string, GeneratedSourceDocumentInfo[]> savedGenerated, CancellationToken token,
        IReadOnlyDictionary<string, string>? packageSources = null)
    {
        var built = new ConcurrentDictionary<string, Compilation>();
        foreach (var wave in BuildOrder(graph, pending))
            Parallel.ForEach(wave, new ParallelOptions { CancellationToken = token }, key =>
            {
                var recipe = graph[key];
                var packages = packageSources == null ? [] : recipe.Sources.Where(packageSources.ContainsKey).ToArray();
                if (packages.Length > 0) recipe = recipe with { Sources = recipe.Sources.Except(packages).ToArray() };
                var source = FromSaved(recipe, DirectReferences(recipe, built), savedGenerated, token);
                if (packages.Length > 0)
                {
                    var parse = recipe.ParseOptions().WithFeatures(recipe.Settings?.Features);
                    source = source.AddSyntaxTrees(packages.Select(path =>
                        CSharpSyntaxTree.ParseText(packageSources![path], parse, path, Encoding.UTF8, token)));
                }
                built[key] = source;
            });
        return built;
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
        return recipe.SourceTree(compilation, path, out var index) is { } tree && index < prior.Trees.Length &&
            prior.Trees[index].DeclarationHash is { Length: 32 } saved &&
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
            ? new(new() { method.Name }, new()) : null;
    }

    private enum ApiImpact { None, Generation, Binding }

    private static ApiImpact Impact(ProjectBuildRecipe recipe, PublicApiHashBuilder.AddedMembers names,
        GeneratedSourceDocumentInfo[] generated, CancellationToken token)
    {
        if (recipe.Variant.ErrorDiagnosticCount != 0 || generated.Length != recipe.Variant.GeneratedDocumentCount ||
            recipe.Usings.Any(u => names.Members.Any(u.Contains) || names.BaseTypes.Any(u.Contains)))
            return ApiImpact.Binding;
        if (recipe.BindingFilter is { Length: >= 64 and <= 16384 } bits &&
            !names.Members.Any(n => SymbolNameFilter.Check(bits, n)) &&
            !names.BaseTypes.Any(n => SymbolNameFilter.Check(bits, ":" + n))) return ApiImpact.None;
        var generate = !recipe.SupportsLiteralReuse;
        var parse = recipe.ParseOptions();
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
                if (ProjectBuildRecipe.GeneratorTrigger(name) != null) generate = true;
            }
            return false;
        }
    }

    private PortableExecutableReference Reference(string path) =>
        pinned.GetOrAdd(path, static (p, pool) =>
        {
            var file = new FileInfo(p);
            return pool.GetOrAdd((p, file.LastWriteTimeUtc.Ticks, file.Length), static stamp =>
                new(() => MetadataReference.CreateFromFile(stamp.Path))).Value;
        }, metadata);

    private void ClearMetadata()
    {
        pinned.Clear();
        metadata.Clear();
    }

    private CSharpCompilation CreateCompilation(ProjectBuildRecipe recipe, CancellationToken token, out CSharpParseOptions parseOptions)
    {
        var invocation = invocations?[recipe.Key];
        var settings = recipe.Settings;
        var parse = parseOptions = invocation?.Parse ?? recipe.ParseOptions().WithFeatures(settings?.Features);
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
            references[i] = Reference(r.Path).WithAliases(r.Aliases).WithEmbedInteropTypes(r.EmbedInteropTypes);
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
            retained = savedGenerated(recipe.Key);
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
        var generators = new List<ISourceGenerator>();
        var supportsLiteralReuse = invocations is not null;
        foreach (var path in analyzersToRun)
            supportsLiteralReuse = LoadGenerators(new(path, LoaderFor(path)), supportsLiteralReuse, generators);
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

    internal static bool SupportsLiteralReuse(Project project) =>
        project.AnalyzerReferences.All(r => r is AnalyzerFileReference file && File.Exists(file.FullPath)
            && LoadGenerators(file, checkReuse: true));

    private static bool LoadGenerators(AnalyzerFileReference file, bool checkReuse, List<ISourceGenerator>? destination = null)
    {
        var failed = false;
        file.AnalyzerLoadFailed += OnFailure;
        try
        {
            var loaded = file.GetGenerators(LanguageNames.CSharp);
            var reusable = checkReuse && loaded.All(g => KnownGenerator(g, file.FullPath));
            destination?.AddRange(loaded);
            return reusable && !failed;
        }
        finally { file.AnalyzerLoadFailed -= OnFailure; }

        void OnFailure(object? sender, AnalyzerLoadFailureEventArgs error)
        {
            if (error.ErrorCode == AnalyzerLoadFailureEventArgs.FailureErrorCode.NoAnalyzers) return;
            if (destination != null) throw new InvalidDataException("Unable to load a cached generator.", error.Exception);
            failed = true;
        }
    }

    private static bool KnownGenerator(ISourceGenerator generator, string path)
        => KnownSdkGenerator(generator) ||
            generator.GetGeneratorType().FullName == ProjectBuildRecipe.RazorGenerator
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
        using var input = WorkspaceFile.OpenRead(path);
        var length = input.Length;
        if (length > 32 * 1024) return SourceText.From(input, checksumAlgorithm: algorithm);
        var buffer = WorkspaceFile.Read(input, length);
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
            var (start, end, replacement) = WorkspaceFile.Change(previous.ToString(), next.ToString());
            var change = new TextChange(TextSpan.FromBounds(start, end), replacement);
            var updated = previous.WithChanges(change);
            if (updated.GetChecksum().AsSpan().SequenceEqual(next.GetChecksum().AsSpan())) next = updated;
        }
        return tree.WithChangedText(next);
    }

    private sealed class ProjectState(CSharpCompilation compilation, GeneratorDriver? driver, AdditionalText[] additional,
        GeneratedSourceDocumentInfo[] retained, SourceHashAlgorithm algorithm)
    {
        internal DiagnosticSite? GeneratorSite { get; private set; }
        internal int GeneratorErrorCount { get; private set; }
        internal string? FirstGeneratorErrorCode { get; private set; }
        internal GeneratedSourceDocumentInfo[] Retained => retained;
        internal bool SupportsLiteralReuse { get; init; }
        private bool initial = true;
        internal GeneratedSourceResult[] Outputs => driver?.GetRunResult().Results.SelectMany(r => r.GeneratedSources).ToArray() ?? [];

        internal Compilation Latest { get; private set; } = null!;

        internal Compilation? Regenerate(Compilation current, CancellationToken token)
        {
            if (driver is null || retained.Length != 0 || GeneratorErrorCount != 0) return null;
            var input = current.RemoveSyntaxTrees(driver.GetRunResult().GeneratedTrees);
            if (SemanticLoader.GenerateWithMetadata(input, driver, token) is not { } regenerated) return null;
            driver = regenerated.Driver;
            Latest = regenerated.Compilation.WithReferences(Latest.References);
            return regenerated.Compilation;
        }

        internal BodyEdit? TryEdit(ProjectBuildRecipe recipe, Changes changes, CompilationReference[] references,
            CancellationToken token)
        {
            if (!recipe.SupportsLiteralReuse || recipe.Variant.ErrorDiagnosticCount != 0 ||
                changes.PreviousSource is not { } saved || recipe.Additional.Any(changes.Paths.Contains)) return null;
            if (recipe.SourceTree(compilation, changes.Paths.Single(), out _) is not { } tree) return null;
            var prior = tree.GetText(token);
            if (prior.Length + (prior.Encoding?.GetPreamble().Length > 0 ? 1 : 0) != saved.Length
                || prior.ChecksumAlgorithm != SourceHashAlgorithm.Sha256
                || Convert.ToHexStringLower(prior.GetChecksum().AsSpan()) != saved.Hash) return null;
            var dependencies = Latest.References.OfType<CompilationReference>().ToArray();
            if (dependencies.Length != references.Length || !dependencies.Zip(references).All(p =>
                    ReferenceEquals(p.First.Compilation, p.Second.Compilation) && p.First.Properties == p.Second.Properties))
                return null;
            var generated = changes.SavedGenerated(recipe.Key);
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
                var input = result;
                driver = driver.RunGeneratorsAndUpdateCompilation(input, out result, out var diagnostics, token);
                if (diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error) &&
                    SemanticLoader.GenerateWithMetadata(input, driver, token) is { } regenerated)
                {
                    (result, driver) = regenerated;
                    diagnostics = [];
                }
                GeneratorErrorCount = 0;
                GeneratorSite = null;
                FirstGeneratorErrorCode = null;
                foreach (var diagnostic in diagnostics)
                    if (diagnostic.Severity == DiagnosticSeverity.Error)
                    {
                        GeneratorErrorCount++;
                        if (GeneratorErrorCount == 1)
                        {
                            FirstGeneratorErrorCode = diagnostic.Id;
                            GeneratorSite = DiagnosticSite.From(diagnostic.Location);
                        }
                    }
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
        private readonly Dictionary<string, (GeneratedKind Generated, ImmutableDictionary<string, ReportDiagnostic> TreeOptions)> files =
            sources.ToDictionary(path => path, path =>
            {
                var options = configs.GetOptionsForSourcePath(path);
                return (ReadGeneratedKind(options), options.TreeOptions);
            });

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
        TrimCompilations();
    }

    internal void TrimCompilations()
    {
        states.Clear();
        references.Clear();
        foreach (var loader in loaders.Values)
            if (loader.IsValueCreated) loader.Value.Unload();
        loaders.Clear();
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
