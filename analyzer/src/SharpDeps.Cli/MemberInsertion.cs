namespace SharpDeps.Cli;

using System.Security.Cryptography;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using SharpDeps.Analysis.Contracts;
using SharpDeps.Analysis.Contracts.Harness;
using SharpDeps.Analysis.Core.Diagnostics;
using SharpDeps.Analysis.Core.Identity;
using SharpDeps.Analysis.Markdown;
using SharpDeps.Analysis.Roslyn;
using SharpDeps.Analysis.Roslyn.Evidence;
using SharpDeps.Analysis.Roslyn.Symbols;
using SharpDeps.Index;

public static partial class CliIndexer
{
    internal static async Task<CliIndexBuild?> TryInsertMemberAsync(CliIndexOptions options, SyncPlan plan,
        IndexSnapshot previous, CancellationToken token)
    {
        try { return await InsertMemberAsync(options, plan, previous, token); }
        catch (Exception error) when (error is InvalidDataException or System.Text.Json.JsonException or ArgumentException
            or InvalidOperationException or KeyNotFoundException or AggregateException)
        {
            token.ThrowIfCancellationRequested();
            PhaseMetrics.Decision("sync.declaration", "unusable");
            return null;
        }
    }

    private static async Task<CliIndexBuild?> InsertMemberAsync(CliIndexOptions options, SyncPlan plan,
        IndexSnapshot previous, CancellationToken token)
    {
        if (previous.HasSourceDeltas || previous.DeferredNodeCount is null || previous.SourceLayouts is null || plan.Changed is not [var path] ||
            options.ProjectPaths is { Count: > 0 } || options.TargetFramework != null ||
            previous.Files.FirstOrDefault(f => f.RelativePath == path) is not { Kind: "source", Deleted: false, Utf16Length: { } oldLength } old ||
            !previous.SourceLayouts.ContainsKey(old.SourceId)) return null;
        var absolute = InsideRoot(options.Root, path);
        var info = new FileInfo(absolute);
        if (info.Length - old.ByteLength < "public".Length || info.Length - old.ByteLength > IndexSnapshotValidator.MaximumSearchFieldUtf16)
            return null;
        var input = await ReadInput(absolute, token);
        if (input.EncodingName != "utf8" || input.HasBom || input.Text.Length <= oldLength ||
            !input.Text.Contains("public", StringComparison.Ordinal)) return null;
        var file = old with { Utf16Length = input.Text.Length, ByteLength = input.Bytes, ContentHash = input.Hash,
            MtimeNs = (info.LastWriteTimeUtc.Ticks - DateTime.UnixEpoch.Ticks) * 100 };
        return await AnalyzeInsertion(options, plan, previous, old, new InputText(absolute, file, input.Text, false), token);
    }

