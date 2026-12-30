namespace SharpDeps.Cli;

using Microsoft.CodeAnalysis.CSharp;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

internal sealed class PackageReferences
{
    private readonly Dictionary<(string Path, string Hash), PortableExecutableReference> images = [];

    internal CSharpCompilation Bind(string root, IndexProject saved, ProjectBuildRecipe recipe,
        IReadOnlyDictionary<string, long> external, CancellationToken token, MetadataReference? replacement = null, string? replacedHash = null)
    {
        var files = saved.References.ToDictionary(r => Path.GetFullPath(r.Path, root), DesignTimeSolution.PathComparer);
        var dependencies = new List<MetadataReference>(recipe.References.Length + 1);
        if (replacement != null) dependencies.Add(replacement);
        foreach (var dependency in recipe.References)
        {
            token.ThrowIfCancellationRequested();
            var dll = dependency.Path;
            if (!files.TryGetValue(dll, out var proof) || !external.ContainsKey(dll) ||
                !Path.IsPathFullyQualified(dll) || dll.StartsWith(@"\\", StringComparison.Ordinal) || dll.StartsWith("//", StringComparison.Ordinal))
                throw new CliFailure("PACKAGE_REFERENCE_UNVERIFIED", 4);
            if (proof.ContentHash == replacedHash) continue;
            CliPaths.RejectLinks(dll);
            using var stream = WorkspaceFile.OpenRead(dll);
            if (stream.Length != proof.ByteLength || stream.Length > IndexSnapshotValidator.MaximumInputTotalBytes)
                throw new CliFailure("PACKAGE_REFERENCE_UNVERIFIED", 4);
            var key = (dll, proof.ContentHash);
            if (!images.TryGetValue(key, out var reference))
            {
                var image = GC.AllocateUninitializedArray<byte>(checked((int)stream.Length));
                stream.ReadExactly(image);
                if (!SHA256.HashData(image).AsSpan().SequenceEqual(Convert.FromHexString(proof.ContentHash)))
                    throw new CliFailure("PACKAGE_REFERENCE_UNVERIFIED", 4);
                images[key] = reference = MetadataReference.CreateFromImage(ImmutableCollectionsMarshal.AsImmutableArray(image), filePath: dll);
            }
            else if (!SHA256.HashData(stream).AsSpan().SequenceEqual(Convert.FromHexString(proof.ContentHash)))
                throw new CliFailure("PACKAGE_REFERENCE_UNVERIFIED", 4);
            dependencies.Add(reference.WithAliases(dependency.Aliases).WithEmbedInteropTypes(dependency.EmbedInteropTypes));
        }
        return CSharpCompilation.Create("SharpDeps.Package", references: dependencies);
    }
}

internal sealed record ApiSurface(string Name, string Kind, string Signature, string Contract, string? Defaults, string? Owner = null)
{
    private static readonly SymbolDisplayFormat WithoutDefaults = PublicApiHashBuilder.Format(SymbolDisplayPropertyStyle.NameOnly).WithParameterOptions(
            PublicApiHashBuilder.Signature.ParameterOptions & ~SymbolDisplayParameterOptions.IncludeDefaultValue);

    internal static (byte[] Hash, KeyValuePair<string, ApiSurface>[] Contracts) Capture(IAssemblySymbol assembly,
        byte[]? hash, CliProjectReuse.Cached? previous, CancellationToken token)
    {
        if (hash != null && previous?.Contracts != null && hash.AsSpan().SequenceEqual(previous.ApiHash))
            return (hash, previous.Contracts);
        var api = Read(assembly, token, hash == null, out var computed);
        return (hash ?? computed!, api.ToArray());
    }

    internal static Dictionary<string, ApiSurface> Read(IAssemblySymbol assembly, CancellationToken token)
        => Read(assembly, token, false, out _);

