namespace SharpDeps.Cli;

using System.Collections.Concurrent;

public static partial class CliIndexer
{
    public static async Task<IndexSnapshot> BuildAsync(CliIndexOptions options, IndexSnapshot? previous,
        CancellationToken token = default)
        => (await BuildForPublicationAsync(options, previous, token)).Snapshot;

    public static Task<CliIndexBuild> BuildForPublicationAsync(CliIndexOptions options, IndexSnapshot? previous,
        CancellationToken token = default)
        => BuildForPublicationAsync(options, previous, token, null);

    internal static Task<CliIndexBuild> BuildForPublicationAsync(CliIndexOptions options, IndexSnapshot? previous,
        CancellationToken token, Action<int, int>? afterPartialExtraction, Func<Guid>? allocateIdentity = null,
        MarkdownPreparedCache.Candidate? preparedCache = null, CliSemanticSession? session = null)
        => BuildAsync(options, previous, token, allocateIdentity, preparedCache, null,
            (extraction, selected) => extraction.AnalyzeCodeAsync(selected, afterPartialExtraction, session));

    private sealed partial class Extraction
    {
        internal async Task<Analysis> AnalyzeCodeAsync(HashSet<string> selectedPaths, Action<int, int>? afterPartialExtraction, CliSemanticSession? session)
        {
            var packageInputs = new HashSet<string>(PathComparer);
            var packageBatches = new List<CliPackageSource.ProjectBatch>();
            VerifyPackages = cancellation => CliPackageSource.Run(packageBatches, cancellation, verify: true);
            var semanticTarget = target;
            var isFilter = SolutionFilterTarget.IsFilter(target);
            if (isFilter)
            {
                var input = await Capture(target, "configuration");
                SolutionFilterTarget filter;
                try
                {
                    filter = SolutionFilterTarget.Parse(target, input.Text);
                }
                catch (InvalidDataException error)
                {
                    throw new CliIndexException("CLI_FILTER_INVALID", error.Message, inner: error);
                }

                semanticTarget = InsideRoot(root, filter.ParentPath);
                if (options.FilterSdkDirectory is { } sdkDirectory
                    && !PathComparer.Equals(sdkDirectory, Path.GetDirectoryName(semanticTarget)))
                    throw new CliIndexException("SOURCE_CHANGED_SINCE_STAGING");
                foreach (var project in filter.Projects)
                    InsideRoot(root, project);
                if (!selectedPaths.IsSubsetOf(filter.Projects))
                    throw new CliIndexException("CLI_PROJECT_OUTSIDE_FILTER");
                if (selectedPaths.Count == 0)
                    selectedPaths.UnionWith(filter.Projects.Where(path => path.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)));
                if (selectedPaths.Count == 0)
                    throw new CliIndexException("CLI_FILTER_INVALID", "The .slnf filter must select at least one supported project.");
                await Capture(semanticTarget, "configuration");
            }
            var scoped = selectedPaths.Count != 0;
            Dictionary<string, SearchSymbol> classification;
            HarnessGraphEnvelope graph;
            IReadOnlyList<MarkdownSymbolCandidate> catalogSymbols;
            Dictionary<string, int> diagnostics;
            var loadOptions = new SemanticLoadOptions(semanticTarget, options.Configuration, options.Platform,
                options.TimeoutSeconds, options.TargetFramework is { } framework
                    ? selectedPaths.ToDictionary(path => path, _ => framework) : null)
            {
                SelectedProjectPaths = selectedPaths
            };
            var cached = new Dictionary<string, CliProjectReuse.Cached>();
            var savedGeneratedBodies = new Lazy<Dictionary<string, string>>(() =>
            {
                var generated = previous!.StoredGeneratedBodies.ToDictionary(body => body.SourceId);
                return previous.Files.Where(f => f.Kind == IndexFileKinds.GeneratedSource)
                    .GroupBy(f => f.ContentHash).ToDictionary(g => g.Key, g => generated[g.First().SourceId].Body);
            });
            GeneratedSourceDocumentInfo RestoreGenerated(GeneratedSourceDocumentInfo document)
                => document with { Text = savedGeneratedBodies.Value[document.ContentHash] };
            SemanticLoadResult? warmed = null;
            Dictionary<string,byte[]>? apiHashes = null;
            if (plan is { Rebuild: false } && previous is { Projects.Count: > 0 }
                && !scoped)
            {
                using var local = session is null ? new ProjectBuildRecipeCache() : null;
                var cache = session?.Acquire(previous.Graph.Generation) ?? local!;
                try
                {
                    var headers = CliProjectReuse.ReadHeaders(previous, root, token, session).ToDictionary(c => c.Recipe.Variant.VariantKey);
                    var changed = plan.Changed.Where(p => !IsMarkdown(p) && !IsJavaScript(p)).Select(p => InsideRoot(root, p)).ToHashSet(PathComparer);
                    var extraction = Task.Run(() => CliProjectReuse.Read(previous, token), token);
                    if (plan.Changed is [var path] && IsRazor(path) &&
                        TryReuseRazorMarkup(previous, await Capture(InsideRoot(root, path), "razor"), await extraction,
                            savedGeneratedBodies.Value))
                        changed.Clear();
                    var original = plan.Changed is [var touched] ? previous.Files.FirstOrDefault(f => f.RelativePath == touched) : null;
                    var changes = new ProjectBuildRecipeCache.Changes(changed,
                        headers.ToDictionary(entry => entry.Key, entry => entry.Value.ApiHash), SavedGenerated, EvidenceOwners,
                        async key => (await extraction)[key].Extraction.Symbols.Members.Select(m => m.Name).ToHashSet(StringComparer.Ordinal),
                        key => headers[key].Operations,
                        original is { Kind: "source", Deleted: false, Utf16Length: { } length } ? (length, original.ContentHash) : null);
                    var compilation = cache.CompileAsync(headers.Values.Select(c => c.Recipe).ToArray(), loadOptions, token, changes);
                    await Task.WhenAll(extraction, compilation);
                    cached = await extraction;
                    var compiled = await compilation;
                    async Task<string[]> EvidenceOwners(IReadOnlySet<string> refreshed)
                    {
                        if (changed.Count == 0) return [];
                        var saved = await extraction;
                        var sources = previous.Files.Where(f => plan.Changed.Contains(f.RelativePath, StringComparer.Ordinal))
                            .Select(f => f.SourceId).ToHashSet(StringComparer.Ordinal);
                        return saved.Where(pair => !refreshed.Contains(pair.Key) &&
                            pair.Value.Extraction.Evidence.Any(e => sources.Contains(e.Evidence.DocumentId) ||
                                e.Evidence.Origin == "generatedSource" && refreshed.Contains(e.SourceVariantId)))
                            .Select(pair => pair.Key).ToArray();
                    }
                    GeneratedSourceDocumentInfo[] SavedGenerated(string key)
                    {
                        return headers[key].Generated.Select(RestoreGenerated).ToArray();
                    }
                    if (changed.Count == 0) session?.Clear();
                    warmed = compiled.Loaded;
                    apiHashes = compiled.ApiHashes;
                    syncMode = compiled.Cascade ? "tier1b-cascade" : "tier1a-local";
                }
                catch (Exception error) when (error is not (OperationCanceledException or OutOfMemoryException or CliFailure))
                {
                    cached.Clear();
                    session?.Clear();
                    PhaseMetrics.Decision("sync.recipe", "unusable");
                }
            }
            if (warmed is null)
            {
                session?.Clear();
                if (!SemanticEnvironment.TryRegister(Path.GetDirectoryName(semanticTarget)!, out var registrationFailure))
                    throw new CliIndexException("CLI_TARGET_SDK_UNAVAILABLE", registrationFailure ?? "No target MSBuild SDK is available.");
            }
            var canCompile = warmed is null && !scoped && options.TargetFramework is null && SemanticEnvironment.SupportsThreadedBuild;
            using var localCompiler = canCompile && session == null ? new ProjectBuildRecipeCache() : null;
            var compiler = canCompile ? session?.Acquire(previous?.Graph.Generation ?? 0) ?? localCompiler : null;
            compiler?.PrepareSdk(token);
            var gitWorkspace = warmed == null && IsGitWorkspace(root);
            using var prepared = warmed is null && !gitWorkspace && !scoped
                ? CliOutputDirectories.TryPrepare(root, semanticTarget, options, token) : null;
            HashSet<string>? outputs = null;
            if (warmed is null && (!gitWorkspace || scoped))
            {
                var evaluation = CliOutputDirectories.Evaluate(root, semanticTarget, selectedPaths, options, token, prepared);
                outputs = evaluation.Paths;
                foreach (var import in evaluation.Imports)
                    await Capture(import, "configuration");
            }
            string[] paths;
            if (plan == null && gitWorkspace && !scoped)
            {
                var inventory = GitInventory(root, token);
                paths = ResolveGit(root, options.IndexPath, inventory.Paths, token).ToArray();
                TrackedKey = inventory.TrackedKey;
            }
            else paths = plan?.Inputs ?? WalkInputs(root, options.IndexPath, token, outputs,
                warmed is null ? gitWorkspace : null).ToArray();
            var selected = paths.Where(path => (!scoped || IsMarkdown(path) || IsJavaScript(path)) &&
                (outputs == null || !outputs.Any(output => path.StartsWith(output + Path.DirectorySeparatorChar,
                    OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))));
            if (warmed != null)
                selected = selected.Concat(previous!.Files.Where(f => f.Kind == "configuration" && !f.Deleted)
                    .Select(f => Path.Combine(root, f.RelativePath)));
            var pending = selected.Select(Path.GetFullPath).Distinct(PathComparer).ToArray();
            var capturedFiles = new InputText?[pending.Length];
            var capturedSources = compiler == null ? null : new ConcurrentDictionary<string, byte[]>(PathComparer);
            void CaptureSource(string path, byte[] bytes)
            {
                if (bytes.Length <= ProjectBuildRecipeCache.BufferedSourceLimit && path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
                    capturedSources![path] = bytes;
            }
            Action<string, byte[]>? capture = capturedSources == null ? null : CaptureSource;
            var readOptions = new ParallelOptions { MaxDegreeOfParallelism = Math.Min(Environment.ProcessorCount, 4), CancellationToken = token };
            var reading = Parallel.ForEachAsync(Enumerable.Range(0, pending.Length), readOptions, async (index, cancellation) =>
            {
                var path = InsideRoot(root, pending[index]);
                var relative = Path.GetRelativePath(root, path).Replace('\\', '/');
                if (manifest.TryGetValue(relative, out var existing))
                {
                    if (!PathComparer.Equals(path, existing.AbsolutePath)) throw new CliIndexException("CLI_PATH_ALIAS");
                    return;
                }
                var kind = IsMarkdown(path) ? "markdown" : IsRazor(path) ? "razor" : IsJavaScript(relative) ? "javascript" : "configuration";
                capturedFiles[index] = await CaptureNew(path, relative, kind, cancellation, capture);
            });
            var loading = compiler != null && previous == null && prepared != null
                ? SemanticLoader.LoadCandidateAsync(loadOptions, token, prepared, compiler, capturedSources, reading) : null;
            try
            {
                await reading;
                foreach (var captured in capturedFiles)
                    if (captured != null && !manifest.TryAdd(captured.File.RelativePath, captured))
                        throw new CliIndexException("CLI_PATH_ALIAS");
                await Capture(target, "configuration");
                foreach (var path in selectedPaths)
                    await Capture(path, "configuration");
            }
            catch
            {
                if (loading != null)
                {
                    await ((Task)loading).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                    if (loading.IsCompletedSuccessfully) loading.Result.Dispose();
                }
                throw;
            }
            enterStage("semantic-load");
            if (warmed == null)
                loading ??= SemanticLoader.LoadCandidateAsync(loadOptions, token, prepared, compiler, capturedSources);
            if (loading is not null)
            {
                try
                {
                    var markdownInputs = manifest.Values.Where(i => i.File.Kind == "markdown")
                        .OrderBy(i => i.File.RelativePath, StringComparer.Ordinal).ToArray();
                    foreach (var input in markdownInputs)
                        coldDocuments.Add(input.File.SourceId, PrepareInput(input, generation));
                    if (compiler != null && previous is null && allocateIdentity is null && markdownInputs.Length > 0)
                    {
                        await Task.WhenAny(loading, compiler.CompilationReady);
                        Projected = new(StringComparer.Ordinal);
                        foreach (var input in markdownInputs)
                        {
                            var parsed = coldDocuments[input.File.SourceId];
                            if (MarkdownIdentityMatcher.HasCompleteSectionStructure(parsed.Facts))
                                Projected.Add(input.File.SourceId, ProjectDocument(input, parsed, Guid.NewGuid(), null));
                        }
                    }
                }
                catch (Exception error) when (error is not OutOfMemoryException)
                {
                    MarkdownFailure = System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error);
                }
            }
            using var coldLoad = loading is null ? null : await loading;
            capturedSources?.Clear();
            var loaded = warmed ?? coldLoad!.Result;
            var reused = cached.Keys.Except(loaded.Compilations.Keys).ToHashSet(StringComparer.Ordinal);
            if (reused.Count != 0)
            {
                loaded = loaded with
                {
                    Report = loaded.Report with
                    {
                        Variants = loaded.Report.Variants.Concat(reused.Select(k => cached[k].Recipe.Variant))
                            .OrderBy(v => v.ProjectName, StringComparer.Ordinal).ToArray()
                    },
                    GeneratedDocuments = loaded.GeneratedDocuments.Concat(reused.SelectMany(k => cached[k].Generated)
                        .Select(RestoreGenerated)).ToArray()
                };
            }
            var selectedVariants = loaded.Report.Variants.Where(v => selectedPaths.Count == 0
                    || selectedPaths.Contains(Path.GetFullPath(v.ProjectPath)))
                .Where(v => options.TargetFramework is null || v.TargetFramework == options.TargetFramework).ToArray();
            var required = selectedPaths.Count == 0 ? selectedVariants : loaded.Report.Variants;
            var variants = isFilter && options.ProjectPaths is not { Count: > 0 } ? required : selectedVariants;
            if (warmed == null && (options.AllowSyntaxFallback || options.RequireComplete))
            {
                if (loaded.Report.Diagnostics.Any(d => d.Message.Contains("NETSDK1045",StringComparison.Ordinal) ||
                    d.Message.Contains("MSB4236",StringComparison.Ordinal)))
                    throw new CliIndexException("CLI_TARGET_SDK_UNAVAILABLE");
                var unrestored = required.FirstOrDefault(v => v.TargetFramework is { Length: > 0 } framework &&
                    !CliPackageSource.Restored(v.ProjectPath, framework, options.Configuration, options.Platform,
                        prepared?.Projects.FirstOrDefault(p => PathComparer.Equals(p.FullPath,v.ProjectPath))?.GetPropertyValue("ProjectAssetsFile")));
                if (unrestored != null || loaded.Report.Diagnostics.Any(d => d.Message.Contains("NETSDK1004",StringComparison.Ordinal)))
                    throw CliIndexDiagnostics.Semantic("CLI_RESTORE_REQUIRED", loaded.Report, unrestored);
            }
            var failed = required.FirstOrDefault(v => v.LoadState != "loaded" || !v.CompilationObtained
                || !loaded.Compilations.ContainsKey(v.VariantKey) && !reused.Contains(v.VariantKey) || string.IsNullOrWhiteSpace(v.TargetFramework)
                || selectedPaths.Count > 0 && v.ErrorDiagnosticCount > 0);
            if (failed is not null || loaded.Report.Limitations.Any(l => l.Code == "semantic.loadFailed")
                || selectedPaths.Count > 0 && (loaded.Report.UnresolvedReferences > 0
                    || loaded.Report.Diagnostics.Any(d => d.Kind == "Failure")))
                throw CliIndexDiagnostics.Semantic("CLI_SEMANTIC_LOAD_INCOMPLETE", loaded.Report, failed);
            var missing = selectedPaths.FirstOrDefault(path => !selectedVariants.Any(v => PathComparer.Equals(path, Path.GetFullPath(v.ProjectPath))));
            if (missing is not null)
                throw CliIndexDiagnostics.Semantic("CLI_SELECTED_VARIANT_NOT_AVAILABLE", loaded.Report, null, missing, options.TargetFramework);
            if (variants.Count == 0)
                throw CliIndexDiagnostics.Semantic("CLI_SEMANTIC_LOAD_INCOMPLETE", loaded.Report, null, target, options.TargetFramework);
            if (required.FirstOrDefault(v => v.GeneratedDocumentError is not null) is { } failedGenerator)
                throw CliIndexDiagnostics.Semantic("CLI_GENERATED_INPUT_UNSUPPORTED", loaded.Report, failedGenerator);
            enterStage("semantic-extraction");
            var generatedByVariant = loaded.GeneratedDocuments
                .GroupBy(document => document.VariantKey, StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.Ordinal);
            foreach (var variant in variants)
            {
                var variantDocuments = generatedByVariant.GetValueOrDefault(variant.VariantKey) ?? [];
                if (variantDocuments.Length != variant.GeneratedDocumentCount)
                    throw new CliIndexException("CLI_GENERATED_CONTENT_UNAVAILABLE",
                        $"The generated documents of '{variant.ProjectName}' could not all be retained.");
                foreach (var document in variantDocuments)
                    if (document.Text is null)
                        throw new CliIndexException("CLI_GENERATED_CONTENT_UNAVAILABLE",
                            $"The generated document '{document.HintName}' in '{document.ProjectName}' has no retained body; the index is not created.");
            }
            var projectByPath = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var projects = new List<HarnessProjectVariant>();
            foreach (var variant in variants)
            {
                var path = InsideRoot(root, variant.ProjectPath);
                var input = await Capture(path, "project");
                if (!projectByPath.TryGetValue(path, out var projectId))
                {
                    projectId = previous?.Files.FirstOrDefault(f => f.Kind == "project"
                        && StringComparer.OrdinalIgnoreCase.Equals(f.RelativePath, input.File.RelativePath))?.SourceId
                        ?? HarnessIdentity.ProjectId(options.WorkspaceUuid, input.File.RelativePath);
                    projectByPath.Add(path, projectId);
                    manifest[input.File.RelativePath] = input with { File = input.File with { SourceId = projectId, Kind = "project" } };
                }
                projects.Add(new(variant.VariantKey, projectId, Path.GetFileNameWithoutExtension(path),
                    variant.TargetFramework!, variant.Configuration, options.Platform));
            }
            var inputs = variants.Where(v => !reused.Contains(v.VariantKey)).Select(v => new SymbolIndexInput(v.VariantKey, v.ProjectName,
                loaded.Compilations[v.VariantKey])).ToArray();
            foreach (var reference in inputs.SelectMany(i => i.Compilation.References)
                .OfType<PortableExecutableReference>())
            {
                if (reference.FilePath is not { } path || !Path.IsPathFullyQualified(path))
                    continue;
                var full = Path.GetFullPath(path);
                var relative = Path.GetRelativePath(root, full);
                if (relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
                    || Path.IsPathRooted(relative))
                    continue;
                if (relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                    .Any(part => part.Equals(".git", StringComparison.OrdinalIgnoreCase)
                        || part.Equals(".sharpdeps", StringComparison.OrdinalIgnoreCase)))
                    throw new CliIndexException("CLI_REFERENCE_INPUT_UNSUPPORTED",
                        "A workspace PE reference inside an excluded output or private subtree cannot be verified before evaluation.");
                await CaptureReference(reference, full);
            }
            var documents = new SourceDocumentRegistry(Identity.WorkspaceRootId(root), root, workspaceId);
            foreach (var input in manifest.Values.Where(i => i.File.Kind == "razor").ToArray())
            {
                var razor = documents.Register(input.AbsolutePath);
                manifest[input.File.RelativePath] = input with { File = input.File with { SourceId = razor.Id } };
            }
            var generatedInfoByDocumentId = new Dictionary<string, GeneratedSourceDocumentInfo>(StringComparer.Ordinal);
            try
            {
                foreach (var variant in variants)
                    foreach (var info in generatedByVariant.GetValueOrDefault(variant.VariantKey) ?? [])
                    {
                        var document = documents.RegisterGenerated(info.VariantKey, info.ProjectName,
                            info.GeneratorIdentity, info.HintName, info.FilePath, info.ContentHash, info.ByteLength);
                        generatedInfoByDocumentId[document.Id] = info;
                    }
            }
            catch (InvalidOperationException error)
            {
                throw new CliIndexException("CLI_GENERATED_INPUT_UNSUPPORTED", error.Message, inner: error);
            }
            var packagePaths = new Dictionary<string, CliPackageSource.RestorePaths>();
            var packageSources = new Dictionary<string, List<CliProjectReuse.PackageInput>>();
            var packageInfoByDocumentId = new Dictionary<string, CliPackageSource.Binding>(StringComparer.Ordinal);
            try
            {
                foreach (var variant in variants)
                {
                    var project = projects.Single(p => p.Key == variant.VariantKey);
                    var stableVariant = project.Id(options.WorkspaceUuid);
                    var key = variant.VariantKey;
                    var batch = new CliPackageSource.ProjectBatch(variant.ProjectPath, variant.TargetFramework!,
                        options.Configuration, options.Platform, cached.GetValueOrDefault(key)?.RestorePaths);
                    var sources = packageSources[key] = [];
                    if (reused.Contains(key))
                    {
                        foreach (var source in cached[key].Packages)
                        {
                            var body = previous!.StoredPackageBodies.Single(b => b.SourceId == source.SourceId);
                            batch.Add(source.Path, body.Body[source.Offset..], source, Register);
                        }
                    }
                    else
                    {
                        foreach (var tree in loaded.Compilations[key].SyntaxTrees)
                        {
                            if (documents.IsGeneratedTree(key, tree) || string.IsNullOrWhiteSpace(tree.FilePath))
                                continue;
                            var relative = Path.GetRelativePath(root, tree.FilePath);
                            if (relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
                                || Path.IsPathRooted(relative))
                                batch.Add(tree.FilePath, tree.GetText(token).ToString(), null, Register);
                        }
                    }

                    if (batch.HasFiles)
                        packageBatches.Add(batch);

                    void Register(string path, CliPackageSource.Binding info, CliProjectReuse.PackageInput? saved)
                    {
                        var document = documents.RegisterPackage(variant.VariantKey, project.Name, stableVariant,
                            info.PackageId, info.Version, info.RelativePath, path, info.ContentHash, info.ByteLength);
                        packageInfoByDocumentId[document.Id] = info;
                        packagePaths[key] = batch.Paths!;
                        var currentSource = new CliProjectReuse.PackageInput(path, document.Id, info.EvidenceHash, info.CompilationOffset);
                        sources.Add(currentSource);
                        if (saved is not null)
                        {
                            var file = previous!.Files.Single(f => f.SourceId == saved.SourceId);
                            if (saved != currentSource || file.RelativePath != document.RelativePath || file.ContentHash != info.ContentHash)
                                throw new CliIndexException("SOURCE_CHANGED_SINCE_STAGING");
                            manifest.Add(file.RelativePath, new(file.RelativePath, file, info.Text, false));
                            ReserveBytes(file.ByteLength);
                        }
                    }
                }
                using (PhaseMetrics.Measure("package.bind"))
                    CliPackageSource.Run(packageBatches, token, verify: false);
                foreach (var batch in packageBatches)
                {
                    packageInputs.UnionWith(batch.Inputs);
                    batch.Register();
                }
            }
            catch (PackageDocumentRegistrationException error)
            {
                throw new CliIndexException(error.Code, error.Message);
            }
            var sourceOffsets = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var key in reused)
            {
                foreach (var path in cached[key].Recipe.Sources)
                {
                    if (packageSources[key].Any(p => PathComparer.Equals(p.Path, path))) continue;
                    var captured = await Capture(path, "source");
                    var registered = documents.RegisterCaptured(captured.AbsolutePath, captured.File.ContentHash, captured.File.ByteLength);
                    sourceOffsets[registered.Id] = captured.HasBom ? 1 : 0;
                    manifest[captured.File.RelativePath] = captured with
                    { File = captured.File with { SourceId = registered.Id, Kind = "source" } };
                }
                foreach (var pair in generatedInfoByDocumentId.Where(p => p.Value.VariantKey == key))
                {
                    var file = previous!.Files.First(f => f.SourceId == pair.Key);
                    if (file.ContentHash != pair.Value.ContentHash)
                        file = file with { ContentHash = pair.Value.ContentHash, ByteLength = pair.Value.ByteLength,
                            Utf16Length = pair.Value.Text!.Length };
                    manifest[file.RelativePath] = new(file.RelativePath, file, pair.Value.Text!, false);
                    ReserveBytes(file.ByteLength);
                }
            }
            var sourceDirectories = new HashSet<string>(StringComparer.Ordinal);
            foreach (var input in inputs)
            {
                foreach (var tree in input.Compilation.SyntaxTrees)
                {
                    token.ThrowIfCancellationRequested();
                    if (documents.IsGeneratedTree(input.VariantId, tree))
                    {
                        var generated = documents.ResolveTreeDocument(input.VariantId, tree)!;
                        var info = generatedInfoByDocumentId[generated.Id];
                        if (tree.GetText(token).ToString() != info.Text)
                            throw new CliIndexException("SOURCE_CHANGED_SINCE_STAGING",
                                "Generated compilation text differs from the retained body.");
                        sourceOffsets[generated.Id] = 0;
                        if (manifest.TryGetValue(generated.RelativePath, out var prior))
                        {
                            if (prior.File.SourceId != generated.Id)
                                throw new CliIndexException("CLI_GENERATED_INPUT_UNSUPPORTED",
                                    "A generated virtual path collides with another input.");
                        }
                        else
                        {
                            manifest.Add(generated.RelativePath, new InputText(generated.RelativePath,
                                new(generated.Id, generated.RelativePath, IndexFileKinds.GeneratedSource,
                                    info.ContentHash, info.ByteLength, info.Text!.Length),
                                info.Text!, false));
                            ReserveBytes(info.ByteLength);
                        }
                        continue;
                    }
                    if (documents.IsPackageTree(input.VariantId, tree))
                    {
                        var package = documents.ResolveTreeDocument(input.VariantId, tree)!;
                        var info = packageInfoByDocumentId[package.Id];
                        if (tree.GetText(token).ToString() != info.Text[info.CompilationOffset..])
                            throw new CliIndexException("SOURCE_CHANGED_SINCE_STAGING", "Package compilation text differs from its retained body.");
                        sourceOffsets[package.Id] = info.CompilationOffset;
                        if (manifest.TryGetValue(package.RelativePath, out var prior))
                        {
                            if (prior.File.SourceId != package.Id)
                                throw new CliIndexException(PackageDocumentRegistrationException.PathCollision,
                                    $"Package '{info.PackageId}/{info.Version}/{info.RelativePath}' at CliIndexer collides with another input.");
                        }
                        else
                        {
                            manifest.Add(package.RelativePath, new InputText(package.RelativePath,
                                new(package.Id, package.RelativePath, IndexFileKinds.PackageSource,
                                    info.ContentHash, info.ByteLength, info.Text.Length), info.Text, false));
                            ReserveBytes(info.ByteLength);
                        }
                        continue;
                    }
                    if (string.IsNullOrWhiteSpace(tree.FilePath))
                        throw new CliIndexException("CLI_GENERATED_INPUT_UNSUPPORTED");
                    var source = CliPaths.Input(root, tree.FilePath, sourceDirectories);
                    if (!source.Exists)
                        throw new CliIndexException("CLI_GENERATED_INPUT_UNSUPPORTED",
                        "Every syntax input must be a verifiable physical file inside the selected root.");
                    var captured = await CaptureInput(source.FullName, "source");
                    var compilationText = tree.GetText(token).ToString();
                    var offset = compilationText == captured.Text ? 0
                        : captured.HasBom && compilationText == captured.Text[1..] ? 1 : -1;
                    if (offset < 0)
                        throw new CliIndexException("SOURCE_CHANGED_SINCE_STAGING", "Compilation text differs from the selected live input.");
                    var registered = documents.RegisterCaptured(captured.AbsolutePath, captured.File.ContentHash, captured.File.ByteLength);
                    if (sourceOffsets.TryGetValue(registered.Id, out var priorOffset) && priorOffset != offset)
                        throw new CliIndexException("CLI_SOURCE_COORDINATES_INCONSISTENT");
                    sourceOffsets[registered.Id] = offset;
                    if (registered.ByteLength != captured.File.ByteLength
                        || (registered.ContentHash != captured.File.ContentHash && captured.File.ByteLength != 0))
                        throw new CliIndexException("SOURCE_CHANGED_SINCE_STAGING");
                    manifest[captured.File.RelativePath] = captured with
                    { File = captured.File with { SourceId = registered.Id, Kind = "source" } };
                }
            }
            foreach (var directory in sourceDirectories) CliPaths.RejectLink(directory);
            var symbolParts = new ConcurrentDictionary<string, CliProjectReuse.Symbols>(StringComparer.Ordinal);
            var extractions = new ConcurrentDictionary<string, CliProjectReuse.Extraction>(StringComparer.Ordinal);
            foreach (var key in reused)
            {
                symbolParts[key] = cached[key].Extraction.Symbols;
                extractions[key] = cached[key].Extraction;
            }
            var rebind = new HashSet<string>();
            if (syncMode == "tier1b-cascade" && plan?.Changed is [var modified] && previous != null
                && previous.Files.SingleOrDefault(f => f.RelativePath == modified) is { Kind: "source", Utf16Length: { } size } priorSource
                && inputs.Where(i => cached[i.VariantId].Recipe.Sources.Contains(manifest[modified].AbsolutePath, PathComparer)).ToArray() is [var owner]
                && owner.Compilation.SyntaxTrees.SingleOrDefault(t => PathComparer.Equals(t.FilePath, manifest[modified].AbsolutePath)) is { } memberTree
                && OptionalParameterEdit.Find(memberTree, size, priorSource.ContentHash, token, constructors: true) is { } parameter
                && parameter.Verify(owner.Compilation.GetSemanticModel(memberTree), cached[owner.VariantId].ApiHash, token) is { } method
                && parameter.CanReuseCalls(owner.Compilation.GetSemanticModel(memberTree), method, token))
            {
                foreach (var input in inputs.Where(i => i != owner))
                {
                    var saved = cached[input.VariantId];
                    if (saved.Recipe.Variant.ErrorDiagnosticCount == 0 && saved.Generated.Length == 0 && saved.Extraction.Operations != null
                        && saved.Packages.Length == 0 && variants.Any(v => v.VariantKey == input.VariantId &&
                            v.ErrorDiagnosticCount == 0 && v.GeneratedDocumentCount == 0))
                        rebind.Add(input.VariantId);
                }
            }
            var work = inputs.OrderByDescending(input => input.Compilation.SyntaxTrees.Sum(t => (long)t.Length)).ToArray();
            await Parallel.ForEachAsync(work, token, (input, cancellation) =>
            {
                using var symbolMetrics = PhaseMetrics.Measure("collector.symbol-index");
                symbolParts[input.VariantId] = rebind.Contains(input.VariantId) ? cached[input.VariantId].Extraction.Symbols
                    : CliProjectReuse.CaptureSymbols(SymbolIndexBuilder.Build(documents, [input], cancellation));
                return ValueTask.CompletedTask;
            });
            var symbols = CliProjectReuse.CombineSymbols(symbolParts.Values, documents);
            var resolver = new SymbolResolver(loaded.DefiningVariantByAssembly)
            {
                ErrorFreeVariants = variants.Where(v => v.ErrorDiagnosticCount == 0).Select(v => v.VariantKey).ToHashSet(StringComparer.Ordinal),
                IndexedVariants = variants.Select(v => v.VariantKey).ToHashSet(StringComparer.Ordinal)
            };
            var localSourceEdit = syncMode == "tier1a-local" && plan != null &&
                plan.Changed.All(path => manifest.TryGetValue(path, out var current) && current.File.Kind == "source");
            var savedOperations = localSourceEdit && inputs.Length == 1
                ? cached[inputs[0].VariantId].Extraction : null;
            var priorHashes = savedOperations?.Operations == null && rebind.Count == 0 ? null :
                previous!.Files.Where(f => !f.Deleted).ToDictionary(f => f.SourceId, f => f.ContentHash);
            await Parallel.ForEachAsync(work, token, (input, cancellation) =>
            {
                using var collectorMetrics = PhaseMetrics.Measure("collector.declaration-operation");
                var collector = new OperationDependencyCollector(resolver, documents, symbols, loaded.Report.Profile.ProfileHash);
                var consumer = rebind.Contains(input.VariantId);
                var priorFacts = consumer ? cached[input.VariantId].Extraction : savedOperations;
                var collected = collector.CollectProject(input, cancellation, priorFacts?.Operations,
                    priorFacts?.Evidence, priorHashes, rebindOperations: consumer, savedCalls: priorFacts?.UnboundCalls);
                PhaseMetrics.Count("operations.trees-reused", collected.ReusedTrees);
                var ownEvidence = collected.Declarations.Concat(collected.Evidence).ToArray();
                extractions[input.VariantId] = new(symbolParts[input.VariantId], ownEvidence, collected.Stats, collected.Partition)
                    { DynamicSite = collected.DynamicSite, UnboundCalls = collected.UnboundCalls };
                return ValueTask.CompletedTask;
            });
            if (reused.Count > 0)
                afterPartialExtraction?.Invoke(inputs.Length, reused.Count);
            var projectMap = coldLoad?.Solution?.Projects.Where(p => p.Language == LanguageNames.CSharp).ToDictionary(p => SemanticLoader.VariantKeyFor(p, loadOptions));
            var canRefresh = localSourceEdit && previous?.SourceLayouts != null;
            CollectedEvidence[] evidence = [];
            var sites = new SymbolSites();
            var diagnosticExamples = new Dictionary<string, CollectedEvidence>();
            if (coldLoad is not null && !canRefresh)
            {
                var projection = Task.Run(ProjectGraph, token);
                var verification = packageBatches.Count == 0 ? Task.CompletedTask : Task.Run(() =>
                {
                    using var metric = PhaseMetrics.Measure("package.verify-staging");
                    VerifyPackages(token);
                }, token);
                await Task.WhenAll(projection, SaveRecipes(), verification);
                PackagesVerified = true;
                graph = await projection;
            }
            else
            {
                await SaveRecipes();
                if (ContentUpdate != null) return new([], ContentUpdate.Graph, [], []);
                graph = ProjectGraph();
            }

