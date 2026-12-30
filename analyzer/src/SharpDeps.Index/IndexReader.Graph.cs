namespace SharpDeps.Index;

using System.Buffers;
using System.Collections;
using System.Text.Json.Serialization;
using Edge = SharpDeps.Index.CsrGraphCache.Edge;

internal sealed record ImpactSelection(int[] Sids, string ChangeScope, bool Incomplete);

internal readonly record struct QueryRequest(Guid Workspace, JsonElement Arguments, bool Trusted, bool WorktreeReadonly)
{
    internal Func<IndexReader,ImpactSelection>? GitDiff { get; init; }
    internal Func<IndexReader,GraphQuery.Symbol,SourceFile,string?,CsrGraphCache,string>? Diagnostics { get; init; }
    internal QueryRequest(JsonElement args) : this(args.GetProperty("workspaceUuid").GetGuid(), args,
        args.TryGetProperty("trusted", out var trusted) && trusted.GetBoolean(),
        args.TryGetProperty("worktreeReadonly", out var shared) && shared.GetBoolean()) { }
}

public static class IndexTools
{
    public static string Query(string root, string indexPath, string tool, JsonElement arguments,
        bool json = false, CancellationToken cancellationToken = default, string? overlay = null)
        => Query(root,indexPath,tool,new QueryRequest(arguments),json,cancellationToken,overlay);

    internal static string Query(string root, string indexPath, string tool, QueryRequest request,
        bool json, CancellationToken token, string? overlay)
    {
        using var reader = IndexReader.Open(indexPath,request.Workspace,token);
        reader.AttachOverlay(overlay);
        return new GraphQuery(reader,IndexPaths.Absolute(root),request,token,new()).Run(tool,json);
    }
}

internal sealed class GraphQuery(IndexReader reader, string root, QueryRequest request, CancellationToken token, GraphQuery.Cache cache)
{
    private static readonly string[] Names = ["", "interface","class","struct","record","enum","method",
        "property","field","event","document","section","route","file","method"];
    internal sealed record Reply(long Epoch, string Mode, List<Symbol> Results, string Text, bool Truncated);
    internal sealed record CallerEvidence(string CodeCoverage, int? DirectCallers, int? InterfaceCallers,
        int? DynamicNameMatches, int? UnresolvedNameMatches, CallExample[] Examples);
    internal sealed record CallExample(string Path, int Line, int Column, string Kind, bool StaleLines);

