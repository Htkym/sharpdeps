namespace SharpDeps.Query;

using SharpDeps.Analysis.Core.Diagnostics;
using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using SharpDeps.Analysis.Contracts.Harness;
using SharpDeps.Analysis.Core.Text;
using SharpDeps.Index;

public sealed partial class ExplorationService
{
    private readonly IQueryIndex index;
    private readonly QueryWorkspace? workspace;
    private readonly bool trusted;

    public Func<CancellationToken, ExploreOwnerObservation>? OwnerStatusProvider { get; init; }

    public ExplorationService(IQueryIndex index, QueryWorkspace? workspace = null, bool isTrusted = false)
    {
        ArgumentNullException.ThrowIfNull(index);
        this.index = index;
        trusted = isTrusted;
        this.workspace = isTrusted ? workspace : null;
    }

    public ExploreReply Execute(ExploreRequest request, CancellationToken cancellationToken = default,
        CancellationToken deadlineToken = default)
    {
        request = Normalize(request);
        using var execution = new ExplorationExecutionBudget(request, cancellationToken, deadlineToken);
        try
        {
            execution.Check();
            var saved = PrepareSnapshot(request, execution.Token);
            execution.StartQuery();
            var reply = ExecutePrepared(request, saved, execution);
            execution.CallerToken.ThrowIfCancellationRequested();
            if (reply.Succeeded) execution.Check();
            return reply;
        }
        catch (OperationCanceledException) { return RequestFailure(execution.Code); }
        catch (QuerySourceException error) { return RequestFailure(error.Code); }
        catch (IndexStoreException error) { return RequestFailure(error.Code); }
    }

    internal static ExploreRequest Normalize(ExploreRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        request = request with { Budget = request.Budget ?? new QueryBudget(MaxChars: 12000, MaxBytes: 48000) };
        Validate(request);
        return request;
    }

    internal ExplorationSnapshot PrepareSnapshot(ExploreRequest request, CancellationToken token)
    {
        using var preparation = PhaseMetrics.Measure("explore.prepare-standard");
        token.ThrowIfCancellationRequested();
        var saved = index is PinnedQueryIndex pinned ? pinned.PrepareExploration(token)
            : ExplorationSnapshotCache.Get(index.ReadSnapshot(token), token);
        if (request.QueryKind == ExploreQueryKind.HttpGetLiteral)
            _ = saved.GetHttpGetDeclarations(request.Query, token);
        else
        {
            // A single existing saved identity resolves without lexical lookup or multi-match ranking.
            // Keep ordinary, mixed, unknown and multiple-identity queries prepared before execution.
            var query = request.Query.Trim();
            if (!Run.IsSavedIdentity(query)
                || !saved.nodes.ContainsKey(query) && !saved.occurrences.ContainsKey(query))
                _ = saved.GetSearchIndex(token);
        }
        token.ThrowIfCancellationRequested();
        return saved;
    }

    internal ExploreReply ExecutePrepared(ExploreRequest request, ExplorationSnapshot saved,
        ExplorationExecutionBudget execution)
    {
        using var metricsScope = PhaseMetrics.Measure("explore.execute");
        Run? run = null;
        try
        {
            execution.Check();
            if (request.ProjectId is not null && request.VariantId is not null
                && saved.saved.Graph.Variants.Any(v => v.Id == request.VariantId && v.ProjectId != request.ProjectId))
                throw new ArgumentException("Project and variant scopes disagree.", nameof(request));
            run = new Run(saved, index, workspace, trusted, request, execution, execution.CallerToken);
            run.Check();
            if (request.ObserveOwner)
            {
                run.ObserveOwner(OwnerStatusProvider?.Invoke(execution.Token));
                run.Check();
            }
            if (request.Freshness == QueryFreshnessPolicy.Refresh)
                run.Error("UPDATE_REQUIRED", "Request a trusted coordinator update and open a new reader.");
            else if (request.Freshness == QueryFreshnessPolicy.RequireFresh) run.Verify();
            if (run.Errors.Count == 0 && request.ScopePolicy == ExploreScopePolicy.Discover)
                run.Discover();
            else if (run.Errors.Count == 0 && run.Resolve() && run.ValidateEvidenceRef() && (request.PathTo is null || run.ResolvePathEndpoints()))
            {
                run.Expand();
                if (request.PathTo is not null) run.PrepareRetainedPath();
                if (request.Format == ExploreFormat.Agent) run.PrepareAgentSummary();
                run.ReadUnits();
                if (request.Freshness == QueryFreshnessPolicy.RequireFresh && run.Errors.Count == 0) run.Verify();
            }
            run.Check();
        }
        catch (OperationCanceledException)
        {
            if (run is null) return RequestFailure(execution.Code);
            run.Cancel(execution.CallerToken.IsCancellationRequested);
        }
        catch (QuerySourceException error)
        {
            if (run is null) return RequestFailure(error.Code);
            run.Error(error.Code, "Verify source inputs and retry.", error.RelativePath);
        }
        catch (IndexStoreException error)
        {
            if (run is null) return RequestFailure(error.Code);
            run.Error(error.Code, "Reopen the current index through its trusted owner.");
        }
        if (run!.Errors.Count != 0) run.Units.Clear();
        return run.Finish();
    }

    private static ExploreReply RequestFailure(string code)
    {
        var text = $"SharpDeps explore outcome=failed\nError {code}: request did not complete; no source returned.\nFreshness=unverified\n";
        var wire = JsonSerializer.Serialize(new { content = new[] { new { type = "text", text } }, isError = true });
        return new(text, [new(code, "Inspect the failure code; preserve the agreed scope and finite budgets.")], [], [code],
            wire.Length, Encoding.UTF8.GetByteCount(wire)) { Outcome = "failed" };
    }

    private static void Validate(ExploreRequest request)
    {
        static bool Text(string? value, int maximum) => value is null
            || value.Length <= maximum && !string.IsNullOrWhiteSpace(value) && !value.Any(char.IsControl);
        ValidateEvidenceRefRequest(request);
        var budget = request.Budget!;
        var literal = request.QueryKind == ExploreQueryKind.HttpGetLiteral;
        if (request.Query is null)
            throw new ArgumentException("Exploration requires a query string.", nameof(request));
        if (request.ScopePolicy == ExploreScopePolicy.Discover
            && (literal || request.PathTo is not null || HasSavedIdentity(request.Query)))
            throw new ArgumentException("Discover accepts ordinary names and paths; use unique for exact identities, pathTo or HttpGet literals.", nameof(request));
        if ((literal ? !HttpGetLiteral(request.Query) : !Text(request.Query, 1024) || string.IsNullOrWhiteSpace(request.Query))
            || !Text(request.ProjectId, 128) || !Text(request.VariantId, 128) || !Text(request.PathPrefix, 512)
            || request.PathTo is { } target && (literal || !Text(target, 128) || !IsOccurrenceIdentity(target.Trim()) || !IsOccurrenceIdentity(request.Query.Trim()))
            || request.ResponseMode is { } mode && !Enum.IsDefined(mode)
            || !Enum.IsDefined(request.Freshness) || !Enum.IsDefined(request.Format) || !Enum.IsDefined(request.ScopePolicy) || !Enum.IsDefined(request.QueryKind)
            || budget.MaxNodes is < 1 or > 500
            || budget.MaxEdges is < 1 or > 1000 || budget.MaxDepth is < 1 or > 8
            || !ExplorationExecutionBudget.Finite(request.PrepareMaxMilliseconds)
            || !ExplorationExecutionBudget.Finite(budget.MaxMilliseconds)
            || budget.MaxChars is < 2048 or > 1000000
            || budget.MaxBytes is < 2048 or > 4000000)
            throw new ArgumentException("Invalid exploration arguments or budgets.", nameof(request));
        if (request.PathPrefix is { } prefix)
        {
            try { IndexSnapshotValidator.ValidateRelativePath(prefix.TrimEnd('/')); }
            catch (IndexStoreException error) { throw new ArgumentException("Invalid exploration path scope.", nameof(request), error); }
        }
    }

    private static bool HttpGetLiteral(string? value)
    {
        if (value is null || value.Length > 1024 || value.Any(char.IsControl)) return false;
        for (var index = 0; index < value.Length; index++)
            if (char.IsSurrogate(value[index]) && (!char.IsHighSurrogate(value[index])
                || ++index >= value.Length || !char.IsLowSurrogate(value[index]))) return false;
        return true;
    }

    private static bool IsOccurrenceIdentity(string value) => value.Length == 69 && value.StartsWith("hocc_", StringComparison.Ordinal)
        && !value.AsSpan(5).ContainsAnyExcept("0123456789abcdef");

    private static bool IsDocument(HarnessNode node) => ExplorationSnapshot.IsDocument(node);

    private sealed record Selected(HarnessNode Node, HarnessSymbolOccurrence? Occurrence, int Priority,
        string Reason, HarnessCertainty Certainty, bool IncludeSource)
    {
        public string Identity => Occurrence?.Id ?? Node.Id;
    }
    private sealed record Pending(Selected Selection, HarnessLocation Location, string Reason,
        int? RequiredChars = null, int? RequiredBytes = null, int SourcePriority = 4);
    private sealed record Relation(HarnessEdge Edge, Selected From, Selected To, bool OutsideScope);
    private enum MatchTier { Identity, ExactName, ExactPath, NameComponents, SignatureComponents, IndexHit, Substring }
    private sealed record Match(HarnessNode Node, MatchTier Tier, bool Exact, bool Qualified, bool PathMatch = false,
        uint MatchedTerms = 0, uint NameTerms = 0);
    private closed record AgentDetail(Selected Root)
    {
        public sealed record Aggregate(Selected Root, int? SelectedMembers, CallerCounts? Callers) : AgentDetail(Root);
        public sealed record Member(Selected Root, Selected Selection, HarnessLocation? Location) : AgentDetail(Root);
    }

    private readonly record struct CallerCounts(int Symbols, int Occurrences, int Sites);
    private sealed record AgentSummary(AgentDetail[] Rows, int Roots, int Selected, int Relations,
        int RelationKinds, int Resolved, int Candidate, int Unresolved);
    private sealed record RetainedPath(string Status, string Reason, HarnessEdge[] Hops, bool Incomplete);

    private sealed partial class Run
    {
        private readonly ExplorationSnapshot owner;
        private readonly IQueryIndex index;
        private readonly QueryWorkspace? workspace;
        private readonly bool trusted;
        private readonly ExploreRequest request;
        private readonly ExploreResponseMode? responseMode;
        private readonly CancellationTokenSource timer;
        private readonly CancellationToken originalToken;
        private readonly ExplorationExecutionBudget execution;
        private readonly Dictionary<string, Selected> selected = new(StringComparer.Ordinal);
        private readonly List<Relation> relations = [];
        private readonly List<Selected> roots = [];
        private readonly Dictionary<string, Match> sourceMatches = new(StringComparer.Ordinal);
        private readonly Dictionary<string, HarnessEdge[]> httpGetMatches = new(StringComparer.Ordinal);
        private readonly HashSet<string> sourcePaths = new(StringComparer.Ordinal);
        private readonly HashSet<string> bodySelections = new(StringComparer.Ordinal);
        private readonly List<Pending> pending = [];
        private readonly List<Pending> allCandidates = [];
        private readonly HashSet<string> reasons = new(StringComparer.Ordinal);
        private readonly List<(string Project, string Variant)> choices = [];
        private readonly List<(string Project, string Variant)> alternativeScopes = [];
        private readonly List<Match> symbolChoices = [];
        private string[] searchTerms = [];
        private bool? ordinaryNamePhrase;
        private string? scopeDecision;
        private int excludedScopes;
        private AgentSummary? agentSummary;
        private HarnessSymbolOccurrence? pathSource;
        private HarnessSymbolOccurrence? pathTarget;
        private RetainedPath? retainedPath;
        private string? project;
        private string? variant;
        private int relationDisplayLimit = 8;
        private int omissionDisplayLimit = 8;
        private bool showCandidateLocations; // Enabled only after source planning; first optional budget fallback.
        private string? cachedSourceId;
        private string? cachedSourceText;
        private readonly IReadOnlyDictionary<string, string> storedBodies;
        private QueryFreshness freshness = new("unverified", null, [], ["complete inventory/configuration not checked"]);
        private ExploreOwnerObservation? ownerObservation;
        public List<QueryIssue> Errors { get; } = [];
        public List<ExploreUnit> Units { get; } = [];

        public Run(ExplorationSnapshot owner, IQueryIndex index, QueryWorkspace? workspace, bool trusted,
            ExploreRequest request, ExplorationExecutionBudget execution, CancellationToken token)
        {
            this.owner = owner; this.index = index; this.workspace = workspace; this.trusted = trusted;
            this.request = request; originalToken = token; this.execution = execution; timer = execution.Source;
            responseMode = request.ResponseMode == ExploreResponseMode.Overview
                && (request.PathTo is not null || request.QueryKind == ExploreQueryKind.Symbol
                    && Terms(request.Query) is { Length: > 0 } terms && terms.All(IsSavedIdentity))
                ? ExploreResponseMode.Evidence : request.ResponseMode;
            storedBodies = owner.storedBodies;
            project = request.ProjectId; variant = request.VariantId;
        }

        public void Check() => execution.Check();
        public void Error(string code, string message, string? path = null)
        {
            if (!Errors.Any(e => e.Code == code && e.Path == path)) Errors.Add(new(code, message, path));
        }
        public void Cancel(bool requested)
        {
            var code = requested ? "CANCELLED" : execution.Code;
            Error(code, code == "CANCELLED" ? "The request was cancelled."
                : "The exploration deadline expired; narrow the query within the agreed budget.");
            Units.Clear();
        }
        public void Verify()
        {
            Check();
            if (!trusted) { Error("WORKSPACE_UNTRUSTED", "Current source requires workspace trust."); return; }
            if (workspace is null) { Error("FRESHNESS_UNVERIFIED", "Supply the trusted source owner and configuration proof."); return; }
            freshness = workspace.VerifyForQuery(owner.saved, timer.Token);
            Check();
            if (freshness.State != "verified-current")
                Error("FRESHNESS_REQUIREMENT_NOT_MET", "Wait for the trusted owner to publish a current generation, then reopen the reader.");
        }

        public void ObserveOwner(ExploreOwnerObservation? observation)
        {
            ownerObservation = new("unavailable");
            if (observation is null || observation.State is not ("absent" or "unavailable" or "idle" or "updating" or "dirty" or "degraded" or "stopping")) return;
            var noIdentity = observation.WorkspaceId is null && observation.SnapshotId is null && observation.Generation is null;
            var identity = observation.WorkspaceId is { Length: 35 } workspaceId && workspaceId.StartsWith("hw_", StringComparison.Ordinal)
                && !workspaceId.AsSpan(3).ContainsAnyExcept("0123456789abcdef")
                && observation.SnapshotId is { Length: > 0 and <= 2048 } snapshotId && !string.IsNullOrWhiteSpace(snapshotId) && snapshotId == snapshotId.Trim()
                && !snapshotId.Any(char.IsControl) && observation.Generation is >= 0;
            var noRevision = observation.Revision is null && observation.DesiredRevision is null;
            var revision = observation.Revision is { } current && current >= 0
                && observation.DesiredRevision is { } desired && desired >= current;
            if ((!noIdentity && !identity) || (!noRevision && !revision)) return;
            if (observation.State is "absent" or "unavailable")
            {
                if (noIdentity && noRevision) ownerObservation = observation;
                return;
            }
            ownerObservation = observation;
        }

