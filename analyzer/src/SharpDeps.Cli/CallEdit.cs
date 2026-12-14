namespace SharpDeps.Cli;

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SharpDeps.Analysis.Contracts;
using SharpDeps.Analysis.Contracts.Harness;
using SharpDeps.Analysis.Core.Diagnostics;
using SharpDeps.Analysis.Core.Identity;
using SharpDeps.Analysis.Roslyn;
using SharpDeps.Analysis.Roslyn.Evidence;
using SharpDeps.Analysis.Roslyn.Symbols;
using SharpDeps.Index;

public static partial class CliIndexer
{
    internal static async Task<CliIndexBuild?> TryApplyCallAsync(CliIndexOptions options, IndexReader reader, SyncPlan plan,
        CancellationToken token)
    {
        if (reader.EditProofs?.Calls is not { } proof || plan.Changed is not [var path] ||
            options.ProjectPaths is { Count: > 0 } || options.TargetFramework != null ||
            reader.Files(token).FirstOrDefault(f => f.RelativePath == path) is not { Kind: "source", Deleted: false, Utf16Length: { } size } old ||
            !proof.Owners.TryGetValue(old.SourceId, out var owner)) return null;
        var absolute = InsideRoot(options.Root, path);
        var stamp = IncrementalSyncPlanner.Timestamp(absolute);
        var current = await ReadInput(absolute, token);
        var change = current.Text.Length - size;
        if (current.EncodingName != "utf8" || current.HasBom || change != current.Bytes - old.ByteLength ||
            change is > 128 or < -128 || current.Hash == old.ContentHash) return null;
        using var timing = PhaseMetrics.Measure("sync.call");
        try { return MatchCall(); }
        catch (Exception error) when (error is InvalidDataException or JsonException or ArgumentException
            or InvalidOperationException or KeyNotFoundException or OverflowException or EndOfStreamException)
        {
            token.ThrowIfCancellationRequested();
            PhaseMetrics.Decision("sync.call", "unusable");
            return null;
        }

        CliIndexBuild? MatchCall()
        {
            var previous = reader.ForCodeUpdate(token, owner.Project);
            if (previous.DeferredNodeCount == null || previous.SourceLayouts?.ContainsKey(old.SourceId) != true ||
                previous.Projects is not [var project]) return null;
            var tree = owner.Tree;
            if (ProjectCache.Decode(project.BuildCache, token) is not [var cached] ||
                cached.Recipe is not { SupportsLiteralReuse: true, Variant.ErrorDiagnosticCount: 0 } recipe ||
                !PathComparer.Equals(recipe.Variant.ProjectPath, InsideRoot(options.Root, project.Path)) ||
                cached.Generated.Length != recipe.Variant.GeneratedDocumentCount ||
                cached.Generated.Any(g => g.GeneratorIdentity is not (ProjectBuildRecipe.RegexIdentity or ProjectBuildRecipe.RazorIdentity)) ||
                cached.Extraction.Operations is not { StringMethods: { Length: > 0 } methods } op ||
                (uint)tree >= (uint)op.Trees.Length || tree >= recipe.Sources.Length || !PathComparer.Equals(recipe.Sources[tree], absolute) ||
                op.Trees[tree].Calls is not { } sites) return null;
            if (previous.ReboundSources != null) cached = CliProjectReuse.Rebind(cached, previous.ReboundSources);
            var file = old with { ContentHash = current.Hash, Utf16Length = current.Text.Length, ByteLength = current.Bytes, MtimeNs = stamp };
            var input = new InputText(absolute, file, current.Text, false);
            for (int i = 0; i < sites.Length; i++)
            {
                var site = sites[i];
                var cut = checked(site.Start + site.ReceiverLength);
                var suffix = site.Method == null ? "" : "." + site.Method + "()";
                var width = suffix.Length + change;
                if (cut < 0 || width < 0 || cut > current.Text.Length - width || width == 0 && !site.Argument ||
                    site.Method != null && !methods.Any(m => m.Name == site.Method)) continue;
                HarnessTargetSymbol? target = null;
                if (width != 0)
                {
                    if (width < 4 || current.Text[cut] != '.' || !current.Text.AsSpan(cut + width - 2, 2).SequenceEqual("()")) continue;
                    var name = current.Text.Substring(cut + 1, width - 3);
                    if (methods.SingleOrDefault(m => m.Name == name) is not { } member || name == site.Method) continue;
                    target = member;
                }
                var prior = string.Concat(current.Text.AsSpan(0, cut), suffix, current.Text.AsSpan(cut + width));
                if (!SHA256.HashData(Encoding.UTF8.GetBytes(prior)).AsSpan().SequenceEqual(Convert.FromHexString(old.ContentHash))) continue;
                return ProjectCall(options, plan, previous, cached, project, tree, i, input, change, target, token);
            }
            return null;
        }
    }

