namespace SharpDeps.Index;

using System.Globalization;

internal sealed class QuerySelection
{
    public required string RequestId { get; init; }
    public required string Kind { get; init; }
    public required QueryScope Scope { get; init; }
    public string? Freshness { get; init; }
    public int? PageSize { get; init; }
    public string? Term { get; init; }
    public string? Cursor { get; init; }
    public string[]? Ids { get; init; }
    public string? NodeId { get; init; }
    public string? TargetId { get; init; }
    public string? GitDiff { get; init; }
    public string? Lens { get; init; }
    public bool Dependents { get; init; }
    public bool IncludeDeclarationRows { get; init; }
    public bool IncludeCandidates { get; init; }
    public bool IncludeDocuments { get; init; }
    public string? Path { get; init; }
    public int? Offset { get; init; }
    public string? Text { get; init; }
    public QueryBudget Budget { get; init; } = new();

    internal sealed class QueryScope
    {
        public required string[] VariantIds { get; init; }
        public string? Kind { get; init; }
        public string? ProjectId { get; init; }
        public string? ParentId { get; init; }
        public string? CycleId { get; init; }
        public bool CyclesOnly { get; init; }
        public string[]? ResultKinds { get; init; }
        public bool IncludeExternal { get; init; } = true;
    }

    internal sealed class QueryBudget
    {
        public int MaxNodes { get; init; } = 100;
        public int MaxEdges { get; init; } = 200;
        public int MaxDepth { get; init; } = 1;
    }

    internal void Validate()
    {
        if (Kind is not ("Status" or "File" or "GeneratedSource" or "TypeAt" or "Browse" or "Search" or "Symbol" or "Impact") ||
            Scope?.VariantIds is not { Length: <= 64 } variants ||
            variants.Any(string.IsNullOrWhiteSpace) || variants.Distinct().Count() != variants.Length ||
            Scope.ResultKinds?.Any(k => k is not ("Docs" or "Code" or "Other")) == true ||
            Budget is not { MaxNodes: >= 1 and <= 500, MaxEdges: >= 1 and <= 1000, MaxDepth: >= 1 and <= 8 } ||
            Term?.Length > 128 || PageSize is < 1 or > 500 || Freshness is not (null or "AllowStale") ||
            Cursor != null && (!int.TryParse(Cursor, NumberStyles.None, CultureInfo.InvariantCulture, out var n)
                || n > MaximumCollectionItems) ||
            Ids is { Length: > 64 } || Ids?.Any(string.IsNullOrWhiteSpace) == true ||
            Text != null && Kind != "TypeAt" || Kind == "TypeAt" && (Offset is null or < 0 || Offset > Text?.Length) ||
            Kind == "GeneratedSource" && Path?.StartsWith("generated/", StringComparison.Ordinal) != true ||
            Kind is "TypeAt" or "File" && string.IsNullOrWhiteSpace(Path))
            throw new JsonException();
        if (Kind != "Impact")
        {
            if (Lens != null || GitDiff != null || TargetId != null) throw new JsonException();
            return;
        }
        if (Lens is not (null or "impact" or "shortestPath") ||
            (Lens == "shortestPath") != (TargetId != null) || TargetId != null && string.IsNullOrWhiteSpace(TargetId))
            throw new JsonException();
        if (GitDiff == null)
        {
            if (string.IsNullOrWhiteSpace(NodeId)) throw new JsonException();
        }
        else if (NodeId != null || Lens != "impact" || string.IsNullOrWhiteSpace(GitDiff) ||
            GitDiff.Length > 256 || GitDiff.StartsWith('-') || GitDiff.Any(char.IsControl)) throw new JsonException();
    }

    internal QueryWireReply Run(IndexReader reader, GraphQuery.Cache cache, string? overlay, int[]? seeds, CancellationToken token)
    {
        var summary = reader.ReadSummary();
        var variants = Scope.VariantIds;
        var all = summary.Count == summary.Variants.Length ? summary.Variants
            : JsonSerializer.Deserialize((string)reader.Meta("variant_ids"), IndexJson.Default.StringArray)!;
        if (Kind == "Status" && variants.Length == 0) variants = all;
        if (variants.Any(v => !all.Contains(v))) throw new IndexStoreException("QUERY_VARIANT_UNKNOWN", "Unknown variant.");
        var snapshot = new
        {
            workspaceId = summary.Workspace, id = summary.Snapshot, summary.Generation, summary.Coverage,
            variantIds = variants.Take(64), variantCount = variants.Length, freshness = "unverified",
            resultFilterVersion = 1, symbolDeclarationRowsVersion = 1, namespaceBrowseVersion = 1, cycleWitness = true
        };
        var response = new QueryWireReply(RequestId, snapshot);
        if (Kind == "Status") return response;
        if (Kind == "GeneratedSource")
        {
            IndexSnapshotValidator.ValidateRelativePath(Path!);
            using var query = reader.Command("SELECT sha256,size FROM stored_files WHERE kind=4 AND path=$path", ("$path", Path));
            using var row = query.ExecuteReader();
            if (!row.Read()) return response;
            var size = row.GetInt64(1);
            if (size > 2 * 1024 * 1024) response.TruncationReasons.Add("GENERATED_SOURCE_TOO_LARGE");
            else
            {
                var hash = (byte[])row[0];
                response.GeneratedSource = reader.StoredBody(hash, size);
                response.ContentHash = Convert.ToHexStringLower(hash);
            }
            return response;
        }
        if (Kind == "File")
        {
            using var query = reader.Command("SELECT lower(hex(sha256)) FROM files WHERE path=$path", ("$path", Path));
            response.ContentHash = query.ExecuteScalar() as string;
            return response;
        }
        var graph = cache.SavedGraph ??= new(reader, overlay, token);
        graph.Select(this, response, reader, cache, seeds, token);
        return response;
    }
}

internal sealed class QueryWireReply(string requestId, object snapshot)
{
    public string ApiVersion => "1";
    public string RequestId => requestId;
    public object Snapshot => snapshot;
    public List<object> Items { get; } = [];
    public List<object> Candidates { get; } = [];
    public List<object> Unresolved { get; } = [];
    public bool Truncated => TruncationReasons.Count > 0;
    public HashSet<string> TruncationReasons { get; } = [];
    public string? NextCursor { get; set; }
    public string? ContentHash { get; set; }
    public string? GeneratedSource { get; set; }
    public List<object>? CycleGroups { get; set; }
    public string[] Diagnostics => [];
    public string[] Errors => [];

    internal void Add(object item, HarnessCertainty certainty = HarnessCertainty.Resolved) =>
        (certainty switch
        {
            HarnessCertainty.Resolved => Items, HarnessCertainty.Candidate => Candidates, _ => Unresolved
        }).Add(item);
}
