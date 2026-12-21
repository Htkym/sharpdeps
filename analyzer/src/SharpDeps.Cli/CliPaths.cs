namespace SharpDeps.Cli;

using System.Security.Cryptography;
using System.Text.Json;

internal sealed class CliFailure(string code, int exitCode) : Exception(code)
{
    public string Code { get; } = code;
    public int ExitCode { get; } = exitCode;
}

internal sealed record CliWorkspaceState(int SchemaVersion, Guid WorkspaceUuid, string CursorKey)
{
    public static CliWorkspaceState Open(string root, bool create)
    {
        var path = CliPaths.InRoot(root, ".sharpdeps/workspace.json");
        if (create && !File.Exists(path))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            CliPaths.RejectLinks(path);
            // Publish atomically: readers must never observe a partially written identity/key.
            var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    using var writer = new Utf8JsonWriter(stream);
                    writer.WriteStartObject();
                    writer.WriteNumber("schemaVersion"u8, 1);
                    writer.WriteString("workspaceUuid"u8, Guid.NewGuid());
                    writer.WriteBase64String("cursorKey"u8, RandomNumberGenerator.GetBytes(32));
                    writer.WriteEndObject();
                    writer.Flush();
                    stream.Flush(true);
                }
                if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(temporary, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                try { File.Move(temporary, path, overwrite: false); }
                catch (IOException) when (File.Exists(path)) { } // A concurrent first owner won; use its identity.
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
            CliPaths.RejectLinks(path);
        }
        using var input = OpenStateFile(path);
        if (input.Length is < 1 or > 4096) throw new CliFailure("WORKSPACE_STATE_INVALID", 6);
        var bytes = new byte[(int)input.Length];
        input.ReadExactly(bytes);
        try
        {
            using var document = JsonDocument.Parse(bytes);
            var data = document.RootElement;
            if (data.ValueKind == JsonValueKind.Object &&
                data.TryGetProperty("schemaVersion", out var version) && version.GetInt32() == 1 &&
                data.TryGetProperty("workspaceUuid", out var id) && id.TryGetGuid(out var uuid) && uuid != Guid.Empty &&
                data.TryGetProperty("cursorKey", out var key) && key.GetBytesFromBase64().Length == 32)
                return new(1, uuid, key.GetString()!);
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or FormatException)
        { throw new CliFailure("WORKSPACE_STATE_INVALID", 6); }
        throw new CliFailure("WORKSPACE_STATE_INVALID", 6);
    }
    private static FileStream OpenStateFile(string path)
    {
        try { return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read); }
        catch (FileNotFoundException) { throw new CliFailure("WORKSPACE_STATE_MISSING", 3); }
        catch (DirectoryNotFoundException) { throw new CliFailure("WORKSPACE_STATE_MISSING", 3); }
        catch (UnauthorizedAccessException) when (Directory.Exists(path)) { throw new CliFailure("WORKSPACE_STATE_MISSING", 3); }
    }
}

internal static class CliPaths
{
    internal static bool SamePath(string? left, string? right) => left is not null && right is not null
        && Path.IsPathFullyQualified(left) && Path.IsPathFullyQualified(right)
        && string.Equals(Path.GetFullPath(left), Path.GetFullPath(right),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    internal static string Root(string value)
    {
        if (!Path.IsPathFullyQualified(value) || IsNetwork(value))
            throw new CliFailure("ROOT_INVALID", 5);
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(value));
        if (IsNetwork(root)) throw new CliFailure("ROOT_INVALID", 5);
        RejectLinks(root);
        if (!Directory.Exists(root)) throw new CliFailure("ROOT_INVALID", 5);
        return root;
    }

    internal static string InRoot(string root, string value)
        => InRoot(root, value, checkedAncestor: null);

    internal static (string Root, string Path) ResolveIndex(string workspace, string index)
    {
        var root = Root(workspace);
        return (root, InRoot(root, index, checkedAncestor: root));
    }

    private static string InRoot(string root, string value, string? checkedAncestor)
    {
        var path = Resolve(root, value);
        RejectLinks(path, checkedAncestor);
        return path;
    }

    internal static FileInfo Input(string root, string value, HashSet<string> directories)
    {
        var path = Resolve(root, value);
        RejectLinks(Path.GetDirectoryName(path)!, null, directories);
        var file = new FileInfo(path);
        var attributes = file.Attributes;
        if (attributes != (FileAttributes)(-1) && (attributes & FileAttributes.ReparsePoint) != 0)
            throw new CliFailure("PATH_LINK_FORBIDDEN", 5);
        return file;
    }

