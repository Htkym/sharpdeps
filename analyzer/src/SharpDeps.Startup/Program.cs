using System.Reflection;
using SharpDeps.Cli;
using SharpDeps.Mcp;

var executable = Environment.ProcessPath!;
var version = typeof(Program).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion.ToLowerInvariant();
var windows = OperatingSystem.IsWindows();
var rid = windows ? "win-x64" : "linux-x64";
var directory = Path.Combine(Path.GetDirectoryName(executable)!, ".store", "sharpdeps", version, "sharpdeps." + rid,
    version, "tools", "net11.0", rid);

ReadOnlyMemory<byte> prefix = default;
CliWorkspace? trustedIndex = null;
StartupInput? startup = null;
var modern = false;
var mcp = args is ["mcp", ..];
if (mcp && OperatingSystem.IsLinux()) AppContext.SetSwitch("System.Globalization.Invariant", true);
if (mcp || args is ["sync", ..] && args.Contains("--trusted") && !args.Contains("--full") && !args.Contains("--check"))
{
    DllImportResolver resolve = (name, _, _) =>
        name == "e_sqlite3" ? NativeLibrary.Load(Path.Combine(directory, windows ? "e_sqlite3.dll" : "libe_sqlite3.so")) : 0;
    NativeLibrary.SetDllImportResolver(typeof(SQLitePCL.SQLite3Provider_e_sqlite3).Assembly, resolve);
    using var cancellation = new CancellationTokenSource();
    ConsoleCancelEventHandler stop = (_, e) => { e.Cancel = true; cancellation.Cancel(); };
    Console.CancelKeyPress += stop;
    int result;
    try
    {
        if (mcp)
        {
            var host = CliArguments.Parse(args);
            var workspace = CliWorkspace.Resolve(host);
            using var input = Console.OpenStandardInput();
            using var output = Console.OpenStandardOutput();
            var transport = new McpHost(output);
            if (host.Has("trusted") && File.Exists(workspace.IndexPath))
            {
                trustedIndex = workspace;
                prefix = transport.InitializeAsync(input, cancellation.Token).GetAwaiter().GetResult();
                NativeLibrary.SetDllImportResolver(typeof(IndexToolSession).Assembly, resolve);
            }
            else
            {
                prefix = transport.DiscoverAsync(input,
                    (name, arguments) => CliApplication.ToolError(host, workspace, name, arguments) is { } e
                        ? CliApplication.Message(e.Code, e) : null, cancellation.Token).GetAwaiter().GetResult();
                if (prefix.IsEmpty) return 0;
            }
            if (!host.Has("root")) args = [.. args, "--root", workspace.Root];
            if (!host.Has("index") && !host.Has("local-index") && !workspace.WorktreeReadonly)
                args = [.. args, "--index", workspace.IndexPath];
            modern = transport.ModernSession;
            if (trustedIndex != null && !workspace.WorktreeReadonly)
                startup = new StartupInput(workspace, host, prefix, modern);
            result = CliApplication.ManagedCommand;
        }
        else
        {
            var reserved = windows && GC.TryStartNoGCRegion(16L << 20, 6L << 20, disallowFullBlockingGC: true);
            try { result = CliApplication.TryStandaloneAsync(args, Console.Out, Console.Error, cancellation.Token).GetAwaiter().GetResult(); }
            finally
            {
                if (reserved && System.Runtime.GCSettings.LatencyMode == System.Runtime.GCLatencyMode.NoGCRegion)
                {
                    try { GC.EndNoGCRegion(); }
                    catch (InvalidOperationException) { }
                }
            }
        }
    }
    catch (Exception ex) when (mcp && ex is not OutOfMemoryException)
    {
        var failure = CliApplication.GraphFailure(ex);
        Console.Error.WriteLine(failure.Code);
        return failure.ExitCode;
    }
    finally { Console.CancelKeyPress -= stop; }
    if (result != CliApplication.ManagedCommand) return result;
    if (cancellation.IsCancellationRequested)
    {
        startup?.Dispose();
        return 130;
    }
}
var graph = trustedIndex != null ? Task.Run(() => PrefetchGraph(trustedIndex)) : null;
Task? assemblies = null;
try { return LaunchManaged(); }
catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
{
    Console.Error.WriteLine($"sharpdeps: unable to load the .NET host. {error.Message}");
    return 1;
}
finally
{
    startup?.Dispose();
    graph?.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing).GetAwaiter().GetResult();
    assemblies?.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing).GetAwaiter().GetResult();
}

