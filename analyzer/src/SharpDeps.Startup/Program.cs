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
var mcp = windows && args is ["mcp", ..];
if (mcp || args is ["sync", ..] && args.Contains("--trusted") && !args.Contains("--full") && !args.Contains("--check"))
{
    NativeLibrary.SetDllImportResolver(typeof(SQLitePCL.SQLite3Provider_e_sqlite3).Assembly, (name, _, _) =>
        name == "e_sqlite3" ? NativeLibrary.Load(Path.Combine(directory, windows ? "e_sqlite3.dll" : "libe_sqlite3.so")) : 0);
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
                prefix = transport.InitializeAsync(input, cancellation.Token).GetAwaiter().GetResult();
            else
            {
                prefix = transport.DiscoverAsync(input,
                    (name, arguments) => CliApplication.ToolError(host, workspace, name, arguments) is { } e
                        ? CliApplication.Message(e.Code, e) : null, cancellation.Token).GetAwaiter().GetResult();
                if (prefix.IsEmpty) return 0;
                if (!host.Has("root")) args = [.. args, "--root", workspace.Root];
                if (!host.Has("index") && !workspace.WorktreeReadonly)
                    args = [.. args, "--index", workspace.IndexPath];
            }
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
    if (cancellation.IsCancellationRequested) return 130;
}
try { return LaunchManaged(); }
catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
{
    Console.Error.WriteLine($"sharpdeps: unable to load the .NET host. {error.Message}");
    return 1;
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
    var values = new nint[args.Length + 3];
    try
    {
        fixed (nint* argv = values)
        {
            var first = windows ? 1 : 2;
            argv[0] = Marshal.StringToCoTaskMemAuto(windows ? executable : Path.Combine(dotnet, "dotnet"));
            for (var i = 0; i < args.Length; i++) argv[first + i] = Marshal.StringToCoTaskMemAuto(args[i]);
            if (!windows)
            {
                var exec = (delegate* unmanaged<nint, nint*, int>)NativeLibrary.GetExport(NativeLibrary.GetMainProgramHandle(), "execv");
                argv[1] = Marshal.StringToCoTaskMemUTF8(app);
                exec(argv[0], argv);
                Console.Error.WriteLine("sharpdeps: unable to start dotnet.");
                return 1;
            }
            var handle = NativeLibrary.Load(fxr);
            fixed (char* root = dotnet, path = app)
            {
                if (!prefix.IsEmpty)
                    return Resume(handle, argv, root, path);
                var host = (delegate* unmanaged[Cdecl]<int, nint*, nint, char*, char*, int>)
                    NativeLibrary.GetExport(handle, "hostfxr_main_startupinfo");
                return host(args.Length + 1, argv, argv[0], root, path);
            }
        }
    }
    finally
    {
        foreach (var value in values) Marshal.FreeCoTaskMem(value);
    }
}

unsafe int Resume(nint host, nint* argv, char* root, char* path)
{
    const int getFunctionPointer = 6;
    var initialize = (delegate* unmanaged[Cdecl]<int, char**, nint*, nint*, int>)
        NativeLibrary.GetExport(host, "hostfxr_initialize_for_dotnet_command_line");
    var get = (delegate* unmanaged[Cdecl]<nint, int, nint*, int>)NativeLibrary.GetExport(host, "hostfxr_get_runtime_delegate");
    var close = (delegate* unmanaged[Cdecl]<nint, int>)NativeLibrary.GetExport(host, "hostfxr_close");
    nint* parameters = stackalloc nint[] { 3 * IntPtr.Size, argv[0], (nint)root };
    nint context;
    var result = initialize(1, &path, parameters, &context);
    if (result != 0) return result;
    try
    {
        nint resolve;
        result = get(context, getFunctionPointer, &resolve);
        if (result != 0) return result;
        var lookup = (delegate* unmanaged[Stdcall]<char*, char*, nint, nint, nint, nint*, int>)resolve;
        nint entry;
        fixed (char* type = "Program, SharpDeps.Cli", method = "ResumeMcp")
            result = lookup(type, method, -1, 0, 0, &entry);
        if (result != 0) return result;
        fixed (byte* bytes = prefix.Span)
            return ((delegate* unmanaged<nint*, int, byte*, int, int>)entry)(argv + 1, args.Length, bytes, prefix.Length);
    }
    finally { close(context); }
}