    private static async Task<CliIndexBuild?> AnalyzeInsertion(CliIndexOptions options, SyncPlan plan,
        IndexSnapshot previous, IndexFile old, InputText input, CancellationToken token)
    {
        using var phase = PhaseMetrics.Measure("sync.declaration");
        var file = input.File;
        var absolute = input.AbsolutePath;
        var path = file.RelativePath;
        var length = input.Text.Length - old.Utf16Length!.Value;
        var headers = CliProjectReuse.ReadHeaders(previous, options.Root, token).ToDictionary(h => h.Recipe.Variant.VariantKey);
        if (headers.Count != previous.Projects.Count ||
            headers.Values.Where(h => h.Recipe.Sources.Contains(absolute, PathComparer)).ToArray() is not [var header] ||
            headers.Values.Any(h => h.Recipe.Additional.Contains(absolute, PathComparer)) ||
            header.Recipe is not { Variant.ErrorDiagnosticCount: 0, BindingFilter: { Length: >= 64 and <= 16384 } filter } recipe ||
            recipe.Additional.Any(IsRazor) ||
            header.Generated.Any(d => d.GeneratorIdentity != ProjectBuildRecipe.RegexIdentity))
            return null;
        var key = recipe.Variant.VariantKey;
        var parse = new CSharpParseOptions(recipe.LanguageVersion, recipe.DocumentationMode, preprocessorSymbols: recipe.Defines);
        var syntax = CSharpSyntaxTree.ParseText(input.Text, parse, absolute, Encoding.UTF8, token);
        if (Candidate(syntax, length, old.ContentHash, token) is not (var syntaxMember, var name)) return null;
        var isProperty = syntaxMember is PropertyDeclarationSyntax;
        if (ProjectBuildRecipe.CheckBinding(filter, name) ||
            isProperty && ProjectBuildRecipe.CheckBinding(filter, "get_" + name)) return null;
        var projectPath = Path.GetRelativePath(options.Root, recipe.Variant.ProjectPath).Replace('\\', '/');
        var prior = previous.Projects.Single(p => p.Path == projectPath);
        if (ProjectCache.Decode(prior.BuildCache, token) is not [var cached]) return null;
        if (previous.ReboundSources != null) cached = CliProjectReuse.Rebind(cached, previous.ReboundSources);
        var recipes = headers.ToDictionary(p => p.Key, p => p.Value.Recipe);
        var saved = previous.StoredGeneratedBodies.ToDictionary(b => b.SourceId);
        var generated = previous.Files.Where(f => f.Kind == IndexFileKinds.GeneratedSource)
            .GroupBy(f => f.ContentHash).ToDictionary(g => g.Key, g => saved[g.First().SourceId].Body);
        using var cache = new ProjectBuildRecipeCache();
        CSharpCompilation compilation;
        using (PhaseMetrics.Measure("sync.declaration.compile"))
            compilation = cache.CompileDeclarations(recipes, key, id => headers[id].Generated
                .Select(d => d with { Text = generated[d.ContentHash] }).ToArray(), token);
        var tree = compilation.SyntaxTrees.Single(t => PathComparer.Equals(t.FilePath, absolute));
        if (tree.GetText(token).ToString() != input.Text) throw new CliIndexException("SOURCE_CHANGED_SINCE_STAGING");
        var model = compilation.GetSemanticModel(tree);
        var addedSyntax = (MemberDeclarationSyntax)tree.GetRoot(token).FindNode(syntaxMember.Span);
        var errors = model.GetDiagnostics(cancellationToken: token).Where(d => d.Severity == DiagnosticSeverity.Error).ToArray();
        if (errors.Any(d => d.Id != "CS1591") ||
            model.GetDeclaredSymbol(addedSyntax, token) is not { ContainingType: { } type } addedMember ||
            PublicApiHashBuilder.NewMembers(compilation, prior.ApiHash,
                cached.Extraction.Symbols.Members.Select(m => m.Name).ToHashSet(StringComparer.Ordinal), token, addedMember) is not { } added ||
            !added.Members.SetEquals(isProperty ? [name, "get_" + name] : [name])) return null;
        foreach (var other in recipes.Values)
        {
            if (!ProjectBuildRecipeCache.Closure(other, recipes).Contains(key)) continue;
            if (other.BindingFilter is not { Length: >= 64 and <= 16384 } bits || other.Usings.Length != 0 ||
                added.Members.Any(n => ProjectBuildRecipe.CheckBinding(bits, n)) ||
                added.BaseTypes.Any(n => ProjectBuildRecipe.CheckBinding(bits, ":" + n))) return null;
        }

        var documents = new SourceDocumentRegistry(Identity.WorkspaceRootId(options.Root), options.Root, previous.Graph.WorkspaceId);
        if (documents.RegisterCaptured(absolute, file.ContentHash, file.ByteLength).Id != file.SourceId)
            return null;
        var unit = new SymbolIndexInput(key, recipe.Variant.ProjectName, compilation);
        var symbols = SymbolIndexBuilder.Build(documents, [unit], type, token);
        if (symbols.Types is not [var owner] || owner.Declarations is not [var declaration] ||
            declaration.DocumentId != file.SourceId || symbols.Members.Where(m => m.Name == name).ToArray() is not [var member] ||
            member.Kind != (isProperty ? "property" : "method") || !cached.Extraction.Symbols.Types.Any(t => t.Id == owner.Id) ||
            !cached.Extraction.Symbols.Members.Where(m => m.TypeId == owner.Id).Select(m => m.Id)
                .SequenceEqual(symbols.Members.Where(m => m.Id != member.Id).Select(m => m.Id))) return null;
        var resolver = new SymbolResolver(new Dictionary<string, IReadOnlyDictionary<string, string>>
            { [key] = new Dictionary<string,string> { [recipe.AssemblyName] = key } });
        var profile = SemanticLoader.BuildProfile(recipes.Values.Select(r => new SemanticVariantInfo(
            r.Variant.ProjectName, r.Variant.ProjectPath, r.Variant.TargetFramework)).ToArray(),
            new(options.Target, options.Configuration, options.Platform));
        var collector = new DeclarationDependencyCollector(resolver, documents, symbols, profile.ProfileHash);
        if (collector.CollectMemberSignature(unit, model, addedSyntax, owner.Id, token) is not
                { TargetIsExternal: true, TargetSymbol: { } target, Evidence.Kind: "signature" } fact ||
            !cached.Extraction.Evidence.Any(e => e.TargetSymbol == target && e.SourceVariantId == key)) return null;
        var project = previous.Files.Single(f => f.RelativePath == projectPath);
        var snapshotId = Guid.NewGuid().ToString("N");
        var generation = checked(previous.Graph.Generation + 1);
        var variant = new HarnessProjectVariant(key, project.SourceId, Path.GetFileNameWithoutExtension(projectPath),
            recipe.Variant.TargetFramework!, options.Configuration, options.Platform);
        var projection = HarnessGraphProjector.Project(options.WorkspaceUuid, snapshotId, generation,
            previous.Graph.Coverage, [variant], symbols with { Members = [member] }, [fact], new(1,0,0,0), token);
        if (projection.Edges is not [var edge] || projection.Diagnostics is { Count: > 0 }) return null;
        var node = projection.Nodes.Single(n => n.Id == edge.SourceNodeId);
        var occurrence = projection.SymbolOccurrences.Single(o => o.Id == edge.SourceOccurrenceId);
        var legacy = projection.LegacyReferences.Single(l => l.NodeId == node.Id);
        var parent = projection.Nodes.Single(n => n.Id == node.ParentId);
        var binding = new IndexReuseSymbol(node.Id, owner.FullName + "." + name, name, member.DocumentationId,
            projectPath, symbols.Namespaces.SingleOrDefault()?.Name, occurrence.VariantId, file.SourceId);
        using (PhaseMetrics.Measure("sync.declaration.check-docs"))
            if (await MentionsAsync(options, previous, binding, path, token)) return null;
        var search = new IndexSearchText(node.Id, name, member.Signature, "", "", path) { IsTest = recipe.Variant.Kind == "test" };
        var lines = GraphProjection.LineStarts(input.Text);
        var range = tree.GetText(token).Lines.GetLinePositionSpan(new(addedSyntax.SpanStart, length));
        var insertedLines = range.End.Line - range.Start.Line;
        var insertion = new MemberInsertion(file.SourceId, addedSyntax.SpanStart, length, insertedLines, parent, node,
            occurrence, legacy, binding, search, edge);
        var api = PublicApiHashBuilder.Compute(compilation, token);
        var updated = Extend(cached, symbols, insertion, fact, file.ContentHash, api);
        if (updated == null) return null;
        if (errors.Length != 0)
        {
            var report = recipe.Variant with { ErrorDiagnosticCount = errors.Length, FirstCompilerErrorCode = errors[0].Id };
            updated = updated with { Recipe = updated.Recipe with { Variant = report, BindingFilter = null } };
        }
        var projectUpdate = prior with { ApiHash = api, BuildCache = ProjectCache.Encode([updated]) };
        var diagnostics = (previous.Graph.Diagnostics ?? []).Where(d => !CliProjectReuse.IsExecutionDiagnostic(d.Code)
            && d.Code != "cli.semanticGraphReused").ToList();
        if (errors.Length != 0)
        {
            var limits = 0;
            SemanticLoader.AddCompilationErrors([(recipe.Variant.ProjectName, recipe.Variant.TargetFramework, errors)], _ => limits++);
            Increment("cli.compilerErrors", errors.Length);
            Increment("cli.loaderLimitations", limits);
        }

        void Increment(string code, int value)
        {
            var existing = diagnostics.FindIndex(d => d.Code == code);
            if (existing < 0) diagnostics.Add(new(code, value));
            else diagnostics[existing] = new(code, diagnostics[existing].Count + value);
        }

        diagnostics.Add(new("cli.semanticVariantsLoaded", 1));
        diagnostics.Add(new("cli.semanticWorkspaceReused", 1));
        diagnostics.Add(new("cli.projectCollectorsExtracted", 1));
        if (headers.Count > 1) diagnostics.Add(new("cli.projectCollectorsReused", headers.Count - 1));
        foreach (var v in previous.Graph.Variants)
            diagnostics.Add(new((v.Id == occurrence.VariantId ? "cli.projectExtracted." : "cli.projectReused.") + v.Id, 1));
        var snapshot = previous with
        {
            ContentOnly = true, Insertion = insertion, DeferredNodeCount = checked(previous.TotalNodes + 1),
            Files = previous.Files.Select(f => f == old ? file : f).ToArray(),
            SourceLayouts = new Dictionary<string,string>(previous.SourceLayouts!) { [file.SourceId] = EvidenceParts.Layout(lines) },
            Projects = previous.Projects.Select(p => p == prior ? projectUpdate : p).ToArray(),
            EditProofs = previous.EditProofs is { } proofs
                ? proofs with { Files = proofs.Files.Where(p => p.Key != file.SourceId).ToDictionary() } : null,
            SearchText = [..previous.SearchText, search], Catalog = [binding],
            Graph = previous.Graph with
            {
                Generation = generation, SnapshotId = snapshotId,
                Nodes = [..previous.Graph.Nodes, ..projection.Nodes.Where(n => n.Kind is not (HarnessNodeKind.Workspace or HarnessNodeKind.Project))],
                Edges = projection.Edges, SymbolOccurrences = projection.SymbolOccurrences, LegacyReferences = projection.LegacyReferences,
                Diagnostics = diagnostics.OrderBy(d => d.Code, StringComparer.Ordinal).ToArray()
            }
        };
        PhaseMetrics.Count("projects.extracted", 1);
        PhaseMetrics.Count("projects.reused", headers.Count - 1);
        var packages = headers.Values.Where(h => h.Packages.Length != 0).Select(h => new PackageCheck(
            h.Recipe.Variant.ProjectPath, h.Recipe.Variant.TargetFramework!, h.RestorePaths, h.Packages)).ToArray();
        return new(snapshot, () => VerifyRetained(options, plan, snapshot, packages, token))
        {
            SyncMode = "tier1b-cascade", ChangedPaths = plan.Changed, PreviousSnapshot = previous
        };
    }

