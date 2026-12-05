namespace SharpDeps.Analysis.Contracts;

using System.Text.Json;

public sealed record SolutionFilterTarget(string ParentPath, IReadOnlySet<string> Projects)
{
    private const int MaximumBytes = 1024 * 1024;
    private static StringComparer PathComparer => OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    public static bool IsFilter(string path) => Path.GetExtension(path).Equals(".slnf", StringComparison.OrdinalIgnoreCase);

    public static SolutionFilterTarget Read(string path)
    {
        using var stream = File.OpenRead(path);
        if (stream.Length > MaximumBytes)
            throw Invalid();
        var bytes = new byte[(int)stream.Length];
        stream.ReadExactly(bytes);
        if (stream.ReadByte() != -1)
            throw Invalid();
        return Parse(path, System.Text.Encoding.UTF8.GetString(bytes).TrimStart('\uFEFF'));
    }

    public static SolutionFilterTarget Parse(string path, string text)
    {
        if (text.Length > MaximumBytes)
            throw Invalid();
        try
        {
            using var document = JsonDocument.Parse(text);
            var solution = document.RootElement.GetProperty("solution");
            var parent = Resolve(solution.GetProperty("path"), path);
            if (Path.GetExtension(parent).ToLowerInvariant() is not (".sln" or ".slnx"))
                throw Invalid();

            var projects = new HashSet<string>(PathComparer);
            foreach (var entry in solution.GetProperty("projects").EnumerateArray())
            {
                var project = Resolve(entry, parent);
                if (Path.GetExtension(project).ToLowerInvariant() is not (".csproj" or ".fsproj" or ".vbproj" or ".vcxproj")
                    || !projects.Add(project) || projects.Count > 10000)
                    throw Invalid();
            }
            return projects.Count == 0 ? throw Invalid() : new(parent, projects);
        }
        catch (Exception error) when (error is JsonException or KeyNotFoundException or InvalidOperationException or ArgumentException)
        {
            throw Invalid(error);
        }
    }

    private static string Resolve(JsonElement entry, string relativeTo)
    {
        if (entry.GetString() is not { } value || string.IsNullOrWhiteSpace(value))
            throw Invalid();
        return Path.GetFullPath(value.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar),
            Path.GetDirectoryName(Path.GetFullPath(relativeTo))!);
    }

    private static InvalidDataException Invalid(Exception? inner = null)
        => new("Invalid .slnf solution filter: expected a parent solution and a nonempty project list.", inner);
}
