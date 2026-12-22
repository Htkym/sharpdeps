namespace SharpDeps.Cli;

using System.Collections.Concurrent;
using System.Security.Cryptography;
using Microsoft.CodeAnalysis;
using SharpDeps.Analysis.Contracts.Harness;
using SharpDeps.Analysis.Core.Identity;
using SharpDeps.Analysis.Roslyn;
using SharpDeps.Analysis.Roslyn.Evidence;
using SharpDeps.Analysis.Roslyn.Symbols;
using SharpDeps.Index;

public static partial class CliIndexer
{
    internal static async Task<CoordinatorResult> SyncWorktree(CliWorkspace workspace, CliArguments arguments, CancellationToken token)
    {
        var root = workspace.Root;
        var path = workspace.OverlayPath!;
        var uuid = CliWorkspaceState.Open(workspace.BaseRoot, false).WorkspaceUuid;
        var update = CoordinatorUpdate.Parse(arguments, root, path, uuid);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        if (update.Options.TimeoutSeconds > 0) timeout.CancelAfter(TimeSpan.FromSeconds(update.Options.TimeoutSeconds));
        token = timeout.Token;
        using var reader = IndexReader.Open(workspace.IndexPath, uuid, token);
        var generation = reader.Generation;
        WorktreeDelta? previous = null;
        if (File.Exists(path))
        {
            try
            {
                using var prior = IndexReader.Open(path, uuid, token);
                if (prior.OverlayBase() == (string)reader.Meta("snapshot_id")) previous = prior.Delta([]);
                generation = Math.Max(generation, prior.Generation);
            }
            catch (IndexStoreException error) when (error.Code == "INDEX_NO_SNAPSHOT") { }
        }
        var saved = reader.Files(token).Where(f => !f.Deleted).ToDictionary(f => f.RelativePath);
        var paths = WalkInputs(root, path, token, null).ToDictionary(p => Relative(root,p));
        foreach (var file in saved.Values.Where(f => !f.IsStored && !Included(f.RelativePath)))
        {
            var absolute = InsideRoot(root,file.RelativePath);
            if (File.Exists(absolute)) paths.TryAdd(file.RelativePath,absolute);
        }
        var deleted = saved.Values.Where(f => !f.IsStored && !paths.ContainsKey(f.RelativePath)).Select(f => f.RelativePath).ToArray();
        var changed = new ConcurrentDictionary<string,InputText>();
        static bool CSharp(string p) => p.EndsWith(".cs", StringComparison.OrdinalIgnoreCase);
        async ValueTask Check(string relative, CancellationToken cancellation)
        {
            var absolute = paths[relative];
            if (saved.TryGetValue(relative, out var old))
            {
                using var stream = File.OpenRead(absolute);
                if (stream.Length == old.ByteLength && SHA256.HashData(stream).AsSpan().SequenceEqual(Convert.FromHexString(old.ContentHash))) return;
            }
            var input = await ReadInput(absolute, cancellation);
            var id = Identity.DocumentId(Identity.WorkspaceRootId(workspace.BaseRoot), relative, "userSource");
            changed[relative] = new(absolute, new(id, relative, "source", input.Hash, input.Bytes, input.Text.Length),
                input.Text, input.HasBom, input.EncodingName);
        }
        bool ExistingSource(string p) => CSharp(p) && saved.ContainsKey(p);
        await Parallel.ForEachAsync(paths.Keys.Where(p => !ExistingSource(p)), token, Check);
        var next = checked(generation + 1);
        var local = !update.Full && update.Options is { TargetFramework: null, ProjectPaths: null } &&
            changed.Keys.Concat(deleted).All(CSharp);
        IndexSnapshot? snapshot = null;
        Action? verify = null;
        var additions = changed.ToDictionary();
        var scan = Parallel.ForEachAsync(paths.Keys.Where(ExistingSource), token, Check);
        try
        {
            if (local && additions.Count != 0 && !scan.IsCompleted)
                snapshot = await ProjectOverlay(reader, workspace.BaseRoot, update.Options, saved, paths, additions, next, token);
        }
        finally { await scan; }
        var masked = deleted.ToHashSet();
        if (local)
        {
            if (snapshot == null || changed.Keys.Any(saved.ContainsKey))
                snapshot = await ProjectOverlay(reader, workspace.BaseRoot, update.Options, saved, paths, changed.ToDictionary(), next, token);
        }
        else
        {
            var build = await BuildForPublicationAsync(update.Options, null, token);
            verify = build.VerifySelection;
            var full = build.Snapshot;
            var projectChanges = changed.Keys.Concat(masked).Where(IsConfiguration).ToHashSet();
            var projects = full.Files.Where(f => f.Kind == "project").Select(f => f.RelativePath)
                .OrderByDescending(p => p.Length).ToArray();
            bool InChangedProject(string file) => projects.FirstOrDefault(p =>
                file.StartsWith(p[..(p.LastIndexOf('/')+1)], StringComparison.Ordinal)) is { } project && projectChanges.Contains(project);
            var files = full.Files.Where(f => !saved.TryGetValue(f.RelativePath, out var old) || old.ContentHash != f.ContentHash ||
                f.Kind is "source" or "razor" && InChangedProject(f.RelativePath)).ToArray();
            masked.UnionWith(saved.Keys.Except(full.Files.Select(f => f.RelativePath)));
            snapshot = Slice(full with { Graph = full.Graph with { Generation = next } }, files);
        }
        masked.UnionWith(snapshot.Files.Select(f => f.RelativePath).Where(saved.ContainsKey));
        var delta = reader.Delta(masked.ToArray());
        if (previous != null)
            foreach (var (key,id) in previous.Ids) delta.Ids.TryAdd(key,id);
        using var writer = IndexWriter.Open(root, path, uuid, true);
        writer.WriteFull(snapshot with { Overlay = delta }, token, () =>
        {
            verify?.Invoke();
            using var current = IndexReader.Open(workspace.IndexPath, uuid, token);
            if ((string)current.Meta("snapshot_id") != delta.Snapshot) throw IndexReader.BaseChanged();
            if (deleted.Any(p => File.Exists(InsideRoot(root,p)) && Included(p)))
                throw new CliIndexException("SOURCE_CHANGED_SINCE_STAGING");
        });
        using var merged = IndexReader.Open(workspace.IndexPath, uuid, token);
        merged.AttachOverlay(path);
        var graph = snapshot.Graph;
        return new(graph.WorkspaceId,graph.SnapshotId,next,graph.Coverage.ToString(),"worktree-overlay",
            IndexFileKinds.TrackedCount(merged.Files(token)),merged.NodeCount,merged.EdgeCount);
    }