            HarnessGraphEnvelope ProjectGraph()
            {
                evidence = variants.SelectMany(v => extractions[v.VariantKey].Evidence).ToArray();
                var stats = extractions.Values.Aggregate(new OperationCollectionStats(0, 0, 0, 0), (sum, part) =>
                    new(checked(sum.BodiesScanned + part.Stats.BodiesScanned), checked(sum.UnresolvedOperations + part.Stats.UnresolvedOperations),
                        checked(sum.DynamicReferences + part.Stats.DynamicReferences), checked(sum.CandidateOnlySymbols + part.Stats.CandidateOnlySymbols)));
                using var metric = PhaseMetrics.Measure("graph.project");
                try
                {
                    return HarnessGraphProjector.Project(options.WorkspaceUuid, snapshotId, generation,
                        variants.All(v => v.ErrorDiagnosticCount == 0) && loaded.Report.UnresolvedReferences == 0 &&
                            !loaded.Report.Diagnostics.Any(d => d.Kind == "Failure")
                            ? HarnessCoverage.CompleteWithinScope : HarnessCoverage.Partial, projects, symbols, evidence, stats, token,
                        sourceOffsets.Where(p => p.Value == 1).Select(p => p.Key).ToHashSet(StringComparer.Ordinal),
                        manifest.Values.Where(i => i.File.Kind == "javascript")
                            .Select(i => new JavaScriptSource(i.File.SourceId, i.File.RelativePath, i.File.ContentHash, i.Text)), sites, diagnosticExamples);
                }
                catch (MemberIdentityCollisionException collision)
                {
                    throw CliIndexDiagnostics.Collision(collision);
                }
            }

