using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using SharpDeps.Analysis.Contracts;
using SharpDeps.Analysis.Core.Paths;
using SharpDeps.Analysis.Quick;
using SharpDeps.Analysis.Roslyn;
using SharpDeps.Analysis.Roslyn.Evidence;
using SharpDeps.Analysis.Roslyn.Symbols;

const int Groups = 1024;
const int RowsPerGroup = 16;
const string Variant = "variant";
var (workload, output) = (args[0], args[1]);
var declarations = workload.EndsWith("-declarations", StringComparison.Ordinal);
var target = Path.GetFullPath("benchmark-fixture/Fixture.csproj");
var timestamp = DateTimeOffset.UnixEpoch;
var contentHash = new string('a', 64);
var documents = Enumerable.Range(0, RowsPerGroup).Select(i => new SourceDocument($"doc_{i:x16}",
    $"資料/{i:00}.cs", "userSource", contentHash, 1024 * 1024, null)).ToArray();
var groups = Enumerable.Range(0, Groups).Reverse().ToArray();
var rows = Enumerable.Range(0, RowsPerGroup).Reverse().ToArray();
var variants = new[] { new ProjectVariantInfo("Fixture", target, "net11.0", "Debug", Variant,
    "loaded", documents.Length, [], false, 0, null, 0, 0, true, 0, null, "library") };

Func<Task> write;
string inputHash;
if (workload.StartsWith("quick-", StringComparison.Ordinal))
{
    var project = ProjectPaths.NormalizePathKey(target);
    var quickDocuments = documents.Select(d => new QuickDocument(d.Id, Path.Combine(Path.GetDirectoryName(target)!,
        d.RelativePath), d.RelativePath, d.ContentHash, d.Origin, d.ByteLength!.Value)).ToArray();
    QuickNamespaceDeclaration[] namespaces = declarations ? [] : groups.Select(i => new QuickNamespaceDeclaration(project,
        documents[0].Id, $"Source{i}", Span(i, 0))).Append(new(project, documents[0].Id, "Target", Span(Groups, 0))).ToArray();
    QuickFileUsage[] usages = declarations ? [] : groups.Select(i => new QuickFileUsage(project, documents[0].Id,
        [$"Source{i}"], rows.Select(j => new QuickUsing("Target", Span(i, j))).ToArray())).ToArray();
    QuickTypeDeclaration[] typeDeclarations = declarations ? groups.SelectMany(i => rows.Select(j => new QuickTypeDeclaration(project,
        documents[j].Id, [], "", [new($"Type{i}", 0)], [], "ClassDeclaration", "class", "public", true, false, false,
        Span(i, j)))).ToArray() : [];
    var sourceIndex = new QuickSourceIndex(quickDocuments, namespaces, usages, [], [], [], typeDeclarations);
    var report = new CodeMapReport(target, "Fixture", 1, 0, 0, 0, [], [], [], [], "",
        [new("Fixture", "Fixture.csproj", "", "library", "net11.0", 0, 0, 0)], [], [], [], NamespaceGraph.Empty(""));
    inputHash = Hash(new { report, sourceIndex });
    var publish = typeof(QuickV2Mapper).GetMethod("PublishAsync")?.CreateDelegate<
        Func<CodeMapReport, QuickSourceIndex, DateTimeOffset, string, string?, CancellationToken, Task<AnalysisSnapshot>>>();
    write = publish is null
        ? () =>
        {
            var result = QuickV2Mapper.Map(report, sourceIndex, timestamp);
            return WriteLegacyAsync(result.Snapshot, result.EvidenceNdjson, result.DeclarationsNdjson, output, quick: true);
        }
        : () => publish(report, sourceIndex, timestamp, output, null, CancellationToken.None);
}
else
{
    var types = groups.Append(Groups).Select(i => new IndexedType($"ty_{i:x16}", Variant, null, null,
        $"Type{i}", $"Fixture.Type{i}", null, "class", "public", declarations, false, false, false, false, 0,
        declarations && i < Groups ? rows.Select(j => new SymbolDeclarationLocation(documents[j].Id,
            documents[j].RelativePath, Span(i, j).Start, 6, i, j, i, j + 6)).ToArray() : [], null, $"Fixture.Type{i}")).ToArray();
    CollectedEvidence[] collected = declarations ? [] : groups.SelectMany(i => rows.Select(j => new CollectedEvidence(new EvidenceRecord(
        $"ev_{i * RowsPerGroup + j:x16}", $"rel_{i:x16}", $"ty_{i:x16}", $"ty_{Groups:x16}",
        $"ty_{i:x16}", null, $"ty_{Groups:x16}", null, "calls", "userSource", documents[j].Id,
        Span(i, j).ToPhysicalSpan(), new(documents[j].RelativePath, i, j), contentHash, "resolved", false, "日本語"),
        Variant, null, Variant, null, false))).ToArray();
    var report = new SemanticProbeReport("fixture", "1970-01-01T00:00:00Z",
        new(null, null, null, null, null, null, null, null, null, []), target, "Debug",
        new("Debug", null, "fixture", []), variants, [], [], [], new(1, 1, 1, 0, 0, 0));
    var load = new SemanticLoadResult(report, new Dictionary<string, Microsoft.CodeAnalysis.Compilation>(),
        new Dictionary<string, IReadOnlyDictionary<string, string>>(), []);
    var index = new SymbolIndex([], types, [], documents, SymbolPositionIndex.Build(types),
        new(1, 0, types.Length, 0, declarations ? Groups : 0, 0, 0, 0, false));
    var stats = new OperationCollectionStats(0, 0, 0, 0);
    inputHash = Hash(new { report, types, documents, collected, stats });
    var publish = typeof(SemanticReportWriter).GetMethod("PublishAsync")?.CreateDelegate<
        Func<SemanticLoadResult, SymbolIndex, IReadOnlyList<CollectedEvidence>, OperationCollectionStats, DateTimeOffset,
            string, string, string?, IReadOnlyDictionary<string, string>?, CancellationToken, Task<AnalysisSnapshot>>>();
    write = publish is null
        ? () =>
        {
            var result = SemanticReportWriter.Write(load, index, collected, stats, timestamp, target);
            return WriteLegacyAsync(result.Snapshot, result.EvidenceNdjson, result.DeclarationsNdjson, output, quick: false);
        }
        : () => publish(load, index, collected, stats, timestamp, target, output, null, null, CancellationToken.None);
}