    private static string Relative(string root, string path) => Path.GetRelativePath(root,path).Replace('\\','/');

    private static async Task<IndexSnapshot> ProjectOverlay(IndexReader reader, string main, CliIndexOptions options,
        Dictionary<string,IndexFile> saved, Dictionary<string,string> paths, Dictionary<string,InputText> changed,
        long generation, CancellationToken token)
    {
        var projectPaths = new List<string>();
        using (var cmd = reader.Command("SELECT path FROM projects ORDER BY length(path) DESC"))
        using (var rows = cmd.ExecuteReader())
            while (rows.Read()) projectPaths.Add(rows.GetString(0));
        var folders = projectPaths.Select(p => (Project:p, Folder:p[..(p.LastIndexOf('/')+1)])).ToArray();
        var ownersByFile = changed.Keys.ToDictionary(p => p, p =>
            folders.FirstOrDefault(f => p.StartsWith(f.Folder,StringComparison.Ordinal)).Project
            ?? throw new CliIndexException("PROJECT_SELECTION_INVALID"));
        var pending = new Queue<string>(ownersByFile.Values.Distinct());
        var visited = new HashSet<string>(PathComparer);
        var headers = new Dictionary<string,CliProjectReuse.Cached>();
        while (pending.TryDequeue(out var path))
        {
            if (!visited.Add(path)) continue;
            using var command = reader.Command("SELECT build_cache_blob FROM projects WHERE path=$path", ("$path",path));
            if (command.ExecuteScalar() is not byte[] bytes) throw new CliIndexException("PROJECT_SELECTION_INVALID");
            foreach (var project in ProjectCache.Decode(IndexDatabase.Expand(bytes),token))
            {
                headers.Add(project.Recipe.Variant.VariantKey,project);
                foreach (var reference in project.Recipe.ProjectReferences)
                    pending.Enqueue(Relative(main,reference.Path.Split('|')[0]));
            }
        }
        var added = changed.Keys.Where(p => !saved.ContainsKey(p)).ToLookup(p => ownersByFile[p]);
        var recipes = headers.ToDictionary(h => h.Key, h =>
        {
            var recipe = h.Value.Recipe;
            var project = Relative(main,recipe.Variant.ProjectPath);
            return recipe with
            {
                Sources = recipe.Sources.Select(p => Relative(main,p)).Concat(added[project])
                    .Where(paths.ContainsKey).Select(p => paths[p]).ToArray(),
                Configs = recipe.Configs.Select(p => Relative(main,p)).Where(paths.ContainsKey).Select(p => paths[p]).ToArray()
            };
        });
        var owners = recipes.Where(p => p.Value.Sources.Any(f => changed.ContainsKey(Relative(options.Root,f)))).Select(p => p.Key).ToArray();
        if (changed.Keys.Except(owners.SelectMany(k => recipes[k].Sources).Select(f => Relative(options.Root,f))).Any())
            throw new CliIndexException("PROJECT_SELECTION_INVALID");
        var documents = new SourceDocumentRegistry(Identity.WorkspaceRootId(main),options.Root,HarnessIdentity.WorkspaceId(options.WorkspaceUuid));
        var units = new Dictionary<string,SymbolIndexInput>();
        var resolverMap = new Dictionary<string,IReadOnlyDictionary<string,string>>();
        using var cache = new ProjectBuildRecipeCache();
        foreach (var owner in owners)
        {
            var compilation = cache.CompileDeclarations(recipes,owner, key => headers[key].Generated.Select(g =>
                g with { Text = reader.StoredBody(Convert.FromHexString(g.ContentHash), g.ByteLength) }).ToArray(),token);
            var references = ProjectBuildRecipeCache.Closure(recipes[owner],recipes).Append(owner).Distinct().ToArray();
            resolverMap[owner] = references.GroupBy(k => recipes[k].AssemblyName).Where(g => g.Count() == 1)
                .ToDictionary(g => g.Key,g => g.Single());
            foreach (var key in references)
            {
                var recipe = recipes[key];
                var unit = key == owner ? compilation : compilation.References.OfType<CompilationReference>()
                    .First(r => r.Compilation.AssemblyName == recipe.AssemblyName).Compilation;
                if (!units.TryAdd(key,new(key,recipe.Variant.ProjectName,unit))) continue;
                foreach (var g in headers[key].Generated)
                    documents.RegisterGenerated(key,recipe.Variant.ProjectName,g.GeneratorIdentity,g.HintName,g.FilePath,g.ContentHash,g.ByteLength);
                foreach (var source in recipe.Sources)
                {
                    var relative = Relative(options.Root,source);
                    var file = changed.GetValueOrDefault(relative)?.File ?? saved[relative];
                    documents.RegisterCaptured(source,file.ContentHash,file.ByteLength);
                }
            }
        }
        var variants = units.Keys.Select(k => recipes[k].Variant).ToArray();
        var projects = variants.Select(v =>
        {
            var project = Relative(main,v.ProjectPath);
            return new HarnessProjectVariant(v.VariantKey,saved[project].SourceId,Path.GetFileNameWithoutExtension(project),
                v.TargetFramework!,v.Configuration,options.Platform);
        }).ToArray();
        var updatedPaths = changed.Values.Select(i => i.AbsolutePath).ToHashSet(PathComparer);
        var rebind = owners.Where(k => headers[k] is { Recipe.Variant.ErrorDiagnosticCount: > 0,
            Extraction.Stats.UnresolvedOperations: > 0 }).ToHashSet();
        foreach (var key in rebind) updatedPaths.UnionWith(recipes[key].Sources);
        var changedPaths = changed.Keys.Concat(saved.Keys.Where(p => !paths.ContainsKey(p))).ToHashSet();
        var parts = units.Select(pair => owners.Contains(pair.Key)
            ? CliProjectReuse.RefreshSymbols(headers[pair.Key].Extraction.Symbols,
                SymbolIndexBuilder.Build(documents,[pair.Value],null,token,updatedPaths),changedPaths)
            : headers[pair.Key].Extraction.Symbols);
        var symbols = CliProjectReuse.CombineSymbols(parts,documents);
        var resolver = new SymbolResolver(resolverMap) { IndexedVariants = units.Keys.ToHashSet(),
            ErrorFreeVariants = variants.Where(v => v.ErrorDiagnosticCount == 0).Select(v => v.VariantKey).ToHashSet() };
        var profile = SemanticLoader.BuildProfile(variants.Select(v => new SemanticVariantInfo(v.ProjectName,v.ProjectPath,
            v.TargetFramework)).ToArray(), new(options.Target,options.Configuration,options.Platform));
        var evidence = new List<CollectedEvidence>();
        foreach (var key in owners)
        {
            var input = units[key];
            var trees = input.Compilation.SyntaxTrees.Where(t => Path.IsPathFullyQualified(t.FilePath)
                && updatedPaths.Contains(t.FilePath)).ToArray();
            var collector = new OperationDependencyCollector(resolver,documents,symbols,profile.ProfileHash);
            var facts = collector.CollectTrees(input,trees,token);
            evidence.AddRange(facts.Declarations);
            evidence.AddRange(facts.HarnessEvidence ?? facts.Evidence);
            if (!rebind.Contains(key)) continue;
            var known = headers[key].Extraction.Evidence.Select(e => e.Evidence)
                .Select(e => (e.DocumentId,e.PhysicalSpan,e.Kind,e.TargetEntityId,e.TargetMemberId)).ToHashSet();
            var rebound = (facts.HarnessEvidence ?? facts.Evidence).Select(e => e.Evidence)
                .Where(e => !known.Contains((e.DocumentId,e.PhysicalSpan,e.Kind,e.TargetEntityId,e.TargetMemberId)))
                .Select(e => e.DocumentId).ToHashSet();
            foreach (var file in recipes[key].Sources)
            {
                var relative = Relative(options.Root,file);
                if (changed.ContainsKey(relative) || !rebound.Contains(saved[relative].SourceId)) continue;
                var source = await ReadInput(file,token);
                changed[relative] = new(file,saved[relative],source.Text,source.HasBom,source.EncodingName);
            }
        }
        var graph = HarnessGraphProjector.Project(options.WorkspaceUuid,Guid.NewGuid().ToString("N"),generation,
            HarnessCoverage.Partial,projects,symbols,evidence,new(0,0,0,0),token,
            changed.Values.Where(i => i.HasBom).Select(i => i.File.SourceId).ToHashSet());
        var files = changed.Values.Select(i => i.File).ToArray();
        var snapshot = Slice(new(graph,files,[],[],[]),files);
        return snapshot with { SearchText = MakeSearch(snapshot.Graph,changed,[],Classify(graph,symbols,variants),
            new Dictionary<string,IndexSearchText>(),null) };
    }

