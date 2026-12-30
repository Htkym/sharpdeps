namespace SharpDeps.Cli;

using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

public static partial class CliIndexer
{
    private sealed record PackageCheck(string ProjectPath, string Framework,
        CliPackageSource.RestorePaths? RestorePaths, CliProjectReuse.PackageInput[] Packages);

    private static bool CanReuseSourceEdits(ProjectCache.Header build)
        => build.Recipe is { SupportsLiteralReuse: true, Variant.ErrorDiagnosticCount: 0 } &&
            build.Generated.Length == build.Recipe.Variant.GeneratedDocumentCount &&
            build.Generated.All(g => g.GeneratorIdentity is ProjectBuildRecipe.RegexIdentity or ProjectBuildRecipe.RazorIdentity);

    private static SourceEdits CollectEditProofs(List<CliProjectReuse.Cached> builds,
        IReadOnlyDictionary<string, Compilation> compilations, Dictionary<string, InputText> manifest,
        IndexSnapshot? previous, IReadOnlySet<string> reused, string profile, CancellationToken token)
    {
        var sources = manifest.Values.Where(m => m.File.Kind == "source").ToDictionary(m => m.AbsolutePath, PathComparer);
        var owned = builds.SelectMany(b => b.Recipe.Sources).GroupBy(p => p, PathComparer)
            .Where(g => g.Count() == 1).Select(g => g.Key).ToHashSet(PathComparer);
        var result = new Dictionary<string, SourceEditProof>(StringComparer.Ordinal);
        var owners = new Dictionary<string,string>(StringComparer.Ordinal);
        var projectPaths = manifest.Values.Where(m => m.File.Kind == "project")
            .ToDictionary(m => m.AbsolutePath, m => m.File.RelativePath, PathComparer);
        owned.ExceptWith(builds.SelectMany(b => b.Recipe.Additional));
        foreach (var build in builds)
        {
            var recipe = build.Recipe;
            if (!CanReuseSourceEdits(ProjectCache.Header.From(build))) continue;
            var key = recipe.Variant.VariantKey;
            if (build.Packages.Length == 0 && build.Extraction.Operations != null && projectPaths.TryGetValue(recipe.Variant.ProjectPath, out var project))
                foreach (var path in recipe.Sources)
                    if (owned.Contains(path) && sources.TryGetValue(path,out var file)) owners.Add(file.File.RelativePath,project);
            if (reused.Contains(key))
            {
                if (previous?.EditProofs != null)
                    foreach (var path in recipe.Sources)
                        if (owned.Contains(path) && sources.TryGetValue(path, out var saved) &&
                            previous.EditProofs.Files.TryGetValue(saved.File.SourceId, out var proof))
                            result.Add(saved.File.SourceId, proof);
                continue;
            }
            foreach (var tree in compilations[key].SyntaxTrees)
            {
                token.ThrowIfCancellationRequested();
                if (!owned.Contains(tree.FilePath) || !sources.TryGetValue(tree.FilePath, out var source)
                    || source.EncodingName != "utf8") continue;
                var root = tree.GetCompilationUnitRoot(token);
                if (root.ContainsDiagnostics) continue;
                var offset = source.Text.Length - tree.Length;
                var ranges = new List<int>();
                static bool Container(SyntaxNode n) => n is CompilationUnitSyntax or BaseNamespaceDeclarationSyntax or TypeDeclarationSyntax;
                foreach (var method in root.DescendantNodes(Container).OfType<MethodDeclarationSyntax>())
                {
                    if (method.Body is { } body)
                    {
                        var end = offset + body.FullSpan.End;
                        for (var i = offset + body.FullSpan.Start; i < end;)
                        {
                            var index = source.Text.IndexOf("//", i, end - i, StringComparison.Ordinal);
                            if (index < 0) break;
                            var comment = body.FindTrivia(index - offset);
                            if (comment.IsKind(SyntaxKind.SingleLineCommentTrivia) && comment.SpanStart == index - offset)
                                Include(comment.SpanStart + 2, comment.Span.Length - 2);
                            var span = comment.RawKind == 0 ? body.FindToken(index - offset).Span : comment.Span;
                            i = Math.Max(index + 1, offset + span.End);
                        }
                    }
                    if (method.ReturnType is not PredefinedTypeSyntax type) continue;
                    if (type.Keyword.IsKind(SyntaxKind.IntKeyword))
                    {
                        if (method.ExpressionBody != null) CollectNumber(method.ExpressionBody.Expression, method);
                        if (method.Body != null)
                            foreach (var statement in method.Body.Statements.OfType<ReturnStatementSyntax>())
                                CollectNumber(statement.Expression, method);
                    }
                    if (!type.Keyword.IsKind(SyntaxKind.StringKeyword)) continue;
                    if (method.ExpressionBody != null) Collect(method.ExpressionBody.Expression);
                    if (method.Body != null)
                        foreach (var statement in method.Body.Statements.OfType<ReturnStatementSyntax>())
                            if (statement.Expression != null) Collect(statement.Expression);
                }
                foreach (var property in root.DescendantNodes(Container).OfType<PropertyDeclarationSyntax>())
                {
                    if (property.Type is not PredefinedTypeSyntax type || !type.Keyword.IsKind(SyntaxKind.IntKeyword)
                        || property.ExpressionBody == null) continue;
                    CollectNumber(property.ExpressionBody.Expression, null);
                }
                void CollectNumber(ExpressionSyntax? expression, MethodDeclarationSyntax? method)
                {
                    if (expression is BinaryExpressionSyntax { Left: IdentifierNameSyntax left } binary &&
                        binary.Kind() is SyntaxKind.AddExpression or SyntaxKind.SubtractExpression or SyntaxKind.MultiplyExpression &&
                        method?.ParameterList.Parameters.Any(p => p.Identifier.ValueText == left.Identifier.ValueText &&
                            p.Type is PredefinedTypeSyntax parameter && parameter.Keyword.IsKind(SyntaxKind.IntKeyword)) == true)
                        expression = binary.Right;
                    if (expression is not LiteralExpressionSyntax literal || !literal.IsKind(SyntaxKind.NumericLiteralExpression)
                        || literal.Token.Text.Length is < 1 or > 9 || literal.Token.Text.AsSpan().ContainsAnyExceptInRange('0', '9')) return;
                    ranges.Add(offset + literal.SpanStart);
                    ranges.Add(-literal.Span.Length);
                }
                if (ranges.Count == 0) continue;
                var spans = ranges.ToArray();
                if (MaskedHash(source.Text, spans) is { } hash)
                    result.Add(source.File.SourceId, new(hash, spans));

                void Collect(ExpressionSyntax expression)
                {
                    foreach (var literal in expression.DescendantNodesAndSelf(n => n.IsKind(SyntaxKind.AddExpression))
                        .OfType<LiteralExpressionSyntax>())
                    {
                        var value = literal.Token;
                        if (value.IsKind(SyntaxKind.StringLiteralToken) && value.Text.StartsWith('"'))
                            Include(value.SpanStart + 1, value.Span.Length - 2);
                    }
                }

                void Include(int start, int length)
                {
                    if (length <= 0 || !PlainText(source.Text.AsSpan(offset + start, length))) return;
                    ranges.Add(offset + start);
                    ranges.Add(length);
                }
            }
        }
        var packages = builds.Where(b => b.Packages.Length != 0).Select(b => new PackageCheck(
            b.Recipe.Variant.ProjectPath, b.Recipe.Variant.TargetFramework!, b.RestorePaths, b.Packages));
        return new(result, JsonSerializer.SerializeToUtf8Bytes(packages), owners, profile);
    }