    internal sealed record Symbol(int Sid, string Name, string FullName, string Kind, string Path, int StartLine,
        int EndLine, bool IsTest, int Degree)
    {
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public bool StaleLines { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public CallerEvidence? CallerEvidence { get; init; }
        public override string ToString() => $"{Kind} {FullName} [#{Sid}] at {Path}:{StartLine}-{EndLine}" + (StaleLines ? " [stale-lines]" : "");
    }

    internal sealed class Cache
    {
        internal readonly Dictionary<int,Symbol> Symbols = [];
        internal ArrayBufferWriter<byte>? ImpactBuffer;
        internal readonly Dictionary<string, int> ImpactSeeds = new(StringComparer.Ordinal);
        internal readonly Dictionary<(string Query, string Scope, bool Tests, bool Impact), Symbol> Resolved = [];
        internal SavedQueryGraph? SavedGraph;
        internal CallerHints? Hints;
        private ImpactTargets.Ranked? impactTargets;
        private readonly Dictionary<string,JsonEncodedText> encodedLabels = new(StringComparer.Ordinal);

        internal JsonEncodedText EncodeLabel(string label)
        {
            ref var value = ref CollectionsMarshal.GetValueRefOrAddDefault(encodedLabels, label, out var found);
            if (!found) value = JsonEncodedText.Encode(label);
            return value;
        }

        internal readonly Dictionary<Edge,(string Path, int Line)> Sites = [];
        internal CsrGraphCache? Graph;
        internal CsrGraphCache? PreviousGraph;
        internal CsrGraphCache Adjacency(IndexReader reader, CancellationToken token)
        {
            Graph ??= CsrGraphCache.Load(reader, token, PreviousGraph);
            PreviousGraph = null;
            return Graph;
        }

        internal ImpactTargets.Ranked PrepareImpact(IndexReader reader, CancellationToken token)
        {
            if (impactTargets != null) return impactTargets;
            var graph = Adjacency(reader,token);
            return impactTargets = ImpactTargets.ReadRanked(reader, graph, token);
        }

        internal (string Path, SourceFile? File) LastEdit;
    }

    private readonly StringBuilder output = new();
    private readonly List<Symbol> results = [];
    private readonly Dictionary<string,bool> stale = [];
    private readonly Dictionary<string,SourceFile> sources = [];
    private bool remapped;
    private List<(int Start, int Length)>? qualifiers;
    private CsrGraphCache Graph => cache.Adjacency(reader, token);
    private bool Flag(string name) => request.Arguments.TryGetProperty(name,out var v) && v.GetBoolean();
    private int Number(string name,int fallback) => request.Arguments.TryGetProperty(name,out var v) ? v.GetInt32() : fallback;
    private string Text(string name,string fallback = "") => request.Arguments.TryGetProperty(name,out var v) ? v.GetString()! : fallback;
    private IEnumerable<string> Terms(string name, string? fallback = null)
    {
        if (request.Arguments.TryGetProperty(name,out var values) && values.GetArrayLength() != 0)
            foreach (var value in values.EnumerateArray()) yield return value.GetString()!;
        else if (fallback != null) yield return Text(fallback);
    }
    private bool Allowed(Symbol s) => !s.IsTest || Flag("includeTests") || Text("mode") == "impact";

    private string Mode => reader.HasOverlay ? "worktree-overlay" : request.WorktreeReadonly ? "worktree-readonly" : "local";

    private void RequireCurrentMarkdown()
    {
        if (reader.RequiresMarkdownUpgrade)
            throw new IndexStoreException("INDEX_REBUILD_REQUIRED", "Run sharpdeps sync to update the Markdown index.");
    }

    internal string Run(string tool, bool json)
    {
        if (tool == "relations" && Text("mode") == "impact") return Impact();
        var epoch = reader.Generation;
        var mode = Mode;
        if (mode != "local") output.AppendLine("mode: " + mode);
        var max = Number("maxChars",tool == "inspect" ? 5000 : tool == "read" ? 8000 : 20000);
        if (tool == "status")
        {
            var dirty = IndexPaths.DirtyInputs(root, reader.Files(token), token);
            var upgrade = reader.RequiresMarkdownUpgrade;
            var freshness = dirty.Length == 0 && !upgrade ? "fresh" : "stale";
            var dbBytes = new FileInfo(reader.IndexPath).Length;
            if (json) return JsonSerializer.Serialize(new { workspaceId = reader.Meta("workspace_id"),
                snapshotId = reader.Meta("snapshot_id"), epoch,mode,freshness,dirty,dbBytes,
                files = IndexFileKinds.TrackedCount(reader.Files(token)), nodes = reader.NodeCount, edges = reader.EdgeCount });
            var detail = upgrade ? " (Markdown format changed, run sync)" : dirty.Length == 0 ? "" : $" ({dirty.Length} files: {string.Join(", ",dirty.Take(10))})";
            return $"{output}{freshness}{detail} (epoch: {epoch}) db: {dbBytes} B";
        }
        RequireCurrentMarkdown();
        switch (tool)
        {
            case "locate":
                foreach (var query in Terms("queries"))
                {
                    var matches = Find(query,Number("limit",10));
                    if (matches.Count == 0) output.AppendLine($"No match: {query}");
                    foreach (var match in matches)
                    {
                        var symbol = Summary(match);
                        output.AppendLine(symbol.ToString());
                        AddResult(symbol, false, json);
                        if (symbol.Kind is "document" or "section")
                            AppendDocumentTargets(symbol.Sid);
                    }
                }
                break;
            case "inspect":
            case "read":
                var bodies = new StringBuilder();
                if (tool == "inspect") qualifiers = [];
                if ((tool == "read" || Flag("includeDiagnostics")) && !request.Trusted)
                    throw new IndexStoreException("WORKSPACE_UNTRUSTED","Source access requires --trusted.");
                foreach (var query in Terms(tool == "read" ? "targets" : "queries"))
                {
                    var symbol = Resolve(query, tool == "read");
                    var header = output.Length;
                    symbol = request.Trusted ? Source(symbol,tool == "read",bodies,max) : Summary(symbol);
                    output.Insert(header, $"# {symbol}{Environment.NewLine}");
                    if (tool == "inspect") Inspect(symbol, AddResult(symbol, true));
                    else results.Add(symbol);
                }
                for (var i = (qualifiers?.Count ?? 0) - 1; i >= 0 && output.Length + bodies.Length > max; i--)
                {
                    var prefix = qualifiers![i];
                    output.Remove(prefix.Start, prefix.Length);
                }
                output.Append(bodies);
                if (remapped) output.Insert(0, "[dirty-remapped: run sync to refresh callers]\n");
                break;
            case "relations":
                var source = Summary(Resolve(Text("symbol")));
                output.AppendLine($"# {source}");
                AddResult(source, true);
                Relations(source);
                break;
            case "check_docs":
                CheckDocs();
                break;
            default: throw new IndexStoreException("QUERY_ARGUMENT_INVALID","Unknown query command.");
        }
        const string hint = "\n… use read or relations with #sid";
        var truncated = output.Length > max;
        if (truncated)
        {
            var end = Math.Max(0,max-hint.Length);
            if (end > 0 && char.IsHighSurrogate(output[end-1])) end--;
            output.Length = end;
            output.Append(hint.AsSpan(0,Math.Min(max,hint.Length)));
        }
        var text = output.ToString().TrimEnd();
        return json ? JsonSerializer.Serialize(new Reply(epoch, mode, results, text, truncated), QueryJson.Default.Reply) : text;
    }

    private void AppendDocumentTargets(int sid)
    {
        foreach (var target in Sids("""
            SELECT e.dst_sid FROM edges e LEFT JOIN symbols s ON e.dst_sid=s.sid
            WHERE e.src_sid=$sid AND e.kind_id IN (16,17,27) AND ($tests OR s.is_test=0 OR s.sid IS NULL)
            ORDER BY e.dst_sid,e.kind_id LIMIT 5
            """, ("$sid",sid), ("$tests", Flag("includeTests"))))
            output.AppendLine($"  -> {Summary(Get(target))}");
    }

    private IEnumerable<int> Sids(string sql, params (string,object?)[] args)
    {
        using var command = reader.Command(sql,args);
        using var rows = command.ExecuteReader();
        while (rows.Read())
        {
            token.ThrowIfCancellationRequested();
            yield return rows.GetInt32(0);
        }
    }

    private Symbol Get(int sid)
    {
        if (cache.Symbols.TryGetValue(sid,out var saved)) return saved;
        using var cmd = reader.Command("""
            SELECT s.name,full_name,s.kind,f.path,start_line,end_line,s.is_test,in_degree
            FROM symbols s JOIN all_files f USING(file_id) WHERE sid=$id
            """, ("$id",sid));
        using var rows = cmd.ExecuteReader();
        if (!rows.Read()) throw new IndexStoreException("SYMBOL_NOT_FOUND","Unknown #sid. Use locate first.");
        return cache.Symbols[sid] = new(sid,rows.GetString(0),rows.GetString(1),Names[rows.GetInt32(2)],rows.GetString(3),
            rows.GetInt32(4),rows.GetInt32(5),rows.GetInt64(6) != 0,rows.GetInt32(7));
    }

    private List<Symbol> Find(string query, int limit)
    {
        token.ThrowIfCancellationRequested();
        if (limit < 1) return [];
        List<Symbol> matches = [];
        var scope = Text("scope","all");
        if (query.StartsWith('#') && int.TryParse(query.AsSpan(1),out var id))
        {
            Add(Get(id));
            return matches;
        }
        var key = query.ToLowerInvariant();
        Catalog("e.name=$q OR e.full_name=$q", ("$q",key));
        var separator = key.LastIndexOf('.');
        if (matches.Count == 0 && separator > 0 && separator < key.Length - 1)
            Catalog("e.name=$name AND substr(e.full_name,-length($suffix))=$suffix",
                ("$name",key[(separator+1)..]), ("$suffix","." + key));
        if (matches.Count > 0) return matches;
        var pattern = SearchTokenizer.Match(query);
        if (pattern.Length == 0) return matches;
        const string search = """
            SELECT s.sid,bm25(search_fts,0,0,0,10,1) * (1+log2(1+s.in_degree)+
                CASE WHEN s.kind=1 OR s.name LIKE '%Service' THEN 1 ELSE 0 END) AS score
            FROM search_fts JOIN symbols s ON s.sid=search_fts.rowid
            WHERE search_fts MATCH $q AND ($scope='all' OR CASE WHEN s.kind IN (10,11) THEN 'docs' ELSE 'code' END=$scope) AND ($tests OR s.is_test=0)
            """;
        var sql = reader.HasOverlay ? search + " AND s.sid NOT IN (SELECT sid FROM delta.symbols) UNION ALL "
            + search.Replace("FROM search_fts", "FROM delta.search_fts", StringComparison.Ordinal) : search;
        foreach (var sid in Sids(sql + " ORDER BY 2,1 LIMIT $limit", ("$q",pattern), ("$scope",scope),
            ("$tests",Flag("includeTests")), ("$limit",limit))) matches.Add(Get(sid));
        return matches;

        void Add(Symbol symbol)
        {
            if (Allowed(symbol) &&
                (scope == "all" || (scope == "docs") == (symbol.Kind is "document" or "section"))) matches.Add(symbol);
        }

        void Catalog(string filter, params (string, object?)[] parameters)
        {
            var sql = reader.HasOverlay ? $"""
                SELECT e.sid FROM exact_catalog e LEFT JOIN main.symbols m ON m.sid=e.sid LEFT JOIN delta.symbols d ON d.sid=e.sid
                WHERE {filter} ORDER BY coalesce(d.is_test,m.is_test),coalesce(d.in_degree,m.in_degree) DESC,e.sid
                """ : $"""
                SELECT e.sid FROM exact_catalog e LEFT JOIN symbols s ON s.sid=e.sid
                WHERE {filter} ORDER BY s.is_test,s.in_degree DESC,e.sid
                """;
            foreach (var sid in Sids(sql,parameters))
            {
                Add(Get(sid));
                if (matches.Count == limit) break;
            }
        }
    }

    private Symbol Resolve(string query, bool read = false)
    {
        token.ThrowIfCancellationRequested();
        var key = (query, Text("scope", "all"), Flag("includeTests"), Text("mode") == "impact");
        if (cache.Resolved.TryGetValue(key, out var resolved)) return resolved;
        var found = Find(query, read ? 3 : 2);
        if (read && found is [var first, var second] &&
            (first.Kind, second.Kind) is ("document", "file") or ("file", "document") &&
            first.Path == query.Replace('\\', '/') && second.Path == first.Path &&
            first.StartLine == second.StartLine && first.EndLine == second.EndLine)
            return first.Kind == "document" ? first : second;
        resolved = found switch
        {
            [] => throw new IndexStoreException("SYMBOL_NOT_FOUND",$"No match for {query}. Use locate."),
            [var symbol] => symbol,
            var choices => throw new IndexStoreException("SYMBOL_AMBIGUOUS",$"Choose a #sid via locate: {choices[0]} or {choices[1]}")
        };
        if (cache.Resolved.Count >= 512) cache.Resolved.Clear();
        return cache.Resolved[key] = resolved;
    }

    private string Site(Edge edge)
    {
        if (!cache.Sites.TryGetValue(edge, out var site))
        {
            using var command = reader.Command("""
                SELECT f.path,e.first_line FROM edges e JOIN all_files f ON e.site_file_id=f.file_id
                WHERE e.src_sid=$src AND e.dst_sid=$dst AND e.kind_id=$kind
                """, ("$src",edge.Source), ("$dst",edge.Target), ("$kind",edge.Kind));
            using var rows = command.ExecuteReader();
            if (!rows.Read()) throw InvalidSnapshot("Missing edge location.");
            if (cache.Sites.Count >= 1024) cache.Sites.Clear();
            cache.Sites[edge] = site = (rows.GetString(0),rows.GetInt32(1));
        }
        return $"{site.Path}:{site.Line}" + (Stale(site.Path) ? " [stale-lines]" : "") + (edge.Hits == 1 ? "" : $" (x{edge.Hits})");
    }

    private bool Visible(Edge e) => Flag("includeTests") || !Graph.IsTest(e.Source) && !Graph.IsTest(e.Target);
    private void Show(Edge e,int sid)
    {
        var dest = Get(e.Other(sid));
        output.Append($"{(e.Source == sid ? "->" : "<-")} {e.Name}{(e.Certainty == 1 ? "" : "?")} ");
        if (qualifiers != null && dest.Kind is "method" or "property" or "field" or "event")
        {
            var member = dest.FullName.LastIndexOf('.');
            var type = member > 0 ? dest.FullName.LastIndexOf('.', member - 1) : -1;
            if (type >= 0) qualifiers.Add((output.Length, type + 1));
        }
        output.AppendLine($"{dest.FullName} [#{dest.Sid}] at {Site(e)}");
    }

    private IEnumerable<int> Members(int sid) => Graph.Adjacent(sid,"outgoing")
        .Where(e => e.Kind == 20 && Visible(e)).Select(e => e.Target).Prepend(sid);

    private IEnumerable<Edge> Outgoing(int sid) => Members(sid).SelectMany(id => Graph.Adjacent(id,"outgoing"));

    private void Facets(int sid)
    {
        var counts = Members(sid).SelectMany(id => Graph.Adjacent(id).Where(Visible)
            .Select(e => e.Name + (e.Source == id ? "_out" : "_in"))).CountBy(k => k).OrderBy(g => g.Key,StringComparer.Ordinal);
        output.AppendLine("facets: " + string.Join(", ",counts.Select(g => $"{g.Key}={g.Value}")));
    }

    private Edge[] InterfaceCalls(int sid) => Outgoing(sid).Where(e => e.Kind == 1 && e.Certainty == 1 && Visible(e))
        .SelectMany(e => Graph.Adjacent(e.Target, "incoming"))
        .Where(e => e.Kind == 4 && e.Certainty == 1 && Visible(e)).Distinct().ToArray();

    private Edge[]? AddResult(Symbol symbol, bool details, bool includeExamples = true)
    {
        if (symbol.Kind != "method")
        {
            results.Add(symbol);
            return null;
        }
        var hints = cache.Hints ??= CallerHints.Read(reader, token);
        var matches = hints.Matches(symbol.Name, Flag("includeTests"));
        var known = hints.CodeCoverage != "unknown";
        var dynamicCount = matches.Count(c => c.Dynamic);
        CallExample[] examples = !includeExamples || matches.Length == 0 ? [] :
            matches.OrderBy(c => c.Path, StringComparer.Ordinal).ThenBy(c => c.Line).ThenBy(c => c.Column)
            .Take(3).Select(c => new CallExample(c.Path, c.Line, c.Column, c.Dynamic ? "dynamic" : "unresolved", Stale(c.Path))).ToArray();
        var via = details ? InterfaceCalls(symbol.Sid) : null;
        int? direct = details ? Graph.Adjacent(symbol.Sid, "incoming").Count(e => e.Kind == 4 && e.Certainty == 1 && Visible(e)) : null;
        var evidence = new CallerEvidence(hints.CodeCoverage, direct, via?.Select(e => e.Source).Distinct().Count(),
            known ? dynamicCount : null, known ? matches.Length - dynamicCount : null, examples);
        results.Add(symbol with { CallerEvidence = evidence });
        if (details)
            output.AppendLine($"callers [#{symbol.Sid}]: {direct} direct, {evidence.InterfaceCallers} via interface, code={hints.CodeCoverage}");
        else if (hints.CodeCoverage != "CompleteWithinScope")
            output.AppendLine($"  code={hints.CodeCoverage}");
        if (matches.Length != 0)
        {
            output.AppendLine($"  name matches only: {dynamicCount} dynamic, {matches.Length - dynamicCount} unresolved");
            if (details)
                foreach (var site in examples)
                    output.AppendLine($"  ? {site.Kind} {site.Path}:{site.Line}:{site.Column}" + (site.StaleLines ? " [stale-lines]" : ""));
        }
        return via;
    }

    private void Inspect(Symbol symbol, Edge[]? via)
    {
        var sid = symbol.Sid;
        Facets(sid);
        if (symbol.Kind == "interface")
        {
            var implementations = Graph.Adjacent(sid,"incoming").Where(e => e.Kind == 1 && e.Certainty == 1 && Visible(e)).ToArray();
            if (implementations.Length > 0)
            {
                output.AppendLine("## impl_bridge");
                var impls = implementations.OrderByDescending(e => Graph.InDegree(e.Source)).Take(4).ToArray();
                foreach (var impl in impls)
                {
                    output.Append($"=> {Summary(Get(impl.Source))}");
                    foreach (var reg in Graph.Adjacent(sid,"outgoing").Where(e => e.Kind is >= 6 and <= 10 && e.Target == impl.Source))
                        output.Append($" ({reg.Name} at {Site(reg)})");
                    output.AppendLine();
                }
                if (implementations.Length > 4)
                    output.AppendLine($"... +{implementations.Length - 4} more implementations (query relations with edgeKinds:[\"implements\"])");
                foreach (var impl in impls)
                    foreach (var e in Outgoing(impl.Source)
                        .Where(e => e.Kind is >= 4 and <= 15 or >= 23 && Visible(e)).OrderByDescending(e => e.Hits).Take(5))
                        Show(e,e.Source);
            }
        }
        else
        {
            var calls = via ?? InterfaceCalls(sid);
            if (calls.Length > 0)
            {
                output.AppendLine($"## calls_via_interface ({calls.Sum(e => e.Hits)})");
                foreach (var e in calls.Take(5)) Show(e,e.Target);
            }
        }
        foreach (var pair in Members(sid).SelectMany(id => Graph.Adjacent(id).Select(e => (id,e)))
            .Where(x => x.e.Kind is < 18 or >= 23 && Visible(x.e) && !(symbol.Kind == "interface" && x.id == sid && x.e.Kind == 1))
            .OrderByDescending(x => x.e.Kind is 16 or 17 or 27)
            .ThenByDescending(x => x.e.Hits).Take(12)) Show(pair.e,pair.id);
    }

    private static readonly string[] ImpactFields = ["affectedTests","affectedEndpoints","affectedDocs"];

    private int ImpactSeed(string term)
    {
        token.ThrowIfCancellationRequested();
        if (reader.HasOverlay || term.StartsWith('#') || Text("scope", "all") != "all") return Resolve(term).Sid;
        if (cache.ImpactSeeds.TryGetValue(term, out var sid)) return sid;
        using var exact = reader.Command("""
            SELECT s.sid FROM symbols s JOIN all_files f USING(file_id) JOIN (
                SELECT min(sid) AS sid FROM (SELECT sid FROM exact_catalog WHERE name=$q OR full_name=$q LIMIT 2)
                HAVING count(*)=1
            ) uniqueMatch ON s.sid=uniqueMatch.sid
            """, ("$q", term.ToLowerInvariant()));
        if (exact.ExecuteScalar() is not long id) return Resolve(term).Sid;
        if (cache.ImpactSeeds.Count >= 512) cache.ImpactSeeds.Clear();
        return cache.ImpactSeeds[term] = checked((int)id);
    }

    internal string Impact()
    {
        RequireCurrentMarkdown();
        var epoch = reader.Generation;
        var mode = Mode;
        var targets = cache.PrepareImpact(reader,token);
        List<string>[] groups = [[],[],[]];
        var changed = request.GitDiff?.Invoke(reader);
        var roots = changed?.Sids ?? Seeds().Distinct().ToArray();
        var truncated = changed?.Incomplete == true;
        var seeds = new List<string>();
        var budget = 1850;
        if (changed == null)
        {
            foreach (var seed in Terms("symbols","symbol")) AddSeed(seed);
        }
        else foreach (var sid in roots)
        {
            var symbol = Get(sid);
            if (!AddSeed($"{symbol.FullName} [#{sid}]")) break;
        }
        var hops = new Dictionary<string,int>(StringComparer.Ordinal);
        var distance = 0;
        bool AddSeed(string value)
        {
            var length = JsonEncodedText.Encode(value).EncodedUtf8Bytes.Length + 3;
            if (budget - length < 1350)
            {
                truncated = true;
                return false;
            }
            budget -= length;
            seeds.Add(value);
            return true;
        }
        var limit = Number("limit",0);
        var capacity = limit == 0 ? budget / 3 : limit;
        var distinct = new BitArray(targets.Labels.Count);
        var level = new List<int>();
        var remainingBytes = new[] {budget,budget,budget};
        List<int>? previewOrder = limit == 0 ? [0,1,2] : null;
        byte needed = 224;
        Graph.Impact(roots, (sid,depth,resolved) =>
        {
            distance = depth;
            if (sid >= targets.BySid.Length) return;
            var rank = targets.BySid[sid] - 1;
            if (rank < 0) return;
            var id = targets.LabelIds[rank];
            if (!distinct[id] && (needed & (32 << targets.Labels[id].Group)) != 0)
                level.Add(resolved ? rank : rank + targets.LabelIds.Length);
        }, token, CompleteLevel);

        byte CompleteLevel()
        {
            level.Sort();
            foreach (var priority in level)
            {
                var id = targets.LabelIds[priority % targets.LabelIds.Length];
                var (group,label) = targets.Labels[id];
                if (distinct[id] || (needed & (32 << group)) == 0) continue;
                distinct[id] = true;
                if (groups[group].Count == capacity ||
                    limit == 0 && (remainingBytes[group] -= cache.EncodeLabel(label).EncodedUtf8Bytes.Length * 2 + 8) < 0)
                {
                    truncated = true;
                    needed &= (byte)~(32 << group);
                }
                else
                {
                    if (groups[group].Count != 0) previewOrder?.Add(group);
                    groups[group].Add(label);
                    hops.TryAdd(label, distance);
                }
            }
            level.Clear();
            for (var g = 0; g < 3; g++)
                if (groups[g].Count == targets.Totals[g]) needed &= (byte)~(32 << g);
            return needed;
        }
        if (previewOrder != null)
        {
            var remaining = budget;
            var next = new int[groups.Length];
            foreach (var category in previewOrder)
            {
                var group = groups[category];
                var i = next[category]++;
                if (i >= group.Count) continue;
                var bytes = cache.EncodeLabel(group[i]).EncodedUtf8Bytes.Length * 2 + 8;
                if (bytes <= remaining) remaining -= bytes;
                else
                {
                    group.RemoveRange(i, group.Count - i);
                    truncated = true;
                }
            }
        }
        var result = limit == 0 ? cache.ImpactBuffer ??= new(2048) : new ArrayBufferWriter<byte>(2048);
        result.ResetWrittenCount();
        using (var writer = new Utf8JsonWriter(result))
        {
            writer.WriteStartObject();
            writer.WriteNumber("epoch",epoch);
            writer.WriteString("mode",mode);
            writer.WriteString("changeScope",changed?.ChangeScope ??
                (seeds.Count > 0 && seeds.All(s => Path.GetExtension(s).ToLowerInvariant() is ".md" or ".mdx" or ".markdown")
                    ? "docs-only" : "local"));
            writer.WriteStartArray("seeds");
            foreach (var seed in seeds) writer.WriteStringValue(seed);
            writer.WriteEndArray();
            for (var i = 0; i < groups.Length; i++)
            {
                writer.WriteStartArray(ImpactFields[i]);
                foreach (var value in groups[i]) writer.WriteStringValue(cache.EncodeLabel(value));
                writer.WriteEndArray();
            }
            writer.WriteStartObject("hops");
            foreach (var group in groups)
                foreach (var label in group)
                    if (hops.Remove(label,out var depth)) writer.WriteNumber(cache.EncodeLabel(label),depth);
            writer.WriteEndObject();
            writer.WriteBoolean("truncated",truncated);
            writer.WriteEndObject();
        }
        return Encoding.UTF8.GetString(result.WrittenSpan);

        IEnumerable<int> Seeds()
        {
            foreach (var term in Terms("symbols","symbol"))
            {
                var path = term.Replace('\\','/');
                if (path.StartsWith("./",StringComparison.Ordinal)) path = path[2..];
                if (Path.GetExtension(path).ToLowerInvariant() is ".cs" or ".razor" or ".js" or ".md" or ".markdown" or ".mdx")
                {
                    using var file = reader.Command("SELECT file_id FROM all_files WHERE path=$path", ("$path",path));
                    if (file.ExecuteScalar() is not long fileId)
                        throw new IndexStoreException("SYMBOL_NOT_FOUND", $"No indexed file at {path}.");
                    foreach (var sid in Sids("""
                        SELECT sid FROM symbols WHERE file_id=$file UNION SELECT sid FROM symbol_partials WHERE file_id=$file
                        """, ("$file",fileId))) yield return sid;
                }
                else yield return ImpactSeed(term);
            }
        }
    }

    private void Relations(Symbol source)
    {
        var kinds = Terms("edgeKinds").ToHashSet(StringComparer.Ordinal);
        var direction = Text("direction","both");
        var limit = Number("limit",50);
        Facets(source.Sid);
        bool Include(Edge e) => (kinds.Count > 0 ? kinds.Contains(e.Name) : e.Kind is not (18 or 19 or 20)) && Visible(e);
        if (Text("to") is { Length: > 0 } targetName)
        {
            var target = Summary(Resolve(targetName));
            AddResult(target, true);
            var count = 0;
            foreach (var path in Graph.Shortest(source.Sid,target.Sid,direction,
                e => e.Certainty == 1 && (kinds.Count != 0 ? Include(e) : e.Kind is <= 15 or 19 or 20 or >= 23 && Visible(e)),token))
            {
                output.AppendLine($"path {++count} ({path.Length} hops)");
                var id = source.Sid;
                foreach (var e in path) { Show(e,id); id = e.Other(id); }
            }
            if (count == 0) output.AppendLine("No path within 8 hops.");
            return;
        }
        var seen = new HashSet<Edge>();
        var frontier = new HashSet<int> {source.Sid};
        for (var depth = 0; depth < Number("depth",1); depth++)
        {
            var next = new HashSet<int>();
            foreach (var id in frontier.SelectMany(Members))
            {
                token.ThrowIfCancellationRequested();
                foreach (var e in Graph.Adjacent(id,direction).Where(Include))
                {
                    if (!seen.Add(e)) continue;
                    if (seen.Count > limit) { output.AppendLine("… narrow edgeKinds or raise limit"); return; }
                    Show(e,id);
                    next.Add(e.Other(id));
                }
            }
            frontier = next;
        }
    }

    private Symbol Summary(Symbol symbol) => Stale(symbol.Path) ? symbol with { StaleLines = true } : symbol;

    private bool Stale(string path) => stale.TryGetValue(path, out var cached) ? cached : stale[path] = Changed(path);

    private bool Changed(string path)
    {
        using var command = reader.Command("SELECT size,mtime_ns,sha256 FROM files WHERE path=$path AND kind<>4", ("$path",path));
        using var rows = command.ExecuteReader();
        if (!rows.Read()) return false;
        ValidateRelativePath(path);
        var file = new FileInfo(IndexPaths.Absolute(Path.Combine(root,path)));
        if (!file.Exists || file.Length != rows.GetInt64(0) || file.Length > MaximumInputFileBytes)
            return true;
        if (!request.Trusted)
            return (file.LastWriteTimeUtc.Ticks - DateTime.UnixEpoch.Ticks) * 100 != rows.GetInt64(1);
        using var stream = WorkspaceFile.OpenRead(file.FullName);
        return !SHA256.HashData(stream).AsSpan().SequenceEqual((byte[])rows[2]);
    }

    private Symbol Source(Symbol symbol, bool read, StringBuilder bodies, int max)
    {
        (string Path, SourceFile File, string? Signature)? target = null;
        using var cmd = reader.Command("""
            SELECT f.path,p.start_line,p.end_line,f.kind,f.sha256,f.size,p.outline_blob,p.role,
                   (SELECT signature FROM symbols WHERE sid=$id) FROM (
              SELECT file_id,start_line,end_line,outline_blob,0 AS role FROM symbols WHERE sid=$id
              UNION ALL SELECT file_id,start_line,end_line,NULL,file_role FROM symbol_partials WHERE sid=$id
            ) p JOIN all_files f USING(file_id) ORDER BY role,path,start_line
            """, ("$id",symbol.Sid));
        using var rows = cmd.ExecuteReader();
        while (rows.Read())
        {
            var path = rows.GetString(0);
            var generated = rows.GetInt32(3) == 4;
            if (generated && !Flag("includeGenerated")) continue;
            var first = rows.GetInt32(1);
            var last = rows.GetInt32(2);
            var partial = rows.GetInt32(7) != 0;
            if (!sources.TryGetValue(path, out var source))
            {
                var hash = (byte[])rows[4];
                var size = rows.GetInt64(5);
                source = generated ? new SourceFile(reader.StoredBody(hash,size), false)
                    : SourceFile.Open(root,path,hash,size,cache.LastEdit.Path == path ? cache.LastEdit.File : null,token);
                sources.Add(path,source);
                stale[path] = source.Changed;
                if (source.Changed) cache.LastEdit = (path,source);
            }
            if (source.Changed)
            {
                var span = source.Locate(path,symbol,rows[8] as string,token);
                if (span == null)
                {
                    output.AppendLine($"[stale-lines] Cannot identify a unique declaration in {path}. Run sync.");
                    symbol = symbol with { StaleLines = true };
                    continue;
                }
                (first,last) = span.Value;
                if (!partial) symbol = symbol with { StartLine = first, EndLine = last, StaleLines = !read };
                else if (!read) symbol = symbol with { StaleLines = true };
                remapped = true;
            }
            if (partial) output.AppendLine($"partial: {path}:{first}-{last}" + (source.Changed && !read ? " [stale-lines]" : ""));
            if (request.Diagnostics != null && !generated && path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) &&
                (target == null || source.Changed && !target.Value.File.Changed))
                target = (path, source, rows[8] as string);
            if (bodies.Length >= max) continue;
            if (!source.Changed && !read && !Flag("includeBody") && last-first >= 80)
            {
                if (rows[6] is byte[] outline)
                    bodies.AppendLine($"## outline {path}").AppendLine(Encoding.UTF8.GetString(IndexDatabase.Expand(outline,65536)));
                else bodies.AppendLine($"Use read #{symbol.Sid} for {path}");
                continue;
            }
            var text = source.Text;
            var lines = source.Lines;
            first = Number("startLine",first);
            last = Math.Min(Number("endLine",last),lines.Length);
            if (first < 1 || first > last) throw new IndexStoreException("QUERY_ARGUMENT_INVALID","Use a valid 1-based line range.");
            var start = lines[first-1];
            var end = last == lines.Length ? text.Length : lines[last];
            bodies.AppendLine($"## {path}:{first}-{last}").Append(text.AsSpan(start,Math.Min(max,end-start))).AppendLine();
        }
        if (request.Diagnostics is { } evaluate)
        {
            output.AppendLine("## dirty_diagnostics");
            output.AppendLine(target is { } item
                ? evaluate(reader, symbol with { Path = item.Path }, item.File, item.Signature, Graph)
                : "diagnostics: unavailable (choose a unique C# declaration)");
        }
        return symbol;
    }

