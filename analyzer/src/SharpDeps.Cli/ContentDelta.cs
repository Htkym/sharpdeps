namespace SharpDeps.Cli;

public static partial class CliIndexer
{
    internal static async Task<CliIndexBuild?> TryRefreshBody(CliIndexOptions options, IndexReader reader,
        SyncPlan plan, CliSemanticSession session, CancellationToken token)
    {
        var path = plan.Changed[0];
        if (reader.EditProofs is not { } edits || !edits.Owners.TryGetValue(path, out var ownerPath)) return null;
        var previous = reader.ForSourceEdit(token);
        var files = previous.Files.ToArray();
        var index = Array.FindIndex(files, f => f.RelativePath == path);
        if (index < 0 || files[index] is not { Kind: "source", Utf16Length: { } length } original ||
            previous.SourceLayouts?.ContainsKey(original.SourceId) != true) return null;
        var absolute = InsideRoot(options.Root, path);
        var stamp = IncrementalSyncPlanner.Timestamp(absolute);
        var input = await ReadInput(absolute,token);
        if (input.HasBom || input.EncodingName != "utf8") return null;
        var updated = files[index] = original with { ContentHash = input.Hash, ByteLength = input.Bytes,
            Utf16Length = input.Text.Length, MtimeNs = stamp };
        var retained = false;
        var compiler = session.Acquire(previous.Graph.Generation);
        try
        {
            using var phase = PhaseMetrics.Measure("sync.body");
            var projects = new Dictionary<string,(IndexProject Index, CliProjectReuse.Cached Project)>(PathComparer);
            var cached = new Dictionary<string,CliProjectReuse.Cached>();
            var selectedProjects = new Dictionary<string,IndexProject>(PathComparer);
            var headers = new Dictionary<string,ProjectCache.Header>();
            var pending = new Queue<string>([ownerPath]);
            while (pending.TryDequeue(out var current))
            {
                if (selectedProjects.ContainsKey(current)) continue;
                if (reader.ReadProjects(token,current) is not [var project] ||
                    session.Headers(previous.Graph.Generation, project, token) is not [var saved] ||
                    saved.Packages.Length != 0 || !CliPaths.SamePath(saved.Recipe.Variant.ProjectPath,InsideRoot(options.Root,current))) return null;
                selectedProjects.Add(current, project);
                headers.Add(saved.Recipe.Variant.VariantKey, saved);
                foreach (var reference in saved.Recipe.ProjectReferences)
                    pending.Enqueue(Relative(options.Root, reference.Path.Split('|')[0]));
            }
            var owner = selectedProjects[ownerPath];
            var header = headers.Values.Single(c => c.Recipe.Sources.Contains(absolute,PathComparer));
            var recipe = header.Recipe;
            var key = recipe.Variant.VariantKey;
            if (!CanReuseSourceEdits(header) || header.Operations == null) return null;
            var generated = previous.StoredGeneratedBodies.ToDictionary(d => d.SourceId);
            var bodies = files.Where(f => f.Kind == IndexFileKinds.GeneratedSource)
                .GroupBy(f => f.ContentHash).ToDictionary(g => g.Key,g => generated[g.First().SourceId].Body);
            var documents = new SourceDocumentRegistry(Identity.WorkspaceRootId(options.Root),options.Root,previous.Graph.WorkspaceId);
            var projectVariants = new List<HarnessProjectVariant>();
            var prepareInputs = Task.Run(() =>
            {
                _ = IndexJson.Default.SourcePartition;
                foreach (var (current, project) in selectedProjects)
                {
                    var saved = session.Read(project,token) ?? throw new InvalidDataException();
                    projects.Add(current, (project, saved));
                    cached.Add(saved.Recipe.Variant.VariantKey,previous.ReboundSources == null ? saved :
                        CliProjectReuse.Rebind(saved,previous.ReboundSources));
                }
                foreach (var razor in files.Where(f => f.Kind == "razor" && !f.Deleted))
                {
                    var registered = documents.Register(InsideRoot(options.Root,razor.RelativePath));
                    if (registered.Id != razor.SourceId || registered.ContentHash != razor.ContentHash) return null;
                }
                var manifest = files.ToDictionary(f => f.RelativePath);
                foreach (var build in cached.Values)
                {
                    var info = build.Recipe.Variant;
                    var projectPath = Relative(options.Root,info.ProjectPath);
                    projectVariants.Add(new(info.VariantKey,manifest[projectPath].SourceId,projects[projectPath].Index.Name,
                        info.TargetFramework!,info.Configuration,options.Platform));
                    foreach (var generatedFile in build.Generated)
                        documents.RegisterGenerated(info.VariantKey,info.ProjectName,generatedFile.GeneratorIdentity,generatedFile.HintName,
                            generatedFile.FilePath,generatedFile.ContentHash,generatedFile.ByteLength);
                    foreach (var source in build.Recipe.Sources)
                    {
                        var file = manifest[Relative(options.Root,source)];
                        if (documents.RegisterCaptured(source,file.ContentHash,file.ByteLength).Id != file.SourceId) return null;
                    }
                }
                return RetainedPackages(previous, edits);
            }, token);
            var changes = new ProjectBuildRecipeCache.Changes(new HashSet<string>(PathComparer) { absolute },
                headers.ToDictionary(p => p.Key,p => p.Value.ApiHash), id => headers[id].Generated.Select(g =>
                    g with { Text = bodies[g.ContentHash] }).ToArray(), _ => Task.FromResult(Array.Empty<string>()),
                async id => { await prepareInputs; return cached[id].Extraction.Symbols.Members.Select(m => m.Name).ToHashSet(); },
                id => headers[id].Operations,(length,original.ContentHash));
            var compile = compiler.CompileAsync(headers.Values.Select(p => p.Recipe).ToArray(),
                new(options.Target,options.Configuration,options.Platform),token,changes);
            await Task.WhenAll(prepareInputs,compile);
            if (await prepareInputs is not { } packages) return null;
            var compiled = await compile;
            var direct = cached[key];
            var loaded = compiled.Loaded;
            if (compiled.Cascade || loaded.Report.Variants is not [var variant] || variant.ErrorDiagnosticCount != 0 ||
                loaded.Report.Limitations.Count != 0 ||
                !direct.Generated.Select(g => (g.FilePath,g.ContentHash)).Order().SequenceEqual(
                    loaded.GeneratedDocuments.Select(g => (g.FilePath,g.ContentHash)).Order())) return null;
            var compilation = loaded.Compilations[key];
            if (ProjectBuildRecipeCache.EditFor(compilation) == null &&
                !ProjectBuildRecipeCache.BodyOnly(recipe,variant,compilation,direct.Extraction.Operations,absolute,token)) return null;
            var selected = compilation.SyntaxTrees.Single(t => PathComparer.Equals(t.FilePath,absolute));
            if (selected.GetText(token).ToString() != input.Text) throw new CliIndexException("SOURCE_CHANGED_SINCE_STAGING");
            var unit = new SymbolIndexInput(key,variant.ProjectName,compilation);
            var local = SymbolIndexBuilder.Build(documents,[unit],null,token,changes.Paths);
            var types = local.Types.ToDictionary(t => t.Id);
            var members = local.Members.ToDictionary(m => m.Id);
            var originalSymbols = direct.Extraction.Symbols;
            var symbols = originalSymbols with
            {
                Types = originalSymbols.Types.Select(t => types.GetValueOrDefault(t.Id,t)).ToArray(),
                Members = originalSymbols.Members.Select(m => members.GetValueOrDefault(m.Id,m)).ToArray()
            };
            var all = CliProjectReuse.CombineSymbols(cached.Select(p => p.Key == key ? symbols : p.Value.Extraction.Symbols),
                documents);
            var resolver = new SymbolResolver(loaded.DefiningVariantByAssembly)
            {
                ErrorFreeVariants = cached.Where(p => p.Value.Recipe.Variant.ErrorDiagnosticCount == 0).Select(p => p.Key).ToHashSet(),
                IndexedVariants = cached.Keys.ToHashSet()
            };
            var collector = new OperationDependencyCollector(resolver,documents,all,edits.Profile);
            var facts = collector.CollectProject(unit,token,direct.Extraction.Operations,direct.Extraction.Evidence,
                previous.Files.ToDictionary(f => f.SourceId,f => f.ContentHash));
            PhaseMetrics.Count("operations.trees-reused",facts.ReusedTrees);
            var next = direct with
            {
                Recipe = recipe.WithSyntaxInputs(compilation, loaded.GeneratedDocuments, token),
                Extraction = new(symbols,[.. facts.Declarations, .. facts.Evidence],facts.Stats,facts.Partition)
            };
            var hashes = new Dictionary<string,string> { [updated.SourceId] = updated.ContentHash };
            var layout = GraphProjection.LineStarts(input.Text);
            using var buffer = new MemoryStream(owner.CacheLength);
            var bytes = ProjectCache.Encode([next],buffer).ToArray();
            SourcePartition? partition = null;
            if (input.Text.Length != length || previous.SourceLayouts[original.SourceId] != EvidenceParts.Layout(layout)
                || !ProjectCache.Encode([CliProjectReuse.Rebind(direct,hashes)],buffer).SequenceEqual(bytes))
            {
                partition = ProjectSource(previous,new(absolute,updated,input.Text,false),0,direct,next,
                    cached.Values.ToList(),projectVariants,all,token);
                if (partition == null || partition.References is not { Added.Length: 0, Removed.Length: 0 }) return null;
            }
            var identity = projectVariants.Single(p => p.Key == key).Id(options.WorkspaceUuid);
            if (!previous.Graph.Variants.Any(v => v.Id == identity)) return null;
            var snapshot = RebindContent(previous,files,hashes,Guid.NewGuid().ToString("N"),
                checked(previous.Graph.Generation + 1),[identity],partition,layout) with
            {
                Projects = [owner with { BuildCache = bytes }],
                EditProofs = edits with { Files = edits.Files.Where(p => p.Key != updated.SourceId).ToDictionary() }
            };
            if (partition != null) PhaseMetrics.Count("graph.files-replaced",1);
            PhaseMetrics.Count("projects.reused",previous.Graph.Variants.Count - 1);
            PhaseMetrics.Count("projects.extracted",1);
            projects[ownerPath] = (snapshot.Projects[0],next);
            retained = true;
            var adopted = false;
            return new(snapshot,() => VerifyRetained(options,plan,snapshot,packages,token))
            {
                SyncMode = "tier1a-local", ChangedPaths = plan.Changed, PreviousSnapshot = previous with { Projects = [owner] },
                AdoptCommittedState = () => { session.Adopt(snapshot.Graph.Generation,"tier1a-local",projects); adopted = true; },
                DiscardPreparedState = () => { if (!adopted) session.Clear(); }
            };
        }
        catch (Exception error) when (error is ArgumentException or InvalidDataException or InvalidOperationException
            or KeyNotFoundException or System.Text.Json.JsonException)
        {
            token.ThrowIfCancellationRequested();
            PhaseMetrics.Decision("sync.body", "unusable");
            return null;
        }
        finally { if (!retained) session.Clear(); }
    }

