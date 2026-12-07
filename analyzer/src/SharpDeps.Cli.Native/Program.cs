using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using SharpDeps.Cli;

if (args.Length > 0 && CliApplication.IsGraphCommand(args[0].ToLowerInvariant()))
{
    using var cancellation = new CancellationTokenSource();
    ConsoleCancelEventHandler cancel = (_, e) => { e.Cancel = true; cancellation.Cancel(); };
    Console.CancelKeyPress += cancel;
    try
    {
        var options = CliArguments.Parse(args);
        var result = CliApplication.GraphCommand(options, cancellation.Token);
        Console.WriteLine(result.Json.GetRawText());
        return result.ExitCode;
    }
    catch (CliFailure) { }
    finally { Console.CancelKeyPress -= cancel; }
}

var managedCli = Path.Combine(AppContext.BaseDirectory, "managed", "SharpDeps.Cli.dll");
if (!OperatingSystem.IsWindows())
{
    UnixProcess.Exec("dotnet", ["dotnet", managedCli, .. args, null]);
    throw new Win32Exception(Marshal.GetLastPInvokeError());
}

var start = new ProcessStartInfo("dotnet", [managedCli, .. args])
{
    UseShellExecute = false,
    KillOnParentExit = true
};
Console.CancelKeyPress += (_, e) => e.Cancel = true;
using var child = Process.Start(start) ?? throw new InvalidOperationException("Could not start the managed SharpDeps CLI.");
child.WaitForExit();
return child.ExitCode;

internal static class UnixProcess
{
    [DllImport("libc", EntryPoint = "execvp", SetLastError = true)]
    internal static extern int Exec([MarshalAs(UnmanagedType.LPUTF8Str)] string executable,
        [MarshalAs(UnmanagedType.LPArray, ArraySubType = UnmanagedType.LPStr)] string?[] arguments);
}
