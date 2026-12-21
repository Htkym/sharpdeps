using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.Json.Nodes;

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