    private static IndexSnapshot? TryRefreshContent(Guid workspace, IndexSnapshot previous, Dictionary<string,InputText> manifest,
        IReadOnlyList<IndexProject> projects, IReadOnlyDictionary<string,long> external,
        string[] changed, List<CliProjectReuse.Cached> builds, Dictionary<string,CliProjectReuse.Cached> cached,
        IReadOnlySet<string> reused, string snapshotId, long generation, List<HarnessProjectVariant> variants,
        SymbolIndex symbols, Dictionary<string,int> offsets, CancellationToken token)
    {
        if (!previous.Projects.Select(p => p.Path).SequenceEqual(projects.Select(p => p.Path))
            || external.Count != previous.ExternalInputs.Count
            || external.Any(e => !previous.ExternalInputs.TryGetValue(e.Key, out var stamp) || stamp != e.Value))
            return null;
        var files = manifest.Values.Select(i => i.File)
            .OrderBy(f => f.RelativePath, StringComparer.Ordinal).ToArray();
        if (files.Length != previous.Files.Count) return null;
        SourcePartition? delta = null;
        var layoutChanged = false;
        var hashes = new Dictionary<string,string>(StringComparer.Ordinal);
        for (var i = 0; i < files.Length; i++)
        {
            var old = previous.Files[i];
            var file = files[i];
            if (file == old || old with { MtimeNs = file.MtimeNs } == file &&
                !changed.Contains(file.RelativePath, StringComparer.Ordinal)) continue;
            if (old with { ContentHash = file.ContentHash, MtimeNs = file.MtimeNs, ByteLength = file.ByteLength,
                    Utf16Length = file.Utf16Length } != file ||
                !changed.Contains(file.RelativePath, StringComparer.Ordinal) ||
                !previous.SourceLayouts!.TryGetValue(file.SourceId, out var layout)) return null;
            layoutChanged |= file.Utf16Length != old.Utf16Length ||
                layout != EvidenceParts.Layout(GraphProjection.LineStarts(manifest[file.RelativePath].Text));
            hashes.Add(file.SourceId, file.ContentHash);
        }
        if (hashes.Count != changed.Length) return null;

        foreach (var build in builds)
        {
            var key = build.Recipe.Variant.VariantKey;
            if (reused.Contains(key))
            {
                if (build.Extraction.Evidence.Any(e => hashes.ContainsKey(e.Evidence.DocumentId))) return null;
                continue;
            }
            var saved = cached[key];
            var expected = CliProjectReuse.Rebind(saved, hashes);
            if (!layoutChanged && ProjectCache.Same(expected,build)) continue;
            if (changed is not [var path] || builds.Count - reused.Count != 1 || previous.DeferredNodeCount == null ||
                !offsets.TryGetValue(manifest[path].File.SourceId, out var offset)) return null;
            using var timing = PhaseMetrics.Measure("graph.source-delta");
            delta = ProjectSource(previous, manifest[path], offset, saved, build, builds, variants, symbols, token);
            if (delta == null) return null;
            PhaseMetrics.Count("graph.files-replaced", 1);
        }

        if (variants.Count != builds.Count || variants.Count != previous.Graph.Variants.Count) return null;
        var remaining = previous.Graph.Variants.Select(v => v.Id).ToHashSet();
        var extracted = new HashSet<string>();
        foreach (var project in variants)
        {
            var id = project.Id(workspace);
            if (!remaining.Remove(id)) return null;
            if (!reused.Contains(project.Key)) extracted.Add(id);
        }
        return RebindContent(previous, files, hashes, snapshotId, generation, extracted, delta,
            delta == null ? null : GraphProjection.LineStarts(manifest[changed[0]].Text)) with
        {
            Projects = projects, ExternalInputs = external, EditProofs = previous.EditProofs is { } proofs
                ? proofs with { Files = proofs.Files.Where(p => !hashes.ContainsKey(p.Key)).ToDictionary() } : null
        };
    }

