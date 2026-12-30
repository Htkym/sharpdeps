namespace SharpDeps.Cli;

using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Syntamark;

internal sealed partial class PolicyChecks
{
    private IEnumerable<UsingDirectiveSyntax> GlobalUsings(CSharpCompilation project, CSharpCompilation consumer)
    {
        foreach (var tree in project.SyntaxTrees)
        {
            SemanticModel? model = null;
            foreach (var directive in tree.GetCompilationUnitRoot(token).Usings)
            {
                if (!directive.GlobalKeyword.IsKind(SyntaxKind.GlobalKeyword)) continue;
                model ??= project.GetSemanticModel(tree);
                var target = model.GetDeclaredSymbol(directive, token)?.Target
                    ?? model.GetSymbolInfo(directive.NamespaceOrType, token).Symbol;
                if (target is not INamespaceOrTypeSymbol import ||
                    import is INamedTypeSymbol named && (named.IsFileLocal || !PublicSurface.IsExternallyVisible(named)) ||
                    import is ITypeSymbol type && !consumer.IsSymbolAccessibleWithin(type, consumer.Assembly)) continue;

                var name = SyntaxFactory.ParseTypeName(import.ToDisplayString(SymbolIndexBuilder.DisplayFormat),
                    options: tree.Options);
                yield return directive.WithoutTrivia().WithNamespaceOrType(name);
            }
        }
    }

    private void CheckExamples(Examples examples, IndexReader reader, Guid uuid)
    {
        using var session = new CliSemanticSession();
        var saved = new SavedCompilation(workspace, reader, session, token);
        var project = Relative(CliPaths.InRoot(workspace.Root, examples.Project));
        if (saved.Read(project).Where(h => h.Recipe.Variant.TargetFramework == examples.Tfm).ToArray() is not [var owner])
        {
            Incomplete("unavailable-variant");
            return;
        }
        var graph = snapshot.Graph;
        var sources = graph.Nodes.Where(n => n.Kind == HarnessNodeKind.CodeFence && n.Location != null)
            .Select(n => n.Location!.SourceId).ToHashSet(StringComparer.Ordinal);
        if (sources.Count == 0) return;
        if (saved.Compile(owner, out var recipes) is not { } compilation ||
            recipes.Values.Any(r => r.Variant.ErrorDiagnosticCount != 0))
        {
            Incomplete("unavailable-compilation");
            return;
        }
        var parse = owner.Recipe.ParseOptions().WithFeatures(owner.Recipe.Settings?.Features);
        var options = new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, usings: owner.Recipe.Usings,
            nullableContextOptions: owner.Recipe.Nullable, allowUnsafe: owner.Recipe.Unsafe, checkOverflow: owner.Recipe.Checked);
        var reference = CSharpCompilation.Create("SharpDeps.Example", references: [.. compilation.References, compilation.ToMetadataReference()],
            options: options);
        var globals = GlobalUsings(compilation, reference).ToArray();
        if (globals.Length > 0)
            reference = reference.AddSyntaxTrees(CSharpSyntaxTree.Create(
                SyntaxFactory.CompilationUnit().AddUsings(globals), parse));
        var adapter = new LithoSharpMarkdownAdapter();
        var docs = files.Values.Where(f => f.Kind == "markdown" && sources.Contains(f.SourceId)).ToDictionary(f => f.RelativePath);
        foreach (var doc in snapshot.Documents)
        {
            token.ThrowIfCancellationRequested();
            if (!docs.TryGetValue(doc.RelativePath, out var file)) continue;
            var facts = adapter.Prepare(new(ReadSource(file).Text, uuid, doc.DocumentUuid, doc.ScopeId, file.SourceId, file.ContentHash,
                graph.SnapshotId, graph.Generation), true, token).Facts;
            CliIndexer.RequireIndexableMarkdownFacts(facts, doc.RelativePath);
            var headings = facts.Headings.ToDictionary(h => h.SectionLocalKey, h => h.Text.Text);
            foreach (var (index, fence) in facts.Fences.Index())
            {
                if (fence.Info?.Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.ToLowerInvariant()
                    is not ("cs" or "csharp" or "c#")) continue;
                if (!fence.Closed || fence.Content.Text is not { } code)
                {
                    Incomplete("incomplete-fence");
                    continue;
                }
                if (checkedCount >= 1024 || code.Length > 1024 * 1024)
                {
                    truncated["examples"] = truncated.GetValueOrDefault("examples") + 1;
                    Incomplete("example-limit");
                    continue;
                }
                var tree = CSharpSyntaxTree.ParseText(code, parse, file.RelativePath, cancellationToken: token);
                var snippet = reference.AddSyntaxTrees(tree);
                if (tree.GetCompilationUnitRoot(token).Members.Any(m => m is GlobalStatementSyntax))
                    snippet = snippet.WithOptions(options.WithOutputKind(OutputKind.ConsoleApplication));
                checkedCount++;
                foreach (var error in snippet.GetDiagnostics(token))
                {
                    if (error.IsSuppressed || error.Severity != DiagnosticSeverity.Error) continue;
                    if (error.Location.SourceTree != tree || code.Length == 0)
                    {
                        Incomplete("unmapped-compiler-error");
                        continue;
                    }
                    var position = error.Location.SourceSpan;
                    var mapped = fence.MapContentSpan(new(Math.Min(position.Start, code.Length - 1), Math.Max(position.Length, 1)));
                    if (mapped.RawFragments.Count == 0 || mapped.Precision is MarkdownMappingPrecision.Unknown or MarkdownMappingPrecision.Partial)
                    {
                        Incomplete("unmapped-example");
                        continue;
                    }
                    var key = $"{project}|{examples.Tfm}|{doc.RelativePath}|fence:{index + 1}";
                    findings.Add(new(error.Id, ResolutionKind.VerifiedStatic, Location(file.SourceId, mapped.RawFragments[0].Start,
                        mapped.RawFragments[^1].End, examples.Tfm, key), headings.GetValueOrDefault(fence.SectionLocalKey)));
                }
            }
        }
    }
}
