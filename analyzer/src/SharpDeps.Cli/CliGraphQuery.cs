namespace SharpDeps.Cli;

using SharpDeps.Mcp;
using Microsoft.Data.Sqlite;

internal sealed partial class CliArguments
{
    internal string GraphTool => Command switch { "sync" => "status", "check" or "check-docs" => "check_docs", _ => Command };

    internal static CliArguments Comparison(JsonElement input)
    {
        var mode = input.GetProperty("mode").GetString()!;
        var args = new List<string> { mode == "change_impact" ? "impact" : mode, "--json" };
        foreach (var field in input.EnumerateObject())
        {
            if (field.Name == "mode") continue;
            if (field.Name == "edgeKinds")
            {
                foreach (var edge in field.Value.EnumerateArray()) args.AddRange(["--edge-kind", edge.GetString()!]);
                continue;
            }
            args.Add(field.Name == "maxChars" ? "--max-chars" : "--" + field.Name);
            args.Add(field.Value.ToString());
        }
        return Parse([.. args]);
    }

    internal JsonElement GraphRequest()
    {
        var input = new Dictionary<string, object>();
        if (Has("impact"))
        {
            input["mode"] = "impact";
            if (Get("git-diff") is { } reference) input["gitDiff"] = reference;
            if (Many("symbol") is { } symbols) input["symbols"] = symbols;
        }
        else if (Get("symbol") is { } symbol) input["symbol"] = symbol;
        if (Many("checks") is { } checks)
            input["checks"] = checks.SelectMany(value => value.Split(',', StringSplitOptions.TrimEntries));
        else if (Command == "check" && !Has("policy")) input["checks"] = new[] { "docs", "cycles", "di", "routes" };
        if (Get("policy") is { } path) input["policy"] = path;
        foreach (var (option, property) in new[] { ("scope", "scope"),
            ("path-prefix", "pathPrefix"), ("direction", "direction"), ("to", "to") })
            if (Get(option) is { } value) input[property] = value;
        foreach (var (option, property) in new[] { ("query", "queries"), ("target", "targets"), ("edge-kind", "edgeKinds"),
            ("exclude-prefix", "excludePrefixes") })
            if (Many(option) is { } items) input[property] = items;
        foreach (var (option, property) in new[] { ("limit", "limit"), ("depth", "depth"), ("max-chars", "maxChars"),
            ("start-line", "startLine"), ("end-line", "endLine") })
            if (Has(option)) input[property] = Number(option, 0, 1, int.MaxValue);
        foreach (var (option, property) in new[] { ("include-tests", "includeTests"), ("include-body", "includeBody"),
            ("include-diagnostics", "includeDiagnostics"),
            ("include-generated", "includeGenerated"), ("check-unlinked-public-types", "checkUnlinkedPublicTypes") })
            if (Has(option)) input[property] = true;
        var result = JsonSerializer.SerializeToElement(input);
        if (Command != "sync" && !Has("map"))
            McpQueryAdapter.ValidateArguments(GraphTool, result);
        return result;
    }
}

public static partial class CliApplication
{
    internal static async Task<int> McpAsync(string[] args, TextWriter error, CancellationToken token, ReadOnlyMemory<byte> prefix = default, bool modern = false,
        Func<(ReadOnlyMemory<byte>, bool)>? receive = null)
    {
        try
        {
            var host = CliArguments.Parse(args);
            var workspace = CliWorkspace.Resolve(host);
            using var session = new IndexToolSession(workspace.IndexPath, workspace.OverlayPath);
            var listening = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var pending = new Lazy<Task<CliCoordinator?>>(() => Task.Run(() => StartMcpOwner(host, workspace, session, listening), token));
            var analysis = new Lazy<AnalysisSession>(() => new(host, workspace));
            try
            {
                await using var adapter = new McpQueryAdapter((tool, input, ct) =>
                    CallAsync(host, workspace, tool, input, ct, session, pending, analysis));
                if (!host.Has("trusted") || !File.Exists(workspace.IndexPath))
                    return await McpHost.RunAsync(adapter, token, prefix, modern, receive: receive);
                var preparation = Task.Run(async () =>
                {
                    var owner = workspace.WorktreeReadonly ? null : pending.Value;
                    try
                    {
                        var uuid = CliWorkspaceState.Open(workspace.BaseRoot, false).WorkspaceUuid;
                        if (session.Prepare(uuid, token, warmup: true) is { } name)
                            await McpHost.PrepareImpactAsync(adapter, name, token);
                        if (owner != null) await Task.WhenAny(owner, listening.Task);
                    }
                    catch (Exception ex) when (ex is not OutOfMemoryException and not OperationCanceledException)
                    { PhaseMetrics.Decision("query.prepare","deferred"); }
                }, token);
                try { return await McpHost.RunAsync(adapter, token, prefix, modern, preparation, receive); }
                finally { await preparation; }
            }
            finally
            {
                if (analysis.IsValueCreated) analysis.Value.Dispose();
                if (pending.IsValueCreated && await pending.Value is { } owner) await owner.DisposeAsync();
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return 130; }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            var failure = GraphFailure(ex);
            await error.WriteLineAsync(failure.Code);
            return failure.ExitCode;
        }
    }

