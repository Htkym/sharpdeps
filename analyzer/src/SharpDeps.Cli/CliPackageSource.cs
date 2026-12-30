namespace SharpDeps.Cli;

using System.IO.Compression;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using NuGet.Packaging;

/// <summary>Checks only actual compilation candidates, never adopts or reads other assets-listed files.</summary>
internal static class CliPackageSource
{
    internal sealed record Binding(string PackageId, string Version, string RelativePath, string Text,
        string ContentHash, long ByteLength, string EvidenceHash, int CompilationOffset);

    internal sealed record RestorePaths(string Assets, string Extensions, string? Packages, string? LockFile)
    {
        internal static RestorePaths Evaluate(Microsoft.Build.Evaluation.ProjectCollection collection,
            Microsoft.Build.Evaluation.Context.EvaluationContext context,
            string projectPath, string framework, string configuration, string? platform)
        {
            var properties = new Dictionary<string, string>
            {
                ["TargetFramework"] = framework,
                ["Configuration"] = configuration,
                ["DesignTimeBuild"] = "true"
            };
            if (!string.IsNullOrEmpty(platform))
                properties["Platform"] = platform;
            var project = Microsoft.Build.Execution.ProjectInstance.FromFile(projectPath,
                new() { GlobalProperties = properties, ProjectCollection = collection, EvaluationContext = context });
            var directory = Path.GetDirectoryName(projectPath)!;
            string? Resolve(string name) => project.GetPropertyValue(name) is { Length: > 0 } value
                ? Path.GetFullPath(CliOutputDirectories.NormalizeSeparator(value), directory) : null;
            return new(Resolve("ProjectAssetsFile") ?? throw new InvalidDataException("Missing ProjectAssetsFile."),
                Resolve("MSBuildProjectExtensionsPath") ?? throw new InvalidDataException("Missing MSBuildProjectExtensionsPath."),
                Resolve("RestorePackagesPath"), Resolve("NuGetLockFilePath"));
        }
    }

    internal static bool Restored(string path, string framework, string configuration, string? platform, string? assets)
    {
        var directory = Path.GetDirectoryName(path)!;
        if (!string.IsNullOrWhiteSpace(assets))
            return File.Exists(Path.GetFullPath(CliOutputDirectories.NormalizeSeparator(assets), directory));
        if (File.Exists(Path.Combine(directory,"obj","project.assets.json"))) return true;
        using var collection = new Microsoft.Build.Evaluation.ProjectCollection();
        var context = Microsoft.Build.Evaluation.Context.EvaluationContext.Create(
            Microsoft.Build.Evaluation.Context.EvaluationContext.SharingPolicy.Shared);
        return File.Exists(RestorePaths.Evaluate(collection, context, path, framework, configuration, platform).Assets);
    }

    internal sealed class ProjectBatch(string project, string framework, string configuration, string? platform, RestorePaths? cached)
    {
        private readonly List<Action> registrations = [];
        internal HashSet<string> Inputs { get; } = new(StringComparer.Ordinal);
        internal RestorePaths? Paths { get; private set; }
        private List<Binding> Sources { get; } = [];

        internal void Add(string path, string text, CliProjectReuse.PackageInput? saved,
            Action<string, Binding, CliProjectReuse.PackageInput?> register)
        {
            var index = registrations.Count;
            registrations.Add(() => register(path, Sources[index], saved));
            files.Add((path, text));
        }

        private readonly List<(string Path, string Text)> files = [];
        internal bool HasFiles => files.Count != 0;
        internal bool NeedsEvaluation => cached == null;

        internal void Register()
        {
            foreach (var register in registrations) register();
            registrations.Clear();
        }

        internal void Process(CancellationToken token, bool verify,
            Func<string, string, string, string?, RestorePaths>? evaluate)
        {
            token.ThrowIfCancellationRequested();
            var paths = cached ?? evaluate!(project, framework, configuration, platform);
            if (verify && Paths != paths) throw new CliIndexException("SOURCE_CHANGED_SINCE_STAGING");
            Paths = paths;
            for (var i = 0; i < files.Count; i++)
            {
                var (path, text) = files[i];
                try
                {
                    var info = Bind(project, framework, path, text, paths, token, verify ? null : Inputs);
                    if (!verify) Sources.Add(info);
                    else if (Sources[i] != info) throw new CliIndexException("SOURCE_CHANGED_SINCE_STAGING");
                }
                catch (PackageDocumentRegistrationException error) when (verify)
                {
                    throw new CliIndexException("SOURCE_CHANGED_SINCE_STAGING", error.Message);
                }
            }
        }
    }

