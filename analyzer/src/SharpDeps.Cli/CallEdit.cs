namespace SharpDeps.Cli;

using System.Security.Cryptography;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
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
        catch (Exception error) when (UnusableEdit(error))
        {
            token.ThrowIfCancellationRequested();
            PhaseMetrics.Decision("sync.call", "unusable");
            return null;
        }

        CliIndexBuild? MatchCall()
        {
            var previous = reader.ForCodeUpdate(token, owner.Project);
            if (SourceProject(previous, options.Root, old.SourceId, token) is not (var project, var cached)) return null;
            var tree = owner.Tree;
            var recipe = cached.Recipe;
            if (cached.Extraction.Operations is not { StringMethods: { Length: > 0 } methods } op ||
                (uint)tree >= (uint)op.Trees.Length || tree >= recipe.Sources.Length || !PathComparer.Equals(recipe.Sources[tree], absolute) ||
                op.Trees[tree].Calls is not { } sites) return null;
            var file = old with { ContentHash = current.Hash, Utf16Length = current.Text.Length, ByteLength = current.Bytes, MtimeNs = stamp };
            var input = new InputText(absolute, file, current.Text, false);
            for (int i = 0; i < sites.Length; i++)
            {
                var site = sites[i];
                var cut = checked(site.Start + site.ReceiverLength);
                var suffix = site.Method == null ? "" : "." + site.Method + "()";
                var width = suffix.Length + change;
                if (cut < 0 || width < 0 || cut > current.Text.Length - width || width == 0 && site.Kind != CallSiteKind.Argument ||
                    site.Method != null && !methods.Any(m => m.Name == site.Method)) continue;
                HarnessTargetSymbol? target = null;
                var append = site.IsReturn;
                if (append && (site.Method != null || width < 4 || current.Text[cut] != '.')) continue;
                if (!append && width != 0)
                {
                    if (width < 4 || current.Text[cut] != '.' || !current.Text.AsSpan(cut + width - 2, 2).SequenceEqual("()")) continue;
                    var name = current.Text.Substring(cut + 1, width - 3);
                    if (methods.SingleOrDefault(m => m.Name == name &&
                        m.CanonicalSignature.StartsWith($"M:System.String.{name}|", StringComparison.Ordinal)) is not { } member || name == site.Method) continue;
                    target = member;
                }
                var prior = string.Concat(current.Text.AsSpan(0, cut), suffix, current.Text.AsSpan(cut + width));
                if (!SHA256.HashData(Encoding.UTF8.GetBytes(prior)).AsSpan().SequenceEqual(Convert.FromHexString(old.ContentHash))) continue;
                FieldRead? field = null;
                if (append)
                {
                    target = ResolveTransform(current.Text.Substring(cut, width), site.Kind, methods, cached.Extraction, file.SourceId, out field);
                    if (target == null) return null;
                }
                return ProjectCall(options, plan, previous, cached, project, tree, i, input, change, target, field, token);
            }
            return null;
        }
    }

    private sealed record FieldRead(HarnessTargetSymbol Target, int Offset, int Length);

    private static HarnessTargetSymbol? ResolveTransform(string suffix, CallSiteKind kind, HarnessTargetSymbol[] methods,
        CliProjectReuse.Extraction old, string source, out FieldRead? field)
    {
        field = null;
        if (suffix.AsSpan().ContainsAny("\r\n\u0085\u2028\u2029") || suffix[^1] != ')' ||
            SyntaxFactory.ParseExpression("s" + suffix) is not InvocationExpressionSyntax
            {
                ContainsDiagnostics: false, ContainsDirectives: false,
                Expression: MemberAccessExpressionSyntax { Expression: IdentifierNameSyntax, Name: IdentifierNameSyntax name } member
            } call || !member.IsKind(SyntaxKind.SimpleMemberAccessExpression)) return null;
        var parameters = new List<string>();
        foreach (var argument in call.ArgumentList.Arguments)
        {
            if (argument.NameColon != null || argument.RefKindKeyword.RawKind != 0) return null;
            if (argument.Expression is LiteralExpressionSyntax literal)
            {
                if (literal.Token.IsKind(SyntaxKind.StringLiteralToken)) parameters.Add("System.String");
                else if (literal.Token.IsKind(SyntaxKind.CharacterLiteralToken)) parameters.Add("System.Char");
                else if (literal.Token.Value is int && !literal.Token.Text.AsSpan().ContainsAnyExceptInRange('0', '9'))
                    parameters.Add("System.Int32");
                else return null;
            }
            else if (kind == CallSiteKind.ReturnWithComparison && field == null && argument.Expression is MemberAccessExpressionSyntax
                     { Expression: IdentifierNameSyntax { Identifier.ValueText: nameof(StringComparison) }, Name: IdentifierNameSyntax value } read &&
                read.IsKind(SyntaxKind.SimpleMemberAccessExpression) && old.Evidence.FirstOrDefault(e => e.Evidence.DocumentId == source &&
                    e is { TargetIsExternal: true, Access: "read", TargetSymbol.Kind: "field" } &&
                    e.TargetSymbol.CanonicalSignature.StartsWith($"F:System.StringComparison.{value.Identifier.ValueText}|", StringComparison.Ordinal))
                    ?.TargetSymbol is { } comparison)
            {
                parameters.Add("System.StringComparison");
                field = new(comparison, read.SpanStart - 1, read.Span.Length);
            }
            else return null;
        }
        var args = parameters.Count == 0 ? "" : $"({string.Join(',', parameters)})";
        var signature = $"M:System.String.{name.Identifier.ValueText}{args}|";
        var target = methods.SingleOrDefault(m => m.CanonicalSignature.StartsWith(signature, StringComparison.Ordinal));
        if (target == null || field != null && field.Target.AssemblyIdentity != target.AssemblyIdentity) return null;
        return old.Evidence.Any(e => e.Evidence.DocumentId == source && e.TargetIsExternal && e.TargetSymbol == target)
            ? target : null;
    }

    private static CliIndexBuild? ProjectCall(CliIndexOptions options, SyncPlan plan, IndexSnapshot previous,
        CliProjectReuse.Cached saved, IndexProject project, int tree, int siteIndex, InputText input, int change,
        HarnessTargetSymbol? target, FieldRead? field, CancellationToken token)
    {
        var file = input.File;
        var proof = previous.EditProofs!;
        var lines = GraphProjection.LineStarts(input.Text);
        var added = new List<CollectedEvidence>();
        var build = ReplaceCall(saved, tree, siteIndex, file, lines, change, target, proof.Calls!.Profile, field, added);
        if (build == null) return null;
        var files = previous.Files.Select(f => f.SourceId == file.SourceId ? file : f).ToArray();
        var symbols = CliProjectReuse.CombineSymbols([build.Extraction.Symbols],
            files.Select(f => new SourceDocument(f.SourceId, f.RelativePath, f.Kind, f.ContentHash, f.ByteLength, null)).ToArray(), 1);
        var info = saved.Recipe.Variant;
        var parent = files.Single(f => f.RelativePath == project.Path);
        var variant = new HarnessProjectVariant(info.VariantKey, parent.SourceId, project.Name,
            info.TargetFramework!, info.Configuration, options.Platform);
        SourceDelta? delta;
        if (added.Count == 0)
            delta = ProjectSource(previous, input, 0, saved, build, [build], [variant], symbols, token);
        else
        {
            var graph = previous.Graph;
            var span = added[0].Evidence.PhysicalSpan!;
            var member = added[0].CanonicalSourceMemberId ?? added[0].Evidence.SourceMemberId;
            var selection = symbols with
            {
                Namespaces = [], Members = symbols.Members.Where(m => m.Id == member).ToArray(),
                Types = symbols.Types.Where(t => t.Id == added[0].Evidence.SourceTypeId).ToArray()
            };
            var view = HarnessGraphProjector.Project(options.WorkspaceUuid, graph.SnapshotId, graph.Generation,
                graph.Coverage, [variant], selection, added, new(0, 0, 0, 0), token);
            if (view.Edges.Count != added.Count || view.Diagnostics is { Count: > 0 }) return null;
            delta = new(file.SourceId, input.Text.Length, 0, view.Edges.ToArray(), [], [], [])
            {
                Resize = new(span.Start + span.Length - change, 0, change)
            };
        }
        if (delta == null) return null;
        return ReuseSource(options, plan, previous, files, new() { [file.SourceId] = file.ContentHash },
            token, delta, lines, project with { BuildCache = ProjectCache.Encode([build]) });
    }

    private static CliProjectReuse.Cached? ReplaceCall(CliProjectReuse.Cached cached, int tree, int siteIndex,
        IndexFile file, int[] lines, int change, HarnessTargetSymbol? target, string profile, FieldRead? field,
        List<CollectedEvidence> added)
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
        var append = site.IsReturn;
        var diff = field != null ? 2 : site.Method == null ? 1 : target == null ? -1 : 0;
        if (index < first || index > first + slice.Primary || site.Method != null &&
            (index >= first + slice.Primary || old.Evidence[index] is not
                { TargetIsExternal: true, Producer: "roslyn-operation", Evidence.Kind: "calls", Evidence.PhysicalSpan: { } current } call ||
            call.TargetSymbol?.Name != site.Method || current.Start != start || current.Length != limit - start ||
            call.Evidence.DocumentId != source)) return null;
        if (append && (index >= first + slice.Primary || old.Evidence[index] is not
                { Producer: "roslyn-operation", Evidence: { Kind: "calls", Confidence: "resolved", PhysicalSpan: { } receiver } } original ||
            original.Evidence.DocumentId != source || receiver.Start != start || receiver.Length != site.ReceiverLength ||
            receiver.StartLine != line || receiver.EndLine != line ||
            index + 1 < first + slice.Primary &&
                old.Evidence[index + 1].Evidence.PhysicalSpan?.Start < cut)) return null;
        var owner = append || site.Method != null ? old.Evidence[index] : old.Evidence.Skip(first).Take(site.Index)
            .LastOrDefault(r => r.Producer == "roslyn-operation" && r.Evidence.DocumentId == source &&
                r.Evidence.Kind == "calls" && r.Evidence.PhysicalSpan is { } span && span.Start < start && span.Start + span.Length > limit);
        if (owner?.Evidence.SourceTypeId is not { } type) return null;
        var moved = Relocate(old, file, new(cut, limit - cut, change), line, edits, site.Method == null ? -1 : index);
        if (moved == null) return null;
        if (target != null)
        {
            Insert(index, "calls", target, start, limit + change - start);
            if (field != null) Insert(index + 2, "memberAccess", field.Target, cut + field.Offset, field.Length);
        }
        var calls = sites.Select((s, i) => i == siteIndex ? s with { Method = target?.Name } : s with
        {
            Start = s.Start >= limit ? s.Start + change : s.Start, Index = i > siteIndex ? s.Index + diff : s.Index
        }).Where((_, i) => !append || i != siteIndex).ToArray();

        var parts = op.Trees.ToArray();
        parts[tree] = slice with { Calls = calls, Primary = slice.Primary + diff };
        var bits = cached.Recipe.BindingFilter?.ToArray();
        if (bits != null && target != null) ProjectBuildRecipe.CheckBinding(bits, target.Name, add: true);
        if (bits != null && field != null)
        {
            ProjectBuildRecipe.CheckBinding(bits, nameof(StringComparison), add: true);
            ProjectBuildRecipe.CheckBinding(bits, field.Target.Name, add: true);
        }
        return cached with
        {
            Recipe = cached.Recipe with { BindingFilter = bits },
            Extraction = old with { Symbols = moved, Evidence = edits.ToArray(), Operations = op with { Trees = parts, Layout = null } }
        };

        void Insert(int position, string kind, HarnessTargetSymbol symbol, int offset, int length)
        {
            var column = offset - lines[line];
            var relation = Identity.RelationId("symbolResolved", type, symbol.LegacyTypeId, profile);
            var id = Identity.EvidenceId(relation, kind, source, $"{line}:{column}:{length}");
            var record = owner.Evidence with
            {
                Id = id, RelationId = relation, Kind = kind, TargetEntityId = symbol.LegacyTypeId, TargetTypeId = symbol.LegacyTypeId,
                TargetMemberId = symbol.LegacyMemberId, PhysicalSpan = new(offset, length, line, column, line, column + length),
                SourceContentHash = file.ContentHash
            };
            var row = new CollectedEvidence(record, owner.SourceVariantId, owner.SourceNamespaceId, null, null, true,
                owner.CanonicalSourceMemberId, symbol.LegacyMemberId, Access: kind == "calls" ? null : "read",
                TargetSymbol: symbol, Producer: "roslyn-operation");
            edits.Insert(position, row);
            if (append) added.Add(row);
        }
    }

    private static CliProjectReuse.Symbols? Relocate(CliProjectReuse.Extraction old, IndexFile file, TextResize edit,
        int line, List<CollectedEvidence> edits, int removedIndex = -1)
    {
        var source = file.SourceId;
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
            if (i != removedIndex)
                edits.Add(row with { Evidence = e with { Id = id, PhysicalSpan = span, SourceContentHash = file.ContentHash } });
        }
        var tables = old.Symbols;
        return tables with
        {
            Types = tables.Types.Select(t => t with { Declarations = Shift(t.Declarations) }).ToArray(),
            Members = tables.Members.Select(m => m with
            {
                Declarations = Shift(m.Declarations),
                HarnessDeclarations = m.HarnessDeclarations == null ? null : Shift(m.HarnessDeclarations)
            }).ToArray()
        };

        PhysicalSpan Move(PhysicalSpan p)
        {
            var next = edit.Move(new(p.Start, p.Length));
            if (next.Start == p.Start && next.Length == p.Length) return p;
            var displacement = next.Start - p.Start;
            return p with
            {
                Start = next.Start, Length = next.Length,
                StartCharacter = p.StartCharacter + (p.StartLine == line ? displacement : 0),
                EndCharacter = p.EndCharacter + (p.EndLine == line ? displacement + next.Length - p.Length : 0)
            };
        }

        SymbolDeclarationLocation[] Shift(IReadOnlyList<SymbolDeclarationLocation> declarations) => declarations.Select(d =>
        {
            if (d.DocumentId != source) return d;
            var p = Move(d.ToPhysicalSpan());
            return d with { Start = p.Start, Length = p.Length, StartCharacter = p.StartCharacter, EndCharacter = p.EndCharacter };
        }).ToArray();
    }
}
