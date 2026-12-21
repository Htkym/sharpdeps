namespace SharpDeps.Cli;

using System.Security.Cryptography;
using SharpDeps.Analysis.Contracts;
using SharpDeps.Analysis.Roslyn;
using SharpDeps.Analysis.Roslyn.Evidence;
using SharpDeps.Analysis.Roslyn.Symbols;
using SharpDeps.Index;

internal static class CliProjectReuse
{
    internal static bool IsExecutionDiagnostic(string code) => code is "cli.semanticVariantsLoaded" or "cli.semanticWorkspaceReused"
        or "cli.projectCollectorsExtracted" or "cli.projectCollectorsReused"
        || code.StartsWith("cli.projectExtracted.", StringComparison.Ordinal)
        || code.StartsWith("cli.projectReused.", StringComparison.Ordinal);
    internal sealed record Symbols(IndexedNamespace[] Namespaces, IndexedType[] Types,
        IndexedMember[] Members, bool HasTopLevelStatements);
    internal sealed record Extraction(Symbols Symbols, CollectedEvidence[] Evidence, OperationCollectionStats Stats,
        OperationPartition? Operations = null);
    internal sealed record PackageInput(string Path, string SourceId, string EvidenceHash, int Offset);
    internal sealed record Cached(ProjectBuildRecipe Recipe, byte[] ApiHash,
        GeneratedSourceDocumentInfo[] Generated, Extraction Extraction,
        CliPackageSource.RestorePaths? RestorePaths, PackageInput[] Packages)
    {
        internal bool Rebound { get; init; }
    }

    internal static ProjectCache.Header[] ReadHeaders(IndexSnapshot previous, string root, CancellationToken token)
    {
        var saved = new List<ProjectCache.Header>();
        var decoded = previous.Projects.AsParallel().AsOrdered().WithCancellation(token)
            .Select(p => (Project: p, Variants: ProjectCache.Headers(p.BuildCache, token)));
        foreach (var (project, variants) in decoded)
        {
            if (variants is not { Length: > 0 })
                throw new InvalidDataException("Missing project recipe.");
            var path = CliPaths.InRoot(root, project.Path);
            foreach (var variant in variants)
            {
                if (variant is not { ApiHash.Length: 32, Recipe.Variant: { } info, Recipe.Settings: not null, Generated: not null, Packages: not null }
                    || !CliPaths.SamePath(info.ProjectPath, path) || string.IsNullOrEmpty(info.VariantKey))
                    throw new InvalidDataException("Invalid project recipe.");
                saved.Add(variant);
            }
        }
        if (saved.Count != previous.Graph.Variants.Count ||
            !saved.SelectMany(c => c.Packages).Select(p => p.SourceId).Order(StringComparer.Ordinal)
                .SequenceEqual(previous.StoredPackageBodies.Select(b => b.SourceId).Order(StringComparer.Ordinal)))
            throw new InvalidDataException("Incomplete project recipe.");
        return saved.ToArray();
    }

    internal static Dictionary<string,Cached> Read(IndexSnapshot previous, CancellationToken token)
        => previous.Projects.AsParallel().AsOrdered().WithCancellation(token)
            .SelectMany(p => ProjectCache.Decode(p.BuildCache, token))
            .Select(project => previous.ReboundSources is { } hashes ? Rebind(project, hashes) : project)
            .ToDictionary(v => v.Recipe.Variant.VariantKey);

    internal static Cached Rebind(Cached project, IReadOnlyDictionary<string,string> hashes)
    {
        var evidence = project.Extraction.Evidence;
        for (var i = 0; i < evidence.Length; i++)
        {
            var fact = evidence[i];
            if (!hashes.TryGetValue(fact.Evidence.DocumentId, out var hash) || hash == fact.Evidence.SourceContentHash) continue;
            if (ReferenceEquals(evidence, project.Extraction.Evidence)) evidence = evidence.ToArray();
            evidence[i] = fact with { Evidence = fact.Evidence with { SourceContentHash = hash } };
        }
        return ReferenceEquals(evidence, project.Extraction.Evidence) ? project :
            project with { Rebound = true, Extraction = project.Extraction with { Evidence = evidence } };
    }

