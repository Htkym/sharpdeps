namespace SharpDeps.Cli;

using Microsoft.CodeAnalysis.CSharp;
using NuGet.Frameworks;
using NuGet.Packaging;
using System.Collections.Immutable;
using System.IO.Compression;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

internal sealed partial class ImpactAnalysis
{
    private readonly Dictionary<(string Repo, int Symbol), SnapshotChange> affected = [];
    private readonly Dictionary<(string Repo, string Project, string Assembly, string Tfm), (ModuleIdentity Module, Dictionary<string, ApiSurface> Api)> archives = [];

    internal void ComparePackage(string package, string? archive, string? project, string? tfm, bool includeUsages)
    {
        var local = views[0];
        var provider = local.Frame;
        if (views.Count == 1 && archive == null) throw new CliFailure("REPOSITORY_REQUIRED", 2);
        var consumers = archive != null ? views : views.Skip(1);
        foreach (var consumer in consumers)
        {
            var frame = consumer.Frame;
            var found = false;
            foreach (var group in frame.Symbols.Index().Where(p =>
                {
                    var m = frame.Module(p.Item);
                    return m.External && string.Equals(m.PackageId, package, StringComparison.OrdinalIgnoreCase) &&
                        (tfm == null || m.Tfm == tfm) && (archive == null || project == null || m.Project == project);
                }).GroupBy(p => p.Item.Module))
            {
                token.ThrowIfCancellationRequested();
                found = true;
                var current = frame.Modules[group.Key];
                var candidates = provider.Modules.Index().Where(p => !p.Item.External && p.Item.Name == current.Name &&
                    p.Item.Tfm == current.Tfm && (project == null || project == p.Item.Project) &&
                    string.Equals(p.Item.PackageId, package, StringComparison.OrdinalIgnoreCase)).ToArray();
                if (archive == null && candidates.Length != 1)
                {
                    unresolved.Add($"{consumer.Name}:{current.Tfm}:{current.Name}:candidate-{(candidates.Length > 1 ? "ambiguous" : "not-analyzed")}");
                    continue;
                }
                if (consumer.Stale || local.Stale || provider.PartialReasons.Contains("declaration-replay-unavailable") ||
                    provider.PartialReasons.Any(r => r.StartsWith("cli.compilerErrors=", StringComparison.Ordinal) ||
                        r.StartsWith("cli.generatorErrors=", StringComparison.Ordinal)))
                {
                    unresolved.Add($"{consumer.Name}:{current.Tfm}:contract-unavailable");
                    continue;
                }
                var supplied = archive == null ? default : ReadArchive(archive, consumer, current);
                var module = archive == null ? candidates[0].Item : supplied.Module;
                var published = archive == null ? provider.Symbols.Where(s => s.Module == candidates[0].Index && s.Contract != null)
                    .ToLookup(s => s.DocId) : null;
                foreach (var (index, api) in group)
                {
                    if (api.Contract == null || current.BinaryHash == null || api.DocId.Length < 3 || api.DocId[1] != ':')
                    {
                        unresolved.Add($"{consumer.Name}:{current.Tfm}:current-api-not-verified:{api.DocId}");
                        continue;
                    }
                    ApiSurface? after = null;
                    SourceSite? site = null;
                    string? key = null;
                    if (published != null)
                    {
                        var hits = published[api.DocId].ToArray();
                        if (hits.Length > 1)
                        {
                            unresolved.Add($"{consumer.Name}:{current.Tfm}:ambiguous-api:{api.DocId}");
                            continue;
                        }
                        if (hits is [var symbol])
                        {
                            site = symbol.Sites.FirstOrDefault();
                            key = symbol.Key;
                            after = new(symbol.Name, symbol.Kind, symbol.Signature, symbol.Contract!, symbol.Defaults);
                        }
                    }
                    else after = supplied.Api!.GetValueOrDefault(api.DocId);
                    var change = after == null ? "removed" : api.Signature != after.Signature || api.Contract != after.Contract
                        ? "signatureChanged" : api.Defaults != after.Defaults ? "defaultChanged" : null;
                    if (change == null) continue;
                    var uses = consumer.Incoming[index].Where(IsStatic).ToArray();
                    if (uses.Length == 0) continue;
                    var original = uses[0].Site.Evidence(consumer.Name, current.Tfm, api.Key);
                    var location = site != null ? site.Evidence(local.Name, module.Tfm, key!) : original;
                    var (source, binary) = SnapshotDiffEngine.Compatibility(change);
                    if (change == "signatureChanged" && api.Signature != after?.Signature) source = binary = "breaking";
                    if (change == "removed" && api.DocId.StartsWith("M:", StringComparison.Ordinal))
                    {
                        var method = api.DocId.Split('(', 2)[0];
                        var ids = published?.Select(p => p.Key) ?? supplied.Api!.Keys;
                        if (ids.Any(id => id == method || id.StartsWith(method + "(", StringComparison.Ordinal))) source = "review";
                    }
                    var diff = new SnapshotChange("packageApi", change, api.Name, api.DocId, api.Defaults ?? api.Contract,
                        after?.Defaults ?? after?.Contract, site?.Resolution ?? ResolutionKind.VerifiedStatic, location,
                        source, binary, original) { CurrentResolved = current, CandidateApi = module };
                    affected[(consumer.Name, index)] = diff;
                    changes.Add(diff);
                    if (includeUsages) Usages.AddRange(uses.Select(edge => Usage(consumer, edge, api, diff)));
                }
            }
            if (!found) unresolved.Add($"{consumer.Name}:{package}:no-bound-usage");
        }
    }