    private static (MemberDeclarationSyntax Member, string Name)? Candidate(SyntaxTree syntax, int length, string oldHash, CancellationToken token)
    {
        var root = syntax.GetCompilationUnitRoot(token);
        if (root.ContainsDiagnostics || root.ContainsDirectives || root.Members.Any(m => m is GlobalStatementSyntax) ||
            root.DescendantNodes().OfType<BaseTypeDeclarationSyntax>().ToArray() is not [ClassDeclarationSyntax owner] ||
            owner.TypeParameterList != null || owner.BaseList != null || owner.Modifiers.Any(SyntaxKind.PartialKeyword))
            return null;
        var text = syntax.GetText(token);
        var source = text.ToString();
        foreach (var member in owner.Members)
        {
            token.ThrowIfCancellationRequested();
            if (member.AttributeLists.Count != 0 || !member.Modifiers.Any(SyntaxKind.PublicKeyword) ||
                member.Modifiers.Count != (member.Modifiers.Any(SyntaxKind.StaticKeyword) ? 2 : 1) ||
                member.Span.Length >= length || member.SpanStart + length > text.Length) continue;
            var name = member switch
            {
                PropertyDeclarationSyntax { Type: PredefinedTypeSyntax, ExpressionBody.Expression: LiteralExpressionSyntax } p
                    => p.Identifier.ValueText,
                MethodDeclarationSyntax { ReturnType: PredefinedTypeSyntax, ExpressionBody.Expression: LiteralExpressionSyntax,
                    ParameterList.Parameters.Count: 0, TypeParameterList: null, Modifiers.Count: 2 } m => m.Identifier.ValueText,
                _ => null
            };
            if (name == null) continue;
            var start = member.SpanStart;
            var line = text.Lines.GetLineFromPosition(start);
            var next = text.Lines.GetLineFromPosition(start + length);
            if (member.Span.End > line.End || !source.AsSpan(line.Start, start - line.Start).IsWhiteSpace() ||
                !source.AsSpan(member.Span.End, length - member.Span.Length).IsWhiteSpace() ||
                next.Start != line.Start + length || next.LineNumber == line.LineNumber ||
                source.AsSpan(start, length).ContainsAny('\u0085', '\u2028', '\u2029')) continue;
            var before = source.Remove(start, length);
            if (Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(before))) == oldHash)
                return (member, name);
        }
        return null;
    }

    private static async Task<bool> MentionsAsync(CliIndexOptions options, IndexSnapshot previous, IndexReuseSymbol binding,
        string path, CancellationToken token)
    {
        var adapter = new LithoSharpMarkdownAdapter();
        var filename = Path.GetFileName(path);
        foreach (var doc in previous.Files.Where(f => !f.Deleted && f.Kind == "markdown"))
        {
            var text = await ReadInput(InsideRoot(options.Root, doc.RelativePath), token);
            if (text.Hash != doc.ContentHash) throw new CliIndexException("SOURCE_CHANGED_SINCE_STAGING");
            var input = adapter.Prepare(new(text.Text, options.WorkspaceUuid, Guid.NewGuid(), previous.Graph.WorkspaceId,
                doc.SourceId, doc.ContentHash, previous.Graph.SnapshotId, previous.Graph.Generation), true, token);
            if (input.Attributes.Any(a => a.Key == "sharpdeps.symbols") ||
                input.Facts.Links.Any(l => l.Target is { } target && (target == binding.SourceId ||
                    PathComparer.Equals(Path.GetFileName(target), filename)))) return true;
            var names = MarkdownSymbolResolver.LookupNames(input, token);
            if (names.Contains(binding.ShortName) || names.Contains(binding.FullName) || names.Contains(binding.NodeId))
                return true;
        }
        return false;
    }

    private static CliProjectReuse.Cached? Extend(CliProjectReuse.Cached cached, SymbolIndex symbols,
        MemberInsertion addition, CollectedEvidence fact, string hash, byte[] api)
    {
        var old = cached.Extraction;
        var type = symbols.Types.Single();
        var evidence = new CollectedEvidence[old.Evidence.Length + 1];
        evidence[0] = fact;
        for (var i = 0; i < old.Evidence.Length; i++)
        {
            var entry = old.Evidence[i];
            var e = entry.Evidence;
            if (e.DocumentId == addition.SourceId)
            {
                if (e.PhysicalSpan is not { } span || e.MappedLocation != null || entry.HttpGetDeclaration != null ||
                    span.Start < addition.Offset && span.Start + span.Length > addition.Offset) return null;
                if (span.Start >= addition.Offset)
                {
                    span = span with { Start = span.Start + addition.Length, StartLine = span.StartLine + addition.Lines,
                        EndLine = span.EndLine + addition.Lines };
                    e = e with { PhysicalSpan = span, Id = Identity.EvidenceId(e.RelationId, e.Kind, e.DocumentId,
                        $"{span.StartLine}:{span.StartCharacter}:{span.Length}") };
                }
                entry = entry with { Evidence = e with { SourceContentHash = hash } };
            }
            evidence[i + 1] = entry;
        }
        var filter = cached.Recipe.BindingFilter!.ToArray();
        ProjectBuildRecipe.CheckBinding(filter, addition.Member.Name, add: true);
        return cached with
        {
            ApiHash = api, Recipe = cached.Recipe with { BindingFilter = filter, GeneratorDeclarations = null },
            Extraction = old with
            {
                Symbols = old.Symbols with
                {
                    Types = old.Symbols.Types.Select(t => t.Id == type.Id ? type : t).ToArray(),
                    Members = old.Symbols.Members.Where(m => m.TypeId != type.Id).Concat(symbols.Members)
                        .OrderBy(m => m.Id, StringComparer.Ordinal).ToArray()
                },
                Evidence = evidence, Operations = null,
                Stats = old.Stats with { BodiesScanned = old.Stats.BodiesScanned + 1 }
            }
        };
    }
}