    internal static Symbols RefreshSymbols(Symbols previous, SymbolIndex current, IReadOnlySet<string> changed)
    {
        var replaced = current.Types.Select(t => t.Id).ToHashSet();
        foreach (var type in previous.Types)
            if (type.Declarations.Any(d => changed.Contains(d.RelativePath))) replaced.Add(type.Id);
        return new(current.Namespaces.Concat(previous.Namespaces).DistinctBy(n => n.Id).ToArray(),
            current.Types.Concat(previous.Types.Where(t => !replaced.Contains(t.Id))).ToArray(),
            current.Members.Concat(previous.Members.Where(m => !replaced.Contains(m.TypeId))).ToArray(),
            current.Summary.HasTopLevelStatements);
    }

    internal static IndexProject[] Store(IEnumerable<Cached> projects, string root,
        IReadOnlyList<IndexProject>? previous, IReadOnlySet<string> reused, Func<string,IndexReference> reference)
    {
        var saved = previous?.ToDictionary(p => p.Path, StringComparer.Ordinal);
        var groups = projects.GroupBy(c => c.Recipe.Variant.ProjectPath).ToArray();
        var result = new IndexProject[groups.Length];
        Parallel.For(0, groups.Length, static () => new MemoryStream(), (i, _, buffer) =>
        {
            result[i] = Encode(groups[i], buffer);
            return buffer;
        }, static buffer => buffer.Dispose());
        return result;

        IndexProject Encode(IGrouping<string, Cached> group, MemoryStream buffer)
        {
            var relative = Path.GetRelativePath(root, group.Key).Replace('\\', '/');
            if (saved != null && group.All(c => !c.Rebound && reused.Contains(c.Recipe.Variant.VariantKey)) &&
                saved.TryGetValue(relative, out var retained)) return retained;
            var variants = group.OrderBy(c => c.Recipe.Variant.VariantKey, StringComparer.Ordinal).ToArray();
            var api = variants.Length == 1 ? variants[0].ApiHash : SHA256.HashData(variants.SelectMany(v => v.ApiHash).ToArray());
            var assets = Path.Combine(Path.GetDirectoryName(group.Key)!, "obj", "project.assets.json");
            return new IndexProject(Path.GetFileNameWithoutExtension(group.Key),
                relative,
                string.Join(";", variants.Select(v => v.Recipe.Variant.TargetFramework)),
                FileHash(group.Key), File.Exists(assets) ? FileHash(assets) : [],
                api, ProjectCache.Encode(variants, buffer))
            {
                References = variants.SelectMany(v => v.Recipe.References).Select(r => r.Path)
                    .Distinct(StringComparer.Ordinal).Select(reference).ToArray()
            };
        }

        static byte[] FileHash(string path)
        {
            using var input = File.OpenRead(path);
            return SHA256.HashData(input);
        }
    }

    internal static Symbols CaptureSymbols(SymbolIndex symbols) => new(
        symbols.Namespaces.ToArray(), symbols.Types.ToArray(), symbols.Members.ToArray(), symbols.Summary.HasTopLevelStatements);

    internal static SymbolIndex CombineSymbols(IEnumerable<Symbols> parts, SourceDocumentRegistry documents, int variantCount)
        => CombineSymbols(parts, documents.Documents, variantCount);

    internal static SymbolIndex CombineSymbols(IEnumerable<Symbols> parts, IReadOnlyList<SourceDocument> documents, int variantCount)
    {
        var all = parts.ToArray();
        var namespaces = all.SelectMany(p => p.Namespaces).OrderBy(n => n.ProjectVariantId, StringComparer.Ordinal)
            .ThenBy(n => n.Name, StringComparer.Ordinal).ToArray();
        var types = all.SelectMany(p => p.Types).OrderBy(t => t.Id, StringComparer.Ordinal).ToArray();
        var members = all.SelectMany(p => p.Members).OrderBy(m => m.Id, StringComparer.Ordinal).ToArray();
        return new(namespaces, types, members, documents, SymbolPositionIndex.Build(types),
            new(variantCount, namespaces.Length, types.Length, members.Length, types.Count(t => t.IsPartial),
                types.Count(t => t.IsNested), types.Count(t => t.IsFileLocal), types.Count(t => t.IsGeneric),
                all.Any(p => p.HasTopLevelStatements)));
    }
}
