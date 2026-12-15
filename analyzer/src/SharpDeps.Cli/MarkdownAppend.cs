namespace SharpDeps.Cli;

using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using SharpDeps.Analysis.Contracts;
using SharpDeps.Analysis.Contracts.Harness;
using SharpDeps.Analysis.Core.Diagnostics;
using SharpDeps.Analysis.Core.Identity;
using SharpDeps.Analysis.Markdown;
using SharpDeps.Index;
using Syntamark;

public static partial class CliIndexer
{
    internal static Task<PreparedAppend?>? PrepareAppendAsync(CliIndexOptions options, CancellationToken token)
    {
        if (options.MetricsDirectory is not null || SolutionFilterTarget.IsFilter(options.Target) ||
            options.Plan is not { MarkdownOnly: true, Changed: [var relative], Previous: { PendingDocument: not null } previous } plan ||
            previous.PreparedPath != relative || previous.Generation != plan.Generation) return null;
        var path = InsideRoot(options.Root, relative);
        if (!plan.Inputs.Contains(path, StringComparer.Ordinal)) return null;
        return Task.Run(() =>
        {
            try { return PrepareAppend(options.WorkspaceUuid, previous, relative, path, null, token); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or OperationCanceledException
                or CliIndexException or InvalidOperationException or ArgumentException or IndexStoreException)
            { return null; }
        });
    }

    internal static CliIndexBuild? TryBuildAppend(CliIndexOptions options, IndexWriter writer, CancellationToken token)
    {
        if (options.Plan is not { MarkdownOnly: true, Changed: [var relative], Previous: { } previous } plan ||
            plan.Generation != previous.Generation || writer.WorkspaceUuid != options.WorkspaceUuid ||
            !PathComparer.Equals(writer.IndexPath, options.IndexPath) || SolutionFilterTarget.IsFilter(options.Target))
            return null;
        var path = InsideRoot(options.Root, relative);
        if (!plan.Inputs.Contains(path, StringComparer.Ordinal)) return null;
        token.ThrowIfCancellationRequested();
        var candidate = plan.PreparedDocument is { } pending ? pending.GetAwaiter().GetResult()
            : PrepareAppend(options.WorkspaceUuid, previous, relative, path, writer, token);
        if (candidate == null) return null;
        var (file, text, saved, update, names, literal) = candidate;
        if (plan.PreparedDocument != null)
        {
            var verified = writer.ReadAppend(previous, relative, names, token);
            if (verified == null || !ReferenceEquals(verified.MarkdownProof, saved.MarkdownProof)) return null;
            saved = verified;
            update = update with { Partition = verified.Partition };
        }
        if (update.TotalNodes < saved.TotalNodes && !writer.PreservesAnchors(file, update, token)) return null;
        if (saved.LiteralBindings != null)
        {
            if (literal == null || BindLiteral(file, literal, saved, update, token) is not { } bound) return null;
            update = bound;
        }
        CountPublication(update, file.ByteLength);
        return new(update, () =>
        {
            if (!IncrementalSyncPlanner.HasSameStamp(file, new FileInfo(path)))
                throw new IndexStoreException("SOURCE_CHANGED_SINCE_STAGING", "The staged Markdown input changed.");
            var confirmed = plan.Confirmation?.GetAwaiter().GetResult() ?? plan;
            if (confirmed is not { MarkdownOnly: true, Changed: [var name] } || name != relative ||
                !confirmed.Inputs.Contains(path, StringComparer.Ordinal))
                throw new CliIndexException("SOURCE_CHANGED_SINCE_STAGING");
            VerifyMembership(options, confirmed, previous.ExternalInputs, token);
        })
        {
            SyncMode = "markdown-delta", PreviousSnapshot = saved, ChangedPaths = [relative], AppendedText = text
        };
    }

    internal sealed record AppendedLiteral(string Document, string Owner, string Body, int BodyStart,
        string Heading, int HeadingStart);
    internal sealed record PreparedAppend(IndexFile File, string Text, IndexSnapshot Saved, IndexSnapshot Update,
        HashSet<string> Names, AppendedLiteral? Literal);