    internal static Task<CliIndexBuild?> TryReuseSourceAsync(CliIndexOptions options, IndexReader reader,
        SyncPlan plan, CancellationToken token)
        => TryReuseLiteralAsync(options, reader, plan, token, previous =>
            RetainedPackages(previous, previous.EditProofs!) is { } headers
                ? () => VerifyRetained(options, plan, previous, headers, token) : null);

    private static PackageCheck[]? RetainedPackages(IndexSnapshot snapshot, SourceEdits edits)
    {
        var headers = JsonSerializer.Deserialize<PackageCheck[]>(edits.PackageInputs);
        return headers != null && headers.SelectMany(h => h.Packages).Select(p => p.SourceId)
            .Order(StringComparer.Ordinal).SequenceEqual(snapshot.StoredPackageBodies.Select(b => b.SourceId).Order(StringComparer.Ordinal))
            ? headers : null;
    }

    private static void VerifyRetained(CliIndexOptions options, SyncPlan plan, IndexSnapshot snapshot,
        PackageCheck[] headers, CancellationToken token)
    {
        var packages = snapshot.StoredPackageBodies.ToDictionary(b => b.SourceId);
        CliPackageSource.ForEach(headers, token, header =>
        {
            foreach (var input in header.Packages)
            {
                if (header.RestorePaths == null) throw new CliIndexException("SOURCE_CHANGED_SINCE_STAGING");
                var body = packages[input.SourceId].Body;
                var binding = CliPackageSource.Bind(header.ProjectPath, header.Framework, input.Path,
                    body[input.Offset..], header.RestorePaths, token);
                if (binding.EvidenceHash != input.EvidenceHash || binding.Text != body || binding.CompilationOffset != input.Offset)
                    throw new CliIndexException("SOURCE_CHANGED_SINCE_STAGING");
            }
        });
        VerifyMembership(options, plan, snapshot.ExternalInputs, token);
    }
}
