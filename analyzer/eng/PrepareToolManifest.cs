using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.Loader;
using System.Text.Json.Nodes;

if (args is ["--profile", var image, var sdk, var profile])
{
    CreateStartupProfile(image, sdk, profile);
    return;
}

if (args is ["--compress", var packagePath])
{
    var temporary = Path.Combine(Path.GetDirectoryName(packagePath)!, Path.GetRandomFileName());
    var compact = ZipFile.Open(temporary, ZipArchiveMode.Create);
    try
    {
        using (compact)
        using (var original = ZipFile.OpenRead(packagePath))
        {
            if (original.GetEntry(".signature.p7s") != null) return;
            compact.Comment = original.Comment;
            foreach (var source in original.Entries)
            {
                var entry = compact.CreateEntry(source.FullName, CompressionLevel.SmallestSize);
                entry.LastWriteTime = source.LastWriteTime;
                entry.ExternalAttributes = source.ExternalAttributes;
                entry.Comment = source.Comment;
                using var input = source.Open();
                using var output = entry.Open();
                input.CopyTo(output);
            }
        }
        if (new FileInfo(temporary).Length < new FileInfo(packagePath).Length)
            File.Move(temporary, packagePath, overwrite: true);
    }
    finally { File.Delete(temporary); }
    return;
}

var manifest = JsonNode.Parse(File.ReadAllBytes(args[0]))!;
var framework = manifest["runtimeTarget"]!["name"]!.GetValue<string>();
var packages = manifest["targets"]![framework]!.AsObject().Select(pair => pair.Value!);
var rid = args[2];
foreach (var name in args.Skip(4))
{
    var package = packages.Single(p => p["runtime"] is JsonObject runtime
        && runtime.Any(pair => Path.GetFileName(pair.Key) == name));
    var path = $"runtimes/{rid}/lib/{args[3]}/{name}";
    var assets = package["runtimeTargets"] ??= new JsonObject();
    assets[path] = new JsonObject { ["rid"] = rid, ["assetType"] = "runtime", ["localPath"] = path };
}
File.WriteAllText(args[1], manifest.ToJsonString());

static void CreateStartupProfile(string image, string sdk, string output)
{
    string[] paths = [Path.GetDirectoryName(image)!, Path.Combine(sdk, "DotnetTools", "dotnet-format"), sdk];
    AssemblyLoadContext.Default.Resolving += (context, name) =>
    {
        foreach (var directory in paths)
        {
            var path = Path.Combine(directory, name.Name + ".dll");
            if (File.Exists(path)) return context.LoadFromAssemblyPath(path);
        }
        return null;
    };

    var assembly = Assembly.LoadFrom(image);
    var profile = new PersistedAssemblyBuilder(new AssemblyName("Startup"), typeof(object).Assembly);
    var module = profile.DefineDynamicModule("Startup");
    const MethodAttributes global = MethodAttributes.Public | MethodAttributes.Static;
    var groups = module.DefineGlobalMethod("AssemblyDictionary", global, typeof(void), Type.EmptyTypes).GetILGenerator();
    var methods = module.DefineGlobalMethod("StartupMethods", global, typeof(void), Type.EmptyTypes);
    groups.Emit(OpCodes.Ldstr, assembly.GetName().Name + ";");
    groups.Emit(OpCodes.Ldtoken, methods);
    groups.Emit(OpCodes.Pop);
    groups.Emit(OpCodes.Ret);

    var body = methods.GetILGenerator();
    const BindingFlags declared = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static |
        BindingFlags.Instance | BindingFlags.DeclaredOnly;
    foreach (var type in assembly.GetTypes())
    {
        var owner = type;
        while (owner.DeclaringType is { } parent) owner = parent;
        foreach (var method in type.GetMethods(declared).Cast<MethodBase>().Concat(type.GetConstructors(declared)))
        {
            if (method.IsAbstract || method.ContainsGenericParameters || !OnStartupPath(owner, method) ||
                method.GetMethodBody() is null) continue;
            if (method is ConstructorInfo ctor) body.Emit(OpCodes.Ldtoken, module.GetMethodMetadataToken(ctor));
            else body.Emit(OpCodes.Ldtoken, (MethodInfo)method);
            body.Emit(OpCodes.Pop);
        }
    }
    if (body.ILOffset == 0) throw new InvalidDataException($"No startup methods in {image}.");
    body.Emit(OpCodes.Ret);
    module.CreateGlobalFunctions();
    profile.Save(output);
}

static bool OnStartupPath(Type owner, MethodBase method) => owner.Name switch
{
    "Program" or "CliApplication" or "CliArguments" or "CliPaths" or "CliIndexOptions" or "CliIndexBuild"
        or "CliWorkspace" or "CliWorkspaceState" or "SyncPlan" or "IncrementalSyncPlanner" or "SdkRoslyn"
        or "CoordinatorProtocol" or "CoordinatorUpdate" or "CoordinatorOwner" or "CoordinatorResult"
        or "SyncInputs" or "IndexDatabase" or "IndexPaths" or "MarkdownTransaction" or "MarkdownBindings"
        or "DocumentPartition" or "IndexStage" or "IndexFile" or "IndexSnapshot" or "IndexDocumentIdentity"
        or "IndexSectionIdentity" or "IndexSearchText" or "ParagraphProof" or "DocumentKeys" or "SearchTokenizer"
        or "EvidenceParts" or "SavedEvidence" or "SnapshotEncoder" or "SnapshotDecoder" or "FreshnessChecker"
        or "HarnessIdentity" or "MarkdownIdentity" or "PhaseMetrics" or "SourceTextEncoding" => true,
    "GraphProjection" => method.Name is ".cctor" or "Terms" or "LineStarts",
    "CsrGraphCache" => method.IsConstructor || method.Name is ".cctor" or "Load" or "MergeChildren" or "Merge"
        or "Source" or "Target" or "get_Edges" or "PackOrdered" or "Encode"
        || method.Name.StartsWith("<Load>", StringComparison.Ordinal),
    "CliIndexer" => StartupMethod(method.Name) && StartupMethod(method.DeclaringType!.Name),
    "IndexSnapshotValidator" => method.Name is "ValidateRelativePath" or "Identifier" or "PrintableAscii" or "Require",
    "SourceDelta" => method.Name == "RequiresCatalog",
    "CliProjectReuse" => method.Name == "IsExecutionDiagnostic",
    "Identity" => method.Name == "FormatId",
    "IndexWriter" => method.DeclaringType!.Name == "MarkdownInputCheck"
        || method.Name is "RequireTrust" or "get_BeforePublish" or "get_IndexPath" or "get_CanonicalRoot" or "get_WorkspaceUuid"
        || method.IsConstructor || method.Name == "Dispose" || method.Name.StartsWith("Open", StringComparison.Ordinal)
        || method.Name.Contains("Markdown") || method.Name.Contains("Append"),
    _ => false
};

static bool StartupMethod(string name) => !name.Contains("BuildCoreAsync") && !name.Contains("Member")
    && !name.Contains("Content") && !name.Contains("Source") && !name.Contains("Call")
    && !name.Contains("Catalog") && !name.Contains("Edit") && !name.Contains("RazorMarkup");