    private static bool IsStatic(SnapshotLink link) => link.Resolution is ResolutionKind.VerifiedStatic or ResolutionKind.GeneratedMapped;

    private static ImpactItem Usage(AnalysisView consumer, SnapshotLink edge, SnapshotSymbol api, SnapshotChange? change)
        => At(consumer, consumer.Frame.Symbols[edge.From], edge.Site, edge.Kind, edge.Resolution, target: api.Name)
            with { Change = change, Signature = api.Signature, CurrentResolved = consumer.Frame.Module(api) };

    private void Join(AnalysisView consumer, int[] seeds, string query, string? package, string? tfm, string? project)
    {
        var source = views[0].Frame;
        var target = consumer.Frame;
        var matches = new List<int>();
        var verified = false;
        var candidates = seeds.Select(id => source.Symbols[id].DocId).Append(query).Distinct()
            .SelectMany(doc => consumer.ExternalSymbols[doc]);
        if (package != null && seeds.Length == 0 && query.Length == 64)
            candidates = candidates.Concat(affected.Keys.Where(k => k.Repo == consumer.Name && target.Symbols[k.Symbol].Key == query)
                .Select(k => k.Symbol));
        foreach (var index in candidates)
        {
            token.ThrowIfCancellationRequested();
            var used = target.Symbols[index];
            var resolved = target.Module(used);
            if (!resolved.External || resolved.PackageId == null || resolved.BinaryHash == null || used.DocId.Length < 3 || used.DocId[1] != ':')
                continue;
            var change = affected.GetValueOrDefault((consumer.Name, index));
            if (tfm != null && tfm != resolved.Tfm || project != null && project != resolved.Project ||
                package != null && (change == null || !string.Equals(package, resolved.PackageId, StringComparison.OrdinalIgnoreCase))) continue;
            var exact = seeds.Any(id =>
            {
                var candidate = source.Symbols[id];
                var module = source.Module(candidate);
                return candidate.Scope == null && string.Equals(module.PackageId, resolved.PackageId, StringComparison.OrdinalIgnoreCase) &&
                    module.Name == resolved.Name && module.Tfm == resolved.Tfm && candidate.DocId == used.DocId &&
                    (candidate.Signature == used.Signature || change != null);
            });
            if (!exact && !(seeds.Length == 0 && change != null && (used.DocId == query || used.Key == query))) continue;
            if (change != null && seeds.Length == 0)
                items.Add((0, new("change", used.Name, change.ResolutionKind, change.EvidenceSpan, Change: change)));
            foreach (var edge in consumer.Incoming[index].Where(IsStatic))
            {
                verified = true;
                if (!Matches(edge.Kind)) continue;
                var item = Usage(consumer, edge, used, change);
                items.Add((consumer.Frame.Symbols[edge.From].Test ? 2 : 1, item));
                matches.Add(edge.From);
            }
        }
        if (!verified && package == null) unresolved.Add($"{consumer.Name}:no-verified-match");
        if (matches.Count > 0) Walk(consumer, matches, 1);
    }

