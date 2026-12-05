using System.Diagnostics;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

var package = Path.GetFullPath(args[0]);
const string id = "Newtonsoft.Json";
const string version = "13.0.3";
var archiveName = $"{id.ToLowerInvariant()}.{version}.nupkg";
var files = Directory.EnumerateFiles(package, "*", SearchOption.AllDirectories).ToDictionary(
    file => Path.GetRelativePath(package, file).Replace('\\', '/'), File.ReadAllBytes, StringComparer.OrdinalIgnoreCase);
var archive = files[archiveName];
var entries = new SortedDictionary<string, string>(StringComparer.Ordinal);
using (var zip = new ZipArchive(new MemoryStream(archive)))
foreach (var entry in zip.Entries)
{
    using var expanded = entry.Open();
    var digest = SHA256.HashData(expanded);
    if (files.TryGetValue(entry.FullName, out var restored) && !SHA256.HashData(restored).AsSpan().SequenceEqual(digest))
        throw new InvalidDataException($"Restored entry differs: {entry.FullName}");
    entries.Add(entry.FullName, Convert.ToHexStringLower(digest));
}
var variants = new[] { Load(args[1]), Load(args[2]) };
var outputs = variants.Select(validate => validate()).ToArray();
var equivalent = outputs[0] == outputs[1] && outputs[0] == JsonDocument.Parse(files[".nupkg.metadata"]).RootElement.GetProperty("contentHash").GetString();
if (!equivalent) throw new InvalidDataException("The package validation results differ.");
const int iterations = 3;
var samples = new List<object>();
for (var round = 0; round < 5; round++)
for (var slot = 0; slot < 2; slot++)
{
    var index = (round + slot) % 2;
    var allocated = GC.GetAllocatedBytesForCurrentThread();
    var timer = Stopwatch.GetTimestamp();
    for (var iteration = 0; iteration < iterations; iteration++)
        if (variants[index]() != outputs[index]) throw new InvalidDataException("The measured result changed.");
    var elapsed = Stopwatch.GetElapsedTime(timer).TotalMilliseconds;
    var bytes = GC.GetAllocatedBytesForCurrentThread() - allocated;
    samples.Add(new { variant = index == 0 ? "before" : "candidate", milliseconds = elapsed / iterations, allocatedBytes = (double)bytes / iterations });
}
File.WriteAllText(args[3], JsonSerializer.Serialize(new { runtime = Environment.Version.ToString(), inputSha256 = Convert.ToHexStringLower(SHA256.HashData(archive)),
    equivalent, iterations, samples, outputs, expandedEntrySha256 = entries },
    new JsonSerializerOptions { TypeInfoResolver = new DefaultJsonTypeInfoResolver() }));

Func<string> Load(string path)
{
    path = Path.GetFullPath(path);
    var context = new AssemblyLoadContext(Path.GetFileName(Path.GetDirectoryName(path)!), isCollectible: true);
    var resolver = new AssemblyDependencyResolver(path);
    context.Resolving += (loadContext, name) => resolver.ResolveAssemblyToPath(name) is { } resolved ? loadContext.LoadFromAssemblyPath(resolved) : null;
    var proof = context.LoadFromAssemblyPath(path).GetType("SharpDeps.Cli.CliReuseProof", throwOnError: true)!;
    const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance;
    ConstructorInfo Constructor(string name, Type[] parameters) => proof.GetNestedType(name, BindingFlags.NonPublic)!
        .GetConstructor(flags, null, parameters, null)!;
    var proofBudgetType = proof.GetNestedType("ProofBudget", BindingFlags.NonPublic)!;
    var proofBudget = Constructor("ProofBudget", [typeof(CancellationToken), proofBudgetType, typeof(bool)]);
    var inputBudget = Constructor("PackageSetInputBudget", [proofBudgetType]);
    var passBudget = Constructor("PackageSetPassBudget", []);
    var spec = Constructor("PackageSpec", [typeof(string), typeof(string), typeof(string)]).Invoke(["Fixture.csproj", id, version]);
    var validate = proof.GetMethod("ValidatePackageSetArchive", BindingFlags.Static | BindingFlags.NonPublic)!;
    return () =>
    {
        object?[] parameters = [files, spec, inputBudget.Invoke([proofBudget.Invoke([CancellationToken.None, null, false])]), passBudget.Invoke([]), null];
        if (validate.Invoke(null, parameters) is not true) throw new InvalidDataException($"Package validation failed in {path}.");
        return (string)parameters[4]!;
    };
}
