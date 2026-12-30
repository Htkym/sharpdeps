namespace SharpDeps.Cli;

using System.Diagnostics;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

internal sealed class DirtyDiagnosticEvaluator(CliWorkspace workspace, Guid uuid, CliSemanticSession session, CancellationToken request)
{
    private const string Unavailable = "diagnostics: unavailable (sync a project with a saved C# compilation)";

    internal string Evaluate(IndexReader reader, GraphQuery.Symbol symbol, SourceFile source, string? signature, CsrGraphCache graph)
    {
        using var project = reader.Command("""
            SELECT p.path FROM main.files f JOIN main.projects p USING(project_id) WHERE f.path=$path
            """, ("$path",symbol.Path));
        if ((project.ExecuteScalar() as string ?? reader.EditProofs?.Owners.GetValueOrDefault(symbol.Path)) is not { } path)
            return Unavailable;
        var original = CliPaths.InRoot(workspace.BaseRoot, symbol.Path);
        var saved = new SavedCompilation(workspace, reader, session, request);
        var candidates = saved.Read(path).Where(h => h.Recipe.Sources.Any(s => CliPaths.SamePath(s, original))).ToArray();
        if (candidates.Length == 0) return Unavailable;
        if (!source.Changed && !reader.HasOverlay && candidates.All(h => h.Recipe.Variant.ErrorDiagnosticCount == 0))
            return $"diagnostics: clean (synced epoch {reader.Generation})";
        var owner = candidates.OrderByDescending(h => h.Recipe.Variant.ErrorDiagnosticCount).First();
        if (saved.Compile(owner, out var recipes) is not { } compilation) return Unavailable;
        var file = CliPaths.InRoot(workspace.Root, symbol.Path);
        if (compilation.SyntaxTrees.FirstOrDefault(t => CliPaths.SamePath(t.FilePath, file)) is not { } oldTree) return Unavailable;
        var text = oldTree.GetText(request);
        var tree = CSharpSyntaxTree.ParseText(SourceText.From(source.Text, text.Encoding, text.ChecksumAlgorithm),
            (CSharpParseOptions)oldTree.Options, file, request);
        var member = source.Declaration(tree, symbol, signature, request);
        if (member == null) return "diagnostics: unavailable (cannot identify a unique C# declaration)";
        var model = compilation.ReplaceSyntaxTree(oldTree, tree).GetSemanticModel(tree);
        return WithinDeadline(token =>
        {
            var output = new StringBuilder();
            if (candidates.Length > 1) output.AppendLine($"framework: {owner.Recipe.Variant.TargetFramework}");
            var before = output.Length;
            foreach (var issue in model.GetDiagnostics(member.Span, token)
                .Where(d => !d.IsSuppressed && d.Severity is DiagnosticSeverity.Error or DiagnosticSeverity.Warning).Take(20))
            {
                var start = issue.Location.GetLineSpan().StartLinePosition;
                output.AppendLine($"{issue.Severity} {issue.Id} {symbol.Path}:{start.Line + 1}:{start.Character + 1} {issue.GetMessage()}");
            }
            if (output.Length == before) output.AppendLine("diagnostics: clean");
            if (source.Changed)
                AppendCalls(reader, symbol, graph, recipes.Values, member, model, output, token);
            return output.ToString().TrimEnd();
        }, request);
    }