            async Task SaveRecipes()
            {
                if (projectMap is null && coldLoad?.Recipes is null && cached.Count == 0) return;
                using var metrics = PhaseMetrics.Measure("collector.recipes");
                var built = new ConcurrentDictionary<string, CliProjectReuse.Cached>(StringComparer.Ordinal);
                await Parallel.ForEachAsync(work, token, (input, cancellation) =>
                {
                    var key = input.VariantId;
                    var variant = variants.First(v => v.VariantKey == key);
                    var recipe = projectMap is null
                        ? (coldLoad?.Recipes?[key] ?? cached[key].Recipe) with { Variant = variant }
                        : ProjectBuildRecipe.Capture(projectMap[key], variant, loadOptions);
                    recipe = recipe.WithSyntaxInputs(input.Compilation, generatedByVariant.GetValueOrDefault(key) ?? [], cancellation);
                    var (apiHash, contracts) = ApiSurface.Capture(input.Compilation.Assembly,
                        apiHashes?.GetValueOrDefault(key), cached.GetValueOrDefault(key), cancellation);
                    built[key] = new(recipe, apiHash,
                        (generatedByVariant.GetValueOrDefault(key) ?? []).Select(d => d with { Text = null }).ToArray(),
                        extractions[key], packagePaths.GetValueOrDefault(key), packageSources[key].ToArray())
                    {
                        Contracts = contracts
                    };
                    return ValueTask.CompletedTask;
                });
                var builds = variants.Select(v => reused.Contains(v.VariantKey) ? cached[v.VariantKey] : built[v.VariantKey]).ToList();
                var references = new ConcurrentDictionary<string, IndexReference>(PathComparer);
                if (warmed != null)
                    foreach (var reference in previous!.Projects.SelectMany(p => p.References))
                        references.TryAdd(Path.GetFullPath(reference.Path, root), reference);
                foreach (var (path, item) in referenceFiles)
                    references[path] = new(item.File.RelativePath, item.File.MtimeNs, item.File.ContentHash, item.File.ByteLength);
                recipes = CliProjectReuse.Store(builds, root, previous?.Projects, reused, path => references.GetOrAdd(path, p =>
                {
                    using var file = File.OpenRead(p);
                    return new(p, IncrementalSyncPlanner.Timestamp(p), Convert.ToHexStringLower(SHA256.HashData(file)), file.Length);
                }));
                external = builds.SelectMany(p => p.Recipe.Dependencies.Concat(p.Recipe.Additional.Where(a => !IsRazor(a))))
                    .Concat(packageInputs).Distinct(PathComparer).ToDictionary(p => p, IncrementalSyncPlanner.Timestamp, PathComparer);
                if (canRefresh)
                {
                    ContentUpdate = TryRefreshContent(options.WorkspaceUuid, previous!, manifest,
                        recipes, external, plan!.Changed, builds, cached, reused, snapshotId, generation, projects, symbols,
                        sourceOffsets, loaded.Compilations, token);
                    if (ContentUpdate != null)
                    {
                        deltaPaths = plan.Changed.ToHashSet(StringComparer.Ordinal);
                        return;
                    }
                }
                if (!scoped)
                    EditProofs = CollectEditProofs(builds, loaded.Compilations, manifest, previous, reused, loaded.Report.Profile.ProfileHash, token);
                if (warmed is not null)
                    foreach (var build in builds.Where(b => !reused.Contains(b.Recipe.Variant.VariantKey)))
                        deltaPaths.UnionWith(build.Recipe.Sources.Concat(build.Recipe.Additional)
                            .Select(p => Path.GetRelativePath(root, p).Replace('\\', '/')));
            }