    private static PreparedAppend? PrepareAppend(Guid workspace, SyncInputs previous, string relative,
        string path, IndexWriter? writer, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var timestamp = IncrementalSyncPlanner.Timestamp(path);
        byte[] bytes;
        using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1))
        {
            if (stream.Length is < 3 or > 65_536) return null;
            using var metrics = PhaseMetrics.ObserveRead(PhaseMetrics.ReadCategory.Workspace, stream);
            bytes = new byte[checked((int)stream.Length)];
            stream.ReadExactly(bytes);
            if (stream.ReadByte() != -1 || bytes.AsSpan().Contains((byte)0)) return null;
        }
        string text;
        try { text = StrictUtf8.GetString(bytes); }
        catch (DecoderFallbackException) { return null; }
        RejectLinks(path);
        var file = new IndexFile("cli-input:" + relative, relative, "markdown",
            Convert.ToHexStringLower(SHA256.HashData(bytes)), bytes.Length, text.Length) { MtimeNs = timestamp };
        var input = new InputText(path, file, text, text.StartsWith('\uFEFF'));
        HashSet<string>? keys = null;
        var update = TryAppendMarkdown(previous.Files,
            names =>
            {
                keys = names;
                return writer == null ? previous.DocumentState : writer.ReadAppend(previous, relative, names, token);
            }, input, workspace, Guid.NewGuid().ToString("N"), null, token, out var saved, out var literal, checkParagraphs: true);
        return update == null || saved == null || keys == null ? null : new(file, text, saved, update, keys, literal);
    }

    private static IEnumerable<(string Word, int Offset)> Words(string value)
    {
        for (var i = 0; i < value.Length; i++)
        {
            if (!char.IsAsciiLetter(value[i])) continue;
            var end = i + 1;
            while (end < value.Length && char.IsAsciiLetterOrDigit(value[end])) end++;
            yield return (value[i..end], i);
            i = end;
        }
    }

    private static IndexSnapshot? BindLiteral(IndexFile file, AppendedLiteral literal, IndexSnapshot prior,
        IndexSnapshot update, CancellationToken token)
    {
        var changed = update.Documents.Single(d => d.RelativePath == file.RelativePath);
        if (changed.MentionCount is not int count || count < 0 || count > file.Utf16Length) return null;
        var insertion = literal.Body.Length == 0 ? count : changed.HeadingStart ?? -1;
        if (insertion < 0 || insertion > count) return null;
        var keys = new DocumentKeys(changed, literal.Document, file.SourceId, changed.LocalKeys ? null : file.ContentHash);
        string Id(int ordinal) => keys.Id("mention", ordinal);

        var mentions = new List<MarkdownSymbolMention>();
        var fields = update.SearchText.ToList();
        var remainingEdges = IndexSnapshotValidator.MaximumCollectionItems - update.TotalEdges;
        if (!Collect(literal.Body, literal.BodyStart, insertion)) return null;
        var inserted = mentions.Count;
        if (!Collect(literal.Heading, literal.HeadingStart, count)) return null;

        bool Collect(string value, int start, int first)
        {
            foreach (var (word, offset) in Words(value))
            {
                token.ThrowIfCancellationRequested();
                if (!prior.LiteralBindings!.TryGetValue(word, out var matches)) continue;
                remainingEdges -= 1 + matches.Length;
                if (remainingEdges < 0) return false;
                var id = Id(first + mentions.Count);
                var fragment = new HarnessRawSpan(start + offset, word.Length);
                var location = new HarnessLocation(file.SourceId, file.ContentHash, file.ContentHash, fragment);
                mentions.Add(new(id, literal.Owner, word, "auto", "mentions_symbol", MarkdownMentionOrigin.BodyText,
                    new(), location, [fragment], MarkdownMappingPrecision.Exact, word, HarnessCertainty.Candidate,
                    null, matches.Select(m => m.Id).ToArray(), null));
                fields.Add(new(id, word, "", "", "", file.RelativePath));
            }
            return true;
        }

        if (mentions.Count == 0 || count + mentions.Count > file.Utf16Length ||
            EvidenceParts.SearchLength(fields) + update.DeferredSearchLength >
            IndexSnapshotValidator.MaximumSearchTextUtf16) return null;
        var graph = update.Graph;
        if (inserted != 0 && insertion < count)
        {
            var moved = new Dictionary<string, string>();
            for (var i = insertion; i < count; i++)
                moved[Id(i)] = Id(i + inserted);
            graph = graph with
            {
                Nodes = graph.Nodes.Select(n => moved.TryGetValue(n.Id, out var id) ? n with { Id = id } : n).ToArray(),
                Edges = graph.Edges.Select(Shift).ToArray()
            };
            for (var i = 0; i < update.SearchText.Count; i++)
                if (moved.TryGetValue(fields[i].NodeId, out var id)) fields[i] = fields[i] with { NodeId = id };

            HarnessEdge Shift(HarnessEdge edge)
            {
                var from = moved.GetValueOrDefault(edge.SourceNodeId, edge.SourceNodeId);
                var to = moved.GetValueOrDefault(edge.TargetNodeId, edge.TargetNodeId);
                return from == edge.SourceNodeId && to == edge.TargetNodeId ? edge : edge with
                {
                    SourceNodeId = from, TargetNodeId = to,
                    Id = changed.LocalKeys ? "" : MarkdownIdentity.ResolverId(from, to, edge.Kind)
                };
            }
        }
        graph = MarkdownSymbolResolver.ProjectMentions(graph, mentions, true);
        var next = changed with
        {
            MentionCount = count + mentions.Count,
            HeadingStart = inserted == 0 ? changed.HeadingStart : insertion + inserted
        };
        const string reason = MarkdownSymbolResolver.BodyReferenceReason;
        if (!changed.Diagnostics.Contains(reason))
        {
            next = next with { Diagnostics = [.. changed.Diagnostics, reason] };
            var diagnostics = graph.Diagnostics!.ToDictionary(d => d.Code, d => d.Count);
            diagnostics["markdown." + reason] = diagnostics.GetValueOrDefault("markdown." + reason) + 1;
            graph = graph with { Diagnostics = diagnostics.OrderBy(d => d.Key, StringComparer.Ordinal)
                .Select(d => new HarnessGraphDiagnostic(d.Key, d.Value)).ToArray() };
        }
        return update with
        {
            Graph = graph, SearchText = fields, LiteralBindings = prior.LiteralBindings,
            Documents = update.Documents.Select(d => d == changed ? next : d).ToArray()
        };
    }

    private static bool Plain(ReadOnlySpan<char> value)
    {
        if (value.Length == 0 || !char.IsLetter(value[0]) || value[^1] == ' ') return false;
        if (value[^1] == '.') value = value[..^1];
        foreach (var ch in value)
            if (ch is not (' ' or '、' or '。') && !char.IsLetterOrDigit(ch)) return false;
        return true;
    }

    private static ParagraphProof[]? CaptureParagraphs(string text, MarkdownPreparedInput prepared,
        MarkdownGraphProjection projection)
    {
        var offsets = new Dictionary<(string Node, string Text), int>();
        var lengths = new Dictionary<string, int>();
        foreach (var field in projection.SearchFields)
        {
            if (field.Kind == "heading") continue;
            var value = field.Content.Text ?? "";
            var key = (field.NodeId, value);
            var start = lengths.GetValueOrDefault(field.NodeId);
            if (offsets.TryAdd(key, start)) lengths[field.NodeId] = start + value.Length + 1;
            else offsets[key] = -1;
        }
        var candidates = prepared.SyntaxRoot!.Children.Where(node => node.Kind == MarkdownSyntaxKind.Paragraph &&
            node.Children is [{ Kind: MarkdownSyntaxKind.Text }] && node.RawSpan != null)
            .Select(node => node.RawSpan!.Value).ToHashSet();
        var result = new List<ParagraphProof>();
        foreach (var region in prepared.Facts.TextRegions)
        {
            if (region.Kind != "paragraph" || region.RawSpan is not { } span || !candidates.Contains(span) ||
                region.Content.Text is not { } value || !Plain(value) || !text.AsSpan(span.Start, span.Length).SequenceEqual(value))
                continue;
            for (var i = 0; i < projection.Sections.Count; i++)
            {
                var section = projection.Sections[i];
                if (section.Source.DirectBodySpan is not { } body || span.Start < body.Start || span.End > body.End) continue;
                if (offsets.TryGetValue((section.NodeId, value), out var offset) && offset >= 0)
                    result.Add(new(i, span.Start, span.Length, offset, body.Start, body.End));
                break;
            }
        }
        return result.Count == 0 ? null : result.ToArray();
    }

    private static int? TailStart(string text, MarkdownPreparedInput input)
    {
        var facts = input.Facts;
        if (text.Length > 16_384 || !text.EndsWith('\n') || facts.Sections.Count is < 2 or > 128 ||
            input.SyntaxRoot?.Children.LastOrDefault() is not
                { Kind: MarkdownSyntaxKind.Paragraph or MarkdownSyntaxKind.Heading, RawSpan: { } block } ||
            block.End > text.Length || text.AsSpan(block.End).IndexOfAnyExcept('\r','\n') >= 0) return null;
        return facts.Sections[^1].DirectBodySpan?.Start;
    }

    private sealed record RemovedTail(HashSet<string> Ids, int Tail);

    private static RemovedTail? RemovedHeadings(IndexSnapshot saved, InputText input, IndexFile old, Guid workspace)
    {
        if (saved.Documents.SingleOrDefault(d => d.RelativePath == old.RelativePath) is not { } doc ||
            doc.Sections.Count is < 3 or > 128 || old.Utf16Length is not int length) return null;
        var text = input.Text;
        var document = HarnessIdentity.DocumentId(workspace, doc.DocumentUuid);
        var keys = new DocumentKeys(doc, document, old.SourceId, doc.LocalKeys ? null : old.ContentHash);
        var sections = saved.Graph.Nodes.Where(n => n.Kind == HarnessNodeKind.Section && n.Location?.SourceId == old.SourceId)
            .ToDictionary(n => n.Id);
        var dropped = new HashSet<string>(StringComparer.Ordinal);
        var remaining = doc.Sections.Count;
        int first = length, tail = 0;
        while (--remaining > 0)
        {
            var section = doc.Sections[remaining];
            var id = HarnessIdentity.SectionId(workspace, document, section.Token);
            if (!sections.TryGetValue(id, out var node) || node.Location?.RawSpan is not { } span ||
                span.Start >= first) return null;
            if (span.Start < text.Length)
            {
                tail = text.IndexOf('\n', span.Start) + 1;
                break;
            }
            if (section.BodyHash != null || !Plain(node.Name) || !dropped.Add(id) ||
                !saved.Graph.Edges.Any(e => e.TargetNodeId == id && e.SourceNodeId == node.ParentId && e.Kind == "contains"
                    && e.Producer == "sharpdeps-markdown/1" && e.Id == keys.Id("edge", remaining + 1))) return null;
            first = span.Start;
        }
        if (dropped.Count == 0 || tail <= 0 || first <= text.Length ||
            saved.Graph.Nodes.Any(n => n.Location?.SourceId == old.SourceId &&
                n.Kind is not (HarnessNodeKind.Document or HarnessNodeKind.Section or HarnessNodeKind.SourceFile) &&
                (n.Location.RawSpan is { } range ? range.End > text.Length :
                    n.Kind != HarnessNodeKind.SymbolMention || n.ParentId == null || dropped.Contains(n.ParentId) ||
                    n.ParentId != document && !sections.ContainsKey(n.ParentId))) ||
            saved.Graph.Edges.Count(e => dropped.Contains(e.TargetNodeId) || dropped.Contains(e.SourceNodeId)) != dropped.Count)
            return null;
        return Matches("\n") || Matches("\r\n") ? new(dropped, tail) : null;

        bool Matches(string newline)
        {
            var prior = new StringBuilder(text);
            for (var i = remaining + 1; i < doc.Sections.Count; i++)
            {
                var section = doc.Sections[i];
                var node = sections[HarnessIdentity.SectionId(workspace, document, section.Token)];
                var spaces = node.Location!.RawSpan!.Value.Start - prior.Length;
                if (spaces <= 0 || spaces % newline.Length != 0 ||
                    section.HeadingKey is not [>= '1' and <= '6', ':', ..] key || key[2..] != node.Name) return false;
                for (var n = 0; n < spaces; n += newline.Length) prior.Append(newline);
                prior.Append('#', key[0] - '0').Append(' ').Append(node.Name).Append(newline);
            }
            if (prior.Length != length || Hash(prior.ToString()) != old.ContentHash) return false;
            var body = prior.ToString(tail, first - tail);
            return (string.IsNullOrWhiteSpace(body) ? null : Hash(body)) == doc.Sections[remaining].BodyHash;
        }

        static string Hash(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    }

    private static IndexSnapshot? TryAppendMarkdown(IReadOnlyList<IndexFile> files,
        Func<HashSet<string>, IndexSnapshot?> lookup, InputText input, Guid workspace, string snapshotId,
        Func<Guid>? allocate, CancellationToken token, out IndexSnapshot? prior, out AppendedLiteral? literal,
        bool checkParagraphs = false)
    {
        prior = null;
        literal = null;
        var file = input.File;
        var text = input.Text;
        if (input.HasBom || input.EncodingName != "utf8" || text.Length > 16_384 ||
            files.FirstOrDefault(f => f.RelativePath == file.RelativePath) is not
                { Kind: "markdown", Deleted: false, Utf16Length: > 0 and int length } old ||
            old.SourceId != file.SourceId || text.Length < 3 || !text.EndsWith('\n') ||
            Math.Abs((long)text.Length - length) > 512) return null;
        var lineEnd = text.Length - (text[^2] == '\r' ? 2 : 1);
        var appended = lineEnd > length && text[length - 1] == '\n' &&
            text[length] is '\r' or '\n' && Hash(0, length) == old.ContentHash;
        var delta = text.Length - length;
        var previousEdit = checkParagraphs && !appended ? lookup([]) : null;
        var trimmed = delta < 0 && previousEdit != null
            ? RemovedHeadings(previousEdit, input, old, workspace) : null;
        var replacement = trimmed == null && previousEdit != null ? FindParagraph(previousEdit) : null;
        var edit = replacement?.Paragraph;
        var start = edit?.Start ?? (appended ? length : text.LastIndexOf('\n', lineEnd - 1) + 1);
        if (edit != null) lineEnd = edit.Start + edit.Length + delta;
        if (appended)
        {
            while (start < lineEnd && text[start] is '\r' or '\n') start++;
        }
        else if (trimmed == null && edit == null && (start < 2 || start >= length || length - start > 512 || lineEnd - start > 512 ||
                 text[start - 2] != '\n' && (start < 3 || text[start - 2] != '\r' || text[start - 3] != '\n')))
            return null;
        if (trimmed == null && start >= lineEnd) return null;
        var line = trimmed != null ? "" : text[start..lineEnd];
        var nextBodyStart = text.Length;
        var body = "";
        var headingEnd = line.IndexOf('\n');
        if (appended && line[0] == '#' && headingEnd > 0)
        {
            nextBodyStart = start + headingEnd + 1;
            var paragraph = nextBodyStart;
            while (paragraph < lineEnd && text[paragraph] is '\r' or '\n') paragraph++;
            if (paragraph == nextBodyStart || paragraph >= lineEnd || !Plain(text.AsSpan(paragraph, lineEnd - paragraph))) return null;
            body = text[paragraph..lineEnd];
            line = line[..(line[headingEnd - 1] == '\r' ? headingEnd - 1 : headingEnd)];
        }
        var level = 0;
        while (level < line.Length && line[level] == '#') level++;
        if (level > 6 || level > 0 && (!appended || level >= line.Length || line[level] != ' ')) return null;
        var value = line[(level == 0 ? 0 : level + 1)..];
        if (trimmed == null && !Plain(value)) return null;
        var names = Words(value).Select(pair => pair.Word).ToHashSet(StringComparer.Ordinal);
        if (body.Length != 0) names.UnionWith(Words(body).Select(pair => pair.Word));
        if (replacement is { } replacedParagraph)
            names.ExceptWith(Words(replacedParagraph.Original).Select(t => t.Word));
        var saved = trimmed != null ? previousEdit : lookup(names);
        if (saved == null || saved.OmittedCodeNodes == 0 || saved.Catalog.Count != 0 || saved.Aliases.Count != 0 ||
            saved.Documents.SingleOrDefault(d => d.RelativePath == file.RelativePath) is not { TailStart: int bodyStart } doc ||
            bodyStart < 0 || bodyStart > length || doc.ScopeId != saved.Graph.WorkspaceId || doc.ContentHash != old.ContentHash ||
            doc.Sections.Count is < 2 or > 128 || doc.Sections[0].HeadingKey != "preamble" ||
            saved.Graph.Markdown is not { ComponentVersion: MarkdownRuntimePin.ComponentVersion,
                CanonicalSourceHash: MarkdownRuntimePin.CanonicalSourceHash, ParserVersion: MarkdownRuntimePin.ParserVersion,
                ProfileId: MarkdownRuntimePin.ProfileId, ContractVersion: MarkdownRuntimePin.ContractVersion } ||
            saved.Files.Sum(f => f.Deleted ? 0 : f.ByteLength) + file.ByteLength - old.ByteLength >
                IndexSnapshotValidator.MaximumInputTotalBytes) return null;
        MarkdownRuntimePin.RequireLoaded(doc.ParserVersion);
        var graph = saved.Graph;
        var document = HarnessIdentity.DocumentId(workspace, doc.DocumentUuid);
        var headingKey = level.ToString(CultureInfo.InvariantCulture) + ":" + value;
        var existing = new HashSet<string>(StringComparer.Ordinal);
        var sectionLevels = new Dictionary<string,int>();
        var parent = document;
        var last = document;
        foreach (var section in doc.Sections.Skip(1))
        {
            if (section.HeadingKey is not { Length: >= 2 } key || key[0] is < '1' or > '6' || key[1] != ':' ||
                !existing.Add(key) || key == headingKey) return null;
            var sectionLevel = key[0] - '0';
            var sectionId = HarnessIdentity.SectionId(workspace, document, section.Token);
            if (trimmed?.Ids.Contains(sectionId) == true) continue;
            last = sectionId;
            sectionLevels.Add(last, sectionLevel);
            if (level > sectionLevel) parent = last;
        }
        var sections = doc.Sections.ToList();
        var affected = graph.Nodes.Where(n => n.Location?.SourceId == file.SourceId).ToArray();
        var replaced = 0;
        if (trimmed != null)
        {
            sections.RemoveRange(sections.Count - trimmed.Ids.Count, trimmed.Ids.Count);
            bodyStart = trimmed.Tail;
        }
        else if (edit != null)
        {
            if (doc.Paragraphs == null || !doc.Paragraphs.Contains(edit) ||
                affected.Any(n => n.Kind is not (HarnessNodeKind.Section or HarnessNodeKind.Document or HarnessNodeKind.SourceFile)
                    && n.Location?.RawSpan is { } range && range.Start < edit.Start + edit.Length && range.End > edit.Start))
                return null;
            var section = sections[edit.Section];
            last = HarnessIdentity.SectionId(workspace, document, section.Token);
            sections[edit.Section] = section with { BodyHash = Hash(edit.BodyStart, edit.BodyEnd + delta) };
            if (bodyStart > edit.Start) bodyStart += delta;
        }
        else if (appended)
        {
            if (BodyHash(length) != sections[^1].BodyHash) return null;
        }
        else
        {
            if (bodyStart > start ||
                affected.Any(n => n.Kind is not (HarnessNodeKind.Section or HarnessNodeKind.Document or HarnessNodeKind.SourceFile)
                    && (n.Location?.RawSpan is not { } span || span.End > start)) ||
                saved.SearchText.SingleOrDefault(f => f.NodeId == last) is not { } field) return null;
            replaced = field.Body.LastIndexOf('\n') + 1;
            var tail = field.Body[replaced..];
            if (!Plain(tail)) return null;
            var prefix = text.AsSpan(bodyStart, start - bodyStart);
            if (prefix.Contains(tail, StringComparison.Ordinal) || prefix.IndexOfAny("\\&*_`~") >= 0)
                return null;
            var eol = (length - start - tail.Length) switch { 1 => "\n", 2 => "\r\n", _ => null };
            if (eol == null) return null;
            var priorText = text[..start] + tail + eol;
            if (Digest(priorText) != old.ContentHash || Digest(priorText[bodyStart..]) != sections[^1].BodyHash) return null;
        }
        if (edit == null)
            sections[^1] = sections[^1] with
            {
                BodyHash = BodyHash(level > 0 ? start : text.Length),
                WasAppendable = level > 0 || sections[^1].WasAppendable
            };
        var links = affected.Count(n => n.Kind == HarnessNodeKind.LinkTarget);
        var edgeCount = graph.Edges.Count(e => e.Producer == "sharpdeps-markdown/1" && e.Evidence?.SourceId == file.SourceId);
        var mentions = affected.Count(n => n.Kind == HarnessNodeKind.SymbolMention);
        var count = doc.MentionCount ?? mentions + links;
        if (count < mentions || count > length) return null;
        var previous = new DocumentKeys(doc, document, file.SourceId, doc.LocalKeys ? null : old.ContentHash);
        var current = previous with { Hash = doc.LocalKeys ? null : file.ContentHash };
        var ids = previous.Rebind(current, affected, edgeCount, count, level == 0 && trimmed == null ? null : sections.Count + 1,
            token, trimmed == null ? 1 : -trimmed.Ids.Count);
        var nodes = new List<HarnessNode>(graph.Nodes.Count + 1);
        var edges = new List<HarnessEdge>(graph.Edges.Count + 1);
        var fields = new List<IndexSearchText>(saved.SearchText.Count + 1);
        foreach (var n in graph.Nodes)
        {
            if (n.Location?.SourceId != file.SourceId) { nodes.Add(n); continue; }
            if (trimmed?.Ids.Contains(n.Id) == true) continue;
            if (n.Kind is not (HarnessNodeKind.Section or HarnessNodeKind.Document or HarnessNodeKind.SourceFile) &&
                !doc.LocalKeys && !ids.ContainsKey(n.Id)) return null;
            nodes.Add(n with { Id = Id(n.Id), ParentId = n.ParentId is null ? null : Id(n.ParentId), Location = Move(n.Location, n.Id) });
        }
        foreach (var e in graph.Edges)
        {
            if (trimmed?.Ids.Contains(e.TargetNodeId) == true) continue;
            if (e.Evidence?.SourceId != file.SourceId) { edges.Add(e); continue; }
            var source = Id(e.SourceNodeId);
            var target = Id(e.TargetNodeId);
            var id = e.Producer switch
            {
                "markdown-symbol-resolver" => doc.LocalKeys ? "" : MarkdownIdentity.ResolverId(source, target, e.Kind),
                "sharpdeps-markdown/1" => doc.LocalKeys ? Id(e.Id) : ids.GetValueOrDefault(e.Id),
                _ => null
            };
            if (id == null) return null;
            edges.Add(e with { Id = id, SourceNodeId = source, TargetNodeId = target, Evidence = Move(e.Evidence, target) });
        }
        foreach (var field in saved.SearchText)
        {
            if (trimmed?.Ids.Contains(field.NodeId) == true) continue;
            if (trimmed == null && level == 0 && field.NodeId == last)
            {
                if (field.Body.Length == 0)
                {
                    if (!appended || doc.Sections[^1].BodyHash != null) return null;
                    fields.Add(field with { Body = value });
                    continue;
                }
                if (field.Body.Contains(value, StringComparison.Ordinal)) return null;
                fields.Add(field with { Body = edit != null ? field.Body[..edit.Offset] + value + field.Body[(edit.Offset + edit.Length)..]
                    : appended ? field.Body + "\n" + value : field.Body[..replaced] + value });
            }
            else fields.Add(ids.TryGetValue(field.NodeId, out var reboundId) ? field with { NodeId = reboundId } : field);
        }
        if (level > 0)
        {
            var tokenValue = (allocate?.Invoke() ?? Guid.NewGuid()).ToString("N");
            var id = HarnessIdentity.SectionId(workspace, document, tokenValue);
            var location = new HarnessLocation(file.SourceId, file.ContentHash, file.ContentHash, new(start, text.Length - start));
            nodes.Add(new(id, HarnessNodeKind.Section, value, parent, location));
            edges.Add(new(current.Id("edge", sections.Count + 1), parent, id, null, null, null,
                "contains", HarnessCertainty.Resolved, "sharpdeps-markdown/1", location));
            fields.Add(new(id, value, "", value, body, file.RelativePath));
            sections.Add(new("section-" + (sections.Count - 1).ToString(CultureInfo.InvariantCulture), tokenValue, headingKey,
                body.Length == 0 ? null : Hash(nextBodyStart, text.Length)));
        }
        if (EvidenceParts.SearchLength(fields) + saved.DeferredSearchLength > IndexSnapshotValidator.MaximumSearchTextUtf16)
            return null;
        var diagnostics = (graph.Diagnostics ?? []).Where(d => !CliProjectReuse.IsExecutionDiagnostic(d.Code) &&
            d.Code != "cli.semanticGraphReused" && d.Code != "cli.documentIdentityAmbiguous").ToList();
        diagnostics.Add(new("cli.semanticGraphReused", 1));
        var changedDocument = doc with
        {
            Sections = sections, ContentHash = file.ContentHash,
            TailStart = trimmed != null && !sections[^1].WasAppendable ? null : level == 0 ? bodyStart : nextBodyStart,
            Paragraphs = edit == null ? doc.Paragraphs?.Where(p => p.Section + 1 < Math.Min(sections.Count, doc.Sections.Count)).ToArray()
                : doc.Paragraphs!.Select(p => p with
                {
                    Start = p.Start > edit.Start ? p.Start + delta : p.Start,
                    Length = p == edit ? value.Length : p.Length,
                    Offset = p.Section == edit.Section && p.Offset > edit.Offset ? p.Offset + delta : p.Offset,
                    BodyStart = p.BodyStart > edit.Start ? p.BodyStart + delta : p.BodyStart,
                    BodyEnd = p.BodyEnd > edit.Start ? p.BodyEnd + delta : p.BodyEnd
                }).ToArray(),
            BindingNames = doc.BindingNames?.Union(names, StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray(),
            BindingHash = null
        };
        if (appended && names.Count != 0)
            literal = level == 0 ? new(document, last, value, start, "", 0)
                : new(document, nodes[^1].Id, body, lineEnd - body.Length, value, start + level + 1);
        prior = saved;
        return saved with
        {
            Graph = graph with
            {
                Generation = checked(graph.Generation + 1), SnapshotId = snapshotId, Nodes = nodes, Edges = edges,
                Diagnostics = diagnostics.OrderBy(d => d.Code,StringComparer.Ordinal).ToArray()
            },
            Documents = saved.Documents.Select(d => d == doc ? changedDocument : d).ToArray(),
            Files = saved.Files.Select(f => f == old ? file : f).ToArray(), SearchText = fields
        };

        (ParagraphProof Paragraph, string Original)? FindParagraph(IndexSnapshot snapshot)
        {
            if (snapshot?.MarkdownProof == null || snapshot.Documents.SingleOrDefault(d => d.RelativePath == file.RelativePath)
                    is not { Paragraphs: { } paragraphs } original) return null;
            var docId = HarnessIdentity.DocumentId(workspace, original.DocumentUuid);
            var search = snapshot.SearchText.ToDictionary(t => t.NodeId);
            foreach (var p in paragraphs)
            {
                token.ThrowIfCancellationRequested();
                if (p.Section < 0 || p.Section >= original.Sections.Count || p.Length <= 0 || p.Length > length ||
                    p.BodyStart < 0 || p.BodyStart > p.Start || p.BodyEnd < p.BodyStart ||
                    p.BodyEnd > length || p.Start > p.BodyEnd - p.Length ||
                    p.Offset < 0 || p.Length + delta <= 0) continue;
                var current = text.AsSpan(p.Start, p.Length + delta);
                if (!Plain(current)) continue;
                var section = original.Sections[p.Section];
                var key = HarnessIdentity.SectionId(workspace, docId, section.Token);
                if (!search.TryGetValue(key, out var field) || p.Offset > field.Body.Length - p.Length) continue;
                var oldValue = field.Body.Substring(p.Offset, p.Length);
                if (current.SequenceEqual(oldValue) || !Plain(oldValue)) continue;
                var priorText = text[..p.Start] + oldValue + text[(p.Start + p.Length + delta)..];
                if (Digest(priorText) != old.ContentHash || Digest(priorText[p.BodyStart..p.BodyEnd]) != section.BodyHash) continue;
                return (p, oldValue);
            }
            return null;
        }

        string Id(string id) => ids.GetValueOrDefault(id) ?? id;
        static string Digest(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
        string Hash(int offset, int end) => Digest(text[offset..end]);
        string? BodyHash(int end) => text.AsSpan(bodyStart, end - bodyStart).IsWhiteSpace() ? null : Hash(bodyStart, end);

        HarnessLocation Move(HarnessLocation location, string owner)
        {
            var span = location.RawSpan;
            if (edit != null && span is { } prior)
            {
                if (prior.Start >= edit.Start + edit.Length) span = new(prior.Start + delta, prior.Length);
                else if (prior.Start <= edit.Start && prior.End >= edit.Start + edit.Length)
                    span = new(prior.Start, prior.Length + delta);
            }
            else if (trimmed != null && span is { } clipped && clipped.End > text.Length)
                span = new(clipped.Start, text.Length - clipped.Start);
            else if (span is { } range && range.End == length)
            {
                if (owner == document || owner == "cli-file:" + file.SourceId) span = new(0, text.Length);
                else if (sectionLevels.TryGetValue(owner, out var sectionLevel))
                    span = new(range.Start, (level > 0 && sectionLevel >= level ? start : text.Length) - range.Start);
            }
            return location with
            {
                SourceVersion = location.SourceVersion == null ? null : file.ContentHash,
                ContentHash = file.ContentHash, RawSpan = span
            };
        }
    }
}
