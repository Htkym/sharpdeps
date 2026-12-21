namespace SharpDeps.Index;

using SharpDeps.Analysis.Contracts.Harness;
using System.Text.Json.Serialization;
using System.Text.Json;

/// <summary>The owner supplies a complete, bounded input manifest, including analysis configuration files.</summary>
public sealed record IndexFile(string SourceId, string RelativePath, string Kind, string ContentHash,
    long ByteLength, int? Utf16Length, bool Deleted = false)
{
    public long MtimeNs { get; init; }
}
public sealed record IndexReference(string Path, long MtimeNs, string ContentHash, long ByteLength);
public sealed record IndexProject(string Name, string Path, string Tfm, byte[] CsprojHash, byte[] AssetsHash,
    byte[] ApiHash, byte[] BuildCache)
{
    public IndexReference[] References { get; init; } = [];
    internal byte[] EncodeReferences() => IndexDatabase.CompressCache(JsonSerializer.SerializeToUtf8Bytes(References), 1);
    private readonly byte[] bytes = BuildCache;
    private readonly int? expandedLength;

    public byte[] BuildCache
    {
        get => expandedLength is { } length ? IndexDatabase.Expand(bytes, length) : bytes;
        init { bytes = value; expandedLength = null; }
    }

    internal IndexProject(string name, string path, string tfm, byte[] csprojHash, byte[] assetsHash, byte[] apiHash,
        ReadOnlySpan<byte> cache) : this(name, path, tfm, csprojHash, assetsHash, apiHash, Compress(cache))
        => expandedLength = cache.Length;

    internal int CacheLength => expandedLength ?? bytes.Length;
    internal byte[] EncodeCache() => expandedLength.HasValue ? bytes : Compress(bytes);
    private static byte[] Compress(ReadOnlySpan<byte> cache) => IndexDatabase.CompressCache(cache, quality: 1);
}

public sealed record DeltaPatch(IndexSnapshot Snapshot, IReadOnlyList<string> ChangedPaths)
{
    internal IndexSnapshot? Previous { get; init; }
}
public sealed record IndexReuseSymbol(string NodeId, string FullName, string ShortName,
    string? DocumentationId, string? Project, string? Namespace, string? VariantId, string? SourceId)
{
    internal static IndexReuseSymbol[] Ordered(IEnumerable<IndexReuseSymbol> symbols)
        => symbols.OrderBy(s => s.FullName, StringComparer.Ordinal).ThenBy(s => s.NodeId, StringComparer.Ordinal)
            .ThenBy(s => s.VariantId, StringComparer.Ordinal).ThenBy(s => s.SourceId, StringComparer.Ordinal).ToArray();
}
public sealed record IndexSectionIdentity(string LocalKey, string Token, string? HeadingKey, string? BodyHash)
{
    internal bool WasAppendable { get; init; }
}
internal sealed record ParagraphProof(int Section, int Start, int Length, int Offset, int BodyStart, int BodyEnd);

public sealed record IndexDocumentIdentity(Guid DocumentUuid, string RelativePath, string? ExplicitId,
    string ContentHash, string ScopeId, string ParserVersion, string ContractVersion, string ProfileId,
    string OptionsHash, IReadOnlyList<IndexSectionIdentity> Sections)
{
    internal bool LocalKeys { get; init; }
    internal int? TailStart { get; init; }
    internal int? MentionCount { get; init; }
    internal int? HeadingStart { get; init; }
    internal ParagraphProof[]? Paragraphs { get; init; }
    internal string[]? BindingNames { get; init; }
    internal string? BindingHash { get; init; }
    public string[] Diagnostics { get; init; } = [];
}
public sealed record IndexAlias(string Kind, string OldId, string NewId, string Reason, HarnessCertainty Certainty);
/// <summary>Only explicitly selected search text is stored, never unrestricted source blobs.</summary>
public sealed record IndexSearchText(string NodeId, string Name, string Signature, string Heading, string Body, string Path)
{
    public bool IsTest { get; init; }
    public bool IsInterface { get; init; }
    public bool IsPublic { get; init; }
}
/// <summary>
/// The retained body of one source-generated input. A generated document has no file
/// on disk to re-read, so its body is stored next to the IndexFile entry whose hash,
/// byte length and UTF-16 length it must match exactly. Retained source bodies are a bounded
/// exception to the no-source-blobs rule: bodies are capped per file and in total by
/// the same input limits as physical files. A stored body proves integrity of the
/// index-time snapshot only, never that the generator would still produce it.
/// </summary>
public sealed record IndexGeneratedBody(string SourceId, string Body);
/// <summary>Retained text of a restore-bound package compilation input.</summary>
public sealed record IndexPackageBody(string SourceId, string Body);
/// <summary>Input kinds whose text is retained in the snapshot, not read from disk.</summary>
public static class IndexFileKinds
{
    internal static int TrackedCount(IEnumerable<IndexFile> files) =>
        files.Count(f => !f.Deleted && f.Kind is not (GeneratedSource or PackageSource));

