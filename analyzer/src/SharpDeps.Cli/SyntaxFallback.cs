namespace SharpDeps.Cli;

using System.Xml.Linq;
using Microsoft.CodeAnalysis.CSharp;
using SharpDeps.Analysis.Core.Xml;

public static partial class CliIndexer
{
    internal static Task<CliIndexBuild> BuildSyntaxOnlyAsync(CliIndexOptions options, IndexSnapshot? previous, CancellationToken token)
        => BuildAsync(options with { AllowSemanticReuse = false, Plan = null }, previous, token, null, null, null,
            static (extraction, selected) => extraction.SyntaxOnlyAsync(selected));

    private sealed partial class Extraction
    {
        internal async Task<Analysis> SyntaxOnlyAsync(HashSet<string> selected)
        {
            var targetInput = await Capture(target,"configuration");
            if (SolutionFilterTarget.IsFilter(target) && selected.Count == 0)
                selected.UnionWith(SolutionFilterTarget.Parse(target,targetInput.Text).Projects);
            var paths = WalkInputs(root,options.IndexPath,token,null).Append(target).Distinct(PathComparer).ToArray();
            var projects = new List<HarnessProjectVariant>();
            var registry = new SourceDocumentRegistry(Identity.WorkspaceRootId(root),root,workspaceId);
            var units = new List<SymbolIndexInput>();
            var owners = new Dictionary<string,List<SyntaxTree>>(PathComparer);
            var folders = paths.Where(p => p.EndsWith(".csproj",StringComparison.OrdinalIgnoreCase))
                .GroupBy(p => Path.GetDirectoryName(p)! + Path.DirectorySeparatorChar,PathComparer)
                .OrderByDescending(group => group.Key.Length).ToArray();
            foreach (var path in folders.SelectMany(group => group))
            {
                if (selected.Count != 0 && !selected.Contains(path)) continue;
                if (selected.Count == 0 && target != path)
                {
                    var relative = Path.GetRelativePath(Path.GetDirectoryName(target)!,path).Replace('\\','/');
                    if (target.EndsWith(".csproj",StringComparison.OrdinalIgnoreCase) ||
                        !targetInput.Text.Replace('\\','/').Contains(relative,StringComparison.OrdinalIgnoreCase)) continue;
                }
                var project = await Capture(path,"project");
                var file = project.File;
                var id = HarnessIdentity.ProjectId(options.WorkspaceUuid,file.RelativePath);
                manifest[file.RelativePath] = project with { File = file with { SourceId = id, Kind = "project" } };
                var xml = XElement.Parse(project.Text);
                var framework = options.TargetFramework ?? ProjectXml.GetPropertyValue(xml,"TargetFramework") ??
                    ProjectXml.GetPropertyValue(xml,"TargetFrameworks")?.Split(';')[0] ?? "unknown";
                projects.Add(new(path,id,Path.GetFileNameWithoutExtension(path),framework,options.Configuration,options.Platform));
                owners[path] = [];
            }
            if (owners.Count == 0) throw new CliIndexException("CLI_SEMANTIC_LOAD_INCOMPLETE");
            foreach (var path in paths)
            {
                token.ThrowIfCancellationRequested();
                if (!path.EndsWith(".cs",StringComparison.OrdinalIgnoreCase))
                {
                    if (IsMarkdown(path)) await Capture(path,"markdown");
                    else if (IsConfiguration(path)) await Capture(path,"configuration");
                    continue;
                }
                var owner = folders.FirstOrDefault(group => path.StartsWith(group.Key,
                    OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                    ?.FirstOrDefault(owners.ContainsKey);
                if (owner == null) continue;
                var input = await Capture(path,"source");
                var document = registry.RegisterCaptured(path,input.File.ContentHash,input.File.ByteLength);
                manifest[input.File.RelativePath] = input with { File = input.File with { SourceId = document.Id } };
                owners[owner].Add(CSharpSyntaxTree.ParseText(input.Text,path:path,cancellationToken:token));
            }
            foreach (var project in projects)
                units.Add(new(project.Key,project.Name,CSharpCompilation.Create(project.Name,owners[project.Key])));
            var index = SymbolIndexBuilder.Build(registry,units,token);
            var resolver = new SymbolResolver(units.ToDictionary(u => u.VariantId,
                u => (IReadOnlyDictionary<string,string>)new Dictionary<string,string> { [u.ProjectName] = u.VariantId }));
            var collector = new DeclarationDependencyCollector(resolver,registry,index,"syntax");
            var references = collector.Collect(units,token)
                .Where(f => !f.TargetIsExternal && f.Evidence.Kind is "signature" or "inherits" or "implements" or "typeUse").ToArray();
            var sites = new SymbolSites();
            var graph = HarnessGraphProjector.Project(options.WorkspaceUuid,snapshotId,generation,HarnessCoverage.Partial,
                projects,index,references,new(0,0,0,0),token,symbolSites:sites);
            var catalog = MakeCatalog(graph,sites,index,references,manifest.Values.Where(f => f.File.Kind == "project")
                .ToDictionary(i => i.File.SourceId,i => i.File.RelativePath));
            return new(Classify(sites,index,[]),graph,catalog,new() { ["cli.fallbackSyntaxOnly"] = 1 });
        }
    }
}
