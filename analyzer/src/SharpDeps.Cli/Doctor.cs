namespace SharpDeps.Cli;

using System.Diagnostics;

public static partial class CliApplication
{
    private static object Doctor(CliArguments options)
    {
        var workspace = CliWorkspace.Resolve(options);
        var actions = new List<string>();
        var sdks = SdkRoslyn.InstalledSdks().Distinct().ToArray();
        var tools = SdkRoslyn.ToolsPath;
        var roslyn = new[] { "Microsoft.CodeAnalysis", "Microsoft.CodeAnalysis.CSharp", "Microsoft.CodeAnalysis.Workspaces",
            "Microsoft.CodeAnalysis.CSharp.Workspaces", "Microsoft.CodeAnalysis.Workspaces.MSBuild" }
            .Where(name => tools == null || !File.Exists(Path.Combine(tools,name + ".dll"))).ToArray();
        if (sdks.Length == 0 || roslyn.Length > 0)
            actions.Add(OperatingSystem.IsWindows() ? "winget install --id Microsoft.DotNet.SDK.11 --exact" : "sudo apt-get install dotnet-sdk-11.0");
        string? global = null, requested = null;
        for (var directory = workspace.Root; directory != null; directory = Path.GetDirectoryName(directory))
        {
            var file = Path.Combine(directory,"global.json");
            CliPaths.RejectLinks(file);
            if (!File.Exists(file)) continue;
            global = file;
            try
            {
                using var stream = File.OpenRead(file);
                if (stream.Length > 1024 * 1024) throw new JsonException();
                using var doc = JsonDocument.Parse(stream, new() { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
                if (doc.RootElement.TryGetProperty("sdk",out var sdk) && sdk.TryGetProperty("version",out var version))
                {
                    requested = version.GetString();
                    if (!Version.TryParse(requested?.Split('-')[0],out var required)) throw new JsonException();
                    if (!sdks.Any(path => Directory.Exists(Path.Combine(Path.GetDirectoryName(path)!,required.ToString()))))
                        actions.Add("dotnet --list-sdks");
                }
            }
            catch (Exception error) when (error is JsonException or InvalidOperationException)
            {
                actions.Add("dotnet --info");
            }
            break;
        }
        var tar = OperatingSystem.IsWindows() ? (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';')
            .Select(p => Environment.ExpandEnvironmentVariables(p.Trim('"'))).Where(Path.IsPathFullyQualified)
            .Select(p => Path.Combine(p,"tar.exe")).Where(File.Exists).ToArray() : [];
        var git = Array.FindIndex(tar,p => p.EndsWith(@"\Git\usr\bin\tar.exe",StringComparison.OrdinalIgnoreCase));
        var system = Array.FindIndex(tar,p => CliPaths.SamePath(p,Path.Combine(Environment.SystemDirectory,"tar.exe")));
        var tarConflict = git >= 0 && (system < 0 || git < system);
        if (tarConflict) actions.Add("$env:Path = \"$env:SystemRoot\\System32;$env:Path\"");
        var index = workspace.IndexPath;
        int? schema = null;
        long? epoch = null;
        string? issue = null;
        int? ownerPid = null;
        try
        {
            if (File.Exists(index))
            {
                schema = IndexDatabase.InspectHeader(index,true);
                if (schema != IndexDatabase.CurrentSchemaVersion) actions.Add("sharpdeps sync --trusted --upgrade");
                else
                {
                    using var reader = IndexReader.OpenSaved(index,null,default);
                    epoch = reader.Generation;
                    if (reader.ReadSummary().Coverage == HarnessCoverage.Partial)
                    {
                        actions.Add("sharpdeps sync --trusted --require-complete");
                    }
                }
            }
            else actions.Add("sharpdeps sync --trusted");
            if (File.Exists(CoordinatorProtocol.MetadataPath(index)) &&
                CoordinatorProtocol.Discover(workspace.BaseRoot,index,CliWorkspaceState.Open(workspace.BaseRoot,false).WorkspaceUuid) is { } owner)
            {
                try
                {
                    using var process = Process.GetProcessById(owner.ProcessId);
                    if (!process.HasExited && Math.Abs((process.StartTime.ToUniversalTime() - DateTimeOffset.Parse(owner.ProcessStartUtc).UtcDateTime).TotalMilliseconds) < 10)
                        ownerPid = owner.ProcessId;
                }
                catch (Exception e) when (e is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
                { }
                if (ownerPid == null && CoordinatorProtocol.Discover(workspace.BaseRoot, index, owner.WorkspaceUuid) == owner)
                    issue = "COORDINATOR_OWNER_STALE";
            }
        }
        catch (Exception error) when (error is CliFailure or IndexStoreException or Microsoft.Data.Sqlite.SqliteException)
        {
            issue = GraphFailure(error).Code;
            actions.Add("sharpdeps sync --trusted --index .sharpdeps/rebuilt.sqlite");
        }
        return new
        {
            runtime = RuntimeInformation.FrameworkDescription, toolTargetFramework = "net11.0",
            sdkProbe = sdks.Length == 0 ? "missing" : "found", sdks, dotnetFormat = tools, missingRoslyn = roslyn,
            globalJson = global, requestedSdk = requested, tar, tarConflict, index, schema, epoch, ownerPid, issue, actions
        };
    }
}
