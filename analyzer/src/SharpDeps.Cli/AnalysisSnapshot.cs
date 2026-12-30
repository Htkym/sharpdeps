namespace SharpDeps.Cli;

using System.IO.Compression;
using System.Text.Json.Serialization;

internal enum ResolutionKind { VerifiedStatic, GeneratedMapped, RuntimeObserved, HeuristicCandidate, Unresolved }

internal sealed record EvidenceSpan(string Repo, string FilePath, int StartLine, int EndLine, string Tfm, string CanonicalKey);
internal sealed record SourceSite(string FilePath, int StartLine, int EndLine, string? GeneratorType = null, string? HintName = null)
{
    internal EvidenceSpan Evidence(string repo, string tfm, string key) => new(repo, FilePath, StartLine, EndLine, tfm, key);
    internal ResolutionKind Resolution => GeneratorType == null ? ResolutionKind.VerifiedStatic : ResolutionKind.GeneratedMapped;
}

internal sealed record ModuleIdentity(string Project, string Name, string Tfm, string? PackageId = null,
    string? ResolvedVersion = null, string? BinaryHash = null, string? AssemblyIdentity = null, string? Mvid = null, bool External = false);

internal sealed record SnapshotSymbol(int Module, string Name, string Kind, string DocId, string Signature,
    string? Contract, string? Defaults, string? Scope, SourceSite[] Sites, bool Test, string Key, int? Owner = null)
{
    internal string? LocalNode { get; init; }

    internal static string Hash(params ReadOnlySpan<string?> parts)
        => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\0', parts))));

    internal static SnapshotSymbol Create(ModuleIdentity module, int index, string name, string kind, string doc,
        string signature, string? contract, string? defaults, string? scope, SourceSite[] sites, bool test = false, int? owner = null,
        string? localNode = null)
    {
        var key = Hash(module.Project, module.Name, module.AssemblyIdentity, module.PackageId, module.ResolvedVersion,
            module.BinaryHash, module.Tfm, scope, doc, signature,
            string.Join('\n', sites.Where(s => s.GeneratorType != null).Select(s => $"{s.GeneratorType}/{s.HintName}/{s.StartLine}-{s.EndLine}")));
        return new(index, name, kind, doc, signature, contract, defaults, scope, sites, test, key, owner) { LocalNode = localNode };
    }
}

internal sealed record SnapshotLink(int From, int To, string Kind, SourceSite Site, ResolutionKind Resolution, int? Route = null);
internal sealed record SnapshotCandidate(string Name, string Tfm, string Reason, SourceSite Site);
internal sealed record SnapshotCycle(string Kind, string[] Members, SourceSite Site, string Tfm);
internal sealed record SnapshotPackage(string Project, string Tfm, string Id, string Version);
internal sealed record AnalysisSnapshot(string Workspace, string SnapshotId, long Generation, string? Commit,
    ModuleIdentity[] Modules, SnapshotSymbol[] Symbols, SnapshotLink[] Links, SnapshotCandidate[] Candidates,
    SnapshotCycle[] Cycles, SnapshotPackage[] Packages, string[] TargetFrameworks, string[] PartialReasons, string[] ExcludedProjects)
{
    internal ModuleIdentity Module(SnapshotSymbol symbol) => Modules[symbol.Module];

    internal static string PathFor(string root, string label)
    {
        if (label.Length is < 1 or > 64 || !char.IsAsciiLetterOrDigit(label[0]) ||
            label.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_' or '.')))
            throw new CliFailure("SNAPSHOT_NAME_INVALID", 2);
        return CliPaths.InRoot(root, $".sharpdeps/snapshots/sd-{label}.br");
    }

    internal void Save(string path, CancellationToken token)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        CliPaths.RejectLinks(path);
        if (File.Exists(path))
        {
            var existing = Load(path, Workspace, token);
            if (existing.SnapshotId == SnapshotId && existing.Generation == Generation && existing.Commit == Commit) return;
            throw new CliFailure("SNAPSHOT_ALREADY_EXISTS", 2);
        }
        var staging = path + "." + Guid.NewGuid().ToString("N");
        try
        {
            using (var stream = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write("SDV1"u8);
                using var compressed = new BrotliStream(stream, CompressionLevel.Fastest);
                JsonSerializer.Serialize(compressed, this, Options);
            }
            token.ThrowIfCancellationRequested();
            File.Move(staging, path, overwrite: false);
        }
        finally { File.Delete(staging); }
    }

    private static readonly JsonSerializerOptions Options = new()
    {
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false, MaxDepth = 12
    };

    internal static AnalysisSnapshot Load(string path, string workspace, CancellationToken token)
    {
        if (!File.Exists(path)) throw new CliFailure("SNAPSHOT_NOT_FOUND", 3);
        try
        {
            using var file = WorkspaceFile.OpenRead(path);
            Span<byte> header = stackalloc byte[4];
            file.ReadExactly(header);
            if (!header.SequenceEqual("SDV1"u8)) throw new InvalidDataException();
            using var compressed = new BrotliStream(file, CompressionMode.Decompress);
            using var output = new MemoryStream();
            var block = new byte[65536];
            for (int n; (n = compressed.Read(block)) > 0;)
            {
                token.ThrowIfCancellationRequested();
                if (output.Length + n > IndexSnapshotValidator.MaximumInputTotalBytes) throw new InvalidDataException();
                output.Write(block, 0, n);
            }
            var saved = JsonSerializer.Deserialize<AnalysisSnapshot>(output.GetBuffer().AsSpan(0, checked((int)output.Length)), Options);
            if (saved == null || saved.Workspace != workspace || saved.Generation <= 0 ||
                saved.Modules.Any(m => m == null) ||
                saved.Symbols.Any(s => s == null || (uint)s.Module >= saved.Modules.Length || s.Sites.Any(p => p == null) ||
                    s.Owner is { } owner && (uint)owner >= saved.Symbols.Length) ||
                saved.Links.Any(e => e == null || (uint)e.From >= saved.Symbols.Length || (uint)e.To >= saved.Symbols.Length ||
                    !Enum.IsDefined(e.Resolution) || e.Route is { } route && (uint)route >= saved.Symbols.Length) || saved.Candidates.Any(c => c == null) ||
                saved.Cycles.Any(c => c == null) || saved.Packages.Any(p => p == null))
                throw new InvalidDataException();
            return saved;
        }
        catch (Exception ex) when (ex is InvalidDataException or JsonException or EndOfStreamException or InvalidOperationException)
        { throw new CliFailure("SNAPSHOT_INVALID", 4); }
    }
}
