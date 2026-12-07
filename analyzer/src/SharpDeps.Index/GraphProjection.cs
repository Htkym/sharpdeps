namespace SharpDeps.Index;

using System.Text;
using SharpDeps.Analysis.Contracts.Harness;

internal static class GraphProjection
{
    internal delegate void Insert(string sql, params (string Name, object? Value)[] values);
    private sealed record Position(string Source, string Path, int Start, int Length, int First, int Last);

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

    internal static void Write(IndexSnapshot snapshot, string root, Dictionary<string, int[]> sourceLines, Insert insert, CancellationToken token)
    {
        var graph = snapshot.Graph;
        var files = snapshot.Files.ToDictionary(f => f.SourceId);
        var nodes = graph.Nodes.ToDictionary(n => n.Id);
        var variants = graph.Variants.ToDictionary(v => v.Id);
        var search = snapshot.SearchText.ToDictionary(s => s.NodeId);
        var testNodes = new HashSet<string>();
        var projectTests = graph.Nodes.Where(n => n.Kind == HarnessNodeKind.Project)
            .ToDictionary(n => n.Id, n => n.Name.EndsWith("Tests", StringComparison.OrdinalIgnoreCase)
                || n.Name.EndsWith(".Test", StringComparison.OrdinalIgnoreCase));
        var symbolProjects = graph.SymbolOccurrences.GroupBy(o => o.LogicalSymbolId)
            .ToDictionary(g => g.Key, g => variants[g.First().VariantId].ProjectId);
        var documentIds = graph.Nodes.Where(n => n.Kind == HarnessNodeKind.Document && n.Location != null)
            .ToDictionary(n => n.Location!.SourceId, n => n.Id);
        var pathComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var filesByPath = snapshot.Files.Where(f => !f.Deleted).Select(f => f.RelativePath).ToHashSet(pathComparer);
        var headings = new Dictionary<string, HashSet<string>>(pathComparer);
        var unresolvedReason = graph.Diagnostics?.Any(d => d.Code == "cli.explicitlySelectedProjects" && d.Count > 0) == true
            ? "target-outside-project-scope" : "no-matching-symbol";
        var targets = graph.Edges.Where(e => e.Kind is "documents_symbol" or "mentions_symbol")
            .Select(e => e.SourceNodeId).ToHashSet();
        foreach (var node in graph.Nodes.Where(n => n.Kind is HarnessNodeKind.Type or HarnessNodeKind.Member
                     or HarnessNodeKind.Document or HarnessNodeKind.Section))
        {
            token.ThrowIfCancellationRequested();
            var metadata = search.GetValueOrDefault(node.Id);
            var code = node.Kind is HarnessNodeKind.Type or HarnessNodeKind.Member;
            var fullName = node.Kind == HarnessNodeKind.Member && node.ParentId is {} parent
                ? nodes[parent].Name + "." + node.Name : node.Kind == HarnessNodeKind.Document && node.Location is {} document
                ? files[document.SourceId].RelativePath : node.Name;
            var name = node.Kind == HarnessNodeKind.Type ? node.Name.Split('.').Last()
                : node.Kind == HarnessNodeKind.Document ? Path.GetFileName(fullName) : node.Name;
            var isTest = metadata?.IsTest == true || symbolProjects.TryGetValue(node.Id,out var project) && projectTests.GetValueOrDefault(project);
            if (isTest) testNodes.Add(node.Id);
            var rank = isTest ? 3 : !code ? 2 : metadata?.IsInterface == true ? 1 : 0;
            insert("INSERT INTO graph_symbols VALUES($g,$id,$kind,$name,$full,$test,$rank,$public)",
                ("$id",node.Id),("$kind",node.Kind.ToString()),("$name",name),("$full",fullName),("$test",isTest),("$rank",rank),("$public",metadata?.IsPublic == true));
            insert("INSERT INTO graph_fts_ids(generation,id) VALUES($g,$id)",("$id",node.Id));
            insert("INSERT INTO graph_name_fts(rowid,name,full_name) VALUES(last_insert_rowid(),$name,$full)",("$name",name),("$full",fullName));
            if (code || Locate(node.Location) is not {} pos) continue;
            AddLocation(node.Id,null,null,null,pos);
        }
        foreach (var group in graph.Nodes.Where(n => n.Kind == HarnessNodeKind.Section && n.Location?.RawSpan != null)
                     .GroupBy(n => files[n.Location!.SourceId].RelativePath))
        {
            var anchors = headings[group.Key] = new(StringComparer.OrdinalIgnoreCase);
            foreach (var section in group.OrderBy(n => n.Location!.RawSpan!.Value.Start))
            {
                var slug = Slug(section.Name);
                if (slug.Length == 0) continue;
                if (!anchors.Add(slug))
                    for (var suffix = 1; !anchors.Add(slug + "-" + suffix); suffix++) { }
            }
        }
        foreach (var occurrence in graph.SymbolOccurrences)
        {
            foreach (var location in occurrence.Declarations ?? (occurrence.Location is null ? [] : [occurrence.Location]))
                if (Locate(location) is {} pos)
                    AddLocation(occurrence.LogicalSymbolId,occurrence.Id,occurrence.VariantId,variants[occurrence.VariantId].ProjectId,pos);
        }
        foreach (var edge in graph.Edges)
        {
            token.ThrowIfCancellationRequested();
            var pos = Locate(edge.Evidence);
            var src = nodes[edge.SourceNodeId];
            string? doc = null;
            if (edge.Kind is "documents_symbol" or "mentions_symbol" && src.Kind == HarnessNodeKind.SymbolMention && src.ParentId is {} owner)
            {
                src = nodes[owner];
                while (src.Kind is not (HarnessNodeKind.Section or HarnessNodeKind.Document) && src.ParentId is {} ancestor)
                    src = nodes[ancestor];
                if (pos != null) doc = documentIds.GetValueOrDefault(pos.Source);
            }
            insert("INSERT INTO graph_relations VALUES($g,$id,$source,$target,$so,$to,$variant,$project,$kind,$certainty,$origin,$path,$first,$last,$test,$doc,$start,$length)",
                ("$id",edge.Id),("$source",src.Id),("$target",edge.TargetNodeId),("$so",edge.SourceOccurrenceId),("$to",edge.TargetOccurrenceId),
                ("$variant",edge.VariantId),("$project",edge.VariantId is {} v ? variants[v].ProjectId : null),("$kind",edge.Kind),
                ("$certainty",edge.Certainty.ToString()),("$origin",edge.Origin ?? edge.Producer),("$path",pos?.Path),
                ("$first",pos?.First),("$last",pos?.Last),("$test",testNodes.Contains(src.Id) || testNodes.Contains(edge.TargetNodeId)),("$doc",doc),("$start",pos?.Start),("$length",pos?.Length));
            if (pos is null) continue;
            var target = nodes[edge.TargetNodeId];
            if (edge.Origin == "ExplicitMetadata" && target.Kind == HarnessNodeKind.SymbolMention && !targets.Contains(target.Id))
                Issue("unresolvedSymbols",target.Name,unresolvedReason,pos);
            if (edge.Kind == "markdown-link")
            {
                var reason = edge.Certainty == HarnessCertainty.Unresolved ? "unresolved-reference" : LinkIssue(pos.Path,target.Name);
                if (reason is not null) Issue("brokenLinks",target.Name,reason,pos);
            }
        }

        string? LinkIssue(string source,string target)
        {
            if (target.StartsWith('/') || Uri.TryCreate(target, UriKind.Absolute, out _)) return null;
            var hash = target.IndexOf('#');
            var path = Uri.UnescapeDataString((hash < 0 ? target : target[..hash]).Split('?')[0]);
            if (path.Any(char.IsControl)) return "invalid-path";
            string relative;
            try
            {
                relative = path.Length == 0 ? source : Path.GetRelativePath(root,
                    Path.GetFullPath(Path.Combine(Path.GetDirectoryName(source) ?? "",path),root)).Replace('\\','/');
            }
            catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
            { return "invalid-path"; }
            if (Path.IsPathRooted(relative) || relative == ".." || relative.StartsWith("../",StringComparison.Ordinal)) return "outside-workspace";
            if (!filesByPath.Contains(relative))
            {
                var absolute = Path.Combine(root,relative);
                try { IndexPaths.RejectLinks(absolute); }
                catch (IndexStoreException) { return "link-target-unverified"; }
                if (!File.Exists(absolute) && !Directory.Exists(absolute)) return "missing-file";
            }
            if (hash >= 0 && hash < target.Length - 1 && IsMarkdown(relative)
                && (!headings.TryGetValue(relative,out var anchors) || !anchors.Contains(Uri.UnescapeDataString(target[(hash+1)..]))))
                return "missing-heading";
            return null;
        }

        static bool IsMarkdown(string path) => Path.GetExtension(path).ToLowerInvariant() is ".md" or ".mdx" or ".markdown";
        void Issue(string category,string target,string reason,Position pos) =>
            insert("INSERT INTO graph_doc_issues VALUES($g,$category,$path,$target,$reason,$first,$last)",
                ("$category",category),("$path",pos.Path),("$target",target),("$reason",reason),("$first",pos.First),("$last",pos.Last));
        void AddLocation(string id,string? occurrence,string? variant,string? project,Position pos) =>
            insert("INSERT INTO graph_locations VALUES($g,$id,$occ,$variant,$project,$source,$path,$start,$length,$first,$last)",
                ("$id",id),("$occ",occurrence),("$variant",variant),("$project",project),("$source",pos.Source),("$path",pos.Path),
                ("$start",pos.Start),("$length",pos.Length),("$first",pos.First),("$last",pos.Last));
        Position? Locate(HarnessLocation? location)
        {
            if (location?.RawSpan is not {} span || !sourceLines.TryGetValue(location.SourceId,out var lines)) return null;
            int Line(int offset) { var i = Array.BinarySearch(lines,offset); return i < 0 ? ~i : i+1; }
            return new(location.SourceId,files[location.SourceId].RelativePath,span.Start,span.Length,Line(span.Start),
                Line(span.Length == 0 ? span.Start : span.End-1));
        }
    }

    private static string Slug(string heading)
    {
        var result = new StringBuilder();
        foreach (var rune in heading.Trim().ToLowerInvariant().EnumerateRunes())
            if (Rune.IsLetterOrDigit(rune) || rune.Value is '-' or '_') result.Append(rune);
            else if (Rune.IsWhiteSpace(rune)) result.Append('-');
        return result.ToString();
    }
}