    private (ModuleIdentity Module, Dictionary<string, ApiSurface> Api) ReadArchive(string path, AnalysisView consumer, ModuleIdentity resolved)
    {
        var cacheKey = (consumer.Name, resolved.Project, resolved.Name, resolved.Tfm);
        if (archives.TryGetValue(cacheKey, out var prior)) return prior;
        var fileName = CliPaths.InRoot(views[0].Workspace.Root, path);
        if (!path.EndsWith(".nupkg", StringComparison.OrdinalIgnoreCase)) throw new CliFailure("PACKAGE_INVALID", 2);
        using var file = WorkspaceFile.OpenRead(fileName);
        if (file.Length > IndexSnapshotValidator.MaximumInputTotalBytes) throw new CliFailure("PACKAGE_INVALID", 2);
        using var zip = new ZipArchive(file, ZipArchiveMode.Read, leaveOpen: true);
        if (zip.Entries.Count > 32768 || zip.Entries.Any(e => e.Length > IndexSnapshotValidator.MaximumInputTotalBytes ||
            e.FullName.EndsWith(".nuspec", StringComparison.OrdinalIgnoreCase) && e.Length > 1024 * 1024))
            throw new CliFailure("PACKAGE_INVALID", 2);
        using var reader = new PackageArchiveReader(zip);
        var package = reader.NuspecReader;
        var id = package.GetId();
        if (!string.Equals(id, resolved.PackageId, StringComparison.OrdinalIgnoreCase))
            throw new CliFailure("PACKAGE_ID_MISMATCH", 2);
        var target = NuGetFramework.ParseFolder(resolved.Tfm);
        var reducer = new FrameworkReducer();
        foreach (var kind in new[] { "ref", "lib" })
        {
            var paths = zip.Entries.Select(entry => (Entry: entry, Parts: entry.FullName.Split('/')))
                .Where(p => p.Parts.Length == 3 && p.Parts[0] == kind).ToArray();
            var nearest = reducer.GetNearest(target, paths.Select(p => NuGetFramework.ParseFolder(p.Parts[1])).Distinct());
            if (nearest == null) continue;
            var images = paths.Where(p => NuGetFramework.ParseFolder(p.Parts[1]).Equals(nearest) &&
                string.Equals(p.Parts[2], resolved.Name + ".dll", StringComparison.OrdinalIgnoreCase)).ToArray();
            if (images.Length != 1) throw new CliFailure("PACKAGE_ASSEMBLY_MISSING", 4);
            using var input = images[0].Entry.Open();
            var bytes = new byte[checked((int)images[0].Entry.Length)];
            input.ReadExactly(bytes);
            using var pe = new PEReader(ImmutableArray.Create(bytes));
            var metadata = pe.GetMetadataReader();
            var mvid = metadata.GetGuid(metadata.GetModuleDefinition().Mvid);
            var reference = MetadataReference.CreateFromImage(bytes);
            using var index = IndexReader.Open(consumer.Workspace.IndexPath, consumer.Id, token);
            var saved = index.ReadProjects(token, resolved.Project).Single();
            var recipe = ProjectCache.Headers(saved.BuildCache, token).Single(h => h.Recipe.Variant.TargetFramework == resolved.Tfm).Recipe;
            var files = saved.References.ToDictionary(r => Path.GetFullPath(r.Path, consumer.Workspace.Root));
            var dependencies = new List<MetadataReference> { reference };
            var external = index.ExternalInputs;
            foreach (var dependency in recipe.References)
            {
                token.ThrowIfCancellationRequested();
                var dll = dependency.Path;
                if (!files.TryGetValue(dll, out var proof) || !external.ContainsKey(dll) ||
                    !Path.IsPathFullyQualified(dll) || dll.StartsWith(@"\\", StringComparison.Ordinal) || dll.StartsWith("//", StringComparison.Ordinal))
                    throw new CliFailure("PACKAGE_REFERENCE_UNVERIFIED", 4);
                if (proof.ContentHash == resolved.BinaryHash) continue;
                CliPaths.RejectLinks(dll);
                using var stream = WorkspaceFile.OpenRead(dll);
                if (!SHA256.HashData(stream).AsSpan().SequenceEqual(Convert.FromHexString(proof.ContentHash)))
                    throw new CliFailure("PACKAGE_REFERENCE_UNVERIFIED", 4);
                dependencies.Add(MetadataReference.CreateFromFile(dll).WithAliases(dependency.Aliases).WithEmbedInteropTypes(dependency.EmbedInteropTypes));
            }
            var compilation = CSharpCompilation.Create("SharpDeps.Package", references: dependencies);
            if (compilation.GetAssemblyOrModuleSymbol(reference) is not IAssemblySymbol assembly || assembly.Name != resolved.Name)
                throw new CliFailure("PACKAGE_ASSEMBLY_MISMATCH", 4);
            var module = new ModuleIdentity(images[0].Entry.FullName, assembly.Name, resolved.Tfm, id,
                package.GetMetadataValue("version"), Convert.ToHexStringLower(SHA256.HashData(bytes)), assembly.Identity.ToString(), mvid.ToString("D"));
            return archives[cacheKey] = (module, ApiSurface.Read(assembly, token));
        }
        throw new CliFailure("PACKAGE_TFM_NOT_FOUND", 4);
    }
}
