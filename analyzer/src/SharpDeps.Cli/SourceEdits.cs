namespace SharpDeps.Cli;

using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using SharpDeps.Analysis.Contracts.Harness;
using SharpDeps.Analysis.Core.Diagnostics;
using SharpDeps.Analysis.Core.Identity;
using SharpDeps.Analysis.Roslyn;
using SharpDeps.Analysis.Roslyn.Evidence;
using SharpDeps.Index;

public static partial class CliIndexer
{
    private sealed record PackageCheck(string ProjectPath, string Framework,
        CliPackageSource.RestorePaths? RestorePaths, CliProjectReuse.PackageInput[] Packages);

    private static bool CanReuseSourceEdits(CliProjectReuse.Cached build)
        => build.Recipe is { SupportsLiteralReuse: true, Variant.ErrorDiagnosticCount: 0 } &&
            build.Generated.Length == build.Recipe.Variant.GeneratedDocumentCount &&
            build.Generated.All(g => g.GeneratorIdentity is ProjectBuildRecipe.RegexIdentity or ProjectBuildRecipe.RazorIdentity);

    private static SourceEdits CollectEditProofs(List<CliProjectReuse.Cached> builds,
        IReadOnlyDictionary<string, Compilation> compilations, Dictionary<string, InputText> manifest,
        IndexSnapshot? previous, IReadOnlySet<string> reused, string profile, Guid workspace, CancellationToken token)
    {
        var sources = manifest.Values.Where(m => m.File.Kind == "source").ToDictionary(m => m.AbsolutePath, PathComparer);
        var owned = builds.SelectMany(b => b.Recipe.Sources).GroupBy(p => p, PathComparer)
            .Where(g => g.Count() == 1).Select(g => g.Key).ToHashSet(PathComparer);
        var result = new Dictionary<string, SourceEditProof>(StringComparer.Ordinal);
        var owners = new Dictionary<string,CallOwner>(StringComparer.Ordinal);
        var references = new Dictionary<string,int>(StringComparer.Ordinal);
        var projects = manifest.Values.Where(f => f.File.Kind == "project").ToDictionary(f => f.AbsolutePath, f => f.File.RelativePath, PathComparer);
        owned.ExceptWith(builds.SelectMany(b => b.Recipe.Additional));
        foreach (var build in builds)
        {
            var recipe = build.Recipe;
            if (!CanReuseSourceEdits(build)) continue;
            var key = recipe.Variant.VariantKey;
            if (build.Extraction.Operations is { StringMethods: { Length: > 0 } methods } op &&
                projects.TryGetValue(recipe.Variant.ProjectPath, out var project))
            {
                foreach (var method in methods)
                    references.TryAdd(HarnessIdentity.ExternalSymbolId(workspace, method.AssemblyIdentity, method.Kind, method.CanonicalSignature), 0);
                for (var i = 0; i < Math.Min(recipe.Sources.Length, op.Trees.Length); i++)
                    if (op.Trees[i].Calls is { Length: > 0 } && owned.Contains(recipe.Sources[i]) &&
                        sources.TryGetValue(recipe.Sources[i], out var source) && !source.HasBom && source.EncodingName == "utf8")
                        owners.Add(source.File.SourceId, new(project, i));
            }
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
                    result.Add(source.File.SourceId, new(hash, spans,
                        source.HasBom || root.ContainsDirectives ? null : projects.GetValueOrDefault(recipe.Variant.ProjectPath)));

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
        return new(result, JsonSerializer.SerializeToUtf8Bytes(packages), owners.Count == 0 ? null : new(profile, owners, references));
    }

    private static bool PlainText(ReadOnlySpan<char> value)
    {
        if (value.ContainsAny('"', '\\', '/')) return false;
        if (!value.ContainsAnyExceptInRange(' ', '~')) return true;
        foreach (var c in value)
            if (c is not (>= ' ' and <= '~' or '、' or '。') && !char.IsLetterOrDigit(c)) return false;
        return true;
    }

    private static string? MaskedHash(string text, int[] ranges)
    {
        if (ranges.Length == 0 || ranges.Length % 2 != 0 || ranges.Length > text.Length) return null;
        var masked = text.ToCharArray();
        for (var i = 0; i < ranges.Length; i += 2)
        {
            int start = ranges[i], width = ranges[i + 1];
            var length = width < 0 ? -width : width;
            if (length < 1 || start < 0 || start > text.Length - length) return null;
            var span = masked.AsSpan(start, length);
            if (width < 0 ? span.ContainsAnyExceptInRange('0', '9') : !PlainText(span)) return null;
            span.Fill('\0');
        }
        return Convert.ToHexStringLower(SHA256.HashData(MemoryMarshal.AsBytes(masked.AsSpan())));
    }

    internal static async Task<CliIndexBuild?> TryReuseSourceAsync(CliIndexOptions options, IndexReader reader,
        SyncPlan plan, CancellationToken token)
    {
        if (reader.EditProofs is not { Files: { Count: > 0 } proofs }) return null;
        var files = reader.Files(token).ToArray();
        var hashes = new Dictionary<string,string>(StringComparer.Ordinal);
        foreach (var path in plan.Changed)
        {
            var index = Array.FindIndex(files, f => f.RelativePath == path);
            if (index < 0 || files[index] is not { Kind: "source", Deleted: false } file ||
                !proofs.TryGetValue(file.SourceId, out var proof)) return null;
            var absolute = InsideRoot(options.Root, path);
            var stamp = IncrementalSyncPlanner.Timestamp(absolute);
            var input = await ReadInput(absolute, token);
            if (input.EncodingName != "utf8" || file.Utf16Length is not int size) return null;
            hashes.Add(file.SourceId, input.Hash);
            var updated = files[index] = file with
            {
                ContentHash = input.Hash, MtimeNs = stamp, ByteLength = input.Bytes, Utf16Length = input.Text.Length
            };
            if (input.Text.Length != size)
            {
                if (plan.Changed.Length != 1 || proof.Project == null || input.HasBom ||
                    FindResize(input.Text, size, proof) is not { } edit) return null;
                var selected = reader.ForCodeUpdate(token, proof.Project);
                return ResizeText(options, plan, selected, files, hashes, new(absolute, updated, input.Text, false),
                    edit, proof, token);
            }
            if (MaskedHash(input.Text, proof.Ranges) != proof.Hash) return null;
        }
        var previous = reader.ForSourceEdit(token);
        if (previous.DeferredCodeEdges == null || previous.SourceLayouts is not { } layouts ||
            !hashes.Keys.All(layouts.ContainsKey)) return null;
        return ReuseSource(options, plan, previous, files, hashes, token);
    }

    private static TextResize? FindResize(string text, int size, SourceEditProof proof)
    {
        var ranges = proof.Ranges;
        var change = text.Length - size;
        if (ranges.Length % 2 != 0 || size < 1 || change is > 512 or < -512 ||
            (long)size * ranges.Length > 2 * 1024 * 1024) return null;
        for (int i = 0; i < ranges.Length; i += 2)
        {
            int start = ranges[i], width = ranges[i + 1];
            if (start < 0 || width < 1 || start > size - width || width + change <= 0 ||
                !PlainText(text.AsSpan(start, width + change))) continue;
            var prior = string.Concat(text.AsSpan(0, start), new string(' ', width), text.AsSpan(start + width + change));
            if (MaskedHash(prior, ranges) == proof.Hash) return new(start, width, change);
        }
        return null;
    }

    private static (IndexProject Project, CliProjectReuse.Cached Build)? SourceProject(IndexSnapshot previous,
        string root, string source, CancellationToken token)
    {
        if (previous.DeferredNodeCount == null || previous.SourceLayouts?.ContainsKey(source) != true ||
            previous.Projects is not [var project]) return null;
        try
        {
            if (ProjectCache.Decode(project.BuildCache, token) is not [var cached] || !CanReuseSourceEdits(cached) ||
                !PathComparer.Equals(cached.Recipe.Variant.ProjectPath, InsideRoot(root, project.Path))) return null;
            return (project, previous.ReboundSources == null ? cached : CliProjectReuse.Rebind(cached, previous.ReboundSources));
        }
        catch (Exception error) when (UnusableEdit(error))
        {
            token.ThrowIfCancellationRequested();
            PhaseMetrics.Decision("sync.recipe", "unusable");
            return null;
        }
    }

    private static bool UnusableEdit(Exception error) => error is InvalidDataException or JsonException or ArgumentException
        or InvalidOperationException or KeyNotFoundException or OverflowException or EndOfStreamException;

    private static CliIndexBuild? ResizeText(CliIndexOptions options, SyncPlan plan, IndexSnapshot previous,
        IndexFile[] files, Dictionary<string,string> hashes, InputText input, TextResize edit,
        SourceEditProof proof, CancellationToken token)
    {
        var file = input.File;
        if (SourceProject(previous, options.Root, file.SourceId, token) is not (var project, var cached)) return null;
        var old = cached.Extraction;
        var tree = Array.FindIndex(cached.Recipe.Sources, path => PathComparer.Equals(path, input.AbsolutePath));
        if (old.Operations is not { } op || (uint)tree >= (uint)op.Trees.Length) return null;
        var slice = op.Trees[tree];
        if (slice.Calls?.Any(c => c.Start < edit.End && c.Start + c.ReceiverLength > edit.Start) == true) return null;
        var lines = GraphProjection.LineStarts(input.Text);
        var line = Array.BinarySearch(lines, edit.Start);
        if (line < 0) line = ~line - 1;
        var evidence = new List<CollectedEvidence>(old.Evidence.Length);
        if (line < 0 || Relocate(old, file, edit, line, evidence) is not { } table) return null;
        var parts = op.Trees.ToArray();
        parts[tree] = slice with { Calls = slice.Calls?.Select(c => c.Start >= edit.End
            ? c with { Start = c.Start + edit.Change } : c).ToArray() };
        var build = cached with
        {
            Extraction = old with { Symbols = table, Evidence = evidence.ToArray(), Operations = op with { Trees = parts, Layout = null } }
        };
        var spans = proof.Ranges.ToArray();
        for (var i = 0; i < spans.Length; i += 2)
        {
            if (spans[i] == edit.Start) spans[i + 1] += edit.Change;
            else if (spans[i] >= edit.End) spans[i] += edit.Change;
        }
        if (MaskedHash(input.Text, spans) is not { } hash) return null;
        var delta = new SourceDelta(file.SourceId, input.Text.Length, 0, [], [], [], []) { Resize = edit };
        return ReuseSource(options, plan, previous, files, hashes, token, delta, lines,
            project with { BuildCache = ProjectCache.Encode([build]) }, new(hash, spans, proof.Project));
    }

    private static CliIndexBuild? ReuseSource(CliIndexOptions options, SyncPlan plan, IndexSnapshot previous,
        IndexFile[] files, Dictionary<string,string> hashes, CancellationToken token, SourceDelta? delta = null,
        int[]? lines = null, IndexProject? project = null, SourceEditProof? resized = null)
    {
        var edits = previous.EditProofs!;
        var headers = JsonSerializer.Deserialize<PackageCheck[]>(edits.PackageInputs);
        if (headers == null || !headers.SelectMany(h => h.Packages).Select(p => p.SourceId)
                .Order(StringComparer.Ordinal).SequenceEqual(previous.StoredPackageBodies.Select(b => b.SourceId).Order(StringComparer.Ordinal))) return null;
        var graph = previous.Graph;
        var diagnostics = (graph.Diagnostics ?? []).Where(d => !CliProjectReuse.IsExecutionDiagnostic(d.Code)
            && d.Code != "cli.semanticGraphReused").ToList();
        if (delta == null || delta.Resize != null && delta.Edges.Length == 0) diagnostics.Add(new("cli.semanticGraphReused", 1));
        else PhaseMetrics.Count("graph.files-replaced", 1);
        diagnostics.Add(new("cli.projectCollectorsReused", graph.Variants.Count));
        foreach (var variant in graph.Variants) diagnostics.Add(new("cli.projectReused." + variant.Id, 1));
        var next = delta == null ? edits : edits.After(hashes, delta);
        if (resized != null) next.Files.Add(delta!.SourceId, resized);
        var snapshot = RebindContent(previous, files, hashes, Guid.NewGuid().ToString("N"),
            checked(graph.Generation + 1), diagnostics, delta, lines) with
        {
            Projects = project == null ? previous.Projects : [project],
            EditProofs = next
        };
        PhaseMetrics.Count("projects.reused", graph.Variants.Count);
        return new(snapshot, () => VerifyRetained(options, plan, snapshot, headers, token))
        {
            SyncMode = "tier1a-local", ChangedPaths = plan.Changed, PreviousSnapshot = previous
        };
    }

    private static void VerifyRetained(CliIndexOptions options, SyncPlan plan, IndexSnapshot snapshot,
        PackageCheck[] headers, CancellationToken token)
    {
        var packages = snapshot.StoredPackageBodies.ToDictionary(b => b.SourceId);
        foreach (var header in headers)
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
        }
        VerifyMembership(options, plan, snapshot.ExternalInputs, token);
    }
}