        private bool PathAllowed(HarnessLocation location) => request.PathPrefix is not { } prefix
            || owner.files.TryGetValue(location.SourceId, out var file)
                && (file.RelativePath == prefix || file.RelativePath.StartsWith(prefix.TrimEnd('/') + "/", StringComparison.Ordinal));

        private bool NodeAllowed(HarnessNode node, string? selectedVariant = null)
        {
            if (IsDocument(node) && project is not null && !DocumentScopeProven(node, selectedVariant, project)) return false;
            if (project is not null && !IsDocument(node) && owner.Project(node) != project) return false;
            if (selectedVariant is not null && !IsDocument(node)
                && !(owner.bySymbol.GetValueOrDefault(node.Id) ?? []).Any(o => o.VariantId == selectedVariant)) return false;
            return request.PathPrefix is null || owner.Locations(node, selectedVariant).Any(PathAllowed);
        }

        private HarnessNode DocumentSection(HarnessNode node)
        {
            while (node.Kind is not (HarnessNodeKind.Section or HarnessNodeKind.Document)
                && node.ParentId is { } parent && owner.nodes.TryGetValue(parent, out var ancestor)) node = ancestor;
            return node;
        }

        private bool DocumentScopeProven(HarnessNode node, string? selectedVariant, string selectedProject)
        {
            Check();
            var section = DocumentSection(node).Id;
            foreach (var edge in owner.documentEdges.GetValueOrDefault(section) ?? [])
            {
                Check();
                if (selectedVariant is not null && edge.VariantId is not null && edge.VariantId != selectedVariant) continue;
                var from = owner.nodes[edge.SourceNodeId]; var to = owner.nodes[edge.TargetNodeId];
                HarnessNode code; string? occurrenceId;
                if (IsDocument(from) && DocumentSection(from).Id == section && !IsDocument(to))
                { code = to; occurrenceId = edge.TargetOccurrenceId; }
                else if (IsDocument(to) && DocumentSection(to).Id == section && !IsDocument(from))
                { code = from; occurrenceId = edge.SourceOccurrenceId; }
                else continue;
                if (owner.Project(code) != selectedProject) continue;
                if (selectedVariant is null) return true;
                if (occurrenceId is not null && owner.occurrences[occurrenceId].VariantId == selectedVariant) return true;
                if (edge.VariantId == selectedVariant) return true;
            }
            return false;
        }

        public bool Resolve()
        {
            using var metricsScope = PhaseMetrics.Measure("explore.resolve");
            Check();
            if (project is not null && !owner.saved.Graph.Variants.Any(v => v.ProjectId == project))
            { Error("SCOPE_NOT_FOUND", "The project is not in this selected index."); return false; }
            if (variant is not null)
            {
                var scope = owner.saved.Graph.Variants.FirstOrDefault(v => v.Id == variant);
                if (scope is null) { Error("SCOPE_NOT_FOUND", "The variant is not in this selected index."); return false; }
                project ??= scope.ProjectId;
            }
            if (request.QueryKind == ExploreQueryKind.HttpGetLiteral) return ResolveHttpGet();
            var matches = Search();
            if (Errors.Count != 0) return false;
            if (choices.Count > 1)
            {
                if (request.ScopePolicy == ExploreScopePolicy.PreferDebug) scopeDecision = "ambiguous-explicit-occurrences";
                return false;
            }
            if (matches.Count == 0)
            { Error("SYMBOL_NOT_FOUND", "No match in the selected index; try a qualified name, exact identity or saved file path."); return false; }
            foreach (var match in matches.Where(m => !IsDocument(m.Node)))
                foreach (var occurrence in owner.bySymbol.GetValueOrDefault(match.Node.Id) ?? [])
                {
                    Check();
                    var scope = owner.saved.Graph.Variants.Single(v => v.Id == occurrence.VariantId);
                    if ((project is null || scope.ProjectId == project) && (variant is null || scope.Id == variant)
                        && owner.Locations(match.Node, occurrence.VariantId).Any(PathAllowed))
                        choices.Add((scope.ProjectId, scope.Id));
                }
            var tuples = choices.Distinct().OrderBy(t => t.Project, StringComparer.Ordinal).ThenBy(t => t.Variant, StringComparer.Ordinal).ToArray();
            choices.Clear(); choices.AddRange(tuples);
            if (request.ScopePolicy == ExploreScopePolicy.PreferDebug && choices.Count > 0 && !TryPreferScope())
            {
                if (Errors.Count == 0) reasons.Add("SCOPE_AMBIGUOUS");
                return false;
            }
            if (choices.Count > 1) { reasons.Add("SCOPE_AMBIGUOUS"); return false; }
            if (choices.Count == 1)
            {
                project = choices[0].Project; variant = choices[0].Variant; choices.Clear();
            }
            if (request.ScopePolicy == ExploreScopePolicy.PreferDebug && scopeDecision is null && matches.All(match => IsDocument(match.Node)))
                scopeDecision = "no-code-scope";
            matches = matches.Where(m => NodeAllowed(m.Node, variant)).ToList();
            matches = OrderMatches(matches);
            if (Terms(request.Query).Length == 1 && matches.Where(m => m.Exact).ToArray() is { Length: > 1 } exact)
            {
                var families = exact.Select(m => m.Node.Kind == HarnessNodeKind.Member ? m.Node.ParentId
                    : Regex.Replace(m.Node.Name, "[<`].*$", "", RegexOptions.CultureInvariant)).Distinct(StringComparer.Ordinal).ToArray();
                if (families.Length > 1) { symbolChoices.AddRange(exact); reasons.Add("SYMBOL_AMBIGUOUS"); return false; }
            }
            foreach (var match in matches.Take(request.Budget!.MaxNodes))
            {
                Check();
                var include = match.PathMatch || match.Node.Kind != HarnessNodeKind.Type || !matches.Any(m => m.Node.Kind == HarnessNodeKind.Member
                    && m.Node.ParentId == match.Node.Id && m.Exact);
                sourceMatches[match.Node.Id] = match;
                var item = Select(match.Node, variant, 0, match.Exact ? "requested" : "lexical match", HarnessCertainty.Resolved, include);
                if (item is not null) roots.Add(item);
            }
            if (matches.Count > roots.Count) reasons.Add("NODE_LIMIT");
            return roots.Count != 0;
        }

        private bool ResolveHttpGet()
        {
            var matches = new Dictionary<string, List<HarnessEdge>>(StringComparer.Ordinal);
            foreach (var edge in owner.GetHttpGetDeclarations(request.Query, timer.Token))
            {
                Check();
                var occurrence = owner.occurrences[edge.SourceOccurrenceId!];
                var scope = owner.saved.Graph.Variants.Single(value => value.Id == occurrence.VariantId);
                if (project is not null && scope.ProjectId != project || variant is not null && scope.Id != variant
                    || edge.Evidence is not { } evidence || !PathAllowed(evidence)) continue;
                if (!matches.TryGetValue(occurrence.Id, out var sites)) matches.Add(occurrence.Id, sites = []);
                sites.Add(edge);
                if (!choices.Contains((scope.ProjectId, scope.Id))) choices.Add((scope.ProjectId, scope.Id));
            }
            if (matches.Count == 0)
            {
                Error("HTTP_GET_DECLARATION_NOT_FOUND", "No exact captured HttpGet fragment in the selected saved view; missing or omitted metadata is not route absence.");
                return false;
            }
            choices.Sort((left, right) =>
            {
                var order = StringComparer.Ordinal.Compare(left.Project, right.Project);
                return order != 0 ? order : StringComparer.Ordinal.Compare(left.Variant, right.Variant);
            });
            if (request.ScopePolicy == ExploreScopePolicy.PreferDebug && !TryPreferScope())
            { reasons.Add("SCOPE_AMBIGUOUS"); return false; }
            if (choices.Count > 1) { reasons.Add("SCOPE_AMBIGUOUS"); return false; }
            if (choices.Count == 1)
            { project = choices[0].Project; variant = choices[0].Variant; choices.Clear(); }
            foreach (var (identity, sites) in matches.OrderBy(pair => pair.Key, StringComparer.Ordinal))
            {
                Check();
                var occurrence = owner.occurrences[identity];
                if (occurrence.VariantId != variant) continue;
                var node = owner.nodes[occurrence.LogicalSymbolId];
                var item = Select(node, occurrence.VariantId, 0, "requested", HarnessCertainty.Resolved, true);
                if (item is null) continue;
                roots.Add(item);
                httpGetMatches.Add(item.Identity, sites.ToArray());
                sourceMatches[node.Id] = new(node, MatchTier.ExactName, true, true);
            }
            return roots.Count != 0;
        }

        private bool TryPreferScope()
        {
            if (request.ScopePolicy != ExploreScopePolicy.PreferDebug) return false;
            var identities = (request.QueryKind == ExploreQueryKind.Symbol ? Terms(request.Query) : Array.Empty<string>()).Select(term => owner.occurrences.TryGetValue(term, out var occurrence)
                ? owner.nodes[occurrence.LogicalSymbolId] : owner.nodes.GetValueOrDefault(term))
                .OfType<HarnessNode>().DistinctBy(node => node.Id).ToArray();
            if (identities.Length > 0)
            {
                var count = choices.Count;
                choices.RemoveAll(choice => identities.Any(node => !IdentityAllowsScope(node, choice)));
                excludedScopes = count - choices.Count;
                if (choices.Count == 0)
                {
                    scopeDecision = "incompatible-explicit-identities";
                    Error("SYMBOL_OUTSIDE_SCOPE", "No matching saved scope contains all explicit identities within the supplied path.");
                    return false;
                }
            }
            if (choices.Count == 1)
            {
                project = choices[0].Project; variant = choices[0].Variant; choices.Clear();
                scopeDecision = request.VariantId is not null ? "explicit-variant"
                    : request.QueryKind == ExploreQueryKind.Symbol && Terms(request.Query).Any(owner.occurrences.ContainsKey) ? "explicit-occurrence"
                    : excludedScopes > 0 ? "selected-by-explicit-identities" : "unique-matching-scope";
                return true;
            }
            if (choices.Any(choice => choice.Project != choices[0].Project))
            { scopeDecision = "ambiguous-multiple-projects"; return false; }
            var candidateIds = choices.Select(choice => choice.Variant).ToHashSet(StringComparer.Ordinal);
            HarnessVariant? preferred = null;
            foreach (var candidate in owner.saved.Graph.Variants)
            {
                Check();
                if (!candidateIds.Contains(candidate.Id) || !candidate.Configuration.Equals("Debug", StringComparison.OrdinalIgnoreCase)) continue;
                if (preferred is not null) { scopeDecision = "ambiguous-multiple-debug-variants"; return false; }
                preferred = candidate;
            }
            if (preferred is null) { scopeDecision = "ambiguous-no-debug-variant"; return false; }
            project = preferred.ProjectId; variant = preferred.Id;
            alternativeScopes.AddRange(choices.Where(choice => choice.Variant != variant));
            choices.Clear();
            scopeDecision = "selected-unique-saved-debug";
            return true;
        }

        private bool IdentityAllowsScope(HarnessNode node, (string Project, string Variant) choice)
        {
            Check();
            if (IsDocument(node))
                return DocumentScopeProven(node, choice.Variant, choice.Project)
                    && (request.PathPrefix is null || owner.Locations(node, choice.Variant).Any(PathAllowed));
            return owner.Project(node) == choice.Project && NodeAllowed(node, choice.Variant);
        }

        public static string[] Terms(string query) => ExplorationSnapshot.Terms(query);

