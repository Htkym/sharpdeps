namespace SharpDeps.Cli;

using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Syntamark;

internal sealed partial class PolicyChecks
{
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
        if (saved.Compile(owner, out var recipes) is not { } compilation ||
            recipes.Values.Any(r => r.Variant.ErrorDiagnosticCount != 0))
        {
            Incomplete("unavailable-compilation");
            return;
        }
        var parse = owner.Recipe.ParseOptions().WithFeatures(owner.Recipe.Settings?.Features);
        var options = new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary,
            nullableContextOptions: owner.Recipe.Nullable, allowUnsafe: owner.Recipe.Unsafe, checkOverflow: owner.Recipe.Checked);
        var reference = CSharpCompilation.Create("SharpDeps.Example", references: [.. compilation.References, compilation.ToMetadataReference()],
            options: options);
        var adapter = new LithoSharpMarkdownAdapter();
        var docs = files.Values.Where(f => f.Kind == "markdown").ToDictionary(f => f.RelativePath);
        var graph = snapshot.Graph;
        foreach (var doc in snapshot.Documents)
        {
            token.ThrowIfCancellationRequested();
            var file = docs[doc.RelativePath];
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
                    var mapped = fence.Content.Map(new(Math.Min(position.Start, code.Length - 1), Math.Max(position.Length, 1)));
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
        AddProseCandidates(project, examples.Tfm);
    }

    private void AddProseCandidates(string project, string tfm)
    {
        var graph = snapshot.Graph;
        var variants = graph.Variants.Where(v => v.TargetFramework == tfm && files[v.ProjectId].RelativePath == project)
            .Select(v => v.Id).ToHashSet();
        var catalog = snapshot.Catalog.Where(c => c.VariantId != null && variants.Contains(c.VariantId))
            .DistinctBy(c => c.NodeId).ToDictionary(c => c.NodeId);
        var nodes = graph.Nodes.ToDictionary(n => n.Id);
        foreach (var edge in graph.Edges)
        {
            token.ThrowIfCancellationRequested();
            if (edge is not { Kind: "mentions_symbol", Origin: "BodyText" or "InlineCode", Evidence.RawSpan: { } span }
                || !catalog.TryGetValue(edge.TargetNodeId, out var symbol)) continue;
            var key = $"{project}|{tfm}|{symbol.DocumentationId ?? symbol.FullName}";
            var mention = nodes[edge.SourceNodeId];
            var heading = mention.ParentId is { } parent ? nodes[parent].Name : null;
            findings.Add(new("review-mention", ResolutionKind.HeuristicCandidate, Location(edge.Evidence.SourceId, span.Start, span.End, tfm, key),
                heading, symbol.FullName));
        }
    }
}
