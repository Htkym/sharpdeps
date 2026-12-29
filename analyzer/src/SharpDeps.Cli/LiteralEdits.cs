namespace SharpDeps.Cli;

public static partial class CliIndexer
{
    private static bool PlainText(ReadOnlySpan<char> value)
    {
        if (value.ContainsAny('"', '\\', '/')) return false;
        if (!value.ContainsAnyExceptInRange(' ', '~')) return true;
        foreach (var c in value)
            if (c is not (>= ' ' and <= '~' or '、' or '。') && !char.IsLetterOrDigit(c)) return false;
        return true;
    }

    private static string? MaskedHash(string text, int[] ranges)
    {
        if (ranges.Length == 0 || ranges.Length % 2 != 0 || ranges.Length > text.Length) return null;
        var masked = text.ToCharArray();
        for (var i = 0; i < ranges.Length; i += 2)
        {
            int start = ranges[i], width = ranges[i + 1];
            var length = width < 0 ? -width : width;
            if (length < 1 || start < 0 || start > text.Length - length) return null;
            var span = masked.AsSpan(start, length);
            if (width < 0 ? span.ContainsAnyExceptInRange('0', '9') : !PlainText(span)) return null;
            span.Fill('\0');
        }
        return Convert.ToHexStringLower(SHA256.HashData(MemoryMarshal.AsBytes(masked.AsSpan())));
    }

    internal static async Task<CliIndexBuild?> TryReuseLiteralAsync(CliIndexOptions options, IndexReader reader,
        SyncPlan plan, CancellationToken token, Func<IndexSnapshot, Action?>? packageGuard = null)
    {
        if (reader.EditProofs is not { Files: { Count: > 0 } proofs }) return null;
        var files = reader.Files(token).ToArray();
        var hashes = new Dictionary<string,string>(StringComparer.Ordinal);
        foreach (var path in plan.Changed)
        {
            var index = Array.FindIndex(files, f => f.RelativePath == path);
            if (index < 0 || files[index] is not { Kind: "source", Deleted: false } file ||
                !proofs.TryGetValue(file.SourceId, out var proof)) return null;
            var absolute = InsideRoot(options.Root, path);
            var stamp = IncrementalSyncPlanner.Timestamp(absolute);
            var input = await ReadInput(absolute, token);
            if (input.EncodingName != "utf8" || file.Utf16Length is not int size) return null;
            hashes.Add(file.SourceId, input.Hash);
            files[index] = file with
            {
                ContentHash = input.Hash, MtimeNs = stamp, ByteLength = input.Bytes, Utf16Length = input.Text.Length
            };
            if (input.Text.Length != size || MaskedHash(input.Text, proof.Ranges) != proof.Hash) return null;
        }
        var previous = reader.ForSourceEdit(token);
        if (previous.DeferredCodeEdges == null || previous.SourceLayouts is not { } layouts ||
            !hashes.Keys.All(layouts.ContainsKey)) return null;
        Action verify;
        if (previous.StoredPackageBodies.Count == 0 && previous.EditProofs!.PackageInputs.AsSpan().SequenceEqual("[]"u8))
            verify = () => VerifyMembership(options, plan, previous.ExternalInputs, token);
        else if (packageGuard?.Invoke(previous) is { } guard)
            verify = guard;
        else return null;
        var graph = previous.Graph;
        var snapshot = RebindContent(previous, files, hashes, Guid.NewGuid().ToString("N"),
            checked(graph.Generation + 1));
        PhaseMetrics.Count("projects.reused", graph.Variants.Count);
        return new(snapshot, verify)
        {
            SyncMode = "tier1a-local", ChangedPaths = plan.Changed, PreviousSnapshot = previous
        };
    }

    private static IndexSnapshot RebindContent(IndexSnapshot previous, IndexFile[] files,
        Dictionary<string,string> hashes, string snapshotId, long generation, HashSet<string>? extracted = null,
        SourcePartition? delta = null, int[]? lines = null)
    {
        var graph = previous.Graph;
        var diagnostics = (graph.Diagnostics ?? []).Where(d => !CliIndexDiagnostics.IsExecutionDiagnostic(d.Code)
            && d.Code != "cli.semanticGraphReused").ToList();
        var reused = graph.Variants.Count - (extracted?.Count ?? 0);
        if (extracted == null) diagnostics.Add(new("cli.semanticGraphReused", 1));
        else
        {
            diagnostics.Add(new("cli.semanticVariantsLoaded", extracted.Count));
            diagnostics.Add(new("cli.semanticWorkspaceReused", 1));
            diagnostics.Add(new("cli.projectCollectorsExtracted", extracted.Count));
        }
        if (reused > 0) diagnostics.Add(new("cli.projectCollectorsReused", reused));
        foreach (var v in graph.Variants)
            diagnostics.Add(new((extracted?.Contains(v.Id) == true ? "cli.projectExtracted." : "cli.projectReused.") + v.Id, 1));
        HarnessLocation? Bind(HarnessLocation? location) =>
            location != null && hashes.TryGetValue(location.SourceId, out var hash)
                ? location with { ContentHash = hash } : location;
        return previous with
        {
            ContentOnly = true, Files = files, SourcePartition = delta,
            DeferredNodeCount = previous.DeferredNodeCount + (delta?.NodeChange ?? 0),
            DeferredCodeEdges = previous.DeferredCodeEdges + (delta?.EdgeChange ?? 0),
            SourceLayouts = delta == null ? previous.SourceLayouts : new Dictionary<string,string>(previous.SourceLayouts!)
                { [delta.SourceId] = EvidenceParts.Layout(lines!) },
            Graph = graph with
            {
                Generation = generation, SnapshotId = snapshotId,
                Diagnostics = diagnostics.OrderBy(d => d.Code, StringComparer.Ordinal).ToArray(),
                Nodes = graph.Nodes.Select(n => n.Location == null ? n : n with { Location = Bind(n.Location) }).ToArray(),
                SymbolOccurrences = graph.SymbolOccurrences.Select(o => o with
                {
                    Location = Bind(o.Location), Declarations = o.Declarations?.Select(d => Bind(d)!).ToArray()
                }).ToArray()
            }
        };
    }
}