        private List<Match> Search()
        {
            using var metricsScope = PhaseMetrics.Measure("explore.search");
            var query = request.Query.Trim();
            var wholeIdentity = owner.occurrences.ContainsKey(query) || owner.nodes.ContainsKey(query);
            var normalized = query.Replace('\\', '/');
            var literalStarPath = query.Contains('*') && (owner.savedPaths.Contains(normalized) || PathTerm(normalized));
            string[] terms = wholeIdentity ? [query] : literalStarPath ? [normalized] : Terms(query);
            if (!wholeIdentity && !terms.Any(term => owner.occurrences.ContainsKey(term) || owner.nodes.ContainsKey(term) || IsSavedIdentity(term)))
            {
                var literal = new List<Match>();
                foreach (var node in owner.GetSearchIndex(timer.Token).Names.GetValueOrDefault(query) ?? [])
                {
                    Check();
                    var metadata = owner.GetSearchIndex(timer.Token).Search[node.Id];
                    // Types store qualified names; reuse prepared aliases so a same-named member
                    // cannot hide a short-name type candidate. Keep collisions ambiguous, not type-first.
                    var exactName = node.Name == query || metadata.Label == query
                        || node.Kind == HarnessNodeKind.Type && (metadata.SimpleName == query || metadata.BaseName == query);
                    if ((exactName || node.Signature == query) && NodeAllowed(node, variant))
                        literal.Add(new(node, MatchTier.ExactName, true, true, MatchedTerms: 1,
                            NameTerms: exactName ? 1u : 0u));
                }
                if (literal.Count > 0) { searchTerms = [query]; return literal; }
            }
            if (query.Contains('*') && !literalStarPath) return SearchWildcard(query);
            if (terms.Length > 32) throw new ArgumentException("Explore accepts at most thirty-two distinct terms.");
            searchTerms = terms;
            var occurrenceScopes = new HashSet<(string Project, string Variant)>();
            foreach (var term in terms)
            {
                Check();
                if (owner.occurrences.TryGetValue(term, out var occurrence))
                {
                    var scope = owner.saved.Graph.Variants.Single(v => v.Id == occurrence.VariantId);
                    if ((project is not null && scope.ProjectId != project) || (variant is not null && scope.Id != variant))
                    { Error("SYMBOL_OUTSIDE_SCOPE", "An explicitly requested identity is outside the supplied compilation scope."); return []; }
                    if (!NodeAllowed(owner.nodes[occurrence.LogicalSymbolId], occurrence.VariantId))
                    { Error("SYMBOL_OUTSIDE_SCOPE", "An explicitly requested identity is outside the supplied project, variant or path scope."); return []; }
                    occurrenceScopes.Add((scope.ProjectId, scope.Id));
                }
                else if (!owner.nodes.ContainsKey(term) && IsSavedIdentity(term))
                { Error("SYMBOL_NOT_FOUND", "An explicitly requested identity is not in the selected index."); return []; }
            }
            if (occurrenceScopes.Count > 1)
            {
                choices.AddRange(occurrenceScopes.OrderBy(s => s.Project, StringComparer.Ordinal).ThenBy(s => s.Variant, StringComparer.Ordinal));
                reasons.Add("SCOPE_AMBIGUOUS");
                return [];
            }
            if (occurrenceScopes.Count == 1)
            {
                var scope = occurrenceScopes.Single();
                project ??= scope.Project;
                variant = scope.Variant;
            }
            var found = new Dictionary<string, Match>(StringComparer.Ordinal);
            var pathTerms = terms.Where(PathTerm).ToHashSet(StringComparer.Ordinal);
            sourcePaths.UnionWith(pathTerms);
            for (var termIndex = 0; termIndex < terms.Length; termIndex++)
            {
                Check();
                var term = terms[termIndex];
                var bit = 1u << termIndex;
                var exactNode = owner.occurrences.TryGetValue(term, out var occurrence)
                    ? owner.nodes[occurrence.LogicalSymbolId] : owner.nodes.GetValueOrDefault(term);
                if (exactNode is not null)
                {
                    if (!NodeAllowed(exactNode, variant))
                    { Error("SYMBOL_OUTSIDE_SCOPE", "An explicitly requested identity is outside the supplied project, variant or path scope."); return []; }
                    AddMatch(found, exactNode, MatchTier.Identity, true, true, false, bit, false);
                    continue;
                }
                var hits = term.Length <= 128 && !term.Contains('*')
                    ? index.Search(term, 128, timer.Token).Select(h => h.NodeId).ToHashSet(StringComparer.Ordinal)
                    : new HashSet<string>(StringComparer.Ordinal);
                var components = ExplorationSnapshot.Components(term, timer.Token);
                var candidates = new HashSet<string>(hits, StringComparer.Ordinal);
                foreach (var node in owner.GetSearchIndex(timer.Token).Names.GetValueOrDefault(term) ?? []) { Check(); candidates.Add(node.Id); }
                foreach (var component in components)
                    foreach (var node in owner.GetSearchIndex(timer.Token).Words.GetValueOrDefault(component) ?? []) { Check(); candidates.Add(node.Id); }
                if (pathTerms.Contains(term))
                    foreach (var node in owner.GetSearchIndex(timer.Token).Paths.GetValueOrDefault(term) ?? []) { Check(); candidates.Add(node.Id); }
                foreach (var id in candidates)
                {
                    Check();
                    if (!owner.GetSearchIndex(timer.Token).Search.TryGetValue(id, out var metadata) || !Searchable(metadata.Node) || !NodeAllowed(metadata.Node, variant)) continue;
                    var node = metadata.Node;
                    var exact = term == node.Name || term == metadata.SimpleName || term == metadata.BaseName || term == metadata.Label || term == node.Signature;
                    var qualified = term.Contains('.') && term == metadata.Label || term == node.Signature;
                    var path = pathTerms.Contains(term) && owner.Locations(node, variant).Any(l =>
                        owner.files.TryGetValue(l.SourceId, out var file) && (file.RelativePath == term || Path.GetFileName(file.RelativePath) == term));
                    var name = metadata.Aliases.Any(alias => alias.Equals(term, StringComparison.OrdinalIgnoreCase))
                        || ContainsWords(metadata.NameWords, components);
                    var signature = ContainsWords(metadata.SignatureWords, components);
                    MatchTier? tier = exact ? MatchTier.ExactName : path ? MatchTier.ExactPath : name ? MatchTier.NameComponents
                        : signature ? MatchTier.SignatureComponents : hits.Contains(id) ? MatchTier.IndexHit : null;
                    if (tier is { } matched) AddMatch(found, node, matched, exact, qualified, path, bit, name);
                }
            }
            if (terms.All(term => owner.nodes.ContainsKey(term) || owner.occurrences.ContainsKey(term)))
                return found.Values.ToList();
            foreach (var metadata in owner.GetSearchIndex(timer.Token).Search.Values)
            {
                Check();
                if (!Searchable(metadata.Node)) continue;
                var allowed = false;
                for (var termIndex = 0; termIndex < terms.Length; termIndex++)
                {
                    var term = terms[termIndex];
                    if (owner.nodes.ContainsKey(term) || owner.occurrences.ContainsKey(term)
                        || !metadata.Label.Contains(term, StringComparison.OrdinalIgnoreCase)) continue;
                    if (!allowed && !NodeAllowed(metadata.Node, variant)) break;
                    allowed = true;
                    AddMatch(found, metadata.Node, MatchTier.Substring, false, false, false, 1u << termIndex, false);
                }
            }
            var matches = found.Values.ToList();
            var anchors = matches.Where(m => m.Exact && m.Node.Kind == HarnessNodeKind.Type).Select(m => m.Node.Id).ToHashSet(StringComparer.Ordinal);
            if (anchors.Count > 0)
                matches.RemoveAll(m => m.Node.Kind == HarnessNodeKind.Member && !m.Qualified && m.Node.ParentId is { } parent
                    && !anchors.Contains(parent) && matches.Any(other => other.Node.Kind == HarnessNodeKind.Member && other.Node.Name == m.Node.Name
                        && other.Node.ParentId is { } otherParent && anchors.Contains(otherParent)));
            if (matches.Any(m => m.Exact)) matches.RemoveAll(m => !m.Exact && !m.PathMatch && !CoversAllNameTerms(m));
            return matches;
        }

        private static bool Searchable(HarnessNode node) => node.Kind is HarnessNodeKind.Type or HarnessNodeKind.Member
            or HarnessNodeKind.Section or HarnessNodeKind.Document;

        private static bool PathTerm(string term) => term.Contains('/') || term.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)
            || term.EndsWith(".md", StringComparison.OrdinalIgnoreCase);

        private bool ContainsWords(IReadOnlyList<string> source, string[] term)
        {
            if (term.Length == 0) return false;
            for (var start = 0; start <= source.Count - term.Length; start++)
            {
                Check();
                var index = 0;
                while (index < term.Length && source[start + index].Equals(term[index], StringComparison.OrdinalIgnoreCase)) index++;
                if (index == term.Length) return true;
            }
            return false;
        }

        private static void AddMatch(Dictionary<string, Match> found, HarnessNode node, MatchTier tier, bool exact,
            bool qualified, bool path, uint term, bool name)
        {
            var previous = found.GetValueOrDefault(node.Id);
            found[node.Id] = new(node, previous is not null && previous.Tier.CompareTo(tier) < 0 ? previous.Tier : tier,
                exact || previous?.Exact == true, qualified || previous?.Qualified == true, path || previous?.PathMatch == true,
                term | (previous?.MatchedTerms ?? 0), (name ? term : 0) | (previous?.NameTerms ?? 0));
        }

        private List<Match> SearchWildcard(string query)
        {
            var prefix = query.EndsWith('*');
            var literal = prefix ? query[..^1] : query.StartsWith('*') ? query[1..] : "";
            var identifier = literal.StartsWith('@') ? literal[1..] : literal;
            if (query.Count(character => character == '*') != 1 || !IsIdentifier(identifier, minimumCharacters: 2)
                || IsSavedIdentity(identifier) || owner.nodes.ContainsKey(identifier) || owner.occurrences.ContainsKey(identifier))
                throw new ArgumentException("Explore name wildcards require one leading or trailing star and at least two identifier characters.");
            searchTerms = [identifier];
            var matches = new List<Match>();
            foreach (var metadata in owner.GetSearchIndex(timer.Token).Search.Values)
            {
                Check();
                if (!Searchable(metadata.Node) || !metadata.Aliases.Any(alias => prefix
                    ? alias.StartsWith(identifier, StringComparison.OrdinalIgnoreCase) : alias.EndsWith(identifier, StringComparison.OrdinalIgnoreCase))
                    || !NodeAllowed(metadata.Node, variant)) continue;
                matches.Add(new(metadata.Node, MatchTier.NameComponents, false, false, MatchedTerms: 1, NameTerms: 1));
            }
            return matches;
        }

        private bool CoversAllNameTerms(Match match)
        {
            // A complete ordinary-name phrase must not be hidden by an exact match to only one word.
            if (!(ordinaryNamePhrase ??= IsOrdinaryNamePhrase())) return false;
            var mask = searchTerms.Length == 32 ? uint.MaxValue : (1u << searchTerms.Length) - 1;
            return (match.NameTerms & mask) == mask;
        }

        private bool IsOrdinaryNamePhrase()
        {
            if (searchTerms.Length < 2 || searchTerms.Any(term => !IsIdentifier(term) || IsSavedIdentity(term)))
                return false;
            var query = request.Query;
            for (var index = 0; index < query.Length;)
            {
                var category = ExplorationSnapshot.CategoryAt(query, index, out var width);
                if (!ExplorationSnapshot.IsIdentifierCharacter(query[index], category) && !char.IsWhiteSpace(query[index]))
                    return false;
                index += width;
            }
            return true;
        }

        private static bool IsIdentifier(string text, int minimumCharacters = 1)
        {
            var count = 0;
            for (var index = 0; index < text.Length; count++)
            {
                var category = ExplorationSnapshot.CategoryAt(text, index, out var width);
                if (!ExplorationSnapshot.IsIdentifierCharacter(text[index], category)
                    || index == 0 && category == UnicodeCategory.DecimalDigitNumber) return false;
                index += width;
            }
            return count >= minimumCharacters;
        }

        private List<Match> OrderMatches(List<Match> matches)
        {
            // Ranking zero or one match needs no whole-snapshot lexical index.
            Check();
            if (matches.Count <= 1) return matches;
            var terms = searchTerms.Select(term => ExplorationSnapshot.Components(term, timer.Token)).ToArray();
            var ranked = new List<(Match Match, bool CompleteName, int Context, int Penalty, string Path, int Start)>();
            foreach (var match in matches)
            {
                Check();
                var metadata = owner.GetSearchIndex(timer.Token).Search[match.Node.Id];
                uint context = 0;
                for (var index = 0; index < terms.Length; index++)
                    if (ContainsWords(metadata.ContextWords, terms[index])) context |= 1u << index;
                var path = ""; var start = int.MaxValue; var known = false; var unknown = false; var deprioritized = true;
                if (variant is not null)
                    foreach (var location in owner.Locations(match.Node, variant))
                    {
                        Check();
                        if (!PathAllowed(location)) continue;
                        if (!owner.files.TryGetValue(location.SourceId, out var file)) { unknown = true; continue; }
                        known = true;
                        deprioritized &= DeprioritizedPath(file.RelativePath);
                        var position = location.RawSpan?.Start ?? int.MaxValue;
                        if (path.Length == 0 || StringComparer.Ordinal.Compare(file.RelativePath, path) < 0
                            || file.RelativePath == path && position < start) { path = file.RelativePath; start = position; }
                        var components = ExplorationSnapshot.Components(file.RelativePath, timer.Token);
                        for (var index = 0; index < terms.Length; index++)
                            if (ContainsWords(components, terms[index])) context |= 1u << index;
                    }
                ranked.Add((match, CoversAllNameTerms(match), BitOperations.PopCount(context),
                    !match.Exact && !match.PathMatch && known && !unknown && deprioritized ? 1 : 0, path, start));
            }
            try
            {
                ranked.Sort((left, right) =>
                {
                    Check();
                    var order = right.CompleteName.CompareTo(left.CompleteName);
                    if (order == 0) order = left.Match.Tier.CompareTo(right.Match.Tier);
                    if (order == 0) order = BitOperations.PopCount(right.Match.MatchedTerms).CompareTo(BitOperations.PopCount(left.Match.MatchedTerms));
                    if (order == 0) order = BitOperations.PopCount(right.Match.NameTerms).CompareTo(BitOperations.PopCount(left.Match.NameTerms));
                    if (order == 0) order = right.Context.CompareTo(left.Context);
                    if (order == 0) order = left.Penalty.CompareTo(right.Penalty);
                    if (order == 0) order = StringComparer.Ordinal.Compare(left.Path, right.Path);
                    if (order == 0) order = left.Start.CompareTo(right.Start);
                    if (order == 0) order = StringComparer.Ordinal.Compare(owner.GetSearchIndex(timer.Token).Search[left.Match.Node.Id].Label, owner.GetSearchIndex(timer.Token).Search[right.Match.Node.Id].Label);
                    return order != 0 ? order : StringComparer.Ordinal.Compare(left.Match.Node.Id, right.Match.Node.Id);
                });
            }
            catch (InvalidOperationException error) when (error.InnerException is OperationCanceledException)
            { throw new OperationCanceledException("Search ranking was cancelled.", error, timer.Token); }
            return ranked.Select(item => item.Match).ToList();
        }

        private static bool DeprioritizedPath(string path) => path.EndsWith(".g.cs", StringComparison.OrdinalIgnoreCase)
            || path.Split('/').Any(part => part.Equals("tests", StringComparison.OrdinalIgnoreCase)
                || part.Equals("samples", StringComparison.OrdinalIgnoreCase) || part.Equals("benchmarks", StringComparison.OrdinalIgnoreCase)
                || part.Equals("obj", StringComparison.OrdinalIgnoreCase));

        public static bool IsSavedIdentity(string value) => value.Length == 69
                && (value.StartsWith("hsym_", StringComparison.Ordinal) || value.StartsWith("hocc_", StringComparison.Ordinal)
                    || value.StartsWith("hdoc_", StringComparison.Ordinal) || value.StartsWith("hsec_", StringComparison.Ordinal))
                && !value.AsSpan(5).ContainsAnyExcept("0123456789abcdef")
            || value.Length == 68 && value.StartsWith("hpr_", StringComparison.Ordinal)
                && !value.AsSpan(4).ContainsAnyExcept("0123456789abcdef")
            || value.Length == 35 && value.StartsWith("hw_", StringComparison.Ordinal)
                && !value.AsSpan(3).ContainsAnyExcept("0123456789abcdef");

        private Selected? Select(HarnessNode node, string? selectedVariant, int priority, string reason,
            HarnessCertainty certainty, bool includeSource)
        {
            var occurrence = (owner.bySymbol.GetValueOrDefault(node.Id) ?? []).FirstOrDefault(o => o.VariantId == selectedVariant);
            var item = new Selected(node, occurrence, priority, reason, certainty, includeSource);
            if (selected.TryGetValue(item.Identity, out var previous))
                item = previous with { Priority = Math.Min(previous.Priority, priority), IncludeSource = previous.IncludeSource || includeSource,
                    Reason = !previous.IncludeSource && includeSource ? reason : previous.Reason };
            else if (selected.Count >= request.Budget!.MaxNodes)
            { reasons.Add("NODE_LIMIT"); return null; }
            selected[item.Identity] = item;
            return item;
        }

