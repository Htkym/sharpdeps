namespace SharpDeps.Index;

using System.Buffers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;
using SharpDeps.Analysis.Core.Text;

public sealed partial class IndexReader
{
    public JsonElement QueryGraph(string operation, JsonElement request, string workspaceRoot, bool trusted, CancellationToken token = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (request.ValueKind != JsonValueKind.Object) throw Invalid();
        var fields = operation switch
        {
            "lookup" => "query queries kind symbol maxResults",
            "find_symbols" => "query queries kinds pathPrefix includeTests maxResultsPerQuery",
            "read_symbols" => "ids projectId variantId maxChars",
            "relations" => "ids projectId variantId direction edgeKinds includeTests includeCandidates maxResults",
            "check_docs" => "pathPrefix checkUnlinkedPublicTypes",
            _ => throw Invalid()
        };
        var allowed = fields.Split(' ').Append("maxMilliseconds").ToHashSet(StringComparer.Ordinal);
        if (request.EnumerateObject().Any(p => !allowed.Remove(p.Name))) throw Invalid();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(Number("maxMilliseconds",2000,30000));
        var ct = deadline.Token;
        using var interrupt = new ReadCancellation(connection,ct);
        try
        {
            var json = operation switch
            {
                "lookup" => Lookup(),
                "find_symbols" => JsonSerializer.SerializeToElement(Find(), GraphJson.Default.FindResult),
                "read_symbols" => JsonSerializer.SerializeToElement(Read(), GraphJson.Default.ReadResult),
                "relations" => JsonSerializer.SerializeToElement(Relations(), GraphJson.Default.RelationResult),
                _ => JsonSerializer.SerializeToElement(Docs(), GraphJson.Default.DocsResult)
            };
            ct.ThrowIfCancellationRequested();
            return json;
        }
        catch (Exception error) when ((error is OperationCanceledException || error is SqliteException { SqliteErrorCode: 9 }) && ct.IsCancellationRequested)
        {
            token.ThrowIfCancellationRequested();
            throw new IndexStoreException("QUERY_TIMEOUT","The saved query exceeded maxMilliseconds.");
        }

        JsonElement Lookup()
        {
            var query = Text("query", 1024);
            if ((query is null) != request.TryGetProperty("queries", out _)) throw Invalid();
            var filter = Text("symbol", 1024);
            var kind = Text("kind", 16);
            if (kind is not (null or "Type" or "Member")) throw Invalid();
            var limit = Number("maxResults", 16, 100);
            if (query is null || !IsDocument(query))
            {
                if (filter is not null) throw Invalid();
                var terms = query is null ? Strings("queries", 1024) : [query];
                if (terms.Any(IsDocument)) throw Invalid();
                var bytes = new ArrayBufferWriter<byte>();
                using var output = new Utf8JsonWriter(bytes);
                output.WriteStartObject();
                output.WriteNumber("generation", header.Generation);
                output.WriteString("coverage", header.Coverage.ToString());
                output.WritePropertyName("at");
                if (query is null) output.WriteStartArray();
                foreach (var term in terms)
                {
                    var rows = FindExactName(term, kind, limit + 1);
                    if (rows.Count == 0) output.WriteNullValue();
                    else if (rows.Count == 1 && rows[0] is { Path: { } sourcePath, Line: { } line })
                        output.WriteStringValue(FormattableString.Invariant($"{sourcePath}:{line}"));
                    else
                    {
                        output.WriteStartObject();
                        output.WriteStartArray("matches");
                        foreach (var row in rows.Take(limit))
                            JsonSerializer.Serialize(output, row, GraphJson.Default.ExactNameLocation);
                        output.WriteEndArray();
                        if (rows.Count > limit) output.WriteBoolean("truncated", true);
                        output.WriteEndObject();
                    }
                }
                if (query is null) output.WriteEndArray();
                output.WriteEndObject();
                output.Flush();
                return JsonElement.Parse(bytes.WrittenSpan);
            }

            if (kind is not null) throw Invalid();
            var path = query.Replace('\\', '/');
            var documents = Rows("""
                SELECT id FROM graph_symbols WHERE generation=$g AND full_name=$path
                AND full_name=$path COLLATE BINARY AND kind='Document'
                """, r => r.GetString(0), ("$path", path));
            if (documents.Count == 0) return Document([], null, "document-not-indexed", false);
            var facts = Rows("""
                SELECT DISTINCT s.id,s.full_name,l.path,l.start_line,e.kind,e.certainty,e.origin,e.start_line
                FROM graph_relations e JOIN graph_symbols s ON s.generation=$g AND s.id=e.target
                LEFT JOIN graph_locations l ON l.generation=$g AND l.logical_id=s.id
                    AND (e.target_occ IS NULL OR l.occurrence_id=e.target_occ)
                WHERE e.generation=$g AND e.doc=$doc AND e.kind IN ('documents_symbol','mentions_symbol')
                AND ($filter IS NULL OR s.name=$filter COLLATE BINARY OR s.full_name=$filter COLLATE BINARY)
                ORDER BY s.full_name,l.path,l.start_line,s.id,e.start_line,e.kind,e.certainty,e.origin LIMIT $cap
                """, r => (Id:r.GetString(0), Name:r.GetString(1), Path:Str(r,2), Line:Int(r,3),
                    Binding:new LookupBinding(r.GetString(4),r.GetString(5),Str(r,6),Int(r,7))),
                ("$doc", documents.Single()), ("$filter", filter), ("$cap", limit + 1));
            var matches = facts.Take(limit).GroupBy(f => (f.Id, f.Name, f.Path, f.Line))
                .Select(g => new LookupMatch(g.Key.Name, g.Key.Path, g.Key.Line, g.Select(f => f.Binding).ToArray())).ToArray();
            var remaining = limit - Math.Min(limit, facts.Count);
            var issues = Rows("""
                SELECT DISTINCT target,reason,start_line FROM graph_doc_issues WHERE generation=$g
                AND category='unresolvedSymbols' AND path=$path AND ($filter IS NULL OR target=$filter
                    OR substr(target,-length($filter)-1)='.' || $filter)
                ORDER BY start_line,target,reason LIMIT $cap
                """, r => new LookupIssue(r.GetString(0),r.GetString(1),Int(r,2)), ("$path",path), ("$filter",filter), ("$cap",remaining+1));
            return Document(matches, issues.Count == 0 || remaining == 0 ? null : issues.Take(remaining).ToArray(),
                null, facts.Count > limit || issues.Count > remaining);

            JsonElement Document(LookupMatch[] items, LookupIssue[]? unresolved, string? missing, bool truncated) =>
                JsonSerializer.SerializeToElement(new LookupResult(header.Generation, header.Coverage.ToString(), items, unresolved, missing, truncated),
                    GraphJson.Default.LookupResult);

            static bool IsDocument(string term) => Path.GetExtension(term).ToLowerInvariant() is ".md" or ".markdown" or ".mdx";
        }

        List<ExactNameLocation> FindExactName(string term, string? kind, int limit)
        {
            return Rows("""
                WITH named(id) AS (
                    SELECT id FROM graph_symbols WHERE generation=$g AND name=$name AND name=$name COLLATE BINARY
                    UNION SELECT id FROM graph_symbols WHERE generation=$g AND full_name=$name AND full_name=$name COLLATE BINARY)
                SELECT DISTINCT s.id,s.kind,s.full_name,l.path,l.start_line FROM named
                JOIN graph_symbols s ON s.generation=$g AND s.id=named.id AND s.kind IN ('Type','Member')
                LEFT JOIN graph_locations l ON l.generation=$g AND l.logical_id=s.id
                WHERE ($kind IS NULL OR s.kind=$kind)
                ORDER BY s.full_name,l.path,l.start_line,s.id LIMIT $cap
                """, r => new ExactNameLocation(r.GetString(0),r.GetString(1),r.GetString(2),Str(r,3),Int(r,4)),
                ("$name",term), ("$kind",kind), ("$cap",limit));

        }

        FindResult Find()
        {
            if (request.TryGetProperty("query",out _) == request.TryGetProperty("queries",out _)) throw Invalid();
            string[] queries = Text("query",1024) is {} text ? text.Split((char[]?)null,StringSplitOptions.RemoveEmptyEntries) : Strings("queries",1024);
            if (queries.Length is 0 or > 32) throw Invalid();
            var kinds = Strings("kinds",16);
            if (kinds.Any(k => k is not ("Type" or "Member" or "Document" or "Section"))) throw Invalid();
            var kindsJson = EncodedKinds(kinds);
            var prefix = Text("pathPrefix",1024);
            var includeTests = Flag("includeTests",true);
            var max = Number("maxResultsPerQuery",8,100);
            var groups = new List<MatchGroup>();
            foreach (var term in queries)
            {
                var pattern = term.Replace("!", "!!").Replace("%", "!%").Replace("_", "!_") + "%";
                var hits = Search("""
                    s.id IN (SELECT id FROM graph_symbols WHERE generation=$g AND name LIKE $match ESCAPE '!'
                        UNION SELECT id FROM graph_symbols WHERE generation=$g AND full_name LIKE $match ESCAPE '!')
                    """, pattern);
                if (hits.Count <= max)
                {
                    hits = term.EnumerateRunes().Take(3).Count() < 3
                        ? Search("(instr(lower(s.name),lower($match))>0 OR instr(lower(s.full_name),lower($match))>0)", term)
                        : Search("""
                            s.id IN (SELECT m.id FROM graph_name_fts JOIN graph_fts_ids m ON m.rowid=graph_name_fts.rowid
                                WHERE graph_name_fts MATCH $match AND m.generation=$g)
                            """, "\"" + term.Replace("\"", "\"\"") + "\"");
                }
                var matches = hits.Take(max).Select(hit => new Match(hit.Id,hit.Kind,hit.Name,hit.FullName,Locations(hit.Id,null,null,prefix))).ToArray();
                groups.Add(new(term,matches,hits.Count > max));

                List<GraphHit> Search(string predicate, string value)
                {
                    var sql = $"""
                        SELECT s.id,s.kind,s.name,s.full_name FROM graph_symbols s WHERE s.generation=$g AND {predicate}
                        AND ($tests OR s.is_test=0) AND ($kinds='[]' OR s.kind IN (SELECT value FROM json_each($kinds)))
                        AND ($prefix IS NULL OR EXISTS(SELECT 1 FROM graph_locations l WHERE l.generation=$g AND l.logical_id=s.id AND instr(l.path,$prefix)=1))
                        ORDER BY CASE WHEN s.name=$term OR s.full_name=$term THEN 0 WHEN instr(lower(s.name),lower($term))=1 OR instr(lower(s.full_name),lower($term))=1 THEN 1 ELSE 2 END,
                          s.rank,s.full_name,s.id LIMIT $limit
                        """;
                    return Rows(sql,r => new GraphHit(r.GetString(0),r.GetString(1),r.GetString(2),r.GetString(3)),
                        ("$term",term),("$tests",includeTests),("$kinds",kindsJson),("$prefix",prefix),
                        ("$limit",max+1),("$match",value));
                }
            }
            return new(header.Generation,groups);
        }

        ReadResult Read()
        {
            var ids = Ids();
            var variant = Text("variantId",128);
            var project = Text("projectId",128);
            var remaining = Number("maxChars",24000,1000000);
            if (!trusted) throw new IndexStoreException("WORKSPACE_UNTRUSTED","Reading saved source requires workspace trust.");
            var root = IndexPaths.Absolute(workspaceRoot);
            var results = new List<DeclarationGroup>();
            var contents = new Dictionary<string,string>();
            foreach (var id in ids)
            {
                var items = new List<Declaration>();
                foreach (var location in Locations(id,variant,project,null))
                {
                    ct.ThrowIfCancellationRequested();
                    if (location.Length > remaining) { items.Add(new(location,null,"SOURCE_BUDGET")); continue; }
                    if (!contents.TryGetValue(location.SourceId,out var body))
                    {
                        body = Source(root,location.SourceId);
                        contents.Add(location.SourceId,body);
                    }
                    if (location.Start < 0 || location.Length < 0 || location.Start > body.Length - location.Length)
                        throw new IndexStoreException("INDEX_INVALID_SNAPSHOT","Saved location exceeds the selected source.");
                    items.Add(new(location,body.Substring(location.Start,location.Length),null));
                    remaining -= location.Length;
                }
                results.Add(new(id,items));
            }
            return new(header.Generation,results);
        }

        RelationResult Relations()
        {
            var ids = Ids();
            var project = Text("projectId",128);
            var variant = Text("variantId",128);
            var direction = Text("direction",16) ?? "outgoing";
            if (direction is not ("incoming" or "outgoing")) throw Invalid();
            var incoming = direction == "incoming";
            var kinds = EncodedKinds(Strings("edgeKinds",128));
            var tests = Flag("includeTests",true);
            var candidates = Flag("includeCandidates",false);
            var remaining = Number("maxResults",32,256);
            var groups = new List<RelationGroup>();
            foreach (var id in ids)
            {
                const string logical = "(SELECT logical_id FROM occurrences WHERE generation=$g AND id=$id)";
                var (access, predicate) = (id[..5], incoming) switch
                {
                    ("hocc_", true) => ("INDEXED BY graph_incoming", "target=" + logical + " AND target_occ=$id"),
                    ("hocc_", false) => ("INDEXED BY graph_outgoing", "source=" + logical + " AND source_occ=$id"),
                    (_, true) => ("INDEXED BY graph_incoming", "target=$id"),
                    ("hdoc_", false) => ("NOT INDEXED", """
                        rowid IN (SELECT rowid FROM graph_relations WHERE generation=$g AND source=$id
                            UNION ALL SELECT rowid FROM graph_relations WHERE generation=$g AND doc=$id)
                        """),
                    _ => ("INDEXED BY graph_outgoing", "source=$id")
                };
                var edges = Rows($"""
                    SELECT min(id),source,target,
                        CASE WHEN count(*)=1 THEN min(source_occ) END,
                        CASE WHEN count(*)=1 THEN min(target_occ) END,
                        CASE WHEN count(*)=1 THEN min(variant) END,
                        kind,certainty,origin,path,start_line,end_line,
                        json_group_array(json_object('id',id,'variantId',variant,'sourceOccurrenceId',source_occ,'targetOccurrenceId',target_occ) ORDER BY id)
                    FROM graph_relations {access} WHERE generation=$g AND {predicate}
                    AND ($kinds='[]' OR kind IN (SELECT value FROM json_each($kinds)))
                    AND ($tests OR is_test=0) AND ($candidates OR certainty='Resolved')
                    AND ($project IS NULL OR project=$project) AND ($variant IS NULL OR variant=$variant)
                    GROUP BY source,target,kind,certainty,origin,path,start_offset,length,
                        CASE WHEN start_offset IS NULL THEN id END
                    ORDER BY kind,min(id) LIMIT $limit
                    """,r => new Relation(r.GetString(0),r.GetString(1),r.GetString(2),Str(r,3),Str(r,4),Str(r,5),
                        r.GetString(6),r.GetString(7),Str(r,8),Str(r,9),Int(r,10),Int(r,11),JsonElement.Parse(r.GetString(12))),
                    ("$id",id),("$kinds",kinds),("$tests",tests),("$candidates",candidates),
                    ("$project",project),("$variant",variant),("$limit",remaining + 1));
                var truncated = edges.Count > remaining;
                if (truncated) edges.RemoveAt(remaining);
                groups.Add(new(id,edges,truncated));
                remaining -= edges.Count;
            }
            return new(header.Generation,groups);
        }

        DocsResult Docs()
        {
            var prefix = Text("pathPrefix",1024);
            const int detailLimit = 256;
            var counts = Rows("SELECT category,count(*) FROM graph_doc_issues WHERE generation=$g AND ($prefix IS NULL OR instr(path,$prefix)=1) GROUP BY category",
                r => (category:r.GetString(0),count:r.GetInt64(1)),("$prefix",prefix)).ToDictionary(i => i.category,i => i.count);
            var unresolvedCount = counts.GetValueOrDefault("unresolvedSymbols");
            var brokenCount = counts.GetValueOrDefault("brokenLinks");
            var unlinked = Flag("checkUnlinkedPublicTypes",false) ? Rows("""
                SELECT s.id,s.full_name,count(*) OVER () FROM graph_symbols s WHERE s.generation=$g AND s.kind='Type' AND s.is_public=1
                AND NOT EXISTS(SELECT 1 FROM graph_relations e WHERE e.generation=$g AND e.target=s.id AND e.kind='documents_symbol')
                AND ($prefix IS NULL OR EXISTS(SELECT 1 FROM graph_locations l WHERE l.generation=$g AND l.logical_id=s.id AND instr(l.path,$prefix)=1))
                ORDER BY s.full_name,s.id LIMIT $limit
                """,r => (id:r.GetString(0),name:r.GetString(1),count:r.GetInt64(2)),("$prefix",prefix),("$limit",detailLimit)) : [];
            var unlinkedCount = unlinked.FirstOrDefault().count;
            return new(header.Generation, Issues("unresolvedSymbols"), Issues("brokenLinks"),
                unlinked.Select(u => new UnlinkedType(u.id,u.name)).ToArray(), new(unresolvedCount,brokenCount,unlinkedCount),
                unresolvedCount>detailLimit || brokenCount>detailLimit || unlinkedCount>detailLimit);

            List<DocIssue> Issues(string category) => Rows("""
                SELECT path,target,reason,start_line,end_line FROM graph_doc_issues WHERE generation=$g
                AND category=$category AND ($prefix IS NULL OR instr(path,$prefix)=1)
                ORDER BY path,start_line,target LIMIT $limit
                """,r => new DocIssue(category,r.GetString(0),r.GetString(1),r.GetString(2),Int(r,3),Int(r,4)),
                ("$category",category),("$prefix",prefix),("$limit",detailLimit));
        }

        GraphLocation[] Locations(string id,string? variant,string? project,string? prefix)
        {
            var by = id.StartsWith("hocc_",StringComparison.Ordinal) ? "occurrence_id" : "logical_id";
            var locations = Rows($"""
                SELECT source_id,path,start_offset,length,start_line,end_line,variant_id,occurrence_id FROM graph_locations
                WHERE generation=$g AND {by}=$id AND ($v IS NULL OR variant_id=$v) AND ($p IS NULL OR project_id=$p)
                  AND ($prefix IS NULL OR instr(path,$prefix)=1) ORDER BY path,start_offset,length,variant_id
                """,r => new { source=r.GetString(0),path=r.GetString(1),start=r.GetInt32(2),length=r.GetInt32(3),
                    first=r.GetInt32(4),last=r.GetInt32(5),variant=Str(r,6),occ=Str(r,7) },
                ("$id",id),("$v",variant),("$p",project),("$prefix",prefix));
            return locations.GroupBy(l => (l.source,l.path,l.start,l.length,l.first,l.last)).Select(g =>
                new GraphLocation(g.Key.source,g.Key.path,g.Key.start,g.Key.length,g.Key.first,g.Key.last,
                    g.Select(l => l.variant).OfType<string>().Distinct().ToArray(),g.Select(l => l.occ).OfType<string>().Distinct().ToArray())).ToArray();
        }

        string Source(string root,string source)
        {
            var file = Rows("SELECT path,json_extract(json,'$.kind'),json_extract(json,'$.byteLength'),json_extract(json,'$.contentHash') FROM files WHERE generation=$g AND source_id=$id AND deleted=0",
                r => new { path=r.GetString(0),kind=r.GetString(1),size=r.GetInt64(2),hash=r.GetString(3) },("$id",source)).Single();
            if (file.size < 0 || file.size > IndexSnapshotValidator.MaximumInputFileBytes) throw Changed();
            byte[] bytes;
            if (file.kind is IndexFileKinds.GeneratedSource or IndexFileKinds.PackageSource)
            {
                var table = file.kind == IndexFileKinds.GeneratedSource ? "generated_bodies" : "package_bodies";
                var stored = Rows($"SELECT body FROM {table} WHERE generation=$g AND source_id=$id",r => r.GetString(0),("$id",source)).Single();
                bytes = Encoding.UTF8.GetBytes(stored);
            }
            else
            {
                IndexSnapshotValidator.ValidateRelativePath(file.path);
                var path = IndexPaths.Absolute(Path.GetFullPath(file.path,root));
                try
                {
                    using var input = new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read);
                    if (input.Length != file.size) throw Changed();
                    bytes = new byte[checked((int)file.size)];
                    input.ReadExactly(bytes);
                    if (input.ReadByte() != -1) throw Changed();
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw Changed(); }
            }
            ct.ThrowIfCancellationRequested();
            if (bytes.LongLength != file.size || !Convert.ToHexString(SHA256.HashData(bytes)).Equals(file.hash,StringComparison.OrdinalIgnoreCase))
                throw Changed();
            return SourceTextEncoding.Decode(bytes);
        }
        List<T> Rows<T>(string sql,Func<SqliteDataReader,T> read,params (string Name,object? Value)[] values)
        {
            ct.ThrowIfCancellationRequested();
            using var command = IndexDatabase.Command(connection,transaction,sql,("$g",header.Generation));
            foreach (var (name,value) in values)
                command.Parameters.AddWithValue(name,value ?? DBNull.Value);
            using var rows = command.ExecuteReader();
            var list = new List<T>();
            while (rows.Read()) { ct.ThrowIfCancellationRequested(); list.Add(read(rows)); }
            return list;
        }
        static string EncodedKinds(string[] kinds) => kinds.Length == 0 ? "[]" : JsonSerializer.Serialize(kinds, GraphJson.Default.StringArray);

