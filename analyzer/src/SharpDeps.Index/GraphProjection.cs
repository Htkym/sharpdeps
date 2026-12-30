namespace SharpDeps.Index;

internal static class GraphProjection
{
    internal delegate void Insert(string sql, params ReadOnlySpan<(string Name, object? Value)> values);
    internal delegate void InsertIntegers(string sql, params ReadOnlySpan<(string Name, int Value)> values);
    private sealed record Position(string Source, string Path, int Start, int Length, int First, int Last);

    private sealed record SymbolRow(HarnessNode Node, Position[] Locations, string Name, string FullName,
        int Kind, bool IsTest, IndexSearchText? Metadata, (string Title, string Body)? Tokens, byte[]? Outline);

    internal static bool IsTestProject(string name) => name.EndsWith("Tests", StringComparison.OrdinalIgnoreCase)
        || name.EndsWith(".Test", StringComparison.OrdinalIgnoreCase);

    internal static int SymbolKind(HarnessNode node, IndexSearchText? metadata) => node.Kind switch
    {
        HarnessNodeKind.Document => 10, HarnessNodeKind.Section => 11, HarnessNodeKind.Route => 12,
        HarnessNodeKind.SourceFile => 13,
        _ => node.SymbolKind switch
        {
            "interface" => 1, "struct" => 3, "record" => 4, "enum" => 5, "method" => 6, "property" => 7,
            "field" => 8, "event" => 9, "test_method" => 14,
            _ => metadata?.IsInterface == true ? 1 : node.Kind == HarnessNodeKind.Member ? 6 : 2
        }
    };