unsafe int LaunchManaged()
{
    var nethost = NativeLibrary.Load(Path.Combine(directory, windows ? "nethost.dll" : "libnethost.so"));
    var locate = (delegate* unmanaged<void*, nuint*, void*, int>)NativeLibrary.GetExport(nethost, "get_hostfxr_path");
    nuint capacity = 32768;
    byte* buffer = stackalloc byte[65536];
    var error = locate(buffer, &capacity, null);
    if (error != 0)
    {
        Console.Error.WriteLine($"sharpdeps: cannot find the .NET runtime (0x{error:x8}).");
        return error;
    }
    var fxr = Marshal.PtrToStringAuto((nint)buffer)!;
    var dotnet = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(fxr)!, "..", "..", ".."));
    var app = Path.Combine(directory, "SharpDeps.Cli.dll");
    if (trustedIndex != null)
    {
        var runtime = Path.Combine(dotnet, "shared", "Microsoft.NETCore.App", Path.GetFileName(Path.GetDirectoryName(fxr))!);
        assemblies = Task.Run(() => PrefetchRuntime(runtime, directory));
    }
    var values = new nint[args.Length + 6];
    try
    {
        fixed (nint* argv = values)
        {
            var replaceProcess = !windows && !mcp;
            var first = replaceProcess ? 2 : 1;
            argv[0] = Marshal.StringToCoTaskMemAuto(replaceProcess ? Path.Combine(dotnet, "dotnet") : executable);
            for (var i = 0; i < args.Length; i++) argv[first + i] = Marshal.StringToCoTaskMemAuto(args[i]);
            if (replaceProcess)
            {
                var exec = (delegate* unmanaged<nint, nint*, int>)NativeLibrary.GetExport(NativeLibrary.GetMainProgramHandle(), "execv");
                argv[1] = Marshal.StringToCoTaskMemUTF8(app);
                exec(argv[0], argv);
                Console.Error.WriteLine("sharpdeps: unable to start dotnet.");
                return 1;
            }
            var handle = NativeLibrary.Load(fxr);
            var root = values[^4] = Marshal.StringToCoTaskMemAuto(dotnet);
            var path = values[^3] = Marshal.StringToCoTaskMemAuto(app);
            if (mcp)
            {
                var type = values[^2] = Marshal.StringToCoTaskMemAuto("Program, SharpDeps.Cli");
                var method = values[^1] = Marshal.StringToCoTaskMemAuto("ResumeMcp");
                return Resume(handle, argv, root, path, type, method);
            }
            var host = (delegate* unmanaged[Cdecl]<int, nint*, nint, nint, nint, int>)
                NativeLibrary.GetExport(handle, "hostfxr_main_startupinfo");
            return host(args.Length + 1, argv, argv[0], root, path);
        }
    }
    finally
    {
        foreach (var value in values) Marshal.FreeCoTaskMem(value);
    }
}

unsafe int Resume(nint host, nint* argv, nint root, nint path, nint type, nint method)
{
    const int getFunctionPointer = 6;
    var initialize = (delegate* unmanaged[Cdecl]<int, nint*, nint*, nint*, int>)
        NativeLibrary.GetExport(host, "hostfxr_initialize_for_dotnet_command_line");
    var get = (delegate* unmanaged[Cdecl]<nint, int, nint*, int>)NativeLibrary.GetExport(host, "hostfxr_get_runtime_delegate");
    var close = (delegate* unmanaged[Cdecl]<nint, int>)NativeLibrary.GetExport(host, "hostfxr_close");
    nint* parameters = stackalloc nint[] { 3 * IntPtr.Size, argv[0], root };
    nint context;
    var result = initialize(1, &path, parameters, &context);
    if (result != 0) return result;
    try
    {
        nint resolve;
        result = get(context, getFunctionPointer, &resolve);
        if (result != 0) return result;
        var lookup = (delegate* unmanaged[Stdcall]<nint, nint, nint, nint, nint, nint*, int>)resolve;
        nint entry;
        result = lookup(type, method, -1, 0, 0, &entry);
        if (result != 0) return result;
        var run = (delegate* unmanaged<nint*, int, nint, int, int, nint, int>)entry;
        if (startup != null)
        {
            var state = GCHandle.Alloc(startup);
            try
            {
                var receive = (delegate* unmanaged<nint, nint, int, int>)&StartupInput.Receive;
                return run(argv + 1, args.Length, GCHandle.ToIntPtr(state), 0, 0, (nint)receive);
            }
            finally { state.Free(); }
        }
        fixed (byte* bytes = prefix.Span)
            return run(argv + 1, args.Length, (nint)bytes, prefix.Length, modern ? 1 : 0, 0);
    }
    finally { close(context); }
}

