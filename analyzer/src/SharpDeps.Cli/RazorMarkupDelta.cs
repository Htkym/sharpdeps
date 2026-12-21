namespace SharpDeps.Cli;

using System.Security.Cryptography;
using SharpDeps.Analysis.Contracts;
using SharpDeps.Analysis.Core.Identity;
using SharpDeps.Analysis.Roslyn;
using SharpDeps.Analysis.Roslyn.Symbols;
using SharpDeps.Index;

public static partial class CliIndexer
{
    private static bool TryReuseRazorMarkup(IndexSnapshot previous, InputText input,
        Dictionary<string, CliProjectReuse.Cached> projects, Dictionary<string, string> bodies)
    {
        if (input.EncodingName != "utf8" || !input.AbsolutePath.EndsWith(".razor", StringComparison.OrdinalIgnoreCase)
            || previous.Projects.Any(p => p.References.Any(r => !Path.IsPathFullyQualified(r.Path))) ||
            projects.Values.Where(p => p.Recipe.Additional.Contains(input.AbsolutePath, PathComparer)).ToArray()
                is not [var owner] || owner.Recipe.Variant.ErrorDiagnosticCount != 0 ||
            owner.Generated.Any(d => d.GeneratorIdentity != ProjectBuildRecipe.RazorIdentity) ||
            ProjectBuildRecipeCache.SdkRazorCompiler(owner.Recipe.Analyzers) == null)
            return false;

        var markup = previous.Files.SingleOrDefault(f => f.RelativePath == input.File.RelativePath && f.Kind == "razor");
        if (markup == null) return false;
        var checksum = $"#pragma checksum \"{input.AbsolutePath}\" \"{{8829d00f-11b8-4213-878b-770e8597ac16}}\" \"{markup.ContentHash}\"";
        if (owner.Generated.Where(d => bodies[d.ContentHash].StartsWith(checksum, StringComparison.Ordinal)).ToArray()
                is not [var generated] ||
            previous.Files.Where(f => f.ContentHash == generated.ContentHash && f.Kind == IndexFileKinds.GeneratedSource)
                .ToArray() is not [var file] ||
            projects.Values.Any(p => p != owner && p.Extraction.Evidence.Any(e => e.Evidence.DocumentId == file.SourceId || e.Evidence.DocumentId == markup.SourceId)))
            return false;

        var source = input.Text.TrimEnd();
        var end = source.LastIndexOf("</", StringComparison.Ordinal);
        if (end <= 0 || source.IndexOf('>', end) != source.Length - 1) return false;
        var start = source.LastIndexOf('>', end - 1) + 1;
        if (start == 0 || !Safe(source[start..end])) return false;
        var next = source[start..end];
        var body = bodies[generated.ContentHash];
        const string invocation = "__builder.AddMarkupContent(";
        var call = body.LastIndexOf(invocation, StringComparison.Ordinal);
        if (call < 0 || body.IndexOf("#line (", call, StringComparison.Ordinal) >= 0) return false;
        var begin = body.IndexOf(", \"", call, StringComparison.Ordinal);
        if (begin < 0 || !int.TryParse(body.AsSpan(call + invocation.Length, begin - call - invocation.Length), out _))
            return false;
        begin += 3;
        var stop = body.IndexOf("\");", begin, StringComparison.Ordinal);
        if (stop < 0 || !Safe(body[begin..stop])) return false;
        var priorLabel = body[begin..stop];
        var old = string.Concat(input.Text.AsSpan(0, start), priorLabel, input.Text.AsSpan(end));
        if (body.IndexOf(priorLabel, StringComparison.Ordinal) != begin ||
            body.LastIndexOf(priorLabel, StringComparison.Ordinal) != begin ||
            old.IndexOf(priorLabel, StringComparison.Ordinal) != start ||
            old.LastIndexOf(priorLabel, StringComparison.Ordinal) != start) return false;
        var rawLine = source.AsSpan(0, start).Count('\n');
        int[]? oldLines = null, newLines = null;
        if (!Matches(old))
        {
            var lines = source.Split('\n');
            if (rawLine != lines.Length - 1 || !lines[^1].TrimStart().StartsWith('<') ||
                lines.Take(rawLine).Any(line => !Directive(line.Trim()))) return false;
            var alternate = old.ReplaceLineEndings(old.Contains("\r\n", StringComparison.Ordinal) ? "\n" : "\r\n");
            if (!Matches(alternate)) return false;
            oldLines = GraphProjection.LineStarts(alternate);
            newLines = GraphProjection.LineStarts(old);
            if (oldLines.Length != newLines.Length || rawLine >= oldLines.Length) return false;
        }

        bool Matches(string text) => Convert.ToHexStringLower(SHA256.HashData(StrictUtf8.GetBytes(text))) == markup.ContentHash;
        static bool Directive(string text) => text.Length == 0 ||
            !text.Contains('\\') && (text.StartsWith("@using ", StringComparison.Ordinal)
                || text.StartsWith("@page ", StringComparison.Ordinal) || text.StartsWith("@inject ", StringComparison.Ordinal));

        var replacement = checksum[..^65] + input.File.ContentHash + "\"" + body[checksum.Length..begin] + next + body[stop..];
        var bytes = StrictUtf8.GetBytes(replacement);
        var updated = generated with { ContentHash = Convert.ToHexStringLower(SHA256.HashData(bytes)), ByteLength = bytes.Length };
        var delta = next.Length - (stop - begin);
        var generatedLine = body.AsSpan(0, begin).Count('\n');
        var parts = owner.Extraction;
        var evidence = parts.Evidence.ToArray();
        for (var i = 0; i < evidence.Length; i++)
        {
            var fact = evidence[i].Evidence;
            if (fact.DocumentId == markup.SourceId)
            {
                if (fact.PhysicalSpan is not { } raw || fact.SourceContentHash != markup.ContentHash) return false;
                var mapped = Move(raw, true);
                if (mapped.Start + mapped.Length > start || mapped.Length != raw.Length) return false;
                evidence[i] = evidence[i] with { Evidence = fact with
                {
                    SourceContentHash = input.File.ContentHash, PhysicalSpan = mapped
                } };
                continue;
            }
            if (fact.DocumentId != file.SourceId) continue;
            if (fact.PhysicalSpan is not { } span || fact.Snippet != null || fact.SourceContentHash != file.ContentHash)
                return false;
            var shifted = Move(span);
            string Id(PhysicalSpan position) => Identity.EvidenceId(fact.RelationId, fact.Kind, fact.DocumentId,
                $"{position.StartLine}:{position.StartCharacter}:{position.Length}");
            if (Id(span) != fact.Id) return false;
            evidence[i] = evidence[i] with { Evidence = fact with
            {
                Id = Id(shifted), SourceContentHash = updated.ContentHash, PhysicalSpan = shifted
            } };
        }
        var symbols = parts.Symbols with
        {
            Types = parts.Symbols.Types.Select(t => t with { Declarations = t.Declarations.Select(Shift).ToArray() }).ToArray(),
            Members = parts.Symbols.Members.Select(m => m with
            {
                Declarations = m.Declarations.Select(Shift).ToArray(),
                HarnessDeclarations = m.HarnessDeclarations?.Select(Shift).ToArray()
            }).ToArray()
        };
        projects[owner.Recipe.Variant.VariantKey] = owner with
        {
            Rebound = true,
            Generated = owner.Generated.Select(d => d == generated ? updated : d).ToArray(),
            Extraction = parts with { Symbols = symbols, Evidence = evidence }
        };
        bodies[updated.ContentHash] = replacement;
        return true;

        static bool Safe(string value) => value.Length is > 0 and <= 256 && value.All(char.IsLetterOrDigit)
            && value.Any(c => c > 127);

        SymbolDeclarationLocation Shift(SymbolDeclarationLocation location)
        {
            if (location.DocumentId != file.SourceId && location.DocumentId != markup.SourceId) return location;
            var span = Move(location.ToPhysicalSpan(), location.DocumentId == markup.SourceId);
            return location with { Start = span.Start, Length = span.Length,
                StartCharacter = span.StartCharacter, EndCharacter = span.EndCharacter };
        }

        PhysicalSpan Move(PhysicalSpan span, bool raw = false)
        {
            if (raw && oldLines != null && newLines != null)
            {
                var firstShift = newLines[span.StartLine] - oldLines[span.StartLine];
                var lastShift = newLines[span.EndLine] - oldLines[span.EndLine];
                span = span with { Start = span.Start + firstShift, Length = span.Length + lastShift - firstShift };
            }
            var left = raw ? start : begin;
            var right = raw ? end - delta : stop;
            var line = raw ? rawLine : generatedLine;
            var last = span.Start + span.Length;
            if (last <= left) return span;
            if (span.Start >= right) return span with
            {
                Start = span.Start + delta,
                StartCharacter = span.StartCharacter + (span.StartLine == line ? delta : 0),
                EndCharacter = span.EndCharacter + (span.EndLine == line ? delta : 0)
            };
            if (span.Start > left || last < right) throw new InvalidDataException();
            return span with { Length = span.Length + delta, EndCharacter = span.EndCharacter + (span.EndLine == line ? delta : 0) };
        }
    }
}