    internal static int[] LineStarts(string text)
    {
        var starts = new List<int> { 0 };
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '\r' && i + 1 < text.Length && text[i + 1] == '\n') i++;
            else if (text[i] is not ('\n' or '\r')) continue;
            starts.Add(i + 1);
        }
        return starts.ToArray();
    }

    internal static readonly string[] Kinds = ["", "implements", "inherits", "overrides", "calls", "instantiates",
        "registers_scoped", "registers_singleton", "registers_transient", "registers_hosted", "registers_http_client",
        "maps_route", "calls_endpoint", "uses_hub_context", "renders_component", "injects_service",
        "documents_symbol", "mentions_symbol", "type_use", "member_access", "contains", "signature", "attribute",
        "binds_options", "calls_js", "serializes_polymorphic", "persists_entity", "links_doc", "intercepted_by"];

    private static class EdgeIds
    {
        internal static readonly Dictionary<string,int> ByName = Kinds.Index().ToDictionary(pair => pair.Item,
            pair => pair.Index, StringComparer.Ordinal);
    }

    internal static (string Title, string Body) Terms(string name, string fullName, string path, IndexSearchText? metadata)
        => (SearchTokenizer.Index(name, fullName, metadata?.Heading, metadata?.Name),
            SearchTokenizer.Index(metadata?.Signature, metadata?.Body, path));

    internal static void Write(IndexSnapshot snapshot, IndexValidationLookups lookups, string root, IReadOnlyDictionary<string, int[]> sourceLines,
        Insert insert, InsertIntegers integers, HashSet<string>? changed, Dictionary<string,int>? previous, CancellationToken token,
        IndexSnapshot? prior, Dictionary<string,int>? priorDocuments,
        int maxSid, Func<string,SqliteCommand> query)
    {
        var markdownOnly = snapshot.DeferredCodeEdges.HasValue;
        if (markdownOnly && priorDocuments != null)
        {
            foreach (var (key, id) in priorDocuments)
                if (key.StartsWith(':'))
                    insert("DELETE FROM doc_links WHERE doc_file_id=$id", ("$id", id));
                else insert("DELETE FROM edges WHERE src_sid=$sid", ("$sid", id));
        }
        else insert("DELETE FROM doc_links");
        if (changed == null)
        {
            insert("""
                DROP TRIGGER IF EXISTS csr_insert;
                DROP TRIGGER IF EXISTS csr_update;
                DROP TRIGGER IF EXISTS csr_delete;
                DELETE FROM csr_overrides;
                """);
            insert("DELETE FROM search_fts");
            insert("DELETE FROM exact_catalog; DELETE FROM symbol_partials; DELETE FROM symbols; DELETE FROM files; DELETE FROM stored_files; DELETE FROM edges");
        }
        var priorProjects = prior?.Projects;
        var stableProjects = priorProjects != null &&
            priorProjects.Select(p => p.Path).SequenceEqual(snapshot.Projects.Select(p => p.Path));
        if (!stableProjects) insert("DELETE FROM projects");
        var compressed = new byte[]?[snapshot.Projects.Count];
        if (!ReferenceEquals(priorProjects, snapshot.Projects))
        {
            using var encoding = PhaseMetrics.Measure("projection.recipes");
            Parallel.For(0, compressed.Length, new ParallelOptions { CancellationToken = token }, i =>
            {
                var project = snapshot.Projects[i];
                if (!stableProjects || !ReferenceEquals(project, priorProjects![i]))
                    compressed[i] = project.EncodeCache();
            });
        }
        var projectIds = new Dictionary<string,int>();
        foreach (var project in snapshot.Projects)
        {
            var id = projectIds.Count + 1;
            projectIds.Add(project.Path, id);
            if (compressed[id - 1] == null) continue;
            insert("INSERT OR REPLACE INTO projects VALUES($id,$name,$path,$tfm,$csproj,$assets,$api,$cache,$refs)",
                ("$id",id), ("$name",project.Name), ("$path",project.Path), ("$tfm",project.Tfm),
                ("$csproj",project.CsprojHash), ("$assets",project.AssetsHash), ("$api",project.ApiHash),
                ("$cache",compressed[id - 1]), ("$refs",project.EncodeReferences()));
        }
        var folders = projectIds.Keys.Select(p => (Path: p, Directory: p[..(p.LastIndexOf('/') + 1)]))
            .OrderByDescending(p => p.Directory.Length).ToArray();
        var graph = snapshot.Graph;
        var files = lookups.Files;
        var fileCount = markdownOnly ? snapshot.Documents.Count : files.Count;
        var fileIds = new Dictionary<string,int>(fileCount);
        var fileProjects = new Dictionary<int,int?>(fileCount);
        var ids = new Dictionary<string,int>(fileCount + graph.Nodes.Count);
        var documentIds = new HashSet<string>();
        var next = Math.Max(maxSid, previous?.Values.DefaultIfEmpty().Max() ?? 0);
        int Id(string key) => previous?.GetValueOrDefault(key) is > 0 and var existing ? existing : ++next;
        foreach (var file in files.Values)
        {
            if (file.Deleted || markdownOnly && file.Kind != "markdown") continue;
            var path = file.RelativePath;
            var key = ":" + path;
            var id = Id(key);
            ids.Add(key, id);
            if (file.Kind == "markdown") documentIds.Add(key);
            fileIds.Add(file.SourceId, id);
            var stored = file.IsStored;
            var kind = stored ? 4 : Path.GetExtension(path).ToLowerInvariant() switch
            {
                ".cs" => 1, ".razor" => 2, ".md" or ".markdown" or ".mdx" => 3, _ => 5
            };
            var project = kind == 3 ? null : folders.FirstOrDefault(p => path.StartsWith(p.Directory, StringComparison.Ordinal)).Path;
            var projectId = fileProjects[id] = project == null ? null : projectIds[project];
            if (changed != null && !changed.Contains(path) && (!stored || markdownOnly) && previous!.ContainsKey(key)) continue;
            var stamp = stored ? 0 : file.MtimeNs != 0 ? file.MtimeNs :
                (File.GetLastWriteTimeUtc(Path.Combine(root,path)).Ticks - DateTime.UnixEpoch.Ticks) * 100;
            insert($"INSERT OR REPLACE INTO {(stored ? "stored_files" : "files")} VALUES($id,$project,$path,$kind,$size,$time,$hash,$test)",
                ("$id",id), ("$project",projectId), ("$path",path), ("$kind",kind),
                ("$size",file.ByteLength), ("$time",stamp), ("$hash",Convert.FromHexString(file.ContentHash)),
                ("$test",project?.Contains("Tests", StringComparison.OrdinalIgnoreCase) == true));
        }
        if (!markdownOnly)
        foreach (var (source,body) in lookups.StoredBodies)
            insert("INSERT OR IGNORE INTO generated_bodies VALUES($hash,$body)",
                ("$hash",Convert.FromHexString(files[source].ContentHash)), ("$body",IndexDatabase.Compress(Encoding.UTF8.GetBytes(body))));
        var declarations = graph.SymbolOccurrences.ToLookup(o => o.LogicalSymbolId);
        var publicTypes = new List<int>();
        var recoverable = true;
        var positions = new Dictionary<string,Position>(graph.Nodes.Count);
        var nodes = lookups.Nodes;
        var variants = graph.Variants.ToDictionary(v => v.Id);
        var search = lookups.Search;
        var projectTests = graph.Nodes.Where(n => n.Kind == HarnessNodeKind.Project)
            .ToDictionary(n => n.Id, n => IsTestProject(n.Name));
        var pathComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var documents = new Dictionary<int, Dictionary<string, int>>();
        var targets = graph.Edges.Where(e => e.Kind is "documents_symbol" or "mentions_symbol")
            .ToLookup(e => e.SourceNodeId);
        var priorDocs = markdownOnly ? prior!.Graph.Nodes.Where(n =>
            n.Kind is HarnessNodeKind.Document or HarnessNodeKind.Section or HarnessNodeKind.SourceFile).ToDictionary(n => n.Id) : null;
        var priorText = markdownOnly ? prior!.SearchText.ToDictionary(t => t.NodeId) : null;
        SymbolRow? Prepare(HarnessNode node)
        {
            token.ThrowIfCancellationRequested();
            if (markdownOnly && (node.Location == null || files[node.Location.SourceId].Kind != "markdown"))
            {
                if (previous!.TryGetValue(node.Id, out var existing))
                    ids.Add(node.Id, existing);
                return null;
            }
            var owners = declarations[node.Id];
            Position? first = null;
            List<Position>? partials = null;
            foreach (var owner in owners)
            {
                if (owner.Declarations is { } parts)
                    foreach (var part in parts) Add(part);
                else Add(owner.Location);
            }
            Add(node.Location);
            if (first == null) return null;
            Position[] locations = partials == null ? [first]
                : partials.DistinctBy(p => (p.Source, p.First)).OrderBy(Role).ToArray();

            void Add(HarnessLocation? location)
            {
                if (Locate(location) is not { } pos) return;
                if (first == null) first = pos;
                else if (first.Source != pos.Source || first.First != pos.First)
                    (partials ??= [first]).Add(pos);
            }

            var primary = locations[0];
            var metadata = search.GetValueOrDefault(node.Id);
            var fullName = node.Kind == HarnessNodeKind.Member && node.ParentId is {} parent
                ? nodes[parent].Name + "." + node.Name : node.Kind == HarnessNodeKind.Document && node.Location is {} document
                ? files[document.SourceId].RelativePath : node.Name;
            var name = node.Kind == HarnessNodeKind.Type ? node.Name[(node.Name.LastIndexOf('.') + 1)..]
                : node.Kind == HarnessNodeKind.Document ? Path.GetFileName(fullName) : node.Name;
            var isTest = node.SymbolKind == "test_method" || metadata?.IsTest == true || owners.FirstOrDefault() is { } ownerOccurrence &&
                projectTests.GetValueOrDefault(variants[ownerOccurrence.VariantId].ProjectId);
            var kind = SymbolKind(node, metadata);
            var write = changed == null || !previous!.ContainsKey(node.Id) ||
                locations.Any(p => changed.Contains(p.Path) || Role(p) == 4);
            var oldText = priorText?.GetValueOrDefault(node.Id);
            if (write && priorDocs != null && locations.Length == 1 &&
                priorDocs.TryGetValue(node.Id, out var old) && old.Kind == node.Kind && old.Name == node.Name &&
                old.Anchor == node.Anchor && old.Signature == node.Signature && old.Outline == node.Outline &&
                old.Location?.SourceId == primary.Source &&
                (oldText == metadata || oldText != null && metadata != null && oldText with { Body = metadata.Body } == metadata) &&
                previous!.TryGetValue(node.Id, out var persisted) && previous.GetValueOrDefault(":" + primary.Path) == fileIds[primary.Source])
            {
                insert("""
                    UPDATE symbols SET start_line=$first,end_line=$last WHERE sid=$sid AND (start_line<>$first OR end_line<>$last)
                    """, ("$first",primary.First), ("$last",primary.Last), ("$sid",persisted));
                if (oldText?.Body != metadata?.Body)
                    insert("UPDATE search_fts SET body_tokens=$body WHERE rowid=$sid",
                        ("$body",SearchTokenizer.Index(metadata?.Signature, metadata?.Body, primary.Path)), ("$sid",persisted));
                write = false;
            }
            return new(node, locations, name, fullName, kind, isTest, metadata,
                write ? Terms(name, fullName, primary.Path, metadata) : null,
                write && node.Outline != null ? IndexDatabase.Compress(Encoding.UTF8.GetBytes(node.Outline)) : null);
        }

        var symbols = graph.Nodes.Where(n => n.Kind is HarnessNodeKind.Type or HarnessNodeKind.Member
            or HarnessNodeKind.Document or HarnessNodeKind.Section or HarnessNodeKind.Route or HarnessNodeKind.SourceFile);
        var parallel = !markdownOnly && graph.Nodes.Count >= 1024;
        SymbolRow[] symbolRows;
        using (PhaseMetrics.Measure("projection.prepare-symbols"))
            symbolRows = parallel
                ? symbols.AsParallel().AsOrdered().WithCancellation(token).Select(Prepare).OfType<SymbolRow>().ToArray()
                : symbols.Select(Prepare).OfType<SymbolRow>().ToArray();
        foreach (var row in symbolRows)
        {
            token.ThrowIfCancellationRequested();
            var (node, locations, name, fullName, kind, _, metadata, _, _) = row;
            var primary = positions[node.Id] = locations[0];
            var sid = Id(node.Id);
            ids.Add(node.Id, sid);
            var isDocument = files[primary.Source].Kind == "markdown";
            if (isDocument) documentIds.Add(node.Id);
            if (node.Kind == HarnessNodeKind.Document || node.Kind == HarnessNodeKind.Section && node.Anchor != null)
            {
                var file = fileIds[primary.Source];
                if (!documents.TryGetValue(file, out var routes))
                    documents[file] = routes = new(StringComparer.Ordinal);
                routes.TryAdd(node.Anchor ?? "", sid);
            }
            if (!isDocument && (metadata is not { Heading.Length: 0, Body.Length: 0 } ||
                metadata.Name != (kind <= 5 ? fullName : name))) recoverable = false;
            if (kind <= 5 && metadata?.IsPublic == true) publicTypes.Add(sid);
        }

        if (snapshot.Overlay != null)
            foreach (var node in graph.Nodes)
                if (!ids.ContainsKey(node.Id) && snapshot.Overlay.Ids.TryGetValue(node.Id, out var sid))
                    ids.Add(node.Id, sid);

        var degrees = changed == null && !markdownOnly && snapshot.Overlay == null && next <= CsrGraphCache.MaximumSid
            ? new int[next + 1] : null;
        var testSymbols = degrees == null ? null : new System.Collections.BitArray(degrees.Length);
        void WriteSymbols()
        {
            using var writing = PhaseMetrics.Measure("projection.symbols");
            foreach (var row in symbolRows)
            {
                token.ThrowIfCancellationRequested();
                var (node, locations, name, fullName, kind, isTest, metadata, tokens, outline) = row;
                var sid = ids[node.Id];
                var primary = locations[0];
                if (tokens is not { } terms) continue;
                if (changed != null && previous?.ContainsKey(node.Id) == true) RemoveSymbol(sid);
                var file = fileIds[primary.Source];
                object id = sid;
                object fileId = file;
                insert("""
                    INSERT INTO symbols VALUES($sid,$project,$file,$kind,$name,$full,$signature,$route,$start,$end,$degree,$test,$generated,$outline)
                    """, ("$sid",id), ("$project",fileProjects[file]), ("$file",fileId), ("$kind",kind),
                    ("$name",name), ("$full",fullName), ("$signature",metadata?.Signature ?? node.Signature),
                    ("$route",kind == 12 ? name : node.Anchor), ("$start",primary.First), ("$end",primary.Last),
                    ("$degree",degrees?[sid] ?? 0), ("$test",isTest),
                    ("$generated",Role(primary) == 4), ("$outline",outline));
                var key = name.ToLowerInvariant();
                var qualified = fullName.ToLowerInvariant();
                insert("INSERT INTO exact_catalog VALUES($sid,$name,$full,$node)",
                    ("$sid",id), ("$name",key), ("$full",key == qualified ? null : qualified),
                    ("$node",node.Id));
                foreach (var pos in locations.AsSpan(1))
                    integers("INSERT INTO symbol_partials VALUES($sid,$file,$role,$start,$end)",
                        ("$sid",sid), ("$file",fileIds[pos.Source]), ("$role",Role(pos)), ("$start",pos.First), ("$end",pos.Last));
                insert("INSERT INTO search_fts(rowid,sid,file_id,scope,title_tokens,body_tokens) VALUES($sid,$sid,$file,$scope,$title,$body)",
                    ("$sid",id), ("$file",fileId), ("$scope",kind is 10 or 11 ? "docs" : "code"),
                    ("$title",terms.Title), ("$body",terms.Body));
            }
            if (changed != null && (priorDocuments ?? previous) is { } removedCandidates)
            {
                foreach (var (key,id) in removedCandidates)
                    if (!key.StartsWith(':') && !ids.ContainsKey(key)) RemoveSymbol(id);
                foreach (var (key,id) in removedCandidates)
                    if (key.StartsWith(':') && !ids.ContainsKey(key)) insert("DELETE FROM files WHERE file_id=$id; DELETE FROM stored_files WHERE file_id=$id", ("$id",id));
            }
            if (changed == null) insert("INSERT INTO search_fts(search_fts) VALUES('optimize')");
        }
        void RemoveSymbol(int sid)
        {
            insert("DELETE FROM exact_catalog WHERE sid=$sid", ("$sid",sid));
            insert("DELETE FROM search_fts WHERE rowid=$sid", ("$sid",sid));
            insert("DELETE FROM symbols WHERE sid=$sid; DELETE FROM symbol_partials WHERE sid=$sid", ("$sid",sid));
        }
        int Role(Position pos) => pos.Path.EndsWith(".razor",StringComparison.OrdinalIgnoreCase) ? 1 :
            pos.Path.EndsWith(".razor.cs",StringComparison.OrdinalIgnoreCase) ? 2 :
            files[pos.Source].IsStored ? 4 : 3;
        var edges = new Dictionary<(int Source,int Target,int Kind),(int File,int Line,int Hits,int Certainty)>(
            Math.Min(graph.Edges.Count, ids.Count * 4));
        var links = new List<(int Site, int Line, string Target, int Kind, int? File, int? Symbol, int Status)>();
        var precompute = parallel && degrees != null;
        KeyValuePair<(int Source, int Target, int Kind), (int File, int Line, int Hits, int Certainty)>[] ordered = [];
        byte[]? cycleSummary = null;
        byte[]? packed = null;
        if (parallel)
        {
            var catalogWrites = new List<(string Sql, (string Name, object? Value)[] Parameters)>();
            var catalog = Task.Run(() => PrepareCatalog((sql, values) => catalogWrites.Add((sql, values.ToArray()))), token);
            try
            {
                if (precompute) Aggregate();
                var relations = Task.Run(precompute ? PrepareRelations : Aggregate, token);
                try { WriteSymbols(); }
                finally { relations.GetAwaiter().GetResult(); }
            }
            finally { catalog.GetAwaiter().GetResult(); }
            foreach (var (sql, values) in catalogWrites) insert(sql, values);
        }
        else
        {
            if (degrees != null) Aggregate();
            WriteSymbols();
            PrepareCatalog(insert);
            if (degrees == null) Aggregate();
        }

        void PrepareCatalog(Insert insert)
        {
            using var building = PhaseMetrics.Measure("projection.catalog");
            if (!markdownOnly)
            {
                var codeIds = ids.Where(pair => !documentIds.Contains(pair.Key)).ToDictionary();
                insert("DELETE FROM meta WHERE key IN ('markdown_bindings','markdown_hash') OR key GLOB 'markdown_group_*'");
                if (snapshot.OptionsHash != null)
                    MarkdownBindings.Write(snapshot, codeIds, nodes, insert, token);
                insert("INSERT OR REPLACE INTO meta VALUES('code_terms_recoverable',$recoverable)", ("$recoverable",recoverable ? 1 : 0));
                insert("DELETE FROM generated_bodies WHERE content_hash NOT IN (SELECT sha256 FROM stored_files)");
                insert("INSERT OR REPLACE INTO meta VALUES('public_types',$public)", ("$public",IndexJson.Text(publicTypes)));
            }
        }
        if (snapshot.Partition?.Retained.Count > 0)
        {
            using var command = query("""
                SELECT d.rowid, f.path, d.raw_target, d.resolved_file_id, d.status, d.resolved_sid AS owner_sid, d.doc_file_id, d.line
                FROM doc_links d JOIN files f ON f.file_id=d.doc_file_id WHERE d.link_kind=1 AND d.resolved_sid IS NOT NULL
                """);
            var updates = new List<(long Row, int? File, int Status)>();
            using (var rows = command.ExecuteReader())
                while (rows.Read())
                {
                    token.ThrowIfCancellationRequested();
                    var issue = LinkIssue(rows.GetString(1), rows.GetString(2), out var file, out var target);
                    if (target != null)
                        AddDocumentEdge(rows.GetInt32(5), target.Value, rows.GetInt32(6), rows.GetInt32(7));
                    var status = issue == null ? 1 : 2;
                    if (status != rows.GetInt32(4) || (rows.IsDBNull(3) ? (int?)null : rows.GetInt32(3)) != file)
                        updates.Add((rows.GetInt64(0), file, status));
                }
            foreach (var update in updates)
                insert("UPDATE doc_links SET resolved_file_id=$file,status=$status WHERE rowid=$row",
                    ("$file",update.File), ("$status",update.Status), ("$row",update.Row));
        }
        foreach (var (site, line, raw, kind, file, symbol, status) in links)
            insert("INSERT INTO doc_links VALUES($site,$line,$raw,$kind,$file,$sid,$status)",
                ("$site",site), ("$line",line), ("$raw",raw), ("$kind",kind), ("$file",file), ("$sid",symbol), ("$status",status));

        void Aggregate()
        {
            using (PhaseMetrics.Measure("projection.aggregate"))
            foreach (var edge in graph.Edges)
            {
                token.ThrowIfCancellationRequested();
                var hasTarget = ids.TryGetValue(edge.TargetNodeId, out var to);
                if (!hasTarget && edge.Kind != "markdown-link" && edge.Origin != "ExplicitMetadata") continue;
                string source;
                int line;
                if (edge.Evidence is { RawSpan: { } span } location && sourceLines.TryGetValue(location.SourceId, out var lines))
                {
                    source = location.SourceId;
                    line = Line(lines, span.Start);
                }
                else if (positions.TryGetValue(edge.SourceNodeId, out var pos))
                {
                    source = pos.Source;
                    line = pos.First;
                }
                else continue;
                var site = fileIds[source];
                if (edge.Origin == "ExplicitMetadata" && nodes[edge.TargetNodeId] is { Kind: HarnessNodeKind.SymbolMention } target)
                {
                    var resolved = targets[target.Id].Select(e => ids.GetValueOrDefault(e.TargetNodeId)).FirstOrDefault(id => id > 0);
                    Link(target.Name, 2, null, resolved == 0 ? null : resolved, resolved == 0 ? 3 : 1);
                }
                if (edge.Kind == "markdown-link")
                {
                    int? resolved = null, targetSid = null;
                    var link = nodes[edge.TargetNodeId].Name;
                    var unresolved = edge.Certainty == HarnessCertainty.Unresolved;
                    var issue = unresolved ? "unresolved-reference" : LinkIssue(files[source].RelativePath, link, out resolved, out targetSid);
                    var owner = !unresolved && ids.TryGetValue(edge.SourceNodeId, out var sid) ? sid : (int?)null;
                    Link(link, 1, resolved, owner, issue == null ? 1 : 2);
                    if (owner != null && targetSid != null) AddDocumentEdge(owner.Value, targetSid.Value, site, line);
                    continue;
                }
                void Link(string raw, int kind, int? file, int? symbol, int status) =>
                    links.Add((site, line, raw, kind, file, symbol, status));
                var sourceId = edge.SourceNodeId;
                if (edge.Kind is "documents_symbol" or "mentions_symbol")
                {
                    var src = nodes[sourceId];
                    while (src.Kind is not (HarnessNodeKind.Section or HarnessNodeKind.Document) && src.ParentId is {} ancestor)
                        src = nodes[ancestor];
                    sourceId = src.Id;
                }
                if (!hasTarget || !ids.TryGetValue(sourceId, out var from)) continue;
                AddEdge(edges, from, to, edge, site, line);
            }
            if (!markdownOnly)
            {
                foreach (var node in graph.Nodes)
                    if (node.Kind == HarnessNodeKind.Member && node.ParentId is {} parent && ids.TryGetValue(parent, out var owner)
                        && ids.TryGetValue(node.Id, out var member) && positions.TryGetValue(node.Id, out var pos))
                    {
                        edges[(owner,member,20)] = (fileIds[pos.Source],pos.First,1,1);
                    }
            }
            if (testSymbols != null && degrees != null)
            {
                foreach (var row in symbolRows)
                    if (row.IsTest) testSymbols[ids[row.Node.Id]] = true;
                foreach (var ((source, target, kind), site) in edges)
                {
                    token.ThrowIfCancellationRequested();
                    if (site.Certainty == 1 && ArchitectureCycles.IsCodeDependency(kind) && !testSymbols[source])
                        degrees[target]++;
                }
            }
        }

        void PrepareRelations()
        {
            ordered = edges.ToArray();
            using (PhaseMetrics.Measure("projection.sort"))
                Array.Sort(ordered, static (left, right) => left.Key.CompareTo(right.Key));
            if (markdownOnly) return;
            using (PhaseMetrics.Measure("projection.cycles"))
            {
                var cycles = new ArchitectureCycles(token);
                foreach (var row in symbolRows)
                    if (!row.IsTest) cycles.AddSymbol(ids[row.Node.Id], row.Node.Id, nodes);
                foreach (var ((from,to,kind),site) in ordered)
                    cycles.AddEdge(from, to, kind, site.File, site.Line, site.Hits);
                var summary = cycles.Summary(fileIds.ToDictionary(p => p.Value, p => files[p.Key].RelativePath));
                cycleSummary = ArchitectureCycles.Encode(summary, graph.Generation);
            }
            if (changed == null)
            {
                using var adjacency = PhaseMetrics.Measure("projection.pack");
                packed = CsrGraphCache.PackOrdered(ordered.Length, ordered.Select(pair =>
                    new CsrGraphCache.Edge(pair.Key.Source,pair.Key.Target,pair.Key.Kind,pair.Value.Hits,pair.Value.Certainty)));
            }
        }

        var retainedEdges = new HashSet<(int Source, int Target, int Kind)>();
        if (changed != null && (!markdownOnly || snapshot.Partition?.Retained.Count > 0))
        {
            var removed = new List<(int Source, int Target, int Kind)>();
            using (var command = query("SELECT src_sid,dst_sid,kind_id,site_file_id,first_line,hit_count,certainty FROM edges" +
                (markdownOnly ? " WHERE kind_id=27 AND site_file_id IN (SELECT file_id FROM files WHERE kind=3)" : "")))
            using (var rows = command.ExecuteReader())
            {
                while (rows.Read())
                {
                    token.ThrowIfCancellationRequested();
                    var key = (rows.GetInt32(0), rows.GetInt32(1), rows.GetInt32(2));
                    if (!edges.TryGetValue(key, out var value))
                        removed.Add(key);
                    else if (value == (rows.GetInt32(3), rows.GetInt32(4), rows.GetInt32(5), rows.GetInt32(6)))
                        retainedEdges.Add(key);
                }
            }
            foreach (var key in removed)
                insert("DELETE FROM edges WHERE src_sid=$src AND dst_sid=$dst AND kind_id=$kind",
                    ("$src",key.Source), ("$dst",key.Target), ("$kind",key.Kind));
        }
        if (!precompute) PrepareRelations();
        using (PhaseMetrics.Measure("projection.relations"))
        {
            foreach (var (key,value) in ordered)
                if (!retainedEdges.Contains(key))
                    integers("INSERT OR REPLACE INTO edges VALUES($src,$dst,$kind,$file,$line,$hits,$certainty)",
                        ("$src",key.Source), ("$dst",key.Target), ("$kind",key.Kind), ("$file",value.File), ("$line",value.Line),
                        ("$hits",value.Hits), ("$certainty",value.Certainty));
        }
        if (markdownOnly) return;
        insert("INSERT OR REPLACE INTO meta VALUES('scc_summary_v1',$data)", ("$data",cycleSummary));
        if (changed == null)
        {
            using var adjacency = PhaseMetrics.Measure("projection.adjacency");
            const string added = """
                INSERT OR REPLACE INTO csr_overrides VALUES (NEW.src_sid,NEW.dst_sid,NEW.kind_id,NEW.hit_count,NEW.certainty);
                """;
            var deleted = $"""
                DELETE FROM csr_overrides WHERE src_sid=OLD.src_sid AND dst_sid=OLD.dst_sid AND kind_id=OLD.kind_id;
                INSERT INTO csr_overrides SELECT OLD.src_sid,OLD.dst_sid,OLD.kind_id,0,OLD.certainty
                    WHERE OLD.src_sid<={next} AND OLD.dst_sid<={next};
                """;
            insert($"""
                CREATE INDEX IF NOT EXISTS idx_symbols_test ON symbols(sid) WHERE is_test=1;
                CREATE INDEX IF NOT EXISTS idx_impact ON symbols(sid) WHERE kind IN (10,11,12,14);
                CREATE TRIGGER csr_insert AFTER INSERT ON edges BEGIN {added} END;
                CREATE TRIGGER csr_update AFTER UPDATE OF src_sid,dst_sid,kind_id,hit_count,certainty ON edges
                    BEGIN {deleted} {added} END;
                CREATE TRIGGER csr_delete AFTER DELETE ON edges BEGIN {deleted} END;
                CREATE TRIGGER IF NOT EXISTS csr_tests_insert BEFORE INSERT ON symbols
                    WHEN NEW.is_test=1 OR EXISTS(SELECT 1 FROM symbols WHERE sid=NEW.sid AND is_test=1)
                    BEGIN DELETE FROM meta WHERE key='csr_tests'; END;
                CREATE TRIGGER IF NOT EXISTS csr_tests_update AFTER UPDATE OF is_test,sid ON symbols
                    BEGIN DELETE FROM meta WHERE key='csr_tests'; END;
                CREATE TRIGGER IF NOT EXISTS csr_tests_delete AFTER DELETE ON symbols WHEN OLD.is_test=1
                    BEGIN DELETE FROM meta WHERE key='csr_tests'; END;
                """);
            var tests = testSymbols ?? new System.Collections.BitArray(Math.Min(next, CsrGraphCache.MaximumSid) + 1);
            if (testSymbols == null)
            {
                using var command = query("SELECT sid FROM symbols WHERE is_test=1");
                using var rows = command.ExecuteReader();
                while (rows.Read())
                {
                    token.ThrowIfCancellationRequested();
                    if (rows.GetInt64(0) is > 0 and <= CsrGraphCache.MaximumSid and var sid)
                        tests[(int)sid] = true;
                }
            }
            var flags = new byte[(tests.Length + 7) / 8];
            tests.CopyTo(flags, 0);
            insert("INSERT OR REPLACE INTO meta VALUES('csr_rows',$data),('csr_base',$epoch),('csr_tests',$tests)",
                ("$data",packed), ("$epoch",graph.Generation), ("$tests",flags));
            if (degrees != null) return;
        }
        insert("""
            WITH degree AS MATERIALIZED (
              SELECT dst_sid, COUNT(*) AS n FROM edges e JOIN symbols s ON s.sid=e.src_sid
              WHERE s.is_test=0 AND e.kind_id NOT IN (16,17,20,27) AND e.certainty=1 GROUP BY dst_sid)
            UPDATE symbols AS current SET in_degree=coalesce(d.n,0)
            FROM symbols AS s LEFT JOIN degree AS d ON d.dst_sid=s.sid
            WHERE current.sid=s.sid AND current.in_degree<>coalesce(d.n,0)
            """);

        void AddDocumentEdge(int from, int to, int file, int line)
        {
            if (from == to) return;
            ref var prior = ref CollectionsMarshal.GetValueRefOrAddDefault(edges, (from, to, 27), out _);
            prior = (file, prior.Hits == 0 ? line : Math.Min(line, prior.Line), prior.Hits+1, 1);
        }

        string? LinkIssue(string source, string target, out int? resolved, out int? targetSid)
        {
            resolved = null;
            targetSid = null;
            string? bundle = null;
            if (target.StartsWith('/'))
            {
                if (target.StartsWith("//", StringComparison.Ordinal)) return null;
                bundle = snapshot.BundleRoots.FirstOrDefault(path => source.StartsWith(path, StringComparison.Ordinal));
                if (bundle == null) return null;
                target = target[1..];
            }
            else if (Uri.TryCreate(target, UriKind.Absolute, out _)) return null;
            var hash = target.IndexOf('#');
            var path = Uri.UnescapeDataString((hash < 0 ? target : target[..hash]).Split('?')[0]).Replace('\\','/');
            if (path.Any(char.IsControl) || Path.IsPathRooted(path)) return "invalid-path";
            string relative;
            try
            {
                relative = path.Length == 0 && bundle == null ? source : Path.GetRelativePath(root,
                    Path.GetFullPath(Path.Combine(bundle ?? Path.GetDirectoryName(source) ?? "",path),root)).Replace('\\','/');
            }
            catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
            { return "invalid-path"; }
            if (Path.IsPathRooted(relative) || relative == ".." || relative.StartsWith("../",StringComparison.Ordinal)) return "outside-workspace";
            if (bundle != null && relative != bundle.TrimEnd('/') && !relative.StartsWith(bundle, StringComparison.Ordinal))
                return "outside-bundle";
            if (!lookups.FilesByPath.TryGetValue(relative, out var file) || file.Deleted || !pathComparer.Equals(relative, file.RelativePath))
            {
                var absolute = Path.Combine(root,relative);
                try { IndexPaths.RejectLinks(absolute); }
                catch (IndexStoreException) { return "link-target-unverified"; }
                if (!File.Exists(absolute) && !Directory.Exists(absolute)) return "missing-file";
            }
            else if (fileIds.TryGetValue(file.SourceId, out var id) || previous?.TryGetValue(":" + file.RelativePath, out id) == true)
                resolved = id;
            else throw InvalidSnapshot("Missing target file ID.");
            if (!IsMarkdown(relative)) return null;
            var anchor = hash < 0 ? "" : Uri.UnescapeDataString(target[(hash+1)..]);
            if (resolved == null) return anchor.Length == 0 ? null : "missing-heading";
            if (!documents.TryGetValue(resolved.Value, out var routes) && snapshot.Partition != null && !changed!.Contains(relative))
            {
                using var command = query("SELECT route,sid FROM symbols WHERE file_id=$file AND (kind=10 OR kind=11 AND route IS NOT NULL)");
                command.Parameters.AddWithValue("$file", resolved);
                using var rows = command.ExecuteReader();
                documents[resolved.Value] = routes = new(StringComparer.Ordinal);
                while (rows.Read()) routes.TryAdd(rows.IsDBNull(0) ? "" : rows.GetString(0), rows.GetInt32(1));
            }
            if (routes != null && routes.TryGetValue(anchor, out var destination)) targetSid = destination;
            else if (anchor.Length > 0) return "missing-heading";
            return null;
        }

        static bool IsMarkdown(string path) => Path.GetExtension(path).ToLowerInvariant() is ".md" or ".mdx" or ".markdown";
        Position? Locate(HarnessLocation? location)
        {
            if (location?.RawSpan is not {} span || !sourceLines.TryGetValue(location.SourceId,out var lines)) return null;
            return new(location.SourceId, files[location.SourceId].RelativePath, span.Start, span.Length, Line(lines, span.Start),
                Line(lines, span.Length == 0 ? span.Start : span.End - 1));
        }
    }

    internal static int EdgeKind(string name) => EdgeIds.ByName.GetValueOrDefault(name switch
        {
            "typeUse" => "type_use", "references_member" or "reads" or "writes" or "memberAccess" => "member_access",
            "constructs" or "creates" or "objectCreation" => "instantiates", _ => name
        });

    private static void AddEdge(Dictionary<(int Source, int Target, int Kind), (int File, int Line, int Hits, int Certainty)> edges,
        int from, int to, HarnessEdge edge, int site, int line)
    {
        var kind = EdgeKind(edge.Kind);
        if (kind < 1) return;
        var certainty = edge.Certainty == HarnessCertainty.Resolved ? 1 : 2;
        ref var prior = ref CollectionsMarshal.GetValueRefOrAddDefault(edges, (from,to,kind), out _);
        prior = prior.Hits == 0 || (certainty,site,line).CompareTo((prior.Certainty,prior.File,prior.Line)) < 0
            ? (site,line,prior.Hits+1,certainty) : (prior.File,prior.Line,prior.Hits+1,prior.Certainty);
    }

    internal static void WriteSource(SourcePartition partition, Dictionary<string,int> ids, int file, int[] lines,
        Insert execute, CancellationToken token)
    {
        var edges = new Dictionary<(int Source, int Target, int Kind), (int File, int Line, int Hits, int Certainty)>();
        foreach (var edge in partition.Edges)
            if (partition.Rewritten.Contains(edge.SourceNodeId) && edge.Evidence?.RawSpan is { } span && ids.TryGetValue(edge.SourceNodeId, out var from)
                && ids.TryGetValue(edge.TargetNodeId, out var to)) AddEdge(edges, from, to, edge, file, Line(lines, span.Start));
        if (partition.MovedLines)
        foreach (var item in partition.Declarations)
        {
            if (!ids.TryGetValue(item.LogicalSymbolId, out var sid)) continue;
            var part = item.Declarations!.Single(d => d.SourceId == partition.SourceId);
            if (part.RawSpan is not { } span) continue;
            var first = Line(lines,span.Start);
            var last = Line(lines,span.Length == 0 ? span.Start : span.End-1);
            execute("UPDATE symbols SET start_line=$start,end_line=$end WHERE sid=$sid AND file_id=$file",
                ("$start",first), ("$end",last), ("$sid",sid), ("$file",file));
            execute("UPDATE symbol_partials SET start_line=$start,end_line=$end WHERE sid=$sid AND file_id=$file",
                ("$start",first), ("$end",last), ("$sid",sid), ("$file",file));
            execute("UPDATE edges SET first_line=$line WHERE kind_id=20 AND site_file_id=$file AND dst_sid=$sid",
                ("$line",first), ("$file",file), ("$sid",sid));
        }
        var bySource = edges.ToLookup(p => p.Key.Source);
        foreach (var id in partition.Rewritten)
        {
            if (!ids.TryGetValue(id, out var sid)) continue;
            token.ThrowIfCancellationRequested();
            Degree(-1);
            execute("DELETE FROM edges WHERE src_sid=$src AND site_file_id=$file AND kind_id NOT IN (16,17,20,27)",
                ("$src",sid), ("$file",file));
            foreach (var ((from,to,kind),row) in bySource[sid])
                execute("INSERT INTO edges VALUES($src,$dst,$kind,$site,$line,$hits,$certainty)",
                    ("$src",from), ("$dst",to), ("$kind",kind), ("$site",file), ("$line",row.Line), ("$hits",row.Hits), ("$certainty",row.Certainty));
            Degree(1);

            void Degree(int change) => execute("""
                UPDATE symbols SET in_degree=in_degree+$change*affected.n FROM (
                    SELECT dst_sid,count(*) AS n FROM edges e JOIN symbols s ON s.sid=e.src_sid
                    WHERE src_sid=$src AND site_file_id=$file AND e.certainty=1 AND e.kind_id NOT IN (16,17,20,27) AND s.is_test=0 GROUP BY dst_sid
                ) affected WHERE symbols.sid=affected.dst_sid
                """, ("$change",change), ("$src",sid), ("$file",file));
        }
    }

    internal static int Line(int[] lines, int offset)
    {
        var i = Array.BinarySearch(lines, offset);
        return i < 0 ? ~i : i + 1;
    }
}