    private static IndexSnapshot RebindContent(IndexSnapshot previous, IndexFile[] files,
        Dictionary<string,string> hashes, string snapshotId, long generation, HashSet<string>? extracted = null,
        SourcePartition? delta = null, int[]? lines = null)
    {
        var graph = previous.Graph;
        var diagnostics = (graph.Diagnostics ?? []).Where(d => !CliIndexDiagnostics.IsExecutionDiagnostic(d.Code)
            && d.Code != "cli.semanticGraphReused").ToList();
        var reused = graph.Variants.Count - (extracted?.Count ?? 0);
        if (extracted == null) diagnostics.Add(new("cli.semanticGraphReused", 1));
        else
        {
            diagnostics.Add(new("cli.semanticVariantsLoaded", extracted.Count));
            diagnostics.Add(new("cli.semanticWorkspaceReused", 1));
            diagnostics.Add(new("cli.projectCollectorsExtracted", extracted.Count));
        }
        if (reused > 0) diagnostics.Add(new("cli.projectCollectorsReused", reused));
        foreach (var v in graph.Variants)
            diagnostics.Add(new((extracted?.Contains(v.Id) == true ? "cli.projectExtracted." : "cli.projectReused.") + v.Id, 1));
        HarnessLocation? Bind(HarnessLocation? location) =>
            location != null && hashes.TryGetValue(location.SourceId, out var hash)
                ? location with { ContentHash = hash } : location;
        return previous with
        {
            ContentOnly = true, Files = files, SourcePartition = delta,
            DeferredNodeCount = previous.DeferredNodeCount + (delta?.NodeChange ?? 0),
            DeferredCodeEdges = previous.DeferredCodeEdges + (delta?.EdgeChange ?? 0),
            SourceLayouts = delta == null ? previous.SourceLayouts : new Dictionary<string,string>(previous.SourceLayouts!)
                { [delta.SourceId] = EvidenceParts.Layout(lines!) },
            Graph = graph with
            {
                Generation = generation, SnapshotId = snapshotId,
                Diagnostics = diagnostics.OrderBy(d => d.Code, StringComparer.Ordinal).ToArray(),
                Nodes = graph.Nodes.Select(n => n.Location == null ? n : n with { Location = Bind(n.Location) }).ToArray(),
                SymbolOccurrences = graph.SymbolOccurrences.Select(o => o with
                {
                    Location = Bind(o.Location), Declarations = o.Declarations?.Select(d => Bind(d)!).ToArray()
                }).ToArray()
            }
        };
    }
}
