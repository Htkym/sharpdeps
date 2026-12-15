namespace SharpDeps.Cli;

using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

internal sealed class LinuxWatch(SafeFileHandle monitor)
{
    private const int NonBlocking = 0x800, CloseOnExec = 0x80000;
    private const uint Modify = 2, Attributes = 4, Open = 32, Move = 0xc0, Create = 0x100, Delete = 0x200,
        DeleteSelf = 0x400, MoveSelf = 0x800, OnlyDirectory = 0x01000000, NoFollow = 0x02000000;
    private const UnixFileMode Private = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    internal static SafeFileHandle Reserve(CliIndexOptions options)
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
        var path = CliPaths.InRoot(options.Root, options.IndexPath + ".writer.lock");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!, Private | UnixFileMode.UserExecute);
        CliPaths.RejectLinks(path);
        try
        {
            var lease = File.OpenHandle(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            try
            {
                File.SetUnixFileMode(lease, Private);
                RandomAccess.SetLength(lease, 0);
                return lease;
            }
            catch { lease.Dispose(); throw; }
        }
        catch (IOException) { throw new CliFailure("INDEX_BUSY", 6); }
    }

    internal static SafeFileHandle CreateMonitor() => new(inotify_init1(NonBlocking | CloseOnExec), true);

    internal static SafeFileHandle InheritMonitor(int fd)
    {
        const int getStatus = 3;
        if ((fcntl(fd, getStatus, 0) & NonBlocking) == 0) throw new CliFailure("INDEX_BUSY", 6);
        return Inherit(fd, "anon_inode:inotify");
    }

    private static SafeFileHandle Inherit(int fd, string expected)
    {
        const int setFlags = 2, closeOnExec = 1;
        if (fd < 3 || fcntl(fd, setFlags, closeOnExec) != 0 || new FileInfo($"/proc/self/fd/{fd}").LinkTarget != expected)
            throw new CliFailure("INDEX_BUSY", 6);
        return new(fd, true);
    }

    internal static SafeFileHandle InheritLease(int fd, string path, int parent)
    {
        const int getStatus = 3, accessMask = 3, readWrite = 2;
        if (parent != getppid() || fd < 3 || (fcntl(fd, getStatus, 0) & accessMask) != readWrite)
            throw new CliFailure("INDEX_BUSY", 6);
        var expected = parent.ToString(System.Globalization.CultureInfo.InvariantCulture);
        foreach (var line in File.ReadLines($"/proc/self/fdinfo/{fd}"))
            if (line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries) is
                ["lock:", _, "FLOCK", "ADVISORY", "WRITE", var pid, _, "0", "EOF"] && pid == expected)
                return Inherit(fd, path + ".writer.lock");
        throw new CliFailure("INDEX_BUSY", 6);
    }

    private readonly List<int> registrations = [];

    private bool Add(string path, uint mask)
    {
        var id = inotify_add_watch(monitor, path, mask | NoFollow);
        if (id < 0) return false;
        registrations.Add(id);
        return true;
    }

    internal bool Arm(CoordinatorOwner owner, CancellationToken token)
    {
        if (!Add(CoordinatorProtocol.MetadataPath(owner.IndexPath), Open | Attributes | DeleteSelf | MoveSelf))
            return false;
        var pending = new Stack<string>();
        pending.Push(owner.Root);
        while (pending.TryPop(out var directory))
        {
            token.ThrowIfCancellationRequested();
            if (!Add(directory, Modify | Move | Create | Delete | DeleteSelf | MoveSelf | OnlyDirectory))
                return false;
            if (Path.GetFileName(directory).Equals("obj", StringComparison.OrdinalIgnoreCase) && directory != owner.Root)
                continue;
            foreach (var entry in new DirectoryInfo(directory).EnumerateDirectories())
                if (CliIndexer.IsWatchDirectory(entry.Name) && (entry.Attributes & FileAttributes.ReparsePoint) == 0)
                    pending.Push(entry.FullName);
        }
        return true;
    }

    internal void Disarm()
    {
        if (registrations.Count == 0) return;
        foreach (var registration in registrations) inotify_rm_watch(monitor, registration);
        registrations.Clear();
        var buffer = new byte[4096];
        while (Read(monitor, buffer, (nuint)buffer.Length) > 0) { }
    }

    internal static bool Wait(SafeFileHandle changes, TimeSpan period, CancellationToken token)
    {
        byte[]? buffer = null;
        var end = Environment.TickCount64 + (long)period.TotalMilliseconds;
        var wait = new PollFd { File = changes.DangerousGetHandle().ToInt32(), Events = 1 };
        while (!token.IsCancellationRequested)
        {
            var delay = (int)Math.Min(250, end - Environment.TickCount64);
            if (delay <= 0) return false;
            var result = Poll(ref wait, 1, delay);
            if (result > 0 && HasInput(changes, buffer ??= new byte[4096])) return true;
            if (result < 0 && Marshal.GetLastPInvokeError() != 4) throw new IOException();
        }
        return false;
    }

    private static bool HasInput(SafeFileHandle changes, byte[] buffer)
    {
        const uint directory = 0x40000000;
        const int header = 16;
        var count = Read(changes, buffer, (nuint)buffer.Length);
        if (count < 0) return Marshal.GetLastPInvokeError() is not (4 or 11);
        if (count == 0) return true;
        for (var offset = 0; offset + header <= count;)
        {
            var events = BitConverter.ToUInt32(buffer, offset + 4);
            var length = BitConverter.ToInt32(buffer, offset + 12);
            offset += header;
            if (length <= 0 || length > count - offset || (events & directory) != 0) return true;
            var name = buffer.AsSpan(offset, length);
            var end = name.IndexOf((byte)0);
            if (end < 0 || CliIndexer.IsInput(System.Text.Encoding.UTF8.GetString(name[..end]))) return true;
            offset += length;
        }
        return false;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PollFd { internal int File; internal short Events; internal short Ready; }

    [DllImport("libc")]
    private static extern int inotify_init1(int flags);
    [DllImport("libc")]
    private static extern int inotify_add_watch(SafeFileHandle fd, string path, uint flags);
    [DllImport("libc")]
    private static extern int fcntl(int fd, int command, int value);
    [DllImport("libc")]
    private static extern int getppid();
    [DllImport("libc")]
    private static extern int inotify_rm_watch(SafeFileHandle fd, int registration);
    [DllImport("libc", EntryPoint = "read", SetLastError = true)]
    private static extern nint Read(SafeFileHandle fd, [Out] byte[] buffer, nuint length);
    [DllImport("libc", EntryPoint = "poll", SetLastError = true)]
    private static extern int Poll(ref PollFd fds, nuint count, int timeout);
}
