namespace SharpDeps.Cli;

using System.Text.Json.Serialization;

internal sealed record ImpactItem(string Kind, string Symbol, ResolutionKind ResolutionKind, [property: JsonIgnore] EvidenceSpan EvidenceSpan,
    string? Target = null, string? Signature = null, string? Reason = null, string? GeneratorType = null,
    string? HintName = null, string? Text = null, SnapshotChange? Change = null, string[]? Commits = null, int? Observations = null, ModuleIdentity? CurrentResolved = null,
    int? ChangeIndex = null, string? EdgeKind = null)
{
    internal object? CompactSpan { get; init; }
    [JsonPropertyName("evidenceSpan")]
    public object Location => CompactSpan ?? EvidenceSpan;
}

internal sealed partial class ImpactAnalysis(List<AnalysisView> views, List<SnapshotChange> changes,
    SortedSet<string> unresolved, CancellationToken token)
{
    private readonly List<(int Rank, ImpactItem Item)> items = [];
    internal readonly List<ImpactItem> Usages = [];
    private HashSet<string>? selectedKinds;

    private bool Matches(string kind) => selectedKinds == null || selectedKinds.Contains(kind) ||
        selectedKinds.Contains(GraphProjection.Kinds[GraphProjection.EdgeKind(kind)]);

    internal ImpactItem[] Select(string query, string? tfm, string? project, CliArguments options, AnalysisSnapshot? before, string? localNode)
    {
        selectedKinds = options.Many("edge-kind")?.ToHashSet(StringComparer.Ordinal);
        if (selectedKinds?.Any(k => !GraphProjection.Kinds.Contains(k)) == true)
            throw new CliFailure("EDGE_KIND_INVALID", 2);
        var local = views[0];
        var frame = local.Frame;
        var package = options.Get("package");
        var archive = options.Has("candidate");
        var seeds = archive ? [] : Find(frame, query, tfm, project, localNode);
        if (seeds.Length == 0 && localNode != null) throw new CliFailure("SYMBOL_NOT_FOUND", 2);
        if (seeds.Length == 0 && before != null)
        {
            var previous = Find(before, query, tfm, project).Select(id => before.Symbols[id].Key).ToHashSet();
            foreach (var change in changes.Where(c => c.Change == "removed" && previous.Contains(c.EvidenceSpan.CanonicalKey)))
                items.Add((0, new("change", change.Symbol, change.ResolutionKind, change.EvidenceSpan, Change: change)));
        }
        foreach (var seed in seeds)
        {
            var symbol = frame.Symbols[seed];
            var module = frame.Module(symbol);
            foreach (var site in symbol.Sites)
                items.Add((0, At(local, symbol, site, site.GeneratorType == null ? "declaration" : "generated",
                    site.Resolution) with { Signature = symbol.Signature }));
            foreach (var change in changes.Where(c => c.EvidenceSpan.CanonicalKey == symbol.Key ||
                c.PreviousSpan?.CanonicalKey == symbol.Key))
                items.Add((0, new("change", symbol.Name, change.ResolutionKind, change.EvidenceSpan, Change: change)));
            foreach (var candidate in frame.Candidates.Where(c => c.Tfm == module.Tfm &&
                (c.Name == symbol.Name || c.Name == symbol.Name.Split('.').Last())))
                items.Add((3, At(local, symbol, candidate.Site, "candidate", ResolutionKind.HeuristicCandidate, candidate.Reason)));
        }
        Walk(local, seeds);
        foreach (var consumer in archive ? views : views.Skip(1))
            Join(consumer, seeds, query, package, tfm, archive ? project : null);
        if (seeds.Length == 0 && items.Count == 0) throw new CliFailure("SYMBOL_NOT_FOUND", 2);
        if (options.Has("history")) History(options.Require("history"), options.Require("scope"), seeds);
        if (options.Get("trace") is { } trace) Trace(trace, seeds);
        if (selectedKinds != null) items.RemoveAll(row => row.Rank != 0 && !Matches(row.Item.EdgeKind ?? row.Item.Kind));
        return items.Distinct().OrderBy(p => p.Rank).ThenBy(p => p.Item.CurrentResolved == null)
            .ThenBy(p => p.Item.EvidenceSpan.Repo, StringComparer.Ordinal)
            .ThenBy(p => p.Item.EvidenceSpan.FilePath, StringComparer.Ordinal).ThenBy(p => p.Item.EvidenceSpan.StartLine)
            .ThenBy(p => p.Item.EvidenceSpan.Tfm, StringComparer.Ordinal).ThenBy(p => p.Item.Kind, StringComparer.Ordinal)
            .ThenBy(p => p.Item.Symbol, StringComparer.Ordinal).ThenBy(p => p.Item.EvidenceSpan.CanonicalKey, StringComparer.Ordinal).Select(p => p.Item).ToArray();
    }

    private int[] Find(AnalysisSnapshot frame, string query, string? tfm, string? project, string? localNode = null)
    {
        const string prefix = "cli-file:";
        string? selectedFile = null;
        if (localNode?.StartsWith(prefix, StringComparison.Ordinal) == true)
        {
            var source = localNode[prefix.Length..];
            selectedFile = views[0].Files.Values.FirstOrDefault(f => f.SourceId == source)?.RelativePath
                ?? throw new CliFailure("SYMBOL_NOT_FOUND", 2);
        }
        var suffix = "." + query;
        var route = query.StartsWith('/') ? " " + query : null;
        var doc = query.Length > 1 && query[1] == ':' && query[0] is 'M' or 'F' or 'P' or 'T' or 'E';
        var hits = frame.Symbols.Index().Where(p =>
        {
            var symbol = p.Item;
            if (doc && symbol.DocId != query) return false;
            var module = frame.Module(symbol);
            if (symbol.Sites.Length == 0 || module.External || project != null && project != module.Project ||
                tfm != null && tfm != module.Tfm) return false;
            if (selectedFile != null) return symbol.Sites.Any(s => s.FilePath == selectedFile);
            if (localNode != null) return symbol.LocalNode == localNode;
            return symbol.Key == query || symbol.DocId == query || symbol.Name == query ||
                symbol.Name.EndsWith(suffix, StringComparison.Ordinal) || symbol.Signature == query ||
                symbol.Kind == "route" && route != null && symbol.Name.EndsWith(route, StringComparison.Ordinal) ||
                symbol.Sites.Any(s => s.FilePath == query);
        }).ToArray();
        if (localNode == null && hits.All(p => p.Item.Sites.All(s => s.FilePath != query)) &&
            hits.Select(p => (frame.Module(p.Item).Project, p.Item.DocId, p.Item.Scope)).Distinct().Take(2).Count() > 1)
            throw new CliFailure("SYMBOL_AMBIGUOUS", 2)
            {
                Choices = JsonSerializer.SerializeToElement(hits.Select(p => p.Item)
                    .OrderBy(s => s.DocId, StringComparer.Ordinal).ThenBy(s => s.Key, StringComparer.Ordinal).Take(32)
                    .Select(s => new { canonicalKey = s.Key, s.DocId, s.Name, s.Sites[0].FilePath, s.Sites[0].StartLine,
                        frame.Module(s).Tfm, s.Signature }), CliApplication.Json)
            };
        return hits.Select(p => p.Index).ToArray();
    }

    private static ImpactItem At(AnalysisView view, SnapshotSymbol symbol, SourceSite site, string kind,
        ResolutionKind resolution, string? reason = null, string? target = null)
        => new(kind, symbol.Name, resolution, site.Evidence(view.Name, view.Frame.Module(symbol).Tfm, symbol.Key),
            target, Reason: reason, GeneratorType: site.GeneratorType, HintName: site.HintName);

    private void Walk(AnalysisView view, IEnumerable<int> seeds, int initialDepth = 0)
    {
        var frame = view.Frame;
        var queue = new Queue<(int Id, int Depth)>();
        var visited = new HashSet<int>();
        foreach (var id in seeds)
            if (visited.Add(id)) queue.Enqueue((id, initialDepth));
        var shownTests = new HashSet<int>();
        var contracts = new HashSet<int>();
        while (queue.TryDequeue(out var current))
        {
            token.ThrowIfCancellationRequested();
            var focus = frame.Symbols[current.Id];
            if (current.Depth == 0 && focus.Kind == "route") HubContexts(current.Id);
            foreach (var edge in view.Incoming[current.Id])
            {
                if (!Matches(edge.Kind) || edge.Kind is "implements" or "overrides" && contracts.Contains(current.Id)) continue;
                var source = frame.Symbols[edge.From];
                var document = edge.Kind is "documents_symbol" or "mentions_symbol";
                var test = source.Test || source.Kind == "benchmark";
                var candidate = edge.Resolution is ResolutionKind.HeuristicCandidate or ResolutionKind.Unresolved;
                var rank = document ? 4 : candidate ? 3 : test ? 2 : 1;
                var direct = current.Depth == 0 && edge.Kind == "intercepted_by";
                if (document || direct || (test ? shownTests.Add(edge.From) : current.Depth == 0 || edge.Kind == "maps_route"))
                {
                    var kind = document ? source.Kind : direct || !test ? edge.Kind : source.Test ? "test" : "benchmark";
                    var item = At(view, source, edge.Site, kind, edge.Resolution, candidate ? edge.Kind : null, focus.Name);
                    if (kind != edge.Kind) item = item with { EdgeKind = edge.Kind };
                    if (document) item = item with { EvidenceSpan = item.EvidenceSpan with { Tfm = frame.Module(focus).Tfm } };
                    items.Add((direct ? 1 : rank, item));
                    if (direct && test && selectedKinds == null && shownTests.Add(edge.From) && source.Sites.FirstOrDefault() is { } declaration)
                        items.Add((2, At(view, source, declaration, source.Test ? "test" : "benchmark", edge.Resolution, target: focus.Name)));
                }
                if (current.Depth == 0 && edge.Kind == "maps_route")
                    foreach (var handler in source.Sites.Where(s => s.GeneratorType == null))
                        items.Add((candidate ? 3 : 1, At(view, source, handler, "handler", edge.Resolution, target: focus.Name)
                            with { EdgeKind = edge.Kind }));
                if (current.Depth == 0 && edge.Route is { } id) Route(id, includeCallers: true);
                if (document || candidate || edge.Kind == "links_doc") continue;
                if (visited.Add(edge.From)) queue.Enqueue((edge.From, current.Depth + 1));
            }
            var outgoing = view.Outgoing[current.Id];
            if (current.Depth == 0) outgoing = outgoing.Concat(view.Endpoints[current.Id]);
            foreach (var edge in outgoing)
            {
                if (!Matches(edge.Kind) || current.Depth > 0 && edge.Kind == "intercepted_by") continue;
                if (current.Depth == 0 && edge.Kind is "calls_endpoint" or "maps_route")
                {
                    var client = frame.Symbols[edge.From];
                    var route = frame.Symbols[edge.To];
                    items.Add((IsStatic(edge) ? 1 : 3, At(view, client, edge.Site, edge.Kind, edge.Resolution, target: route.Name)));
                    if (edge.Kind == "calls_endpoint" && IsStatic(edge)) Route(edge.To);
                    continue;
                }
                if (edge.Kind is not ("implements" or "overrides" or "intercepted_by" or "documents_symbol" or "mentions_symbol") &&
                    !(current.Depth == 0 && edge.Kind.StartsWith("registers_", StringComparison.Ordinal))) continue;
                var other = frame.Symbols[edge.To];
                if (current.Depth == 0 && edge.Kind.StartsWith("registers_", StringComparison.Ordinal))
                {
                    items.Add((IsStatic(edge) ? 1 : 3, At(view, focus, edge.Site, edge.Kind, edge.Resolution, target: other.Name)));
                    continue;
                }
                if (current.Depth == 0)
                    foreach (var site in other.Sites)
                        items.Add((edge.Resolution == ResolutionKind.HeuristicCandidate ? 3 : 1,
                            At(view, other, site, edge.Kind, edge.Resolution, target: focus.Name)));
                if (edge.Kind == "intercepted_by" || !IsStatic(edge) || !visited.Add(edge.To)) continue;
                if (edge.Kind is "implements" or "overrides") contracts.Add(edge.To);
                queue.Enqueue((edge.To, current.Depth == 0 && edge.Kind == "documents_symbol" ? 0 : current.Depth + 1));
            }
        }

        void Route(int route, bool includeCallers = false)
        {
            var endpoint = frame.Symbols[route];
            foreach (var entry in view.Incoming[route].Where(e => e.Kind == "maps_route" || includeCallers && e.Kind == "calls_endpoint"))
                items.Add((IsStatic(entry) ? 1 : 3, At(view, frame.Symbols[entry.From], entry.Site, entry.Kind, entry.Resolution, target: endpoint.Name)));
            HubContexts(route);
        }

        void HubContexts(int route)
        {
            if (!Matches("uses_hub_context")) return;
            foreach (var context in view.HubContexts[route])
            {
                var hub = frame.Symbols[context.To];
                items.Add((1, At(view, frame.Symbols[context.From], context.Site, context.Kind, context.Resolution, target: hub.Name)));
                foreach (var site in hub.Sites)
                    items.Add((1, At(view, hub, site, "hub", site.Resolution) with { EdgeKind = context.Kind }));
                foreach (var mapping in view.Outgoing[context.To].Where(e => e.Kind == "maps_route" && IsStatic(e)))
                    items.Add((1, At(view, hub, mapping.Site, mapping.Kind, mapping.Resolution, target: frame.Symbols[mapping.To].Name)));
            }
        }
    }

    [JsonConverter(typeof(PackedItem.Converter))]
    internal readonly struct PackedItem
    {
        private readonly byte[] json;
        internal ImpactItem Item { get; }
        internal int Length { get; }

        internal PackedItem(ImpactItem item)
        {
            Item = item;
            json = JsonSerializer.SerializeToUtf8Bytes(item, CliApplication.Json);
            Length = Encoding.UTF8.GetCharCount(json);
        }

        public sealed class Converter : JsonConverter<PackedItem>
        {
            public override PackedItem Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
                => throw new NotSupportedException();

            public override void Write(Utf8JsonWriter writer, PackedItem value, JsonSerializerOptions options)
                => writer.WriteRawValue(value.json, skipInputValidation: true);
        }
    }

    internal List<PackedItem> Pack(ImpactItem[] ordered, bool snippet, int budget, int offset, int limit,
        SortedDictionary<string, int> truncated, bool compact = false)
    {
        var selected = new List<PackedItem>();
        var paths = compact ? new Dictionary<(string, string), int>() : null;
        var keys = compact ? new Dictionary<(string, string), int>() : null;
        var shared = new Dictionary<SnapshotChange, int>();
        var covered = new Dictionary<(string, string), HashSet<int>>();
        budget -= 2;
        var sources = new Dictionary<(string, string), SourceFile?>();
        if (offset > ordered.Length) throw new CliFailure("OFFSET_OUT_OF_RANGE", 2);
        foreach (var candidate in ordered.AsSpan(offset))
        {
            token.ThrowIfCancellationRequested();
            if (selected.Count == limit)
            {
                truncated["items"] = ordered.Length - offset - selected.Count;
                break;
            }
            var item = candidate;
            if (item.Change is { CurrentResolved: not null } change &&
                !shared.TryAdd(change, selected.Count))
                item = item with { ChangeIndex = shared[change], Change = null, Signature = null, CurrentResolved = null };
            var span = item.EvidenceSpan;
            var key = (span.Repo, span.FilePath);
            HashSet<int>? lines = null;
            var first = span.StartLine;
            var last = Math.Min(span.EndLine, first + 11);
            if (snippet && item.Kind is not ("history" or "change") && first > 0)
            {
                if (!covered.TryGetValue(key, out lines)) covered.Add(key, lines = []);
                var next = first;
                StringBuilder? excerpt = null;
                while (next <= last)
                {
                    if (lines.Contains(next)) { next++; continue; }
                    var start = next++;
                    while (next <= last && !lines.Contains(next)) next++;
                    var text = Excerpt(key, start, next - 1);
                    if (text == null) break;
                    if (excerpt == null) excerpt = new();
                    if (start != first) excerpt.Append('[').Append(start).Append("] ");
                    excerpt.Append(text);
                    if (next < last) excerpt.Append('\n');
                }
                if (excerpt != null) item = item with { Text = excerpt.ToString() };
            }
            if (paths != null && keys != null)
            {
                var fileIndex = Previous(paths, key);
                var keyIndex = Previous(keys, (span.Repo, span.CanonicalKey));
                if (fileIndex != null || keyIndex != null)
                    item = item with
                    {
                        CompactSpan = new
                        {
                            span.Repo, filePath = fileIndex == null ? span.FilePath : null, fileIndex,
                            span.StartLine, span.EndLine, span.Tfm,
                            canonicalKey = keyIndex == null ? span.CanonicalKey : null, keyIndex
                        }
                    };
            }
            var packed = new PackedItem(item);
            if (selected.Count > 0) budget--;
            if (packed.Length > budget && item.Text != null)
            {
                item = item with { Text = null };
                packed = new(item);
                truncated["excerpts"] = truncated.GetValueOrDefault("excerpts") + 1;
            }
            if (packed.Length > budget)
            {
                truncated["items"] = ordered.Length - offset - selected.Count;
                break;
            }
            if (item.Text != null)
            {
                for (var line = first; line <= last; line++) lines!.Add(line);
                if (last < span.EndLine) truncated["excerptLines"] = truncated.GetValueOrDefault("excerptLines") + span.EndLine - last;
            }
            selected.Add(packed);
            budget -= packed.Length;
        }
        return selected;

        int? Previous(Dictionary<(string, string), int> seen, (string, string) value)
            => value.Item2.Length < 6 || seen.TryAdd(value, selected.Count) ? null : seen[value];

        string? Excerpt((string Repo, string Path) key, int start, int end)
        {
            var view = views.Single(v => v.Name == key.Repo);
            if (view.Stale || !view.Files.TryGetValue(key.Path, out var file)) return null;
            if (!sources.TryGetValue(key, out var source))
            {
                try
                {
                    source = file.IsStored ? view.StoredSource(file, token)
                        : SourceFile.Open(view.Workspace.Root, key.Path, Convert.FromHexString(file.ContentHash), file.ByteLength, null, token);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or IndexStoreException or Microsoft.Data.Sqlite.SqliteException)
                {
                    unresolved.Add($"{key.Repo}:excerpt-unavailable:{key.Path}");
                    return null;
                }
                sources[key] = source;
            }
            if (source == null || source.Changed || start > source.Lines.Length)
            {
                unresolved.Add($"{key.Repo}:stale:{key.Path}");
                return null;
            }
            var begin = source.Lines[start - 1];
            var finish = end < source.Lines.Length ? source.Lines[end] : source.Text.Length;
            return source.Text[begin..finish].TrimEnd('\r','\n');
        }
    }
}
