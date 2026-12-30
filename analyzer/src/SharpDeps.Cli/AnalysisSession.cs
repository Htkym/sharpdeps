namespace SharpDeps.Cli;

using System.Globalization;

internal sealed record AnalysisStamp(string Repo, string RepoId, long GenerationId, string SnapshotId, string Freshness, string? Commit);
internal sealed record AnalysisCompleteness(string Freshness, string[] PartialReasons, string[] ExcludedProjects,
    IReadOnlyDictionary<string, int> TruncatedCounts, string[] Unresolved, string? Retry, int? NextOffset = null);

internal sealed class AnalysisSession(CliArguments host, CliWorkspace workspace) : IDisposable
{
    private sealed record Selection(string Symbol, string? Tfm, string? Project, AnalysisStamp[] Generations, ImpactItem[] Rows);
    private Selection? selection;
    private readonly Lock gate = new();
    private readonly Dictionary<string, AnalysisView> cached = [];
    private readonly Dictionary<string, IndexToolSession> readers = [];
    private bool disposed;

    public void Dispose()
    {
        lock (gate)
        {
            disposed = true;
            foreach (var session in readers.Values) session.Dispose();
            readers.Clear();
            cached.Clear();
            selection = null;
        }
    }

    internal string Run(CliArguments request, CancellationToken token)
    {
        if (!host.Has("trusted")) throw new CliFailure("WORKSPACE_UNTRUSTED", 5);
        if (workspace.WorktreeReadonly) throw new CliFailure("WORKTREE_REQUIRES_LOCAL_INDEX", 5);
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            token.ThrowIfCancellationRequested();
            return Execute(request, token);
        }
    }

    private string Execute(CliArguments options, CancellationToken token)
    {
        var command = options.Command;
        var from = options.Get("from");
        var to = options.Get("to");
        var tfm = options.Get("tfm");
        var package = options.Get("package");
        var project = options.Get("project")?.Replace('\\', '/');
        if (options.Many("project") is { Count: > 1 } ||
            options.Has("candidate") && package == null ||
            options.Has("history") != options.Has("scope") ||
            command == "diff" && (package == null ? (from == null) == (tfm == null) : from != null) ||
            to != null && from == null)
            throw new CliFailure("ARGUMENT_INVALID", 2);

        string? localNode = null;
        var pins = new List<AnalysisView>();
        var stamps = new List<AnalysisStamp>();
        var reasons = new SortedSet<string>(StringComparer.Ordinal);
        var unresolved = new SortedSet<string>(StringComparer.Ordinal);
        var excluded = new SortedSet<string>(StringComparer.Ordinal);
        var truncated = new SortedDictionary<string, int>(StringComparer.Ordinal);
        var uuid = CliWorkspaceState.Open(workspace.Root, false).WorkspaceUuid;
        HashSet<KeyValuePair<string, long>>? verified = null;

        AnalysisSnapshot? before = from == null ? null : Saved(from);
        if (to != null) return Compare(before!, Saved(to));
        var reader = Reader("local", workspace);
        var local = reader.Access(uuid, token, (index, _) =>
            Capture("local", workspace, uuid, command == "snapshot" || from != null || command == "diff" || package != null,
                reader, index, unresolved));
        Pin(local);
        var current = local.Frame;
        if (command == "snapshot")
        {
            var label = options.Require("label");
            if (local.Stale) throw new CliFailure("SOURCE_CHANGED_SINCE_STAGING", 4);
            var path = AnalysisSnapshot.PathFor(workspace.Root, label);
            if (Path.Exists(Path.Combine(workspace.Root, ".git")) &&
                GitDiffSeedExtractor.Git(workspace.Root, token, "rev-parse", "--revs-only", "HEAD").Trim() is { Length: > 0 } head)
                current = current with { Commit = head };
            var completeness = Complete();
            if (completeness.Freshness != "fresh" || current.PartialReasons.Contains("declaration-replay-unavailable"))
                throw new CliFailure("SNAPSHOT_INCOMPLETE", 4);
            current.Save(path, token);
            if (!options.Has("json"))
                return Text($"{label}  {current.SnapshotId}  generation {current.Generation}  {current.Symbols.Length} symbols, {current.Links.Length} links", completeness, []);
            return JsonSerializer.Serialize(new { label, current.SnapshotId, current.Generation, current.Commit,
                symbols = current.Symbols.Length, links = current.Links.Length, completeness }, CliApplication.Json);
        }
        var registrations = host.Many("repo") ?? [];
        if (registrations.Count > 3) throw new CliFailure("REPOSITORY_LIMIT", 2);
        if (command == "diff" && package == null)
        {
            if (registrations.Count > 0 && host.Command != "mcp") throw new CliFailure("ARGUMENT_INVALID", 2);
            return Compare(before ?? current, current);
        }

        if (registrations.Count > 0 && !local.Stale) verified = [.. local.External];
        var selected = options.Get("repos")?.Split(',').ToHashSet(StringComparer.Ordinal);
        var targets = new List<(string Name, CliWorkspace Target, Guid Id, IndexToolSession Reader)>(registrations.Count);
        var names = new HashSet<string>(StringComparer.Ordinal) { "local" };
        foreach (var registration in registrations)
        {
            var parts = registration.Split('=', 2);
            var alias = parts[0];
            if (parts.Length != 2 || alias.Length is < 1 or > 40 ||
                alias.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_')) || !names.Add(alias))
                throw new CliFailure("REPOSITORY_REGISTRATION_INVALID", 2);
            if (selected != null && !selected.Remove(alias)) continue;
            try
            {
                var root = CliPaths.Root(parts[1]);
                var id = CliWorkspaceState.Open(root, false).WorkspaceUuid;
                var other = new CliWorkspace(root, CliPaths.InRoot(root, ".sharpdeps/index.sqlite"), false);
                if (id == uuid || targets.Any(p => p.Id == id)) throw new CliFailure("DUPLICATE_REPOSITORY", 2);
                targets.Add((alias, other, id, Reader(alias, other)));
            }
            catch (Exception error) when (error is IndexStoreException or IOException or UnauthorizedAccessException or
                CliFailure { ExitCode: not 2 } or Microsoft.Data.Sqlite.SqliteException)
            {
                unresolved.Add(alias + ":" + CliApplication.GraphFailure(error).Code);
            }
        }
        if (targets.Count > 0)
        {
            var results = targets.Count > 1 && targets.All(t => cached.ContainsKey(t.Name))
                ? Task.WhenAll(targets.Select(t => Task.Run(() => Load(t), token))).GetAwaiter().GetResult()
                : targets.Select(Load).ToArray();
            foreach (var (view, issues) in results)
            {
                if (view != null) Pin(view);
                unresolved.UnionWith(issues);
            }
        }
        foreach (var missing in selected ?? []) unresolved.Add(missing + ":repository-not-registered");
        var changes = before == null || local.Stale ? [] : SnapshotDiffEngine.Compare(before, current, null, project, token).Changes;
        var analysis = new ImpactAnalysis(pins, changes, unresolved, token);
        if (package != null && (pins.Count > 1 || options.Has("candidate") || unresolved.Count == 0))
            analysis.ComparePackage(package, options.Get("candidate"), project, tfm, command == "diff");
        if (command == "diff") return Differences(changes, [], analysis.Usages);
        var query = options.Require("symbol");
        var budget = options.Number("max-chars", 16000, 1, 100000);
        var offset = options.Number("offset", 0, 0, int.MaxValue);
        var reusable = host.Command == "mcp" && before == null && package == null && !options.Has("edge-kind") &&
            !options.Has("history") && !options.Has("trace") && unresolved.Count == 0 && pins.All(pin => !pin.Stale);
        ImpactItem[] rows;
        if (reusable && selection is { } last && last.Symbol == query && last.Tfm == tfm && last.Project == project &&
            stamps.SequenceEqual(last.Generations))
            rows = last.Rows;
        else
        {
            rows = analysis.Select(query, tfm, project, options, before, localNode);
            if (reusable && unresolved.Count == 0 && rows.Length <= 10000)
                selection = new(query, tfm, project, [.. stamps], rows);
        }
        var items = analysis.Pack(rows, command != "impact", budget, offset, options.Number("limit", int.MaxValue, 1, 10000),
            truncated, compact: host.Command == "mcp" && command == "context_pack");
        var completenessReport = Complete();
        if (completenessReport.Retry != "ANALYSIS_GENERATION_CHANGED" && items.Count > 0 && truncated.ContainsKey("items"))
            completenessReport = completenessReport with { NextOffset = offset + items.Count, Retry = "Use offset with the same generations." };
        if (completenessReport.Retry == "ANALYSIS_GENERATION_CHANGED") items.Clear();
        if (!options.Has("json"))
            return Text(query, completenessReport, items.Select(row => Render(row.Item)));
        return JsonSerializer.Serialize(new { symbol = query, generations = stamps, items, completeness = completenessReport }, CliApplication.Json);

        AnalysisSnapshot Saved(string label)
        {
            var saved = AnalysisSnapshot.Load(AnalysisSnapshot.PathFor(workspace.Root, label), HarnessIdentity.WorkspaceId(uuid), token);
            Stamp(label, saved, "saved");
            return saved;
        }

        IndexToolSession Reader(string name, CliWorkspace target)
        {
            if (!readers.TryGetValue(name, out var session))
                readers.Add(name, session = new IndexToolSession(target.IndexPath));
            return session;
        }

        (AnalysisView? View, List<string> Issues) Load((string Name, CliWorkspace Target, Guid Id, IndexToolSession Reader) entry)
        {
            var issues = new List<string>();
            try
            {
                var view = entry.Reader.Access(entry.Id, token, (reader, _) =>
                    Capture(entry.Name, entry.Target, entry.Id, package != null, entry.Reader, reader, issues));
                return (view, issues);
            }
            catch (Exception error) when (error is IndexStoreException or IOException or UnauthorizedAccessException or
                CliFailure { ExitCode: not 2 } or Microsoft.Data.Sqlite.SqliteException)
            {
                issues.Add(entry.Name + ":" + CliApplication.GraphFailure(error).Code);
                return (null, issues);
            }
        }

        void Pin(AnalysisView view)
        {
            cached[view.Name] = view;
            pins.Add(view);
            Stamp(view.Name, view.Frame, view.Stale ? "stale" : "fresh");
        }

        AnalysisView Capture(string name, CliWorkspace target, Guid id, bool contracts, IndexToolSession session, IndexReader reader,
            ICollection<string> issues)
        {
            if (name == "local" && options.Get("symbol") is { } term && term.StartsWith('#') &&
                int.TryParse(term.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out var sid))
                localNode = reader.CatalogNode(sid) ?? throw new CliFailure("SYMBOL_NOT_FOUND", 2);
            var view = cached.GetValueOrDefault(name);
            if (view != null && (view.Id != id || view.Frame.Generation != reader.Generation ||
                view.Frame.SnapshotId != (string)reader.Meta("snapshot_id") || contracts != view.Contracts || view.Package != package))
                view = null;
            var inventory = view?.Inventory.Refresh(target.Root, [], token)
                ?? CliIndexer.DiscoverInputs(target.Root, target.IndexPath, token).GetAwaiter().GetResult()
                    .Confirm(target.Root, reader.TrackedKey, token);
            var manifest = view?.Manifest ?? reader.Files(token);
            var external = view?.External ?? reader.ExternalInputs;
            var unverified = verified is { Count: > 0 } ? external.Where(entry => !verified.Contains(entry)).ToDictionary() : external;
            var capture = view == null ? new SnapshotCapture(target.Root, reader.Snapshot(token), token, package) : null;
            string[] dirty = [];
            var unchanged = false;
            Parallel.Invoke(new ParallelOptions { CancellationToken = token },
                () => dirty = IndexPaths.DirtyInputs(target.Root, manifest, token, capture == null ? null : capture.RecordLines),
                () => unchanged = IncrementalSyncPlanner.ExternalUnchanged(unverified));
            var stale = dirty.Length > 0 || reader.RequiresMarkdownUpgrade || !unchanged;
            foreach (var file in dirty) issues.Add($"{name}:stale:{file}");
            var files = view?.Files ?? manifest.Where(f => !f.Deleted).ToDictionary(f => f.RelativePath);
            var outside = view?.Frame.ExcludedProjects;
            if (view == null || view.Stale || view.Inventory != inventory)
            {
                var projects = new SortedSet<string>(StringComparer.Ordinal);
                var selectedOnly = view?.Frame.PartialReasons.Contains("selected-projects-only") ??
                    reader.Snapshot(token).Graph.Diagnostics?.Any(d => d.Code == "cli.explicitlySelectedProjects") == true;
                foreach (var path in inventory.Paths)
                {
                    var relative = inventory.Git ? path : Path.GetRelativePath(target.Root, path).Replace('\\', '/');
                    if (files.ContainsKey(relative)) continue;
                    if (relative.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)) projects.Add(relative);
                    if (selectedOnly && !CliIndexer.IsMarkdown(relative)) continue;
                    stale = true;
                    issues.Add($"{name}:new:{relative}");
                }
                outside = [.. projects];
            }
            if (view == null || view.Stale != stale || stale || view.Inventory != inventory)
            {
                capture ??= new SnapshotCapture(target.Root, reader.Snapshot(token), token, package);
                var frame = capture.Capture(!stale, contracts);
                if (outside is { Length: > 0 })
                    frame = frame with { ExcludedProjects = frame.ExcludedProjects.Union(outside).Order(StringComparer.Ordinal).ToArray() };
                view = new(name, id, target, session, frame, contracts, stale || frame.PartialReasons.Contains("stale"), package, files, manifest, external, inventory);
            }
            return view;
        }

        void Stamp(string name, AnalysisSnapshot frame, string freshness)
        {
            stamps.Add(new(name, frame.Workspace, frame.Generation, frame.SnapshotId, freshness, frame.Commit));
            foreach (var reason in frame.PartialReasons) reasons.Add(name + ":" + reason);
            foreach (var path in frame.ExcludedProjects) excluded.Add(name + ":" + path);
        }

        AnalysisCompleteness Complete()
        {
            var changed = pins.Count > 1
                ? pins.AsParallel().WithCancellation(token).Where(pin => !pin.Current(token)).ToArray()
                : pins.Where(pin => !pin.Current(token)).ToArray();
            foreach (var pin in changed)
            {
                unresolved.Add(pin.Name + ":generation-changed");
                cached.Remove(pin.Name);
            }
            if (changed.Length != 0) return new("stale", [.. reasons], [.. excluded], truncated, [.. unresolved], "ANALYSIS_GENERATION_CHANGED");
            var freshness = pins.Count == 0 ? "saved" : pins.Any(p => p.Stale) ? "stale" : "fresh";
            return new(freshness, [.. reasons], [.. excluded], truncated, [.. unresolved], truncated.Count == 0 ? null
                : command == "diff" ? "Increase --limit or narrow --project."
                : truncated.Count == 1 && truncated.ContainsKey("excerptLines") ? "Use read on the cited file for lines beyond the 12-line excerpt."
                : "Increase --max-chars or narrow --project/--tfm.");
        }

        string Compare(AnalysisSnapshot a, AnalysisSnapshot b)
        {
            if (pins.Any(p => p.Stale) || b.PartialReasons.Contains("declaration-replay-unavailable"))
            {
                unresolved.Add("comparison-needs-fresh-inputs");
                return Differences([], [], []);
            }
            var result = ReferenceEquals(a,b) ? pins[0].Compare(tfm!, project, token) : SnapshotDiffEngine.Compare(a, b, null, project, token);
            foreach (var status in result.Frameworks.Where(s => s.State == "notAnalyzed")) unresolved.Add(status.Project + ":tfm-not-analyzed");
            return Differences(result.Changes, result.Frameworks, [], result.Reviews);
        }

        string Differences(List<SnapshotChange> differences, FrameworkStatus[] frameworks, IReadOnlyList<ImpactItem> uses, SnapshotReview[]? documents = null)
        {
            var limit = options.Number("limit", 200, 1, 10000);
            if (differences.Count > limit) truncated["changes"] = differences.Count - limit;
            if (uses.Count > limit) truncated["usages"] = uses.Count - limit;
            if (documents?.Length > limit) truncated["relatedDocuments"] = documents.Length - limit;
            var coverage = Complete();
            if (coverage.Retry == "ANALYSIS_GENERATION_CHANGED") limit = 0;
            if (!options.Has("json"))
                return Text("Changes", coverage, (limit == 0 ? [] : frameworks).Select(f => $"{f.Project}  {f.State}")
                    .Concat(differences.Take(limit).Select(change =>
                        $"{At(change.EvidenceSpan)} {change.ResolutionKind} {change.Change} {change.Kind} {change.Symbol}{Arrow(change.Target)}" +
                        (change.Before == null && change.After == null ? "" : $"  {change.Before} -> {change.After}")))
                    .Concat(uses.Take(limit).Select(Render))
                    .Concat((documents ?? []).Take(limit).Select(d => $"{At(d.EvidenceSpan)} {d.ResolutionKind} {d.Heading} -> {d.Symbol}")));
            return JsonSerializer.Serialize(new { generations = stamps, frameworks = limit == 0 ? [] : frameworks,
                changes = differences.Take(limit), usages = uses.Take(limit), relatedDocuments = documents?.Take(limit),
                completeness = coverage }, CliApplication.Json);
        }
    }

    private static string At(EvidenceSpan span) => $"{span.Repo}/{span.FilePath}:{span.StartLine} [{span.Tfm}]";
    private static string Arrow(string? target) => target == null ? "" : $" -> {target}";
    private static string Render(ImpactItem item) =>
        $"{At(item.EvidenceSpan)} {item.ResolutionKind} {item.Kind} {item.Symbol}{Arrow(item.Target)}" +
        (item.Reason == null ? "" : $"  {item.Reason}") + (item.Text == null ? "" : "\n" + item.Text);

    private static string Text(string title, AnalysisCompleteness coverage, IEnumerable<string> results)
    {
        var text = new StringBuilder().Append(title).Append("  ").AppendLine(coverage.Freshness);
        foreach (var row in results) text.AppendLine(row);
        foreach (var reason in coverage.PartialReasons) text.Append("Partial  ").AppendLine(reason);
        foreach (var project in coverage.ExcludedProjects) text.Append("Excluded  ").AppendLine(project);
        foreach (var reason in coverage.Unresolved) text.Append("Unresolved  ").AppendLine(reason);
        foreach (var (name, count) in coverage.TruncatedCounts) text.Append($"Omitted {count} ").AppendLine(name);
        if (coverage.Retry != null) text.AppendLine(coverage.Retry);
        if (coverage.NextOffset != null) text.Append("--offset ").Append(coverage.NextOffset);
        return text.ToString().TrimEnd();
    }
}