[DllImport("libc", ExactSpelling = true)]
static extern int fcntl(int descriptor, int command, int minimum);

static void ReserveDescriptorTable()
{
    const int standardInput = 0, duplicateCloseOnExec = 1030;
    using var duplicate = new Microsoft.Win32.SafeHandles.SafeFileHandle(
        fcntl(standardInput, duplicateCloseOnExec, 128), ownsHandle: true);
}

static void PrefetchGraph(CliWorkspace workspace)
{
    if (OperatingSystem.IsLinux()) ReserveDescriptorTable();
    var uuid = CliWorkspaceState.Open(workspace.BaseRoot, false).WorkspaceUuid;
    using var reader = IndexReader.Open(workspace.IndexPath, uuid);
    using var command = reader.Command("""
        SELECT value FROM meta WHERE key IN ('csr_rows','csr_index_v2','impact_targets_v1')
            AND typeof(value)='blob' AND length(value)<=8388608
        """);
    using var rows = command.ExecuteReader();
    while (rows.Read()) { }
}

static void PrefetchRuntime(string runtime, string directory)
{
    var windows = OperatingSystem.IsWindows();
    string[] framework = [windows ? "hostpolicy.dll" : "libhostpolicy.so", "Microsoft.NETCore.App.runtimeconfig.json", "Microsoft.NETCore.App.deps.json",
        windows ? "coreclr.dll" : "libcoreclr.so", "System.Private.CoreLib.dll",
        windows ? "clrjit.dll" : "libclrjit.so", "System.Console.dll", "System.Runtime.dll", "System.Runtime.InteropServices.dll",
        "System.Collections.dll", "System.Linq.dll", "System.Memory.dll", "System.Text.Json.dll", "System.IO.Pipelines.dll",
        "System.Data.Common.dll", "System.ComponentModel.TypeConverter.dll", "System.Text.RegularExpressions.dll",
        "System.Text.Encodings.Web.dll", "System.Security.Cryptography.dll",
        "System.Diagnostics.Process.dll", "System.IO.Pipes.dll", "System.Net.Primitives.dll", "System.Net.Sockets.dll",
        "System.Diagnostics.DiagnosticSource.dll", .. windows ? Array.Empty<string>() :
            ["libcoreclrtraceptprovider.so", "libSystem.Native.so", "libSystem.Security.Cryptography.Native.OpenSsl.so"]];
    string[] tool = ["SharpDeps.Cli.runtimeconfig.json", "SharpDeps.Cli.deps.json", "SharpDeps.Cli.dll", "SharpDeps.Index.dll",
        "SharpDeps.Mcp.dll", windows ? "e_sqlite3.dll" : "libe_sqlite3.so", "Microsoft.Data.Sqlite.dll", "SQLitePCLRaw.core.dll",
        "SQLitePCLRaw.provider.e_sqlite3.dll", "SharpDeps.Analysis.Core.dll", "SharpDeps.Analysis.Markdown.dll",
        "Syntamark.dll", "SharpDeps.Analysis.Contracts.dll"];
    Parallel.For(0, framework.Length + tool.Length, new ParallelOptions { MaxDegreeOfParallelism = windows ? 2 : -1 }, i =>
    {
        const int willNeed = 3, block = 2 << 20;
        var path = i < framework.Length ? Path.Combine(runtime, framework[i]) : Path.Combine(directory, tool[i - framework.Length]);
        try
        {
            using var file = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (windows)
            {
                RandomAccess.Read(file, stackalloc byte[4096], 0);
                return;
            }
            var length = Math.Min(RandomAccess.GetLength(file), 32L << 20);
            for (long offset = 0; offset < length; offset += block)
                posix_fadvise(file, offset, block, willNeed);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    });
}

[DllImport("libc", ExactSpelling = true)]
static extern int posix_fadvise(Microsoft.Win32.SafeHandles.SafeFileHandle file, long offset, long length, int advice);
