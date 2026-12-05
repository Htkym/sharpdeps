using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using SharpDeps.Analysis.Contracts;
using SharpDeps.Analysis.Quick;
using SharpDeps.Analysis.Roslyn;
using SharpDeps.Analysis.Roslyn.Symbols;

var (workload, output) = (args[0], args[1]);
var semantic = workload.StartsWith("semantic-", StringComparison.Ordinal);
var declarations = workload.EndsWith("-declarations", StringComparison.Ordinal);
const string variantId = "var_0000000000000000";
var types = Enumerable.Range(0, 1024).Select(i =>
{
    var id = $"ty_{i:x16}";
    return new IndexedType(id, variantId, null, null, $"Type{i}", $"Fixture.Type{i}", null, "class", "public",
        true, false, false, false, false, 0,
        Enumerable.Range(0, 16).Select(j => new SymbolDeclarationLocation($"doc_{j:x16}",
            $"資料/{i}/{j}.cs", j * 101, 99, j, 2, j, 101)).ToArray(), null, id);
}).ToArray();
var declarationsInput = types.SelectMany(type => type.Declarations.Select((site, i) =>
    new DeclarationRecord(type.Id, variantId, site.DocumentId, site.RelativePath, site.ToPhysicalSpan(), i, true))).ToArray();
var evidenceInput = types.SelectMany((type, i) => Enumerable.Range(0, 16).Select(j =>
    new EvidenceRecord($"ev_{i * 16 + j:x16}", $"rel_{i:x16}", type.Id, types[(i + 1) % types.Length].Id,
        type.Id, null, types[(i + 1) % types.Length].Id, null, semantic ? "calls" : "typeReferenceInferred",
        "userSource", type.Declarations[j].DocumentId, type.Declarations[j].ToPhysicalSpan(),
        new MappedLocation(type.Declarations[j].RelativePath, j, 0), new string('a', 64),
        semantic ? "resolved" : "inferred", false, "日本語"))).ToArray();
var ids = types.ToDictionary(type => type.Id, type => type.Id, StringComparer.Ordinal);
var variants = new Dictionary<string, string>(StringComparer.Ordinal) { [variantId] = variantId };
var streamingWriterType = typeof(EvidenceRecord).Assembly.GetType("SharpDeps.Analysis.Contracts.ReportJsonl");
var legacyWriterType = semantic ? typeof(SemanticReportWriter)
    : declarations ? typeof(QuickV2Mapper).Assembly.GetType("SharpDeps.Analysis.Quick.QuickTypeMapper")!
    : typeof(QuickV2Mapper);
var methodName = declarations ? "WriteDeclarations" : "WriteEvidence";
var method = streamingWriterType is null
    ? legacyWriterType.GetMethod(methodName, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)!
    : streamingWriterType.GetMethod(methodName + "Async")!;
var createStream = streamingWriterType?.GetMethod("Create", BindingFlags.NonPublic | BindingFlags.Static);
var inputHash = declarations
    ? HashRecords(declarationsInput, EvidenceJsonContext.Default.DeclarationRecord)
    : HashRecords(evidenceInput, EvidenceJsonContext.Default.EvidenceRecord);

var watch = new Stopwatch();
GC.Collect();
GC.WaitForPendingFinalizers();
GC.Collect();
var allocated = GC.GetTotalAllocatedBytes(precise: true);
watch.Start();
object? index;
if (streamingWriterType is null)
{
    object[] parameters = declarations
        ? semantic ? [types, ids, variants] : [declarationsInput]
        : [evidenceInput];
    var result = (ITuple)method.Invoke(null, parameters)!;
    await File.WriteAllTextAsync(output, (string)result[0]!);
    index = result[1];
}
else
{
    await using var stream = (FileStream)createStream!.Invoke(null, [output])!;
    var result = method.Invoke(null,
        [stream, Path.GetFileName(output), declarations ? declarationsInput : evidenceInput, CancellationToken.None]);
    index = declarations
        ? await (Task<DeclarationIndex?>)result!
        : await (Task<EvidenceIndex>)result!;
}
watch.Stop();
allocated = GC.GetTotalAllocatedBytes(precise: true) - allocated;
using var process = Process.GetCurrentProcess();
var peak = process.PeakWorkingSet64;
var ranges = index switch
{
    EvidenceIndex e => e.Relations.Select(g => (g.RelationId, g.StartByte, g.Count)),
    DeclarationIndex d => d.Types.Select(g => (g.TypeId, g.StartByte, g.Count)),
    _ => throw new InvalidDataException("Missing emitted index")
};
var bytes = File.ReadAllBytes(output);
var offset = 0;
var row = 0;
foreach (var (id, start, count) in ranges)
{
    if (start != offset || count <= 0) throw new InvalidDataException("Wrong group offset or count");
    for (var i = 0; i < count; i++)
    {
        var end = Array.IndexOf(bytes, (byte)'\n', offset);
        if (end < offset) throw new InvalidDataException("Incomplete record");
        var line = bytes.AsSpan(offset, end - offset);
        if (declarations)
        {
            var d = JsonSerializer.Deserialize(line, EvidenceJsonContext.Default.DeclarationRecord)!;
            if (d.TypeId != id || d != declarationsInput[row]) throw new InvalidDataException("Declaration changed");
        }
        else
        {
            var e = JsonSerializer.Deserialize(line, EvidenceJsonContext.Default.EvidenceRecord)!;
            if (e.RelationId != id || e != evidenceInput[row]) throw new InvalidDataException("Evidence changed");
        }
        offset = end + 1;
        row++;
    }
}
if (offset != bytes.Length || row != (declarations ? declarationsInput.Length : evidenceInput.Length))
    throw new InvalidDataException("Wrong record count or trailing bytes");
Console.WriteLine(JsonSerializer.Serialize(new
{
    inputSha256 = inputHash,
    outputSha256 = Convert.ToHexStringLower(SHA256.HashData(bytes)),
    records = row,
    milliseconds = watch.Elapsed.TotalMilliseconds,
    allocatedBytes = allocated,
    peakBytes = peak,
    runtime = Environment.Version.ToString()
}));

static string HashRecords<T>(IEnumerable<T> records, JsonTypeInfo<T> type)
{
    using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    foreach (var record in records)
    {
        hash.AppendData(JsonSerializer.SerializeToUtf8Bytes(record, type));
        hash.AppendData("\n"u8);
    }
    return Convert.ToHexStringLower(hash.GetHashAndReset());
}