    private static CliCoordinator? StartMcpOwner(CliArguments host, CliWorkspace workspace, IndexToolSession session,
        TaskCompletionSource listening)
    {
        if (!host.Has("trusted") || workspace.WorktreeReadonly ||
            !host.Has("allow-mutations") && !File.Exists(workspace.IndexPath)) return null;
        try
        {
            var update = McpSelection(workspace, false);
            if (File.Exists(workspace.IndexPath))
            {
                var id = CliWorkspaceState.Open(workspace.Root, false).WorkspaceUuid;
                try
                {
                    using var saved = IndexReader.Open(workspace.IndexPath, id);
                    if (saved.OptionsHash != IncrementalSyncPlanner.OptionsHash(update.Options with { WorkspaceUuid = id },
                        workspace.Root, update.Options.Target)) return null;
                }
                catch (IndexStoreException error) when (error.Code == "INDEX_NO_SNAPSHOT" && host.Has("allow-mutations")) { }
            }
            var writer = OpenWriter(update.Options);
            CliCoordinator owner;
            try { owner = new CliCoordinator(writer, queries: session); }
            catch { writer.Dispose(); throw; }
            listening.SetResult();
            owner.StartWatch(WithWorkspace(update, writer.WorkspaceUuid), WatchResync);
            return owner;
        }
        catch (CliFailure error) when (error.Code is "TARGET_INVALID" or "TARGET_AMBIGUOUS") { return null; }
        catch (IndexStoreException error) when (error.Code is "INDEX_BUSY" or "INDEX_NO_SNAPSHOT") { return null; }
    }