        public void Expand()
        {
            using var metricsScope = PhaseMetrics.Measure("explore.expand");
            var queue = new Queue<(Selected Item, int Depth, bool Reverse)>();
            foreach (var root in roots) queue.Enqueue((root, 0, true));
            foreach (var root in roots.Where(root => root.Node.Kind == HarnessNodeKind.Type))
            {
                var members = new SortedSet<HarnessNode>(Comparer<HarnessNode>.Create((left, right) => StringComparer.Ordinal.Compare(left.Id, right.Id)));
                foreach (var node in owner.members.GetValueOrDefault(root.Node.Id) ?? [])
                {
                    Check();
                    if (node.Kind != HarnessNodeKind.Member || node.ParentId != root.Node.Id || !NodeAllowed(node, variant)) continue;
                    members.Add(node);
                    if (members.Count > request.Budget!.MaxNodes + 1) members.Remove(members.Max!);
                }
                foreach (var member in members)
                {
                    Check();
                    var item = Select(member, variant, 1, "declared member", HarnessCertainty.Resolved, false);
                    if (item is null) break;
                    if (!roots.Any(existing => existing.Identity == item.Identity)) queue.Enqueue((item, 0, true));
                }
            }
            var visited = new HashSet<string>(StringComparer.Ordinal);
            var edgeIds = new HashSet<string>(StringComparer.Ordinal);
            while (queue.TryDequeue(out var current))
            {
                Check();
                if (!visited.Add(current.Item.Identity)) continue;
                if (visited.Count > request.Budget!.MaxNodes) { reasons.Add("NODE_LIMIT"); break; }
                if (current.Depth >= request.Budget.MaxDepth)
                {
                    if ((owner.outgoing.GetValueOrDefault(current.Item.Node.Id) ?? []).Count > 0) reasons.Add("DEPTH_LIMIT");
                    continue;
                }
                var steps = (owner.outgoing.GetValueOrDefault(current.Item.Node.Id) ?? []).Select(e => (Edge: e, Reverse: false));
                if (current.Reverse) steps = steps.Concat((owner.incoming.GetValueOrDefault(current.Item.Node.Id) ?? []).Select(e => (Edge: e, Reverse: true)));
                foreach (var step in steps.OrderByDescending(s => !s.Reverse && BodyEdge(s.Edge.Kind))
                    .ThenBy(s => s.Edge.Id, StringComparer.Ordinal).ThenBy(s => s.Reverse))
                {
                    Check();
                    var edge = step.Edge;
                    if (edge.VariantId is not null && variant is not null && edge.VariantId != variant) continue;
                    var here = step.Reverse ? edge.TargetOccurrenceId : edge.SourceOccurrenceId;
                    if (current.Item.Occurrence is { } occurrence && here is not null && occurrence.Id != here) continue;
                    var firstVisit = !edgeIds.Contains(edge.Id);
                    if (firstVisit && relations.Count >= request.Budget.MaxEdges) { reasons.Add("EDGE_LIMIT"); continue; }
                    var other = owner.nodes[step.Reverse ? edge.SourceNodeId : edge.TargetNodeId];
                    var otherOccurrenceId = step.Reverse ? edge.SourceOccurrenceId : edge.TargetOccurrenceId;
                    var otherOccurrence = otherOccurrenceId is null ? null : owner.occurrences[otherOccurrenceId];
                    var outside = !NodeAllowed(other, variant) || otherOccurrence is not null && otherOccurrence.VariantId != variant;
                    var next = new Selected(other, otherOccurrence, current.Depth + 1, "via " + edge.Kind, edge.Certainty, false);
                    var savedHere = current.Item with { Occurrence = here is null ? null : owner.occurrences[here] };
                    if (firstVisit)
                    {
                        edgeIds.Add(edge.Id);
                        relations.Add(new(edge, step.Reverse ? next : savedHere, step.Reverse ? savedHere : next, outside));
                    }
                    if (outside) continue;
                    if (IsDocument(other))
                    {
                        var section = DocumentSection(other);
                        if (NodeAllowed(section, variant)) Select(section, null, 1, edge.Kind + " " + edge.Certainty, edge.Certainty, true);
                        continue;
                    }
                    if (step.Reverse || !BodyEdge(edge.Kind) || edge.Certainty != HarnessCertainty.Resolved || otherOccurrence is null || variant is null
                        || here is null || current.Item.Occurrence is null) continue;
                    bodySelections.Add(other.Id);
                    var expansion = Select(other, variant, current.Depth + 1, "via " + edge.Kind, edge.Certainty, true);
                    if (expansion is not null) queue.Enqueue((expansion, current.Depth + 1, false));
                }
            }
        }

        public bool ResolvePathEndpoints()
        {
            Check();
            if (!owner.occurrences.TryGetValue(request.Query.Trim(), out var source)
                || !owner.occurrences.TryGetValue(request.PathTo!.Trim(), out var target))
            { Error("SYMBOL_NOT_FOUND", "A requested path occurrence is not in the selected snapshot."); return false; }
            if (!PathOccurrenceAllowed(source) || !PathOccurrenceAllowed(target))
            { Error("SYMBOL_OUTSIDE_SCOPE", "Path endpoints must share the selected project, variant and path scope."); return false; }
            pathSource = source; pathTarget = target;
            return true;
        }

        private bool PathOccurrenceAllowed(HarnessSymbolOccurrence occurrence)
        {
            if (occurrence.VariantId != variant || owner.Project(owner.nodes[occurrence.LogicalSymbolId]) != project) return false;
            if (request.PathPrefix is null) return true;
            foreach (var location in occurrence.Declarations ?? (occurrence.Location is { } primary ? [primary] : []))
            {
                Check();
                if (PathAllowed(location)) return true;
            }
            return false;
        }

        private string? PathCollectionCutoff()
            => owner.saved.Graph.Coverage != HarnessCoverage.CompleteWithinScope ? "coverage"
                : reasons.Contains("NODE_LIMIT") ? "NODE_LIMIT" : reasons.Contains("EDGE_LIMIT") ? "EDGE_LIMIT"
                : reasons.Contains("DEPTH_LIMIT") ? "DEPTH_LIMIT" : reasons.Contains("SEARCH_CANDIDATE_LIMIT") ? "SEARCH_CANDIDATE_LIMIT" : null;

        public void PrepareRetainedPath()
        {
            Check();
            var source = pathSource!; var target = pathTarget!;
            var cutoff = PathCollectionCutoff();
            retainedPath = new("incomplete", "search-not-complete", [], true);
            if (source.Id == target.Id)
            { retainedPath = new("found", cutoff is null ? "retained-witness" : "retained-witness/" + cutoff, [], cutoff is not null); return; }
            var outgoing = new Dictionary<string, List<HarnessEdge>>(StringComparer.Ordinal);
            foreach (var relation in relations.OrderBy(relation => relation.Edge.Id, StringComparer.Ordinal))
            {
                Check();
                var edge = relation.Edge;
                if (edge.Kind is not ("calls" or "constructs") || edge.Certainty != HarnessCertainty.Resolved || relation.OutsideScope
                    || relation.From.Occurrence is not { } from || relation.To.Occurrence is not { } to
                    || edge.SourceOccurrenceId != from.Id || edge.TargetOccurrenceId != to.Id
                    || !PathOccurrenceAllowed(from) || !PathOccurrenceAllowed(to)
                    || request.PathPrefix is not null && (edge.Evidence is null || !PathAllowed(edge.Evidence))) continue;
                if (!outgoing.TryGetValue(from.Id, out var steps)) outgoing.Add(from.Id, steps = []);
                steps.Add(edge);
            }
            var visited = new HashSet<string>(StringComparer.Ordinal) { source.Id };
            var previous = new Dictionary<string, (string From, HarnessEdge Edge)>(StringComparer.Ordinal);
            var queue = new Queue<(string Id, int Depth)>();
            queue.Enqueue((source.Id, 0));
            var inspected = 0;
            while (queue.TryDequeue(out var current))
            {
                Check();
                if (!outgoing.TryGetValue(current.Id, out var steps)) continue;
                if (current.Depth >= request.Budget!.MaxDepth)
                {
                    if (steps.Any(edge => !visited.Contains(edge.TargetOccurrenceId!)))
                    { retainedPath = new("incomplete", "depth-budget", [], true); return; }
                    continue;
                }
                foreach (var edge in steps)
                {
                    Check();
                    if (++inspected > request.Budget.MaxEdges)
                    { retainedPath = new("incomplete", "edge-budget", [], true); return; }
                    var next = edge.TargetOccurrenceId!;
                    if (visited.Contains(next)) continue;
                    if (visited.Count >= request.Budget.MaxNodes)
                    { retainedPath = new("incomplete", "node-budget", [], true); return; }
                    visited.Add(next); previous.Add(next, (current.Id, edge));
                    if (next == target.Id)
                    {
                        var hops = new List<HarnessEdge>();
                        for (var cursor = next; cursor != source.Id; cursor = previous[cursor].From)
                        { Check(); hops.Add(previous[cursor].Edge); }
                        hops.Reverse();
                        retainedPath = new("found", cutoff is null ? "retained-witness" : "retained-witness/" + cutoff, hops.ToArray(), cutoff is not null);
                        return;
                    }
                    queue.Enqueue((next, current.Depth + 1));
                }
            }
            retainedPath = cutoff is null ? new("no-witness", "retained-eligible-exhausted", [], false)
                : new("incomplete", cutoff, [], true);
        }

        private static bool BodyEdge(string kind) => kind is "calls" or "constructs" or "reads" or "writes" or "references_member";

        private static string RegistrationRoleNote(string kind)
            => kind is "registers_scoped_service" or "registers_scoped_implementation"
                ? " declared role only; counterpart may be omitted; no runtime resolution" : "";

        private static string ExtensionBindingNote(HarnessExtensionBinding? binding)
            => binding is null ? "" : (binding.State == HarnessExtensionBindingState.Saved
                ? $" extension-binding=Saved receiver-type={JsonSerializer.Serialize(binding.ReceiverTypeDisplay)} constructed-method={JsonSerializer.Serialize(binding.ConstructedMethodDisplay)}"
                : $" extension-binding=Omitted reason={binding.OmissionReason}")
                + "; compile-time labels only; not runtime dispatch or type identities";

        private static string HttpGetDeclarationNote(HarnessHttpGetDeclaration? declaration, string source)
            => declaration is null ? "" : (declaration.State == HarnessHttpGetDeclarationState.Saved
                ? FormattableString.Invariant($" declared-http-get=Saved template={JsonSerializer.Serialize(declaration.Template)} literal={source} literalSpan={declaration.TemplateSpan!.Value.Start}:{declaration.TemplateSpan!.Value.Length}")
                : $" declared-http-get=Omitted reason={declaration.OmissionReason}")
                + "; declaration fragment only; controller prefixes/tokens/conventions/effective routes not evaluated";

        public void PrepareAgentSummary()
        {
            var typeRoots = roots.Where(root => root.Node.Kind == HarnessNodeKind.Type && root.Reason == "requested")
                .ToDictionary(root => root.Node.Id, StringComparer.Ordinal);
            var memberRoots = roots.Where(root => root.Node.Kind == HarnessNodeKind.Member && root.Reason == "requested"
                    && root.Occurrence is not null)
                .ToDictionary(root => root.Occurrence!.Id, StringComparer.Ordinal);
            var members = new Dictionary<string, List<Selected>>(StringComparer.Ordinal);
            foreach (var item in selected.Values)
            {
                Check();
                if (item.Node.Kind != HarnessNodeKind.Member || item.Node.ParentId is not { } parent || !typeRoots.ContainsKey(parent)) continue;
                if (!members.TryGetValue(parent, out var group)) members.Add(parent, group = []);
                group.Add(item);
            }
            var callers = new Dictionary<string, List<Relation>>(StringComparer.Ordinal);
            var kinds = new HashSet<string>(StringComparer.Ordinal);
            var resolved = 0; var candidate = 0; var unresolved = 0;
            foreach (var relation in relations)
            {
                Check();
                var edge = relation.Edge;
                kinds.Add(edge.Kind);
                if (edge.Certainty == HarnessCertainty.Resolved) resolved++;
                else if (edge.Certainty == HarnessCertainty.Candidate) candidate++;
                else unresolved++;
                if (edge.Kind is not ("calls" or "constructs") || edge.Certainty != HarnessCertainty.Resolved || relation.OutsideScope
                    || relation.From.Occurrence is not { } source || relation.To.Occurrence is not { } target
                    || !memberRoots.TryGetValue(target.Id, out var root) || root.Node.Id != edge.TargetNodeId
                    || edge.SourceOccurrenceId != source.Id || edge.TargetOccurrenceId != target.Id
                    || source.VariantId != variant || target.VariantId != variant || IsDocument(relation.From.Node)
                    || request.PathPrefix is not null && (edge.Evidence is null || !PathAllowed(edge.Evidence))
                    || !NodeAllowed(relation.From.Node, variant) || !NodeAllowed(relation.To.Node, variant)) continue;
                if (!callers.TryGetValue(root.Identity, out var group)) callers.Add(root.Identity, group = []);
                group.Add(relation);
            }
            var rowCount = roots.Count;
            foreach (var root in roots)
            {
                Check();
                rowCount += members.GetValueOrDefault(root.Node.Id)?.Count ?? 0;
            }
            var rows = new AgentDetail[rowCount];
            var nextRow = 0;
            foreach (var root in roots.OrderBy(root => root.Priority).ThenBy(root => root.Identity, StringComparer.Ordinal))
            {
                Check();
                var children = members.GetValueOrDefault(root.Node.Id);
                CallerCounts? counts = null;
                if (root.Node.Kind == HarnessNodeKind.Member && root.Reason == "requested" && root.Occurrence is not null)
                    counts = callers.TryGetValue(root.Identity, out var incoming)
                        ? new(incoming.Select(relation => relation.From.Node.Id).Distinct(StringComparer.Ordinal).Count(),
                            incoming.Select(relation => relation.From.Occurrence!.Id).Distinct(StringComparer.Ordinal).Count(), incoming.Count)
                        : default(CallerCounts);
                rows[nextRow++] = new AgentDetail.Aggregate(root, typeRoots.ContainsKey(root.Node.Id) ? children?.Count ?? 0 : null, counts);
                if (children is null) continue;
                foreach (var member in children.OrderBy(member => member.Node.Signature, StringComparer.Ordinal)
                    .ThenBy(member => member.Identity, StringComparer.Ordinal))
                {
                    Check();
                    rows[nextRow++] = new AgentDetail.Member(root, member, AgentMemberLocation(member));
                }
            }
            agentSummary = new(rows, roots.Count, selected.Count, relations.Count, kinds.Count, resolved, candidate, unresolved);
        }

        private HarnessLocation? AgentMemberLocation(Selected member)
        {
            if (member.Occurrence is not { } occurrence)
                return member.Node.Location is { } saved && PathAllowed(saved) ? saved : null;
            if (occurrence.Location is { } primary && PathAllowed(primary)) return primary;
            if (occurrence.Declarations is not { } declarations) return null;
            for (var index = 0; index < Math.Min(declarations.Count, request.Budget!.MaxNodes); index++)
            {
                Check();
                if (PathAllowed(declarations[index])) return declarations[index];
            }
            return null;
        }

        private int SourcePriority(Selected item, HarnessLocation location)
        {
            if (sourceMatches.TryGetValue(item.Node.Id, out var match))
            {
                var anchored = match.PathMatch && owner.files.TryGetValue(location.SourceId, out var file)
                    && (sourcePaths.Contains(file.RelativePath) || sourcePaths.Contains(Path.GetFileName(file.RelativePath)));
                if (match.Exact) return match.PathMatch && !anchored ? 2 : 0;
                if (anchored) return 1;
                // Search-selected member roots precede graph-related bodies even when the name is lexical.
                // Keep explicit overview/evidence admission unchanged, including ambiguous root sets.
                if (responseMode is null or ExploreResponseMode.Detail
                    && item.Node.Kind == HarnessNodeKind.Member
                    && roots.Any(root => root.Identity == item.Identity)) return 2;
            }
            return bodySelections.Contains(item.Node.Id) || !sourceMatches.ContainsKey(item.Node.Id) ? 3 : 4;
        }