            if (graph.Coverage != HarnessCoverage.CompleteWithinScope)
                coverageDiagnostic = CliIndexDiagnostics.Incomplete(loaded.Report, variants, graph.Diagnostics ?? [],
                    diagnosticExamples, extractions, symbols.Documents);
            diagnostics = (graph.Diagnostics ?? []).ToDictionary(d => d.Code, d => d.Count, StringComparer.Ordinal);
            var dataReads = extractions.Values.Sum(e => e.Stats.ProvenDataReads);
            if (dataReads > 0) diagnostics["cli.provenAnonymousDataReads"] = dataReads;
            diagnostics["cli.configurationInventoryUnverified"] = 1;
            diagnostics["cli.semanticVariantsLoaded"] = inputs.Length;
            if (warmed is not null)
                diagnostics["cli.semanticWorkspaceReused"] = 1;
            diagnostics["cli.projectCollectorsExtracted"] = inputs.Length - rebind.Count;
            if (reused.Count + rebind.Count > 0)
                diagnostics["cli.projectCollectorsReused"] = reused.Count + rebind.Count;
            foreach (var project in projects)
            {
                var variant = project.Id(options.WorkspaceUuid);
                diagnostics[(reused.Contains(project.Key) || rebind.Contains(project.Key) ? "cli.projectReused." : "cli.projectExtracted.") + variant] = 1;
            }
            if (loaded.Report.Diagnostics.Count != 0)
                diagnostics["cli.loaderDiagnostics"] = loaded.Report.Diagnostics.Count;
            if (scoped)
                diagnostics["cli.explicitlySelectedProjects"] = selectedPaths.Count;
            if (loaded.Report.Limitations.Count != 0)
                diagnostics["cli.loaderLimitations"] = loaded.Report.Limitations.Count;
            var generatorErrors = variants.Sum(v => v.GeneratorErrorCount);
            if (generatorErrors != 0)
                diagnostics["cli.generatorErrors"] = generatorErrors;
            var compilerErrors = variants.Sum(v => v.ErrorDiagnosticCount) - generatorErrors;
            if (compilerErrors != 0)
                diagnostics["cli.compilerErrors"] = compilerErrors;
            graph = graph with
            {
                Diagnostics = Array.AsReadOnly(diagnostics.OrderBy(d => d.Key, StringComparer.Ordinal)
                .Select(d => new HarnessGraphDiagnostic(d.Key, d.Value)).ToArray())
            };

