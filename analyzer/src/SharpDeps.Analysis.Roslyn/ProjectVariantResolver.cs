namespace SharpDeps.Analysis.Roslyn;

using NuGet.Frameworks;

/// <summary>
/// Pure target-framework selection and reference resolution rules.
/// </summary>
public static class ProjectVariantResolver
{
    public static string VariantKey(string projectPath, string? targetFramework, string configuration, string? platform)
        => string.Join(
            '|',
            NormalizePath(projectPath),
            (targetFramework ?? "(not specified)").ToLowerInvariant(),
            configuration.ToLowerInvariant(),
            (platform ?? string.Empty).ToLowerInvariant());

    /// <summary>
    /// Resolves which target variant a reference from <paramref name="sourceTfm"/>
    /// should bind to. Returns null when nothing is compatible: an unresolved
    /// reference is recorded, never silently bound to the first candidate.
    /// </summary>
    public static string? ResolveReferenceTarget(
        string sourceTfm,
        IReadOnlyList<string> candidateTfms,
        out string resolution,
        out string? note)
    {
        resolution = "unresolved";
        note = null;

        if (candidateTfms.Count == 0)
        {
            note = "The referenced project declares no target framework.";
            return null;
        }

        var exact = candidateTfms.FirstOrDefault(
            candidate => string.Equals(candidate, sourceTfm, StringComparison.OrdinalIgnoreCase));
        if (exact is not null)
        {
            resolution = "exact";
            return exact;
        }

        var requested = NuGetFramework.ParseFolder(sourceTfm);
        var compatible = candidateTfms.Select(name => (Name: name, Framework: NuGetFramework.ParseFolder(name)))
            .Where(t => !t.Framework.IsUnsupported && DefaultCompatibilityProvider.Instance.IsCompatible(requested, t.Framework))
            .OrderBy(t => t.Name, StringComparer.OrdinalIgnoreCase).ToArray();
        var nearest = new FrameworkReducer().GetNearest(requested, compatible.Select(t => t.Framework));
        if (nearest is null)
        {
            note = $"No candidate TFM is compatible with {sourceTfm} ({string.Join(", ", candidateTfms)}).";
            return null;
        }

        var selected = compatible.First(t => t.Framework.Equals(nearest)).Name;
        resolution = compatible.Length > 1 ? "compatibleFirst" : "compatible";
        if (compatible.Length > 1)
            note = $"Several compatible TFMs exist ({string.Join(", ", compatible.Select(t => t.Name))}). NuGet selected {selected}.";
        return selected;
    }

    private static string NormalizePath(string path) => path.Replace('\\', '/').TrimEnd('/');
}
