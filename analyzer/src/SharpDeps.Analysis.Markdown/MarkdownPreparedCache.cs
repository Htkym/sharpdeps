namespace SharpDeps.Analysis.Markdown;

using SharpDeps.Analysis.Core.Diagnostics;
using Syntamark;

internal sealed class MarkdownPreparedCache
{
    private readonly object gate = new();
    private readonly int maximumEntries;
    private readonly long maximumSourceUtf16;
    private readonly long maximumItems;
    private Dictionary<CacheKey, Entry> committed = [];
    private long revision;
    private long stamp;

    internal MarkdownPreparedCache(int maximumEntries = 64, long maximumSourceUtf16 = 4 * 1024 * 1024,
        long maximumItems = 262144)
    {
        if (maximumEntries < 1 || maximumSourceUtf16 < 1 || maximumItems < 1)
            throw new ArgumentOutOfRangeException(nameof(maximumEntries));
        this.maximumEntries = maximumEntries;
        this.maximumSourceUtf16 = maximumSourceUtf16;
        this.maximumItems = maximumItems;
    }

    internal Candidate BeginUpdate()
    {
        lock (gate)
            return Candidate.Create(this);
    }

    internal void Clear()
    {
        lock (gate)
        {
            committed = [];
            revision++;
        }
    }

    private readonly record struct CacheKey(Guid Workspace, string Scope, string Source);
    private sealed record Entry(MarkdownPreparedInput Prepared, long Items, long Stamp)
    {
        internal long SourceUtf16 => Math.Max(1, Prepared.RawText.Length);
    }

    internal sealed class Candidate : IDisposable
    {
        private readonly MarkdownPreparedCache owner;
        private Dictionary<CacheKey, Entry> entries;
        private readonly long revision;
        private long stamp;
        private long sourceUtf16;
        private long items;
        private bool finished;

        internal static Candidate Create(MarkdownPreparedCache owner)
            => new(owner, new(owner.committed), owner.revision, owner.stamp);

        private Candidate(MarkdownPreparedCache owner, Dictionary<CacheKey, Entry> entries, long revision, long stamp)
        {
            this.owner = owner;
            this.entries = entries;
            this.revision = revision;
            this.stamp = stamp;
            sourceUtf16 = entries.Values.Sum(entry => entry.SourceUtf16);
            items = entries.Values.Sum(entry => entry.Items);
        }

        internal MarkdownPreparedInput Prepare(MarkdownGraphRequest request,
            bool isTrusted, out bool hit, CancellationToken token = default)
        {
            if (finished)
                throw new InvalidOperationException("The prepared cache candidate is already closed.");
            var options = LithoSharpMarkdownAdapter.ValidateRequest(request, isTrusted, token);
            var key = new CacheKey(request.WorkspaceUuid, request.ScopeId, request.SourceId);
            if (entries.TryGetValue(key, out var entry) && entry.Prepared.Matches(request, options))
            {
                token.ThrowIfCancellationRequested();
                entries[key] = entry with { Stamp = ++stamp };
                hit = true;
                PhaseMetrics.Decision("markdown.prepare.mode", "cache");
                return entry.Prepared;
            }
            hit = false;
            PhaseMetrics.Decision("markdown.prepare.mode", "full");
            var prepared = LithoSharpMarkdownAdapter.PrepareCore(request, options, token);
            if (!MarkdownIdentityMatcher.HasCompleteSectionStructure(prepared.Facts))
                return prepared;
            var weight = CountItems(prepared, owner.maximumItems, token);
            var retainedLength = Math.Max(1, request.RawText.Length);
            token.ThrowIfCancellationRequested();
            if (entries.Remove(key, out var removed))
            {
                sourceUtf16 -= removed.SourceUtf16;
                items -= removed.Items;
            }
            if (retainedLength > owner.maximumSourceUtf16 || weight > owner.maximumItems)
                return prepared;
            while (entries.Count >= owner.maximumEntries || sourceUtf16 + retainedLength > owner.maximumSourceUtf16
                || items + weight > owner.maximumItems)
            {
                var oldest = entries.MinBy(pair => pair.Value.Stamp);
                entries.Remove(oldest.Key);
                sourceUtf16 -= oldest.Value.SourceUtf16;
                items -= oldest.Value.Items;
            }
            entries.Add(key, new(prepared, weight, ++stamp));
            sourceUtf16 += retainedLength;
            items += weight;
            return prepared;
        }

        internal bool Adopt()
        {
            if (finished)
                return false;
            finished = true;
            var adopted = entries;
            entries = [];
            lock (owner.gate)
            {
                if (revision != owner.revision)
                    return false;
                owner.committed = adopted;
                owner.stamp = stamp;
                owner.revision++;
                return true;
            }
        }

        public void Dispose()
        {
            finished = true;
            entries = [];
        }

        private static long CountItems(MarkdownPreparedInput prepared, long maximum, CancellationToken token)
        {
            var facts = prepared.Facts;
            long count = facts.Headings.Count + (long)facts.Sections.Count + facts.Links.Count
                + facts.Fences.Count + facts.CodeSpans.Count + facts.TextRegions.Count + facts.Directives.Count + facts.Diagnostics.Count
                + prepared.Attributes.Count + prepared.IgnoredMetadataKeys.Count;
            var pending = new Stack<YamlNode>();
            if (facts.FrontMatter.Root is { } metadata)
                pending.Push(metadata);
            while (pending.TryPop(out var node))
            {
                token.ThrowIfCancellationRequested();
                if (++count > maximum)
                    return count;
                foreach (var child in node.Children)
                    pending.Push(child);
                foreach (var entry in node.Entries)
                {
                    pending.Push(entry.Key);
                    pending.Push(entry.Value);
                }
            }
            return count;
        }
    }
}