internal sealed class AnalysisView(string name, Guid id, CliWorkspace workspace, IndexToolSession session, AnalysisSnapshot frame, bool contracts,
    bool stale, string? package, Dictionary<string, IndexFile> files,
    IReadOnlyList<IndexFile> manifest, IReadOnlyDictionary<string, long> external, CliIndexer.Inventory inventory)
{
    internal readonly string Name = name;
    internal readonly Guid Id = id;
    internal readonly CliWorkspace Workspace = workspace;
    internal readonly AnalysisSnapshot Frame = frame;
    internal readonly bool Stale = stale;
    internal readonly string? Package = package;
    internal readonly bool Contracts = contracts;
    internal ILookup<int, SnapshotLink> Incoming => field ??= Frame.Links.ToLookup(l => l.To);
    internal ILookup<int, SnapshotLink> Outgoing => field ??= Frame.Links.ToLookup(l => l.From);
    internal ILookup<int, SnapshotLink> HubContexts => field ??= Frame.Links.Where(e => e.Route.HasValue).ToLookup(e => e.Route!.Value);
    internal ILookup<int, SnapshotLink> Endpoints => field ??= Frame.Links
        .Where(e => e.Kind == "calls_endpoint" && Frame.Symbols[e.From].Owner != null)
        .ToLookup(e => Frame.Symbols[e.From].Owner!.Value);
    internal ILookup<string, int> ExternalSymbols => field ??= Frame.Symbols.Index()
        .Where(s => Frame.Module(s.Item).External && Frame.Module(s.Item).BinaryHash != null).ToLookup(s => s.Item.DocId, s => s.Index);
    internal readonly IReadOnlyList<IndexFile> Manifest = manifest;
    internal readonly IReadOnlyDictionary<string, long> External = external;
    internal readonly CliIndexer.Inventory Inventory = inventory;
    private (string Tfm, string? Project, SnapshotComparison Result)? comparison;
    internal SnapshotComparison Compare(string tfm, string? project, CancellationToken token)
    {
        if (comparison is { } last && last.Tfm == tfm && last.Project == project) return last.Result;
        var result = SnapshotDiffEngine.Compare(Frame, Frame, tfm, project, token);
        comparison = (tfm, project, result);
        return result;
    }
    internal readonly Dictionary<string, IndexFile> Files = files;

    internal SourceFile StoredSource(IndexFile file, CancellationToken token)
        => session.Access(Id, token, (reader, _) =>
            new SourceFile(reader.StoredBody(Convert.FromHexString(file.ContentHash), file.ByteLength), false));

    internal bool Current(CancellationToken token)
    {
        try
        {
            return session.Access(Id, token, (check, _) => check.Generation == Frame.Generation &&
                (string)check.Meta("snapshot_id") == Frame.SnapshotId && CliWorkspaceState.Open(Workspace.Root, false).WorkspaceUuid == Id);
        }
        catch (Exception error) when (error is IndexStoreException or IOException or UnauthorizedAccessException or
            CliFailure or Microsoft.Data.Sqlite.SqliteException) { return false; }
    }
}
