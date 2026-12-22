using System.Reflection;
using System.Runtime.InteropServices;
using SharpDeps.Cli;

var executable = Environment.ProcessPath!;
var version = typeof(Program).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion.ToLowerInvariant();
var windows = OperatingSystem.IsWindows();
var rid = windows ? "win-x64" : "linux-x64";
var directory = Path.Combine(Path.GetDirectoryName(executable)!, ".store", "sharpdeps", version, "sharpdeps." + rid,
    version, "tools", "net11.0", rid);

if (args is ["sync", ..] && args.Contains("--trusted") && !args.Contains("--full") && !args.Contains("--check"))
{
    NativeLibrary.SetDllImportResolver(typeof(SQLitePCL.SQLite3Provider_e_sqlite3).Assembly, (name, _, _) =>
        name == "e_sqlite3" ? NativeLibrary.Load(Path.Combine(directory, windows ? "e_sqlite3.dll" : "libe_sqlite3.so")) : 0);
    using var cancellation = new CancellationTokenSource();
    ConsoleCancelEventHandler stop = (_, e) => { e.Cancel = true; cancellation.Cancel(); };
    Console.CancelKeyPress += stop;
    int result;
    try
    {
        result = CliApplication.TryStandaloneAsync(args, Console.Out, Console.Error, cancellation.Token).GetAwaiter().GetResult();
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
            var host = (delegate* unmanaged[Cdecl]<int, nint*, nint, char*, char*, int>)NativeLibrary.GetExport(
                NativeLibrary.Load(fxr), "hostfxr_main_startupinfo");
            fixed (char* root = dotnet, path = app)
                return host(args.Length + 1, argv, argv[0], root, path);
        }
    }
    finally
    {
        foreach (var value in values) Marshal.FreeCoTaskMem(value);
    }
}