    private static CliIndexBuild? ProjectCall(CliIndexOptions options, SyncPlan plan, IndexSnapshot previous,
        CliProjectReuse.Cached saved, IndexProject project, int tree, int siteIndex, InputText input, int change,
        HarnessTargetSymbol? target, CancellationToken token)
    {
        var file = input.File;
        var proof = previous.EditProofs!;
        var lines = GraphProjection.LineStarts(input.Text);
        var build = ReplaceCall(saved, tree, siteIndex, file, lines, change, target, proof.Calls!.Profile);
        if (build == null) return null;
        var files = previous.Files.Select(f => f.SourceId == file.SourceId ? file : f).ToArray();
        var symbols = CliProjectReuse.CombineSymbols([build.Extraction.Symbols],
            files.Select(f => new SourceDocument(f.SourceId, f.RelativePath, f.Kind, f.ContentHash, f.ByteLength, null)).ToArray(), 1);
        var info = saved.Recipe.Variant;
        var parent = files.Single(f => f.RelativePath == project.Path);
        var variant = new HarnessProjectVariant(info.VariantKey, parent.SourceId, project.Name,
            info.TargetFramework!, info.Configuration, options.Platform);
        var delta = ProjectSource(previous, input, 0, saved, build, [build], [variant], symbols, token);
        if (delta == null) return null;
        return ReuseSource(options, plan, previous, files, new() { [file.SourceId] = file.ContentHash },
            token, delta, lines, project with { BuildCache = ProjectCache.Encode([build]) });
    }