    private static IndexSnapshot Slice(IndexSnapshot snapshot, IndexFile[] files)
    {
        var graph = snapshot.Graph;
        var sources = files.Select(f => f.SourceId).ToHashSet();
        bool Local(HarnessLocation? location) => location != null && sources.Contains(location.SourceId);
        var all = graph.Nodes.ToDictionary(n => n.Id);
        var keep = graph.Nodes.Where(n => Local(n.Location) || n.Kind == HarnessNodeKind.Workspace).Select(n => n.Id).ToHashSet();
        var edges = graph.Edges.Where(e => Local(e.Evidence) || e.Evidence == null && keep.Contains(e.SourceNodeId)).ToArray();
        foreach (var e in edges) { keep.Add(e.SourceNodeId); keep.Add(e.TargetNodeId); }
        foreach (var o in graph.SymbolOccurrences.Where(o => o.Declarations?.Any(Local) == true)) keep.Add(o.LogicalSymbolId);
        foreach (var id in keep.ToArray())
            for (var p = all[id].ParentId; p != null && keep.Add(p); p = all[p].ParentId) { }
        var nodes = graph.Nodes.Where(n => keep.Contains(n.Id))
            .Select(n => Local(n.Location) ? n : n with { Location = null, Outline = null }).ToArray();
        var occurrences = graph.SymbolOccurrences.Where(o => keep.Contains(o.LogicalSymbolId)).Select(o =>
        {
            var parts = o.Declarations?.Where(Local).ToArray();
            return o with { Declarations = parts, Location = Local(o.Location) ? o.Location : parts?.FirstOrDefault() };
        }).ToArray();
        var selected = graph with { Nodes = nodes, SymbolOccurrences = occurrences, Edges = edges, LegacyReferences = [],
            Variants = graph.Variants.Where(v => keep.Contains(v.ProjectId)).ToArray() };
        return new(selected,files,snapshot.Documents.Where(d => files.Any(f => f.RelativePath == d.RelativePath)).ToArray(),
            [],snapshot.SearchText.Where(r => keep.Contains(r.NodeId)).ToArray(),
            snapshot.StoredGeneratedBodies.Where(b => sources.Contains(b.SourceId)).ToArray(),
            snapshot.StoredPackageBodies.Where(b => sources.Contains(b.SourceId)).ToArray());
    }
}
