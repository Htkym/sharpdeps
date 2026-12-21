namespace SharpDeps.Analysis.Core.Paths;

public static class ProjectPaths
{
    private static readonly HashSet<string> Extensions = new(StringComparer.OrdinalIgnoreCase)
        { ".csproj", ".fsproj", ".vbproj", ".vcxproj" };

    public static bool LooksLikeProjectPath(string? path)
        => !string.IsNullOrWhiteSpace(path) && Extensions.Contains(Path.GetExtension(path));

    public static bool IsTrue(string? value)
        => string.Equals(value, "true", StringComparison.OrdinalIgnoreCase);
}