        public void ReadUnits()
        {
            using var metricsScope = PhaseMetrics.Measure("explore.source");
            PrepareUnits();
            ReadRequested();
            ReadRelated();
        }

        private void PrepareUnits()
        {
            foreach (var item in selected.Values.Where(s => s.IncludeSource))
            {
                Check();
                var locations = item.Occurrence?.Declarations ?? (item.Occurrence?.Location is { } occurrenceLocation ? [occurrenceLocation]
                    : item.Node.Location is { } nodeLocation ? new[] { nodeLocation } : []);
                if (locations.Count == 0)
                    reasons.Add("DECLARATION_UNAVAILABLE");
                foreach (var location in locations.Distinct().Where(PathAllowed))
                {
                    Check();
                    pending.Add(new(item, location, "budget", SourcePriority: SourcePriority(item, location)));
                }
            }
            pending.Sort((left, right) =>
            {
                var order = left.SourcePriority.CompareTo(right.SourcePriority);
                if (order == 0)
                    order = left.Selection.Priority.CompareTo(right.Selection.Priority);
                if (order == 0)
                    order = StringComparer.Ordinal.Compare(owner.Label(left.Selection.Node), owner.Label(right.Selection.Node));
                if (order == 0)
                    order = StringComparer.Ordinal.Compare(left.Selection.Identity, right.Selection.Identity);
                if (order == 0)
                    order = StringComparer.Ordinal.Compare(left.Location.SourceId, right.Location.SourceId);
                if (order == 0)
                    order = Nullable.Compare(left.Location.RawSpan?.Start, right.Location.RawSpan?.Start);
                return order != 0 ? order : Nullable.Compare(left.Location.RawSpan?.Length, right.Location.RawSpan?.Length);
            });
            allCandidates.AddRange(pending);
            if (responseMode == ExploreResponseMode.Overview)
            {
                DeferSource(_ => true);
                return;
            }
            if (responseMode == ExploreResponseMode.Evidence)
                DeferSource(candidate => !roots.Any(root => root.Identity == candidate.Selection.Identity));
            if (!trusted || workspace is null)
            {
                reasons.Add(trusted ? "SOURCE_OWNER_UNAVAILABLE" : "WORKSPACE_UNTRUSTED");
                for (var i = 0; i < pending.Count; i++)
                    pending[i] = pending[i] with { Reason = "source access unavailable" };
                return;
            }
        }

        private void DeferSource(Func<Pending, bool> predicate)
        {
            var deferred = false;
            for (var i = 0; i < pending.Count; i++)
                if (pending[i].Reason == "budget" && predicate(pending[i]))
                {
                    pending[i] = pending[i] with { Reason = "response-mode:" + ModeName(responseMode!.Value) };
                    deferred = true;
                }
            if (deferred) reasons.Add("SOURCE_DEFERRED_BY_MODE");
        }

        private static string ModeName(ExploreResponseMode mode) => mode.ToString().ToLowerInvariant();

        private readonly HashSet<string> failedFiles = new(StringComparer.Ordinal);

        private void ReadRequested((int Chars, int Bytes)? globalCeiling = null)
        {
            if (!trusted || workspace is null)
                return;
            if (responseMode == ExploreResponseMode.Overview) return;
            var requested = allCandidates.Where(candidate => responseMode == ExploreResponseMode.Evidence
                ? roots.Any(root => root.Identity == candidate.Selection.Identity)
                : candidate.SourcePriority <= 2).ToArray();
            var groups = requested.GroupBy(candidate => candidate.Location.SourceId, StringComparer.Ordinal)
                .OrderBy(group => group.Min(candidate => candidate.SourcePriority))
                .ThenBy(group => group.Key, StringComparer.Ordinal).ToArray();
            if (groups.Length > 0)
            {
                var baseline = Size(Render(Units, pending, 0, 0));
                var shareChars = Math.Max(0, request.Budget!.MaxChars - baseline.Chars) / groups.Length;
                var shareBytes = Math.Max(0, request.Budget.MaxBytes - baseline.Bytes) / groups.Length;
                for (var groupIndex = 0; groupIndex < groups.Length; groupIndex++)
                {
                    Check();
                    var used = groupIndex == 0 ? baseline : Size(Render(Units, pending, 0, 0));
                    var ceiling = (Chars: Math.Min(request.Budget.MaxChars, used.Chars + shareChars),
                        Bytes: Math.Min(request.Budget.MaxBytes, used.Bytes + shareBytes));
                    if (globalCeiling is { } global)
                        ceiling = (Math.Min(ceiling.Chars, global.Chars), Math.Min(ceiling.Bytes, global.Bytes));
                    foreach (var candidate in groups[groupIndex])
                        ReadCandidate(candidate, failedFiles, ceiling);
                }
                // Release unused reservations only after every requested file has had its turn.
                if (globalCeiling is null)
                    foreach (var candidate in requested)
                        ReadCandidate(candidate, failedFiles);
            }
            if (globalCeiling is null && responseMode == ExploreResponseMode.Evidence)
                ReadRequestedTypeMemberFallback();
            if (globalCeiling is null && responseMode is null or ExploreResponseMode.Detail)
                CoalesceOwners(failedFiles, requestedOnly: true);
        }

        private void ReadRelated()
        {
            if (responseMode is ExploreResponseMode.Overview or ExploreResponseMode.Evidence) return;
            if (!trusted || workspace is null)
                return;
            PrepareMemberFallback();
            foreach (var candidate in allCandidates.Where(candidate => candidate.SourcePriority > 2))
                ReadCandidate(candidate, failedFiles);
            CoalesceOwners(failedFiles);
            if (pending.Count != 0)
                reasons.Add("OMITTED_UNITS");
        }

        private void ReadCandidate(Pending original, HashSet<string> failedFiles, (int Chars, int Bytes)? ceiling = null)
        {
            Check();
            if (Errors.Count != 0 || failedFiles.Contains(original.Location.SourceId)) return;
            var candidate = pending.FirstOrDefault(item => item.Selection.Identity == original.Selection.Identity
                && item.Location == original.Location && item.Reason == "budget");
            if (candidate is null) return;
            var location = candidate.Location;
            if (location.RawSpan is not { Length: > 0 } span || !owner.files.TryGetValue(location.SourceId, out var file))
            { Replace(candidate, candidate with { Reason = "source range unavailable" }); reasons.Add("SOURCE_RANGE_UNAVAILABLE"); return; }
            if (span.Length > request.Budget!.MaxChars || span.Length > request.Budget.MaxBytes)
            { Replace(candidate, candidate with { RequiredChars = span.Length, RequiredBytes = span.Length }); return; }
            try
            {
                var unit = ReadUnit(file, location, span, [candidate.Selection.Node.Id],
                    IsDocument(candidate.Selection.Node) ? "markdown saved-range" : "saved-declaration");
                var proposed = Merge([.. Units, unit]);
                var remaining = pending.Where(item => item != candidate).ToArray();
                if (AdmitSource(proposed, remaining, out var wire, ceiling))
                { Units.Clear(); Units.AddRange(proposed); pending.Remove(candidate); }
                else Replace(candidate, candidate with { RequiredChars = wire.Chars, RequiredBytes = wire.Bytes });
            }
            catch (DecoderFallbackException) { Failed("INVALID_SOURCE_ENCODING", candidate, failedFiles); }
            catch (QuerySourceException error) { Failed(error.Code, candidate, failedFiles); }
        }

        /// <summary>
        /// The bytes behind one input: the verified file on disk for physical inputs,
        /// the verified stored body for generated inputs. A virtual generated path is
        /// never resolved against the filesystem.
        /// </summary>
        private byte[] ReadSource(IndexFile file)
            => QueryWorkspace.IsStored(file)
                ? workspace!.ReadStored(file, storedBodies.TryGetValue(file.SourceId, out var body)
                    ? body : throw new QuerySourceException("SOURCE_CHANGED_SINCE_SNAPSHOT", file.RelativePath), timer.Token)
                : workspace!.Read(file, timer.Token);

        private ExploreUnit ReadUnit(IndexFile file, HarnessLocation location, HarnessRawSpan span,
            IReadOnlyList<string> symbols, string role)
        {
            if (cachedSourceId != file.SourceId)
            {
                cachedSourceText = null; cachedSourceId = null;
                cachedSourceText = SourceTextEncoding.Decode(ReadSource(file));
                cachedSourceId = file.SourceId;
            }
            var text = cachedSourceText!;
            if (location.ContentHash != file.ContentHash || span.End > text.Length
                || span.Start < text.Length && char.IsLowSurrogate(text[span.Start])
                || span.End > 0 && char.IsHighSurrogate(text[span.End - 1]))
                throw new QuerySourceException("SOURCE_CHANGED_SINCE_SNAPSHOT", file.RelativePath);
            return new(file.SourceId, file.RelativePath, file.ContentHash, span,
                text.Substring(span.Start, span.Length), 1 + text.AsSpan(0, span.Start).Count('\n'), symbols, role)
                { ProjectId = project, VariantId = variant };
        }