    private static Dictionary<string, ApiSurface> Read(IAssemblySymbol assembly, CancellationToken token, bool fingerprint, out byte[]? hash)
    {
        var result = new Dictionary<string, ApiSurface>(StringComparer.Ordinal);
        string name = "";
        string? doc = null;
        hash = PublicApiHashBuilder.Scan(assembly, token, fingerprint, Visit);
        return result;

        void Visit(ISymbol member, string? signature)
        {
            if (member is INamedTypeSymbol type)
            {
                name = type.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat);
                doc = type.GetDocumentationCommentId();
                if (doc == null) return;
                var definition = $"{type.DeclaredAccessibility} {type.TypeKind} {type.IsAbstract} {type.IsSealed} " +
                    $"{type.ToDisplayString(WithoutDefaults)} : {type.BaseType?.ToDisplayString(WithoutDefaults)} " +
                    string.Join(",", type.Interfaces.Select(i => i.ToDisplayString(WithoutDefaults)).Order(StringComparer.Ordinal));
                result.TryAdd(doc, new(name, "type", SymbolIndexBuilder.TypeKeyOf(type, doc), definition, null));
                return;
            }
            if (member.GetDocumentationCommentId() is not { } id) return;
            var defaults = member is IMethodSymbol method && method.Parameters.Any(p => p.HasExplicitDefaultValue)
                ? signature ?? member.ToDisplayString(PublicApiHashBuilder.Signature) : null;
            var contract = signature == null || member is IPropertySymbol || defaults != null
                ? member.ToDisplayString(WithoutDefaults) : signature;
            if (member is IPropertySymbol property)
            {
                static string Accessor(IMethodSymbol? accessor, string name) => PublicSurface.IsExternallyVisible(accessor)
                    ? $" {accessor!.DeclaredAccessibility} {name};" : "";
                contract += " {" + Accessor(property.GetMethod, "get") +
                    Accessor(property.SetMethod, property.SetMethod?.IsInitOnly == true ? "init" : "set") + " }";
            }
            result.TryAdd(id, new(name + "." + member.Name, SymbolIndexBuilder.MemberKindOf(member),
                SymbolResolver.HarnessSignatureOf(member, id), contract, defaults, doc));
        }
    }
}

internal sealed partial class SnapshotCapture
{
    private PackageReferences? packageReferences;
    private sealed record ResolvedReference(ModuleIdentity Identity, string Path);
    private readonly Dictionary<string, (string FullName, string Hash, string Mvid)> verifiedReferences = new(DesignTimeSolution.PathComparer);
    private readonly Dictionary<string, Dictionary<string, ApiSurface>> surfaces = new(DesignTimeSolution.PathComparer);