    internal static void Run(List<ProjectBatch> batches, CancellationToken token, bool verify)
    {
        if (batches.Any(batch => batch.NeedsEvaluation)) Evaluate(batches, token, verify);
        else Process(batches, token, verify, null);
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static void Evaluate(List<ProjectBatch> batches, CancellationToken token, bool verify)
    {
        using var projects = new Microsoft.Build.Evaluation.ProjectCollection();
        var context = Microsoft.Build.Evaluation.Context.EvaluationContext.Create(
            Microsoft.Build.Evaluation.Context.EvaluationContext.SharingPolicy.Shared);
        Process(batches, token, verify, (path, tfm, config, platform) =>
            RestorePaths.Evaluate(projects, context, path, tfm, config, platform));
    }

    private static void Process(List<ProjectBatch> batches, CancellationToken token, bool verify,
        Func<string, string, string, string?, RestorePaths>? evaluate)
        => ForEach(batches, token, batch => batch.Process(token, verify, evaluate));

    internal static void ForEach<T>(IReadOnlyList<T> batches, CancellationToken token, Action<T> process)
    {
        if (batches.Count < 2)
        {
            if (batches.Count == 1) process(batches[0]);
            return;
        }
        var options = new ParallelOptions { CancellationToken = token, MaxDegreeOfParallelism = Math.Min(Environment.ProcessorCount, 4) };
        try
        {
            Parallel.ForEach(batches, options, process);
        }
        catch (AggregateException error)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(error.Flatten().InnerExceptions[0]);
        }
    }