    public const string GeneratedSource = "generatedSource";
    public const string PackageSource = "packageSource";
}
internal sealed record CallOwner(string Project, int Tree);
internal sealed record CallEdits(string Profile, Dictionary<string,CallOwner> Owners, Dictionary<string,int> References);
internal sealed record SourceEdits(Dictionary<string, SourceEditProof> Files, byte[] PackageInputs, CallEdits? Calls = null)
{
    internal SourceEdits After(IReadOnlyDictionary<string,string> hashes, SourceDelta? delta)
    {
        var calls = Calls;
        if (calls != null && delta != null)
        {
            var counts = new Dictionary<string,int>(calls.References);
            foreach (var item in delta.Added)
                if (counts.ContainsKey(item.Node.Id)) counts[item.Node.Id]++;
            foreach (var item in delta.Removed)
                if (counts.ContainsKey(item.Node.Id) && --counts[item.Node.Id] < 0) throw new InvalidDataException();
            calls = calls with { References = counts };
        }
        return this with { Files = Files.Where(p => !hashes.ContainsKey(p.Key)).ToDictionary(), Calls = calls };
    }
}
internal sealed record SourceEditProof(string Hash, int[] Ranges, string? Project = null);
public sealed record IndexSnapshot(HarnessGraphEnvelope Graph, IReadOnlyList<IndexFile> Files,
    IReadOnlyList<IndexDocumentIdentity> Documents, IReadOnlyList<IndexAlias> Aliases,
    IReadOnlyList<IndexSearchText> SearchText,
    IReadOnlyList<IndexGeneratedBody>? GeneratedBodies = null,
    IReadOnlyList<IndexPackageBody>? PackageBodies = null)
{
    internal IReadOnlyDictionary<string, string>? SourceLayouts { get; init; }
    internal SourceEdits? EditProofs { get; init; }
    internal IReadOnlyDictionary<string, string>? ReboundSources { get; init; }
    internal SourceDelta? SourceDelta { get; init; }
    internal bool HasSourceDeltas { get; init; }
    internal MemberInsertion? Insertion { get; init; }
    internal bool ContentOnly { get; init; }
    internal long? DeferredSearchLength { get; init; }
    internal int? DeferredNodeCount { get; init; }
    internal (Dictionary<string, int> All, Dictionary<string, int> Documents)? MarkdownIds { get; init; }
    internal IReadOnlyList<HarnessEdge>? ProjectedRelations { get; init; }
    internal string? TrackedKey { get; init; }
    internal DocumentPartition? Partition { get; init; }
    internal byte[]? MarkdownProof { get; init; }
    internal Dictionary<string,MarkdownBindings.Target[]>? LiteralBindings { get; init; }
    internal HarnessGraphEnvelope? DocumentGraph { get; init; }
    internal int OmittedCodeNodes { get; init; }
    internal int TotalNodes => DeferredNodeCount ?? checked(Graph.Nodes.Count + OmittedCodeNodes);
    internal int? DeferredCodeEdges { get; init; }
    internal int TotalEdges => checked(Graph.Edges.Count + DeferredCodeEdges.GetValueOrDefault());
    public IReadOnlyList<IndexProject> Projects { get; init; } = [];
    public IReadOnlyList<IndexReuseSymbol> Catalog { get; init; } = [];
    public IReadOnlyDictionary<string, long> ExternalInputs { get; init; } = new Dictionary<string, long>();
    public string? OptionsHash { get; init; }
    /// <summary>Stored generated bodies; empty for snapshots written before generated support.</summary>
    [JsonIgnore]
    public IReadOnlyList<IndexGeneratedBody> StoredGeneratedBodies => GeneratedBodies ?? [];
    [JsonIgnore]
    public IReadOnlyList<IndexPackageBody> StoredPackageBodies => PackageBodies ?? [];
}
public sealed record IndexSearchHit(string NodeId, double Rank, string MatchMethod);
public sealed record IndexWriterOwner(int ProcessId, string ProcessStartUtc, string CanonicalRoot, string IndexPath,
    int SchemaVersion);

public sealed class IndexStoreException(string code, string message, Exception? inner = null) : Exception(message, inner)
{
    public string Code { get; } = code;
}
