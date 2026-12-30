namespace SharpDeps.Cli;

using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text.Json.Serialization;

internal sealed partial class ImpactAnalysis
{
    private void History(string range, string scope, int[] seeds)
    {
        var local = views[0];
        var root = local.Workspace.Root;
        if (!Path.Exists(Path.Combine(root, ".git")) || range.Length > 512 ||
            range.Split("..", StringSplitOptions.None) is not [var start, var end] ||
            !Valid(start) || !Valid(end) || range.Contains("...", StringComparison.Ordinal))
            throw new CliFailure("HISTORY_RANGE_REQUIRED", 2);
        static bool Valid(string revision) => revision.Length > 0 && !revision.StartsWith('-') &&
            revision.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '/' or '.' or '~' or '^');
        var directory = scope == "." ? "." : Path.GetRelativePath(root, CliPaths.InRoot(root, scope)).Replace('\\', '/').TrimEnd('/');
        var relative = directory == "." ? "" : directory + "/";
        var paths = seeds.SelectMany(id => local.Frame.Symbols[id].Sites).Select(s => s.FilePath)
            .Where(p => p.StartsWith(relative, StringComparison.Ordinal)).ToHashSet(StringComparer.Ordinal);
        if (paths.Count == 0) throw new CliFailure("HISTORY_SCOPE_MISMATCH", 2);
        var log = GitDiffSeedExtractor.Git(root, token, "--literal-pathspecs", "log", "--no-merges", "--no-color", "--no-textconv", "--no-ext-diff",
            "--format=%x00%H", "--numstat", "-z", "-w", "--find-renames", "--max-count=501", range, "--", directory);
        var changes = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var edited = new HashSet<string>(StringComparer.Ordinal);
        var totals = 0L;
        string? commit = null;
        var commits = 0;
        var fields = log.Split('\0');
        for (var i = 0; i < fields.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var field = fields[i].TrimStart('\n');
            if (field.Length is 40 or 64 && field.All(char.IsAsciiHexDigit))
            {
                Finish();
                if (++commits > 500)
                {
                    unresolved.Add("history:commit-limit-500");
                    commit = null;
                    break;
                }
                commit = field;
                edited.Clear();
                totals = 0;
            }
            else if (field.Split('\t', 3) is [var added, var removed, var path])
            {
                if (path.Length == 0)
                {
                    i += 2;
                    continue;
                }
                if (!int.TryParse(added, out var a) || !int.TryParse(removed, out var b) || a + b == 0) continue;
                totals += a + b;
                edited.Add(path);
            }
        }
        Finish();
        foreach (var (path, evidence) in changes)
        {
            var site = new EvidenceSpan(local.Name, path, 1, 1, "", SnapshotSymbol.Hash(path));
            items.Add((3, new("history", path, ResolutionKind.HeuristicCandidate, site,
                Reason: "co-change", Commits: [.. evidence], Observations: evidence.Count)));
        }