    private static CliProjectReuse.Cached? ReplaceCall(CliProjectReuse.Cached cached, int tree, int siteIndex,
        IndexFile file, int[] lines, int change, HarnessTargetSymbol? target, string profile)
    {
        var old = cached.Extraction;
        var op = old.Operations!;
        var slice = op.Trees[tree];
        var sites = slice.Calls!;
        var site = sites[siteIndex];
        var first = old.Evidence.Length - op.Trees.Sum(s => s.Additional) - op.Trees.Skip(tree).Sum(s => s.Primary);
        var index = first + site.Index;
        var start = site.Start;
        var cut = start + site.ReceiverLength;
        var limit = cut + (site.Method?.Length + 3 ?? 0);
        var line = Array.BinarySearch(lines, start);
        if (line < 0) line = ~line - 1;
        if (line < 0 || line + 1 < lines.Length && limit + change >= lines[line + 1] ||
            sites.Where((_, j) => j != siteIndex).Any(s => s.Start <= limit && s.Start + s.ReceiverLength >= cut))
            return null;
        var source = file.SourceId;
        if (slice.Primary == 0 || (uint)first >= (uint)old.Evidence.Length || old.Evidence[first].Evidence.DocumentId != source) return null;
        var edits = new List<CollectedEvidence>(old.Evidence.Length + 1);
        var diff = site.Method == null ? 1 : target == null ? -1 : 0;
        if (index < first || index > first + slice.Primary || site.Method != null &&
            (index >= first + slice.Primary || old.Evidence[index] is not
                { TargetIsExternal: true, Producer: "roslyn-operation", Evidence.Kind: "calls", Evidence.PhysicalSpan: { } current } call ||
            call.TargetSymbol?.Name != site.Method || current.Start != start || current.Length != limit - start ||
            call.Evidence.DocumentId != source)) return null;
        var owner = site.Method != null ? old.Evidence[index] : old.Evidence.Skip(first).Take(site.Index)
            .LastOrDefault(r => r.Producer == "roslyn-operation" && r.Evidence.DocumentId == source &&
                r.Evidence.Kind == "calls" && r.Evidence.PhysicalSpan is { } span && span.Start < start && span.Start + span.Length > limit);
        if (owner?.Evidence.SourceTypeId is not { } type) return null;
        for (int i = 0; i < old.Evidence.Length; i++)
        {
            var row = old.Evidence[i];
            var e = row.Evidence;
            if (e.DocumentId != source) { edits.Add(row); continue; }
            if (e.PhysicalSpan is not { } p || e.MappedLocation != null || row.HttpGetDeclaration != null ||
                row.Producer is not ("roslyn-declaration" or "roslyn-operation" or "roslyn-endpoint")) return null;
            var span = Move(p);
            var id = Identity.EvidenceId(e.RelationId, e.Kind, source, row.Producer == "roslyn-endpoint"
                ? $"{span.Start}:{span.Length}" : $"{span.StartLine}:{span.StartCharacter}:{span.Length}");
            if (i != index || site.Method == null)
                edits.Add(row with { Evidence = e with { Id = id, PhysicalSpan = span, SourceContentHash = file.ContentHash } });
        }
        if (target != null)
        {
            var length = limit + change - start;
            var column = start - lines[line];
            var relation = Identity.RelationId("symbolResolved", type, target.LegacyTypeId, profile);
            var id = Identity.EvidenceId(relation, "calls", source, $"{line}:{column}:{length}");
            var record = owner.Evidence with
            {
                Id = id, RelationId = relation, TargetEntityId = target.LegacyTypeId, TargetTypeId = target.LegacyTypeId,
                TargetMemberId = target.LegacyMemberId, PhysicalSpan = new(start, length, line, column, line, column + length),
                SourceContentHash = file.ContentHash
            };
            edits.Insert(index, new(record, owner.SourceVariantId, owner.SourceNamespaceId, null, null, true,
                owner.CanonicalSourceMemberId, target.LegacyMemberId, TargetSymbol: target, Producer: "roslyn-operation"));
        }
        var tables = old.Symbols;
        var calls = sites.Select((s, i) => i == siteIndex ? s with { Method = target?.Name } : s with
        {
            Start = s.Start >= limit ? s.Start + change : s.Start, Index = i > siteIndex ? s.Index + diff : s.Index
        }).ToArray();
        var parts = op.Trees.ToArray();
        parts[tree] = slice with { Calls = calls, Primary = slice.Primary + diff };
        var bits = cached.Recipe.BindingFilter?.ToArray();
        if (bits != null && target != null) ProjectBuildRecipe.CheckBinding(bits, target.Name, add: true);
        return cached with
        {
            Recipe = cached.Recipe with { BindingFilter = bits },
            Extraction = old with
            {
                Symbols = tables with
                {
                    Types = tables.Types.Select(t => t with { Declarations = Shift(t.Declarations) }).ToArray(),
                    Members = tables.Members.Select(m => m with
                    {
                        Declarations = Shift(m.Declarations),
                        HarnessDeclarations = m.HarnessDeclarations == null ? null : Shift(m.HarnessDeclarations)
                    }).ToArray()
                },
                Evidence = edits.ToArray(), Operations = op with { Trees = parts, Layout = null }
            }
        };

        PhysicalSpan Move(PhysicalSpan p)
        {
            if (p.Start >= limit) return p with
            {
                Start = p.Start + change,
                StartCharacter = p.StartLine == line ? p.StartCharacter + change : p.StartCharacter,
                EndCharacter = p.EndLine == line ? p.EndCharacter + change : p.EndCharacter
            };
            if (p.Start + p.Length <= cut) return p;
            return p with { Length = p.Length + change, EndCharacter = p.EndLine == line ? p.EndCharacter + change : p.EndCharacter };
        }

        SymbolDeclarationLocation[] Shift(IReadOnlyList<SymbolDeclarationLocation> declarations) => declarations.Select(d =>
        {
            if (d.DocumentId != source) return d;
            var p = Move(d.ToPhysicalSpan());
            return d with { Start = p.Start, Length = p.Length, StartCharacter = p.StartCharacter, EndCharacter = p.EndCharacter };
        }).ToArray();
    }
}
