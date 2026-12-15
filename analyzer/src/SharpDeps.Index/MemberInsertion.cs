namespace SharpDeps.Index;

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SharpDeps.Analysis.Contracts.Harness;

internal sealed record MemberInsertion(string SourceId, int Offset, int Length, int Lines,
    HarnessNode Owner, HarnessNode Member, HarnessSymbolOccurrence Occurrence, HarnessLegacyReference Legacy,
    IndexReuseSymbol Binding, IndexSearchText Search, HarnessEdge Signature)
{
    internal void Write(int[] starts, GraphProjection.Insert execute, Func<string, object?> scalar,
        string? workspace, CancellationToken token)
    {
        var ids = MarkdownBindings.Unpack((byte[])scalar("SELECT value FROM meta WHERE key='symbol_ids'")!);
        var file = ids[":" + Search.Path];
        var owner = ids[Owner.Id];
        var sid = checked(Math.Max(ids.Values.Max(), Convert.ToInt32(scalar("SELECT max(sid) FROM symbols"))) + 1);
        ids.Add(Member.Id, sid);
        var line = Array.BinarySearch(starts, Offset);
        line = line < 0 ? ~line : line + 1;
        execute("""
            UPDATE symbols SET start_line=start_line+CASE WHEN start_line>=$line THEN $lines ELSE 0 END,
                end_line=end_line+$lines WHERE file_id=$file AND end_line>=$line
            """, ("$line",line), ("$lines",Lines), ("$file",file));
        execute("UPDATE edges SET first_line=first_line+$lines WHERE site_file_id=$file AND first_line>=$line",
            ("$lines",Lines), ("$file",file), ("$line",line));
        execute("UPDATE symbols SET outline_blob=$outline WHERE sid=$owner",
            ("$outline",Owner.Outline == null ? null : IndexDatabase.Compress(Encoding.UTF8.GetBytes(Owner.Outline))), ("$owner",owner));
        execute("""
            INSERT INTO symbols SELECT $sid,project_id,file_id,$kind,$name,$full,$signature,NULL,$line,$line,0,is_test,0,NULL
            FROM symbols WHERE sid=$owner AND file_id=$file
            """, ("$sid",sid), ("$kind",GraphProjection.SymbolKind(Member, Search)), ("$name",Member.Name), ("$full",Binding.FullName), ("$signature",Search.Signature),
            ("$line",line), ("$owner",owner), ("$file",file));
        if (Convert.ToInt32(scalar("SELECT changes()")) != 1) throw Invalid();
        execute("INSERT INTO edges VALUES($owner,$sid,20,$file,$line,1,1)",
            ("$owner",owner), ("$sid",sid), ("$file",file), ("$line",line));
        var terms = GraphProjection.Terms(Member.Name, Binding.FullName, Search.Path, Search);
        execute("INSERT INTO search_fts(rowid,sid,file_id,scope,title_tokens,body_tokens) VALUES($sid,$sid,$file,'code',$title,$body)",
            ("$sid",sid), ("$file",file), ("$title",terms.Title), ("$body",terms.Body));
        var catalog = JsonSerializer.Deserialize<Dictionary<string,List<int>>>(IndexDatabase.Expand(
            (byte[])scalar("SELECT blob FROM exact_catalog WHERE id=1")!))!;
        foreach (var key in new[] { Member.Name.ToLowerInvariant(), Binding.FullName.ToLowerInvariant() }.Distinct())
        {
            if (!catalog.TryGetValue(key, out var matches)) catalog[key] = matches = [];
            matches.Add(sid);
        }
        execute("UPDATE exact_catalog SET blob=$names WHERE id=1",
            ("$names",IndexDatabase.CompressCache(JsonSerializer.SerializeToUtf8Bytes(catalog))));
        execute("UPDATE meta SET value=$ids WHERE key='symbol_ids'", ("$ids", MarkdownBindings.Pack(ids, out var ordinals)));
        if (workspace != null) MarkdownBindings.Insert(workspace, this, ids, ordinals, execute, token);
        var searchSize = checked(Convert.ToInt64(scalar("SELECT value FROM meta WHERE key='code_search_length'"))
            + EvidenceParts.SearchLength([Search]));
        if (searchSize > IndexSnapshotValidator.MaximumSearchTextUtf16) throw Invalid();
        execute("UPDATE meta SET value=$size WHERE key='code_search_length'", ("$size",searchSize));
        execute("UPDATE meta SET value=value+1 WHERE key IN ('code_edge_count','markdown_group_count')");
        var bytes = IndexDatabase.Compress(JsonSerializer.SerializeToUtf8Bytes(this));
        execute("INSERT INTO meta VALUES('member_insertion',$data)", ("$data",(byte[])[..SHA256.HashData(bytes), ..bytes]));
    }

    internal static MemberInsertion Decode(byte[] data)
    {
        try
        {
            if (data.Length <= 32 || !data.AsSpan(0,32).SequenceEqual(SHA256.HashData(data.AsSpan(32)))) throw Invalid();
            return JsonSerializer.Deserialize<MemberInsertion>(IndexDatabase.Expand(data[32..])) ?? throw Invalid();
        }
        catch (Exception e) when (e is JsonException or InvalidDataException or InvalidOperationException) { throw Invalid(); }
    }

    internal IndexSnapshot Apply(IndexSnapshot saved, IReadOnlyDictionary<string,string>? rebound,
        IReadOnlyList<HarnessEdge>? edges)
    {
        var graph = saved.Graph;
        if (rebound == null || !rebound.TryGetValue(SourceId, out var hash) || Length <= 0 || Offset < 0 ||
            Member.ParentId != Owner.Id || Member.Id != Occurrence.LogicalSymbolId || Member.Id != Binding.NodeId ||
            Member.Id != Search.NodeId || Signature.SourceNodeId != Member.Id ||
            !graph.Nodes.Any(n => n.Id == Owner.Id) || !graph.SymbolOccurrences.Any(o => o.Id == Signature.TargetOccurrenceId))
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
            if (edge.Evidence?.SourceId != SourceId) return edge;
            var shifted = edge with
            {
                Evidence = Move(edge.Evidence),
                HttpGetDeclaration = edge.HttpGetDeclaration is { } http
                    ? http with { TemplateSpan = Shift(http.TemplateSpan) } : null
            };
            return shifted with { Id = SavedEvidence.EdgeId(workspace, shifted) ?? throw Invalid() };
        }
        var location = Occurrence.Location! with { ContentHash = hash };
        var signature = Signature with { Evidence = Signature.Evidence! with { ContentHash = hash } };
        return saved with
        {
            Graph = graph with
            {
                Nodes = graph.Nodes.Select(n => n.Id == Owner.Id ? Owner :
                    n.Location?.SourceId == SourceId ? n with { Location = Move(n.Location) } : n).Append(Member).ToArray(),
                SymbolOccurrences = graph.SymbolOccurrences.Select(MoveDeclaration)
                    .Append(Occurrence with { Location = location, Declarations = [location] })
                    .OrderBy(o => o.Id, StringComparer.Ordinal).ToArray(),
                LegacyReferences = saved.DeferredSearchLength.HasValue ? [] : graph.LegacyReferences.Append(Legacy)
                    .OrderBy(l => l.LegacyId, StringComparer.Ordinal).ThenBy(l => l.OccurrenceId, StringComparer.Ordinal).ToArray(),
                Edges = edges == null ? [] : edges.Select(MoveEdge)
                    .Append(signature with { Id = SavedEvidence.EdgeId(workspace, signature) ?? throw Invalid() }).ToArray()
            },
            Catalog = IndexReuseSymbol.Ordered(saved.Catalog.Append(Binding)),
            SearchText = saved.DeferredSearchLength.HasValue ? [] : [..saved.SearchText, Search]
        };
    }

    private static IndexStoreException Invalid() => new("INDEX_INVALID_SNAPSHOT", "Invalid saved declaration insertion.");
}