        void Finish()
        {
            if (commit == null || edited.Count > 32 || totals > 5000 || !paths.Overlaps(edited)) return;
            foreach (var path in edited)
            {
                if (!path.StartsWith(relative, StringComparison.Ordinal) || paths.Contains(path) || !local.Files.ContainsKey(path)) continue;
                if (!changes.TryGetValue(path, out var evidence)) changes.Add(path, evidence = []);
                evidence.Add(commit);
            }
        }
    }

    private sealed record Observation(string Symbol, int Samples);
    private sealed record TraceInput(string Source, string Scope, string Commit, string Assembly, Guid Mvid,
        string Project, string Tfm, Observation[] Observations);

    private void Trace(string path, int[] seeds)
    {
        var local = views[0];
        var root = local.Workspace.Root;
        TraceInput trace;
        try
        {
            using var stream = WorkspaceFile.OpenRead(CliPaths.InRoot(root, path));
            if (stream.Length > 4 * 1024 * 1024) throw new JsonException();
            trace = JsonSerializer.Deserialize<TraceInput>(stream, new JsonSerializerOptions
            {
                PropertyNamingPolicy = JsonNamingPolicy.CamelCase, RespectNullableAnnotations = true,
                UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
                RespectRequiredConstructorParameters = true, MaxDepth = 6, AllowDuplicateProperties = false
            }) ?? throw new JsonException();
            if (trace.Source is not ("EventPipe" or "OTel") || string.IsNullOrWhiteSpace(trace.Scope) ||
                trace.Scope.Length > 256 || trace.Scope.Any(char.IsControl) || trace.Mvid == Guid.Empty ||
                trace.Observations.Length > 10000 || trace.Observations.Any(o => o == null || o.Samples <= 0 ||
                    string.IsNullOrWhiteSpace(o.Symbol))) throw new JsonException();
        }
        catch (JsonException) { throw new CliFailure("TRACE_INVALID", 2); }
        if (local.Stale || !Path.Exists(Path.Combine(root, ".git")) ||
            GitDiffSeedExtractor.Git(root, token, "rev-parse", "--verify", "HEAD").Trim() != trace.Commit ||
            GitDiffSeedExtractor.Git(root, token, "diff", "--no-ext-diff", "--no-textconv", "--name-only", "HEAD", "--").Length != 0 ||
            GitDiffSeedExtractor.Git(root, token, "ls-files", "--others", "--exclude-standard", "-z").Split('\0')
                .Any(file => local.Files.GetValueOrDefault(file)?.Kind is "project" or "source" or "razor" or "configuration"))
            throw new CliFailure("TRACE_BUILD_MISMATCH", 4);
        var frame = local.Frame;
        if (frame.Modules.Index().Where(p => !p.Item.External && p.Item.Project == trace.Project &&
            p.Item.Tfm == trace.Tfm).ToArray() is not [var module])
            throw new CliFailure("TRACE_BUILD_MISMATCH", 4);
        var dll = CliPaths.InRoot(root, trace.Assembly);
        using var index = IndexReader.Open(local.Workspace.IndexPath, local.Id, token);
        var project = index.ReadProjects(token, trace.Project).Single();
        var recipe = ProjectCache.Headers(project.BuildCache, token).Single(h => h.Recipe.Variant.TargetFramework == trace.Tfm).Recipe;
        if (recipe.Output == null || !CliPaths.SamePath(dll, Path.GetFullPath(recipe.Output, root)))
            throw new CliFailure("TRACE_BUILD_MISMATCH", 4);
        using var file = WorkspaceFile.OpenRead(dll);
        using var image = new PEReader(file);
        var metadata = image.GetMetadataReader();
        var name = metadata.GetString(metadata.GetAssemblyDefinition().Name);
        if (name != module.Item.Name || metadata.GetGuid(metadata.GetModuleDefinition().Mvid) != trace.Mvid ||
            Attribute("System.Runtime.Versioning", "TargetFrameworkAttribute") != NuGet.Frameworks.NuGetFramework.ParseFolder(trace.Tfm).DotNetFrameworkName ||
            Attribute("System.Reflection", "AssemblyInformationalVersionAttribute")?.Split('+', '.').Contains(trace.Commit) != true)
            throw new CliFailure("TRACE_BUILD_MISMATCH", 4);

        string? Attribute(string ns, string type)
        {
            foreach (var handle in metadata.GetAssemblyDefinition().GetCustomAttributes())
            {
                var attribute = metadata.GetCustomAttribute(handle);
                if (attribute.Constructor.Kind != HandleKind.MemberReference) continue;
                var owner = metadata.GetMemberReference((MemberReferenceHandle)attribute.Constructor).Parent;
                if (owner.Kind != HandleKind.TypeReference) continue;
                var reference = metadata.GetTypeReference((TypeReferenceHandle)owner);
                if (!metadata.StringComparer.Equals(reference.Namespace, ns) || !metadata.StringComparer.Equals(reference.Name, type)) continue;
                var blob = metadata.GetBlobReader(attribute.Value);
                return blob.ReadUInt16() == 1 ? blob.ReadSerializedString() : null;
            }
            return null;
        }
        var selected = seeds.ToHashSet();
        foreach (var seed in seeds)
        {
            foreach (var edge in local.Incoming[seed].Where(IsStatic)) selected.Add(edge.From);
            foreach (var edge in local.Outgoing[seed].Where(IsStatic)) selected.Add(edge.To);
        }
        var byDoc = frame.Symbols.Index().Where(p => p.Item.Module == module.Index).ToLookup(p => p.Item.DocId);
        foreach (var observation in trace.Observations)
        {
            token.ThrowIfCancellationRequested();
            if (byDoc[observation.Symbol].ToArray() is not [var match] || match.Item.Sites.FirstOrDefault() is not { } site)
            {
                unresolved.Add("trace:unmapped-observation");
                continue;
            }
            if (selected.Contains(match.Index))
                items.Add((2, At(local, match.Item, site, "observation", ResolutionKind.RuntimeObserved,
                    trace.Source + ": " + trace.Scope) with { Observations = observation.Samples }));
        }
    }
}