    private void CheckDocs()
    {
        var prefix = Text("pathPrefix").Replace('\\','/');
        var excluded = Terms("excludePrefixes").Select(value => value.Replace('\\','/')).ToArray();
        var checks = Terms("checks").ToHashSet(StringComparer.Ordinal);
        var issues = checks.Count == 0 || checks.Contains("docs") ? DocumentationIssues(prefix, excluded) : 0;
        foreach (var issue in ArchitectureChecker.Check(reader, checks, prefix, excluded, token))
            if (++issues <= 100) output.AppendLine(issue);
        output.AppendLine($"issues: {issues}");
    }

    private int DocumentationIssues(string prefix, string[] excluded)
    {
        var omit = reader.BundleRoots.SelectMany(path => new[] { path + "raw/", path + "archive/" })
            .Where(path => prefix != path[..^1] && !prefix.StartsWith(path, StringComparison.Ordinal))
            .Concat(excluded).ToArray();
        bool Skip(string path) => omit.Any(p => path.StartsWith(p, StringComparison.Ordinal));
        using var command = reader.Command("""
            SELECT path,line,raw_target,status FROM doc_links d JOIN all_files f ON d.doc_file_id=f.file_id
            WHERE d.status<>1 AND instr(path,$prefix)=1 ORDER BY path,line
            """, ("$prefix",prefix));
        using var rows = command.ExecuteReader();
        var issues = 0;
        while (rows.Read())
        {
            token.ThrowIfCancellationRequested();
            if (Skip(rows.GetString(0))) continue;
            var name = rows.GetInt32(3) == 2 ? "broken_link" : "unresolved_symbol";
            if (++issues <= 100) output.AppendLine($"{name} {rows.GetString(0)}:{rows.GetInt32(1)} {rows.GetString(2)}");
        }
        if (Flag("checkUnlinkedPublicTypes"))
            foreach (var id in JsonSerializer.Deserialize<int[]>((string)reader.Meta("public_types"))!)
                if (!Graph.Adjacent(id,"incoming").Any(e => e.Kind is 16 or 17) && Allowed(Get(id)) &&
                    Get(id).Path.StartsWith(prefix,StringComparison.Ordinal) && !Skip(Get(id).Path) && ++issues <= 100)
                    output.AppendLine($"unlinked {Get(id)}");
        return issues;
    }
}