        private void CoalesceOwners(HashSet<string> failedFiles, bool requestedOnly = false)
        {
            var owners = roots.Select(root => root.Node.Kind == HarnessNodeKind.Type ? root.Node.Id : root.Node.ParentId)
                .OfType<string>().Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal);
            foreach (var id in owners)
            {
                Check();
                if (Errors.Count != 0) break;
                if (!owner.nodes.TryGetValue(id, out var node) || node.Kind != HarnessNodeKind.Type || !NodeAllowed(node, variant)) continue;
                var occurrence = (owner.bySymbol.GetValueOrDefault(node.Id) ?? []).FirstOrDefault(item => item.VariantId == variant);
                foreach (var location in (occurrence?.Declarations ?? []).Where(PathAllowed).Distinct())
                {
                    Check();
                    if (Errors.Count != 0) break;
                    if (location.RawSpan is not { Length: > 0 and <= 8192 } span
                        || span.Length > request.Budget!.MaxChars || span.Length > request.Budget.MaxBytes
                        || !owner.files.TryGetValue(location.SourceId, out var file) || failedFiles.Contains(file.SourceId)) continue;
                    if (requestedOnly && !allCandidates.Any(item => item.SourcePriority <= 2
                        && (item.Selection.Node.Id == node.Id || item.Selection.Node.ParentId == node.Id)
                        && item.Location.SourceId == file.SourceId && item.Location.ContentHash == location.ContentHash
                        && item.Location.RawSpan is { } requestedSpan && requestedSpan.Start >= span.Start && requestedSpan.End <= span.End)) continue;
                    var contained = Units.Where(unit => unit.SourceId == file.SourceId && unit.ContentHash == location.ContentHash
                        && unit.Span.Start >= span.Start && unit.Span.End <= span.End).ToArray();
                    var coveredPending = pending.Where(item => item.Reason == "budget" && item.Location.SourceId == file.SourceId
                        && item.Location.ContentHash == file.ContentHash && item.Location.RawSpan is { Length: > 0 } part
                        && part.Start >= span.Start && part.End <= span.End).ToHashSet();
                    var whole = coveredPending.Where(item => item.Location.RawSpan == span).ToArray();
                    var explicitWhole = whole.Any(item => item.SourcePriority <= 2);
                    var proper = contained.Where(unit => unit.Span != span).ToArray();
                    var memberPending = coveredPending.Where(item => item.Location.RawSpan != span).ToArray();
                    if (!explicitWhole && proper.Select(unit => unit.Span).Concat(memberPending.Select(item => item.Location.RawSpan!.Value))
                        .Distinct().Take(2).Count() < 2) continue;
                    var candidate = new Pending(new(node, occurrence, 0, "owner context", HarnessCertainty.Resolved, false), location, "budget");
                    try
                    {
                        List<ExploreUnit> fragments = [with(capacity: proper.Length + memberPending.Length), ..proper];
                        foreach (var item in memberPending.OrderBy(item => item.Selection.Identity, StringComparer.Ordinal))
                        {
                            Check();
                            fragments.Add(ReadUnit(file, item.Location, item.Location.RawSpan!.Value, [item.Selection.Node.Id], "saved-declaration"));
                        }
                        fragments = Merge(fragments);
                        if (!explicitWhole && fragments.Sum(item => (long)item.Span.Length) * 4 < span.Length * 3) continue;
                        var symbols = contained.SelectMany(item => item.SymbolIds)
                            .Concat(coveredPending.Select(item => item.Selection.Node.Id)).Distinct(StringComparer.Ordinal).ToArray();
                        var unit = ReadUnit(file, location, span, symbols, explicitWhole ? "saved-declaration" : "saved-owner-declaration");
                        var proposed = Merge([.. Units.Where(item => !contained.Contains(item)), unit]);
                        var remaining = pending.Where(item => !coveredPending.Contains(item)).ToArray();
                        if (!AdmitSource(proposed, remaining, out _)) continue;
                        Units.Clear(); Units.AddRange(proposed);
                        pending.Clear(); pending.AddRange(remaining);
                    }
                    catch (DecoderFallbackException) { Failed("INVALID_SOURCE_ENCODING", candidate, failedFiles); }
                    catch (QuerySourceException error) { Failed(error.Code, candidate, failedFiles); }
                }
            }
        }

        private bool AdmitSource(IReadOnlyList<ExploreUnit> units, IReadOnlyList<Pending> omitted, out (int Chars, int Bytes) wire,
            (int Chars, int Bytes)? ceiling = null)
        {
            var relationCount = Math.Min(relationDisplayLimit, relations.Count);
            var detailCount = omissionDisplayLimit;
            while (true)
            {
                Check();
                wire = Size(Render(units, omitted, relationCount, detailCount), units.Count);
                if (wire.Chars <= (ceiling?.Chars ?? request.Budget!.MaxChars)
                    && wire.Bytes <= (ceiling?.Bytes ?? request.Budget!.MaxBytes))
                {
                    relationDisplayLimit = relationCount;
                    omissionDisplayLimit = detailCount;
                    return true;
                }
                if (relationCount > 0) relationCount--;
                else if (detailCount > 0) detailCount--;
                else return false;
            }
        }

        private void Replace(Pending old, Pending replacement) { var i = pending.IndexOf(old); if (i >= 0) pending[i] = replacement; }
        private void Failed(string code, Pending candidate, HashSet<string> failedFiles)
        {
            failedFiles.Add(candidate.Location.SourceId);
            pending.RemoveAll(p => p.Location.SourceId == candidate.Location.SourceId);
            pending.AddRange(allCandidates.Where(p => p.Location.SourceId == candidate.Location.SourceId).Select(p => p with { Reason = code }));
            Units.RemoveAll(u => u.SourceId == candidate.Location.SourceId);
            reasons.Add(code);
            freshness = new("dirty", DateTimeOffset.UtcNow,
                freshness.DirtyPaths.Append(owner.files[candidate.Location.SourceId].RelativePath).Distinct(StringComparer.Ordinal).ToArray(),
                ["only requested source units checked; complete semantic freshness remains unverified"]);
            if (request.Freshness == QueryFreshnessPolicy.RequireFresh)
                Error(code, "Source changed or is unavailable; update and reopen the reader.", owner.files[candidate.Location.SourceId].RelativePath);
        }

        private static List<ExploreUnit> Merge(IEnumerable<ExploreUnit> units)
        {
            var result = new List<ExploreUnit>();
            foreach (var group in units.GroupBy(u => u.SourceId, StringComparer.Ordinal).OrderBy(g => g.Key, StringComparer.Ordinal))
                foreach (var unit in group.OrderBy(u => u.Span.Start).ThenBy(u => u.Span.End))
                {
                    if (result.LastOrDefault() is { } prior && prior.SourceId == unit.SourceId && unit.Span.Start <= prior.Span.End)
                    {
                        var tail = unit.Span.End > prior.Span.End ? unit.Text[(prior.Span.End - unit.Span.Start)..] : "";
                        result[^1] = prior with { Span = new(prior.Span.Start, Math.Max(prior.Span.End, unit.Span.End) - prior.Span.Start),
                            Text = prior.Text + tail, SymbolIds = prior.SymbolIds.Concat(unit.SymbolIds).Distinct(StringComparer.Ordinal).ToArray(),
                            Role = prior.Role == unit.Role ? prior.Role : "saved-range" };
                    }
                    else result.Add(unit);
                }
            return result;
        }

        public ExploreReply Finish()
        {
            using var metricsScope = PhaseMetrics.Measure("explore.render");
            try { Check(); }
            catch (OperationCanceledException) { return RequestFailure(DeadlineFailureCode()); }
            if (discoveryGroups is not null)
                return FinishDiscovery();
            var relationCount = Math.Min(relationDisplayLimit, relations.Count);
            var detailCount = omissionDisplayLimit;
            showCandidateLocations = request.Format == ExploreFormat.Agent && responseMode != ExploreResponseMode.Overview && symbolChoices.Count > 0;
            while (true)
            {
                try { Check(); }
                catch (OperationCanceledException) { return RequestFailure(DeadlineFailureCode()); }
                if (pending.Count > 0) reasons.Add("OMITTED_UNITS");
                var text = Render(Units, pending, relationCount, detailCount);
                var wire = Size(text);
                if (wire.Chars <= request.Budget!.MaxChars && wire.Bytes <= request.Budget.MaxBytes)
                    return new(text, Errors.ToArray(), Units.ToArray(), reasons.Order(StringComparer.Ordinal).ToArray(), wire.Chars, wire.Bytes)
                        { Outcome = Outcome(Units, pending) };
                if (showCandidateLocations) { showCandidateLocations = false; continue; }
                reasons.Add("OUTPUT_LIMIT");
                if (relationCount > 0) { relationCount--; continue; }
                if (detailCount > 0) { detailCount--; continue; }
                if (Units.Count > 0)
                {
                    var removed = Units.OrderByDescending(unit => allCandidates.Where(candidate => unit.SourceId == candidate.Location.SourceId
                            && unit.SymbolIds.Contains(candidate.Selection.Node.Id) && candidate.Location.RawSpan is { } span
                            && span.Start >= unit.Span.Start && span.End <= unit.Span.End)
                        .Select(candidate => candidate.SourcePriority).DefaultIfEmpty(4).Min())
                        .ThenByDescending(u => u.SourceId, StringComparer.Ordinal).ThenByDescending(u => u.Span.Start).First();
                    Units.Remove(removed);
                    foreach (var candidate in allCandidates.Where(p => p.Location.SourceId == removed.SourceId
                        && p.Location.RawSpan is { } span && span.Start >= removed.Span.Start && span.End <= removed.Span.End))
                        if (!pending.Any(p => p.Selection.Identity == candidate.Selection.Identity && p.Location == candidate.Location))
                            pending.Add(candidate with { Reason = "budget", RequiredChars = wire.Chars, RequiredBytes = wire.Bytes });
                    continue;
                }
                Error("OUTPUT_BUDGET_TOO_SMALL", "Increase the response budget.");
                const string minimal = "SharpDeps explore outcome=failed\nError OUTPUT_BUDGET_TOO_SMALL: increase maxChars/maxBytes. No source returned.\n";
                var size = Size(minimal);
                return new(minimal, Errors.ToArray(), [], reasons.Order(StringComparer.Ordinal).ToArray(), size.Chars, size.Bytes) { Outcome = "failed" };
            }
        }

        private string DeadlineFailureCode() => originalToken.IsCancellationRequested ? "CANCELLED"
            : Errors.FirstOrDefault()?.Code ?? execution.Code;

        private (int Chars, int Bytes) Size(string text, int? returnedRanges = null)
        {
            if (measureDiscovery is not null)
                return measureDiscovery(text, returnedRanges ?? Units.Count);
            // This bounds one text-content result with conservative escaping, not a client-controlled JSON-RPC ID.
            var wire = JsonSerializer.Serialize(new { content = new[] { new { type = "text", text } }, isError = Errors.Count != 0 });
            return (wire.Length, Encoding.UTF8.GetByteCount(wire));
        }

        private string Render(IReadOnlyList<ExploreUnit> units, IReadOnlyList<Pending> omitted, int relationCount, int detailCount)
            => request.Format == ExploreFormat.Agent ? RenderAgent(units, omitted, relationCount, detailCount)
                : RenderAudit(units, omitted, relationCount, detailCount);

        private string RenderAudit(IReadOnlyList<ExploreUnit> units, IReadOnlyList<Pending> omitted, int relationCount, int detailCount)
        {
            var text = new StringBuilder();
            void Line(FormattableString value) => text.AppendLine(value.ToString(CultureInfo.InvariantCulture));
            var graph = owner.saved.Graph;
            Line($"SharpDeps explore generation={graph.Generation} snapshot={Safe(graph.SnapshotId, 160)} coverage={graph.Coverage}");
            Line($"Freshness={freshness.State}; returned source ranges={units.Count}, hash-verified when returned.");
            Line($"Outcome={Outcome(units, omitted)}");
            AppendResponseMode(text, detailCount);
            AppendEvidenceRefs(text, detailCount);
            AppendTypeMemberFallback(text, omitted);
            AppendOwnerObservation(text);
            text.AppendLine("Source defaults: completeSavedRange=true, body=unknown, role=saved-declaration; completeness is the saved span only. Owner context does not select additional semantic targets or prove inactive text active.");
            if (project is not null || variant is not null || request.ResponseMode is not null)
            {
                var scope = owner.saved.Graph.Variants.FirstOrDefault(v => v.Id == variant);
                Line($"Scope project={project ?? "unselected"} variant={variant ?? "unselected"} name={Safe(project is null ? null : owner.nodes.GetValueOrDefault(project)?.Name, 100)} {Safe(scope?.TargetFramework, 80)} {Safe(scope?.Configuration, 80)}{(scope is null ? "" : ScopeChoiceDimensions(scope))} path={request.PathPrefix ?? "all saved paths"}");
            }
            AppendScopeDecision(text, detailCount);
            AppendHttpGetMatches(text, detailCount);
            if (request.PathTo is not null) AppendRetainedPath(text, units, detailCount);
            text.AppendLine("Coverage is the selected index, not proof of runtime consumers or absent unindexed code/tests.");
            foreach (var diagnostic in (graph.Diagnostics ?? []).Take(8)) Line($"Diagnostic {Safe(diagnostic.Code, 80)}={diagnostic.Count}");
            if ((graph.Diagnostics?.Count ?? 0) > 8) Line($"Diagnostics omitted={graph.Diagnostics!.Count - 8}");
            foreach (var error in Errors.Take(8)) Line($"Error {Safe(error.Code, 80)}: {Safe(error.Message, 240)} {Safe(error.Path, 160)}");
            if (freshness.DirtyPaths.Count > 0) Line($"Dirty sources={freshness.DirtyPaths.Count}: {string.Join(", ", freshness.DirtyPaths.Take(4).Select(p => Safe(p, 160)))}");
            if (freshness.Unverified.Count > 0) Line($"Unverified: {string.Join("; ", freshness.Unverified.Take(4).Select(p => Safe(p, 160)))}");
            if (choices.Count > 0)
            {
                Line($"Choose project/variant ({choices.Count} matching scopes; no code scope was inferred):");
                foreach (var choice in choices.Take(detailCount))
                {
                    var scope = graph.Variants.Single(v => v.Id == choice.Variant);
                    Line($"{Safe(owner.nodes[choice.Project].Name, 100)} project={choice.Project} variant={choice.Variant} {Safe(scope.TargetFramework, 80)} {Safe(scope.Configuration, 80)}{ScopeChoiceDimensions(scope)}");
                }
                if (choices.Count > detailCount) Line($"Scope choices omitted={choices.Count - detailCount}; supply project/variant or a narrower query.");
            }
            if (symbolChoices.Count > 0)
            {
                Line($"Ambiguous symbols={symbolChoices.Count}; use exact identity or qualified owner:");
                foreach (var choice in symbolChoices.Take(detailCount))
                    Line($"{Safe(owner.Label(choice.Node), 160)} id={choice.Node.Id} signature={Safe(choice.Node.Signature, 240)}");
                if (symbolChoices.Count > detailCount) Line($"Symbol choices omitted={symbolChoices.Count - detailCount}.");
            }
            var shownRelations = relations.Take(relationCount).ToArray();
            var shownOmissions = responseMode == ExploreResponseMode.Overview ? [] : omitted.Take(detailCount).ToArray();
            var identities = new Dictionary<string, Selected>(StringComparer.Ordinal);
            foreach (var item in DisplayedRoots(detailCount)) identities.TryAdd(item.Identity, item);
            foreach (var unit in units)
                foreach (var item in selected.Values.Where(s => unit.SymbolIds.Contains(s.Node.Id))
                    .OrderBy(s => s.Priority).ThenBy(s => s.Identity, StringComparer.Ordinal))
                    identities.TryAdd(item.Identity, item);
            foreach (var relation in shownRelations)
            { identities.TryAdd(relation.From.Identity, relation.From); identities.TryAdd(relation.To.Identity, relation.To); }
            foreach (var omission in shownOmissions) identities.TryAdd(omission.Selection.Identity, omission.Selection);
            var aliases = identities.Values.OrderBy(s => s.Priority).ThenBy(s => s.Identity, StringComparer.Ordinal)
                .Select((s, i) => (s.Identity, Alias: "@" + (i + 1).ToString(CultureInfo.InvariantCulture))).ToDictionary(p => p.Identity, p => p.Alias, StringComparer.Ordinal);
            if (identities.Count > 0) text.AppendLine("Symbols (id once; source defaults: selection=requested certainty=Resolved; declarations retain signatures):");
            foreach (var item in identities.Values.OrderBy(s => aliases[s.Identity], StringComparer.Ordinal))
            {
                var returned = units.Any(u => u.SymbolIds.Contains(item.Node.Id));
                var details = returned ? " source" + (item.Reason == "requested" ? "" : " selection=" + Safe(item.Reason, 100))
                    + (item.Certainty == HarnessCertainty.Resolved ? "" : " certainty=" + item.Certainty)
                    : " signature=" + Safe(item.Node.Signature, 240);
                Line($"{aliases[item.Identity]} {Safe(owner.Label(item.Node), 160)} id={item.Identity}{details}");
            }
            var sourceIds = units.Select(u => u.SourceId).Concat(shownOmissions.Select(o => o.Location.SourceId))
                .Concat(shownRelations.Select(r => r.Edge.Evidence?.SourceId).OfType<string>())
                .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
            var sourceAliases = sourceIds.Select((id, i) => (id, Alias: "F" + (i + 1).ToString(CultureInfo.InvariantCulture)))
                .ToDictionary(p => p.id, p => p.Alias, StringComparer.Ordinal);
            foreach (var sourceId in sourceIds)
                if (owner.files.TryGetValue(sourceId, out var file))
                    Line($"{sourceAliases[sourceId]} {file.RelativePath} source={sourceId} saved-sha256={file.ContentHash}");
            var proofs = shownRelations.Select(r => (r.Edge.Producer, r.Edge.Origin)).Distinct()
                .Select((key, i) => (key, Alias: "P" + (i + 1).ToString(CultureInfo.InvariantCulture))).ToDictionary(p => p.key, p => p.Alias);
            if (shownRelations.Length > 0) text.AppendLine("Saved relation pointers (source only in returned ranges; certainty is semantic evidence, not runtime dispatch):");
            foreach (var proof in proofs)
                Line($"{proof.Value} producer={Safe(proof.Key.Producer, 64)} origin={Safe(proof.Key.Origin, 80)}");
            foreach (var relation in shownRelations)
            {
                var evidence = relation.Edge.Evidence;
                var source = evidence is null ? "none" : sourceAliases[evidence.SourceId];
                Line($"{aliases[relation.From.Identity]} --{Safe(relation.Edge.Kind, 64)}/{relation.Edge.Certainty}--> {aliases[relation.To.Identity]} proof={proofs[(relation.Edge.Producer, relation.Edge.Origin)]} at={source} span={evidence?.RawSpan?.Start}:{evidence?.RawSpan?.Length}{(relation.OutsideScope ? " outside-selected-scope; not expanded" : "")}{RegistrationRoleNote(relation.Edge.Kind)}{ExtensionBindingNote(relation.Edge.ExtensionBinding)}{HttpGetDeclarationNote(relation.Edge.HttpGetDeclaration, source)}");
            }
            if (relations.Count > shownRelations.Length) Line($"Relations omitted={relations.Count - shownRelations.Length}; narrow to an exact symbol for more evidence.");
            foreach (var unit in units)
            {
                var symbols = identities.Values.Where(s => unit.SymbolIds.Contains(s.Node.Id))
                    .OrderBy(s => s.Priority).ThenBy(s => s.Identity, StringComparer.Ordinal).Select(s => aliases[s.Identity]);
                Line($"Source {sourceAliases[unit.SourceId]} {string.Join(",", symbols)} span={unit.Span.Start}:{unit.Span.Length}{(unit.Role == "saved-declaration" ? "" : " role=" + unit.Role)}");
                var lines = unit.Text.Split('\n');
                for (var i = 0; i < lines.Length; i++)
                {
                    if (i == lines.Length - 1 && lines[i].Length == 0) break;
                    text.Append((unit.FirstLine + i).ToString(CultureInfo.InvariantCulture)).Append('\t').Append(lines[i]).Append('\n');
                }
            }
            if (omitted.Count > 0)
            {
                if (request.ResponseMode is null)
                    Line($"Omitted saved units={omitted.Count}; no omitted body is claimed complete. Retry exact id with larger budget or read the exact source span; sourceChars=span length:");
                else
                    Line($"Omitted saved units={omitted.Count}; no omitted body is claimed complete. Reasons distinguish mode deferral, access failure and budget limits; request only needed additional evidence.");
            }
            foreach (var omission in shownOmissions)
            {
                var retry = omission.Reason.StartsWith("response-mode:", StringComparison.Ordinal)
                    ? "body intentionally deferred; request only missing evidence if needed"
                    : FormattableString.Invariant($"retryWireCharsAtLeast={omission.RequiredChars} retryWireBytesAtLeast={omission.RequiredBytes}");
                Line($"{aliases[omission.Selection.Identity]} {sourceAliases[omission.Location.SourceId]} span={omission.Location.RawSpan?.Start}:{omission.Location.RawSpan?.Length} reason={Safe(omission.Reason, 100)} {retry}");
            }
            if (omitted.Count > shownOmissions.Length) Line($"Omission details not shown={omitted.Count - shownOmissions.Length}; narrow the query to requested identities.");
            var status = (omitted.Count > 0 ? reasons.Append("OMITTED_UNITS") : reasons).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
            if (status.Length > 0) Line($"Limits/status: {string.Join(",", status)}");
            return text.ToString();
        }

        private bool isDiscoveryGroup;
        private bool shareGraphDiagnostics;

        // Identical for all discovery groups; scope-specific evidence stays in each group.
        private static void AppendAgentContext(StringBuilder text)
        {
            text.AppendLine("Source defaults: completeSavedRange=true, body=unknown, role=saved-declaration; executable body is unclassified. Owner context adds no semantic targets or proof that inactive text is active.");
            text.AppendLine("Coverage: selected index; runtime consumers and unindexed code/tests remain unproven.");
        }

        private void AppendAgentDiagnostics(StringBuilder text)
        {
            var diagnostics = owner.saved.Graph.Diagnostics;
            // These are collector-success inventory entries, not warnings. Compact modes
            // retain all other diagnostics, including unknown codes and unexpected counts.
            var inventoryCodes = CompactAgentMetadata ? owner.saved.Graph.Variants
                .SelectMany(variant => new[] { "cli.projectExtracted." + variant.Id, "cli.projectReused." + variant.Id })
                .ToHashSet(StringComparer.Ordinal) : [];
            bool IsCollectorInventory(HarnessGraphDiagnostic diagnostic)
                => diagnostic.Count == 1 && inventoryCodes.Contains(diagnostic.Code);
            var inventory = CompactAgentMetadata ? (diagnostics ?? []).Count(IsCollectorInventory) : 0;
            if (inventory > 0)
            {
                text.AppendLine(FormattableString.Invariant($"Collector inventory: entries={inventory}; per-variant IDs omitted; detail or audit uses bounded per-entry display."));
                diagnostics = diagnostics!.Where(diagnostic => !IsCollectorInventory(diagnostic)).ToArray();
            }
            foreach (var diagnostic in (diagnostics ?? []).Take(8))
                text.AppendLine(FormattableString.Invariant($"Diagnostic {Safe(diagnostic.Code, 80)}={diagnostic.Count}"));
            if ((diagnostics?.Count ?? 0) > 8)
                text.AppendLine(FormattableString.Invariant($"Diagnostics omitted={diagnostics!.Count - 8}"));
        }

        private bool CompactAgentMetadata => request.Format == ExploreFormat.Agent
            && request.ResponseMode is ExploreResponseMode.Overview or ExploreResponseMode.Evidence;
        private bool SharedCompactMetadata => CompactAgentMetadata && isDiscoveryGroup && shareGraphDiagnostics;

        private const string CompactMetadataNotice = "Compact metadata: non-root/member signatures omitted; request detail or audit if needed. Member aliases reuse symbol metadata; omitted member variant equals Scope variant.";
        private const string OmittedBodyNotice = "No omitted body is claimed complete. Retrieve only specific missing evidence needed for the task, within authorized budgets; do not reread evidence in context or exhaust omissions. Mode-deferred bodies were not requested, not a reason to enlarge budgets.";

        private string RenderAgent(IReadOnlyList<ExploreUnit> units, IReadOnlyList<Pending> omitted, int relationCount, int detailCount)
        {
            var text = new StringBuilder();
            void Line(FormattableString value) => text.AppendLine(value.ToString(CultureInfo.InvariantCulture));
            var graph = owner.saved.Graph;
            if (SharedCompactMetadata)
                Line($"Group coverage={graph.Coverage} Freshness={freshness.State}");
            else
                Line($"SharpDeps explore generation={graph.Generation} snapshot={Safe(graph.SnapshotId, 160)} coverage={graph.Coverage} Freshness={freshness.State}");
            Line($"Outcome={Outcome(units, omitted)} source={(units.Count > 0 ? "returned" : responseMode == ExploreResponseMode.Overview ? "not-requested" : "unavailable")} range=complete-saved-declaration executableBody=unclassified");
            AppendResponseMode(text, detailCount, includePointers: roots.Count == 0);
            AppendEvidenceRefs(text, detailCount);
            AppendTypeMemberFallback(text, omitted);
            AppendOwnerObservation(text);
            if (!isDiscoveryGroup) AppendAgentContext(text);
            var scope = graph.Variants.FirstOrDefault(value => value.Id == variant);
            Line($"Scope project={project ?? "unselected"} variant={variant ?? "unselected"} name={Safe(project is null ? null : owner.nodes.GetValueOrDefault(project)?.Name, 100)} {Safe(scope?.TargetFramework, 80)} {Safe(scope?.Configuration, 80)}{(scope is null ? "" : ScopeChoiceDimensions(scope))} path={request.PathPrefix ?? "all saved paths"}");
            var header = text;
            text = new StringBuilder();
            AppendScopeDecision(text, detailCount);
            AppendHttpGetMatches(text, detailCount);
            if (request.PathTo is not null) AppendRetainedPath(text, units, detailCount);
            if (!shareGraphDiagnostics) AppendAgentDiagnostics(text);
            foreach (var error in Errors.Take(8)) Line($"Error {Safe(error.Code, 80)}: {Safe(error.Message, 240)} {Safe(error.Path, 160)}");
            if (freshness.DirtyPaths.Count > 0) Line($"Dirty sources={freshness.DirtyPaths.Count}: {string.Join(", ", freshness.DirtyPaths.Take(4).Select(path => Safe(path, 160)))}");
            if (freshness.Unverified.Count > 0) Line($"Unverified: {string.Join("; ", freshness.Unverified.Take(4).Select(value => Safe(value, 160)))}");
            if (choices.Count > 0)
            {
                Line($"Choose project/variant ({choices.Count} matching scopes; no code scope was inferred):");
                foreach (var choice in choices.Take(detailCount))
                {
                    var choiceScope = graph.Variants.Single(value => value.Id == choice.Variant);
                    Line($"{Safe(owner.nodes[choice.Project].Name, 100)} project={choice.Project} variant={choice.Variant} {Safe(choiceScope.TargetFramework, 80)} {Safe(choiceScope.Configuration, 80)}{ScopeChoiceDimensions(choiceScope)}");
                }
                if (choices.Count > detailCount) Line($"Scope choices omitted={choices.Count - detailCount}; supply project/variant or a narrower query.");
            }
            if (symbolChoices.Count > 0)
            {
                Line($"Ambiguous symbols={symbolChoices.Count}; re-query an exact selector with its scope:");
                foreach (var choice in symbolChoices.Take(detailCount))
                {
                    if (!showCandidateLocations)
                    {
                        Line($"{Safe(owner.Label(choice.Node), 160)} selector={choice.Node.Id} signature={Safe(choice.Node.Signature, 240)}");
                        continue;
                    }
                    var locations = owner.Locations(choice.Node, variant).Distinct().Where(PathAllowed).ToArray();
                    var displayed = locations.Take(detailCount).Select(location =>
                    {
                        var path = owner.files.TryGetValue(location.SourceId, out var file)
                            ? Safe(file.RelativePath, 4096)
                            : "unknown";
                        var span = location.RawSpan is { } raw
                            ? FormattableString.Invariant($"{raw.Start}:{raw.Length}") : "unknown";
                        return FormattableString.Invariant($"{path} savedRawSpan(start,length)={span}");
                    });
                    // Saved spans are not line numbers or proof of current/active source.
                    Line($"{Safe(owner.Label(choice.Node), 160)} selector={choice.Node.Id} signature={Safe(choice.Node.Signature, 240)} kind={choice.Node.Kind} savedLocations=[{(locations.Length == 0 ? "unknown" : string.Join("; ", displayed))}] locationsOmitted={Math.Max(0, locations.Length - detailCount)}");
                }
                if (symbolChoices.Count > detailCount) Line($"Symbol choices omitted={symbolChoices.Count - detailCount}.");
            }
            if (CompactAgentMetadata && !SharedCompactMetadata)
                text.AppendLine(CompactMetadataNotice);
            var shownRelations = relations.Take(relationCount).ToArray();
            var shownOmissions = responseMode == ExploreResponseMode.Overview ? [] : omitted.Take(detailCount).ToArray();
            var summaryAllowance = request.PathTo is null ? detailCount : detailCount - PathDetailsShown(detailCount);
            AgentDetail[] summaryRows = summaryAllowance > 0 && agentSummary is not null ? agentSummary.Rows.Where(row => responseMode != ExploreResponseMode.Overview
                || DisplayedRoots(detailCount).Any(root => root.Identity == row.Root.Identity)).Take(summaryAllowance - 1).ToArray() : [];
            var identities = new Dictionary<string, Selected>(StringComparer.Ordinal);
            foreach (var item in DisplayedRoots(detailCount)) identities.TryAdd(item.Identity, item);
            foreach (var unit in units)
                foreach (var item in selected.Values.Where(selection => unit.SymbolIds.Contains(selection.Node.Id))
                    .OrderBy(selection => selection.Priority).ThenBy(selection => selection.Identity, StringComparer.Ordinal))
                    identities.TryAdd(item.Identity, item);
            foreach (var relation in shownRelations)
            { identities.TryAdd(relation.From.Identity, relation.From); identities.TryAdd(relation.To.Identity, relation.To); }
            foreach (var omission in shownOmissions) identities.TryAdd(omission.Selection.Identity, omission.Selection);
            foreach (var row in summaryRows)
                if (row is AgentDetail.Member { Selection: var member }) identities.TryAdd(member.Identity, member);
            var aliases = identities.Values.OrderBy(selection => selection.Priority).ThenBy(selection => selection.Identity, StringComparer.Ordinal)
                .Select((selection, index) => (selection.Identity, Alias: "@" + (index + 1).ToString(CultureInfo.InvariantCulture)))
                .ToDictionary(pair => pair.Identity, pair => pair.Alias, StringComparer.Ordinal);
            var selectors = roots.Select(item => item.Identity).Concat(shownOmissions.Select(item => item.Selection.Identity)).ToHashSet(StringComparer.Ordinal);
            foreach (var row in summaryRows)
                if (row is AgentDetail.Member { Selection: var member }) selectors.Add(member.Identity);
            if (identities.Count > 0)
                text.AppendLine(measureDiscovery is null
                ? "Symbols (@n is reply-local; selection=requested certainty=Resolved unless shown):"
                : "Symbols (@n is group-local; selection=requested certainty=Resolved unless shown):");
            var overviewSymbols = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var item in identities.Values.OrderBy(selection => aliases[selection.Identity], StringComparer.Ordinal))
            {
                if (units.Any(unit => unit.SymbolIds.Contains(item.Node.Id)))
                    continue;
                var details = selectors.Contains(item.Identity) ? " selector=" + item.Identity : "";
                if (!CompactAgentMetadata || roots.Any(root => root.Identity == item.Identity))
                    details += " signature=" + Safe(item.Node.Signature, 240);
                if (item.Reason != "requested") details += " selection=" + Safe(item.Reason, 100);
                if (item.Certainty != HarnessCertainty.Resolved)
                    details += " certainty=" + item.Certainty;
                var symbol = $"{aliases[item.Identity]} {Safe(owner.Label(item.Node), 160)}{details}";
                if (responseMode == ExploreResponseMode.Overview
                    && DisplayedRoots(detailCount).Any(root => root.Identity == item.Identity)
                    && OverviewLocations(item).Any(location => owner.files.ContainsKey(location.SourceId)))
                    overviewSymbols.Add(item.Identity, symbol.Replace(" selector=" + item.Identity, "", StringComparison.Ordinal));
                else text.AppendLine(symbol);
            }
            if (roots.Count > 0) AppendOverviewPointers(header, detailCount, overviewSymbols);
            var sourceIds = units.Select(unit => unit.SourceId).Concat(shownOmissions.Select(item => item.Location.SourceId))
                .Concat(shownRelations.Select(relation => relation.Edge.Evidence?.SourceId).OfType<string>())
                .Concat(summaryRows.Select(row => row is AgentDetail.Member member ? member.Location?.SourceId : null).OfType<string>())
                .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
            var sourceAliases = sourceIds.Select((id, index) => (id, Alias: "F" + (index + 1).ToString(CultureInfo.InvariantCulture)))
                .ToDictionary(pair => pair.id, pair => pair.Alias, StringComparer.Ordinal);
            if (sourceIds.Length > 0)
                header.AppendLine(isDiscoveryGroup ? "Files (F identifiers are group-local):" : "Files (F identifiers are reply-local):");
            foreach (var sourceId in sourceIds)
                if (owner.files.TryGetValue(sourceId, out var file))
                    header.AppendLine(FormattableString.Invariant($"{sourceAliases[sourceId]} {file.RelativePath}"));
            AppendAgentSummary(text, summaryRows, units, omitted, aliases, sourceAliases, summaryAllowance);
            if (shownRelations.Length > 0) text.AppendLine("Saved relations (certainty is semantic evidence, not runtime dispatch):");
            foreach (var relation in shownRelations)
            {
                var evidence = relation.Edge.Evidence;
                var at = evidence is null ? "unknown" : sourceAliases[evidence.SourceId] + ":" + VerifiedLine(evidence, units);
                Line($"{aliases[relation.From.Identity]} -{Safe(relation.Edge.Kind, 64)}/{relation.Edge.Certainty}-> {aliases[relation.To.Identity]} at={at}{(relation.OutsideScope ? " outside-selected-scope; not expanded" : "")}{RegistrationRoleNote(relation.Edge.Kind)}{ExtensionBindingNote(relation.Edge.ExtensionBinding)}{HttpGetDeclarationNote(relation.Edge.HttpGetDeclaration, evidence is null ? "unknown" : sourceAliases[evidence.SourceId])}");
            }
            if (relations.Count > shownRelations.Length) Line($"Relations omitted={relations.Count - shownRelations.Length}; narrow to an exact selector for more evidence.");
            var metadata = text;
            text = header;
            var sourceSelectors = new HashSet<string>(StringComparer.Ordinal);
            foreach (var unit in units)
            {
                var symbols = identities.Values.Where(selection => unit.SymbolIds.Contains(selection.Node.Id))
                    .OrderBy(selection => selection.Priority).ThenBy(selection => selection.Identity, StringComparer.Ordinal).Select(selection => aliases[selection.Identity]);
                var lastLine = unit.FirstLine + unit.Text.AsSpan().Count('\n') - (unit.Text.EndsWith('\n') ? 1 : 0);
                foreach (var item in identities.Values.Where(item => unit.SymbolIds.Contains(item.Node.Id)))
                    if (sourceSelectors.Add(item.Identity))
                    {
                        var sourceDetails = item.Reason == "requested" ? "" : " selection=" + Safe(item.Reason, 100);
                        if (item.Certainty != HarnessCertainty.Resolved)
                            sourceDetails += " certainty=" + item.Certainty;
                        Line($"{aliases[item.Identity]} {Safe(owner.Label(item.Node), 160)} selector={item.Identity} source{sourceDetails}");
                    }
                Line($"Source {sourceAliases[unit.SourceId]}:{unit.FirstLine}-{lastLine} {string.Join(",", symbols)}{(unit.Role == "saved-declaration" ? "" : " role=" + unit.Role)}");
                var lines = unit.Text.Split('\n');
                for (var index = 0; index < lines.Length; index++)
                {
                    if (index == lines.Length - 1 && lines[index].Length == 0) break;
                    text.Append((unit.FirstLine + index).ToString(CultureInfo.InvariantCulture)).Append('\t').Append(lines[index]).Append('\n');
                }
            }
            text.Append(metadata);
            if (omitted.Count > 0)
            {
                if (SharedCompactMetadata)
                    Line($"Omitted saved units={omitted.Count}; see shared omission policy.");
                else
                    Line($"Omitted saved units={omitted.Count}; no omitted body is claimed complete. Only if needed for the task, query its exact selector within authorized budgets or read the specific missing source range. Do not retrieve evidence already in context or exhaust all omissions.");
            }
            if (CompactAgentMetadata && !SharedCompactMetadata && shownOmissions.Any(omission => omission.Reason.StartsWith("response-mode:", StringComparison.Ordinal)))
                text.AppendLine("Mode-deferred bodies were intentionally not requested; retrieve only missing evidence if needed, not larger budgets.");
            foreach (var omission in shownOmissions)
            {
                var deferred = omission.Reason.StartsWith("response-mode:", StringComparison.Ordinal);
                if (CompactAgentMetadata && deferred)
                {
                    Line($"{aliases[omission.Selection.Identity]} {sourceAliases[omission.Location.SourceId]}:{VerifiedLine(omission.Location, units)} reason={Safe(omission.Reason, 100)}");
                    continue;
                }
                var retry = deferred ? "body intentionally deferred; request only missing evidence if needed"
                    : FormattableString.Invariant($"retryCharsAtLeast={omission.RequiredChars} retryBytesAtLeast={omission.RequiredBytes}");
                Line($"{aliases[omission.Selection.Identity]} {sourceAliases[omission.Location.SourceId]}:{VerifiedLine(omission.Location, units)} reason={Safe(omission.Reason, 100)} {retry}");
            }
            if (omitted.Count > shownOmissions.Length) Line($"Omission details not shown={omitted.Count - shownOmissions.Length}; narrow to requested selectors.");
            var status = (omitted.Count > 0 ? reasons.Append("OMITTED_UNITS") : reasons).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
            if (status.Length > 0) Line($"Limits/status: {string.Join(",", status)}");
            return text.ToString();
        }

        private IEnumerable<Selected> DisplayedRoots(int detailCount)
            => responseMode == ExploreResponseMode.Overview ? roots.Take(detailCount) : roots;

        private void AppendResponseMode(StringBuilder text, int detailCount, bool includePointers = true)
        {
            if (request.ResponseMode is not { } requested) return;
            text.AppendLine($"Response mode requested={ModeName(requested)} effective={ModeName(responseMode!.Value)}");
            if (responseMode == ExploreResponseMode.Overview)
                text.AppendLine("Source bodies not requested in overview; saved pointers are not current-source verification or proof of absence. Request evidence with an exact selector only when needed.");
            else if (responseMode == ExploreResponseMode.Evidence)
                text.AppendLine("Only requested declarations are read; related bodies are intentionally deferred. Request detail only for additional evidence.");
            // Evidence/detail retain their existing source/alias provenance without a duplicate pointer table.
            if (responseMode != ExploreResponseMode.Overview) return;
            var displayed = DisplayedRoots(detailCount).ToArray();
            text.AppendLine(FormattableString.Invariant($"Overview candidates shown={displayed.Length}/{roots.Count}; omitted={roots.Count - displayed.Length}. Unshown candidates are not evidence of absence; narrow the query if needed."));
            if (includePointers) AppendOverviewPointers(text, detailCount);
        }

        private IEnumerable<HarnessLocation> OverviewLocations(Selected root)
            => (root.Occurrence?.Declarations ?? (root.Occurrence?.Location is { } occurrence
                ? [occurrence] : owner.Locations(root.Node, variant).ToArray())).Distinct().Where(PathAllowed);

        private void AppendOverviewPointers(StringBuilder text, int detailCount, IReadOnlyDictionary<string, string>? symbols = null)
        {
            if (responseMode != ExploreResponseMode.Overview) return;
            // Candidate and pointer rows share the existing detail quota; safety headers are never trimmed.
            foreach (var root in DisplayedRoots(detailCount).Concat(symbolChoices.Take(detailCount)
                .Select(choice => new Selected(choice.Node, null, 0, "candidate", HarnessCertainty.Candidate, false))))
            {
                var symbol = symbols?.GetValueOrDefault(root.Identity);
                foreach (var location in OverviewLocations(root))
                    if (owner.files.TryGetValue(location.SourceId, out var file))
                    {
                        text.AppendLine(FormattableString.Invariant($"Saved pointer selector={root.Identity} path={file.RelativePath} hash={file.ContentHash} rawSpan={location.RawSpan?.Start}:{location.RawSpan?.Length}; body=not-requested{(symbol is not null ? " " + symbol : "")}"));
                        symbol = null; // Partial declarations share one symbol row, not one per location.
                    }
            }
        }

        private void AppendHttpGetMatches(StringBuilder text, int detailCount)
        {
            if (request.QueryKind != ExploreQueryKind.HttpGetLiteral) return;
            text.AppendLine("Query kind=http-get-literal; exact captured declaration fragments only; effective routes not evaluated. Missing/omitted metadata does not prove route absence.");
            foreach (var root in DisplayedRoots(detailCount))
            {
                var sites = httpGetMatches[root.Identity];
                var first = sites[0];
                var span = first.HttpGetDeclaration!.TemplateSpan!.Value;
                var path = owner.files[first.Evidence!.SourceId].RelativePath;
                text.AppendLine(FormattableString.Invariant($"HttpGet match selector={root.Identity} edge={first.Id} site={JsonSerializer.Serialize(path)} literalSpan={span.Start}:{span.Length} matchingSavedSites={sites.Length} otherSiteDetailsOmitted={sites.Length - 1}"));
            }
        }

        private void AppendOwnerObservation(StringBuilder text)
        {
            if (!request.ObserveOwner) return;
            var observation = ownerObservation ?? new("unavailable");
            var graph = owner.saved.Graph;
            var pin = observation.WorkspaceId is null ? "unknown"
                : observation.WorkspaceId == graph.WorkspaceId && observation.SnapshotId == graph.SnapshotId && observation.Generation == graph.Generation
                    ? "same" : "different";
            static string Number(long? value) => value?.ToString(CultureInfo.InvariantCulture) ?? "unknown";
            text.AppendLine(FormattableString.Invariant($"Owner observation state={observation.State} generation={Number(observation.Generation)} pin={pin} revision={Number(observation.Revision)} desired={Number(observation.DesiredRevision)}; status only, not freshness proof."));
        }

        private int PathDetailsShown(int detailCount)
            => Errors.Count == 0 && retainedPath is { Status: "found" } path ? Math.Min(detailCount, path.Hops.Length) : 0;

        private void AppendRetainedPath(StringBuilder text, IReadOnlyList<ExploreUnit> units, int detailCount)
        {
            void Line(FormattableString value) => text.AppendLine(value.ToString(CultureInfo.InvariantCulture));
            var error = Errors.Count > 0;
            var path = retainedPath;
            var status = error ? "incomplete" : path?.Status ?? "incomplete";
            var found = status == "found";
            var total = found ? path!.Hops.Length.ToString(CultureInfo.InvariantCulture) : "unknown";
            var shown = PathDetailsShown(detailCount);
            var incomplete = error || path?.Incomplete != false;
            var reason = error ? "query-error" : path?.Reason ?? "endpoint-unresolved";
            var details = found ? (shown == path!.Hops.Length ? "complete" : "omitted") : "none";
            Line($"Retained path status={status} source={request.Query.Trim()} target={request.PathTo!.Trim()} hops={total} shown={shown}/{total} incomplete={incomplete.ToString().ToLowerInvariant()} reason={reason} details={details}; minimum hops in retained eligible evidence only");
            if (!found) return;
            for (var index = 0; index < shown; index++)
            {
                var edge = path!.Hops[index];
                var evidence = edge.Evidence;
                var location = " evidence=unknown";
                if (evidence is not null)
                {
                    var span = evidence.RawSpan is { } raw ? FormattableString.Invariant($"{raw.Start}:{raw.Length}") : "unknown";
                    location = FormattableString.Invariant($" evidenceSource={Safe(evidence.SourceId, 4096)} path={Safe(owner.files.GetValueOrDefault(evidence.SourceId)?.RelativePath ?? "unknown", 4096)} version={Safe(evidence.SourceVersion ?? "unknown", 128)} saved-sha256={Safe(evidence.ContentHash ?? "unknown", 64)} span={span} line={VerifiedLine(evidence, units)}");
                }
                Line($"Path hop {index + 1} edge={edge.Id} from={edge.SourceOccurrenceId} to={edge.TargetOccurrenceId} kind={edge.Kind} certainty={edge.Certainty} logicalFrom={edge.SourceNodeId} logicalTo={edge.TargetNodeId} variant={variant} edgeVariant={edge.VariantId ?? "unknown"} producer={Safe(edge.Producer, 64)} origin={Safe(edge.Origin ?? "unknown", 80)}{location}");
            }
        }

        private void AppendAgentSummary(StringBuilder text, IReadOnlyList<AgentDetail> rows, IReadOnlyList<ExploreUnit> units,
            IReadOnlyList<Pending> omitted, IReadOnlyDictionary<string, string> aliases, IReadOnlyDictionary<string, string> sourceAliases, int detailCount)
        {
            if (detailCount == 0 || agentSummary is not { } summary) return;
            void Line(FormattableString value) => text.AppendLine(value.ToString(CultureInfo.InvariantCulture));
            var incomplete = owner.saved.Graph.Coverage != HarnessCoverage.CompleteWithinScope || reasons.Count > 0 || Errors.Count > 0;
            Line($"Retained overview roots={summary.Roots} selected={summary.Selected} relations={summary.Relations} relationKinds={summary.RelationKinds} resolved={summary.Resolved} candidate={summary.Candidate} unresolved={summary.Unresolved} admittedRanges={units.Count} rowsShown={rows.Count}/{summary.Rows.Length} incomplete={incomplete.ToString().ToLowerInvariant()}; callers are resolved bound in-scope saved evidence, not runtime totals");
            foreach (var row in rows)
            {
                if (row is AgentDetail.Aggregate aggregate)
                {
                    var counts = aggregate.Callers is { } callers
                        ? FormattableString.Invariant($" callerSymbols={callers.Symbols} callerOccurrences={callers.Occurrences} savedCallEdges={callers.Sites}")
                        : aggregate.SelectedMembers is { } count ? FormattableString.Invariant($" selectedMembers={count}") : "";
                    Line($"Retained root {aliases[row.Root.Identity]} kind={row.Root.Node.Kind}{counts}");
                    continue;
                }
                if (row is not AgentDetail.Member { Selection: var member, Location: var location }) continue;
                var covering = location?.RawSpan is { } span ? units.FirstOrDefault(unit => unit.SourceId == location.SourceId
                    && unit.ContentHash == location.ContentHash && span.Start >= unit.Span.Start && span.End <= unit.Span.End) : null;
                var covered = covering is not null;
                var admitted = covering?.SymbolIds.Contains(member.Node.Id) == true;
                var missing = omitted.Any(item => item.Selection.Identity == member.Identity);
                var status = covered ? (admitted ? "returned" : "saved-range-covered") + (missing ? "+omitted" : "")
                    : missing ? "omitted" : member.IncludeSource ? "not-returned" : "not-requested";
                var at = location is not null ? sourceAliases[location.SourceId] + ":" + VerifiedLine(location, units) : "unknown";
                if (CompactAgentMetadata)
                {
                    var memberVariant = member.Occurrence?.VariantId;
                    var variantDetail = memberVariant is not null && memberVariant == variant ? "" : " variant=" + (memberVariant ?? "unknown");
                    Line($"Member {aliases[row.Root.Identity]} -> {aliases[member.Identity]}{variantDetail} at={at} source={status}");
                }
                else
                    Line($"Member {aliases[row.Root.Identity]} -> {aliases[member.Identity]} signature={Safe(member.Node.Signature, 240)} variant={member.Occurrence?.VariantId ?? "unknown"} at={at} source={status}");
            }
        }

        private string ScopeChoiceDimensions(HarnessVariant scope)
            => request.ScopePolicy == ExploreScopePolicy.PreferDebug || measureDiscovery is not null
                ? $" platform={Safe(scope.Platform ?? "unspecified", 80)} rid={Safe(scope.RuntimeIdentifier ?? "unspecified", 80)}" : "";

        private void AppendScopeDecision(StringBuilder text, int detailCount)
        {
            if (scopeDecision is null) return;
            void Line(FormattableString value) => text.AppendLine(value.ToString(CultureInfo.InvariantCulture));
            var selectedScope = owner.saved.Graph.Variants.FirstOrDefault(value => value.Id == variant);
            var platform = selectedScope is null ? "unknown" : selectedScope.Platform ?? "unspecified";
            var rid = selectedScope is null ? "unknown" : selectedScope.RuntimeIdentifier ?? "unspecified";
            Line($"Scope policy=prefer-debug decision={scopeDecision} excludedByIdentity={excludedScopes} platform={Safe(platform, 80)} rid={Safe(rid, 80)}");
            if (alternativeScopes.Count == 0) return;
            Line($"Alternative scopes={alternativeScopes.Count}; supply variantId to switch:");
            foreach (var choice in alternativeScopes.Take(detailCount))
            {
                var scope = owner.saved.Graph.Variants.Single(value => value.Id == choice.Variant);
                Line($"project={choice.Project} variant={choice.Variant} {Safe(scope.TargetFramework, 80)} {Safe(scope.Configuration, 80)}{ScopeChoiceDimensions(scope)}");
            }
            if (alternativeScopes.Count > detailCount) Line($"Alternative scopes omitted={alternativeScopes.Count - detailCount}.");
        }

        private static string VerifiedLine(HarnessLocation location, IReadOnlyList<ExploreUnit> units)
        {
            if (location.RawSpan is not { } span) return "unknown";
            foreach (var unit in units)
                if (unit.SourceId == location.SourceId && unit.ContentHash == location.ContentHash
                    && span.Start >= unit.Span.Start && span.End <= unit.Span.End)
                    return (unit.FirstLine + unit.Text.AsSpan(0, span.Start - unit.Span.Start).Count('\n')).ToString(CultureInfo.InvariantCulture);
            return "unknown";
        }

        private static string Safe(string? value, int maximum)
        {
            if (value is null) return "";
            value = string.Concat(value.Select(c => char.IsControl(c) ? ' ' : c));
            if (value.Length <= maximum) return value;
            var length = maximum;
            if (length > 0 && char.IsHighSurrogate(value[length - 1])) length--;
            return value[..length] + "…[display shortened]";
        }
    }
}
