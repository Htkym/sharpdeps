using System.IO.MemoryMappedFiles;
using System.Reflection;

internal static class StartupHook
{
    public static void Initialize()
    {
        if (Assembly.GetEntryAssembly()?.GetName().Name != "SharpDeps.Cli"
            || Environment.GetEnvironmentVariable("SHARPDEPS_ALLOCATION_PROBE") is not { } path) return;
        var file = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
        var map = MemoryMappedFile.CreateFromFile(file, null, 0, MemoryMappedFileAccess.ReadWrite, HandleInheritability.None, false);
        var view = map.CreateViewAccessor();
        AppDomain.CurrentDomain.ProcessExit += (_, _) => view.Write(16, GC.GetTotalAllocatedBytes(true));
        if (Environment.GetCommandLineArgs().ElementAtOrDefault(1) != "mcp") return;
        new Thread(() =>
        {
            int previous = 0;
            var spin = new SpinWait();
            while (true)
            {
                var request = view.ReadInt32(0);
                if (request == previous)
                {
                    spin.SpinOnce();
                    continue;
                }
                previous = request;
                view.Write(8, GC.GetTotalAllocatedBytes(true));
                view.Write(4, request);
                spin.Reset();
            }
        }) { IsBackground = true }.Start();
    }
}