    private static async Task PrepareFirstImpactAsync(CliArguments host, CliWorkspace workspace, IndexToolSession session,
        Guid id, CancellationToken token)
    {
        try
        {
            if (session.Prepare(id, token, warmup: true) is not { } symbol) return;
            await using var adapter = new McpQueryAdapter((tool, input, ct) => CallAsync(host, workspace, tool, input, ct, session));
            await McpHost.PrepareImpactAsync(adapter, symbol, token);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        { PhaseMetrics.Decision("query.prepare", "deferred"); }
    }

    private static CoordinatorUpdate McpSelection(CliWorkspace workspace, bool full)
    {
        var update = CoordinatorUpdate.Parse(CliArguments.Parse(["sync", "--trusted"]),
            workspace.Root, workspace.IndexPath, Guid.Empty);
        return update with { Full = full };
    }

    private static async Task<string> UpdateResidentAsync(CliArguments host, CliCoordinator owner, CliWorkspace workspace,
        bool full, CancellationToken token, IndexToolSession? session = null)
    {
        var update = WithWorkspace(McpSelection(workspace, full), owner.Owner.WorkspaceUuid);
        var reply = await owner.UpdateAsync(update, "mcp", token);
        if (reply.ErrorCode is { } code) throw new CliFailure(code, ExitFor(code));
        if (reply.Result?.UpdateMode == "tier2-full" && session != null)
            await PrepareFirstImpactAsync(host, workspace, session, owner.Owner.WorkspaceUuid, token);
        return SyncText(reply.Result!);
    }

    internal static async Task<(string Text, bool Error)> CallAsync(CliArguments host, CliWorkspace workspace,
        string tool, JsonElement input, CancellationToken token, IndexToolSession? session = null, Lazy<Task<CliCoordinator?>>? pending = null,
        Lazy<AnalysisSession>? analysis = null)
    {
        try
        {
            token.ThrowIfCancellationRequested();
            if (ToolError(host, workspace, tool, input) is { } blocked) throw blocked;
            if (tool == "sync")
            {
                if (input.TryGetProperty("checkOnly", out var check) && check.GetBoolean()) tool = "status";
                else
                {
                    var full = input.TryGetProperty("full", out var value) && value.GetBoolean();
                    if (pending != null && await pending.Value is { } writer)
                        return (await UpdateResidentAsync(host, writer, workspace, full, token, session), false);
                    using var output = new StringWriter();
                    var exit = await RunAsync(["sync", "--root", workspace.Root,
                        .. workspace.WorktreeReadonly ? Array.Empty<string>() : new[] { "--index", workspace.IndexPath },
                        "--trusted", "--quiet", .. full ? new[] { "--full" } : Array.Empty<string>()], output, TextWriter.Null, token);
                    return (output.ToString().Trim(), exit != 0);
                }
            }
            var trusted = host.Has("trusted");
            if (tool == "relations" && input.TryGetProperty("mode", out var mode) &&
                mode.GetString() is "context_pack" or "change_impact" or "diff")
            {
                var query = CliArguments.Comparison(input);
                if (analysis != null) return (analysis.Value.Run(query, token), false);
                using var single = new AnalysisSession(host, workspace);
                return (single.Run(query, token), false);
            }
            if (tool == "check_docs" && input.TryGetProperty("policy", out var policy))
            {
                var report = PolicyChecks.Run(workspace, policy.GetString()!, trusted, token);
                return (report.Render(true), report.ExitCode == 4);
            }
            if (trusted && !workspace.WorktreeReadonly && (tool == "check_docs"
                || tool == "locate" && input.TryGetProperty("scope", out var scope) && scope.GetString() == "docs"))
            {
                if (pending?.IsValueCreated == true && await pending.Value is { } owner)
                    await UpdateResidentAsync(host, owner, workspace, false, token);
                else await IncrementalSyncPlanner.SyncMarkdownAsync(workspace.Root, workspace.IndexPath, token);
            }
            var uuid = CliWorkspaceState.Open(workspace.BaseRoot, false).WorkspaceUuid;
            if (host.Has("map"))
            {
                using var reader = IndexReader.Open(workspace.IndexPath, uuid, token);
                return (Map(reader.MapSnapshot(workspace.OverlayPath, token)), false);
            }
            var request = new QueryRequest(uuid,input,trusted,workspace.WorktreeReadonly);
            var diagnostics = tool == "inspect" && input.TryGetProperty("includeDiagnostics", out var include) && include.GetBoolean();
            var shared = diagnostics && pending?.IsValueCreated == true
                ? (await pending.Value.WaitAsync(token))?.SemanticSession : null;
            using var local = diagnostics && shared == null ? new CliSemanticSession() : null;
            if (diagnostics)
                request = request with { Diagnostics = new DirtyDiagnosticEvaluator(workspace, uuid, shared ?? local!, token).Evaluate };
            if (tool == "relations" && input.TryGetProperty("gitDiff", out var git))
            {
                if (host.Command == "mcp" && !trusted) throw new CliFailure("WORKSPACE_UNTRUSTED", 5);
                request = request with { GitDiff = reader => GitDiffSeedExtractor.Extract(reader, workspace.Root, git.GetString()!, token) };
            }
            var text = session is null
                ? IndexTools.Query(workspace.Root, workspace.IndexPath, tool, request, host.Has("json"), token, workspace.OverlayPath)
                : session.Query(workspace.Root, tool, request, host.Has("json"), token);
            return (text, false);
        }
        catch (Exception error) when (host.Command == "mcp" && error is not OutOfMemoryException and not OperationCanceledException)
        {
            return (Message(GraphFailure(error).Code, error), true);
        }
    }

    private static string Map(IndexSnapshot snapshot)
    {
        var graph = snapshot.Graph;
        var nodes = graph.Nodes.Index().ToDictionary(x => x.Item.Id, x => x.Index);
        var occurrences = graph.SymbolOccurrences.Index().ToDictionary(x => x.Item.Id, x => x.Index);
        var variants = graph.Variants.Index().ToDictionary(x => x.Item.Id, x => x.Index);
        var files = snapshot.Files.Where(f => !f.Deleted).ToArray();
        var paths = files.Index().ToDictionary(x => x.Item.SourceId, x => x.Index);
        object? Location(HarnessLocation? value)
            => value is { RawSpan: { } span } && paths.TryGetValue(value.SourceId, out var file)
                && value.ContentHash == files[file].ContentHash ? new { file, span.Start, span.Length } : null;

        return JsonSerializer.Serialize(new
        {
            graph.WorkspaceId, graph.SnapshotId, graph.Generation, graph.Coverage,
            variants = graph.Variants.Select(v => new { v.Id, v.ProjectId, v.TargetFramework, v.Configuration }),
            files = files.Select(f => new { f.SourceId, relativePath = f.IsStored ? null : f.RelativePath, f.ContentHash }),
            nodes = graph.Nodes.Select(n => new { n.Id, n.Kind, n.Name, n.ParentId, n.Signature, location = Location(n.Location) }),
            occurrences = graph.SymbolOccurrences.Select(o => new
            {
                o.Id, symbol = nodes[o.LogicalSymbolId], variant = variants[o.VariantId],
                declarations = (o.Declarations ?? (o.Location == null ? [] : [o.Location])).Select(Location).OfType<object>()
            }),
            edges = graph.Edges.Select(e => new
            {
                e.Id, source = nodes[e.SourceNodeId], target = nodes[e.TargetNodeId],
                sourceOccurrence = e.SourceOccurrenceId is { } source ? occurrences[source] : (int?)null,
                targetOccurrence = e.TargetOccurrenceId is { } target ? occurrences[target] : (int?)null,
                variant = e.VariantId is { } variant ? variants[variant] : (int?)null,
                e.Kind, e.Certainty, e.Producer, evidence = Location(e.Evidence)
            })
        }, Json);
    }
}
