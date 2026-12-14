using System.IO;
using System.Linq;
using System.Text.Json.Nodes;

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