    internal static Binding Bind(string projectPath, string framework, string filePath, string compilationText, RestorePaths paths,
        CancellationToken token = default, ISet<string>? inputs = null)
    {
        var label = "unidentified/unidentified/unidentified";
        try
        {
            Require(Path.IsPathFullyQualified(projectPath) && Path.IsPathFullyQualified(filePath));
            using var evidence = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var directory = Path.GetDirectoryName(projectPath)!;
            var assetsPath = paths.Assets;
            using var assets = JsonDocument.Parse(ReadEvidence(assetsPath));
            var restore = assets.RootElement.GetProperty("project").GetProperty("restore");
            Require(CliPaths.SamePath(restore.GetProperty("projectPath").GetString(), projectPath));
            var cache = CliPaths.Root(restore.GetProperty("packagesPath").GetString()!);
            var candidate = CliPaths.InRoot(cache, filePath);
            var relative = Path.GetRelativePath(cache, candidate).Replace('\\', '/');
            var parts = relative.Split('/');
            Require(parts.Length >= 3 && SafeRelative(relative));
            var id = parts[0]; var version = parts[1]; var source = string.Join('/', parts[2..]);
            Require(Regex.IsMatch(id, @"\A[a-z0-9][a-z0-9_.-]*\z") && NormalizeVersion(version) == version);
            label = $"{id}/{version}/{source}";
            var configured = Environment.GetEnvironmentVariable("NUGET_PACKAGES");
            Append(configured ?? "");
            var confirmed = SameDirectory(configured, cache) || SameDirectory(paths.Packages, cache);
            var props = Path.Combine(paths.Extensions, Path.GetFileName(projectPath) + ".nuget.g.props");
            if (EvidenceExists(props, inputs))
            {
                using var xml = XmlReader.Create(new MemoryStream(ReadEvidence(props)), new XmlReaderSettings
                { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 4 * 1024 * 1024 });
                var document = XDocument.Load(xml);
                confirmed |= document.Descendants().Where(e => e.Name.LocalName is "NuGetPackageRoot" or "NuGetPackageFolders")
                    .SelectMany(e => e.Value.Split(';', StringSplitOptions.RemoveEmptyEntries))
                    .Any(value => SameDirectory(value.Trim(), cache));
            }
            else Append("no-props");
            Require(confirmed);
            var targets = assets.RootElement.GetProperty("targets");
            Require(targets.TryGetProperty(framework, out var selected));
            var expectedPath = id + "/" + version;
            var matches = new List<(string Id, string Version, string Source, string Hash)>();
            foreach (var library in assets.RootElement.GetProperty("libraries").EnumerateObject())
            {
                token.ThrowIfCancellationRequested();
                var identity = library.Name.Split('/');
                if (identity.Length != 2 || library.Value.GetProperty("type").GetString() != "package"
                    || library.Value.TryGetProperty("path", out var path) && path.ValueKind == JsonValueKind.String &&
                        !path.ValueEquals(expectedPath)
                    || !selected.TryGetProperty(library.Name, out var target)
                    || target.GetProperty("type").GetString() != "package") continue;
                var libraryPath = library.Value.GetProperty("path").GetString()!;
                if (libraryPath != expectedPath) continue;
                Require(identity[0].ToLowerInvariant() == id && NormalizeVersion(identity[1]) == version
                    && SafeRelative(libraryPath));
                foreach (var file in library.Value.GetProperty("files").EnumerateArray())
                {
                    var name = file.GetString();
                    if (name != source) continue;
                    Require(SafeRelative(name));
                    Require(CliPaths.SamePath(CliPaths.InRoot(cache, libraryPath + "/" + name), candidate));
                    matches.Add((identity[0].ToLowerInvariant(), version, name,
                        library.Value.GetProperty("sha512").GetString()!));
                }
            }
            Require(matches.Count > 0);
            if (matches.Distinct().Count() != 1)
                throw new PackageDocumentRegistrationException(PackageDocumentRegistrationException.IdentityAmbiguous,
                    $"Package '{label}' at CliPackageSource.Bind has multiple restore identities.");
            var packageDirectory = CliPaths.InRoot(cache, expectedPath);
            CliPaths.RejectLinks(packageDirectory);
            using var metadata = JsonDocument.Parse(ReadEvidence(Path.Combine(packageDirectory, ".nupkg.metadata")));
            var archivePath = Path.Combine(packageDirectory, id + "." + version + ".nupkg");
            inputs?.Add(archivePath);
            CliPaths.RejectLinks(archivePath);
            using var archiveInput = new FileStream(archivePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            token.ThrowIfCancellationRequested();
            using var packageReader = new PackageArchiveReader(archiveInput, leaveStreamOpen: true);
            var archiveHash = Convert.FromBase64String(packageReader.GetContentHash(token));
            Append(Convert.ToBase64String(archiveHash));
            Require(HashMatches(matches[0].Hash, archiveHash));
            Require(HashMatches(metadata.RootElement.GetProperty("contentHash").GetString(), archiveHash));
            var lockRequired = false;
            string? configuredLockPath = null;
            if (restore.TryGetProperty("restoreLockProperties", out var lockProperties))
            {
                foreach (var property in lockProperties.EnumerateObject())
                {
                    token.ThrowIfCancellationRequested();
                    if (property.Name is not ("restorePackagesWithLockFile" or "restoreLockedMode"))
                        continue;
                    var value = property.Value.ValueKind is JsonValueKind.True or JsonValueKind.False
                        ? property.Value.GetBoolean().ToString() : property.Value.GetString();
                    Require(bool.TryParse(value, out var enabled));
                    lockRequired |= enabled;
                }
                if (lockProperties.TryGetProperty("nuGetLockFilePath", out var configuredLock))
                {
                    configuredLockPath = configuredLock.GetString();
                    if (string.IsNullOrEmpty(configuredLockPath))
                        configuredLockPath = null;
                    else
                    {
                        Require(!string.IsNullOrWhiteSpace(configuredLockPath));
                        lockRequired = true;
                    }
                }
            }
            if (paths.LockFile is not null)
            {
                Require(configuredLockPath is null || CliPaths.SamePath(Path.GetFullPath(configuredLockPath, directory), paths.LockFile));
                configuredLockPath = paths.LockFile;
                lockRequired = true;
            }
            var lockPath = configuredLockPath is not null
                ? CliPaths.InRoot(directory, configuredLockPath)
                : Path.Combine(directory, "packages." + Path.GetFileNameWithoutExtension(projectPath).Replace(' ', '_') + ".lock.json");
            var lockExists = EvidenceExists(lockPath, inputs);
            if (configuredLockPath is null && !lockExists)
            {
                lockPath = Path.Combine(directory, "packages.lock.json");
                lockExists = EvidenceExists(lockPath, inputs);
            }
            Require(!lockRequired || lockExists);
            if (lockExists)
            {
                using var locked = JsonDocument.Parse(ReadEvidence(lockPath));
                var currentPackageMatched = false;
                foreach (var group in locked.RootElement.GetProperty("dependencies").EnumerateObject())
                    foreach (var package in group.Value.EnumerateObject())
                        if (package.Name.Equals(id, StringComparison.OrdinalIgnoreCase))
                        {
                            Require(package.Value.TryGetProperty("resolved", out var resolved));
                            var resolvedVersion = NormalizeVersion(resolved.GetString()!);
                            Require(resolvedVersion is not null);
                            if (resolvedVersion != version)
                            {
                                // Another TFM may legitimately restore a different version of the same ID.
                                Require(group.Name != framework);
                                continue;
                            }
                            Require(package.Value.TryGetProperty("contentHash", out var hash)
                                && HashMatches(hash.GetString(), archiveHash));
                            currentPackageMatched |= group.Name == framework;
                        }
                Require(currentPackageMatched);
            }
            else Append("no-lock");
            // Assets pin the restored content; metadata and an optional lock must agree.
            // This proves consistency with the user's restore, not authenticity from the publisher.
            var extracted = ReadEvidence(candidate, IndexSnapshotValidator.MaximumInputFileBytes);
            archiveInput.Position = 0;
            using var zip = new ZipArchive(archiveInput, ZipArchiveMode.Read);
            var entries = zip.Entries.Where(e => e.FullName == source).ToArray();
            Require(entries.Length == 1 && entries[0].Length == extracted.LongLength);
            using var entry = entries[0].Open();
            var archiveBody = new byte[extracted.Length];
            entry.ReadExactly(archiveBody);
            Require(entry.ReadByte() == -1 && archiveBody.AsSpan().SequenceEqual(extracted));
            var text = new UTF8Encoding(false, true).GetString(extracted);
            var offset = text == compilationText ? 0
                : extracted.AsSpan().StartsWith(new byte[] { 0xef, 0xbb, 0xbf })
                    && text[1..] == compilationText ? 1 : -1;
            Require(offset >= 0 && !text.Contains('\0'));
            CliPaths.RejectLinks(candidate); CliPaths.RejectLinks(archivePath);
            token.ThrowIfCancellationRequested();
            return new(id, version, source, text, Convert.ToHexString(SHA256.HashData(extracted)).ToLowerInvariant(),
                extracted.LongLength, Convert.ToHexString(evidence.GetHashAndReset()).ToLowerInvariant(), offset);

            byte[] ReadEvidence(string path, long maximum = IndexSnapshotValidator.MaximumInputFileBytes)
            {
                token.ThrowIfCancellationRequested();
                inputs?.Add(path);
                CliPaths.RejectLinks(path);
                using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                Require(input.Length <= maximum);
                var bytes = new byte[checked((int)input.Length)]; input.ReadExactly(bytes);
                Require(input.ReadByte() == -1);
                CliPaths.RejectLinks(path);
                evidence.AppendData(SHA256.HashData(bytes));
                return bytes;
            }
            void Append(string value) => evidence.AppendData(Encoding.UTF8.GetBytes(value + "\n"));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException
            or XmlException or InvalidOperationException or ArgumentException or FormatException or OverflowException
            or KeyNotFoundException or CliFailure)
        {
            if (error is PackageDocumentRegistrationException) throw;
            // Never forward filesystem exception messages: cache paths can contain a user profile.
            throw new PackageDocumentRegistrationException(PackageDocumentRegistrationException.ProvenanceUnidentified,
                $"Package '{label}' at CliPackageSource.Bind failed restore/archive/body verification; outside-root input refused.");
        }
    }

    private static bool HashMatches(string? value, byte[] expected)
        => value is not null && Convert.FromBase64String(value).AsSpan().SequenceEqual(expected);

    private static bool EvidenceExists(string path, ISet<string>? inputs)
    {
        inputs?.Add(path);
        CliPaths.RejectLinks(path);
        try { _ = File.GetAttributes(path); return true; }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }

    private static bool SameDirectory(string? value, string expected)
        => !string.IsNullOrWhiteSpace(value) && Path.IsPathFullyQualified(value)
            && !value.StartsWith("\\\\", StringComparison.Ordinal) && !value.StartsWith("//", StringComparison.Ordinal)
            && CliPaths.SamePath(Path.TrimEndingDirectorySeparator(value), expected);

    private static bool SafeRelative(string value) => !string.IsNullOrEmpty(value)
        && !value.Split('/').Any(p => p is "" or "." or ".." || p.Any(c => c is '\\' or ':' || char.IsControl(c)))
        && !Path.IsPathRooted(value);

    private static string? NormalizeVersion(string value)
    {
        var match = Regex.Match(value, @"\A(?<v>[0-9]+(?:\.[0-9]+){0,3})(?<pre>-[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*)?(?:\+[0-9A-Za-z.-]+)?\z");
        if (!match.Success) return null;
        var parts = match.Groups["v"].Value.Split('.').Select(int.Parse).ToList();
        while (parts.Count < 3) parts.Add(0);
        if (parts.Count == 4 && parts[3] == 0) parts.RemoveAt(3);
        return string.Join('.', parts) + match.Groups["pre"].Value.ToLowerInvariant();
    }

    private static void Require(bool condition)
    {
        if (!condition) throw new InvalidOperationException("Package evidence is incomplete or inconsistent.");
    }
}