    internal static string WithinDeadline(Func<CancellationToken,string> inspect, CancellationToken request)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(request);
        var limit = TimeSpan.FromMilliseconds(500);
        var started = Stopwatch.GetTimestamp();
        deadline.CancelAfter(limit);
        try
        {
            deadline.Token.ThrowIfCancellationRequested();
            var result = inspect(deadline.Token);
            deadline.Token.ThrowIfCancellationRequested();
            if (Stopwatch.GetElapsedTime(started) > limit) throw new CliFailure("QUERY_TIMEOUT", 4);
            return result;
        }
        catch (OperationCanceledException) when (!request.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            throw new CliFailure("QUERY_TIMEOUT", 4);
        }
    }

    private string Relative(string path) => Path.GetRelativePath(workspace.BaseRoot, path).Replace('\\', '/');

    private void AppendCalls(IndexReader reader, GraphQuery.Symbol symbol, CsrGraphCache graph,
        IEnumerable<ProjectBuildRecipe> recipes, MemberDeclarationSyntax member, SemanticModel model,
        StringBuilder output, CancellationToken token)
    {
        var calls = new Dictionary<string,(string Name,int Change)>();
        using var previous = reader.Command("""
            SELECT c.node_id,s.full_name,s.signature FROM edges e JOIN all_files f ON f.file_id=e.site_file_id
            JOIN symbols s ON s.sid=e.dst_sid JOIN exact_catalog c ON c.sid=s.sid
            WHERE e.src_sid=$src AND e.dst_sid=$dst AND e.kind_id=4 AND f.path=$path
            """, ("$src",0), ("$dst",0), ("$path",symbol.Path));
        var members = graph.Adjacent(symbol.Sid, "outgoing").Where(e => e.Kind == 20).Select(e => e.Target).Prepend(symbol.Sid);
        foreach (var id in members)
        foreach (var edge in graph.Adjacent(id, "outgoing").Where(e => e.Kind == 4))
        {
            token.ThrowIfCancellationRequested();
            previous.Parameters["$src"].Value = id;
            previous.Parameters["$dst"].Value = edge.Target;
            using var rows = previous.ExecuteReader();
            if (!rows.Read()) continue;
            var key = rows.GetString(0);
            calls[key] = ($"{rows.GetString(1)}{rows[2]} [#{edge.Target}]", calls.GetValueOrDefault(key).Change - edge.Hits);
        }
        var projects = recipes.GroupBy(r => r.AssemblyName).Where(g => g.Count() == 1)
            .ToDictionary(g => g.Key, g => HarnessIdentity.ProjectId(uuid, Relative(g.Single().Variant.ProjectPath)));
        foreach (var method in OperationDependencyCollector.MemberCalls(model, member, token))
        {
            if (method.IsImplicitlyDeclared || !projects.TryGetValue(method.ContainingAssembly.Name, out var project)) continue;
            var kind = SymbolIndexBuilder.MemberKindOf(method);
            var signature = HarnessGraphProjector.MemberSignature(SymbolIndexBuilder.TypeKeyOf(method.ContainingType), kind,
                SymbolResolver.HarnessSignatureOf(method), method.Arity, SymbolIndexBuilder.MemberSignatureOf(method));
            var key = HarnessIdentity.LogicalSymbolId(uuid, project, kind, signature);
            calls[key] = (method.ToDisplayString(), calls.GetValueOrDefault(key).Change + 1);
        }
        foreach (var (name, change) in calls.Values.Where(pair => pair.Change != 0).OrderBy(pair => pair.Name, StringComparer.Ordinal))
            output.AppendLine($"{(change > 0 ? '+' : '-')}calls {name}" + (Math.Abs(change) == 1 ? "" : $" (x{Math.Abs(change)})"));
    }
}

internal sealed class SavedCompilation(CliWorkspace workspace, IndexReader reader, CliSemanticSession session, CancellationToken request)
{
    private readonly Dictionary<string,ProjectCache.Header[]> headers = [];

    internal ProjectCache.Header[] Read(string relative)
    {
        if (headers.TryGetValue(relative, out var saved)) return saved;
        var expected = CliPaths.InRoot(workspace.BaseRoot, relative);
        return headers[relative] = session.Headers(reader, relative, request)
            .Where(h => h.Recipe.Variant.CompilationObtained && CliPaths.SamePath(h.Recipe.Variant.ProjectPath, expected)).ToArray();
    }

    internal CSharpCompilation? Compile(ProjectCache.Header owner, out Dictionary<string,ProjectBuildRecipe> recipes)
    {
        recipes = [];
        var generated = new Dictionary<string,GeneratedSourceDocumentInfo[]>();
        var directories = new HashSet<string>(StringComparer.Ordinal);
        var external = reader.ExternalInputs;
        var pending = new Queue<ProjectCache.Header>([owner]);
        while (pending.TryDequeue(out var item))
        {
            request.ThrowIfCancellationRequested();
            var recipe = item.Recipe;
            if (recipes.ContainsKey(recipe.Key)) continue;
            var sources = recipe.Sources.Select(file => CliPaths.Input(workspace.Root, Relative(file), directories).FullName).ToArray();
            foreach (var input in recipe.Configs.Concat(recipe.References.Select(r => r.Path)))
            {
                if (!Path.IsPathFullyQualified(input) || input.StartsWith(@"\\", StringComparison.Ordinal)
                    || input.StartsWith("//", StringComparison.Ordinal) || !external.ContainsKey(input)) return null;
                CliPaths.RejectLinks(input, directories);
            }
            recipes.Add(recipe.Key, recipe with { Sources = sources });
            generated.Add(recipe.Key, item.Generated.Select(g => g with
            {
                Text = reader.StoredBody(Convert.FromHexString(g.ContentHash), g.ByteLength)
            }).ToArray());
            foreach (var reference in recipe.ProjectReferences)
            {
                var relative = Relative(reference.Path.Split('|')[0]);
                if (Read(relative).FirstOrDefault(h => h.Recipe.Key == reference.Path) is not { } dependency) return null;
                pending.Enqueue(dependency);
            }
        }
        return session.CompileDeclarations(reader.Generation, recipes, owner.Recipe.Key, key => generated[key], request);
    }

    private string Relative(string path) => Path.GetRelativePath(workspace.BaseRoot, path).Replace('\\', '/');
}