    private Dictionary<string, ResolvedReference> Assets(CliProjectReuse.Cached item, ref ModuleIdentity module)
    {
        var result = new Dictionary<string, ResolvedReference>(StringComparer.Ordinal);
        var project = module.Project;
        var saved = input.Projects.Single(p => p.Path == project);
        var path = item.RestorePaths?.Assets ?? Path.Combine(Path.GetDirectoryName(item.Recipe.Variant.ProjectPath)!, "obj", "project.assets.json");
        if (!File.Exists(path) || !input.ExternalInputs.ContainsKey(path) || saved.AssetsHash.Length != 32)
        {
            reasons.Add($"assets-unavailable:{project}");
            return result;
        }
        CliPaths.RejectLinks(path);
        using var file = WorkspaceFile.OpenRead(path);
        if (file.Length > IndexSnapshotValidator.MaximumInputTotalBytes || !SHA256.HashData(file).AsSpan().SequenceEqual(saved.AssetsHash))
        {
            reasons.Add($"assets-changed:{project}");
            return result;
        }
        file.Position = 0;
        using var json = JsonDocument.Parse(file);
        var assets = json.RootElement;
        var restore = assets.GetProperty("project");
        var targets = assets.GetProperty("targets");
        foreach (var target in targets.EnumerateObject())
            if (!target.Name.Contains('/')) frameworks.Add(project + "|" + target.Name);
        module = module with { PackageId = restore.GetProperty("restore").GetProperty("projectName").GetString(),
            ResolvedVersion = restore.GetProperty("version").GetString() };
        if (!targets.TryGetProperty(module.Tfm, out var framework))
        {
            reasons.Add($"assets-target-unavailable:{project}:{module.Tfm}");
            return result;
        }
        var references = item.Recipe.References.Select(r => r.Path).ToHashSet(DesignTimeSolution.PathComparer);
        var folders = assets.GetProperty("packageFolders").EnumerateObject().Select(f => f.Name).ToArray();
        foreach (var library in framework.EnumerateObject())
        {
            token.ThrowIfCancellationRequested();
            if (library.Value.GetProperty("type").GetString() != "package") continue;
            var pair = library.Name.Split('/', 2);
            packages.Add(new(project, module.Tfm, pair[0], pair[1]));
            if (!library.Value.TryGetProperty("compile", out var compile) ||
                !assets.GetProperty("libraries").GetProperty(library.Name).TryGetProperty("path", out var relative)) continue;
            foreach (var entry in compile.EnumerateObject())
            {
                if (!entry.Name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)) continue;
                var matches = folders.Select(d => Path.GetFullPath(Path.Combine(d, relative.GetString()!, entry.Name)))
                    .Where(references.Contains).Distinct(references.Comparer).ToArray();
                if (matches.Length != 1) continue;
                if (!references.TryGetValue(matches[0], out var dll)) throw new CliFailure("PACKAGE_REFERENCE_UNVERIFIED", 4);
                if (!verifiedReferences.TryGetValue(dll, out var reference))
                {
                    var expected = saved.References.SingleOrDefault(r => CliPaths.SamePath(Path.GetFullPath(r.Path, root), dll));
                    if (expected == null || !input.ExternalInputs.ContainsKey(dll) || !File.Exists(dll))
                    {
                        reasons.Add($"unverified-reference:{library.Name}");
                        continue;
                    }
                    CliPaths.RejectLinks(dll);
                    using var image = WorkspaceFile.OpenRead(dll);
                    var hash = Convert.ToHexStringLower(SHA256.HashData(image));
                    if (hash != expected.ContentHash || image.Length != expected.ByteLength)
                    {
                        reasons.Add($"reference-changed:{library.Name}");
                        continue;
                    }
                    image.Position = 0;
                    using var pe = new PEReader(image);
                    var metadata = pe.GetMetadataReader();
                    var mvid = metadata.GetGuid(metadata.GetModuleDefinition().Mvid);
                    reference = (metadata.GetAssemblyDefinition().GetAssemblyName().FullName, hash, mvid.ToString("D"));
                    verifiedReferences[dll] = reference;
                }
                var binding = new ModuleIdentity(project, reference.FullName.Split(',')[0], module.Tfm, pair[0], pair[1],
                    reference.Hash, reference.FullName, reference.Mvid, true);
                if (!result.TryAdd(reference.FullName, new(binding, dll)))
                {
                    result.Remove(reference.FullName);
                    reasons.Add($"ambiguous-reference:{library.Name}");
                }
            }
        }
        return result;
    }

    private void AddExternal(CliProjectReuse.Cached item, string variant, int owner,
        Dictionary<string, ResolvedReference> references, bool contracts)
    {
        var source = modules[owner];
        var identities = new Dictionary<string, int>(StringComparer.Ordinal);
        CSharpCompilation? compilation = null;
        foreach (var target in item.Extraction.Evidence.Select(e => e.TargetSymbol).OfType<HarnessTargetSymbol>().Distinct())
        {
            token.ThrowIfCancellationRequested();
            var type = target.LegacyMemberId == null;
            var signature = type ? target.TypeCanonicalSignature : target.CanonicalSignature;
            var key = HarnessIdentity.ExternalSymbolId(workspace, target.AssemblyIdentity, type ? "type" : target.Kind, signature);
            if (indices.ContainsKey((key, variant))) continue;
            references.TryGetValue(target.AssemblyIdentity, out var reference);
            if (!identities.TryGetValue(target.AssemblyIdentity, out var module))
            {
                identities.Add(target.AssemblyIdentity, module = modules.Count);
                modules.Add(reference?.Identity ?? new(source.Project, target.AssemblyIdentity.Split(',')[0], source.Tfm,
                    AssemblyIdentity: target.AssemblyIdentity, External: true));
            }
            var doc = type && signature.StartsWith("doc:", StringComparison.Ordinal) ? signature[4..] : signature.Split('|', 2)[0];
            var name = target.TypeName.Replace("global::", "", StringComparison.Ordinal) + (type ? "" : "." + target.Name);
            ApiSurface? api = null;
            if (contracts && selectedPackage != null && reference != null &&
                string.Equals(reference.Identity.PackageId, selectedPackage, StringComparison.OrdinalIgnoreCase))
            {
                if (!surfaces.TryGetValue(reference.Path, out var members))
                {
                    compilation ??= (packageReferences ??= new()).Bind(root, input.Projects.Single(p => p.Path == source.Project),
                        item.Recipe, input.ExternalInputs, token);
                    var pe = compilation.References.OfType<PortableExecutableReference>().FirstOrDefault(r => DesignTimeSolution.PathComparer.Equals(r.FilePath, reference.Path))
                        ?? throw new CliFailure("PACKAGE_REFERENCE_UNVERIFIED", 4);
                    if (compilation.GetAssemblyOrModuleSymbol(pe) is not IAssemblySymbol assembly || assembly.Identity.ToString() != target.AssemblyIdentity)
                        throw new CliFailure("PACKAGE_ASSEMBLY_MISMATCH", 4);
                    surfaces[reference.Path] = members = ApiSurface.Read(assembly, token);
                }
                api = members.GetValueOrDefault(doc);
            }
            indices.Add((key, variant), symbols.Count);
            symbols.Add(SnapshotSymbol.Create(modules[module], module, name, target.Kind, doc, signature,
                api?.Contract, api?.Defaults, null, []));
        }
    }
}
