namespace SharpDeps.Index;

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SharpDeps.Analysis.Contracts.Harness;

internal sealed record ReplacedMember(HarnessLegacyReference Legacy, string Signature);

internal sealed record MemberInsertion(string SourceId, int Offset, int Length, int Lines,
    HarnessNode Owner, HarnessNode Member, HarnessSymbolOccurrence Occurrence, HarnessLegacyReference Legacy,
    IndexReuseSymbol Binding, IndexSearchText Search, HarnessEdge Signature, ReplacedMember? Previous = null)
{
    internal const int MaximumAdditionalEdges = 256;
    public HarnessEdge[] AdditionalEdges { get; init; } = [];
    internal int EdgeChange => 1 + AdditionalEdges.Length;
    internal int NodeChange => Previous == null ? 1 : 0;
    internal long SearchChange => Previous == null ? EvidenceParts.SearchLength([Search]) : Search.Signature.Length - Previous.Signature.Length;

    internal void Write(int[] starts, GraphProjection.Insert execute, Func<string, object?> scalar,
        string? workspace, CancellationToken token)
    {
        var (table, file, owner, sid, ordinal) = MarkdownBindings.ChangeMember(
            (byte[])scalar("SELECT value FROM meta WHERE key='symbol_ids'")!, Search.Path, Owner.Id, Member.Id,
            Previous?.Legacy.NodeId, Previous == null ? Convert.ToInt32(scalar("SELECT max(sid) FROM symbols")) : 0, token);
        execute("UPDATE symbols SET outline_blob=$outline WHERE sid=$owner",
            ("$outline",Owner.Outline == null ? null : IndexDatabase.Compress(Encoding.UTF8.GetBytes(Owner.Outline))), ("$owner",owner));
        if (Previous is { } old)
        {
            if (Lines != 0 || old.Legacy.NodeId == Member.Id || old.Legacy.OccurrenceId == null) throw Invalid();
            execute("""
                UPDATE symbols SET signature=$new WHERE sid=$sid AND file_id=$file AND signature=$old AND full_name=$name
                """, ("$new",Search.Signature), ("$sid",sid), ("$file",file), ("$old",old.Signature), ("$name",Binding.FullName));
            if (Convert.ToInt32(scalar("SELECT changes()")) != 1) throw Invalid();
            var prior = GraphProjection.Terms(Member.Name, Binding.FullName, Search.Path, Search with { Signature = old.Signature });
            execute("INSERT INTO search_fts(search_fts,rowid,title_tokens,body_tokens) VALUES('delete',$sid,$title,$body)",
                ("$sid",sid), ("$title",prior.Title), ("$body",prior.Body));
        }
        else
        {
            var line = Array.BinarySearch(starts, Offset);
            line = line < 0 ? ~line : line + 1;
            execute("""
                UPDATE symbols SET start_line=start_line+CASE WHEN start_line>=$line THEN $lines ELSE 0 END,
                    end_line=end_line+$lines WHERE file_id=$file AND end_line>=$line
                """, ("$line",line), ("$lines",Lines), ("$file",file));
            var children = scalar(CsrGraphCache.ChildrenQuery) as byte[];
            execute("UPDATE edges SET first_line=first_line+$lines WHERE site_file_id=$file AND first_line>=$line",
                ("$lines",Lines), ("$file",file), ("$line",line));
            execute("""
                INSERT INTO symbols SELECT $sid,project_id,file_id,$kind,$name,$full,$signature,NULL,$line,$line,0,is_test,0,NULL
                FROM symbols WHERE sid=$owner AND file_id=$file
                """, ("$sid",sid), ("$kind",GraphProjection.SymbolKind(Member, Search)), ("$name",Member.Name), ("$full",Binding.FullName), ("$signature",Search.Signature),
                ("$line",line), ("$owner",owner), ("$file",file));
            if (Convert.ToInt32(scalar("SELECT changes()")) != 1) throw Invalid();
            execute("INSERT INTO edges VALUES($owner,$sid,20,$file,$line,1,1)",
                ("$owner",owner), ("$sid",sid), ("$file",file), ("$line",line));
            if (children != null)
                execute("INSERT OR REPLACE INTO meta VALUES('csr_children',$data)",
                    ("$data", CsrGraphCache.MergeChildren(children, CsrGraphCache.PackOrdered(1, [new(owner, sid, 20)]))));
            var catalog = JsonSerializer.Deserialize<Dictionary<string,List<int>>>(IndexDatabase.Expand(
                (byte[])scalar("SELECT blob FROM exact_catalog WHERE id=1")!))!;
            foreach (var key in new[] { Member.Name.ToLowerInvariant(), Binding.FullName.ToLowerInvariant() }.Distinct())
            {
                if (!catalog.TryGetValue(key, out var matches)) catalog[key] = matches = [];
                matches.Add(sid);
            }
            execute("UPDATE exact_catalog SET blob=$names WHERE id=1",
                ("$names",IndexDatabase.CompressCache(JsonSerializer.SerializeToUtf8Bytes(catalog))));
        }
        var terms = GraphProjection.Terms(Member.Name, Binding.FullName, Search.Path, Search);
        execute("INSERT INTO search_fts(rowid,sid,file_id,scope,title_tokens,body_tokens) VALUES($sid,$sid,$file,'code',$title,$body)",
            ("$sid",sid), ("$file",file), ("$title",terms.Title), ("$body",terms.Body));
        execute("UPDATE meta SET value=$ids WHERE key='symbol_ids'", ("$ids", table));
        if (Previous == null && workspace != null) MarkdownBindings.Insert(workspace, this, ordinal, execute, token);
        var searchSize = checked(Convert.ToInt64(scalar("SELECT value FROM meta WHERE key='code_search_length'"))
            + SearchChange);
        if (searchSize < 0 || searchSize > IndexSnapshotValidator.MaximumSearchTextUtf16) throw Invalid();
        execute("UPDATE meta SET value=$size WHERE key='code_search_length'", ("$size",searchSize));
        execute("UPDATE meta SET value=value+$d WHERE key='code_edge_count'", ("$d",EdgeChange));
        if (Previous == null) execute("UPDATE meta SET value=value+1 WHERE key='markdown_group_count'");
        var bytes = IndexDatabase.Compress(JsonSerializer.SerializeToUtf8Bytes(this));
        execute("INSERT INTO meta VALUES($key,$data)", ("$key",Previous == null ? "member_insertion" : "member_replacement"),
            ("$data",(byte[])[..SHA256.HashData(bytes), ..bytes]));
    }

    internal static MemberInsertion Decode(byte[] data)
    {
        try
        {
            if (data.Length <= 32 || !data.AsSpan(0,32).SequenceEqual(SHA256.HashData(data.AsSpan(32)))) throw Invalid();
            if (JsonSerializer.Deserialize<MemberInsertion>(IndexDatabase.Expand(data[32..])) is not
                { AdditionalEdges.Length: <= MaximumAdditionalEdges, Signature: not null } value ||
                value.AdditionalEdges.Any(e => e == null)) throw Invalid();
            return value;
        }
        catch (Exception e) when (e is JsonException or InvalidDataException or InvalidOperationException) { throw Invalid(); }
    }

    internal IndexSnapshot Apply(IndexSnapshot saved, IReadOnlyDictionary<string,string>? rebound,
        IReadOnlyList<HarnessEdge>? edges)
    {
        var graph = saved.Graph;
        if (rebound == null || !rebound.TryGetValue(SourceId, out var hash) || Length <= 0 || Offset < 0 ||
            Member.ParentId != Owner.Id || Member.Id != Occurrence.LogicalSymbolId || Member.Id != Binding.NodeId ||
            Member.Id != Search.NodeId || Signature.SourceNodeId != Member.Id || Signature.SourceOccurrenceId != Occurrence.Id ||
            Signature.Evidence?.SourceId != SourceId || !graph.Nodes.Any(n => n.Id == Owner.Id) ||
            !graph.SymbolOccurrences.Any(o => o.Id == Signature.TargetOccurrenceId && o.LogicalSymbolId == Signature.TargetNodeId))
            throw Invalid();
        if (AdditionalEdges.Length != 0)
        {
            var endpoints = new HashSet<(string Occurrence, string Node)>();
            foreach (var edge in AdditionalEdges)
            {
                if (edge.TargetOccurrenceId == null || edge.SourceOccurrenceId == null) throw Invalid();
                endpoints.Add((edge.TargetOccurrenceId, edge.TargetNodeId));
                if ((edge.SourceOccurrenceId, edge.SourceNodeId) != (Occurrence.Id, Member.Id))
                    endpoints.Add((edge.SourceOccurrenceId, edge.SourceNodeId));
            }
            foreach (var occurrence in graph.SymbolOccurrences)
                if (endpoints.Remove((occurrence.Id, occurrence.LogicalSymbolId)) && endpoints.Count == 0) break;
            if (endpoints.Count != 0) throw Invalid();
        }
        var prior = Previous?.Legacy;
        if (prior != null && (Lines != 0 || prior.OccurrenceId == null || prior.NodeId == Member.Id ||
            !graph.Nodes.Any(n => n.Id == prior.NodeId && n.ParentId == Owner.Id && n.Name == Member.Name) ||
            !graph.SymbolOccurrences.Any(o => o.Id == prior.OccurrenceId && o.LogicalSymbolId == prior.NodeId)))
            throw Invalid();
        var workspace = Guid.ParseExact(graph.WorkspaceId[3..], "N");
        HarnessRawSpan? Shift(HarnessRawSpan? original)
        {
            if (original is not { } span) return null;
            if (span.Start >= Offset) return new(checked(span.Start + Length), span.Length);
            return span.End > Offset ? new(span.Start, checked(span.Length + Length)) : span;
        }
        HarnessLocation? Move(HarnessLocation? location) => location?.SourceId == SourceId
            ? location with { RawSpan = Shift(location.RawSpan) } : location;
        HarnessSymbolOccurrence MoveDeclaration(HarnessSymbolOccurrence o)
            => o.Location?.SourceId == SourceId || o.Declarations?.Any(d => d.SourceId == SourceId) == true
                ? o with { Location = Move(o.Location), Declarations = o.Declarations?.Select(d => Move(d)!).ToArray() } : o;
        HarnessEdge MoveEdge(HarnessEdge edge)
        {
            var shifted = edge;
            if (edge.Evidence?.SourceId == SourceId)
                shifted = edge with
                {
                    Evidence = Move(edge.Evidence),
                    HttpGetDeclaration = edge.HttpGetDeclaration is { } http
                        ? http with { TemplateSpan = Shift(http.TemplateSpan) } : null
                };
            if (prior != null && edge.SourceOccurrenceId == prior.OccurrenceId)
                shifted = shifted with { SourceNodeId = Member.Id, SourceOccurrenceId = Occurrence.Id };
            if (prior != null && edge.TargetOccurrenceId == prior.OccurrenceId)
                shifted = shifted with { TargetNodeId = Member.Id, TargetOccurrenceId = Occurrence.Id };
            if (ReferenceEquals(shifted, edge)) return edge;
            return shifted with { Id = SavedEvidence.EdgeId(workspace, shifted) ?? throw Invalid() };
        }
        var location = Occurrence.Location! with { ContentHash = hash };
        HarnessEdge Rebind(HarnessEdge edge)
        {
            var evidence = edge.Evidence ?? throw Invalid();
            if (!rebound.TryGetValue(evidence.SourceId, out var next)) return edge;
            edge = edge with { Evidence = evidence with { ContentHash = next } };
            return edge with { Id = SavedEvidence.EdgeId(workspace, edge) ?? throw Invalid() };
        }
        return saved with
        {
            Graph = graph with
            {
                Nodes = graph.Nodes.Where(n => n.Id != prior?.NodeId).Select(n => n.Id == Owner.Id ? Owner :
                    n.Location?.SourceId == SourceId ? n with { Location = Move(n.Location) } : n).Append(Member).ToArray(),
                SymbolOccurrences = graph.SymbolOccurrences.Where(o => o.Id != prior?.OccurrenceId).Select(MoveDeclaration)
                    .Append(Occurrence with { Location = location, Declarations = [location] })
                    .OrderBy(o => o.Id, StringComparer.Ordinal).ToArray(),
                LegacyReferences = saved.DeferredSearchLength.HasValue ? [] : graph.LegacyReferences.Where(l => l.NodeId != prior?.NodeId).Append(Legacy)
                    .OrderBy(l => l.LegacyId, StringComparer.Ordinal).ThenBy(l => l.OccurrenceId, StringComparer.Ordinal).ToArray(),
                Edges = edges == null ? [] : edges.Select(MoveEdge)
                    .Append(Rebind(Signature)).Concat(AdditionalEdges.Select(Rebind)).ToArray()
            },
            Catalog = IndexReuseSymbol.Ordered(saved.Catalog.Where(s => s.NodeId != prior?.NodeId).Append(Binding)),
            SearchText = saved.DeferredSearchLength.HasValue ? [] : [..saved.SearchText.Where(s => s.NodeId != prior?.NodeId), Search]
        };
    }

    private static IndexStoreException Invalid() => new("INDEX_INVALID_SNAPSHOT", "Invalid saved declaration insertion.");
}
