namespace SharpDeps.Cli;

using SharpDeps.Analysis.Contracts.Harness;
using SharpDeps.Analysis.Core.Diagnostics;
using SharpDeps.Analysis.Roslyn;
using SharpDeps.Analysis.Roslyn.Symbols;
using SharpDeps.Index;

public static partial class CliIndexer
{
    private static IndexSnapshot? TryRefreshContent(IndexSnapshot previous, Dictionary<string,InputText> manifest,
        IEnumerable<IndexFile> references, IReadOnlyList<IndexProject> projects, IReadOnlyDictionary<string,long> external,
        string[] changed, List<CliProjectReuse.Cached> builds, Dictionary<string,CliProjectReuse.Cached> cached,
        IReadOnlySet<string> reused, string snapshotId, long generation, List<HarnessProjectVariant> variants,
        SymbolIndex symbols, Dictionary<string,int> offsets, CancellationToken token)
    {
        if (!previous.Projects.Select(p => p.Path).SequenceEqual(projects.Select(p => p.Path))
            || external.Count != previous.ExternalInputs.Count
            || external.Any(e => !previous.ExternalInputs.TryGetValue(e.Key, out var stamp) || stamp != e.Value))
            return null;
        var files = manifest.Values.Select(i => i.File).Concat(references)
            .OrderBy(f => f.RelativePath, StringComparer.Ordinal).ToArray();
        if (files.Length != previous.Files.Count) return null;
        SourceDelta? delta = null;
        var layoutChanged = false;
        var hashes = new Dictionary<string,string>(StringComparer.Ordinal);
        for (var i = 0; i < files.Length; i++)
        {
            var old = previous.Files[i];
            var file = files[i];
            if (file == old || old with { MtimeNs = file.MtimeNs } == file &&
                !changed.Contains(file.RelativePath, StringComparer.Ordinal)) continue;
            if (old with { ContentHash = file.ContentHash, MtimeNs = file.MtimeNs, ByteLength = file.ByteLength,
                    Utf16Length = file.Utf16Length } != file ||
                !changed.Contains(file.RelativePath, StringComparer.Ordinal) ||
                !previous.SourceLayouts!.TryGetValue(file.SourceId, out var layout)) return null;
            layoutChanged |= file.Utf16Length != old.Utf16Length ||
                layout != EvidenceParts.Layout(GraphProjection.LineStarts(manifest[file.RelativePath].Text));
            hashes.Add(file.SourceId, file.ContentHash);
        }
        if (hashes.Count != changed.Length) return null;

        foreach (var build in builds)
        {
            var key = build.Recipe.Variant.VariantKey;
            if (reused.Contains(key))
            {
                if (build.Extraction.Evidence.Any(e => hashes.ContainsKey(e.Evidence.DocumentId))) return null;
                continue;
            }
            var saved = cached[key];
            var expected = CliProjectReuse.Rebind(saved, hashes);
            if (!layoutChanged && ProjectCache.Encode([expected]).AsSpan().SequenceEqual(ProjectCache.Encode([build]))) continue;
            if (changed is not [var path] || builds.Count - reused.Count != 1 || previous.DeferredNodeCount == null ||
                !offsets.TryGetValue(manifest[path].File.SourceId, out var offset)) return null;
            using var timing = PhaseMetrics.Measure("graph.source-delta");
            delta = ProjectSource(previous, manifest[path], offset, saved, build, builds, variants, symbols, token);
            if (delta == null) return null;
            PhaseMetrics.Count("graph.files-replaced", 1);
        }

        var graph = previous.Graph;
        var diagnostics = (graph.Diagnostics ?? []).Where(d => !CliProjectReuse.IsExecutionDiagnostic(d.Code)
            && d.Code != "cli.semanticGraphReused").ToList();
        var extracted = builds.Count - reused.Count;
        diagnostics.Add(new("cli.semanticVariantsLoaded", extracted));
        diagnostics.Add(new("cli.semanticWorkspaceReused", 1));
        diagnostics.Add(new("cli.projectCollectorsExtracted", extracted));
        if (reused.Count > 0) diagnostics.Add(new("cli.projectCollectorsReused", reused.Count));
        foreach (var build in builds)
        {
            var variant = build.Recipe.Variant;
            var code = reused.Contains(variant.VariantKey) ? "cli.projectReused." : "cli.projectExtracted.";
            var owner = manifest.Values.Single(m => m.File.Kind == "project" && PathComparer.Equals(m.AbsolutePath, variant.ProjectPath));
            var selection = graph.Variants.Where(v => v.ProjectId == owner.File.SourceId &&
                v.TargetFramework == variant.TargetFramework && v.Configuration == variant.Configuration).ToArray();
            if (selection.Length != 1) return null;
            diagnostics.Add(new(code + selection[0].Id, 1));
        }
        return RebindContent(previous, files, hashes, snapshotId, generation, diagnostics) with
        {
            Projects = projects, ExternalInputs = external, SourceDelta = delta,
            DeferredNodeCount = previous.DeferredNodeCount + (delta?.NodeChange ?? 0),
            DeferredCodeEdges = previous.DeferredCodeEdges + (delta?.EdgeChange ?? 0),
            SourceLayouts = delta == null ? previous.SourceLayouts : new Dictionary<string,string>(previous.SourceLayouts!)
                { [delta.SourceId] = EvidenceParts.Layout(GraphProjection.LineStarts(manifest[changed[0]].Text)) },
            EditProofs = previous.EditProofs is { } edits
                ? edits with { Files = edits.Files.Where(p => !hashes.ContainsKey(p.Key)).ToDictionary() } : null
        };
    }

    private static IndexSnapshot RebindContent(IndexSnapshot previous, IndexFile[] files,
        Dictionary<string,string> hashes, string snapshotId, long generation, List<HarnessGraphDiagnostic> diagnostics)
    {
        var graph = previous.Graph;
        HarnessLocation? Bind(HarnessLocation? location) =>
            location != null && hashes.TryGetValue(location.SourceId, out var hash)
                ? location with { ContentHash = hash } : location;
        return previous with
        {
            ContentOnly = true, Files = files,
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