Directory.CreateDirectory(output);
var watch = new Stopwatch();
GC.Collect();
GC.WaitForPendingFinalizers();
GC.Collect();
var allocated = GC.GetTotalAllocatedBytes(precise: true);
watch.Start();
await write();
watch.Stop();
allocated = GC.GetTotalAllocatedBytes(precise: true) - allocated;
using var process = Process.GetCurrentProcess();
var peak = process.PeakWorkingSet64;

var snapshot = JsonSerializer.Deserialize(File.ReadAllBytes(Path.Combine(output, "report-v3.json")),
    CodeMapJsonContext.Default.AnalysisSnapshot) ?? throw new InvalidDataException("Missing snapshot");
var evidenceIndex = snapshot.EvidenceIndex ?? throw new InvalidDataException("Missing evidence index");
var declarationIndex = snapshot.DeclarationIndex;
using var canonical = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
using var raw = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
Append(canonical, snapshot with { EvidenceIndex = null, DeclarationIndex = null }, CodeMapJsonContext.Default.AnalysisSnapshot);
Validate(output, evidenceIndex.FileName, evidenceIndex.ByteLength,
    evidenceIndex.Relations.Select(g => (g.RelationId, g.StartByte, g.Count)).ToArray(), declarations ? 0 : Groups,
    EvidenceJsonContext.Default.EvidenceRecord, static e => e.RelationId, canonical, raw);
if (declarations != (declarationIndex is not null)) throw new InvalidDataException("Unexpected declaration index");
if (declarationIndex is not null)
    Validate(output, declarationIndex.FileName, declarationIndex.ByteLength,
        declarationIndex.Types.Select(g => (g.TypeId, g.StartByte, g.Count)).ToArray(), Groups,
        EvidenceJsonContext.Default.DeclarationRecord, static d => d.TypeId, canonical, raw);

Console.WriteLine(JsonSerializer.Serialize(new
{
    inputSha256 = inputHash,
    decodedOutputSha256 = Convert.ToHexStringLower(canonical.GetHashAndReset()),
    outputSha256 = Convert.ToHexStringLower(raw.GetHashAndReset()),
    records = Groups * RowsPerGroup,
    milliseconds = watch.Elapsed.TotalMilliseconds,
    allocatedBytes = allocated,
    peakBytes = peak,
    runtime = Environment.Version.ToString()
}));

static QuickSpan Span(int group, int row) => new(group * 200 + row * 9, 6, group, row * 9, group, row * 9 + 6);

static async Task WriteLegacyAsync(AnalysisSnapshot snapshot, string evidence, string declarations, string directory, bool quick)
{
    await File.WriteAllTextAsync(Path.Combine(directory, "report-v3.json"),
        JsonSerializer.Serialize(snapshot, CodeMapJsonContext.Default.AnalysisSnapshot));
    await File.WriteAllTextAsync(Path.Combine(directory, "evidence.ndjson"), evidence);
    if (quick || declarations.Length > 0)
        await File.WriteAllTextAsync(Path.Combine(directory, "declarations.ndjson"), declarations);
}

static string Hash<T>(T value)
{
    using var sha = SHA256.Create();
    using var stream = new CryptoStream(Stream.Null, sha, CryptoStreamMode.Write);
    JsonSerializer.Serialize(stream, value);
    stream.FlushFinalBlock();
    return Convert.ToHexStringLower(sha.Hash!);
}

static void Append<T>(IncrementalHash hash, T value, JsonTypeInfo<T> type)
{
    hash.AppendData(JsonSerializer.SerializeToUtf8Bytes(value, type));
    hash.AppendData("\n"u8);
}

static void Validate<T>(string directory, string fileName, long length, (string Id, long Start, int Count)[] groups,
    int expectedGroups, JsonTypeInfo<T> type, Func<T, string> groupId, IncrementalHash decoded, IncrementalHash raw)
{
    var bytes = File.ReadAllBytes(Path.Combine(directory, fileName));
    if (groups.Length != expectedGroups || length != bytes.LongLength) throw new InvalidDataException("Wrong file size or group count");
    var offset = 0;
    foreach (var (id, start, count) in groups)
    {
        if (start != offset || count != RowsPerGroup) throw new InvalidDataException("Wrong group start or record count");
        for (var i = 0; i < count; i++)
        {
            var end = Array.IndexOf(bytes, (byte)'\n', offset);
            if (end <= offset) throw new InvalidDataException("Missing JSON line or final LF");
            var record = JsonSerializer.Deserialize(bytes.AsSpan(offset, end - offset), type);
            if (record is null || groupId(record) != id) throw new InvalidDataException("Wrong group record");
            Append(decoded, record, type);
            offset = end + 1;
        }
    }
    if (offset != bytes.Length) throw new InvalidDataException("Unindexed bytes");
    raw.AppendData(bytes);
}