            PhaseMetrics.Count("projects.extracted", inputs.Length - rebind.Count);
            PhaseMetrics.Count("projects.reused", reused.Count + rebind.Count);
            PhaseMetrics.Count("projects.operations-rebound", rebind.Count);
            using (PhaseMetrics.Measure("catalog.build"))
                catalogSymbols = MakeCatalog(graph, sites, symbols, evidence, manifest.Values.Where(i => i.File.Kind == "project")
                    .ToDictionary(i => i.File.SourceId, i => i.File.RelativePath, StringComparer.Ordinal));
            classification = Classify(sites, symbols, variants);
            EncodedCallerHints = CallerHints.Encode(graph.Coverage, variants.SelectMany(v =>
                extractions[v.VariantKey].UnboundCalls.Select(c =>
                    new CallHint(c.Name, c.Path, c.Line, c.Column, c.Dynamic, c.Test || v.Kind == "test"))));
            if (warmed is not null)
            {
                deltaPaths.UnionWith(previous!.Files.Where(f => f.Kind == IndexFileKinds.GeneratedSource).Select(f => f.RelativePath));
                deltaPaths.UnionWith(manifest.Values.Where(i => i.File.Kind is IndexFileKinds.GeneratedSource or "markdown")
                    .Select(i => i.File.RelativePath));
            }
            return new(classification, graph, catalogSymbols, diagnostics);
        }

        private async Task CaptureReference(PortableExecutableReference reference, string path)
        {
            path = InsideRoot(root, path);
            var module = reference.GetMetadata() switch
            {
                AssemblyMetadata assembly when assembly.GetModules() is [var single] => single,
                ModuleMetadata single => single,
                _ => throw new CliIndexException("CLI_REFERENCE_INPUT_UNSUPPORTED",
                    "A selected workspace assembly has multiple modules.")
            };
            var moduleVersion = module.GetModuleVersionId();
            if (referenceFiles.TryGetValue(path, out var existing))
            {
                if (existing.ModuleVersion != moduleVersion)
                    throw new CliIndexException("SOURCE_CHANGED_SINCE_STAGING");
                return;
            }
            var relative = Path.GetRelativePath(root, path).Replace('\\', '/');
            IndexSnapshotValidator.ValidateRelativePath(relative);
            using var stream = File.OpenRead(path);
            using var readMetrics = PhaseMetrics.ObserveRead(PhaseMetrics.ReadCategory.Workspace, stream);
            var bytes = stream.Length;
            if (bytes > IndexSnapshotValidator.MaximumInputFileBytes)
                throw CliIndexDiagnostics.Budget("file-bytes", IndexSnapshotValidator.MaximumInputFileBytes, bytes);
            ReserveBytes(bytes);
            var content = new byte[checked((int)bytes)];
            await stream.ReadExactlyAsync(content, token);
            if (stream.ReadByte() != -1 || stream.Length != bytes)
                throw new CliIndexException("SOURCE_CHANGED_SINCE_STAGING");
            using var diskModule = ModuleMetadata.CreateFromStream(new MemoryStream(content, writable: false));
            if (diskModule.GetModuleVersionId() != moduleVersion)
                throw new CliIndexException("SOURCE_CHANGED_SINCE_STAGING");
            var hash = Convert.ToHexStringLower(SHA256.HashData(content));
            RejectLinks(path);
            referenceFiles.Add(path, (new("cli-reference:" + relative, relative, "reference", hash, bytes, null) { MtimeNs = IncrementalSyncPlanner.Timestamp(path) }, moduleVersion));
        }
    }

    private static IReadOnlyList<MarkdownSymbolCandidate> MakeCatalog(HarnessGraphEnvelope graph, SymbolSites sites, SymbolIndex index,
        IReadOnlyList<CollectedEvidence> evidence, IReadOnlyDictionary<string, string> projectPaths)
    {
        var bySymbol = sites.ToLookup(s => s.Key, s => s.Site, StringComparer.Ordinal);
        var projects = graph.Variants.ToDictionary(v => v.Id, v => projectPaths[v.ProjectId], StringComparer.Ordinal);
        var types = index.Types.ToDictionary(t => t.Id, StringComparer.Ordinal);
        var namespaces = index.Namespaces.ToDictionary(n => n.Id, n => n.Name, StringComparer.Ordinal);
        var externalIds = graph.Nodes.Where(n => n.Kind == HarnessNodeKind.ExternalSymbol)
            .Select(n => n.Id).ToHashSet(StringComparer.Ordinal);
        var workspaceUuid = Guid.ParseExact(graph.WorkspaceId[3..], "N");
        var result = new List<MarkdownSymbolCandidate>();
        foreach (var type in index.Types)
            Add(type.Id, type.FullName, type.Name, type.DocumentationId, type.NamespaceId is { } ns ? namespaces.GetValueOrDefault(ns) : "");
        foreach (var member in index.Members)
        {
            var type = types[member.TypeId];
            Add(member.Id, type.FullName + "." + member.Name, member.Name, member.DocumentationId,
                type.NamespaceId is { } ns ? namespaces.GetValueOrDefault(ns) : "");
        }

        (string Legacy, string Assembly, string Signature, string Name)? previous = null;
        var external = evidence.Where(e => e.TargetIsExternal && e.TargetSymbol is not null)
            .Select(e => e.TargetSymbol!)
            .Distinct<HarnessTargetSymbol>(ReferenceEqualityComparer.Instance)
            .Distinct();
        foreach (var symbol in external.OrderBy(s => s.LegacyTypeId, StringComparer.Ordinal).ThenBy(s => s.LegacyMemberId, StringComparer.Ordinal))
        {
            var typeName = symbol.TypeName.StartsWith("global::", StringComparison.Ordinal) ? symbol.TypeName[8..] : symbol.TypeName;
            var identity = (symbol.LegacyTypeId, symbol.AssemblyIdentity, symbol.TypeCanonicalSignature, typeName);
            if (previous != identity)
            {
                previous = identity;
                var shortName = typeName.Split('.').Last().Split('<')[0];
                var docId = symbol.TypeCanonicalSignature.StartsWith("doc:", StringComparison.Ordinal)
                    ? symbol.TypeCanonicalSignature[4..] : null;
                if (bySymbol.Contains(symbol.LegacyTypeId))
                    Add(symbol.LegacyTypeId, typeName, shortName, docId, null);
                else
                {
                    var typeId = HarnessIdentity.ExternalSymbolId(workspaceUuid,
                        symbol.AssemblyIdentity, "type", symbol.TypeCanonicalSignature);
                    if (externalIds.Contains(typeId))
                        result.Add(new(typeId, typeName, shortName, docId));
                }
            }
            if (symbol.LegacyMemberId is { } member)
            {
                var documentationId = symbol.CanonicalSignature.Split('|', 2)[0];
                Add(member, typeName + "." + symbol.Name, symbol.Name,
                    documentationId.Length > 2 && documentationId[1] == ':' ? documentationId : null, null);
            }
        }
        return Array.AsReadOnly(result.Distinct().ToArray());

        void Add(string key, string fullName, string shortName, string? documentationId, string? ns)
        {
            foreach (var occurrence in bySymbol[key])
            {
                var locations = occurrence.Declarations ?? (occurrence.Location is { } primary ? [primary] : []);
                if (locations.Count == 0)
                    result.Add(new(occurrence.LogicalSymbolId, fullName, shortName, documentationId,
                    projects[occurrence.VariantId], ns, occurrence.VariantId));
                else
                    foreach (var location in locations)
                        result.Add(new(occurrence.LogicalSymbolId, fullName, shortName, documentationId,
                            projects[occurrence.VariantId], ns, occurrence.VariantId, location.SourceId));
            }
        }
    }

    private static Dictionary<string, SearchSymbol> Classify(SymbolSites sites, SymbolIndex symbols,
        IEnumerable<ProjectVariantInfo> variants)
    {
        var testVariants = variants.Where(v => v.Kind == "test").Select(v => v.VariantKey).ToHashSet();
        var typeById = symbols.Types.ToDictionary(t => t.Id);
        var attributes = symbols.Types.ToDictionary(t => t.Id, t => new SearchSymbol(testVariants.Contains(t.ProjectVariantId),
            t.Kind == "interface", t.Accessibility == "public", t.FullName));
        foreach (var member in symbols.Members)
            attributes[member.Id] = new(testVariants.Contains(member.ProjectVariantId),
                typeById.TryGetValue(member.TypeId, out var parent) && parent.Kind == "interface", false, member.Signature);
        return sites.Where(s => attributes.ContainsKey(s.Key)).GroupBy(s => s.Site.LogicalSymbolId)
            .ToDictionary(g => g.Key, g =>
            {
                if (g.Count() == 1) return attributes[g.First().Key];
                var group = g.Select(r => attributes[r.Key]).ToArray();
                return new SearchSymbol(group.All(s => s.Test), group.All(s => s.Contract), group.Any(s => s.Public),
                    string.Join(" ", group.Select(s => s.Signature).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)));
            });
    }
}