    private static string Resolve(string root, string value)
    {
        var path = Path.GetFullPath(value, root);
        var relative = Path.GetRelativePath(root, path);
        if (relative == "." || relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            || Path.IsPathRooted(relative) || IsNetwork(value) || IsNetwork(path))
            throw new CliFailure("PATH_OUTSIDE_ROOT", 5);
        return path;
    }

    private static bool IsNetwork(string path) => path.StartsWith(@"\\", StringComparison.Ordinal)
        || path.StartsWith("//", StringComparison.Ordinal);

    internal static void RejectLinks(string path) => RejectLinks(path, null);

    private static void RejectLinks(string path, string? checkedAncestor, HashSet<string>? checkedDirectories = null)
    {
        // Includes ancestors above root; missing leaves are allowed for a new trusted index.
        for (string? current = Path.GetFullPath(path); current is not null; current = Path.GetDirectoryName(current))
        {
            if (current.Equals(checkedAncestor, StringComparison.Ordinal)) break;
            if (checkedDirectories != null && !checkedDirectories.Add(current)) break;
            RejectLink(current);
        }
    }

    internal static void RejectLink(string path)
    {
        try
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new CliFailure("PATH_LINK_FORBIDDEN", 5);
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
    }
}

internal sealed record CliWorkspace(string Root, string IndexPath, bool WorktreeReadonly)
{
    internal string BaseRoot => WorktreeReadonly ? Path.GetDirectoryName(Path.GetDirectoryName(IndexPath)!)! : Root;

    internal string? OverlayPath => WorktreeReadonly ? CliPaths.InRoot(Root, ".sharpdeps/overlay.sqlite") : null;

    private const string DefaultIndex = ".sharpdeps/index.sqlite";

    internal static CliWorkspace Resolve(CliArguments options)
    {
        var root = CliPaths.Root(options.Get("root") ?? FindRoot(Environment.CurrentDirectory));
        var index = CliPaths.InRoot(root, options.Get("index") ?? DefaultIndex);
        var shared = false;
        if (!options.Has("index") && !options.Has("local-index") && !File.Exists(index)
            && File.Exists(Path.Combine(root, ".git")))
        {
            var main = MainCheckout(root);
            var candidate = CliPaths.InRoot(main, DefaultIndex);
            if (File.Exists(candidate))
            {
                index = candidate;
                shared = true;
            }
        }
        foreach (var suffix in new[] { "-wal", "-shm", ".writer.lock" })
            CliPaths.RejectLinks(index + suffix);
        return new(root, index, shared);
    }

    internal static string FindRoot(string start)
    {
        string? solution = null;
        for (var directory = new DirectoryInfo(start); directory is not null; directory = directory.Parent)
        {
            var root = directory.FullName;
            if (File.Exists(Path.Combine(root, DefaultIndex)) || Path.Exists(Path.Combine(root, ".git"))) return root;
            if (solution is null && (directory.EnumerateFiles("*.sln").Any() || directory.EnumerateFiles("*.slnx").Any()))
                solution = root;
        }
        return solution ?? start;
    }

    private static string MainCheckout(string root)
    {
        var gitFile = CliPaths.InRoot(root, ".git");
        var gitDirectory = Pointer(gitFile, "gitdir: ");
        if (!File.Exists(Path.Combine(gitDirectory, "commondir"))) return root;
        var common = Pointer(CliPaths.InRoot(gitDirectory, "commondir"), "");
        var main = Path.GetDirectoryName(common);
        if (main is null || Path.GetFileName(common) != ".git"
            || !CliPaths.SamePath(Path.GetDirectoryName(gitDirectory), Path.Combine(common, "worktrees"))
            || !CliPaths.SamePath(Pointer(CliPaths.InRoot(gitDirectory, "gitdir"), ""), gitFile))
            throw new CliFailure("WORKTREE_INVALID", 5);
        return CliPaths.Root(main);

        static string Pointer(string file, string prefix)
        {
            if (new FileInfo(file).Length is < 1 or > 8192) throw new CliFailure("WORKTREE_INVALID", 5);
            var text = File.ReadAllText(file).TrimEnd('\r', '\n');
            if (!text.StartsWith(prefix, StringComparison.Ordinal) || text.Length == prefix.Length || text.Any(char.IsControl))
                throw new CliFailure("WORKTREE_INVALID", 5);
            var path = Path.GetFullPath(text[prefix.Length..], Path.GetDirectoryName(file)!);
            if (path.StartsWith(@"\\", StringComparison.Ordinal) || path.StartsWith("//", StringComparison.Ordinal))
                throw new CliFailure("WORKTREE_INVALID", 5);
            CliPaths.RejectLinks(path);
            return path;
        }
    }
}