        string[] Ids()
        {
            var ids = Strings("ids",128);
            if (ids.Length == 0 || ids.Any(id => id.Length != 69 || id.AsSpan(5).ContainsAnyExcept("0123456789abcdef")
                || !(id.StartsWith("hsym_",StringComparison.Ordinal) || id.StartsWith("hocc_",StringComparison.Ordinal)
                || id.StartsWith("hdoc_",StringComparison.Ordinal) || id.StartsWith("hsec_",StringComparison.Ordinal)))) throw Invalid();
            return ids.Distinct(StringComparer.Ordinal).ToArray();
        }
        string[] Strings(string key,int maximum)
        {
            if (!request.TryGetProperty(key,out var value)) return [];
            if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() is < 1 or > 32) throw Invalid();
            return value.EnumerateArray().Select(v => StringValue(v,maximum)).ToArray();
        }
        string? Text(string key,int maximum) => request.TryGetProperty(key,out var value) ? StringValue(value,maximum) : null;
        static string StringValue(JsonElement value,int maximum) => value.ValueKind == JsonValueKind.String && value.GetString() is {} s
            && !string.IsNullOrWhiteSpace(s) && s.Length<=maximum && !s.Any(char.IsControl) ? s : throw Invalid();
        int Number(string key,int fallback,int maximum) => !request.TryGetProperty(key,out var v) ? fallback
            : v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i) && i>=1 && i<=maximum ? i : throw Invalid();
        bool Flag(string key,bool fallback) => !request.TryGetProperty(key,out var v) ? fallback
            : v.ValueKind == JsonValueKind.True || (v.ValueKind == JsonValueKind.False ? false : throw Invalid());
        static string? Str(SqliteDataReader r,int column) => r.IsDBNull(column) ? null : r.GetString(column);
        static int? Int(SqliteDataReader r,int column) => r.IsDBNull(column) ? null : r.GetInt32(column);
        static IndexStoreException Invalid() => new("ARGUMENT_INVALID","Invalid graph query arguments.");
        static IndexStoreException Changed() => new("SOURCE_CHANGED_SINCE_SNAPSHOT","The selected source differs from its saved hash.");
    }

    internal sealed record ExactNameLocation([property: JsonIgnore] string Id, string Kind, string Name, string? Path, int? Line);

    [JsonConverter(typeof(LookupBindingConverter))]
    private sealed record LookupBinding(string Kind, string Certainty, string? Origin, int? Line);
    private sealed class LookupBindingConverter : JsonConverter<LookupBinding>
    {
        public override void Write(Utf8JsonWriter writer, LookupBinding value, JsonSerializerOptions options)
        {
            writer.WriteStartArray();
            writer.WriteStringValue(value.Kind);
            writer.WriteStringValue(value.Certainty);
            writer.WriteStringValue(value.Origin);
            if (value.Line is { } line) writer.WriteNumberValue(line);
            else writer.WriteNullValue();
            writer.WriteEndArray();
        }

        public override LookupBinding Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) =>
            throw new NotSupportedException();
    }

    private sealed record LookupIssue(string Name, string Reason, int? Line);
    private sealed record LookupMatch(string Name, string? Path, int? Line,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] LookupBinding[]? Bindings);
    private sealed record LookupResult(long Generation, string Coverage, LookupMatch[] Matches,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] LookupIssue[]? Unresolved,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Missing,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Truncated);
    private sealed record GraphHit(string Id, string Kind, string Name, string FullName);

    private sealed record GraphLocation(string SourceId, string Path, int Start, int Length, int StartLine, int EndLine, string[] Variants, string[] Occurrences)
    {
        public GraphSpan Span => new(Start, Length);
    }

    private readonly record struct GraphSpan(int Start, int Length);
    private sealed record Match(string Id, string Kind, string Name, string FullName, GraphLocation[] Locations);
    private sealed record MatchGroup(string Query, Match[] Matches, bool Truncated);
    private sealed record FindResult(long Generation, List<MatchGroup> Results);
    private sealed record DocIssue(string Category, string Path, string Target, string Reason, int? StartLine, int? EndLine);
    private sealed record UnlinkedType(string Id, string Name);
    private sealed record IssueCounts(long UnresolvedSymbols, long BrokenLinks, long UnlinkedPublicTypes);
    private sealed record DocsResult(long Generation, List<DocIssue> UnresolvedSymbols, List<DocIssue> BrokenLinks,
        UnlinkedType[] UnlinkedPublicTypes, IssueCounts Counts, bool Truncated);

    private sealed record Declaration(GraphLocation Location,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Text,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Omission);
    private sealed record DeclarationGroup(string Id, List<Declaration> Declarations);
    private sealed record ReadResult(long Generation, List<DeclarationGroup> Results);
    private sealed record Relation(string Id, string SourceId, string TargetId, string? SourceOccurrenceId, string? TargetOccurrenceId,
        string? VariantId, string Kind, string Certainty, string? Origin, string? Path, int? StartLine, int? EndLine, JsonElement Bindings);
    private sealed record RelationGroup(string Id, List<Relation> Relations, bool Truncated);
    private sealed record RelationResult(long Generation, List<RelationGroup> Results);

    [JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
    [JsonSerializable(typeof(string[]))]
    [JsonSerializable(typeof(ReadResult))]
    [JsonSerializable(typeof(RelationResult))]
    [JsonSerializable(typeof(ExactNameLocation))]
    [JsonSerializable(typeof(LookupResult))]
    [JsonSerializable(typeof(FindResult))]
    [JsonSerializable(typeof(DocsResult))]
    private partial class GraphJson : JsonSerializerContext;
}
